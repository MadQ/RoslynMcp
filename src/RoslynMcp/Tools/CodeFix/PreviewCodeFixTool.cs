using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class PreviewCodeFixTool : RoslynMcpTool
{
	readonly ApprovalStore  approvals;
	readonly CodeActionHost codeActionHost;
	
	public PreviewCodeFixTool(WorkspaceResolver workspace, ApprovalStore approvals, CodeActionHost codeActionHost, FileLogger logger, PaginationCache paginationCache)
		: base(workspace, logger, paginationCache)
	{
		this.approvals      = approvals;
		this.codeActionHost = codeActionHost;
	}
	
	[McpServerTool(Name = "roslyn_preview_code_fix", ReadOnly = true, Title = "Preview Code Fix", OpenWorld = false)]
	[Description(
		"Preview the code fixes offered for a single diagnostic at a file location: Roslyn's own fixers, the fixers of the " +
		"project's analyzer packages, the server's bundled ones, and any providers the server is configured with. " +
		"Returns the available action choices when more than one fix exists, or a unified diff plus a token for the selected fix. " +
		"This is step 1 of a two-step workflow; no files are written until roslyn_apply_code_fix is called. " +
		"A fix may modify existing in-workspace text documents (.cs source, declared AdditionalFiles items, analyzer config) " +
		"and create or delete .cs source files inside the workspace; adding or removing other files, moving files, external " +
		"or linked files, project-system changes, and FixAll are rejected. Fixes offered that cannot run here (one that needs " +
		"a dialog for its options, one that changes more than documents) are listed under unavailable with the reason. " +
		"An answer without a fix says what may explain " +
		"the missing fixer: the message names the switches that are off for the project, and providerProblems names the " +
		"provider sources that failed to load or that this workspace cannot have. For a refactoring that is not tied to a " +
		"diagnostic, use roslyn_list_refactorings.")]
	public async Task<object> PreviewCodeFix(
		[Description("Relative or absolute path to the C# file containing the diagnostic.")] string filePath,
		[Description("1-based line number near or inside the diagnostic span.")] int line,
		[Description("1-based column number near or inside the diagnostic span.")] int column,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional diagnostic ID to disambiguate when multiple diagnostics are on the same line, e.g. 'RMCP001'. Diagnostics of one ID that start at one place (CS0246 for 'Foo' and 'FooAttribute') are one finding; two of one ID starting at different places are told apart by the line and column the answer names.")] string? diagnosticId = null,
		[Description("Optional zero-based code action index. Required when multiple fixes are available.")] int? actionIndex = null)
	{
		using var scope = BeginTool("roslyn_preview_code_fix", filePath, new { line, column, diagnosticId, actionIndex });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryGetProject(projectPath, out var project, out var error))
			
			return scope.Error(error!);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		var fullPath = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
		
		if(ambiguousFile is not null)
			return scope.Error(ambiguousFile);
		
		if(fullPath is null)
			return scope.Failed("file not found", new PreviewCodeFixResult(
				null, null, null, [],
				$"File '{filePath}' not found under project root.",
				"file not found"));
		
		var document = project.Documents.FirstOrDefault(d =>
			SecurityBoundary.PathComparer.Equals(d.FilePath, fullPath));
		
		if(document is null)
			return scope.Failed("document not found", new PreviewCodeFixResult(
				null, null, null, [],
				$"File '{filePath}' is not a C# document in the resolved project.",
				"document not found"));
		
		var text = await document.GetTextAsync(cancellationToken);
		var position = GetPosition(text, line, column);
		
		if(position < 0)
			return scope.Failed("invalid location", new PreviewCodeFixResult(
				null, null, null, [],
				$"Line {line}, column {column} is outside '{filePath}'.",
				"invalid location"));
		
		var diagnostics = await GetDocumentDiagnosticsAsync(project, document, cancellationToken);
		var diagnostic = SelectDiagnostic(diagnostics, fullPath, text, position, line, diagnosticId, out var matches);
		
		if(diagnostic is null) {
			
			var actions = matches
				.Select((d, i) => new CodeFixActionChoice(i, d.Id, d.GetMessage(), null, null, null))
				.ToArray()
			;
			
			var message = matches.Length > 1
				? AmbiguousMessage(matches, text)
				: "No diagnostic was found at the requested location."
			;
			
			return scope.Failed(matches.Length > 1 ? "diagnostic ambiguous" : "diagnostic not found", new PreviewCodeFixResult(
				null, null, null, actions, message,
				matches.Length > 1 ? "diagnostic ambiguous" : "diagnostic not found"));
		}
		
		var query = await codeActionHost.GetFixesAsync(document, diagnostic, cancellationToken);
		
		// Roslyn attaches some fixers to a companion of the diagnostic it shows: the unnecessary-using
		// fixer answers to RemoveUnnecessaryImportsFixable, not to the IDE0005 beside it at the same
		// span. When the diagnostic asked for has no fixer, its companions at the position are tried,
		// smallest span first, and the one that has a fixer is the one fixed — the choices say which.
		// A companion whose fixer throws is kept with the companion's id (#423 review): it is not a
		// failure for the diagnostic asked for — a companion is any diagnostic at the position, related
		// or not — so it never changes what the answer is, but it is said, since a fixer that threw is
		// one that was not offered.
		var companionFailures = new List<(string Diagnostic, ProviderFailure Failure)>();
		
		// The fixes set aside (a dialog for options, a change outside the documents) of the diagnostic
		// asked for, and of the companion fixed in its place: once dropped unseen, so that a fixer
		// offering only such an action read as no fixer at all.
		var unavailable = new List<UnavailableAction>(query.Unavailable);
		
		// Those of a companion that was not fixed are kept apart, with its id: they belong in an answer
		// only when nothing was fixed, and the message must name the companion, not the diagnostic asked for.
		var companionUnavailable = new List<(string Diagnostic, UnavailableAction Action)>();
		
		if(query.Fixes.IsEmpty && query.Failures.IsEmpty)
			foreach(var companion in CompanionsAt(diagnostics, diagnostic, fullPath, position)) {
				
				var companionQuery = await codeActionHost.GetFixesAsync(document, companion, cancellationToken);
				
				if(companionQuery.Fixes.IsEmpty) {
					
					foreach(var failure in companionQuery.Failures)
						companionFailures.Add((companion.Id, failure));
					
					// A companion whose only fixes need a dialog is still a fixer the agent should hear of.
					foreach(var action in companionQuery.Unavailable)
						companionUnavailable.Add((companion.Id, action));
					
					continue;
				}
				
				scope.Record($"fixed through companion diagnostic {companion.Id}");
				diagnostic = companion;
				query      = companionQuery;
				
				unavailable.AddRange(companionQuery.Unavailable);
				
				break;
			}
		
		// One provider can fail the same way for several diagnostics; it is said once.
		var fixes    = query.Fixes;
		var failures = query.Failures.Distinct().ToArray();
		
		// What may explain a fixer that is not there (#423): a source that failed to load or that this
		// workspace mode cannot have, and a switch that is off. An answer without a fix carries both;
		// one with a fix carries neither, and leaves the count in the log.
		var problems = query.Sources
			.Where(source => !source.Problems.IsEmpty)
			.Select(ProviderProblemInfo.From)
			.ToArray()
		;
		
		// A companion's are listed only when no fix is offered at all; beside a fix they would read as its.
		var listed = fixes.IsEmpty ? unavailable.Concat(companionUnavailable.Select(entry => entry.Action)) : unavailable;
		
		UnavailableActionInfo[]? unavailableInfo = listed.Any()
			? [..listed.Distinct().Select(action => new UnavailableActionInfo(action.Title, action.Provider, action.Reason))]
			: null
		;
		
		var companionIds = companionUnavailable.Select(entry => entry.Diagnostic).Distinct().ToArray();
		
		if(unavailableInfo is not null)
			scope.Record($"{unavailableInfo.Length} unavailable fix(es)");
		
		// A provider that throws no longer sinks the preview: the fixes of the others are still offered,
		// and the failure is only the answer when nothing is left.
		if(fixes.IsEmpty && failures.Length > 0)
			return scope.Failed("code fix provider failed", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [],
				string.Join(" ", failures.Select(failure => Sentence($"Code fix provider '{failure.Provider}' failed: {failure.Error}"))) + MissingFixerNote(query.Settings, problems),
				"code fix provider failed")
			{
				ProviderProblems = problems.Length > 0 ? problems : null,
				Unavailable      = unavailableInfo,
			});
		
		if(failures.Length > 0)
			scope.Record($"{failures.Length} provider failure(s): {string.Join("; ", failures.Select(failure => failure.Provider))}");
		
		if(companionFailures.Count > 0) {
			
			// Counted as listed: a provider that failed twice for one companion id is one entry.
			var failed = companionFailures.Select(entry => $"{entry.Failure.Provider} ({entry.Diagnostic})").Distinct().ToArray();
			
			scope.Record($"{failed.Length} provider failure(s) for companion diagnostics: {string.Join("; ", failed)}");
		}
		
		if(!fixes.IsEmpty && problems.Length > 0)
			scope.Record($"{problems.Length} provider source(s) with a problem");
		
		var choices = fixes
			.Select((f, i) => new CodeFixActionChoice(i, diagnostic.Id, diagnostic.GetMessage(), f.Title, f.ProviderName, f.EquivalenceKey))
			.ToArray()
		;
		
		// Named wherever they are listed, so that a companion's fixes are not read as the diagnostic's own.
		var companionsNamed = string.Join(", ", companionIds.Select(id => $"'{id}'"));
		
		if(fixes.Length == 0)
			return scope.Failed("no fixes", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [],
				unavailable.Count > 0
					? $"Diagnostic '{diagnostic.Id}' was found, but every fix offered for it is one the server cannot run; unavailable says why.{(companionIds.Length > 0 ? $" Companion diagnostic(s) {companionsNamed} at the same place offer only such fixes as well; those are listed under unavailable too." : "")}{CompanionFailureNote(companionFailures)}"
					: companionIds.Length > 0
						? $"Diagnostic '{diagnostic.Id}' was found, but no code-fix provider available to the server supports it; companion diagnostic(s) {companionsNamed} at the same place offer only fixes the server cannot run, listed under unavailable.{CompanionFailureNote(companionFailures)}{MissingFixerNote(query.Settings, problems)}"
						: $"Diagnostic '{diagnostic.Id}' was found, but no code-fix provider available to the server supports it.{CompanionFailureNote(companionFailures)}{MissingFixerNote(query.Settings, problems)}",
				"no fixes")
			{
				ProviderProblems = problems.Length > 0 ? problems : null,
				Unavailable      = unavailableInfo,
			});
		
		if(fixes.Length > 1 && actionIndex is null)
			return scope.Outcome($"{fixes.Length} action(s)", new PreviewCodeFixResult(
				null, diagnostic.Id, null, choices,
				"Multiple fixes are available. Re-run with actionIndex to preview one.",
				null)
			{
				Unavailable = unavailableInfo,
			});
		
		var selectedIndex = actionIndex ?? 0;
		
		if(selectedIndex < 0 || selectedIndex >= fixes.Length)
			return scope.Failed("invalid action index", new PreviewCodeFixResult(
				null, diagnostic.Id, null, choices,
				$"actionIndex must be between 0 and {fixes.Length - 1}.",
				"invalid action index")
			{
				Unavailable = unavailableInfo,
			});
		
		var selected = fixes[selectedIndex];
		Solution newSolution;
		
		try {
			
			newSolution = await SolutionDiff.KeepBlankLinesAsync(document.Project.Solution, await CodeActionOperations.GetChangedSolutionAsync(selected.Action, cancellationToken), cancellationToken);
		}
		catch(UnsupportedCodeActionOperationException ex) {
			
			return scope.Failed("unsupported operation shape", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [choices[selectedIndex]],
				ex.Message,
				"unsupported operation shape"));
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			return scope.Failed("code action calculation failed", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [choices[selectedIndex]],
				$"Selected code fix failed while calculating its operations: {ex.Message}",
				"code action calculation failed"));
		}
		
		ValidatedChanges changes;
		
		try {
			
			changes = await CodeActionChangeValidator.ValidateAsync(
				document.Project.Solution,
				newSolution,
				rootPath,
				boundary,
				cancellationToken);
		}
		catch(UnsupportedCodeActionChangeException ex) {
			return scope.Failed("unsupported code-fix change", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [choices[selectedIndex]],
				ex.Message,
				"unsupported code-fix change"));
		}
		
		var diff = await SolutionDiff.BuildAsync(document.Project.Solution, newSolution, rootPath, cancellationToken);
		
		if(diff == "(no changes)")
			return scope.Failed("no changes", new PreviewCodeFixResult(
				null, diagnostic.Id, diff, choices,
				"Selected fix completed but produced no file changes.",
				"no changes"));
		
		var operationKey = $"codefix:{diagnostic.Id}:{selected.ProviderName}:{selected.EquivalenceKey ?? selected.Title}";
		IReadOnlyDictionary<string, PreviewFileState> fileStates;
		
		try {
			
			fileStates = await PreviewFileStateBuilder.BuildAsync(
				document.Project.Solution,
				newSolution,
				cancellationToken);
		}
		catch(Exception ex) when(ex is UnsupportedFileEncodingException or DecoderFallbackException or EncoderFallbackException) {
			
			return scope.Failed("unsupported file encoding", new PreviewCodeFixResult(
				null, diagnostic.Id, diff, [choices[selectedIndex]],
				$"{ex.Message} No approval token was created.",
				"unsupported file encoding"));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return scope.Failed("preview file state changed", new PreviewCodeFixResult(
				null, diagnostic.Id, diff, [choices[selectedIndex]],
				$"Could not capture a safe file state for this preview: {ex.Message} Re-run roslyn_preview_code_fix.",
				"preview file state changed"));
		}
		
		// A change that proposes different contents for two documents that are one file on disk
		// can never be applied, so it gets no token (#338).
		if(await PhysicalSolutionApplier.FindTargetConflictAsync(document.Project.Solution, newSolution, fileStates, workspace.GetSecurityBoundary(projectPath), cancellationToken) is { } conflict)
			
			return scope.Failed("conflicting link contents", new PreviewCodeFixResult(
				null, diagnostic.Id, diff, [choices[selectedIndex]],
				$"This fix cannot be applied: {conflict} No approval token was created.",
				"conflicting link contents"));
		
		if(!TryResolveWorkspaceInfo(projectPath, out var workspaceRoot, out var isMSBuild, out var csprojPath, out var wsInfoError))
			
			return scope.Error(wsInfoError);
		var workspaceBinding = WorkspaceBinding.Create(workspaceRoot, isMSBuild, csprojPath);
		var token = approvals.Register(document.Project.Solution, newSolution, operationKey, ApprovalWorkflow.CodeFix, null, fileStates, workspaceBinding);
		var selectedAction = choices[selectedIndex];
		
		return scope.Outcome("preview ready", new PreviewCodeFixResult(
			token,
			diagnostic.Id,
			null,
			[selectedAction],
			$"Review the diff below, then call roslyn_apply_code_fix with token '{token}' and approval 'y' or 'n'.",
			null)
		{
			CreatedFiles = changes.CreatedFiles.IsEmpty ? null : [..changes.CreatedFiles.Select(path => TryMakeRelative(path, rootPath) ?? path)],
			DeletedFiles = changes.DeletedFiles.IsEmpty ? null : [..changes.DeletedFiles.Select(path => TryMakeRelative(path, rootPath) ?? path)],
			Unavailable  = unavailableInfo,
		}, diff);
	}
	
	// A fixer that threw for a companion of the diagnostic asked for, named as that: the answer is
	// still that the diagnostic asked for has no fixer. A provider failing the same way for several
	// companions is one sentence naming them all.
	private static string CompanionFailureNote(List<(string Diagnostic, ProviderFailure Failure)> companionFailures)
	{
		var note = new StringBuilder();
		
		foreach(var group in companionFailures.GroupBy(entry => entry.Failure)) {
			
			var companions = group.Select(entry => $"'{entry.Diagnostic}'").Distinct().ToArray();
			var named      = companions.Length == 1 ? $"the diagnostic {companions[0]}" : $"the diagnostics {string.Join(", ", companions)}";
			
			note.Append(' ').Append(Sentence($"A fixer tried for {named}, reported at the same position, failed: code fix provider '{group.Key.Provider}': {group.Key.Error}"));
		}
		
		return note.ToString();
	}
	
	// An exception's text ends as its author left it; what is appended after it must not run on.
	private static string Sentence(string text)
	{
		text = text.TrimEnd();
		
		return text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') ? text : text + ".";
	}
	
	// What to add to an answer that has no fix: the switches that are off, since a fixer that is
	// switched off is the plainest reason for its absence, and a pointer to the sources that had a
	// problem. Empty when neither applies. A source whose load failed only for the moment is not
	// kept, so roslyn_info is named for what it has, not for everything.
	private static string MissingFixerNote(CodeActionSettings settings, ProviderProblemInfo[] problems)
	{
		var note = new StringBuilder();
		
		if(!settings.Enabled)
			note.Append(" Code actions are off for this project (codeActions.enabled, --code-actions), so only the server's bundled fixers ran.");
		else {
			
			if(!settings.BuiltIn)
				note.Append(" Roslyn's built-in fixers are off for this project (codeActions.builtIn).");
			
			if(!settings.ProjectProviders)
				note.Append(" The fixers of the project's analyzer packages are off (codeActions.projectProviders).");
		}
		
		if(problems.Length > 0)
			note.Append($" {problems.Length} provider source(s) had a problem (providerProblems), so a fixer may be missing for that reason; roslyn_info lists the sources the server has loaded and kept.");
		
		return note.ToString();
	}
	
	// The other diagnostics reported at the position: same file, span containing it, another id.
	private static IEnumerable<Diagnostic> CompanionsAt(ImmutableArray<Diagnostic> diagnostics, Diagnostic requested, string fullPath, int position)
		=> diagnostics
			.Where(d => d.Location.IsInSource
				&& d.Id != requested.Id
				&& SecurityBoundary.PathComparer.Equals(d.Location.SourceTree?.FilePath, fullPath)
				&& (d.Location.SourceSpan.Contains(position) || d.Location.SourceSpan.Start == position))
			.OrderBy(d => d.Location.SourceSpan.Length);
	

	private static Diagnostic? SelectDiagnostic(
		ImmutableArray<Diagnostic> diagnostics,
		string fullPath,
		SourceText text,
		int position,
		int line,
		string? diagnosticId,
		out Diagnostic[] matches)
	{
		var sameFile = diagnostics
			.Where(d => d.Location.IsInSource
				&& SecurityBoundary.PathComparer.Equals(d.Location.SourceTree?.FilePath, fullPath)
				&& (diagnosticId is null || string.Equals(d.Id, diagnosticId, StringComparison.OrdinalIgnoreCase)))
			.ToArray()
		;
		
		var exact = sameFile
			.Where(d => d.Location.SourceSpan.Contains(position) || d.Location.SourceSpan.Start == position)
			.ToArray()
		;
		
		matches = exact.Length > 0
			? exact
			: sameFile.Where(d => text.Lines.GetLinePosition(d.Location.SourceSpan.Start).Line + 1 == line).ToArray()
		;
		
		if(matches.Length == 0)
			
			return null;
		
		// Diagnostics of different ids are told apart by the id.
		var id = matches[0].Id;
		
		if(matches.Any(d => d.Id != id))
			
			return null;
		
		// One id at one start is one finding to a fixer, reported more than once: CS0246 comes
		// twice for an attribute that does not bind, once for 'JsonIgnore' and once for
		// 'JsonIgnoreAttribute', and the same 'using' fixes both. Nothing the caller could pass
		// tells such diagnostics apart, so asking for more was a dead end (#529); the shortest
		// span is taken, as for a companion (CompanionsAt). Where they start at different places,
		// the one that starts at the position given is meant: the column the ambiguity message
		// names for it. Spans that nest both contain a column inside the inner one.
		var starting = matches.Where(d => d.Location.SourceSpan.Start == position).ToArray();
		var pool     = starting.Length > 0 ? starting : matches;
		
		return pool.All(d => d.Location.SourceSpan.Start == pool[0].Location.SourceSpan.Start)
			? pool.MinBy(d => d.Location.SourceSpan.Length)
			: null;
	}
	
	/// <summary>
	///     What tells the <paramref name="matches"/> apart, as the request to make next: the
	///     id where they differ in it, else the column each starts at. Never an argument the
	///     call already passed (#529).
	/// </summary>
	private static string AmbiguousMessage(Diagnostic[] matches, SourceText text)
	{
		if(matches.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
			
			return "Several diagnostics matched this location. Re-run with the diagnosticId of the one meant, as listed in actions.";
		
		var starts = matches
			.Select(d => text.Lines.GetLinePosition(d.Location.SourceSpan.Start))
			.Distinct()
			.Order()
			.Select(p => $"{p.Line + 1}:{p.Character + 1}")
		;
		
		return $"Several {matches[0].Id} diagnostics matched this location, starting at different places. Re-run with the line and column of the one meant: they start at {string.Join(", ", starts)}.";
	}
	
	private async Task<ImmutableArray<Diagnostic>> GetDocumentDiagnosticsAsync(Project project, Document document, CancellationToken cancellationToken)
	{
		var compilation = await project.GetCompilationAsync(cancellationToken)
			.ConfigureAwait(false)
		;
		
		if(compilation is null)
			return [];
		
		var tree = await document.GetSyntaxTreeAsync(cancellationToken)
			.ConfigureAwait(false)
		;
		
		if(tree is null)
			return [];
		
		var semanticModel = compilation.GetSemanticModel(tree);
		var builder       = ImmutableArray.CreateBuilder<Diagnostic>();
		
		builder.AddRange(semanticModel.GetDiagnostics(cancellationToken: cancellationToken));
		
		// Analyzer failures must never sink the whole preview: the compiler diagnostics above (with
		// their fixes) are already collected. A broken or throwing project analyzer degrades
		// to compiler-only diagnostics instead of aborting; cancellation still propagates. Assemblies
		// load through the shared shadow-copy loader so the analyzed project's outputs stay unlocked.
		// The project's analyzers and Roslyn's IDE analyzers (#389) run over this document alone, as
		// an editor's light bulb does: a whole-compilation analysis is not needed to fix one diagnostic.
		try {
			
			var set = codeActionHost.AnalyzersFor(project);
			
			if(!set.Analyzers.IsEmpty) {
				
				var withAnalyzers = compilation.WithAnalyzers(set.Analyzers, project.AnalyzerOptions);
				
				builder.AddRange(await withAnalyzers.GetAnalyzerSyntaxDiagnosticsAsync(tree, cancellationToken).ConfigureAwait(false));
				builder.AddRange(await withAnalyzers.GetAnalyzerSemanticDiagnosticsAsync(semanticModel, filterSpan: null, cancellationToken).ConfigureAwait(false));
			}
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			logger.LogError("PreviewCodeFix", $"Analyzer run failed for '{document.FilePath}': {ex.GetType().Name}: {ex.Message}");
		}
		
		return builder.ToImmutable();
	}
}


