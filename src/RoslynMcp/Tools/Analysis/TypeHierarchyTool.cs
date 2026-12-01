using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;
using RoslynSymbolFinder = Microsoft.CodeAnalysis.FindSymbols.SymbolFinder;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class TypeHierarchyTool : RoslynMcpTool
{
	public TypeHierarchyTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_get_type_hierarchy", ReadOnly = true, Title = "Get Type Hierarchy", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to understand where a type fits in the inheritance graph — its base type chain up to object, " +
		"all interfaces it implements, and all types in the solution that derive from it or implement it. " +
		"Useful before refactoring a type to understand blast radius, or when navigating an unfamiliar class hierarchy. " +
		"Base types (the chain up to object/ValueType) are always returned in full; interfaces and derived types " +
		"are combined into a single paged list — use skip/take to paginate large hierarchies. " +
		"For interface types, derived entries are concrete implementations; for class types, they are subclasses. " +
		"The type_kind field in the response indicates which lookup was used. " +
		"For just the concrete implementations of an interface, roslyn_find_implementations is more direct.")]
	public async Task<object> GetTypeHierarchy(
		[Description("The type to query, as a simple name (e.g. 'WorkspaceManager') or fully-qualified name (e.g. 'RoslynMcp.WorkspaceManager'). Simple names are resolved by scanning the global namespace.")] string typeName,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Number of items to skip in the paged interfaces-and-derived list. Default: 0.")] int skip = 0,
		[Description("Maximum items to return from the paged interfaces-and-derived list. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null)
	{
		using var scope = BeginTool("roslyn_get_type_hierarchy", typeName, new { projectPath, skip, take });
		
		if(!TryStripChatSymbolRef(ref typeName, out var refError))
			
			return scope.Error(refError!);
		
		if(scope.TryServeCachedPage<string>(page_token, ref skip, ref take, 50, 200, out var cached))
			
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
		
		var baseTypes   = GetBaseTypeChain(type);
		
		string[] allInterfaces = [..
			type.AllInterfaces
				.Select(i => i.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat))
				.Order()
		];
		
		if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
			
			return scope.Error(solutionError);
		
		// FindDerivedClassesAsync only finds subclasses — for interfaces, use FindImplementationsAsync.
		var derivedRefs = type.TypeKind == TypeKind.Interface
			? (await RoslynSymbolFinder.FindImplementationsAsync(type, solution, cancellationToken: cancellationToken)).OfType<INamedTypeSymbol>()
			: await RoslynSymbolFinder.FindDerivedClassesAsync(type, solution, cancellationToken: cancellationToken)
		;
		string[] allDerived = [..
			derivedRefs
				.Select(d => d.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat))
				.Order()
		];
		
		// Page both interfaces
		var combined = allInterfaces.Concat(allDerived).ToArray();
		
		var shape = PageShape(
			type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
			type.TypeKind.ToString().ToLowerInvariant(),
			baseTypes,
			allInterfaces.Length,
			allDerived.Length,
			// In the page shape, so that a later page cut from the kept result says it too.
			JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath)))
		;
		var result = PaginateAndStore(combined, ref skip, take, shape);
		
		return scope.Outcome($"{result.Items.Length} interface(s)/derived", shape(result));
	}
	
	// Builds every page of one query, first and cached alike. A static factory taking plain values, so
	// the function the pagination cache holds never captures the type symbol or its compilation.
	static Func<PaginatedResult<string>, object> PageShape(
		string typeName, string typeKind, string[] baseTypes, int totalInterfaces, int totalDerivedTypes, string? caution)
		=> page => new TypeHierarchyResult(
			TypeName:           typeName,
			TypeKind:           typeKind,
			BaseTypes:          baseTypes,
			TotalInterfaces:    totalInterfaces,
			TotalDerivedTypes: totalDerivedTypes,
			Skip: page.Skip,
			Take: page.Take,
			InterfacesAndDerived: page.Items,
			PageToken:          page.PageToken,
			HasMore:            page.HasMore)
		{
			Caution = caution
		}
	;
	
	private static INamedTypeSymbol? FindType(Compilation compilation, string typeName)
	{
		// Try metadata name lookup first (handles fully-qualified names).
		var direct = GetTypeByMetadataNameOrBest(compilation, typeName)
		;
		
		if(direct is not null)
			
			return direct;
		
		// Fall back to simple name search.
		
		// Exact qualified names first: SimpleNameFinder takes the first type a dotted name is the end of.
		return FindQualifiedType(compilation, typeName)
			?? compilation.GlobalNamespace.Accept(new SimpleNameFinder<INamedTypeSymbol>(typeName))
		;
	}
	
	private static string[] GetBaseTypeChain(INamedTypeSymbol type)
	{
		var chain = new List<string>();
		var current = type.BaseType;
		
		while(current is not null) {
			
			chain.Add(current.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
			current = current.BaseType;
		}
		
		return [.. chain];
	}
}