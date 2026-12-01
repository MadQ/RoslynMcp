using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RoslynSymbolFinder = Microsoft.CodeAnalysis.FindSymbols.SymbolFinder;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class FindImplementationsTool : RoslynMcpTool
{
	public FindImplementationsTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_find_implementations", ReadOnly = true, Title = "Find Implementations", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to discover all concrete implementations of an interface or abstract class, all implementations of an " +
		"interface method, or all overrides of an abstract or virtual method, across the entire solution. " +
		"This is the right tool when you need to know every type that fulfills a contract, or every method that implements " +
		"or overrides a member — useful for impact analysis before refactoring. " +
		"For interface and abstract class symbols, returns implementing types. " +
		"For a method of an interface, returns the methods that implement it (explicit implementations included); " +
		"for an abstract or virtual method of a class, the overriding methods; both with full signatures. " +
		"Each entry is its name and where it is declared: file, line, its lines ('108-158': pass them to roslyn_read_file to read " +
		"the whole declaration) and at ('112:2': the line and column roslyn_replace_in_code takes), so an implementation can be read " +
		"or edited without another lookup. One declared in a referenced assembly has its name only. " +
		"Results are alphabetically ordered and paged. " +
		"In a session whose root holds several solutions the search covers the solution the call lands in; allSolutions: true goes on " +
		"in the other solutions that hold the symbol's project and answers once for all (solutions[] says what was done with each). " +
		"For the full inheritance graph of a type (base chain, all interfaces, all derived), use roslyn_get_type_hierarchy instead.")]
	public async Task<object> FindImplementations(
		[Description("The symbol name, e.g. 'IDisposable', 'SymbolVisitor', 'Accept'.")] string symbolName,
		CancellationToken cancellationToken,
		IProgress<ProgressNotificationValue> progress,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional containing type to narrow the search, e.g. 'SymbolVisitor' when searching for 'Accept'.")] string? containingType = null,
		[Description("Number of implementations to skip (for paging). Default: 0.")] int skip = 0,
		[Description("Maximum number of implementations to return. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null,
		[Description(AllSolutionsDescription)] bool allSolutions = false,
		[Description(MaxSecondsDescription)] int maxSeconds = 60)
	{
		using var scope = BeginTool("roslyn_find_implementations", symbolName, new { containingType, skip, take, projectPath, allSolutions, maxSeconds });
		
		if(CallLanding.Current is { } landing)
			landing.AllSolutions = allSolutions;
		
		if(!TryStripChatSymbolRef(ref symbolName, out var refError) || !TryStripChatSymbolRefOptional(ref containingType, out refError))
			
			return scope.Error(refError!);
		
		if(scope.TryServeCachedPage<ImplementationEntry>(page_token, ref skip, ref take, 50, 200, out var cached))
			
			return scope.Outcome("cached page", cached);
		
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.Any, null, cancellationToken);
		
		if(projectError is not null)
			
			return scope.Error(projectError);
		
		projectPath = resolvedProject;
		
		NoteSolutionEdge(projectPath);
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return scope.Error(error!);
		
		var symbol      = FindSymbol(compilation, symbolName, containingType);
		
		if(symbol is null)
			
			return scope.Failed("symbol not found", SymbolNotFoundError(symbolName, projectPath));
		
		if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
			
			return scope.Error(solutionError);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return scope.Error(rootError);
		
		rootPath = ReportRootFor(allSolutions, rootPath);
		
		// Handle type symbols (interface or abstract class).
		if(symbol is INamedTypeSymbol typeSymbol) {
			
			if((typeSymbol.TypeKind is TypeKind.Interface or TypeKind.Class) && typeSymbol.IsAbstract) {
				
				var allResults = await ImplementationsAsync([typeSymbol], solution, rootPath, cancellationToken);
				var typeKind   = typeSymbol.TypeKind.ToString().ToLowerInvariant();
				
				// In the page shape, so that a later page cut from the kept result says it too.
				var caution = JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath));
				var typeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
				
				if(allSolutions && await AcrossAsync(typeSymbol, solution, allResults, ImplementationsAsync, rootPath, maxSeconds, progress, cancellationToken) is var (merged, report, note)) {
					
					caution = JoinCautions(caution, note);
					
					if(report is not null) {
						
						var page = Cut(merged, ref skip, ref take, out var more);
						
						return scope.Outcome($"{page.Length}/{merged.Length} implementation(s) across {report.Count(entry => entry.State == "searched")} solution(s)",
							new FindImplementationsResult(typeKind, typeName, merged.Length, skip, take, page, null, more) { Solutions = report, Caution = caution, Hint = more ? AcrossPagingHint : null });
					}
				}
				
				if(allResults.Length == 0)
					
					return scope.Outcome("no implementations", new FindImplementationsResult(typeKind, typeName, 0, skip, take, []) { Caution = caution });
				
				var shape  = ImplementationsShape(typeKind, typeName, caution);
				var result = PaginateAndStore(allResults, ref skip, take, shape);
				
				return scope.Outcome($"{result.Items.Length}/{result.Total} implementation(s)", shape(result));
			}
			
			return scope.Error(new ErrorResult($"'{symbolName}' is not an interface or abstract class."));
		}
		
		// Handle method symbols (abstract or virtual).
		if(symbol is IMethodSymbol methodSymbol) {
			
			if(methodSymbol.IsAbstract || methodSymbol.IsVirtual || methodSymbol.IsOverride) {
				
				var allResults    = await OverridesAsync([methodSymbol], solution, rootPath, cancellationToken);
				var methodDisplay = FormatMethod(methodSymbol);
				
				// For the log: an interface member's are implementations, though the answer keeps its shape.
				var found = methodSymbol.ContainingType.TypeKind == TypeKind.Interface ? "implementation" : "override";
				
				// In the page shape, so that a later page cut from the kept result says it too.
				var caution = JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath));
				
				if(allSolutions && await AcrossAsync(methodSymbol, solution, allResults, OverridesAsync, rootPath, maxSeconds, progress, cancellationToken) is var (merged, report, note)) {
					
					caution = JoinCautions(caution, note);
					
					if(report is not null) {
						
						var page = Cut(merged, ref skip, ref take, out var more);
						
						return scope.Outcome($"{page.Length}/{merged.Length} {found}(s) across {report.Count(entry => entry.State == "searched")} solution(s)",
							new FindOverridesResult("method", methodDisplay, merged.Length, skip, take, page, null, more) { Solutions = report, Caution = caution, Hint = more ? AcrossPagingHint : null });
					}
				}
				
				if(allResults.Length == 0)
					
					return scope.Outcome($"no {found}s", new FindOverridesResult("method", methodDisplay, 0, skip, take, []) { Caution = caution });
				
				var shape  = OverridesShape(methodDisplay, caution);
				var result = PaginateAndStore(allResults, ref skip, take, shape);
				
				return scope.Outcome($"{result.Items.Length}/{result.Total} {found}(s)", shape(result));
			}
			
			return scope.Error(new ErrorResult($"'{symbolName}' is not an abstract, virtual, or override method."));
		}
		
		return scope.Error(new ErrorResult($"'{symbolName}' is not a type or method — cannot find implementations."));
	}
	
	/// <summary>The types that implement or derive from the symbols in a solution, by name.</summary>
	static async Task<ImplementationEntry[]> ImplementationsAsync(ISymbol[] symbols, Solution solution, string rootPath, CancellationToken cancellationToken)
	{
		var entries = new List<ImplementationEntry>();
		
		foreach(var type in symbols.OfType<INamedTypeSymbol>())
			entries.AddRange(
				(await RoslynSymbolFinder.FindImplementationsAsync(type, solution, cancellationToken: cancellationToken))
					.OfType<INamedTypeSymbol>()
					.Select(t => Entry(t.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), t, rootPath, cancellationToken)));
		
		return [..entries.OrderBy(entry => entry.Name)];
	}
	
	/// <summary>
	///     The methods that override the symbols in a solution, or for a member of an interface
	///     the methods that implement it, by name.
	/// </summary>
	static async Task<ImplementationEntry[]> OverridesAsync(ISymbol[] symbols, Solution solution, string rootPath, CancellationToken cancellationToken)
	{
		var entries = new List<ImplementationEntry>();
		
		foreach(var method in symbols.OfType<IMethodSymbol>()) {
			
			// An interface member is implemented, not overridden: FindOverridesAsync answers
			// nothing for it, so every interface method was "no overrides".
			var found = method.ContainingType.TypeKind == TypeKind.Interface
				? await RoslynSymbolFinder.FindImplementationsAsync(method, solution, cancellationToken: cancellationToken)
				: await RoslynSymbolFinder.FindOverridesAsync(method, solution, cancellationToken: cancellationToken)
			;
			
			entries.AddRange(found.OfType<IMethodSymbol>().Select(m => Entry(FormatMethod(m), m, rootPath, cancellationToken)));
		}
		
		return [..entries.OrderBy(entry => entry.Name)];
	}
	
	/// <summary>
	///     The same search in the other solutions that hold the symbol's project (#555), joined
	///     with what the call's own solution found: each implementation once, by name and place.
	///     <c>Report</c> is null where the search across solutions did not apply, and
	///     <c>Note</c> then says why.
	/// </summary>
	async Task<(ImplementationEntry[] Merged, SolutionSearched[]? Report, string? Note)> AcrossAsync(
		ISymbol symbol, Solution solution, ImplementationEntry[] here,
		Func<ISymbol[], Solution, string, CancellationToken, Task<ImplementationEntry[]>> find,
		string rootPath, int maxSeconds, IProgress<ProgressNotificationValue> progress, CancellationToken cancellationToken)
	{
		// A type that derives from an implementation found here implements the symbol without
		// writing its name, so the names of those types make a solution worth loading too. An
		// override writes the method's own name. Not followed further: a type that derives from
		// an implementation of another solution is found once that solution is searched.
		var derivedFrom = symbol is INamedTypeSymbol ? here.Select(entry => SimpleName(entry.Name)) : null;
		
		var across = await SearchOtherSolutionsAsync([symbol], solution, (same, other, token) => find(same, other, rootPath, token), maxSeconds, progress, cancellationToken, derivedFrom);
		
		if(!across.Applied)
			
			return (here, null, across.Note);
		
		ImplementationEntry[] merged = [..
			here.Concat(across.Found.SelectMany(found => found.Items))
				.DistinctBy(entry => (entry.Name, entry.File, entry.Line))
				.OrderBy(entry => entry.Name)
		];
		
		return (merged, across.ReportWith(here.Length), across.Note);
	}
	
	// The name a type is written with, from its display name: 'Lib.Outer<T>.Base<U>' is 'Base'.
	// Type arguments are left out first, since they hold dots and names of their own.
	static string SimpleName(string display)
	{
		var plain = new System.Text.StringBuilder(display.Length);
		var depth = 0;
		
		foreach(var c in display) {
			
			if(c == '<')
				depth++;
			else if(c == '>')
				depth--;
			else if(depth == 0)
				plain.Append(c);
		}
		
		var name = plain.ToString();
		
		return name[(name.LastIndexOf('.') + 1)..];
	}
	
	// One page of an answer across solutions, which is not kept between calls: nothing watches a
	// solution that was loaded for the search.
	static ImplementationEntry[] Cut(ImplementationEntry[] all, ref int skip, ref int take, out bool more)
	{
		skip = Math.Clamp(skip, 0, all.Length);
		take = take <= 0 ? 50 : Math.Min(take, 200);
		
		var page = all[skip..Math.Min(skip + take, all.Length)];
		
		more = skip + page.Length < all.Length;
		
		return page;
	}
	
	// Page shapes for the two kinds of query. Each builds every page of its query, first and cached
	// alike; static factories taking plain values, so the functions the pagination cache holds never
	// capture a symbol or the solution. The cache stores the shape with the results, so a token from a
	// type query is always served as FindImplementationsResult and one from a method query as
	// FindOverridesResult, although both page over the same kind of entry.
	static Func<PaginatedResult<ImplementationEntry>, object> ImplementationsShape(string typeKind, string typeName, string? caution)
		=> page => new FindImplementationsResult(
			SymbolType:  typeKind,
			SymbolName:  typeName,
			TotalImplementations: page.Total,
			Skip: page.Skip, Take: page.Take,
			Implementations: page.Items,
			PageToken:      page.PageToken,
			HasMore:        page.HasMore)
		{
			Caution = caution
		}
	;
	
	static Func<PaginatedResult<ImplementationEntry>, object> OverridesShape(string methodDisplay, string? caution)
		=> page => new FindOverridesResult(
			SymbolType: "method",
			SymbolName: methodDisplay,
			TotalOverrides: page.Total,
			Skip: page.Skip, Take: page.Take,
			Overrides:  page.Items,
			PageToken: page.PageToken,
			HasMore:   page.HasMore)
		{
			Caution = caution
		}
	;
	
	
	// One implementation with where it is declared (#487): an implementation is a declaration,
	// and reading it was the next call. Plain values, since the pagination cache keeps it. A
	// symbol of a referenced assembly has no place; a type declared in parts names its first,
	// by file and line.
	static ImplementationEntry Entry(string name, ISymbol symbol, string rootPath, CancellationToken cancellationToken)
	{
		var places = SourcePlace.Sorted(symbol.Locations.Where(location => location.IsInSource).Select(location => SourcePlace.Of(location, rootPath, cancellationToken)));
		
		if(places is not [var first, ..])
			
			return new(name);
		
		var declared = first.AsDeclared();
		
		// A member the compiler declares (a record's ToString) is written nowhere: its location
		// is its type's name, and the lines and the start found there are the whole type's.
		return symbol.IsImplicitlyDeclared
			? new(name) { File = declared.File, Line = declared.Line }
			: new(name) { File = declared.File, Line = declared.Line, Lines = declared.Lines, At = declared.At };
	}
	
	private static string FormatMethod(IMethodSymbol method)
	{
		var containingType = method.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
		var returnType     = method.ReturnsVoid
			? "void"
			: method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
		
		var parameters = string.Join(", ", method.Parameters.Select(p =>
			p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
		));
		
		return $"{containingType}.{method.Name}({parameters}): {returnType}";
	}
}
