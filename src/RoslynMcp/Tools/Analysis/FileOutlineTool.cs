using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class FileOutlineTool : RoslynMcpTool
{
	public FileOutlineTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpMeta(UpfrontTools.MetaKey, true)]
	[McpServerTool(Name = "roslyn_get_file_outline", ReadOnly = true, Title = "Get File Outline", OpenWorld = false, Idempotent = true)]
	[Description(
		"Returns a structured outline of a C# file: all types with their kind (class, struct, interface, enum, record, " +
		"record struct), name, and member signatures listed by kind (members.method, members.property, members.field, …) — " +
		"without body content. A part of a partial type lists only the members declared in that part. " +
		"Use this to understand a file's structure at a glance before deciding which members to read in full with " +
		"roslyn_get_member_body, or to enumerate a type's API without fetching the whole file with roslyn_read_file. " +
		"Significantly more token-efficient than a full file read when you only need signatures. " +
		"Results are paged by type; use skip/take for files with many types. " +
		"Only works on .cs files tracked in the Roslyn compilation — not on .json, .xml, or other files.")]
	public async Task<object> GetFileOutline(
		[Description("Relative path to a C# file in the compilation, e.g. 'Core/WindowTracker.cs'. Must be a .cs file.")] string filePath,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Number of types to skip. Default: 0.")] int skip = 0,
		[Description("Maximum number of types to return. Default: 20, max: 100.")] int take = 20,
		[Description(PageTokenDescription)] string? page_token = null)
	{
		using var scope = BeginTool("roslyn_get_file_outline", filePath, new { projectPath, skip, take });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(scope.TryServeCachedPage<TypeOutline>(page_token, ref skip, ref take, 20, 100, out var cached))
			
			return scope.Outcome("cached page", cached);
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return scope.Error(error!);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return scope.Error(rootError);
		
		var tree = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
		
		if(ambiguous.Length > 0)
			
			return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
		
		if(tree is null)
			
			return scope.Failed("file not found", NotInCompilationError(filePath, rootPath));
		
		var root     = await tree.GetRootAsync();
		var model    = compilation.GetSemanticModel(tree);
		var allTypes = ExtractTypes(root, model);
		var shape    = PageShape(Path.GetRelativePath(rootPath, tree.FilePath), AdhocCaution(projectPath));
		var result   = PaginateAndStore(allTypes, ref skip, take, shape);
		
		return scope.Outcome($"{result.Items.Length}/{result.Total} type(s)", shape(result));
	}
	
	// Builds every page of one query, first and cached alike. A static factory taking plain values, so
	// the function the pagination cache holds never captures the syntax tree or the compilation.
	static Func<PaginatedResult<TypeOutline>, object> PageShape(string file, string? caution)
		=> page => new FileOutlineResult(
			File:       file,
			TotalTypes: page.Total,
			Skip: page.Skip, Take: page.Take,
			Types:     page.Items,
			PageToken: page.PageToken,
			HasMore:   page.HasMore)
		{
			Caution = caution
		}
	;
	
	private static TypeOutline[] ExtractTypes(SyntaxNode root, SemanticModel model)
	{
		var results = new List<TypeOutline>();
		
		// Walk all type declarations: class, struct, interface, enum, record.
		foreach(var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()) {
			
			var symbol = model.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol;
			
			if(symbol is null)
				continue;
			
			// TypeKind has no record: a record is a class or a struct to it.
			var kind    = symbol.IsRecord
				? symbol.TypeKind == TypeKind.Struct ? "record struct" : "record"
				: symbol.TypeKind.ToString().ToLowerInvariant()
			;
			var name    = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
			var members = ExtractMembers(symbol, typeDecl);
			
			results.Add(new TypeOutline(kind, name, members));
		}
		
		return [.. results];
	}
	
	// The members' signatures by kind ("method", "property", "field", …), each kind in the order
	// of declaration (#490). One object per member with its kind beside the signature was a
	// quarter of an outline, and the signature says what kind it is.
	// Only the members this part of the type declares: GetMembers is the whole type, so a partial
	// type listed the members of its other files as this file's, and two parts in one file each
	// listed all of them.
	private static SortedDictionary<string, List<string>> ExtractMembers(INamedTypeSymbol type, BaseTypeDeclarationSyntax part)
	{
		var results = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
		
		foreach(var member in type.GetMembers()) {
			
			if(member.IsImplicitlyDeclared || !DeclaredIn(member, part))
				continue;
			
			// Skip property/event accessor methods — the property/event entry already conveys the name
			// and type, and the accessor body (if explicit) is available on demand via roslyn_get_member_body.
			if(member is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet
				or MethodKind.EventAdd or MethodKind.EventRemove })
				continue;
			
			var kind = member.Kind.ToString().ToLowerInvariant();
			var signature = member switch {
				
				IMethodSymbol m => SymbolFormatter.FormatMethod(m),
				IPropertySymbol p => SymbolFormatter.FormatProperty(p),
				IFieldSymbol f => SymbolFormatter.FormatField(f),
				IEventSymbol e => SymbolFormatter.FormatEvent(e),
				_ => member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
			};
			
			if(!results.TryGetValue(kind, out var signatures))
				results[kind] = signatures = [];
			
			signatures.Add(signature);
		}
		
		return results;
	}
	
	// A partial method or property is listed by its definition, which may be in another part than
	// its implementation; the part that holds either one declares it.
	static bool DeclaredIn(ISymbol member, BaseTypeDeclarationSyntax part)
	{
		ISymbol? implementation = member switch {
			IMethodSymbol   method   => method.PartialImplementationPart,
			IPropertySymbol property => property.PartialImplementationPart,
			_                        => null,
		};
		
		return Within(member) || implementation is not null && Within(implementation);
		
		bool Within(ISymbol symbol) => symbol.DeclaringSyntaxReferences.Any(reference => reference.SyntaxTree == part.SyntaxTree && part.Span.Contains(reference.Span));
	}
	
	
	
	
	
	
	private sealed record TypeOutline(string Kind, string Name, SortedDictionary<string, List<string>> Members);
}
