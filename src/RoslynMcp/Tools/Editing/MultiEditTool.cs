using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     <c>roslyn_multi_edit</c> (#475): several edits, of several kinds, in several files, in one
///     call. Nine of ten edits in the server's logs were part of a run of edits made back to back,
///     more than half of the runs crossed files and a quarter mixed tools; an agent that had five
///     small changes to make wrote a script instead of six tool calls.
///     <para>
///         Every edit of a batch is resolved against its file <em>as it was before the batch</em>,
///         the file the agent last read, by the core of the tool it names
///         (<see cref="EditPlan"/>). The changes of a file are then made in one pass from the
///         bottom up, so no edit moves the place another one names: the habit of someone who
///         edits a file by hand and starts at its end. What that costs is that one edit cannot
///         build on another of the same batch, and two that touch the same text are an error.
///     </para>
///     <para>
///         All or none, as far as that is in the server's hands: an edit that cannot be made, an
///         overlap, or a syntax error in a C# file as the batch leaves it, writes nothing. The
///         writes themselves are one per file, each after the backups of all of them; a write that
///         fails after others succeeded is reported file by file, with the backup tokens that
///         undo the ones made.
///     </para>
/// </summary>
[McpServerToolType]
internal sealed class MultiEditTool : RoslynMcpTool
{
	readonly BackupStore backups;
	
	public MultiEditTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups) : base(workspace, logger, paginationCache) { this.backups = backups; }
	
	// More than this in one call is a script, and an answer nobody reads.
	const int MaxEdits = 100;
	
	// One file of a batch: its text as it was, read once, and the changes the edits make to it.
	sealed class BatchFile
	{
		public required string Relative    { get; init; }
		public required string FullPath    { get; init; }
		
		// The file the name leads to: what the file is goes by it, whichever name the batch gave.
		public required string Physical    { get; init; }
		public required string ProjectPath { get; init; }
		
		// The root the file's path was resolved from: what an error in another file is named from.
		public required string Root        { get; init; }
		
		// The solution this file's edits landed in (#501): the landing is the call's, and a
		// batch resolves every file before it writes one, so each write puts its own back.
		public string? Landed { get; init; }
		public required string Content     { get; init; }
		
		// The encoding the file is written back in, byte order mark included (#601).
		public required Encoding Encoding  { get; init; }
		
		// Of a C# file only.
		public SourceText? Text { get; init; }
		public SyntaxTree? Tree { get; init; }
		
		public List<(int Edit, TextChange Change)> Changes { get; } = [];
		
		// What each edit lays claim to (EditPlan.Claims): at least what it changes.
		public List<(int Edit, TextSpan Span)> Claims { get; } = [];
		
		public string  NewContent  { get; set; } = "";
		public string? BackupToken { get; set; }
		
		/// <summary>The edit, by index, whose roslyn_write_file op writes this file whole (#658); -1 for a file that is edited.</summary>
		public int WrittenBy { get; init; } = -1;
		
		/// <summary>Whether the file is written whole, by one edit that is then the only one it has.</summary>
		public bool Whole => WrittenBy >= 0;
		
		/// <summary>Whether the batch creates the file.</summary>
		public bool IsNew { get; init; }
		
		/// <summary>The line endings a file written whole gets, as roslyn_write_file names them.</summary>
		public string? LineEndings { get; init; }
	}
	
	[McpMeta(UpfrontTools.MetaKey, true)]
	[McpServerTool(Name = "roslyn_multi_edit", Destructive = true, Title = "Multi Edit", OpenWorld = false)]
	[Description(
		"Makes several edits in one call — in one file or several, of mixed kinds — and writes all of them or none. " +
		"Use it whenever a change is more than one edit: it saves a call per edit, and line numbers do not go stale between them. " +
		"Each entry of edits names its op ('roslyn_replace_in_file', 'roslyn_insert_lines', 'roslyn_replace_in_code' or 'roslyn_write_file'), its filePath, and the parameters of that tool, with the meaning they have there. " +
		"An op roslyn_write_file writes a whole file from content, a new one too (createNew as in that tool), and is the only edit of its file: a new file and the edits that use it are one batch, and checkCompiles compiles the new file with the project it lies in. " +
		"Every position in a batch — a line, a column, an anchor, a pattern — refers to the file as it is BEFORE the batch, the file as last read: " +
		"the server resolves all edits first and applies them from the bottom of each file up, so no edit moves the place another one names, and the entries can be given in any order. " +
		"The price: one edit cannot build on another of the same batch (insert a method, then edit it — put the final text in the insert), and two edits that change the same text are an error. " +
		"An insertion at the edge of a replaced span is fine, and two insertions at one place are written in the order given. " +
		"Nothing is written when any edit cannot be made: a pattern or a node that is not found, a literal pattern that matches several times without replaceAll, a replacement that does not parse, an overlap. " +
		"When an edit cannot be made, the answer begins with applied: false and a message that names the edits to correct by their 1-based position in the call, and edits[] has those edits only, each with its tool's own answer. " +
		"A batch that was written answers edit_count and the files with their changed lines, and names only the edits that changed another number of places than one. " +
		"A C# file is parsed as the batch leaves it: a batch that adds a syntax error is refused, quoting the parser — the check is on the result of all edits together, so two edits that are each half of a change pass. allowSyntaxErrors: true writes anyway. The replacement text of a roslyn_replace_in_code edit must itself parse, whatever the rest of the batch does. " +
		"A project's XML files (.csproj, .props, .targets, .slnx and the like) are checked the same way for being well-formed XML as the batch leaves them. " +
		"A roslyn_replace_in_code edit lays claim to its whole node: another edit inside that node is an overlap, also where the two would not change the same characters. " +
		"On success, files[] lists each file with the line ranges that changed, in the file as it is now, and the backup token that restores it with roslyn_local_history. " +
		"checkCompiles: true also compiles the batch before it is written, in a copy of the solution, and refuses one that adds compile errors, listed in added_errors as roslyn_get_diagnostics lists findings: also errors in files the batch does not touch, such as the callers of a signature it changes. For a change that must compile as a whole; leave it out for one half of a change. " +
		"Supports dryRun=true: everything is resolved and checked, nothing is written; with checkCompiles it answers whether a change would compile. " +
		"A batch that was not written answers retry_token: pass it as retry with only the edits that change, and a long text of one by patch: [{ find, with }] in place of the whole, instead of sending the batch again. " +
		"For a single edit, the tool of that kind is simpler."
	)]
	public async Task<object> MultiEdit(
		CancellationToken cancellationToken,
		[Description("The edits, at most 100. Each names an op, a filePath and that op's parameters; positions refer to the file as it is before the batch. With retry: only the edits that change.")] MultiEditEntry[]? edits = null,
		[Description("The retry_token of a batch that was not written (refused, or a dry run): the batch the server kept is run again, with the entries of edits applied to it first. An entry with edit: N changes edit N of the kept batch, by the fields it gives, or with patch: [{ find, with }] in places of its long text (content, text or replacement) instead of replacing that; an entry without edit is added at the end. No edits at all runs the kept batch as it is, which writes a batch a dry run passed. Every edit is resolved again against the files as they are now. checkCompiles and allowSyntaxErrors stay on when the kept call had them, and a dry run that was refused stays a dry run until it passes; projectPath and maxSeconds are the kept call's unless given. A batch is kept for 30 minutes, and not across a restart of the server.")] string? retry = null,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Resolve and check every edit without writing. Returns what would change. Default: false.")] bool dryRun = false,
		[Description("Write even when the batch adds syntax errors to a C# file; they are then named in _caution. Default: false — such a batch is refused.")] bool allowSyntaxErrors = false,
		[Description("Compile the batch in a copy of the solution before writing, and write nothing when it adds compile errors, in the files of the batch or in any other. Errors the code already had do not count. Compiles the projects of the changed files and every project built on them, so the cost grows with what depends on the change. Default: false — only the syntax of each file is checked.")] bool checkCompiles = false,
		[Description("With checkCompiles: the seconds the compile check may take, 600 at most. Past it nothing is written: a batch that was not compiled whole is refused, with the errors found so far or, with none, the projects that were not compiled. Default: 60.")] int? maxSeconds = null
	)
	{
		using var scope = BeginTool("roslyn_multi_edit", $"{edits?.Length ?? 0} edit(s)", new { edits = edits?.Select(edit => new { edit?.Edit, edit?.Op, edit?.FilePath, edit?.ProjectPath }), retry, dryRun, allowSyntaxErrors, checkCompiles, maxSeconds });
		
		// A batch the server kept (#652): the edits of this call are changes to it, and what
		// runs from here on is the batch they make, as if it had been sent whole.
		// A blank one is none: kept under it, a batch would have a token no call can name.
		retry = string.IsNullOrWhiteSpace(retry) ? null : retry.Trim();
		
		if(retry is not null) {
			
			if(KeptBatches.Find(retry) is not { } kept)
				
				return scope.Error(new ErrorResult("retry_expired",
					$"No batch is kept under '{retry}': a batch is kept for {KeptBatches.Minutes} minutes, the last {KeptBatches.MaxBatches} of them, until it is written, and not across a restart of the server. Send the whole batch again, without retry."));
			
			if(KeptBatches.Merge(kept.Edits, edits ?? [], out var merged, out var changed, out var added) is { } mergeError)
				
				return scope.Error(mergeError);
			
			scope.Record($"retry of a kept batch of {kept.Edits.Length}: {changed} changed, {added} added");
			
			// The old batch stays as it was: this one cannot run, so it is not what the token names.
			if(merged.Length > MaxEdits)
				
				return scope.Error(new ErrorResult($"{merged.Length} edits with the ones this call adds; the most is {MaxEdits}.",
					"The kept batch is as it was, without the changes of this call. Send what is added as a batch of its own."));
			
			edits = merged;
			
			// A dry run that was refused was asked to write nothing, and its correction is no
			// request to write: it stays a dry run until it passes, and the token of that writes.
			// Writes as it passed, that is: with a change it is another batch, which nobody has
			// seen the result of, and so a dry run again.
			dryRun |= kept.StaysDry || (kept.PassedDry && changed + added > 0);
			
			// A check the kept call asked for is not lost by leaving it out of the retry: the
			// batch would be written unchecked by a call that never said so.
			checkCompiles     |= kept.CheckCompiles;
			allowSyntaxErrors |= kept.AllowSyntaxErrors;
			
			if(string.IsNullOrWhiteSpace(projectPath))
				projectPath = kept.ProjectPath;
			
			maxSeconds ??= kept.MaxSeconds;
		}
		else if(edits?.Any(edit => edit?.Patch is { Length: > 0 }) == true)
			
			return scope.Error(new ErrorResult("An entry of edits has patch, which changes the text of an edit of a kept batch, and the call has no retry.",
				"Pass the retry_token of the batch as retry and give the entry edit: <the number of the edit>, or send the edit with its whole text."));
		else if(edits?.FirstOrDefault(edit => edit?.Edit is not null) is { } numbered)
			
			return scope.Error(new ErrorResult($"An entry of edits has edit: {numbered.Edit}, which names an edit of a kept batch, and the call has no retry.",
				"Pass the retry_token of the batch as retry, or leave edit out of the entries of a new batch."));
		
		if(edits is null or { Length: 0 })
			
			return scope.Error(new ErrorResult("No edits given.", "Pass edits: an array of { op, filePath, ... } entries."));
		
		// What the call was, before a guard below turns projectPath into a resolved one.
		var seconds = maxSeconds ?? DefaultCompileSeconds;
		var asked   = new KeptBatches.Batch(edits, projectPath, checkCompiles, allowSyntaxErrors, seconds, dryRun, false);
		
		// A batch that is not written is kept, and its answer says how to send only what changes.
		// Whatever the call was a retry of gives way to it: the token names the batch that ran
		// last, never one from before a correction.
		MultiEditResult Kept(MultiEditResult result, bool passed = false)
		{
			if(KeptBatches.Keep(retry, passed ? asked with { StaysDry = false, PassedDry = true } : asked) is not { } token)
				
				return result with { Message = result.Message + " The batch is too large to keep for a retry: send it again whole." };
			
			return result with {
				
				RetryToken = token,
				Message    = result.Message + (passed
					? $" To write it, call again with retry: '{token}' and no edits; with edits it is a dry run of the changed batch."
					: $" The batch is kept: call again with retry: '{token}' and only the edits that change, each with edit: <its number> and the fields to change, or for one place of a long content, text or replacement patch: [{{ find, with }}] in place of it; an entry without edit is added to the batch."
						+ (dryRun ? " It stays a dry run until it passes." : "")),
			};
		}
		
		if(edits.Length > MaxEdits)
			
			return scope.Error(new ErrorResult($"{edits.Length} edits in one call; the most is {MaxEdits}.", "Split the batch by file."));
		
		var outcomes = new MultiEditOutcome[edits.Length];
		var places   = new int[edits.Length];
		var files    = new Dictionary<string, BatchFile>(SecurityBoundary.PathComparer);
		var cautions = new List<string>();
		var notFound = new List<(int Edit, string Path)>();
		
		// Every edit is resolved, also after one failed: an answer that names all the edits to
		// correct saves a round for each.
		for(var index = 0; index < edits.Length; index++) {
			
			var edit = edits[index];
			var op   = NormalizeOp(edit?.Op);
			
			MultiEditOutcome Failed(string detail, object? error) => new(index + 1, op ?? edit?.Op ?? "", edit?.FilePath ?? "", false, detail) { Error = error };
			
			if(edit is null || op is null) {
				
				// A missing op is not a misspelled one (#615): "Unknown op ''" sent an agent looking
				// for the name it got wrong, where it had left the field out.
				outcomes[index] = Failed(edit is null ? "This entry of edits is null: an entry is an object with an op, a filePath and the parameters of the tool the op names."
					: string.IsNullOrWhiteSpace(edit.Op)
					? "op is required: each entry of edits names the tool it stands for, one of roslyn_replace_in_file, roslyn_insert_lines, roslyn_replace_in_code, roslyn_write_file."
					: $"Unknown op '{edit.Op}'. An op is one of: roslyn_replace_in_file, roslyn_insert_lines, roslyn_replace_in_code, roslyn_write_file.", null);
				continue;
			}
			
			if(string.IsNullOrWhiteSpace(edit.FilePath)) {
				
				outcomes[index] = Failed("filePath is required.", null);
				continue;
			}
			
			// An edit may name its own workspace (#605): a batch across two of them was refused
			// whole for the one file the call's projectPath did not reach.
			if(!TryResolveProjectArg(string.IsNullOrWhiteSpace(edit.ProjectPath) ? projectPath : edit.ProjectPath, edit.FilePath, out var fileProject, out var projectError)) {
				
				outcomes[index] = Failed(projectError.Error ?? "The project of the file could not be resolved.", projectError);
				continue;
			}
			
			if(!TryResolveFileContext(fileProject, out var rootPath, out var boundary, out var resolveError)) {
				
				outcomes[index] = Failed(resolveError.Error ?? "The workspace of the file could not be resolved.", resolveError);
				continue;
			}
			
			// A whole file (#658), which need not exist: its path goes by the rules of the tool
			// the op names, and its one change is the file.
			if(op == "roslyn_write_file") {
				
				outcomes[index] = PlanWrite(index, edit, fileProject, rootPath, boundary, files, cautions, Failed);
				places[index]   = 1;
				continue;
			}
			
			var fullPath = ResolveFilePath(edit.FilePath, rootPath, boundary, PathUse.Edit, out var pathFailure);
			
			if(fullPath is null) {
				
				// Where a file of this path would be made, by the resolution a write op's own path
				// goes through: compared below with the files the batch creates.
				if(pathFailure is null && TryResolveTargetPath(edit.FilePath, rootPath, boundary, out var wouldBe, out _))
					notFound.Add((index, wouldBe));
				
				outcomes[index] = pathFailure is not null
					? Failed(pathFailure.Message ?? pathFailure.Error ?? "path not resolved", pathFailure)
					: Failed($"File not found: {edit.FilePath}." + (TakenFrom(edit.FilePath, rootPath) is { } from ? " " + from : ""), null);
				continue;
			}
			
			// By the file a name leads to, not by the name: a file and a link to it are one file,
			// and as two they were each written whole, the second over the first's edits.
			var physical = boundary.ResolveAllowed(fullPath) ?? fullPath;
			
			// One read per file, whatever the number of its edits: it is the text every one of
			// them is resolved against.
			if(!files.TryGetValue(physical, out var file)) {
				
				string   content;
				Encoding encoding;
				
				try {
					(content, encoding) = FileReader.ReadForEdit(fullPath, FileReader.DocumentLimit);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					var failure = ReadFailure(ex);
					
					outcomes[index] = Failed(failure.Error ?? "The file could not be read.", failure);
					continue;
				}
				
				// What the file is goes by the file, as its identity does: a link named 'notes.txt'
				// to a C# file is a C# file, whichever name the batch gives first.
				var text = IsCSharpSourcePath(physical) ? SourceText.From(content) : null;
				
				files[physical] = file = new() {
					
					// From the workspace root, as every answer names a file, and not as the edit
					// named it (#622): the end of a path does not say which file was written. An
					// edit with a projectPath of its own has a root of its own, which the answer
					// does not name, so its file is named in full: 'notes.txt' twice, for two
					// workspaces, would not say which backup token is whose.
					Relative    = string.IsNullOrWhiteSpace(edit.ProjectPath) ? TryMakeRelative(fullPath, rootPath) ?? edit.FilePath : fullPath,
					FullPath    = fullPath,
					Physical    = physical,
					ProjectPath = fileProject,
					Root        = rootPath,
					Landed      = CallLanding.Current?.Solution,
					Content     = content,
					Encoding    = encoding,
					Text        = text,
					Tree        = text is null ? null : CSharpSyntaxTree.ParseText(text, ParseOptionsOf(fileProject, fullPath, physical), fullPath),
				};
			}
			
			// The content an edit of the batch gives is the file: a change beside it was made
			// against a text that the batch replaces.
			if(file.Whole) {
				
				outcomes[index] = Failed(WrittenWhole(file, index), null);
				continue;
			}
			
			// The file was read and parsed for the first edit that named it. An edit that names it
			// through another project (#605: an entry's own projectPath) is resolved against that
			// tree, which is only right when the two projects parse the file alike: with other
			// preprocessor symbols a member inside #if is a member in one and text in the other.
			if(file.Tree is not null && !SecurityBoundary.PathComparer.Equals(file.ProjectPath, fileProject)
				&& !Equals(file.Tree.Options, ParseOptionsOf(fileProject, fullPath, physical))) {
				
				outcomes[index] = Failed($"'{edit.FilePath}' is edited in this batch through two projects that parse it differently (preprocessor symbols or language version). Give its edits one projectPath, or send them in two batches.", null);
				continue;
			}
			
			var plan = op switch {
				
				"roslyn_replace_in_file" => PlanTextReplace(edit, file),
				"roslyn_insert_lines"    => PlanInsert(edit, file),
				_                 => PlanCodeReplace(edit, file),
			};
			
			foreach(var note in plan.Notes)
				scope.Record($"edit {index + 1}: {note}");
			
			if(plan.Stop is { } stop) {
				
				// The tool's own answer goes along whole: it is what says which matches there
				// were, or which nodes the file holds instead.
				outcomes[index] = Failed(stop.Answer.Error ?? (stop.Answer as ReplaceInFileResult)?.Message ?? (stop.Answer as ReplaceInCodeResult)?.Message ?? stop.Detail, stop.Answer);
				continue;
			}
			
			foreach(var change in plan.Changes)
				file.Changes.Add((index, change));
			
			foreach(var claim in plan.Claims)
				file.Claims.Add((index, claim));
			
			// Named as files[] names it. An edit that failed keeps the argument: it may have no file.
			outcomes[index] = new(index + 1, op, file.Relative, true, plan.Detail);
			places[index]   = plan.Places;
			
			if(plan.Caution is not null)
				cautions.Add($"Edit {index + 1}: {plan.Caution}");
		}
		
		// An edit of a file the batch creates found no file, whichever of the two came first:
		// it is told why, since "file not found" for a file the same call writes reads as a
		// path that is wrong.
		foreach(var (edit, candidate) in notFound)
			if(files.Values.FirstOrDefault(file => file.IsNew && (SecurityBoundary.PathComparer.Equals(file.FullPath, candidate) || SecurityBoundary.PathComparer.Equals(file.Physical, candidate))) is { } created)
				outcomes[edit] = outcomes[edit] with { Detail = WrittenWhole(created, edit), Error = null };
		
		// Two edits that change the same text have no order that is right: each was written
		// against the text as it was.
		foreach(var file in files.Values) {
			
			foreach(var (first, second) in EditPlan.Overlaps([..file.Claims.Select(claim => claim.Span)])) {
				
				var (firstEdit, secondEdit) = (file.Claims[first].Edit, file.Claims[second].Edit);
				var line                    = LineOf(file.Content, file.Claims[second].Span.Start);
				
				// The first pair an edit is in is the one it is told about.
				foreach(var (edit, other) in new[] { (firstEdit, secondEdit), (secondEdit, firstEdit) })
					if(outcomes[edit].Ok)
						outcomes[edit] = outcomes[edit] with {
							
							Ok     = false,
							Detail = $"Changes the same text as edit {other + 1}, at line {line} of {file.Relative}. Positions refer to the file as it is before the batch: make the two changes in one edit.",
						};
			}
		}
		
		// What a batch is made of, in every entry: the next look at the logs asks whether batches
		// mix kinds and cross files as the runs of single edits did.
		scope.Record($"{string.Join(", ", outcomes.GroupBy(outcome => outcome.Op).Select(group => $"{group.Count()} {group.Key}"))}; {files.Count} file(s)");
		
		var failed = outcomes.Count(outcome => !outcome.Ok);
		
		// Only the edits that cannot be made are listed, and the message, which comes before them,
		// names them (#643): behind ten entries that said ok: true with "1 replacement(s)", the one
		// that did not and the sentence that nothing was written were read past, and the tests
		// were run against files that had not changed.
		if(failed > 0) {
			
			MultiEditOutcome[] unmade = [..outcomes.Where(outcome => !outcome.Ok)];
			
			var which = $"edit{(failed == 1 ? "" : "s")} {string.Join(", ", unmade.Take(20).Select(outcome => outcome.Edit))}{(failed > 20 ? $" and {failed - 20} more" : "")} of {edits.Length} cannot be made";
			
			// "Fine as given", not "can be made": the file as the whole batch leaves it has not been
			// parsed, encoded or compiled yet, and the next answer may refuse it for that.
			var rest  = edits.Length - failed;
			
			return scope.Failed($"{failed} of {edits.Length} edit(s) cannot be made", Kept(new MultiEditResult(false, edits.Length, unmade, null,
				$"Nothing was written: {which}{(rest == 1 ? "; the other one is fine as given" : rest > 1 ? $"; the other {rest} are fine as given" : "")}. edits[] has {(failed == 1 ? "that edit" : "those edits")} only.")));
		}
		
		// The syntax check is on each file as the whole batch leaves it, which is what lets two
		// edits that are each half of a change go in together.
		var broken = new List<MultiEditFile>();
		
		foreach(var file in files.Values) {
			
			// An insertion that would separate a declaration from its doc comment or attributes goes
			// above them, and is said; any other separation is said (#578). After the overlap check,
			// and never across another edit of the batch.
			if(file.Tree is not null && !file.Whole) {
				
				var (placed, detached) = DocAttachment.Check(file.Tree,
					[..file.Changes.Select(change => change.Change)],
					[..file.Changes.Select(change => outcomes[change.Edit].Op == "roslyn_insert_lines")]);
				
				for(var i = 0; i < file.Changes.Count; i++)
					file.Changes[i] = (file.Changes[i].Edit, placed[i]);
				
				if(detached is not null)
					cautions.Add($"In {file.Relative}: {detached}");
			}
			
			file.NewContent = EditPlan.Apply(file.Content, file.Changes.Select(change => change.Change));
			
			if(EditChecks.AddedErrors(file.Physical, file.Tree, file.Content, file.NewContent) is not { Length: > 0 } added)
				continue;
			
			var quoted = $"{added.Length} syntax error(s) in {file.Relative} as the batch leaves it: {ReplaceInFileTool.Quoted(added)}.";
			
			if(allowSyntaxErrors)
				cautions.Add($"The batch added {quoted}");
			else
				broken.Add(new(file.Relative, ChangedLines(file)) { State = "not_written", Error = $"The batch would add {quoted}" });
		}
		
		// A file of a legacy code page keeps it (#601): one that cannot hold a character the batch
		// writes is named, and nothing is written.
		var unwritable = new List<MultiEditFile>();
		
		foreach(var file in files.Values)
			if(!FileWriter.TryEncode(file.NewContent, file.Encoding, out _, out var character))
				unwritable.Add(new(file.Relative, ChangedLines(file)) { State = "not_written", Error = Unencodable(file.Relative, character!, file.Encoding).Error });
		
		if(unwritable.Count > 0)
			
			return scope.Failed("character not in the file's encoding", Kept(new MultiEditResult(false, edits.Length, null, [..unwritable],
				$"Nothing was written: {unwritable.Count} file(s) cannot hold a character the batch writes, named in files[].")
			{
				Hint = "Write the character another way (an escape in a string literal, an entity in markup), or save the file as UTF-8 first; the edit tools keep a file in the code page it is in.",
			}));
		
		if(broken.Count > 0)
			
			return scope.Failed("would add syntax errors", Kept(new MultiEditResult(false, edits.Length, null, [..broken],
				$"Nothing was written: the batch would add syntax errors to {broken.Count} file(s), named in files[]. The line numbers there are those of the file as the batch would leave it.")
			{
				Hint = "Correct the edits of those files. When the batch is one half of a change that a later one completes, pass allowSyntaxErrors: true.",
			}));
		
		// The last check, and before the dry run's answer, which is then the answer to "would this
		// compile" (#630). After the syntax check: a file that does not parse has errors enough.
		string? compiled = null;
		var compiledWhole = false;
		
		if(checkCompiles) {
			
			var said  = cautions.Count;
			var check = await CheckCompilesAsync(files.Values, cautions, seconds, cancellationToken);
			
			// Every caution of the check is something it did not judge.
			compiledWhole = cautions.Count == said;
			
			scope.Record($"compile check: {check.Projects} project(s) in {check.ElapsedMs} ms, {check.Added.Length} error(s) added" + (check.Left.Length > 0 ? $", {check.Left.Length} project(s) left at the limit" : "")
				+ (check.FromLoad > 0 ? $", {check.FromLoad} error(s) set aside as the load's" : ""));
			
			if(check.Added.Length > 0) {
				
				// More than these is one mistake many times over: a removed member with its uses.
				var listed = check.Added.AsSpan(0, Math.Min(check.Added.Length, MaxAddedErrors)).ToArray();
				
				return scope.Failed("would add compile errors", Kept(new MultiEditResult(false, edits.Length, null, null,
					$"Nothing was written: the batch would add {check.Added.Length} compile error(s)"
					+ (listed.Length < check.Added.Length ? $", the first {listed.Length} of them" : "")
					+ " listed in added_errors. The line numbers there are those of the files as the batch would leave them.")
				{
					AddedErrorCount    = check.Added.Length,
					AddedErrors        = DiagnosticPlace.Group(listed) is { Length: > 0 } grouped ? grouped : null,
					AddedErrorsGeneral = DiagnosticPlace.General(listed),
					Hint               = UsingsHint(check.Usings) + "Correct the edits, or add the edits that complete the change (the callers of a changed signature) to the batch. Without checkCompiles the batch is written as it is; a retry keeps the check.",
					Caution            = cautions.Count > 0 ? string.Join(" ", cautions) : null,
				}));
			}
			
			// No errors in half the projects is no verdict, and whoever asked for the check did not
			// ask for a write without one: written with a caution, the batch was in the files
			// before anybody had read that it was never compiled.
			if(check.Left.Length > 0) {
				
				const int byName = 5;
				
				var total = check.Projects + check.Left.Length;
				var names = string.Join(", ", check.Left.Take(byName)) + (check.Left.Length > byName ? $" and {check.Left.Length - byName} more" : "");
				
				return scope.Failed("compile check not finished", Kept(new MultiEditResult(false, edits.Length, null, null,
					$"Nothing was written: the compile check stopped at its limit of {check.LimitSeconds} s with {check.Left.Length} of {total} project(s) not compiled ({names}), so whether the batch compiles is not known."
					+ (check.Uncompared is { } uncompared ? $" {uncompared}." : ""))
				{
					Hint    = (check.LimitSeconds < MaxCompileSeconds ? $"Raise maxSeconds ({MaxCompileSeconds} at most), which a retry may give with no edits. Or send" : "Send")
						+ " the batch without checkCompiles and without retry, which writes it as it is, and check with roslyn_get_diagnostics.",
					Caution = cautions.Count > 0 ? string.Join(" ", cautions) : null,
				}));
			}
			
			// Not beside errors that were set aside either: they may be the code's.
			if(check.Projects > 0 && check.FromLoad == 0)
				// With the errors that were there before and remain (#647): without them the line
				// was read as "it compiles", and a build was run to learn otherwise.
				compiled = $"no new compile errors in {check.Projects} project(s)"
					+ (check.Standing > 0
						? $"; {check.Standing} error(s) that were there before the batch remain"
							+ (check.StandingFiles.Length > 0 ? $" (in {string.Join(", ", check.StandingFiles)})" : "")
							+ ": roslyn_get_diagnostics lists them"
						: "")
					+ (check.AnalyzerNote is { } analyzers ? $". {analyzers}" : "");
		}
		
		var caution = cautions.Count > 0 ? string.Join(" ", cautions) : null;
		
		// Every edit can be made, so the answer names only the ones that changed another number of
		// places than one (a regex, replaceAll, several nodes): the rest it would repeat from the
		// call, at thirty tokens an edit (#490). A caution names its edit by number itself.
		MultiEditOutcome[] telling = [..outcomes.Where((_, index) => places[index] != 1)];
		var named = telling.Length > 0 ? telling : null;
		
		if(dryRun)
			
			return scope.Outcome("dry run", Kept(new MultiEditResult(false, edits.Length, named, [..files.Values.Select(Named)],
				$"Dry run: {edits.Length} edit(s) in {files.Count} file(s) would be made.") { Caution = caution, CompileCheck = compiled }, passed: true));
		
		// A file the batch creates was not there when the batch was resolved, which with a compile
		// check can be minutes ago. One that is there now was made by someone else in between:
		// written as planned it would be replaced without a backup of what it holds, and reported
		// as created. Sent again, the batch finds a file that exists, and writes over it with one.
		// Asked of where the path leads: a link whose target is missing is how a file is made
		// through it, and the link itself is there before and after.
		if(files.Values.Where(file => file.IsNew && File.Exists(file.Physical)).ToArray() is { Length: > 0 } appeared)
			
			return scope.Failed("a file to create exists now", Kept(new MultiEditResult(false, edits.Length, null,
				[..appeared.Select(file => new MultiEditFile(file.Relative, []) { State = "not_written", Error = "The file did not exist when the batch was resolved and exists now." })],
				$"Nothing was written: {appeared.Length} file(s) the batch was to create exist now, named in files[]; they were made while the batch was being checked.")
			{
				Hint    = "Read the file. To write over it, send the batch again: it is then a file that exists, and is backed up first.",
				Caution = caution,
			}));
		
		// Every backup before the first write: a batch whose backups cannot all be saved has
		// changed nothing.
		foreach(var file in files.Values) {
			
			var (token, backupError) = await SaveBackupsAsync(backups, file.FullPath, file.ProjectPath, "roslyn_multi_edit", FileWriter.Encode(file.NewContent, file.Encoding),
				skipPre: file.IsNew, fileState: file.IsNew ? "created" : "modified");
			
			// Nothing was written, so the batch is one to send again, as it is now.
			if(backupError is not null)
				
				return scope.Error(KeptBatches.Keep(retry, asked) is { } again
					? backupError with { Hint = $"{backupError.Hint} Nothing was written, and the batch is kept: call again with retry: '{again}' and no edits.".TrimStart() }
					: backupError with { Hint = $"{backupError.Hint} Nothing was written. The batch is too large to keep for a retry: send it again whole.".TrimStart() });
			
			file.BackupToken = token;
		}
		
		// From here on the batch is being written, and is no longer one to correct.
		KeptBatches.Forget(retry);
		
		var written = new List<MultiEditFile>(files.Count);
		string? writeError = null;
		
		// The files the batch creates first: an edit that uses a new type is then never on disk
		// before the file that declares it, whatever stops the writes in between.
		foreach(var file in files.Values.OrderBy(file => !file.IsNew)) {
			
			// After a write failed, the rest is left alone: half a batch is bad enough.
			if(writeError is not null) {
				
				written.Add(new(file.Relative, []) { State = "not_written" });
				continue;
			}
			
			// The write goes to the workspace this file's edits were resolved in, not the one the
			// last file of the batch landed in.
			if(CallLanding.Current is { } landing)
				landing.Solution = file.Landed;
			
			try {
				
				// A whole file is written as roslyn_write_file writes one: atomically, through a
				// link the boundary allowed, with a missing directory made on the way.
				if(file.Whole) {
					
					var bytes = FileWriter.Encode(file.NewContent, file.Encoding);
					
					await workspace.WriteAndInvalidate(file.ProjectPath, file.FullPath,
						() => FileWriter.ReplaceAtomicAsync(file.FullPath, bytes, AtomicReplace.FollowLink));
				}
				else
					await workspace.ApplyTextChange(file.ProjectPath, file.FullPath, SourceText.From(file.NewContent, file.Encoding));
				
				if(await TryRecoverTruncation(file.Relative, file.FullPath, file.ProjectPath, FileWriter.Encode(file.NewContent, file.Encoding)) is { } truncated)
					writeError = truncated.Error ?? "The file was truncated by the write.";
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException) {
				writeError = $"Write failed — '{file.Relative}' may be in an inconsistent state: {ex.Message}.";
			}
			
			written.Add(writeError is null
				? Named(file) with { BackupToken = file.BackupToken }
				: new(file.Relative, []) { BackupToken = file.BackupToken, State = "failed", Error = writeError });
		}
		
		if(writeError is not null)
			
			return scope.Failed("write failed", new MultiEditResult(false, edits.Length, outcomes, [..written],
				$"The batch was written in part: {writeError} files[] says which files were written, which failed and which were left alone.")
			{
				// A file the batch made has no token, since there was nothing before it (#658).
				Hint = "Undo a written file with roslyn_local_history (action: apply) and its backup_token, or send the edits of the other files again."
					+ (written.Any(file => file.Created == true) ? " A file with created: true was made by the batch and has no backup token: deleting it undoes it, and until then a project that takes every file of its directory compiles it." : "")
					+ (files.Values.Any(file => file.IsNew && written.Any(entry => entry.State == "failed" && entry.File == file.Relative)) ? " The file that failed was being created and has no backup token: if it is there, delete it." : ""),
			});
		
		// What the batch did by hand that a refactoring does (#442), for the log: declarations
		// renamed, and types taken out of a file and written into one the batch created.
		var renames = new List<HandRefactorings.Rename>();
		var removed = new HashSet<(string Kind, string Name)>();
		var moved   = new HashSet<(string Kind, string Name)>();
		
		// The batch is written: nothing found out about it here may fail the call.
		try {
			
			// A new file is parsed as the files beside it in the batch are.
			var like = files.Values.FirstOrDefault(file => file.Tree is not null)?.Tree;
			
			foreach(var file in files.Values) {
				
				if(file.Tree is not null && !file.IsNew) {
					
					var after = HandRefactorings.Parse(file.Tree, file.NewContent);
					var gone  = HandRefactorings.TypesOf(file.Tree.GetRoot() as Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax);
					
					renames.AddRange(HandRefactorings.RenamesIn(file.Tree, after));
					gone.ExceptWith(HandRefactorings.TypesOf(after));
					removed.UnionWith(gone);
				}
				else if(file.IsNew && file.Physical.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
					moved.UnionWith(HandRefactorings.TypesOf(HandRefactorings.Parse(like, file.NewContent)));
			}
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			renames.Clear();
			moved.Clear();
		}
		
		moved.IntersectWith(removed);
		scope.Record(HandRefactorings.LogNote(renames));
		
		if(moved.Count > 0)
			scope.Record($"moved to a new file by hand: {string.Join(", ", moved.Take(5).Select(type => $"{type.Kind} {type.Name}"))}");
		
		// A batch that compiled has its uses in order, wherever they are: only one that was not
		// checked, or not all of it, is told what a text rename leaves.
		return scope.Outcome($"{edits.Length} edit(s) in {files.Count} file(s)", new MultiEditResult(true, edits.Length, named, [..written], null) { Caution = caution, CompileCheck = compiled, Hint = compiled is null || !compiledWhole ? HandRefactorings.Hint(renames) : null });
	}
	
	const int MaxAddedErrors = 50;
	
	// The using directives the added errors come down to (#688), with the names each is for: the
	// correction is then one more edit of the retry, and no search for a namespace.
	static string UsingsHint(CompileCheck.MissingUsing[] usings)
	{
		const int most = 5;
		
		if(usings.Length == 0)
			
			return "";
		
		string[] lines = [..usings
			.GroupBy(missing => (missing.Namespace, missing.File))
			.Select(group => $"'using {group.Key.Namespace};' in {group.Key.File} (for {string.Join(", ", group.Select(missing => missing.Name).Distinct())})")];
		
		return $"Missing using directive(s), each for a name only one type has: {string.Join(", ", lines.Take(most))}{(lines.Length > most ? $" and {lines.Length - most} more" : "")}. "
			+ "Add them with the retry, each as one more edit, or in the content of a file the batch writes whole. ";
	}
	
	const int MaxCompileSeconds = 600;
	
	// The default of maxSeconds, for a call that gives none and retries none.
	const int DefaultCompileSeconds = 60;
	
	/// <summary>
	///     The batches that were not written, kept so that the next call sends only what changes
	///     (#652): a batch of sixty edits refused for one wrong name was sent again whole, twenty
	///     kilobytes to change a word, and a retyped edit can pick up a mistake the first sending
	///     did not have. What is kept is the call, never what it resolved to: a retry puts the batch
	///     together and runs it from the start, against the files as they are then.
	///     <para>
	///         In memory only, bounded by age, number and size, and never in the log: the edits are
	///         the user's source text.
	///     </para>
	/// </summary>
	static class KeptBatches
	{
		internal const int Minutes    = 30;
		internal const int MaxBatches = 8;
		
		// Characters over all kept batches: about 4 MB of text.
		const long MaxChars = 2_000_000;
		
		// StaysDry: the call was a dry run and has not passed yet. PassedDry: it was one and
		// passed, so that the batch as it is may be written, and no other.
		internal sealed record Batch(MultiEditEntry[] Edits, string? ProjectPath, bool CheckCompiles, bool AllowSyntaxErrors, int MaxSeconds, bool StaysDry, bool PassedDry);
		
		static readonly Lock gate = new();
		static readonly Dictionary<string, (Batch Batch, long Chars, long At, long Order)> kept = new(StringComparer.Ordinal);
		
		// Which was kept first is counted, not timed: the clock stands still for 16 ms at a time
		// on Windows, and of two batches kept in one tick the newer could give way.
		static long order;
		
		internal static Batch? Find(string token)
		{
			lock(gate) {
				
				Prune();
				
				return kept.TryGetValue(token, out var entry) ? entry.Batch : null;
			}
		}
		
		internal static void Forget(string? token)
		{
			if(token is null)
				return;
			
			lock(gate)
				kept.Remove(token);
		}
		
		/// <summary>
		///     Keeps a batch, under the token it was retried by when there is one, and answers the
		///     token; null for a batch too large to keep, which is then sent again whole as before.
		/// </summary>
		internal static string? Keep(string? token, Batch batch)
		{
			var chars = batch.Edits.Sum(SizeOf);
			
			lock(gate) {
				
				if(token is not null)
					kept.Remove(token);
				
				if(chars > MaxChars)
					
					return null;
				
				Prune();
				
				// The oldest give way, to the number and to the size.
				while(kept.Count >= MaxBatches || kept.Values.Sum(entry => entry.Chars) + chars > MaxChars)
					kept.Remove(kept.MinBy(entry => entry.Value.Order).Key);
				
				token ??= NewToken();
				
				kept[token] = (batch, chars, Environment.TickCount64, ++order);
				
				return token;
			}
		}
		
		static void Prune()
		{
			var oldest = Environment.TickCount64 - Minutes * 60_000L;
			
			foreach(var token in kept.Where(entry => entry.Value.At < oldest).Select(entry => entry.Key).ToArray())
				kept.Remove(token);
		}
		
		// Short, since an agent types it back; unique among the few that are kept.
		static string NewToken()
		{
			while(true) {
				
				var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3));
				
				if(!kept.ContainsKey(token))
					
					return token;
			}
		}
		
		static long SizeOf(MultiEditEntry? edit) => edit is null ? 0 : 64L
			+ (edit.Op?.Length ?? 0) + (edit.FilePath?.Length ?? 0) + (edit.ProjectPath?.Length ?? 0) + (edit.Pattern?.Length ?? 0)
			+ (edit.Replacement?.Length ?? 0) + (edit.Mode?.Length ?? 0) + (edit.InMember?.Length ?? 0) + (edit.Text?.Length ?? 0)
			+ (edit.InsertAfter?.Length ?? 0) + (edit.InsertBefore?.Length ?? 0) + (edit.NodeKind?.Length ?? 0) + (edit.TextPattern?.Length ?? 0)
			+ (edit.Content?.Length ?? 0)
		;
		
		/// <summary>
		///     The kept batch with a retry's entries applied: one with <c>edit: N</c> changes edit N,
		///     one without is added at the end. The numbers of the kept edits stay as they are, since
		///     they are what the answers named them by.
		/// </summary>
		internal static ErrorResult? Merge(MultiEditEntry[] kept, MultiEditEntry[] changes, out MultiEditEntry[] merged, out int changed, out int added)
		{
			var result = new List<MultiEditEntry>(kept);
			var seen   = new HashSet<int>();
			
			(merged, changed, added) = (kept, 0, 0);
			
			foreach(var change in changes) {
				
				if(change?.Edit is not { } number) {
					
					if(change?.Patch is { Length: > 0 })
						
						return new ErrorResult("An entry has patch and no edit: a patch changes the text of an edit of the kept batch.",
							"Give the entry edit: <the number of the edit to patch>. The batch is still kept.");
					
					if(change is not null) {
						
						result.Add(change);
						added++;
					}
					
					continue;
				}
				
				if(number < 1 || number > kept.Length)
					
					return new ErrorResult($"edit: {number} names no edit of the kept batch, which has {kept.Length}.",
						"An entry with edit changes that edit of the batch; leave edit out of an entry that is to be added. The batch is still kept.");
				
				if(!seen.Add(number))
					
					return new ErrorResult($"Two entries have edit: {number}.", "Give the changes to one edit in one entry. The batch is still kept.");
				
				if(Changed(kept[number - 1], change, number, out var refusal) is not { } now)
					
					return refusal;
				
				result[number - 1] = now;
				changed++;
			}
			
			merged = [..result];
			
			return null;
		}
		
		// An entry that names another op is the edit anew. Any other gives the fields to change,
		// and a field it leaves out stays as it was. The op of the edit itself, repeated, is such
		// an entry too: agents write it out of habit, and taken as a new edit it lost every field
		// that was not sent again.
		static MultiEditEntry? Changed(MultiEditEntry? was, MultiEditEntry change, int number, out ErrorResult? refusal)
		{
			refusal = null;
			
			var patch = change.Patch is { Length: > 0 } given ? given : null;
			
			// Another op only where both are ops: an edit refused for a missing or misspelled op is
			// corrected by the op alone, and a misspelled one in the correction must not cost the
			// edit its fields.
			if(was is null || (NormalizeOp(change.Op) is { } now && NormalizeOp(was.Op) is { } before && now != before)) {
				
				if(patch is null)
					
					return Without(change);
				
				// An edit anew has no kept text: the patch would be of the text it replaces.
				refusal = was is null
					? new($"Edit {number} of the kept batch is empty, so it has no text to patch.", "Send the edit with its op and its fields in place of a patch. The batch is still kept.")
					: new($"The entry for edit: {number} has patch and another op than the edit, which replaces the edit whole.",
						"Send the new edit with its fields, or patch the kept one without naming another op. The batch is still kept.");
				
				return null;
			}
			
			// Where to insert is one thing said in one of three fields: a new one takes the place
			// of the old, or the edit would have two and be refused for it, for good.
			var moved = change.AtLine is not null || change.InsertAfter is not null || change.InsertBefore is not null;
			
			var merged = new MultiEditEntry {
				
				Op            = string.IsNullOrWhiteSpace(change.Op) ? was.Op : change.Op,
				FilePath      = string.IsNullOrWhiteSpace(change.FilePath) ? was.FilePath : change.FilePath,
				ProjectPath   = change.ProjectPath   ?? was.ProjectPath,
				Pattern       = change.Pattern       ?? was.Pattern,
				Replacement   = change.Replacement   ?? was.Replacement,
				Mode          = change.Mode          ?? was.Mode,
				CaseSensitive = change.CaseSensitive ?? was.CaseSensitive,
				InMember      = change.InMember      ?? was.InMember,
				ReplaceAll    = change.ReplaceAll    ?? was.ReplaceAll,
				Text          = change.Text          ?? was.Text,
				AtLine        = moved ? change.AtLine       : was.AtLine,
				InsertAfter   = moved ? change.InsertAfter  : was.InsertAfter,
				InsertBefore  = moved ? change.InsertBefore : was.InsertBefore,
				NodeKind      = change.NodeKind      ?? was.NodeKind,
				TextPattern   = change.TextPattern   ?? was.TextPattern,
				Line          = change.Line          ?? was.Line,
				Column        = change.Column        ?? was.Column,
				Force         = change.Force         ?? was.Force,
				Content       = change.Content       ?? was.Content,
				CreateNew     = change.CreateNew     ?? was.CreateNew,
			};
			
			if(patch is null)
				
				return merged;
			
			// The op of the edit as the entry leaves it: one that corrects a misspelled op and
			// patches the text is one correction, not two calls.
			// An op the entry misspells is no op of the edit: the kept one says which text, and
			// the batch is then refused for the op by name.
			var op = NormalizeOp(merged.Op) ?? NormalizeOp(was.Op);
			
			if(Patched(op, was, change, patch, number, out refusal) is not { } text)
				
				return null;
			
			switch(op) {
				
				case "roslyn_write_file":   merged.Content     = text; break;
				case "roslyn_insert_lines": merged.Text        = text; break;
				default:                     merged.Replacement = text; break;
			}
			
			return merged;
		}
		
		/// <summary>
		///     The long text of a kept edit with a retry's patches made in it (#674): a correction of
		///     one word in a file of 36 KB, or in a replacement of 150 lines, sent the whole text
		///     again, since a field is replaced whole. Which text is the edit's op to say, so a patch
		///     names none: the content of a write, the text of an insertion, the replacement of the
		///     two others. Each <c>find</c> is literal and must be in the text once, as the patches
		///     before it left it: a correction is one place, and a second place is a second patch.
		/// </summary>
		static string? Patched(string? op, MultiEditEntry was, MultiEditEntry change, MultiEditPatch[] patch, int number, out ErrorResult? refusal)
		{
			const string Still = " The batch is still kept.";
			
			var (field, text, sent) = op switch {
				"roslyn_write_file"                                  => ("content", was.Content, change.Content),
				"roslyn_insert_lines"                                => ("text", was.Text, change.Text),
				"roslyn_replace_in_file" or "roslyn_replace_in_code" => ("replacement", was.Replacement, change.Replacement),
				_                                                    => (null, null, null),
			};
			
			refusal = field is null
				? new($"Edit {number} of the kept batch has no valid op, so nothing says which of its texts a patch is for.", "Send the entry with its op and its fields in place of a patch." + Still)
				: sent is not null
					? new($"The entry for edit: {number} has patch and {field}: the patch is of the kept {field}, which the entry replaces.", $"Send one of the two: {field} for the whole text, or patch for places in the kept one." + Still)
					: text is null
						? new($"Edit {number} of the kept batch has no {field} to patch.", $"Send the entry with {field} in place of a patch." + Still)
						: null;
			
			if(refusal is not null || text is null)
				
				return null;
			
			// A patch is typed with the line breaks of the call, the kept text has the ones it was
			// sent with: a find of two lines must not miss for that. A text of both kinds of line
			// break has places only the find as typed matches, which is tried second.
			var crlf = text.Contains("\r\n", StringComparison.Ordinal);
			
			// Every place the find fits, also one that begins inside another: of two such places
			// the result depends on which is taken, and none may be.
			static (int At, int Count) PlacesOf(string text, string find)
			{
				var at    = text.IndexOf(find, StringComparison.Ordinal);
				var count = 0;
				
				for(var next = at; next >= 0; next = text.IndexOf(find, next + 1, StringComparison.Ordinal))
					count++;
				
				return (at, count);
			}
			
			string AsKept(string? given)
			{
				var plain = (given ?? "").Replace("\r\n", "\n");
				
				return crlf ? plain.Replace("\n", "\r\n") : plain;
			}
			
			for(var index = 0; index < patch.Length; index++) {
				
				var find = patch[index]?.Find ?? "";
				var what = patch.Length == 1 ? $"The patch of edit: {number}" : $"Patch {index + 1} of edit: {number}";
				
				// No 'with' is not an empty one: a misspelled name binds as none, and read as
				// empty it removed the text that was found.
				if(find.Length == 0 || patch[index]!.With is null) {
					
					refusal = new($"{what} has no {(find.Length == 0 ? "find" : "with")}.", "A patch is { find, with }: the text to find in the kept " + field + ", and what to put in its place; with: \"\" removes it." + Still);
					
					return null;
				}
				
				// With the kept text's line breaks first, and as typed only where that is nowhere:
				// tried as typed first, a find that begins with a line feed matched behind the
				// carriage return of a pair and left that one standing alone.
				var typed       = find;
				var with        = patch[index]!.With!;
				var (at, count) = PlacesOf(text, find = AsKept(typed));
				
				if(count > 0)
					with = AsKept(with);
				else if(find != typed)
					(at, count) = PlacesOf(text, find = typed);
				
				// In a text of both kinds a find as typed can still begin behind the carriage
				// return of a pair, where a later line of it ends in a line feed alone: the pair
				// is taken whole.
				var taken = find.Length;
				
				if(count == 1 && find[0] == '\n' && at > 0 && text[at - 1] == '\r') {
					
					at--;
					taken++;
				}
				
				if(count != 1) {
					
					refusal = count == 0
						? new($"{what}: its find is not in the kept {field}{(index > 0 ? ", as the patches before it left it" : "")}.", "find is literal, and case and whitespace count. Nothing of this call was applied." + Still)
						: new($"{what}: its find is in the kept {field} {count} times.", "Make find longer, so that it is there once; a second place is a second patch. Nothing of this call was applied." + Still);
					
					return null;
				}
				
				text = string.Concat(text.AsSpan(0, at), with, text.AsSpan(at + taken));
			}
			
			return text;
		}
		
		// The number is the retry's, not the edit's: kept with it, the batch could not be retried
		// a second time without naming every edit a change.
		static MultiEditEntry Without(MultiEditEntry change)
		{
			change.Edit = null;
			
			return change;
		}
	}
	
	sealed record CompileOutcome(DiagnosticPlace[] Added, int Projects, string[] Left, long ElapsedMs, int LimitSeconds, string? Uncompared, int FromLoad, int Standing, string[] StandingFiles, CompileCheck.MissingUsing[] Usings, string? AnalyzerNote);
	
	// The batch's C# files, compiled as the batch leaves them (CompileCheck), one solution at a
	// time: a batch may cross workspaces (#605), and each file's project is a path of its own
	// though most are projects of one solution. What cannot be checked is said in the cautions
	// and never passed over: "no new errors" must not cover a file nobody compiled.
	async Task<CompileOutcome> CheckCompilesAsync(IReadOnlyCollection<BatchFile> files, List<string> cautions, int maxSeconds, CancellationToken cancellationToken)
	{
		var clock      = System.Diagnostics.Stopwatch.StartNew();
		var limit      = TimeSpan.FromSeconds(Math.Clamp(maxSeconds, 0, MaxCompileSeconds));
		var groups     = new Dictionary<SolutionId, (Solution Solution, List<BatchFile> Files)>();
		var uncompiled = new List<string>();
		var caughtUp   = new HashSet<string>(SecurityBoundary.PathComparer);
		
		// The new files whose caution already says why nothing compiled them.
		var explained  = new HashSet<BatchFile>();
		
		// The landing is the call's, and the check moves it from file to file: whatever is built
		// after it, on a path that writes nothing, must find it as it was.
		var landed = CallLanding.Current?.Solution;
		
		try {
			
			foreach(var file in files) {
				
				if(file.Text is null) {
					
					// A project file changes what is compiled and with which references, and only a
					// reload says how.
					if(EditChecks.IsProjectXml(file.Physical))
						cautions.Add($"The compile check does not cover the change to {file.Relative}: a project file takes effect with the reload that follows the write.");
					
					continue;
				}
				
				if(CallLanding.Current is { } landing)
					landing.Solution = file.Landed;
				
				// The check compiles the other files as the workspace holds them, so it takes in
				// what changed on disk first (#647), once per workspace path of the batch.
				if(caughtUp.Add(file.ProjectPath))
					CatchUpWithDisk(file.ProjectPath);
				
				// A workspace that cannot be read is not a file that nothing compiles.
				if(!TryResolveSolution(file.ProjectPath, out var solution, out var fault)) {
					
					cautions.Add($"{file.Relative} was not compiled: {fault.Error ?? "its workspace could not be read"}");
					continue;
				}
				
				if(!groups.TryGetValue(solution.Id, out var group))
					groups[solution.Id] = group = (solution, []);
				
				group.Files.Add(file);
			}
			
			var added    = new List<DiagnosticPlace>();
			var projects = 0;
			var left     = new List<string>();
			var behind   = new List<string>();
			var stale    = new List<LoadErrors.Stale>();
			var fromLoad = 0;
			var standing = 0;
			var standingFiles = new List<string>();
			var usings   = new List<CompileCheck.MissingUsing>();
			var changed  = new List<Project>();
			
			string? uncompared = null;
			
			foreach(var (solution, members) in groups.Values) {
				
				var plan = CompileCheck.Plan(solution, [..members.Select(file => new CompileCheck.Change([file.FullPath, file.Physical], SourceText.From(file.NewContent, file.Encoding), file.IsNew ? OwnersOfNew(solution, file, cautions, explained) : null))]);
				
				uncompiled.AddRange(plan.Untracked.Select(index => members[index]).Where(file => !explained.Contains(file)).Select(file => file.Relative));
				
				if(!plan.HasWork)
					continue;
				
				if(CallLanding.Current is { } landing)
					landing.Solution = members[0].Landed;
				
				// A project that loaded without its references has errors for every name of a package,
				// and new code that uses one would be refused for an error that is the load's.
				if(TryGetHealth(members[0].ProjectPath)?.Covering(solution, plan.ProjectFiles) is { IsHealthy: false } health) {
					
					// A missing import (#707) leaves the project its references: the check compares
					// before and after as for any project, and says what it was made against.
					if(health.OnlyMissingImports)
						cautions.Add($"The compile check ran against a workspace that {health.Problem}.");
					else {
					
					cautions.Add($"The compile check was not run: the workspace {health.Problem}, so its errors would not be the code's. roslyn_check_drift says more.");
					continue;
					}
				}
				
				// The errors before are the workspace's and the errors after the disk's with the
				// batch in it. A file of the batch that the workspace holds another text of shows
				// that it is behind the disk, and then it may be behind in other files too, where
				// nothing compares: a change it has not seen is missing from both sides.
				foreach(var file in members)
					if(new[] { file.FullPath, file.Physical }.SelectMany(path => solution.GetDocumentIdsWithFilePath(path)).Select(solution.GetDocument).OfType<Document>().FirstOrDefault() is { } document
						&& !(await document.GetTextAsync(cancellationToken)).ContentEquals(file.Text!))
						behind.Add(file.Relative);
				
				// A load can be healthy and still lack packages (#603): restored under another
				// configuration, each project has an assets file and every reference it lists, and
				// new code that uses such a package is an unknown name. Asked by the check only of
				// a project with such an error: it reads files.
				var projectPath = members[0].ProjectPath;
				var asked       = new Dictionary<ProjectId, bool>();
				
				bool IsShort(Project project)
				{
					if(asked.TryGetValue(project.Id, out var known))
						
						return known;
					
					LoadErrors.Stale[] found = TryResolveFileContext(projectPath, out _, out var boundary, out _)
						? LoadErrors.StaleRestores([project], boundary, BuildSettingsOf(projectPath))
						: []
					;
					
					stale.AddRange(found);
					
					return asked[project.Id] = found.Length > 0;
				}
				
				// A workspace without project files has no restore to be short of.
				var sourceOnly = TryResolveWorkspaceInfo(projectPath, out _, out var isMSBuild, out _, out _) && !isMSBuild;
				
				var remaining = limit - clock.Elapsed;
				var verdict   = await plan.RunAsync(path => TryMakeRelative(path, members[0].Root), sourceOnly ? null : IsShort, sourceOnly, remaining, cancellationToken);
				
				added.AddRange(verdict.Added);
				left.AddRange(verdict.Left);
				
				projects   += verdict.Projects;
				fromLoad   += verdict.FromLoad;
				standing   += verdict.Standing;
				
				standingFiles.AddRange(verdict.StandingFiles);
				usings.AddRange(verdict.Usings);
				changed.AddRange(plan.ChangedProjects);
				uncompared ??= verdict.Uncompared;
			}
			
			if(uncompiled.Count > 0)
				cautions.Add($"Not compiled, as no loaded project has it as a source file: {string.Join(", ", uncompiled)}.");
			
			if(behind.Count > 0)
				cautions.Add($"The workspace held another text of {string.Join(", ", behind)} than the file on disk, so it is behind the disk and the compile check may have judged other files as they were: roslyn_check_drift says which.");
			
			if(fromLoad > 0)
				cautions.Add($"{fromLoad} error(s) the batch would add are for names, types and namespaces that were not found and were not counted against it: "
					+ (stale.Count > 0
						? $"the restore lacks packages the project files declare, on {LoadErrors.Describe([..stale.DistinctBy(one => one.File, SecurityBoundary.PathComparer)])}, so they may be the load's and not the code's. roslyn_restore_packages restores them; roslyn_get_diagnostics lists the errors."
						: "the workspace was loaded from source files alone, without a project file, and already had such errors, so they may be for references it does not hold. roslyn_get_diagnostics lists the errors."));
			
			// With errors the answer is their list; without, the refusal says the rest itself.
			if(left.Count > 0 && added.Count > 0)
				cautions.Add($"The compile check stopped at its limit of {(int) limit.TotalSeconds} s with {left.Count} project(s) not compiled; the errors listed are those found until then.");
			
			// Asked only for a batch that passed (#688), and of the projects it changes: the note goes
			// with "no new compile errors", which was read as "the build passes".
			var analyzerNote = added.Count == 0 && left.Count == 0 && fromLoad == 0 ? await AnalyzerErrors.NoteAsync(changed, cancellationToken) : null;
			
			// A project two workspaces of the batch hold is named once.
			return new([..added], projects, [..left.Distinct(StringComparer.OrdinalIgnoreCase)], clock.ElapsedMilliseconds, (int) limit.TotalSeconds, uncompared, fromLoad, standing, [..standingFiles.Distinct(SecurityBoundary.PathComparer).Take(3)], [..usings.Distinct()], analyzerNote);
		}
		finally {
			
			if(CallLanding.Current is { } landing)
				landing.Solution = landed;
		}
	}
	
	// An op is the name of the tool it stands for, and is reported under that name. The name
	// without the tools' prefix is taken too, since a batch written that way says what it means;
	// it is named nowhere, because a short name an agent has read is one it will call (#326).
	static string? NormalizeOp(string? op)
	{
		var name = op?.Trim().ToLowerInvariant() ?? "";
		
		if(!name.StartsWith(ToolPrefix, StringComparison.Ordinal))
			name = ToolPrefix + name;
		
		return name is "roslyn_replace_in_file" or "roslyn_insert_lines" or "roslyn_replace_in_code" or "roslyn_write_file" ? name : null;
	}
	
	const string ToolPrefix = "roslyn_";
	
	// An edit that cannot be planned for a reason of the batch's own: an argument its op needs.
	sealed record NoPlan : EditPlan;
	
	static EditPlan Refused(string error, string? hint)
		=> new NoPlan { Stop = new(EditStopKind.Error, error, new ErrorResult(error, hint)) }
	;
	
	static EditPlan PlanTextReplace(MultiEditEntry edit, BatchFile file)
	{
		if(edit.Pattern is null || edit.Replacement is null)
			
			return Refused("roslyn_replace_in_file needs pattern and replacement.", null);
		
		if(!TryResolveMatchMode(edit.Mode, false, "useRegex", MatchMode.Regex, MatchMode.Literal, out var matchMode, out _, out var modeError))
			
			return Refused(modeError, null);
		
		Regex regex;
		
		try {
			regex = BuildEditRegex(edit.Pattern, matchMode, edit.CaseSensitive ?? true);
		}
		catch(ArgumentException ex) {
			return Refused($"Invalid regex pattern: {ex.Message}", null);
		}
		
		// Never as a dry run: the cores word their answers for it, and a batch's dry run must
		// refuse what its write refuses.
		return ReplaceInFileTool.Plan(file.Relative, file.Content, file.Tree, file.Text, edit.Pattern, regex, matchMode, edit.Replacement, true, string.IsNullOrWhiteSpace(edit.InMember) ? null : edit.InMember, edit.ReplaceAll ?? false, false, null);
	}
	
	static EditPlan PlanInsert(MultiEditEntry edit, BatchFile file)
		=> edit.Text is null
			? Refused("roslyn_insert_lines needs text.", null)
			: InsertLinesTool.Plan(file.Content, edit.Text, edit.AtLine, edit.InsertAfter, edit.InsertBefore, file.Text is not null)
	;
	
	static EditPlan PlanCodeReplace(MultiEditEntry edit, BatchFile file)
	{
		if(file.Tree is null || file.Text is null)
			
			return Refused("roslyn_replace_in_code needs a C# source file (.cs).", "Use op roslyn_replace_in_file for this file.");
		
		if(edit.NodeKind is null || !ReplaceInCodeTool.TryParseSyntaxKind(edit.NodeKind, out var kind))
			
			return Refused($"Unknown node kind: {edit.NodeKind}.", "Examples: MethodDeclaration, ConstructorDeclaration, FieldDeclaration, IdentifierName.");
		
		var (line, column) = (edit.Line ?? 0, edit.Column ?? 0);
		
		if(line < 0 || column < 0 || (column > 0 && line == 0))
			
			return Refused($"Line {line}, column {column} is not a valid position.", "Both are 1-based, and column requires line.");
		
		return ReplaceInCodeTool.Plan(file.Tree.GetRoot(), file.Text, file.FullPath, kind, edit.TextPattern, edit.Replacement ?? "", false, edit.Force ?? false, false, true, line, column, validateFile: false);
	}
	
	/// <summary>
	///     The plan of a roslyn_write_file op (#658): the file it names, which need not exist, as one
	///     change that replaces all of its text. The path, the line endings and the encoding go by
	///     the rules the tool has alone, so the batch writes the file that tool would have written.
	///     The file is entered in <paramref name="files"/> as written whole, which is what refuses
	///     every other edit of it.
	/// </summary>
	MultiEditOutcome PlanWrite(int index, MultiEditEntry edit, string fileProject, string rootPath, SecurityBoundary boundary,
		Dictionary<string, BatchFile> files, List<string> cautions, Func<string, object?, MultiEditOutcome> failed)
	{
		if(edit.Content is null)
			
			return failed("roslyn_write_file needs content: the whole text of the file.", null);
		
		var createNew = edit.CreateNew ?? false;
		
		if(!TryResolveWriteTarget(edit.FilePath, createNew, rootPath, boundary, out var fullPath, out var pathError, out var missing))
			
			return missing is not null
				? failed(missing.Error ?? "file not found", missing)
				: failed(pathError!.Message ?? pathError.Error ?? "path not resolved", pathError);
		
		var physical = boundary.ResolveAllowed(fullPath) ?? fullPath;
		
		if(files.TryGetValue(physical, out var other))
			
			return failed(other.Whole
				? $"Edit {other.WrittenBy + 1} of the batch writes the whole of {other.Relative} too. One of the two is the file."
				: $"Other edits of the batch change {other.Relative}, which this one writes whole. The content given is the file: put those changes in it, or leave this edit out.", null);
		
		string?  existing = null;
		Encoding encoding = FileWriter.Utf8NoBom;
		
		// A file that is not there is a new one; any other failure to read is one, since the file
		// would be written over without a backup of what it held.
		try {
			(existing, encoding) = FileReader.ReadForEdit(fullPath, FileReader.DocumentLimit);
		}
		catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) { }
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			var failure = ReadFailure(ex);
			
			return failed(failure.Error ?? "The file could not be read.", failure);
		}
		
		var (content, lineEndings, _) = WriteFileTool.WithLineEndings(edit.Content, existing, fullPath, rootPath, boundary);
		
		// The text before is what the syntax check compares with: for a new file nothing, so
		// every error of the content counts as added.
		var before = existing ?? "";
		var text   = IsCSharpSourcePath(physical) ? SourceText.From(before) : null;
		
		var file = new BatchFile {
			
			Relative    = string.IsNullOrWhiteSpace(edit.ProjectPath) ? TryMakeRelative(fullPath, rootPath) ?? edit.FilePath : fullPath,
			FullPath    = fullPath,
			Physical    = physical,
			ProjectPath = fileProject,
			Root        = rootPath,
			Landed      = CallLanding.Current?.Solution,
			Content     = before,
			Encoding    = encoding,
			Text        = text,
			Tree        = text is null ? null : CSharpSyntaxTree.ParseText(text, ParseOptionsOf(fileProject, fullPath, physical), fullPath),
			WrittenBy   = index,
			IsNew       = existing is null,
			LineEndings = lineEndings,
		};
		
		file.Changes.Add((index, new TextChange(new TextSpan(0, before.Length), content)));
		file.Claims.Add((index, new TextSpan(0, before.Length)));
		
		files[physical] = file;
		
		// Said for a file nobody asked to be created, as the tool says it alone: the path may
		// have been meant to name one that exists, with a typing error in it.
		if(file.IsNew && !createNew)
			cautions.Add($"Edit {index + 1}: '{file.Relative}' does not exist and is created by the batch. If a file that exists was meant, this path named none.");
		
		var lines = SourceText.From(content).Lines.Count;
		
		return new(index + 1, "roslyn_write_file", file.Relative, true, $"{lines} line(s), {(file.IsNew ? "created" : "written over")}");
	}
	
	/// <summary>What an edit is told whose file another edit of the batch writes whole.</summary>
	static string WrittenWhole(BatchFile file, int index)
		=> $"Edit {file.WrittenBy + 1} of the batch writes the whole of {file.Relative}{(file.IsNew ? ", which does not exist yet" : "")}, and one edit cannot build on another: the content given there is the file. Put this change in that content, or send it in a call of its own afterwards."
	;
	
	/// <summary>A file of the batch as the answer names it, with what says that it was created.</summary>
	static MultiEditFile Named(BatchFile file)
		=> new(file.Relative, ChangedLines(file)) { Created = file.IsNew ? true : null, LineEndings = file.Whole ? file.LineEndings : null }
	;
	
	/// <summary>
	///     The projects the compile check adds a new file to, or none where the project it lies
	///     in lists its Compile items itself: nothing compiles the file there until it is named in
	///     the project file, and a check that compiled it would vouch for a build that fails.
	/// </summary>
	static ProjectId[] OwnersOfNew(Solution solution, BatchFile file, List<string> cautions, HashSet<BatchFile> explained)
	{
		// A path that is a document already (a file a project names that is missing on disk)
		// gets its text as any document does, and nothing has to be said about it.
		if(new[] { file.FullPath, file.Physical }.SelectMany(path => solution.GetDocumentIdsWithFilePath(path)).Any(id => solution.GetDocument(id) is not null))
			
			return [];
		
		var owners = CompileCheck.OwnersOf(solution, file.FullPath, out var projectFile);
		
		if(projectFile is null || !CodeActionApplyTool.ListsCompileItemsExplicitly(projectFile))
			
			return owners;
		
		cautions.Add($"The new file {file.Relative} was not compiled: '{Path.GetFileName(projectFile)}' lists its Compile items itself, so the file is in no project until it is added there.");
		explained.Add(file);
		
		return [];
	}
	
	static int LineOf(string content, int position)
		=> 1 + content.AsSpan(0, Math.Clamp(position, 0, content.Length)).Count('\n')
	;
	
	// The lines of the new text the changes of a file wrote, or, for a deletion, the line it was
	// made on. Each change sits in the new text where it sat in the old one, moved by what the
	// changes before it added or took away.
	static LineRange[] ChangedLines(BatchFile file)
	{
		var newText = SourceText.From(file.NewContent);
		var lines   = new SortedSet<int>();
		var shift   = 0;
		
		foreach(var (_, change) in file.Changes.OrderBy(change => change.Change.Span.Start).ThenBy(change => change.Change.Span.Length)) {
			
			var length = change.NewText?.Length ?? 0;
			var start  = Math.Clamp(change.Span.Start + shift, 0, newText.Length);
			
			// An insertion behind a last line that had no line break begins with one: it has
			// written the lines after that break, not the line the break now ends. Only there: a
			// text that opens with a blank line anywhere else has written that blank line.
			var behindLastLine = change.Span.Start == file.Content.Length && file.Content.Length > 0 && file.Content[^1] != '\n';
			
			var lead = !behindLastLine || change.Span.Length > 0 || change.NewText is not { Length: > 1 } written ? 0
				: written.StartsWith("\r\n", StringComparison.Ordinal) && written.Length > 2 ? 2
				: written[0] == '\n' ? 1
				: 0
			;
			
			start = Math.Min(start + lead, newText.Length);
			
			var end = Math.Clamp(start + Math.Max(0, length - lead - 1), 0, newText.Length);
			
			// A change that ends in a line break has written the line before the break, not the
			// one after it.
			if(end > start && end < file.NewContent.Length && file.NewContent[end] == '\n')
				end--;
			
			for(var line = newText.Lines.GetLinePosition(start).Line; line <= newText.Lines.GetLinePosition(end).Line; line++)
				lines.Add(line + 1);
			
			shift += length - change.Span.Length;
		}
		
		return MultiEditResult.Ranges(lines);
	}
}

