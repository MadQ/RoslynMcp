using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed partial class CheckSyntaxTool : RoslynMcpTool
{
	public CheckSyntaxTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache)
		: base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_check_syntax", ReadOnly = true, Title = "Check Syntax", OpenWorld = false, Idempotent = true)]
	[Description(
		"Call this BEFORE roslyn_replace_in_code or roslyn_write_file to catch syntax (and optionally semantic) " +
		"errors in a C# snippet without touching disk — saves a write round-trip on bad code. " +
		"Returns valid (bool), error_count, warning_count, and items with line, column, code, and message. " +
		"Line numbers correspond to positions in the original snippet (not the wrapped source). " +
		"By default (wrapInClass: true), the snippet is wrapped in a dummy class so member declarations " +
		"and method bodies are valid inputs without a surrounding class. " +
		"Pass wrapInClass: false when the snippet is a complete class, namespace, or compilation unit, " +
		"or when it contains using directives or namespace declarations (which are invalid inside a class body). " +
		"By default (includeSemantics: false), only syntax is checked — fast, no workspace loaded. " +
		"Set includeSemantics: true to use the full project compilation so the snippet is checked against " +
		"project-defined types, global usings, and all referenced assemblies. " +
		"With includeSemantics and filePath, the snippet is checked as if it were pasted into that file, which is not written: " +
		"the file's using directives, aliases and namespace apply, and members go into the file's type, so its private members " +
		"resolve too (containingType picks the type of a file that has several; without it such a file answers containing_type_needed " +
		"with the types). A member the file's type already has (a method of the same parameter types, anything else of the same name) " +
		"is replaced by the snippet's, so a rewrite of an existing member is checked as the edit would leave it; replaced names them. " +
		"With wrapInClass: false, types go at the end of the file's namespace and replace types of their name, and a snippet " +
		"with using directives or a namespace is checked as the whole file. placed_in says where the snippet went. " +
		"A semantic check needs one project: where the default " +
		"workspace is a solution, pass projectPath (a .csproj) or filePath, a source file of the project the snippet " +
		"belongs to; otherwise the answer is solution_needs_project with the projects to choose from.")]
	public object CheckSyntax(
		[Description("The C# code snippet to validate.")] string code,
		CancellationToken cancellationToken,
		[Description("When true (default), wraps the snippet in a dummy class so member declarations and method bodies are valid inputs; with includeSemantics and filePath, the snippet goes into the file's type instead. Set to false when the snippet is a complete class, namespace, or compilation unit, or when it contains using directives or namespace declarations (which are invalid inside a class body).")] bool wrapInClass = true,
		[Description("When false (default), only syntax is checked — fast, no workspace loaded. When true, the full project compilation is used so the snippet is validated against project-defined types, global usings, and referenced assemblies.")] bool includeSemantics = false,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("With includeSemantics: a source file of the project the snippet belongs to, e.g. 'Core/Foo.cs'. The snippet is checked as if it were pasted into it (its usings, namespace and type apply), and the file names the project when projectPath is omitted or is a solution. Ignored without includeSemantics.")] string? filePath = null,
		[Description("With includeSemantics and filePath: the type of the file the snippet's members go into, by name ('Foo'), with the types around it ('Outer.Inner') or with its namespace. Needed only when the file declares several types. Default: the file's one type.")] string? containingType = null)
	{
		using var scope = BeginTool("roslyn_check_syntax", filePath, new { wrapInClass, includeSemantics, containingType });
		
		// Wrap in a dummy class so the parser accepts method bodies and member declarations without
		// requiring the caller to supply boilerplate. The offset is exactly one header line.
		var source = wrapInClass
			? $"class __CheckSyntax__ {{\n{code}\n}}"
			: code
		;
		
		Diagnostic[]     diagnostics;
		LinePositionSpan snippet;
		string?          placedIn = null;
		string[]?        replaced = null;
		var              cautions = new List<string>();
		
		if(includeSemantics) {
			
			// A snippet names no symbol, so nothing but a file says which project of a solution it
			// is to be checked against. With neither a project nor a file, a default workspace that
			// is one project is that project, and a solution is answered by the guard below:
			// solution_needs_project, with the projects to choose from and filePath as the way out.
			if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
				
				return scope.Error(projectError);
			
			if(!TryGetCompilation(projectPath, out var compilation, out var error))
				
				return scope.Error(error!);
			
			Compilation check;
			SyntaxTree  tree;
			TextSpan    span;
			SyntaxTree? original = null;
			
			if(!string.IsNullOrWhiteSpace(filePath)) {
				
				if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
					
					return scope.Error(rootError);
				
				var file = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
				
				if(ambiguous.Length > 0)
					
					return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
				
				if(file is null)
					
					return scope.Failed("file not found", NotInCompilationError(filePath, rootPath));
				
				if(Placement.Place(compilation, file, code, wrapInClass, containingType, out var candidates, out var unmatched, cancellationToken) is not { } placed)
					
					return scope.Error(TypeChoiceError(filePath, rootPath, file, containingType, candidates, unmatched));
				
				(check, tree, span, placedIn, replaced, original) = (placed.Compilation, placed.Tree, placed.Snippet, placed.Where, placed.Replaced, file);
				
				// A name the snippet would have replaced but for a part below its place in the file. The
				// compiler reports the duplicate on the later declaration, outside the snippet, so the
				// answer can be valid while the file would declare the member twice.
				if(placed.Kept.Length > 0)
					cautions.Add($"Not replaced, as declared below the snippet's place in the file: {string.Join(", ", placed.Kept)}. The file holds that declaration as well; an edit that adds the snippet beside it declares it twice.");
			}
			else {
				
				// Mirror the project's parse options so the snippet is checked with the same language
				// version, preprocessor symbols, and nullable context as the rest of the project.
				var parseOptions = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions
					?? new CSharpParseOptions(LanguageVersion.Preview)
				;
				
				// Added to the project compilation so project-defined types and global usings are
				// visible: far fewer false CS0246/CS0103 positives than a compilation built from
				// references alone.
				tree  = CSharpSyntaxTree.ParseText(source, parseOptions);
				check = compilation.AddSyntaxTrees(tree);
				span  = wrapInClass ? new TextSpan(source.IndexOf('\n') + 1, code.Length) : new TextSpan(0, code.Length);
			}
			
			// The snippet's own findings only, asked of its one tree: the rest of the project is not
			// diagnosed, and its findings are not the snippet's. What the snippet causes can be
			// reported outside it, an unclosed brace at the end of the file, a struct's field
			// initializer on the struct (CS8983), so every finding of the tree that the file did not
			// have counts. A snippet that is the whole file has nothing of the file's to compare with.
			IEnumerable<Diagnostic>? before = original is null || span.Length == tree.Length
				? null
				: compilation.GetSemanticModel(original).GetDiagnostics(null, cancellationToken)
			;
			
			snippet     = tree.GetText(cancellationToken).Lines.GetLinePositionSpan(span);
			diagnostics = [..Added(check.GetSemanticModel(tree).GetDiagnostics(null, cancellationToken), before, span)
				.Where(d => d.Location.IsInSource && d.Location.SourceTree == tree && d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
				.OrderBy(d => d.Location.SourceSpan.Start)
			];
			
			if(replaced is { Length: > 0 })
				scope.Record($"replaced {replaced.Length} declaration(s)");
			
			if(placedIn is not null)
				scope.Record($"placed in {placedIn}");
		}
		else {
			
			var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
			
			snippet     = tree.GetText().Lines.GetLinePositionSpan(wrapInClass ? new TextSpan(source.IndexOf('\n') + 1, code.Length) : new TextSpan(0, code.Length));
			diagnostics = [..tree.GetDiagnostics()
				.Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
			]
			;
		}
		
		if(!string.IsNullOrWhiteSpace(containingType) && !(includeSemantics && !string.IsNullOrWhiteSpace(filePath) && wrapInClass))
			cautions.Add("containingType was not used: it picks the type of filePath that the snippet's members go into, with includeSemantics and wrapInClass: true.");
		
		var items      = Array.ConvertAll(diagnostics, d => ToItem(d, snippet));
		var errorCount = Array.FindAll(items, i => i.Severity == "error").Length;
		var warnCount  = Array.FindAll(items, i => i.Severity == "warning").Length;
		var valid      = errorCount == 0;
		var summary    = valid
			? "valid"
			: $"{errorCount} error(s), {warnCount} warning(s)"
		;
		
		return scope.Outcome(summary, new CheckSyntaxResult(valid, errorCount, warnCount, items) {
			PlacedIn = placedIn,
			Replaced = replaced is { Length: > 0 } ? replaced : null,
			Caution  = cautions.Count > 0 ? string.Join(" ", cautions) : null,
		});
	}
	
	/// <summary>
	///     The answer for a file whose type the snippet's members cannot go in without a choice: the
	///     types of the file (those a name matched, when it matched several), each with the name that
	///     picks it.
	/// </summary>
	static AmbiguousSymbolResult TypeChoiceError(string filePath, string rootPath, SyntaxTree file, string? containingType, Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax[] candidates, bool unmatched)
	{
		var relative = file.FilePath is { Length: > 0 } path ? Path.GetRelativePath(rootPath, path) : filePath;
		var picks    = Placement.Selectors(candidates);
		SymbolCandidate[] listed = [..candidates.Select((type, i) => new SymbolCandidate(
			Symbol:         type.Identifier.ValueText,
			Kind:           Placement.Kind(type),
			ContainingType: picks[i],
			FilePath:       relative,
			Line:           type.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1
		))];
		
		return unmatched
			? new AmbiguousSymbolResult("containing_type_not_found", listed,
				listed.Length == 0
					? $"'{relative}' declares no class, struct, interface or record for '{containingType}' to name; omit containingType to check the snippet in a class of its own, in the file's namespace."
					: $"No type of '{relative}' is named '{containingType}'. Pass one of the candidates' containingType.")
			: new AmbiguousSymbolResult("containing_type_needed", listed,
				containingType is null
					? $"'{relative}' declares several types. Pass containingType: one of the candidates' containingType."
					: $"Several types of '{relative}' are named '{containingType}'. Pass one of the candidates' containingType.")
		;
	}
	
	// Positions map back to the snippet: lines counted from its first, and columns on that first line
	// from where it starts. A finding outside the snippet that the snippet caused (an unclosed brace
	// reported at the end of the file) is put at the snippet's nearest end.
	private static DiagnosticItem ToItem(Diagnostic d, LinePositionSpan snippet)
	{
		var at = d.Location.GetLineSpan().StartLinePosition;
		
		if(at < snippet.Start)
			at = snippet.Start;
		else if(at > snippet.End)
			at = snippet.End;
		
		var line      = at.Line - snippet.Start.Line + 1; // 1-indexed
		var character = at.Line == snippet.Start.Line ? at.Character - snippet.Start.Character : at.Character;
		
		return new DiagnosticItem(
			Code:     d.Id,
			Severity: d.Severity.ToString().ToLowerInvariant(),
			File:     null,
			Line:     line,
			Column:   character + 1,
			Message:  d.GetMessage()
		);
	}

	/// <summary>
	///     Every finding inside the snippet, and the findings outside it that the file it was made
	///     from did not have, compared by code and message, as many of each as are new. A finding
	///     inside is never matched with the file's: a snippet that rewrites a broken member has the
	///     member's error too, and is not valid for the file having had it.
	/// </summary>
	private static Diagnostic[] Added(IEnumerable<Diagnostic> checkedTree, IEnumerable<Diagnostic>? before, TextSpan snippet)
	{
		var had = new Dictionary<(string, string), int>();
		
		foreach(var d in before ?? [])
			had[(d.Id, d.GetMessage())] = had.GetValueOrDefault((d.Id, d.GetMessage())) + 1;
		
		var added = new List<Diagnostic>();
		
		foreach(var d in checkedTree) {
			
			var key = (d.Id, d.GetMessage());
			
			if(!snippet.IntersectsWith(d.Location.SourceSpan) && had.GetValueOrDefault(key) is > 0 and var count)
				had[key] = count - 1;
			else
				added.Add(d);
		}
		
		return [..added];
	}
}
