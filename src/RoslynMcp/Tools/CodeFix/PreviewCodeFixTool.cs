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
		"or linked files and project-system changes are rejected. fixAll ('document' or 'project') fixes every diagnostic of the ID there in one preview and one apply, through the fixer's own fix for all occurrences; a fixer without one says so. Fixes offered that cannot run here (one that needs " +
		"a dialog for its options, one that changes more than documents) are listed under unavailable with the reason and the " +
		"diagnostic each was offered for (a companion at the same place is tried when the diagnostic asked about has no fixer). " +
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
		[Description("Optional zero-based code action index. Required when multiple fixes are available.")] int? actionIndex = null,
		[Description("Fix every diagnostic of the same ID, not this one alone: 'document' for the file, 'project' for the project the file is in. The location still names the diagnostic and the fix; the preview is then one diff and one token for all of them. Omit to fix the one diagnostic.")] string? fixAll = null)
	{
		using var scope = BeginTool("roslyn_preview_code_fix", filePath, new { line, column, diagnosticId, actionIndex, fixAll });
		
		var wide = string.IsNullOrWhiteSpace(fixAll) ? null : fixAll.Trim().ToLowerInvariant();
		
		if(wide is not (null or "document" or "project"))
			return scope.Failed("invalid fixAll", new PreviewCodeFixResult(
				null, null, null, [],
				$"fixAll is 'document' or 'project', not '{fixAll}'. A solution is not a scope: fix one project at a time.",
				"invalid fixAll"));
		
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
		
		// The fixes set aside (a dialog for options, a change outside the documents), of the diagnostic
		// asked for and of every companion tried: once dropped unseen, so that a fixer offering only such
		// an action read as no fixer at all. Each is kept with its diagnostic's id, which the answer
		// gives per entry: the diagnostic fixed is not always the one asked for, and a message that
		// had to say whose each entry was got it wrong one case after another.
		var askedId     = diagnostic.Id;
		var unavailable = new List<(string Diagnostic, UnavailableAction Action)>(query.Unavailable.Select(action => (askedId, action)));
		
		if(query.Fixes.IsEmpty && query.Failures.IsEmpty)
			foreach(var companion in CompanionsAt(diagnostics, diagnostic, fullPath, position)) {
				
				var companionQuery = await codeActionHost.GetFixesAsync(document, companion, cancellationToken);
				
				if(companionQuery.Fixes.IsEmpty) {
					
					foreach(var failure in companionQuery.Failures)
						companionFailures.Add((companion.Id, failure));
					
					// A companion whose only fixes need a dialog is still a fixer the agent should hear of.
					foreach(var action in companionQuery.Unavailable)
						unavailable.Add((companion.Id, action));
					
					continue;
				}
				
				scope.Record($"fixed through companion diagnostic {companion.Id}");
				diagnostic = companion;
				query      = companionQuery;
				
				foreach(var action in companionQuery.Unavailable)
					unavailable.Add((companion.Id, action));
				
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
		
		UnavailableActionInfo[]? unavailableInfo = unavailable.Count > 0
			? [..unavailable.Distinct().Select(entry => new UnavailableActionInfo(entry.Action.Title, entry.Action.Provider, entry.Action.Reason) { DiagnosticId = entry.Diagnostic })]
			: null
		;
		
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
		
		if(fixes.Length == 0)
			return scope.Failed("no fixes", new PreviewCodeFixResult(
				null, diagnostic.Id, null, [],
				unavailable.Any(entry => entry.Diagnostic == askedId)
					? $"Diagnostic '{askedId}' was found, but every fix offered for it is one the server cannot run; unavailable says why, each with the diagnostic it was offered for.{CompanionFailureNote(companionFailures)}"
					: unavailable.Count > 0
						? $"Diagnostic '{askedId}' was found, but no code-fix provider available to the server supports it; diagnostics at the same place offer only fixes the server cannot run, listed under unavailable with the diagnostic each was offered for.{CompanionFailureNote(companionFailures)}{MissingFixerNote(query.Settings, problems)}"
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
		var toRun    = selected.Action;
		int? occurrences = null;
		
		// Every diagnostic of the id in the file or the project, through the fixer's own fix for
		// all (#666). What it proposes passes the same checks below as one fix does.
		if(wide is not null) {
			
			// A fixer's fix for all picks the actions to merge by their equivalence key. Two fixes of
			// one fixer with the same key, or with none, are one to it: the diff could be the other
			// fix's change under a token that names this one.
			if(fixes.Where((other, i) => i != selectedIndex && other.Provider == selected.Provider && other.EquivalenceKey == selected.EquivalenceKey).Any())
				return scope.Failed("fix all unavailable", new PreviewCodeFixResult(
					null, diagnostic.Id, null, [choices[selectedIndex]],
					$"The fixer '{selected.ProviderName}' offers several fixes here that it does not tell apart ({(selected.EquivalenceKey is null ? "none has an equivalence key" : "they share one equivalence key")}), so its fix for all occurrences could apply another of them than the one chosen. Without fixAll, the fix for the one diagnostic is previewed.",
					"fix all unavailable"));
			
			var all = new FixAllDiagnostics(this, diagnostic.Id, wide == "project");
			var (forAll, whyNot) = await CodeActionHost.GetFixAllAsync(document, selected, diagnostic.Id, wide == "project", all, cancellationToken);
			
			if(forAll is null)
				return scope.Failed("fix all unavailable", new PreviewCodeFixResult(
					null, diagnostic.Id, null, [choices[selectedIndex]],
					$"{whyNot} Without fixAll, the fix for the one diagnostic is previewed.",
					"fix all unavailable"));
			
			toRun = forAll;
			
			// Counted only now: a fixer that cannot fix all is known before anything is diagnosed,
			// and the count is cut from what the fixer was given.
			occurrences = wide == "project"
				? (await all.GetAllDiagnosticsAsync(project, cancellationToken)).Count()
				: (await all.GetDocumentDiagnosticsAsync(document, cancellationToken)).Count();
			
			scope.Record($"fix all in {wide}: {occurrences} diagnostic(s)");
		}
		
		Solution newSolution;
		
		try {
			
			newSolution = await SolutionDiff.KeepBlankLinesAsync(document.Project.Solution, await CodeActionOperations.GetChangedSolutionAsync(toRun, cancellationToken), cancellationToken);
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
				// One refused file refuses a fix for the whole project; the other files still have theirs.
				wide == "project" ? $"{ex.Message} The fix for the whole project is refused with it: fixAll: 'document' fixes the files this does not concern, one file a call." : ex.Message,
				"unsupported code-fix change"));
		}
		
		var diff = await SolutionDiff.BuildAsync(document.Project.Solution, newSolution, rootPath, cancellationToken);
		
		if(diff == "(no changes)")
			return scope.Failed("no changes", new PreviewCodeFixResult(
				null, diagnostic.Id, diff, choices,
				"Selected fix completed but produced no file changes.",
				"no changes"));
		
		var operationKey = $"codefix:{diagnostic.Id}:{selected.ProviderName}:{selected.EquivalenceKey ?? selected.Title}{(wide is null ? "" : $":all in {wide}")}";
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
		var workspaceBinding = WorkspaceBinding.Create(WalkRootOf(workspaceRoot), isMSBuild, csprojPath);
		var token = approvals.Register(document.Project.Solution, newSolution, operationKey, ApprovalWorkflow.CodeFix, null, fileStates, workspaceBinding);
		var selectedAction = choices[selectedIndex];
		
		// A fix for a whole project can be a diff of thousands of lines, which a client cuts at its
		// end without saying so: past the limit the files are named with their line counts, and
		// the token is the same.
		var shown = wide is not null && DiffLines(diff) > MaxFixAllDiffLines ? DiffSummary(diff) : diff;
		
		return scope.Outcome(wide is null ? "preview ready" : $"preview ready: all in {wide}", new PreviewCodeFixResult(
			token,
			diagnostic.Id,
			null,
			[selectedAction],
			wide is null
				? $"Review the diff below, then call roslyn_apply_code_fix with token '{token}' and approval 'y' or 'n'."
				: $"One fix computed from the {occurrences} diagnostic(s) {diagnostic.Id} in the {wide}; what it changes is what is shown, and a diagnostic the fixer passed over stays. Review {(ReferenceEquals(shown, diff) ? "the diff" : "the files")} below, then call roslyn_apply_code_fix with token '{token}' and approval 'y' or 'n'.",
			null)
		{
			FixAll      = wide,
			Occurrences = occurrences,
			ChangedFiles = wide is null ? null : fileStates.Count,
			Caution     = ReferenceEquals(shown, diff) ? null : $"The diff has {DiffLines(diff)} lines and is not shown: below are the files it changes, with the lines added and removed in each. Applying the token writes all of them. {(wide == "project" ? "fixAll: 'document' previews one file's part." : "Without fixAll, the fix for one diagnostic is previewed in full.")}",
			CreatedFiles = changes.CreatedFiles.IsEmpty ? null : [..changes.CreatedFiles.Select(path => TryMakeRelative(path, rootPath) ?? path)],
			DeletedFiles = changes.DeletedFiles.IsEmpty ? null : [..changes.DeletedFiles.Select(path => TryMakeRelative(path, rootPath) ?? path)],
			Unavailable  = unavailableInfo,
		}, shown);
	}
	
	const int MaxFixAllDiffLines = 2000;
	
	static int DiffLines(string diff) => diff.AsSpan().Count('\n') + 1;
	
	// The files of a unified diff with the lines each adds and removes: "Foo.cs: +3 -1". Read by
	// the hunk headers' line counts: inside a hunk a line is content whatever it begins with, and a
	// removed line "-- x" is no file header.
	static string DiffSummary(string diff)
	{
		var files = new List<(string File, int Added, int Removed)>();
		var (oldLeft, newLeft) = (0, 0);
		string? removedFrom = null;
		
		foreach(var raw in diff.Split('\n')) {
			
			var line = raw.TrimEnd('\r');
			
			if(oldLeft > 0 || newLeft > 0) {
				
				if(line.StartsWith('+')) {
					
					newLeft--;
					files[^1] = files[^1] with { Added = files[^1].Added + 1 };
				}
				else if(line.StartsWith('-')) {
					
					oldLeft--;
					files[^1] = files[^1] with { Removed = files[^1].Removed + 1 };
				}
				else {
					
					oldLeft--;
					newLeft--;
				}
			}
			else if(line.StartsWith("--- ", StringComparison.Ordinal))
				removedFrom = line[4..];
			
			// A deleted file is named by the side it was on.
			else if(line.StartsWith("+++ ", StringComparison.Ordinal))
				files.Add((line[4..] == "/dev/null" && removedFrom is not null ? $"{removedFrom} (deleted)" : line[4..], 0, 0));
			
			else if(files.Count > 0 && HunkHeader.Match(line) is { Success: true } hunk) {
				
				oldLeft = int.Parse(hunk.Groups[1].ValueSpan);
				newLeft = int.Parse(hunk.Groups[2].ValueSpan);
			}
		}
		
		return string.Join("\n", files.Select(file => $"{file.File}: +{file.Added} -{file.Removed}"));
	}

	// The header SolutionDiff writes for a hunk: both counts are always there.
	static readonly System.Text.RegularExpressions.Regex HunkHeader = new(@"^@@ -\d+,(\d+) \+\d+,(\d+) @@");
	
	/// <summary>
	///     The diagnostics a fix for all occurrences is computed from (#666): those of one id, from
	///     the compiler and the analyzers the preview runs, per document or for the whole project.
	///     A project is diagnosed once, whatever the fixer asks document by document, and by
	///     several threads at once.
	/// </summary>
	sealed class FixAllDiagnostics(PreviewCodeFixTool tool, string id, bool whole) : Microsoft.CodeAnalysis.CodeFixes.FixAllContext.DiagnosticProvider
	{
		readonly System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Lazy<Task<ImmutableArray<Diagnostic>>>>  projects  = new();
		readonly System.Collections.Concurrent.ConcurrentDictionary<DocumentId, Lazy<Task<ImmutableArray<Diagnostic>>>> documents = new();
		
		ImmutableArray<Diagnostic> OfId(ImmutableArray<Diagnostic> all) => [..all.Where(diagnostic => diagnostic.Id == id && diagnostic.Location.IsInSource)];
		
		public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken)
			=> await projects.GetOrAdd(project.Id, _ => new(async () => OfId(await tool.GetProjectDiagnosticsAsync(project, id, cancellationToken).ConfigureAwait(false)))).Value.ConfigureAwait(false);
		
		public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken)
		{
			// For a fix over the project, the project is diagnosed once, whatever the fixer asks for
			// first: a document's are then the ones in its tree. Document by document it would be an
			// analyzer run per file.
			if(whole || projects.ContainsKey(document.Project.Id)) {
				
				var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
				
				return (await GetAllDiagnosticsAsync(document.Project, cancellationToken).ConfigureAwait(false)).Where(diagnostic => diagnostic.Location.SourceTree == tree);
			}
			
			return await documents.GetOrAdd(document.Id, _ => new(async () => {
				
				var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
				
				return [..OfId(await tool.GetDocumentDiagnosticsAsync(document.Project, document, cancellationToken).ConfigureAwait(false)).Where(diagnostic => diagnostic.Location.SourceTree == tree)];
			})).Value.ConfigureAwait(false);
		}
		
		// A diagnostic without a place is fixed by no text change.
		public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken)
			=> Task.FromResult<IEnumerable<Diagnostic>>([]);
	}
	
	// Every diagnostic of a project, the compiler's and the analyzers' the preview runs for one
	// document: what a fix for all occurrences in the project is computed from. An analyzer that
	// fails leaves the compiler's, as for one document. Only the analyzers that can report the id
	// are run: every analyzer over every file, to keep one id, was most of the call's time. One
	// that cannot say what it reports is run.
	async Task<ImmutableArray<Diagnostic>> GetProjectDiagnosticsAsync(Project project, string id, CancellationToken cancellationToken)
	{
		if(await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false) is not { } compilation)
			return [];
		
		var builder = ImmutableArray.CreateBuilder<Diagnostic>();
		
		builder.AddRange(compilation.GetDiagnostics(cancellationToken));
		
		try {
			
			static bool Reports(DiagnosticAnalyzer analyzer, string id)
			{
				// A suppressor reports no id of its own and decides which of the others' count.
				if(analyzer is DiagnosticSuppressor)
					return true;
				
				try { return analyzer.SupportedDiagnostics.Any(descriptor => descriptor.Id == id); }
				catch { return true; }
			}
			
			ImmutableArray<DiagnosticAnalyzer> reporting = [..codeActionHost.AnalyzersFor(project).Analyzers.Where(analyzer => Reports(analyzer, id))];
			
			if(!reporting.IsEmpty)
				builder.AddRange(await compilation.WithAnalyzers(reporting, project.AnalyzerOptions).GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false));
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			logger.LogError("PreviewCodeFix", $"Analyzer run failed for '{project.FilePath}': {ex.GetType().Name}: {ex.Message}");
		}
		
		return builder.ToImmutable();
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
	
	/// <summary>The scope of a fix for all occurrences (#666), 'document' or 'project'; absent for the fix of one diagnostic.</summary>
	public string? FixAll { get; init; }
	
	/// <summary>The diagnostics of the id in that scope, which the fix was computed from.</summary>
	public int? Occurrences { get; init; }
	
	/// <summary>The files a fix for all occurrences changes, creates or deletes.</summary>
	public int? ChangedFiles { get; init; }
	
	/// <summary>
	///     With a "no fixes" answer only: the provider sources that had a problem, each with its first
	///     problem, in the shape <c>roslyn_list_refactorings</c> gives them (#423).
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public ProviderProblemInfo[]? ProviderProblems { get; init; }
	
	/// <summary>
	///     The fixes offered that the server cannot run (one that needs a dialog for its options,
	///     one that changes more than documents), for the diagnostic asked about and for every
	///     companion tried at the same place: each with the reason, in the shape
	///     <c>roslyn_list_refactorings</c> gives its own, plus the id of the diagnostic it was offered for.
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
