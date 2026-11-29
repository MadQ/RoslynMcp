using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;
using RoslynSymbolFinder = Microsoft.CodeAnalysis.FindSymbols.SymbolFinder;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class FindImplementationsTool : RoslynMcpTool
{
	public FindImplementationsTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_find_implementations", ReadOnly = true, Title = "Find Implementations", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to discover all concrete implementations of an interface or abstract class, or all overrides of an " +
		"abstract or virtual method, across the entire project. " +
		"This is the right tool when you need to know every type that fulfills a contract, or every method that overrides " +
		"a base implementation — useful for impact analysis before refactoring. " +
		"For interface and abstract class symbols, returns implementing types. " +
		"For abstract or virtual method symbols, returns overriding methods with full signatures. " +
		"Each entry is its name and where it is declared: file, line, its lines ('108-158': pass them to roslyn_read_file to read " +
		"the whole declaration) and at ('112:2': the line and column roslyn_replace_in_code takes), so an implementation can be read " +
		"or edited without another lookup. One declared in a referenced assembly has its name only. " +
		"Results are alphabetically ordered and paged. " +
		"For the full inheritance graph of a type (base chain, all interfaces, all derived), use roslyn_get_type_hierarchy instead.")]
	public async Task<object> FindImplementations(
		[Description("The symbol name, e.g. 'IDisposable', 'SymbolVisitor', 'Accept'.")] string symbolName,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional containing type to narrow the search, e.g. 'SymbolVisitor' when searching for 'Accept'.")] string? containingType = null,
		[Description("Number of implementations to skip (for paging). Default: 0.")] int skip = 0,
		[Description("Maximum number of implementations to return. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null)
	{
		using var scope = BeginTool("roslyn_find_implementations", symbolName, new { containingType, skip, take, projectPath });
		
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
		
		// Handle type symbols (interface or abstract class).
		if(symbol is INamedTypeSymbol typeSymbol) {
			
			if((typeSymbol.TypeKind is TypeKind.Interface or TypeKind.Class) && typeSymbol.IsAbstract) {
				
				var impls	   = await RoslynSymbolFinder.FindImplementationsAsync(typeSymbol, solution, cancellationToken: cancellationToken);
				var allResults = impls
					.OfType<INamedTypeSymbol>()
					.Select(t => Entry(t.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), t, rootPath, cancellationToken))
					.OrderBy(entry => entry.Name)
					.ToArray()
				;
				
				var typeKind = typeSymbol.TypeKind.ToString().ToLowerInvariant();
				
				// In the page shape, so that a later page cut from the kept result says it too.
				var caution = JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath));
				var typeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
				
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
				
				var overrides  = await RoslynSymbolFinder.FindOverridesAsync(methodSymbol, solution, cancellationToken: cancellationToken);
				var allResults = overrides
					.OfType<IMethodSymbol>()
					.Select(m => Entry(FormatMethod(m), m, rootPath, cancellationToken))
					.OrderBy(entry => entry.Name)
					.ToArray()
				;
				
				var methodDisplay = FormatMethod(methodSymbol);
				
				// In the page shape, so that a later page cut from the kept result says it too.
				var caution = JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath));
				
				if(allResults.Length == 0)
					
					return scope.Outcome("no overrides", new FindOverridesResult("method", methodDisplay, 0, skip, take, []) { Caution = caution });
				
				var shape  = OverridesShape(methodDisplay, caution);
				var result = PaginateAndStore(allResults, ref skip, take, shape);
				
				return scope.Outcome($"{result.Items.Length}/{result.Total} override(s)", shape(result));
			}
			
			return scope.Error(new ErrorResult($"'{symbolName}' is not an abstract, virtual, or override method."));
		}
		
		return scope.Error(new ErrorResult($"'{symbolName}' is not a type or method — cannot find implementations."));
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
