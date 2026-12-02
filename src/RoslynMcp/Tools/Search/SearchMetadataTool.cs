using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     <c>roslyn_search_metadata</c> (#602): a search over the names of the types and members of the
///     assemblies a project references. "Does this package have an authorize, capture or void
///     method, and what does its response carry?" was answered by no tool: the symbol tools take a
///     name that is already known, and an agent that had none read DLLs and XML doc files in the
///     package cache.
/// </summary>
[McpServerToolType]
internal sealed class SearchMetadataTool : RoslynMcpTool
{
	public SearchMetadataTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache)
		: base(workspace, logger, paginationCache) { }
	
	// A pattern that matches everything (".", with the framework included) is cut here: the page
	// is fifty matches, and a result of a hundred thousand is kept in memory for nothing.
	const int MatchLimit = 5000;
	
	// No package or assembly name comes near it.
	const int MaxAssemblyFilter = 256;
	
	static readonly string[] Kinds = ["type", "method", "property", "field", "event"];
	
	[McpServerTool(Name = "roslyn_search_metadata", ReadOnly = true, Title = "Search Metadata", OpenWorld = false, Idempotent = true)]
	[Description(
		"Returns the types and members of referenced assemblies (NuGet packages, assemblies referenced by path, and on request the framework) " +
		"whose NAME matches a pattern: each with its signature and its XML doc summary when the package ships one, grouped by assembly " +
		"(named with its package and version) and by type. Use it to find out what a library offers when the name is not known yet: " +
		"'Authorize|Capture|Void' answers whether a payment package has such methods and on which types, 'Response$' lists its response types. " +
		"The pattern is matched against the simple name of each public or protected type and member, not against signatures, " +
		"so a return type or a parameter does not match. Narrow with assembly (a package or assembly name), namespaceFilter and kind. " +
		"Framework assemblies (System.*, Microsoft.AspNetCore.*) are left out unless includeFramework is true: they hold most names. " +
		"For a solution, the references of every project are searched, each assembly once. " +
		"Source of the solution is not searched: use roslyn_search_files for a declaration in source. " +
		"For every member of one known type, use roslyn_get_type_members; for where the solution uses a type or member found here, " +
		"roslyn_find_references with its full name ('Ns.Type', 'Ns.Type.Member'). " +
		"Results are paged; take counts matches. A type that matches by its own name is one match (matched: true, with its signature); " +
		"its members are listed only where their own names match too. A generic type is named as C# writes it ('Ns.Batch<T>'), which roslyn_find_references takes.")]
	public async Task<object> SearchMetadata(
		[Description("Pattern matched against the simple NAME of each type and member, e.g. 'Authorize|Capture', '^Try', 'Options$'. Interpretation is controlled by 'mode' (default regex).")] string pattern,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description(MatchModeDescription + "Default: 'regex'.")] string? mode = null,
		[Description("Optional kinds to return, comma-separated: 'type', 'method', 'property', 'field' (enum members and constants are fields), 'event'. Omit for all.")] string? kind = null,
		[Description("Optional package or assembly name to search alone, e.g. 'Newtonsoft.Json'; '*' and '?' are wildcards ('Azure.*'). Case-insensitive. Omit for every referenced assembly.")] string? assembly = null,
		[Description("Optional namespace prefix, e.g. 'Stripe.Checkout': only types in that namespace and its sub-namespaces.")] string? namespaceFilter = null,
		[Description("Also search the framework's assemblies (the .NET reference assemblies, ASP.NET Core, the .NET Framework). Default: false.")] bool includeFramework = false,
		[Description("Case-sensitive matching. Default: false (case-insensitive).")] bool caseSensitive = false,
		[Description("Number of matches to skip. Default: 0.")] int skip = 0,
		[Description("Maximum matches to return. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null)
	{
		using var scope = BeginTool("roslyn_search_metadata", pattern, new { projectPath, mode, kind, assembly, namespaceFilter, includeFramework, caseSensitive, skip, take });
		
		if(scope.TryServeCachedPage<MetadataMatch>(page_token, ref skip, ref take, 50, 200, out var cached))
			
			return scope.Outcome("cached page", cached);
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(string.IsNullOrEmpty(pattern))
			
			return scope.Error(new ErrorResult("pattern is empty.", "Pass a pattern for the names to find, e.g. 'Authorize|Capture'. For every member of one type, use roslyn_get_type_members."));
		
		if(!TryResolveMatchMode(mode, false, "useRegex", MatchMode.Regex, MatchMode.Regex, out var matchMode, out _, out var modeError))
			
			return scope.Error(new ErrorResult(modeError));
		
		if(assembly is { Length: > MaxAssemblyFilter })
			
			return scope.Error(new ErrorResult($"assembly is longer than {MaxAssemblyFilter} characters.", "Pass a package or assembly name, e.g. 'Newtonsoft.Json' or 'Azure.*'."));
		
		Regex  regex;
		Regex? assemblyFilter = null;
		
		try {
			
			// The pattern is the agent's and is run on every name of every reference, tens of
			// thousands with the framework: in linear time where the pattern allows it, as the
			// search of disk files does (#472). A pattern that needs backtracking (a lookaround, a
			// backreference) gets a second per name, which on a name is a pattern that is wrong.
			try {
				regex = BuildContentRegex(pattern, matchMode, caseSensitive, TimeSpan.FromSeconds(1), RegexOptions.NonBacktracking);
			}
			catch(NotSupportedException) {
				
				regex = BuildContentRegex(pattern, matchMode, caseSensitive, TimeSpan.FromSeconds(1), RegexOptions.None);
			}
			
			// A glob is '.*' for every star: never on the backtracking engine, which has no limit here.
			if(!string.IsNullOrWhiteSpace(assembly))
				assemblyFilter = new Regex(BuildSimpleGlobRegex(assembly.Trim()), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
		}
		catch(ArgumentException ex) {
			
			return scope.Error(new ErrorResult($"Invalid regex pattern: {ex.Message}"));
		}
		
		if(!TryReadKinds(kind, out var kinds, out var kindError))
			
			return scope.Error(new ErrorResult(kindError, $"The kinds are: {string.Join(", ", Kinds)}."));
		
		var (targets, targetError) = await GetTargetsAsync(projectPath, forFile: false, cancellationToken);
		
		if(targetError is not null)
			
			return scope.Error(targetError);
		
		var matches   = new List<MetadataMatch>();
		var seen      = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var searched  = 0;
		var framework = 0;
		var cut       = false;
		
		try {
			
			foreach(var (compilation, _) in targets) {
				
				foreach(var referenced in ReferencedAssemblies(compilation)) {
					
					// Once per assembly: the projects of a solution reference much the same.
					if(cut || !seen.Add(referenced.Identity.GetDisplayName()) || ReferenceOrigin.Of(compilation, referenced) is not { } origin)
						continue;
					
					if(assemblyFilter is not null && !assemblyFilter.IsMatch(origin.Assembly) && (origin.Package is null || !assemblyFilter.IsMatch(origin.Package)))
						continue;
					
					if(origin.IsFramework && !includeFramework) {
						
						framework++;
						continue;
					}
					
					searched++;
					cut = !Search(referenced, origin.Label, regex, kinds, namespaceFilter, matches, cancellationToken);
				}
			}
		}
		catch(RegexMatchTimeoutException) {
			
			return scope.Error(new ErrorResult("The pattern ran for more than a second on one name.", "Simplify the pattern: it is matched against single names, such as 'Authorize|Capture' or 'Options$'."));
		}
		
		MetadataMatch[] all = [..
			matches
				.OrderBy(match => match.Assembly, StringComparer.OrdinalIgnoreCase)
				.ThenBy(match => match.Type, StringComparer.Ordinal)
				.ThenByDescending(match => match.IsType)
				.ThenBy(match => match.Signature, StringComparer.Ordinal)
		];
		
		var caution = JoinCautions(
			AdhocCaution(projectPath),
			cut ? $"Stopped at {MatchLimit} matches: not every assembly was searched to its end. Narrow the pattern, or pass assembly, namespaceFilter or kind." : null);
		
		// What a search that found nothing, or left the framework out, says about its own reach.
		var hint = framework == 0 ? null
			: all.Length == 0
				? $"Nothing matched in the {searched} package and other assemblies searched. {framework} framework assemblies were not searched: pass includeFramework: true for names of the framework (System.*, Microsoft.AspNetCore.*)."
				: null
		;
		
		var shape = PageShape(searched, includeFramework ? null : framework, caution, hint);
		
		if(all.Length == 0)
			
			return scope.Outcome($"no matches in {searched} assembly(ies)", shape(new PaginatedResult<MetadataMatch>([], 0, skip, take, null, false)));
		
		var result = PaginateAndStore(all, ref skip, take, shape);
		
		return scope.Outcome($"{result.Items.Length}/{result.Total} match(es) in {searched} assembly(ies)", shape(result));
	}
	
	/// <summary>
	///     Adds the matches of one assembly. <see langword="false"/> when the limit was reached, and
	///     the search ends there.
	/// </summary>
	static bool Search(IAssemblySymbol assembly, string label, Regex regex, HashSet<string>? kinds, string? namespaceFilter, List<MetadataMatch> matches, CancellationToken cancellationToken)
	{
		bool Wants(string kind) => kinds is null || kinds.Contains(kind);
		
		var anyMember = kinds is null || kinds.Any(kind => kind != "type");
		
		foreach(var type in VisibleTypes(assembly)) {
			
			cancellationToken.ThrowIfCancellationRequested();
			
			if(type.IsImplicitlyDeclared || !InNamespace(type, namespaceFilter))
				continue;
			
			var typeName = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
			var typeKind = type.TypeKind.ToString().ToLowerInvariant();
			
			// A type that matches is one match by its own name. Its members are matched by theirs,
			// like any type's: a type named 'AuthorizeRequest' does not bring all of its own, and one
			// named 'Client' does not hide its 'ClientId'.
			if(Wants("type") && regex.IsMatch(type.Name)) {
				
				matches.Add(new(label, typeName, typeKind, true, SymbolFormatter.FormatType(type), Summary(type, cancellationToken)));
				
				if(matches.Count >= MatchLimit)
					
					return false;
			}
			
			if(!anyMember)
				continue;
			
			foreach(var member in type.GetMembers()) {
				
				if(KindOf(member) is not { } memberKind || !Wants(memberKind) || !IsVisibleOutside(member) || !regex.IsMatch(member.Name))
					continue;
				
				// A method in full: its type parameters, ref, out and params, and default values are what tells two overloads apart.
				var signature = member is IMethodSymbol method ? SymbolFormatter.FormatFullMethodSignature(method) : SymbolFormatter.FormatSignature(member);
				
				matches.Add(new(label, typeName, typeKind, false, signature, Summary(member, cancellationToken)));
				
				if(matches.Count >= MatchLimit)
					
					return false;
			}
		}
		
		return true;
	}
	
	/// <summary>
	///     The kind a member is searched as, or <see langword="null"/> for what is no member by a name
	///     of its own: an accessor, a constructor, an operator, a nested type (found as a type), and
	///     whatever the compiler added.
	/// </summary>
	static string? KindOf(ISymbol member) => member switch {
		
		{ IsImplicitlyDeclared: true }                   => null,
		IMethodSymbol { MethodKind: MethodKind.Ordinary } => "method",
		IPropertySymbol                                  => "property",
		IFieldSymbol                                     => "field",
		IEventSymbol                                     => "event",
		_                                                => null,
	};
	
	static bool InNamespace(INamedTypeSymbol type, string? filter)
	{
		if(string.IsNullOrWhiteSpace(filter))
			
			return true;
		
		var name = type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : "";
		
		return name.Equals(filter, StringComparison.Ordinal)
			|| (name.Length > filter.Length && name.StartsWith(filter, StringComparison.Ordinal) && name[filter.Length] == '.');
	}
	
	/// <summary>The summary of a symbol's XML documentation, when its assembly came with a documentation file.</summary>
	static string? Summary(ISymbol symbol, CancellationToken cancellationToken) =>
		SymbolFormatter.ExtractDocSummary(symbol.GetDocumentationCommentXml(cancellationToken: cancellationToken));
	
	static bool TryReadKinds(string? kind, out HashSet<string>? kinds, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
	{
		(kinds, error) = (null, null);
		
		if(string.IsNullOrWhiteSpace(kind))
			
			return true;
		
		kinds = new(StringComparer.Ordinal);
		
		foreach(var word in kind.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
			
			// The plural is what an agent writes as often as the singular.
			var known = Kinds.FirstOrDefault(candidate => word.Equals(candidate, StringComparison.OrdinalIgnoreCase) || word.Equals(candidate + "s", StringComparison.OrdinalIgnoreCase)
				|| (candidate == "property" && word.Equals("properties", StringComparison.OrdinalIgnoreCase)));
			
			if(known is null) {
				
				error = $"Unknown kind '{word}'.";
				return false;
			}
			
			kinds.Add(known);
		}
		
		return true;
	}
	
	// Builds every page of one query, first and cached alike. A static factory taking plain values, so
	// the function the pagination cache holds never captures a symbol or a compilation.
	static Func<PaginatedResult<MetadataMatch>, object> PageShape(int searched, int? frameworkNotSearched, string? caution, string? hint)
		=> page => new SearchMetadataResult(
			TotalMatches:     page.Total,
			AssembliesSearched: searched,
			Skip: page.Skip, Take: page.Take,
			Assemblies: Group(page.Items),
			PageToken:  page.PageToken,
			HasMore:    page.HasMore)
		{
			FrameworkAssembliesNotSearched = frameworkNotSearched is > 0 ? frameworkNotSearched : null,
			Hint    = hint,
			Caution = caution,
		}
	;
	
	/// <summary>A page's matches by assembly and type, in the order the page has them: the assembly and the type are said once.</summary>
	static MetadataAssemblyGroup[] Group(MetadataMatch[] matches)
	{
		var assemblies = new List<MetadataAssemblyGroup>();
		
		foreach(var ofAssembly in matches.GroupBy(match => match.Assembly)) {
			
			var types = new List<MetadataTypeGroup>();
			
			foreach(var ofType in ofAssembly.GroupBy(match => match.Type)) {
				
				var own = ofType.FirstOrDefault(match => match.IsType);
				
				MetadataMember[] members = [..ofType.Where(match => !match.IsType).Select(match => new MetadataMember(match.Signature, match.Summary))];
				
				types.Add(new(ofType.Key, ofType.First().TypeKind) {
					
					Matched   = own is not null ? true : null,
					Signature = own?.Signature,
					Summary   = own?.Summary,
					Members = members.Length > 0 ? members : null,
				});
			}
			
			assemblies.Add(new(ofAssembly.Key, [..types]));
		}
		
		return [..assemblies];
	}
	
	/// <summary>One match as plain values the pagination cache can keep: a type by its own name, or a member of one.</summary>
	sealed record MetadataMatch(string Assembly, string Type, string TypeKind, bool IsType, string Signature, string? Summary);
	
	sealed record SearchMetadataResult(
		[property: JsonPropertyName("total_matches")]       int TotalMatches,
		[property: JsonPropertyName("assemblies_searched")] int AssembliesSearched,
		[property: JsonPropertyName("skip")]                int Skip,
		[property: JsonPropertyName("take")]                int Take,
		[property: JsonPropertyName("assemblies")]          MetadataAssemblyGroup[] Assemblies,
		[property: JsonPropertyName("page_token")]          string? PageToken,
		[property: JsonPropertyName("has_more")]            bool HasMore
	) : ToolResult
	{
		/// <summary>The framework assemblies left out because <c>includeFramework</c> was not set; absent when none were.</summary>
		[JsonPropertyName("framework_assemblies_not_searched")]
		public int? FrameworkAssembliesNotSearched { get; init; }
	}
	
	/// <summary>The matches of one assembly: its package and version, or the assembly and its own version.</summary>
	sealed record MetadataAssemblyGroup(
		[property: JsonPropertyName("assembly")] string Assembly,
		[property: JsonPropertyName("types")]    MetadataTypeGroup[] Types
	);
	
	/// <summary>
	///     A type with matches: <see cref="Matched"/> when its own name matched (then with its
	///     <see cref="Summary"/>), and the members of it whose names matched.
	/// </summary>
	sealed record MetadataTypeGroup(
		[property: JsonPropertyName("type")] string Type,
		[property: JsonPropertyName("kind")] string Kind
	)
	{
		[JsonPropertyName("matched")]
		public bool? Matched { get; init; }
		
		/// <summary>The type's declaration line (modifiers, kind, base types), for a type that matched.</summary>
		[JsonPropertyName("signature")]
		public string? Signature { get; init; }
		
		[JsonPropertyName("summary")]
		public string? Summary { get; init; }
		
		[JsonPropertyName("members")]
		public MetadataMember[]? Members { get; init; }
	}
	
	sealed record MetadataMember(
		[property: JsonPropertyName("signature")] string  Signature,
		[property: JsonPropertyName("summary")]   string? Summary
	);
}