internal sealed record PreviewCodeFixResult : ToolResult, IToolError
{
	public PreviewCodeFixResult(
		string? token,
		string? diagnosticId,
		string? diff,
		CodeFixActionChoice[] actions,
		string message,
		string? error)
	{
		Token        = token;
		DiagnosticId = diagnosticId;
		Diff         = diff;
		Actions      = actions;
		Message      = message;
		Error        = error;
		
		// The fixes of one diagnostic all carried its id and its whole message (#490). Said once
		// here; the choices keep theirs only when they are choices between diagnostics.
		if(actions is [{ DiagnosticMessage: { } shared }, ..] && actions.All(action => action.DiagnosticId == diagnosticId && action.DiagnosticMessage == shared)) {
			
			DiagnosticMessage = shared;
			Actions           = [..actions.Select(action => action with { DiagnosticId = null, DiagnosticMessage = null })];
		}
	}
	
	public string?               Token        { get; }
	public string?               DiagnosticId { get; }
	
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string?               DiagnosticMessage { get; }
	
	
	// Set only without a token: the diff of a preview that got one follows this record as raw
	// text, where it is not escaped (#491).
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string?               Diff         { get; }
	
	public CodeFixActionChoice[] Actions      { get; }
	public string                Message      { get; }
	
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? CreatedFiles { get; init; }
	
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? DeletedFiles { get; init; }
	
	/// <summary>
	///     With a "no fixes" answer only: the provider sources that had a problem, each with its first
	///     problem, in the shape <c>roslyn_list_refactorings</c> gives them (#423).
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public ProviderProblemInfo[]? ProviderProblems { get; init; }
	
	/// <summary>
	///     The fixes offered for the diagnostic that the server cannot run (one that needs a dialog
	///     for its options, one that changes more than documents), each with the reason, in the
	///     shape <c>roslyn_list_refactorings</c> gives its own.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public UnavailableActionInfo[]? Unavailable { get; init; }
}

internal sealed record CodeFixActionChoice(
	int     Index,
	string? DiagnosticId,
	string? DiagnosticMessage,
	string? Title,
	string? Provider,
	string? EquivalenceKey
);