/// <summary>
///     One edit of a <c>roslyn_multi_edit</c> batch: the tool it stands for, the file, and that
///     tool's parameters. Only the ones of its <see cref="Op"/> are read.
/// </summary>
internal sealed class MultiEditEntry
{
	[Description("Only with retry: the 1-based number of the edit of the kept batch that this entry changes. The fields given replace that edit's and a field left out stays; a new atLine, insertAfter or insertBefore takes the place of the old one. An entry that names another op than the edit has replaces the edit whole. Without edit, the entry is added to the batch.")]
	public int? Edit { get; set; }
	
	[Description("Only with retry and edit: places to change in the long text of the kept edit, in place of sending that text again. Each is { find, with }, made in order in the edit's content (roslyn_write_file), text (roslyn_insert_lines) or replacement (the two others): find is literal and must be there exactly once.")]
	public MultiEditPatch[]? Patch { get; set; }
	
	[Description("The kind of edit: 'roslyn_replace_in_file' (pattern, replacement; optional mode, caseSensitive, inMember, replaceAll), 'roslyn_insert_lines' (text, and one of atLine, insertAfter, insertBefore), 'roslyn_replace_in_code' (nodeKind; optional textPattern, replacement, line, column, force) or 'roslyn_write_file' (content; optional createNew). Each takes the parameters of the tool of that name.")]
	public string Op { get; set; } = "";
	
