using System.ComponentModel;
using System.Text;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class PreviewRefactoringTool : RefactoringToolBase
{
	readonly ApprovalStore approvals;
	
	public PreviewRefactoringTool(WorkspaceResolver workspace, ApprovalStore approvals, CodeActionHost codeActionHost, FileLogger logger, PaginationCache paginationCache)
		: base(workspace, codeActionHost, logger, paginationCache)
	{
		this.approvals = approvals;
	}
	/// <summary>
	///     The actions a name stands for, by the closest reading that finds any: the title itself,
	///     a title that contains the name, and last every word of the name somewhere in the title,
	///     the provider or its export name. A title often holds a name of the code ("Move type to
	///     Foo.cs"), which is what the last reading is for: "move type to file" finds it by the
	///     provider's export name.
	/// </summary>
	internal static RefactoringActionChoice[] Named(RefactoringActionChoice[] choices, string name)
	{
		const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
		
		name = name.Trim();
		
		RefactoringActionChoice[] exact = [..choices.Where(choice => choice.Title.Equals(name, ignoreCase))];
		
		if(exact.Length > 0)
			return exact;
		
		RefactoringActionChoice[] containing = [..choices.Where(choice => choice.Title.Contains(name, ignoreCase))];
		
		// Several titles that begin alike up to the name are one action and its variants ("Introduce
		// local for 'x'", "Introduce local for all occurrences of 'x'"): the shortest is the plain one.
		if(containing.Length > 1) {
			
			string Lead(RefactoringActionChoice choice) => choice.Title[..choice.Title.IndexOf(name, ignoreCase)];
			
			var shortest = containing.Min(choice => choice.Title.Length);
			
			RefactoringActionChoice[] plain = [..containing.Where(choice => choice.Title.Length == shortest)];
			
			// A variant says what the plain action says and more: the plain title's words are in
			// it, in their order. "Extract method" and "Extract local function" are two actions.
			bool Extends(RefactoringActionChoice variant, RefactoringActionChoice of)
			{
				var rest = variant.Title.Split(' ').AsEnumerable();
				
				foreach(var word in of.Title.Split(' ')) {
					
					rest = rest.SkipWhile(other => !other.Equals(word, ignoreCase));
					
					if(!rest.Any())
						return false;
					
					rest = rest.Skip(1);
				}
				
				return true;
			}
			
			if(plain.Length == 1 && containing.All(choice => Lead(choice).Equals(Lead(plain[0]), ignoreCase) && Extends(choice, plain[0])))
				return plain;
		}
		
		if(containing.Length > 0)
			return containing;
		
		// A provider's name is words without spaces ("MoveType"), which count in a title one by one.
		string[] words = [..name.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries)
			.SelectMany(word => System.Text.RegularExpressions.Regex.Split(word, "(?<=[a-z0-9])(?=[A-Z])"))];
		
		RefactoringActionChoice[] loose = [..choices.Where(choice => {
			
			// The export name is written with spaces ("Move Type To File"), the provider without.
			var spaced = $"{choice.Title} {choice.Provider} {choice.ExportName}";
			var joined = spaced.Replace(" ", "");
			
			return words.All(word => spaced.Contains(word, ignoreCase)) || joined.Contains(name.Replace(" ", ""), ignoreCase);
		})];
		
		// One provider offers several actions ("Move type to Foo.cs", "Rename file to Foo.cs"), and
		// its name fits all of them: the title that holds most of the words is the one meant.
		int InTitle(RefactoringActionChoice choice) => words.Count(word => choice.Title.Contains(word, ignoreCase));
		
		var most = loose.Length == 0 ? 0 : loose.Max(InTitle);
		
		return [..loose.Where(choice => InTitle(choice) == most)];
	}
	
	
	[McpServerTool(Name = "roslyn_preview_refactoring", ReadOnly = true, Title = "Preview Refactoring", OpenWorld = false)]
	[Description(
		"Computes one refactoring at a file location and returns a unified diff plus an approval token; files it would create or " +
		"delete are named. Nothing is written until roslyn_apply_refactoring is called with the token. Name the refactoring with " +
		"action ('Extract method', 'Move type to file', 'Invert if', 'Introduce local'): no roslyn_list_refactorings call is needed " +
		"first, and a name that fits no action or several is answered with the actions that apply at the location, to pick from. " +
		"Or pass actionIndex, the index from roslyn_list_refactorings for the same location. The result echoes the action's title " +
		"and provider so a mismatch is visible. A caret is enough for most actions; Extract method and Introduce local take a " +
		"selection (endLine, endColumn). A refactoring may modify " +
		"existing in-workspace source and create or delete .cs files inside the workspace; one that renames or moves a file, changes " +
		"the project, or needs a dialog is refused with a structured error.")]
	public async Task<object> PreviewRefactoring(
		[Description("Relative or absolute path to the C# file.")] string filePath,
		[Description("1-based line of the caret, or of the start of the selection — the same location given to roslyn_list_refactorings.")] int line,
		[Description("1-based column of the caret, or of the start of the selection.")] int column,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Zero-based index of the action in the roslyn_list_refactorings result for the same location. Wins over action when both are given.")] int? actionIndex = null,
		[Description("The refactoring by name, in place of actionIndex: its title or part of it ('Extract method'), or its provider ('MoveType', 'InvertIf'). Case is ignored. It must fit exactly one action at the location.")] string? action = null,
		[Description("1-based line where the selection ends. Omit for a caret.")] int? endLine = null,
		[Description("1-based column where the selection ends. With endLine but no endColumn, the selection runs to the end of endLine.")] int? endColumn = null)
	{
		using var scope = BeginTool("roslyn_preview_refactoring", filePath, new { line, column, endLine, endColumn, actionIndex, action });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		var (target, error) = await LocateAsync(projectPath, filePath, line, column, endLine, endColumn, cancellationToken);
		
		if(target is null)
			return scope.Error(error!);
		
		var query = await codeActionHost.GetRefactoringsAsync(target.Document, target.Span, cancellationToken);
		
		if(!query.Settings.Enabled)
			return scope.Error(ProvidersDisabled());
		
		var choices = query.Actions.Select(Choice).ToArray();
		
		if(choices.Length == 0)
			return scope.Failed("no refactoring here", new PreviewRefactoringResult(
				null, null, null, $"No refactoring applies at this location. {LocationHint}", actionIndex is null ? "no refactoring here" : "invalid action index") { Actions = choices });
		
		int index;
		
		if(actionIndex is { } given) {
			
			if(given < 0 || given >= choices.Length)
				return scope.Failed("invalid action index", new PreviewRefactoringResult(
					null, null, null,
					$"actionIndex must be between 0 and {choices.Length - 1}; the choices for this location are listed under actions.",
					"invalid action index") { Actions = choices });
			
			index = given;
		}
		else {
			
			// By name, the list call is not needed (#442): three calls for one refactoring were
			// one more than a rename takes, and rename is the two-step tool agents reach for.
			var named = string.IsNullOrWhiteSpace(action) ? [] : Named(choices, action);
			var code  = string.IsNullOrWhiteSpace(action) ? "no action named" : named.Length == 0 ? "no action of that name" : "several actions of that name";
			
			if(named.Length != 1)
				return scope.Failed(code, new PreviewRefactoringResult(
					null, null, null,
					string.IsNullOrWhiteSpace(action)
						? "Name the refactoring with action (its title or part of it) or with actionIndex; the ones that apply at this location are listed under actions."
						: named.Length == 0
							? $"No refactoring at this location fits '{action}'; the ones that apply here are listed under actions. {LocationHint}"
							: $"'{action}' fits {named.Length} refactorings at this location, listed under actions: pass the whole title of one, or its index as actionIndex.",
					code) { Actions = named.Length == 0 ? choices : named });
			
			index = named[0].Index;
			scope.Record($"by name '{action}'");
		}
		
		var selected     = query.Actions[index];
		var choice       = choices[index];
		var baseSolution = target.Document.Project.Solution;
		Solution newSolution;
		
		try {
			
			newSolution = await SolutionDiff.KeepBlankLinesAsync(baseSolution, await CodeActionOperations.GetChangedSolutionAsync(selected.Action, cancellationToken), cancellationToken);
		}
		catch(UnsupportedCodeActionOperationException ex) {
			
			return scope.Failed("unsupported operation shape", new PreviewRefactoringResult(
				null, null, choice, ex.Message, "unsupported operation shape"));
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			return scope.Failed("code action calculation failed", new PreviewRefactoringResult(
				null, null, choice,
				$"Refactoring '{selected.Title}' ({selected.Provider}) failed while calculating its changes: {ex.GetType().Name}: {ex.Message}",
				"code action calculation failed"));
		}
		
		ValidatedChanges changes;
		
		try {
			
			changes = await CodeActionChangeValidator.ValidateAsync(baseSolution, newSolution, target.RootPath, target.Boundary, cancellationToken);
		}
		catch(UnsupportedCodeActionChangeException ex) {
			
			return scope.Failed("unsupported refactoring change", new PreviewRefactoringResult(
				null, null, choice, ex.Message, "unsupported refactoring change"));
		}
		
		var diff = await SolutionDiff.BuildAsync(baseSolution, newSolution, target.RootPath, cancellationToken);
		
		if(diff == "(no changes)")
			return scope.Failed("no changes", new PreviewRefactoringResult(
				null, diff, choice, "The refactoring completed but produced no file changes.", "no changes"));
		
		var relativeFile = TryMakeRelative(target.FullPath, target.RootPath) ?? target.FullPath;
		var operationKey = $"refactoring:{selected.Provider}:{selected.EquivalenceKey ?? selected.Title}:{relativeFile}:{target.Span.Start}-{target.Span.End}";
		IReadOnlyDictionary<string, PreviewFileState> fileStates;
		
		try {
			
			fileStates = await PreviewFileStateBuilder.BuildAsync(baseSolution, newSolution, cancellationToken);
		}
		catch(Exception ex) when(ex is UnsupportedFileEncodingException or DecoderFallbackException or EncoderFallbackException) {
			
			return scope.Failed("unsupported file encoding", new PreviewRefactoringResult(
				null, diff, choice, $"{ex.Message} No approval token was created.", "unsupported file encoding"));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return scope.Failed("preview file state changed", new PreviewRefactoringResult(
				null, diff, choice,
				$"Could not capture a safe file state for this preview: {ex.Message} Re-run roslyn_preview_refactoring.",
				"preview file state changed"));
		}
		
		// A change that proposes different contents for two documents that are one file on disk
		// can never be applied, so it gets no token (#338).
		if(await PhysicalSolutionApplier.FindTargetConflictAsync(baseSolution, newSolution, fileStates, target.Boundary, cancellationToken) is { } conflict)
			return scope.Failed("conflicting link contents", new PreviewRefactoringResult(
				null, diff, choice, $"This refactoring cannot be applied: {conflict} No approval token was created.", "conflicting link contents"));
		
		if(!TryResolveWorkspaceInfo(projectPath, out var workspaceRoot, out var isMSBuild, out var csprojPath, out var workspaceInfoError))
			
			return scope.Error(workspaceInfoError);
		
		var workspaceBinding = WorkspaceBinding.Create(WalkRootOf(workspaceRoot), isMSBuild, csprojPath);
		var token            = approvals.Register(baseSolution, newSolution, operationKey, ApprovalWorkflow.Refactoring, null, fileStates, workspaceBinding);
		
		return scope.Outcome($"preview ready: {choice.Title}", new PreviewRefactoringResult(
			token,
			null,
			choice,
			$"Review the diff below, then call roslyn_apply_refactoring with token '{token}' and approval 'y' or 'n'.",
			null)
		{
			CreatedFiles = changes.CreatedFiles.IsEmpty ? null : [..changes.CreatedFiles.Select(path => TryMakeRelative(path, target.RootPath) ?? path)],
			DeletedFiles = changes.DeletedFiles.IsEmpty ? null : [..changes.DeletedFiles.Select(path => TryMakeRelative(path, target.RootPath) ?? path)],
			Caution      = AdhocCaution(projectPath),
		}, diff);
	}
}
