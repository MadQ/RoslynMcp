using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class GetUsingsTool : RoslynMcpTool
{
	public GetUsingsTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_get_usings", ReadOnly = true, Title = "Get Usings", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to inspect what namespaces and types a file imports — both explicit using directives declared in the file " +
		"and implicit global usings contributed by the project (via <ImplicitUsings> or global using directives in other files). " +
		"Returns two lists: file-level usings (with optional alias, e.g. 'using Alias = Type') and project-level global usings. " +
		"Prefer this over roslyn_read_file when you only need import information — it is more structured and includes globals " +
		"that do not appear in the file source. " +
		"Global usings are found by scanning every source tree of the compilation: in a loaded MSBuild project that includes the " +
		"file the SDK generates for <ImplicitUsings> and <Using> items (obj/.../*.GlobalUsings.g.cs), so those appear; in an " +
		"AdhocWorkspace, which has no such file, only the global using directives written in source do.")]
	public async Task<object> GetUsings(
		[Description("Relative path to the C# file to inspect, e.g. 'Core/WindowTracker.cs'. Must exist in the compilation.")] string filePath,
		[Description(OptionalProjectPathDescription)] string? projectPath = null)
	{
		using var scope = BeginTool("roslyn_get_usings", filePath);
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return scope.Error(error!);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return scope.Error(rootError);
		
		var tree = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
		
		if(ambiguous.Length > 0)
			
			return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
		
		if(tree is null)
			
			return scope.Failed("file not found", new ErrorResult($"File '{filePath}' not found in the compilation."));
		
		var root = await tree.GetRootAsync();
		
		// Extract using directives from the file.
		UsingDirective[] usings = [..
			root.DescendantNodes()
				.OfType<UsingDirectiveSyntax>()
				.Select(u => new UsingDirective(
					Namespace: u.Name?.ToString(),
					Alias:     u.Alias?.Name.ToString()
				))
				.Where(u => u.Namespace is not null || u.Alias is not null)
		]
		;
		
		var globalUsings = await ExtractGlobalUsings(compilation);
		
		return scope.Outcome(filePath, new GetUsingsResult(
			Path.GetRelativePath(rootPath, tree.FilePath),
			usings,
			globalUsings)
		{
			Caution = AdhocCaution(projectPath)
		});
	}
	
	private static async Task<string[]> ExtractGlobalUsings(Compilation compilation)
	{
		// Global usings come from <Using> items in the project or ImplicitUsings. The SDK writes
		// them to a generated *.GlobalUsings.g.cs, which a loaded MSBuild project has as a syntax
		// tree of the compilation, so scanning every tree for global using directives finds them.
		var globalUsings = new HashSet<string>(StringComparer.Ordinal)
		;
		
		foreach(var tree in compilation.SyntaxTrees) {
			
			var root = await tree.GetRootAsync();
			
			foreach(var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>()) {
				
				if(u.GlobalKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.GlobalKeyword)
					&& u.Name is not null)
					globalUsings.Add(u.Name.ToString());
			}
		}
		
		return [.. globalUsings.Order()];
	}
	
	internal sealed record UsingDirective(string? Namespace, string? Alias);
}