	[Description("Relative path to the file from the workspace root.")]
	public string FilePath { get; set; } = "";
	
	[Description("Optional: the projectPath for this one edit, when its file is in another workspace than the rest of the batch. Default: the call's projectPath.")]
	public string? ProjectPath { get; set; }
	
	[Description("roslyn_replace_in_file: the pattern to find; literal unless mode says otherwise. A literal pattern must match once, or pass replaceAll.")]
	public string? Pattern { get; set; }
	
	[Description("roslyn_replace_in_file: the replacement text. roslyn_replace_in_code: the new text of the node; empty or omitted deletes the node.")]
	public string? Replacement { get; set; }
	
	[Description("roslyn_replace_in_file: 'literal' (default), 'regex' or 'glob'.")]
	public string? Mode { get; set; }
	
	[Description("roslyn_replace_in_file: case-sensitive matching. Default: true.")]
	public bool? CaseSensitive { get; set; }
	
	[Description("roslyn_replace_in_file, C# files: count only the matches inside this declaration, e.g. 'Foo' or 'Type.Foo'.")]
	public string? InMember { get; set; }
	
	[Description("roslyn_replace_in_file: replace every match of a literal pattern. Default: false.")]
	public bool? ReplaceAll { get; set; }
	
	[Description("roslyn_insert_lines: the text to insert; may hold several lines.")]
	public string? Text { get; set; }
	
