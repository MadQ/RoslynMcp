using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class TypeMembersTool : RoslynMcpTool
{
	public TypeMembersTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_get_type_members", ReadOnly = true, Title = "Get Type Members", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to inspect a type's API surface — all fields, properties, methods, events, nested types (members.namedtype), and (for enums) member values, " +
		"with full signatures, modifiers, parameter types, return types, and XML doc summaries, listed by kind (members.method, members.property, …). " +
		"This is the right first tool when you need to understand what a type can do before generating code that uses it. " +
		"By default returns only members declared directly on the type; set includeInherited=true to also include " +
		"members from base types (up to but not including System.Object). base_type names the type's base class, where it has one other than object. " +
		"Property accessors (get/set) and event accessors (add/remove) are excluded — properties and events themselves appear. " +
		"Results are returned in declaration order, paged with default take=50 and max take=200. " +
		"For the full source code of a specific member, use roslyn_get_member_body. " +
		"For XML documentation only, use roslyn_get_symbol_documentation."),]
	public async Task<object> GetTypeMembers(
		[Description("The type to inspect, as a simple name (e.g. 'WorkspaceManager') or fully-qualified name (e.g. 'RoslynMcp.WorkspaceManager'). Use roslyn_list_types to discover available type names.")]
		string typeName,
		
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)]
		string? projectPath = null,
		
		[Description("Optional member kind filter: 'field', 'property', 'method', 'event'. Omit to return all kinds. 'enum' filters to enum member fields.")]
		string? memberKind = null,
		
		[Description("When true, includes members declared on base types (up to but not including System.Object). Default: false (declared members only).")] bool includeInherited = false,
		
		[Description("Number of members to skip. Default: 0.")] int skip = 0,
		[Description("Maximum members to return. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null)
	{
		using var scope = BeginTool("roslyn_get_type_members", typeName, new { projectPath, memberKind, includeInherited, skip, take });
		
		if(!TryStripChatSymbolRef(ref typeName, out var refError))
			
			return scope.Error(refError!);
		
		if(scope.TryServeCachedPage<object?>(page_token, ref skip, ref take, 50, 200, out var cached))
			
			return scope.Outcome("cached page", cached);
		
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, typeName, null, SymbolSought.Type, null, cancellationToken);
		
		if(projectError is not null)
			
			return scope.Error(projectError);
		
		projectPath = resolvedProject;
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return scope.Error(error!);
		
		var type = FindType(compilation, typeName);
		
		if(type is null)
			
			return scope.Failed("type not found", TypeNotFoundError(typeName, projectPath));
		
		IEnumerable<ISymbol> members = type.GetMembers();
		
		if(includeInherited) {
			// Walk the base type chain and collect inherited members.
			var current = type.BaseType
			;
			
			while(current is not null && current.SpecialType != SpecialType.System_Object) {
				
				members = members.Concat(current.GetMembers());
				current = current.BaseType;
			}
		}
		
		var allMembers = (object?[]) [..
			members
				.Where(m => !m.IsImplicitlyDeclared)
				.Where(m => memberKind is null || MatchesKind(m, memberKind))
				.Select(FormatMember)
				.Where(m => m is not null)
		]
		;
		
		// A type that declares little (a request deriving from another, with one constructor) said
		// nothing of where the rest comes from, and for a type of a referenced assembly there is no
		// source to read it from (#624). The implicit bases (object, ValueType, Enum) say nothing.
		var baseType = type.BaseType is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) } declaredBase
			? declaredBase.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
			: null
		;
		
		var shape  = PageShape(
			type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
			type.TypeKind.ToString().ToLowerInvariant(),
			baseType,
			AdhocCaution(projectPath));
		var result = PaginateAndStore(allMembers, ref skip, take, shape);
		
		return scope.Outcome($"{result.Items.Length}/{result.Total} member(s)", shape(result));
	}
	
	// Builds every page of one query, first and cached alike. A static factory taking plain values, so
	// the function the pagination cache holds never captures a symbol or the compilation.
	static Func<PaginatedResult<object?>, object> PageShape(string typeName, string typeKind, string? baseType, string? caution)
		=> page => new TypeMembersResult(
			TypeName:     typeName,
			TypeKind:     typeKind,
			TotalMembers: page.Total,
			Skip: page.Skip, Take: page.Take,
			Members:   ByKind(page.Items),
			PageToken: page.PageToken,
			HasMore:   page.HasMore)
		{
			BaseType = baseType,
			Caution  = caution
		}
	;
	
	// A page's members by kind, each kind in the order the page has them (#490): the kind and
	// the name beside every signature were a fifth of the answer, and the signature has both.
	static SortedDictionary<string, List<MemberEntry>> ByKind(object?[] members)
	{
		var byKind = new SortedDictionary<string, List<MemberEntry>>(StringComparer.Ordinal);
		
		foreach(var member in members.OfType<MemberInfo>()) {
			
			if(!byKind.TryGetValue(member.Kind, out var entries))
				byKind[member.Kind] = entries = [];
			
			entries.Add(new(member.Signature, member.DocSummary));
		}
		
		return byKind;
	}
	
	private static INamedTypeSymbol? FindType(Compilation compilation, string typeName)
	{
		// Try the metadata-name lookup first (handles fully-qualified names).
		var direct = GetTypeByMetadataNameOrBest(compilation, typeName)
		;
		
		if(direct is not null)
			
			return direct;
		
		// Exact qualified names first: SimpleNameFinder takes the first type a dotted name is the end of.
		return FindQualifiedType(compilation, typeName)
			?? compilation.GlobalNamespace.Accept(new SimpleNameFinder<INamedTypeSymbol>(typeName))
		;
	}
	
	private static bool MatchesKind(ISymbol member, string kind)
		=> kind.ToLowerInvariant() switch
		{
			"field"     => member is IFieldSymbol,
			"property"  => member is IPropertySymbol,
			"method"    => member is IMethodSymbol,
			"enum"      => member is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum },
			"event"     => member is IEventSymbol,
			_           => true
		};
	
	private static MemberInfo? FormatMember(ISymbol member)
	{
		var kind = member.Kind.ToString().ToLowerInvariant();
		
		// Skip special compiler-generated methods (property accessors, etc.).
		if(member is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
			
			return null;
		
		var signature = member switch {
			
			IMethodSymbol m   => SymbolFormatter.FormatMethod(m),
			IPropertySymbol p => SymbolFormatter.FormatProperty(p),
			IFieldSymbol f    => SymbolFormatter.FormatField(f),
			IEventSymbol e    => SymbolFormatter.FormatEvent(e),
			_                 => member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
		};
		
		var docXml = member.GetDocumentationCommentXml();
		var docSummary = SymbolFormatter.ExtractDocSummary(docXml);
		
		return new MemberInfo(
			Kind: kind,
			Name: member.Name,
			Signature: signature,
			DocSummary: docSummary
		);
	}
	
	private sealed record MemberInfo(string Kind, string Name, string Signature, string? DocSummary);
	
	// A member as the answer lists it under its kind.
	private sealed record MemberEntry(string Signature, string? DocSummary);
}
