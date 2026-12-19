using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RoslynMcp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Rename;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class PreviewRenameTool : RoslynMcpTool
{
	readonly ApprovalStore approvals;
	
	public PreviewRenameTool(WorkspaceResolver workspace, ApprovalStore approvals, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache)
	{
		this.approvals = approvals;
	}
	
	[McpServerTool(Name = "roslyn_preview_rename", ReadOnly = true, Title = "Preview Rename", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to rename a symbol (type, method, field, property, parameter, or local) across all files before committing. " +
		"Returns a unified diff of every affected file plus a confirmation token — review the diff, then pass the token " +
		"to roslyn_apply_rename to commit or cancel. " +
		"This is step 1 of a two-step rename workflow; no files are written until roslyn_apply_rename is called. " +
		"Renames can affect dozens or hundreds of files — always preview before applying. " +
		"If the symbol was previously approved for the session, the token is pre-confirmed and the response message will say so. " +
		"Provide containingType when multiple symbols share the same name to avoid ambiguous matches, " +
		"or pass filePath+line (and optional column) to resolve the symbol at an exact source position — " +
		"the precise way to rename one specific overload, local, or parameter. " +
		"Ambiguous names never rename a first match: the call fails with a structured candidates list — " +
		"re-call with a candidate's containingType, or filePath + line. (If the server was started with " +
		"--elicit and the client supports MCP elicitation, the user is asked to pick instead.) " +
		"For direct text replacement without a review step, use roslyn_replace_in_file instead.")]
	public async Task<object> PreviewRename(
		[Description("Current symbol name to rename, e.g. 'WindowKey'. Use roslyn_get_type_members or roslyn_find_references to verify the exact name before renaming.")] string symbolName,
		[Description("New name for the symbol, e.g. 'WindowIdentity'. Must be a valid C# identifier.")] string newName,
		CancellationToken cancellationToken,
		McpServer server,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional containing type to narrow the search when multiple symbols share the same name, e.g. 'WindowTracker'.")] string? containingType = null,
		[Description("Optional relative file path for position-based resolution, e.g. 'Core/Foo.cs'. Required when line is specified.")] string? filePath = null,
		[Description("Optional 1-based line number. When > 0, resolves the symbol at filePath:line:column instead of by name.")] int line = 0,
		[Description("1-based column for position-based resolution. Default: 1.")] int column = 1)
	{
		using var scope = BeginTool("roslyn_preview_rename", $"{symbolName}→{newName}", new { containingType, line });
		
		if(!TryStripChatSymbolRef(ref symbolName, out var refError)             ||
		   !TryStripChatSymbolRef(ref newName,    out refError)                 ||
		   !TryStripChatSymbolRefOptional(ref containingType, out refError))
			
			return scope.Error(refError!);
		
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.All, filePath, server, cancellationToken);
		
		if(projectError is not null)
			
			return scope.Error(projectError);
		
		projectPath = resolvedProject;
		
		NoteSolutionEdge(projectPath, changes: true);
		
		// Use TryGetProject so symbol and solution both derive from the same workspace
		// snapshot — Renamer.RenameSymbolAsync requires the symbol to belong to the
		// solution it receives.
		if(!TryGetProject(projectPath, out var project, out var error))
			
			return scope.Failed("workspace error", new PreviewRenameResult(null, null, JsonSerializer.Serialize(error, RoslynMcpJson.Compact), false));
		
		var compilation = await project.GetCompilationAsync(cancellationToken);
		
		if(compilation is null)
			
			return scope.Failed("compilation unavailable", new PreviewRenameResult(
				null, null, "Compilation unavailable — the project may have unresolved references or errors.", false));
		
		if(line > 0 && filePath is null)
			
			return scope.Failed("filePath required", new PreviewRenameResult(
				null, null, "filePath is required when line is specified.", false));
		
		// Position (line > 0) pinpoints one symbol — the precise way to rename one overload,
		// local, or parameter. The compilation-based lookup keeps the symbol in this snapshot.
		ISymbol? symbol;
		
		if(line > 0) {
			
			if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
				
				return scope.Error(rootError);
			
			var tree = FindSyntaxTree(compilation, filePath!, projectPath, rootPath, out var ambiguous);
			
			if(ambiguous.Length > 0)
				
				return scope.Error(AmbiguousSourceFileError(filePath!, ambiguous));
			
			symbol = await FindSymbolAtPosition(compilation, tree, line, column, cancellationToken);
			
			// A column that misses the name (on 'var', on the indentation) resolved to another symbol or
			// none, and the name given says which one was meant: the identifier of that name on the line
			// is taken (#624). Only where every identifier of the name on the line is one symbol: in
			// 'left.Value = right.Value;' the name alone does not say which Value, and a rename of the
			// wrong one is written as surely as one of the right one.
			// Whether the column is on the name is a question about the text there, not about the name
			// of what it resolved to: 'var' in 'var String = ...' resolves to System.String. Each
			// identifier of the name is resolved by itself, never by the declaration around it: an
			// unbound name ('Missing()') would otherwise be the method it is called in.
			var named    = 0;
			var atColumn = symbol;
			var (onName, atName, onLine, candidates) = await NameOnLineAsync(compilation, tree, line, column, symbolName, cancellationToken);
			
			// What the name could have been, where it fits several overloads: the one meant is renamed by
			// its declaration.
			var couldBe = candidates.Length == 0 ? "" :
				" It could be any of: " + string.Join("; ", candidates.Select(candidate => $"'{candidate.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}'")) +
				"; pass the line and column of the declaration to rename."
			;
			
			// On the name itself, the name's own symbol: walking up from one that does not bind reached
			// the method it is in, and previewed a rename of that.
			if(onName && atName is null)
				
				return scope.Failed("unbound", new PreviewRenameResult(
					null, null,
					$"'{symbolName}' at {line}:{column} does not bind to a symbol (the code there does not compile, or names something that does not exist). " +
					"Only a symbol declared in the solution can be renamed." + couldBe,
					false
				));
			
			if(onName)
				symbol = atName;
			
			else if(onLine.Length > 0) {
				
				if(onLine.Any(entry => entry.Symbol is null))
					
					return scope.Failed("unbound on line", new PreviewRenameResult(
						null, null,
						$"Column {column} of line {line} is not on '{symbolName}', and '{symbolName}' on that line does not bind to a symbol " +
						"(the code there does not compile, or names something that does not exist). Pass the column of a name that binds, " +
						"or omit line to find the symbol by name." + couldBe,
						false
					));
				
				var distinct = onLine.DistinctBy(entry => entry.Symbol, SymbolEqualityComparer.Default).ToArray();
				
				if(distinct.Length > 1)
					
					return scope.Failed("ambiguous on line", new PreviewRenameResult(
						null, null,
						$"Column {column} of line {line} is not on '{symbolName}', and the line holds {distinct.Length} different symbols of that name: " +
						string.Join("; ", distinct.Select(entry => $"column {entry.Column}: '{entry.Symbol!.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}'")) +
						". Pass the column of the one to rename.",
						false
					));
				
				(named, symbol) = distinct[0];
			}
			
			// The line holds the name: either the column is on it, or it was taken from the line.
			var nameOnLine = onName || named > 0;
			
			// The line does not hold the name, so the position resolved to the declaration around
			// it. That is what a position inside a member is for, when the member is the symbol
			// named; any other symbol is not what was asked for (#639). A line number from before
			// an edit, off by one, previewed a rename of the class the field was in, across twenty
			// files and with a token to apply it. The nearest lines that hold the name are said,
			// since a line that moved is the usual cause. A symbol of a referenced assembly is
			// left to the refusal below, which says what cannot be renamed at all.
			if(!nameOnLine && symbol is not null && tree is not null && symbol.Locations.Any(l => l.IsInSource) && SimpleName(symbolName) is var sought && Renamed(symbol)?.Name != sought && symbol.Name != sought) {
				
				var lines = await LinesNamingAsync(tree, sought, line, cancellationToken);
				
				return scope.Failed("name not at position", new PreviewRenameResult(
					null, null,
					$"Line {line} does not hold '{sought}': the position {line}:{column} is in '{symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}', and nothing was previewed. " +
					(lines.Length > 0
						? $"In that file '{sought}' is on line {string.Join(", ", lines)}; a line number from before an edit may have moved. "
						: $"That file holds no identifier '{sought}'. ") +
					"Pass the line of the name, or omit line to find the symbol by name.",
					false
				));
			}
			
			// Roslyn's renamer throws for a symbol of a referenced assembly ('var' is System.String).
			if(symbol is not null && !symbol.Locations.Any(l => l.IsInSource)) {
				
				var what = $"'{symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}', declared in {symbol.ContainingAssembly?.Name ?? "a referenced assembly"}";
				
				return scope.Failed("not in source", new PreviewRenameResult(
					null, null,
					(nameOnLine
						? $"'{symbolName}' on line {line} is {what}, not in source. "
						: $"The position {line}:{column} is on {what}, not in source, and no identifier '{symbolName}' is on line {line}. ") +
					"Only a symbol declared in the solution can be renamed: pass the column of the name to rename, or omit line to find the symbol by name.",
					false
				));
			}
			
			// The diff renames another symbol than the column was on, which the answer says. After the
			// check above, so that a refusal does not say a symbol was taken.
			if(named > 0 && named != column)
				scope.AddCaution($"Column {column} of line {line} is on {(atColumn is null ? "no symbol" : $"'{atColumn.Name}'")}; '{symbolName}' at column {named} was taken.");
		}
		else {
			
			// Renaming the wrong symbol mutates code silently — never fall back to a first match.
			// On ambiguity, fail with a structured candidate list so the agent retries with
			// containingType or filePath+line on its own; interrupting the user with an
			// interactive picker is a server-level opt-in (--elicit / ROSLYNMCP_ELICIT / project-local .madq_roslynmcp.json).
			var candidates = FindSymbols(compilation, symbolName, containingType);
			
			symbol = candidates.Length == 1 ? candidates[0] : null;
			
			if(candidates.Length > 1) {
				
				if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
					
					return scope.Error(rootError);
				
				if(ProjectConfig.EffectiveElicit(WalkRootOf(rootPath), logger))
					symbol = await TryElicitSymbolChoice(server, candidates, symbolName, rootPath, cancellationToken);
				
				if(symbol is null)
					
					return scope.Failed("ambiguous symbol", AmbiguousSymbolError(candidates, symbolName, rootPath));
			}
		}
		
		if(symbol is null)
			
			return scope.Failed("symbol not found", new PreviewRenameResult(
				null, null,
				$"Symbol '{symbolName}' not found. {WithLoadProblem(SymbolNotFoundHint, projectPath)}",
				false
			));
		
		// symbol and solution are from the same snapshot — no stale-ref risk.
		var solution   = project.Solution
		;
		var symbolKey  = SymbolKey(symbol);
		var fileRename = ComputeFileRename(symbol, newName);
		
		var newSolution = await SolutionDiff.KeepBlankLinesAsync(solution,
			await Renamer.RenameSymbolAsync(solution, symbol, new SymbolRenameOptions { RenameFile = false }, newName, cancellationToken), cancellationToken);
		
		IReadOnlyDictionary<string, PreviewFileState> fileStates
		;
		
		try {
			
			fileStates = await PreviewFileStateBuilder.BuildAsync(solution, newSolution, cancellationToken);
		}
		catch(Exception ex) when(ex is UnsupportedFileEncodingException or DecoderFallbackException or EncoderFallbackException) {
			
			return scope.Failed("unsupported file encoding", new PreviewRenameResult(
				null, null, $"{ex.Message} No approval token was created.", false));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return scope.Failed("preview file state changed", new PreviewRenameResult(
				null, null,
				$"Could not capture a safe file state for this preview: {ex.Message} Re-run roslyn_preview_rename.",
				false));
		}
		
		// A change that proposes different contents for two documents that are one file on disk
		// can never be applied, so it gets no token (#338).
		if(await PhysicalSolutionApplier.FindTargetConflictAsync(solution, newSolution, fileStates, workspace.GetSecurityBoundary(projectPath), cancellationToken) is { } conflict)
			
			return scope.Failed("conflicting link contents", new PreviewRenameResult(
				null, null, $"This rename cannot be applied: {conflict} No approval token was created.", false));
		
		if(!TryResolveWorkspaceInfo(projectPath, out var workspaceRoot, out var isMSBuild, out var csprojPath, out var wsInfoError))
			
			return scope.Error(wsInfoError);
		
		var diff             = await SolutionDiff.BuildAsync(solution, newSolution, workspaceRoot, cancellationToken);
		var workspaceBinding = WorkspaceBinding.Create(WalkRootOf(workspaceRoot), isMSBuild, csprojPath);
		var token        = approvals.Register(solution, newSolution, symbolKey, ApprovalWorkflow.Rename, fileRename, fileStates, workspaceBinding);
		var preConfirmed = approvals.IsSessionApproved(symbolKey);
		
		NoteIncompleteLoad(projectPath, changes: true);
		
		return scope.Outcome("preview ready", new PreviewRenameResult(token, null,
			preConfirmed
				? $"Pre-confirmed. Call roslyn_apply_rename with token '{token}' and approval 'y' or 'session'."
				: $"Review the diff below, then call roslyn_apply_rename with token '{token}' and approval 'y' or 'session'.",
			preConfirmed
		), diff);
	}
	
	/// <summary>
	///     Whether the token at the column is the identifier <paramref name="name"/>, and each identifier of
	///     that name on the line with its 1-based column and the symbol it is: the one it declares where it
	///     is a declaration's name, else the one it refers to, and null where it binds to nothing. Never the
	///     declaration around it, which <see cref="RoslynMcpTool.FindSymbolAtPosition"/> walks up to.
	/// </summary>
	private static async Task<(bool OnName, ISymbol? AtName, (int Column, ISymbol? Symbol)[] OnLine, ISymbol[] Candidates)> NameOnLineAsync(
		Compilation compilation, SyntaxTree? tree, int line, int column, string name, CancellationToken cancellationToken)
	{
		if(tree is null || string.IsNullOrEmpty(name))
			
			return (false, null, [], []);
		
		var text = await tree.GetTextAsync(cancellationToken);
		
		if(line < 1 || line > text.Lines.Count)
			
			return (false, null, [], []);
		
		var span   = text.Lines[line - 1].Span;
		var root   = await tree.GetRootAsync(cancellationToken);
		var model  = compilation.GetSemanticModel(tree);
		var at     = span.Start + column - 1;
		var onName = false;
		var onLine = new List<(int Column, ISymbol? Symbol)>();
		
		ISymbol? atName = null;
		var candidates  = new List<ISymbol>();
		
		foreach(var token in root.DescendantTokens(span)) {
			
			if(!token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken) || token.ValueText != name || !span.Contains(token.SpanStart))
				continue;
			
			// An identifier whose parent is a declaration is that declaration's name.
			// An alias's name is an IdentifierName inside the using directive's 'Alias =', which binds to
			// nothing: the alias is the directive's declared symbol.
			var node     = token.Parent is { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.NameEqualsSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax directive } }
				? directive
				: token.Parent!
			;
			var declared = model.GetDeclaredSymbol(node, cancellationToken);
			var info     = declared is null ? model.GetSymbolInfo(node, cancellationToken) : default;
			
			// Only a name that binds counts. A call that fits several overloads ('Amb(1, 1)') has candidates
			// and no symbol, and taking one of them renamed an overload the code does not call.
			// A use of an alias ('Text name') binds to the type it names; the name written is the alias's.
			var alias    = declared is null && node is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax identifier ? model.GetAliasInfo(identifier, cancellationToken) : null;
			var symbol   = Renamed(declared ?? alias ?? info.Symbol);
			
			if(symbol is null)
				candidates.AddRange(info.CandidateSymbols);
			
			if(token.Span.Contains(at))
				(onName, atName) = (true, symbol);
			
			onLine.Add((token.SpanStart - span.Start + 1, symbol));
		}
		
		return (onName, atName, [.. onLine], [.. candidates.Distinct(SymbolEqualityComparer.Default)]);
	}
	
	// The identifier a name as given ends in: without '@', the types before a dot, and type arguments.
	static string SimpleName(string name)
	{
		var generic = name.IndexOf('<');
		var simple  = generic < 0 ? name : name[..generic];
		
		return simple[(simple.LastIndexOf('.') + 1)..].TrimStart('@').Trim();
	}
	
	// The lines of a file that hold an identifier of the name, the three nearest to a line, in order.
	static async Task<int[]> LinesNamingAsync(SyntaxTree tree, string name, int line, CancellationToken cancellationToken)
	{
		var root  = await tree.GetRootAsync(cancellationToken);
		var text  = await tree.GetTextAsync(cancellationToken);
		var lines = new SortedSet<int>();
		
		foreach(var token in root.DescendantTokens())
			if(token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken) && token.ValueText == name)
				lines.Add(text.Lines.GetLineFromPosition(token.SpanStart).LineNumber + 1);
		
		return [.. lines.OrderBy(held => Math.Abs(held - line)).Take(3).Order()];
	}
	
	/// <summary>
	///     The symbol a rename of <paramref name="symbol"/> renames, so that two identifiers of one name
	///     that are one rename count as one symbol: a constructor or finalizer is its type's name
	///     (<c>class Foo { Foo() { } }</c>), a constructed generic method or type its definition
	///     (<c>Id&lt;int&gt;(1)</c> beside <c>Id&lt;T&gt;</c>), an extension method called as one its declaration.
	/// </summary>
	private static ISymbol? Renamed(ISymbol? symbol) => symbol switch {
		IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor } method => method.ContainingType.OriginalDefinition,
		IMethodSymbol method => (method.ReducedFrom ?? method).OriginalDefinition,
		null                 => null,
		_                    => symbol.OriginalDefinition,
	};
	
	/// <summary>
	///     Returns the file rename plan for a symbol if the current file stem matches the symbol's
	///     declared name. Only applies to non-nested named types in a single source file.
	/// </summary>
	private static (string OldPath, string NewPath)? ComputeFileRename(ISymbol symbol, string newName)
	{
		// Only top-level named types can trigger a file rename.
		if(symbol is not INamedTypeSymbol { ContainingType: null })
			
			return null;
		
		// Partial types span multiple files — renaming any single file is ambiguous.
		var sourceLocs = symbol.Locations.Where(l => l.IsInSource).ToArray()
		;
		
		if(sourceLocs.Length != 1)
			
			return null;
		
		var path = sourceLocs[0].SourceTree?.FilePath;
		
		if(path is null)
			
			return null;
		
		// Only rename if the file stem exactly matches the type's current name.
		var stem = Path.GetFileNameWithoutExtension(path)
		;
		
		if(!string.Equals(stem, symbol.Name, StringComparison.Ordinal))
			
			return null;
		
		var dir     = Path.GetDirectoryName(path)!;
		var ext     = Path.GetExtension(path);
		var newPath = Path.Combine(dir, newName + ext);
		
		// Guard: already identical (shouldn't happen in practice, but be safe).
		if(string.Equals(path, newPath, StringComparison.Ordinal))
			
			return null;
		
		return (path, newPath);
	}
	
	private static string SymbolKey(ISymbol symbol)
	{
		var container = symbol.ContainingType?.ToDisplayString() ?? symbol.ContainingNamespace?.ToDisplayString();
		
		if(symbol is IMethodSymbol method) {
			
			var parameters = string.Join(",", method.Parameters.Select(p => p.Type.ToDisplayString()));
			
			return $"{container}::{method.Name}({parameters})";
		}
		
		return $"{container}::{symbol.Name}";
	}
}

// Diff is never set: the diff follows this record as raw text, where it is not escaped (#491).
// The property stays so that an answer without a preview reads as it did.
internal sealed record PreviewRenameResult(
	string? Token,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Diff,
	string  Message,
	bool    PreConfirmed
) : ToolResult;