	[Description("roslyn_insert_lines: the 1-based line to insert before, in the file as it is before the batch.")]
	public int? AtLine { get; set; }
	
	[Description("roslyn_insert_lines: insert after the first line that contains this literal text; with line breaks, after the last of the consecutive lines it matches.")]
	public string? InsertAfter { get; set; }
	
	[Description("roslyn_insert_lines: insert before the first line that contains this literal text; with line breaks, before the first of the consecutive lines it matches.")]
	public string? InsertBefore { get; set; }
	
	[Description("roslyn_replace_in_code: the syntax node kind, e.g. 'method', 'property', 'class', 'IfStatement'.")]
	public string? NodeKind { get; set; }
	
	[Description("roslyn_replace_in_code: the declared name of the node (for other nodes, text it contains).")]
	public string? TextPattern { get; set; }
	
	[Description("roslyn_replace_in_code: the 1-based line the node starts on, in the file as it is before the batch. Default: 0 — any line.")]
	public int? Line { get; set; }
	
	[Description("roslyn_replace_in_code: the 1-based column the node starts at. Requires line. Default: 0 — any column.")]
	public int? Column { get; set; }
	
	[Description("roslyn_replace_in_code: replace every matching node. Default: false.")]
	public bool? Force { get; set; }
	
	[Description("roslyn_write_file: the whole content of the file, which is created or written over. No other edit of the batch may name the file.")]
	public string? Content { get; set; }
	
	[Description("roslyn_write_file: true creates the file together with any directory that is missing. Default: false — a new file is created only when its path has a directory and that directory exists.")]
	public bool? CreateNew { get; set; }
}

/// <summary>One place to change in the kept text of an edit of <c>roslyn_multi_edit</c> (#674).</summary>
internal sealed class MultiEditPatch
{
	[Description("The text to find in the kept text: literal, and there exactly once.")]
	public string Find { get; set; } = "";
	
	[Description("What to put in its place. Required; an empty string removes the text found.")]
	public string? With { get; set; }
}
