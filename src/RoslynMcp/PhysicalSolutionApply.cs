using System.Security.Cryptography;
using Microsoft.CodeAnalysis;

namespace RoslynMcp;

internal enum PhysicalFileOperation
{
	Write,
	Create,
	Delete
}

internal enum PhysicalApplyState
{
	Written,
	Deleted,
	Untouched,
	Truncated,
	Uncertain
}

internal sealed record PhysicalFilePlan(
	string                Path,
	PhysicalFileOperation Operation,
	ExpectedFileState     OriginalState,
	string?               OriginalHash,
	byte[]?               IntendedBytes,
	string?               IntendedHash
);

internal sealed record PhysicalFileResult(
	string             Path,
	PhysicalApplyState State,
	string?            Error
);

internal sealed record PhysicalApplyReport(
	string?                           ExecutionError,
	IReadOnlyList<PhysicalFileResult> Files,
	IReadOnlyList<string>             ReplacedLinks)
{
	public int FilesWritten => Files.Count(file => file.State == PhysicalApplyState.Written);
	public int FilesDeleted => Files.Count(file => file.State == PhysicalApplyState.Deleted);
	
	public bool AllFilesReachedIntendedState =>
		Files.All(file => file.State is PhysicalApplyState.Written or PhysicalApplyState.Deleted);
	
	public bool Succeeded =>
		ExecutionError is null
		&& AllFilesReachedIntendedState;
	
	public bool IsPartial =>
		Files.Any(file => file.State is PhysicalApplyState.Written or PhysicalApplyState.Deleted)
		&& Files.Any(file => file.State is not (PhysicalApplyState.Written or PhysicalApplyState.Deleted));
}

internal sealed class PhysicalSolutionApplyPlan
{
	PhysicalSolutionApplyPlan(PhysicalFilePlan[] files)
	{
		Files = files;
	}
	
	public PhysicalFilePlan[] Files { get; }
	
	public static async Task<PhysicalSolutionApplyPlan> BuildAsync(
		Solution baseSolution,
		Solution newSolution,
		IReadOnlyDictionary<string, PreviewFileState>? previewFileStates,
		CancellationToken cancellationToken = default)
	{
		if(previewFileStates is null)
			throw new PhysicalApplyPlanException("The preview does not contain physical file states.");
		
		var candidates = new Dictionary<string, List<PhysicalFileCandidate>>(SecurityBoundary.PathComparer);
		
		foreach(var projectChange in newSolution.GetChanges(baseSolution).GetProjectChanges()) {
			
			// The three kinds of text document a change can write. They differ only in how a
			// solution hands them out; added documents are source documents only.
			foreach(var documentId in projectChange.GetChangedDocuments().Concat(projectChange.GetAddedDocuments()))
				AddWritten(candidates, previewFileStates, newSolution.GetDocument(documentId));
			
			foreach(var documentId in projectChange.GetChangedAdditionalDocuments())
				AddWritten(candidates, previewFileStates, newSolution.GetAdditionalDocument(documentId));
			
			foreach(var documentId in projectChange.GetChangedAnalyzerConfigDocuments())
				AddWritten(candidates, previewFileStates, newSolution.GetAnalyzerConfigDocument(documentId));
			
			foreach(var documentId in projectChange.GetRemovedDocuments()) {
				
				var document = baseSolution.GetDocument(documentId);
				
				if(document?.FilePath is null || !newSolution.GetDocumentIdsWithFilePath(document.FilePath).IsEmpty)
					continue;
				
				AddCandidate(candidates, document.FilePath, new PhysicalFileCandidate(null));
			}
		}
		
		var files = new List<PhysicalFilePlan>(candidates.Count);
		
		foreach(var (path, pathCandidates) in candidates) {
			
			if(!previewFileStates.TryGetValue(path, out var original))
				throw new PhysicalApplyPlanException($"The preview does not contain an original state for '{path}'.");
			
			var writeCandidates = pathCandidates
				.Where(candidate => candidate.IntendedBytes is not null)
			;
			var hasDelete = pathCandidates.Any(candidate => candidate.IntendedBytes is null);
			
			if(hasDelete && writeCandidates.Any())
				throw new PhysicalApplyPlanException($"The solution both writes and deletes the physical path '{path}'.");
			
			if(hasDelete) {
				
				files.Add(new PhysicalFilePlan(
					path,
					PhysicalFileOperation.Delete,
					original.ExpectedState,
					original.ContentHash,
					null,
					null));
				
				continue;
			}
			
			var intendedContents = writeCandidates
				.Select(candidate => candidate.IntendedBytes!)
				.ToArray()
			;
			var intendedHashes = intendedContents
				.Select(ComputeHash)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray()
			;
			
			if(intendedHashes.Length != 1)
				throw new PhysicalApplyPlanException(
					$"Linked documents propose divergent contents for the physical path '{path}'.");
			
			var intendedBytes = intendedContents[0];
			var operation = original.ExpectedState == ExpectedFileState.Absent
				? PhysicalFileOperation.Create
				: PhysicalFileOperation.Write
			;
			
			files.Add(new PhysicalFilePlan(
				path,
				operation,
				original.ExpectedState,
				original.ContentHash,
				intendedBytes,
				intendedHashes[0]));
		}
		
		if(files.Count == 0)
			throw new PhysicalApplyPlanException("The previewed solution contains no physical file changes.");
		
		return new PhysicalSolutionApplyPlan(files.ToArray());
	}
	
	public string? ValidateCurrentState()
	{
		foreach(var file in Files) {
			
			if(ValidateCurrentState(file) is { } error)
				return error;
		}
		
		return null;
	}
	
	public static string? ValidateCurrentState(PhysicalFilePlan file) => ValidateCurrentState(file, file.Path);
	
	/// <summary>
	///     The stale check of one entry, read at <paramref name="at"/>: the place the apply writes
	///     it to (#583). The messages name the entry's own path, the one the change was previewed under.
	/// </summary>
	public static string? ValidateCurrentState(PhysicalFilePlan file, string at)
	{
		try {
			
			if(file.OriginalState == ExpectedFileState.Absent) {
				
				return File.Exists(at)
					? $"Apply aborted — '{file.Path}' was created after preview."
					: null;
			}
			
			if(!File.Exists(at))
				return $"Apply aborted — '{file.Path}' no longer exists.";
			
			var currentHash = ComputeFileHash(at);
			
			return string.Equals(currentHash, file.OriginalHash, StringComparison.OrdinalIgnoreCase)
				? null
				: $"Apply aborted — '{file.Path}' changed after preview.";
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return $"Apply aborted — the current state of '{file.Path}' could not be verified: {ex.Message}";
		}
	}
	
	/// <summary>
	///     What became of each entry, read at the place the apply wrote or deleted it
	///     (<paramref name="at"/>, in plan order, #583), and reported under the entry's own path.
	///     An entry without a place there, in an apply that never worked its targets out, is read
	///     at its own path.
	/// </summary>
	public PhysicalFileResult[] Verify(IReadOnlyList<string?> at)
	{
		var results = new PhysicalFileResult[Files.Length];
		
		for(var index = 0; index < Files.Length; index++)
			results[index] = Verify(Files[index], index < at.Count && at[index] is { } place ? place : Files[index].Path);
		
		return results;
	}
	
	static PhysicalFileResult Verify(PhysicalFilePlan file, string at)
	{
		try {
			
			if(file.Operation == PhysicalFileOperation.Delete) {
				
				if(!File.Exists(at))
					return new PhysicalFileResult(file.Path, PhysicalApplyState.Deleted, null);
				
				var deleteActualHash = ComputeFileHash(at);
				
				return string.Equals(deleteActualHash, file.OriginalHash, StringComparison.OrdinalIgnoreCase)
					? new PhysicalFileResult(file.Path, PhysicalApplyState.Untouched, null)
					: new PhysicalFileResult(
						file.Path,
						PhysicalApplyState.Uncertain,
						"File still exists and matches neither the intended deleted state nor its original content.");
			}
			
			if(!File.Exists(at)) {
				
				return file.Operation == PhysicalFileOperation.Create
					? new PhysicalFileResult(file.Path, PhysicalApplyState.Untouched, null)
					: new PhysicalFileResult(
						file.Path,
						PhysicalApplyState.Truncated,
						"Existing file is missing after application.");
			}
			
			// Streamed: verifying needs a hash and a length, not the content, so no size limit
			// applies — a file that grew past one would otherwise read as Uncertain.
			var (actualHash, actualLength) = ComputeFileHashAndLength(at);
			
			if(string.Equals(actualHash, file.IntendedHash, StringComparison.OrdinalIgnoreCase))
				return new PhysicalFileResult(file.Path, PhysicalApplyState.Written, null);
			
			if(file.OriginalState == ExpectedFileState.Exists
				&& string.Equals(actualHash, file.OriginalHash, StringComparison.OrdinalIgnoreCase))
				return new PhysicalFileResult(file.Path, PhysicalApplyState.Untouched, null);
			
			if(file.IntendedBytes!.Length > 0 && actualLength <= 4)
				return new PhysicalFileResult(
					file.Path,
					PhysicalApplyState.Truncated,
					"File is empty or nearly empty after application.");
			
			return new PhysicalFileResult(
				file.Path,
				PhysicalApplyState.Uncertain,
				"File content matches neither the original nor intended hash.");
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return new PhysicalFileResult(
				file.Path,
				PhysicalApplyState.Uncertain,
				$"Physical file state could not be verified: {ex.Message}");
		}
	}
	
	/// <summary>
	///     Enters the file of one text document the change writes, with the bytes the preview intends
	///     for it. One method for source, additional and analyzer-config documents, which all are a
	///     <see cref="TextDocument"/>, so that the three cannot come to differ in what they require
	///     of the preview (#324). A document without a file path is no file to write and is passed over.
	/// </summary>
	static void AddWritten(
		IDictionary<string, List<PhysicalFileCandidate>> candidates,
		IReadOnlyDictionary<string, PreviewFileState> previewFileStates,
		TextDocument? document)
	{
		if(document?.FilePath is null)
			
			return;
		
		if(!previewFileStates.TryGetValue(document.FilePath, out var previewState)
			|| previewState.IntendedBytes is null)
			throw new PhysicalApplyPlanException(
				$"The preview does not contain intended bytes for '{document.FilePath}'.");
		
		AddCandidate(candidates, document.FilePath, new PhysicalFileCandidate(previewState.IntendedBytes));
	}
	
	static void AddCandidate(
		IDictionary<string, List<PhysicalFileCandidate>> candidates,
		string path,
		PhysicalFileCandidate candidate)
	{
		if(!candidates.TryGetValue(path, out var pathCandidates)) {
			
			pathCandidates = [];
			candidates.Add(path, pathCandidates);
		}
		
		pathCandidates.Add(candidate);
	}
	
	static string ComputeFileHash(string path) => ComputeFileHashAndLength(path).Hash;
	
	// Both from one open stream, which follows a symbolic link: FileInfo.Length of a link on
	// Windows is the link's own (0), and a second open could see a different file.
	static (string Hash, long Length) ComputeFileHashAndLength(string path)
	{
		using var stream = FileReader.OpenUnbounded(path);
		
		var length = stream.Length;
		var hash   = SHA256.HashData(stream);
		
		return (Convert.ToHexString(hash), length);
	}
	
	static string ComputeHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
	
	sealed record PhysicalFileCandidate(byte[]? IntendedBytes);
}

internal sealed class PhysicalSolutionApplier
{
	static readonly SemaphoreSlim applyGate = new(1, 1);
	
	readonly WorkspaceResolver workspace;
	readonly BackupStore      backups;
	
	public PhysicalSolutionApplier(WorkspaceResolver workspace, BackupStore backups)
	{
		this.workspace = workspace;
		this.backups   = backups;
	}
	
	/// <summary>
	///     Why <paramref name="plan"/> cannot be applied because of how its files are linked, or
	///     null when nothing stands in the way: two documents that are one file on disk, with
	///     different contents proposed for them, or a file the workspace boundary does not allow
	///     (#335). Nothing is written.
	///     <para>
	///         Asked before anything is spent on the change — by the preview tools before they
	///         hand out a token, and by the apply tools before they prepare backups — so that a
	///         change that can never be applied costs neither (#338).
	///     </para>
	/// </summary>
	public static string? FindTargetConflict(PhysicalSolutionApplyPlan plan, SecurityBoundary boundary)
	{
		try {
			
			ResolveWriteTargets(plan, boundary);
			
			return null;
		}
		catch(PhysicalApplyPlanException ex) {
			
			return ex.Message;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			// A file that cannot be examined is not a conflict. The apply itself will say so.
			return null;
		}
	}
	
	/// <summary>
	///     The same for a change that has no plan yet: a preview's two solutions and file states.
	///     A change no plan can be built from has no conflict to report here; the apply tool
	///     reports why it cannot be planned.
	/// </summary>
	public static async Task<string?> FindTargetConflictAsync(
		Solution baseSolution,
		Solution newSolution,
		IReadOnlyDictionary<string, PreviewFileState> previewFileStates,
		SecurityBoundary boundary,
		CancellationToken cancellationToken)
	{
		PhysicalSolutionApplyPlan plan;
		
		try {
			plan = await PhysicalSolutionApplyPlan.BuildAsync(baseSolution, newSolution, previewFileStates, cancellationToken);
		}
		catch(PhysicalApplyPlanException) {
			
			return null;
		}
		
		return FindTargetConflict(plan, boundary);
	}
	
	public async Task PrepareBackupsAsync(
		PhysicalSolutionApplyPlan plan,
		string projectPath,
		string operation)
	{
		foreach(var file in plan.Files) {
			
			if(file.Operation != PhysicalFileOperation.Create)
				await backups.SavePreAsync(file.Path, projectPath, operation);
			
			if(file.Operation != PhysicalFileOperation.Delete)
				await backups.SavePostAsync(file.Path, projectPath, operation, file.IntendedBytes!);
		}
	}
	
	public async Task<PhysicalApplyReport> ApplyAsync(
		PhysicalSolutionApplyPlan plan,
		string projectPath,
		CancellationToken cancellationToken = default)
	{
		await applyGate.WaitAsync(cancellationToken);
		
		try {
			
			// First of the layered stale checks: guard the whole plan up front, before touching any
			// file, so an apply against a preview that no longer matches disk fails fast and clean.
			var executionError = plan.ValidateCurrentState();
			
			WriteTarget?[] targets = [];
			
			// Two steps, each with its own catch. Working out the targets writes nothing, so a
			// failure there can say "no files were modified"; a failure while writing cannot,
			// and the two must not share a handler that says it for both.
			if(executionError is null) {
				
				try {
					
					// Worked out for the whole plan before the first write: two entries that
					// disagree about one file must fail the apply while nothing has changed yet.
					targets = ResolveWriteTargets(plan, workspace.GetSecurityBoundary(projectPath));
				}
				catch(Exception ex) when(ex is not OutOfMemoryException and not OperationCanceledException) {
					
					// A conflict between two entries (PhysicalApplyPlanException), or a link
					// that could not be examined. The tools ask FindTargetConflict before they
					// prepare backups; a conflict here means a link changed since that check.
					executionError = $"Apply aborted — {ex.Message} No files were modified.";
				}
			}
			
			if(executionError is null) {
				
				try {
					
					await ApplyWritesAsync(plan, targets, projectPath, cancellationToken);
				}
				catch(Exception ex) when(ex is not OutOfMemoryException and not OperationCanceledException) {
					
					executionError = ex.Message;
				}
			}
			
			if(executionError is null) {
				
				try {
					
					ApplyDeletes(plan, targets, projectPath, cancellationToken);
				}
				catch(Exception ex) when(ex is not OutOfMemoryException and not OperationCanceledException) {
					
					executionError = ex.Message;
				}
			}
			
			var results = plan.Verify([..targets.Select(target => target?.Path)]);
			
			return new PhysicalApplyReport(executionError, results, ReplacedLinks(plan, targets, results));
		}
		finally {
			
			applyGate.Release();
		}
	}
	
	/// <summary>
	///     Where one plan entry is written or deleted. <paramref name="Path"/> is the place the workspace
	///     boundary resolved for it, with no link left in it: the file the swap happens at, or the one removed.
	/// </summary>
	/// <param name="FollowsLink">The document is a link and <paramref name="Path"/> is where it leads.</param>
	/// <param name="ReplacesLink">The document is a link the boundary does not allow to be followed — it leads out of the workspace, or where it leads cannot be worked out — and is replaced where it sits.</param>
	/// <param name="SharedWithEarlier">An earlier entry writes this same file with the same content; this one writes nothing.</param>
	sealed record WriteTarget(string Path, bool FollowsLink, bool ReplacesLink, bool SharedWithEarlier)
	{
		/// <summary>The document is a link that is not followed: replaced where it sits by a write, or removed by a delete.</summary>
		public bool MeetsLink { get; init; }
	}
	
	/// <summary>
	///     Where each entry of <paramref name="plan"/> is written or deleted, in plan order.
	///     <para>
	///         Every entry goes to the path the workspace boundary resolved for it
	///         (<see cref="TargetOf"/>, #583), not to its path as written: asking yes or no about
	///         a path and then writing to that path left room for a directory link above the file
	///         to be pointed elsewhere in between, and a file about to be created, which has no
	///         content to be found stale, went wherever the link then led.
	///     </para>
	///     <para>
	///         A document that is a symbolic link is written <b>through</b> the link when the
	///         workspace boundary allows where it leads, so the link stays and the file behind it
	///         changes — the same as every other write tool (#322, #334). A link that leads out
	///         of the workspace is not followed: it is replaced where it sits by a regular file,
	///         and the file it pointed at is left alone.
	///     </para>
	///     <para>
	///         Two entries can then name one file: a link and its target, or one file reached
	///         through a linked directory. The first one writes it. A later one with the same
	///         intended content is marked as shared and writes nothing — its own stale check
	///         would otherwise see the first write and report a partial apply that did not
	///         happen. A later one with different content cannot be applied at all.
	///     </para>
	///     <para>
	///         Every entry, a delete included, must be a path the boundary allows (#335); for a
	///         document that is itself a link, the directory it sits in. A plan with one that is
	///         not cannot be applied at all.
	///     </para>
	/// </summary>
	/// <exception cref="PhysicalApplyPlanException">Two entries propose different contents for one file, or an entry is outside the workspace boundary.</exception>
	static WriteTarget?[] ResolveWriteTargets(PhysicalSolutionApplyPlan plan, SecurityBoundary boundary)
	{
		var targets     = new WriteTarget?[plan.Files.Length];
		var writers     = new Dictionary<string, PhysicalFilePlan>(SecurityBoundary.PathComparer);
		var directories = new Dictionary<string, string>(SecurityBoundary.PathComparer);
		
		List<string>? refused = null;
		
		// Where a file really is: its directory with every link followed, and its own name. The
		// directory is resolved once per directory — a change touches many files in few of them.
		string Located(string path)
		{
			if(Path.GetDirectoryName(path) is not { } directory)
				
				return path;
			
			if(!directories.TryGetValue(directory, out var resolved)) {
				
				resolved = SecurityBoundary.ResolveLinks(directory) ?? directory;
				
				// On Windows a directory has spellings no link accounts for, a substituted or
				// mapped drive among them (#335): one file reached through a junction, which
				// names the real drive, and directly was taken for two.
				if(OperatingSystem.IsWindows())
					resolved = SecurityBoundary.FinalForm(resolved) ?? resolved;
				
				directories.Add(directory, resolved);
			}
			
			return Path.Combine(resolved, Path.GetFileName(path));
		}
		
		for(var index = 0; index < plan.Files.Length; index++) {
			
			var file = plan.Files[index];
			
			if(TargetOf(file, boundary) is not { } target) {
				
				(refused ??= []).Add(file.Path);
				
				continue;
			}
			
			targets[index] = target;
			
			if(file.Operation == PhysicalFileOperation.Delete)
				continue;
			
			// A followed link is known by the file it leads to, a replaced one by the link
			// itself. Either way the directory is resolved, so one file reached along two
			// routes — through a linked directory and directly — is recognised as one.
			var identity = Located(target.Path);
			
			if(writers.TryGetValue(identity, out var writer)) {
				
				if(!string.Equals(writer.IntendedHash, file.IntendedHash, StringComparison.OrdinalIgnoreCase))
					throw new PhysicalApplyPlanException(
						$"'{writer.Path}' and '{file.Path}' are one file on disk, reached through a symbolic link, " +
						"and the change proposes different contents for them.");
				
				targets[index] = target with { SharedWithEarlier = true };
			}
			else
				writers.Add(identity, file);
		}
		
		// Every entry is asked, not only a document that is itself a link (#335): a regular file
		// below a linked directory that leads out was written where the directory led, and a
		// source file a package brought in was edited in the package folder, while every other
		// write tool refused the same path. The change is refused whole: written without those
		// files it would leave the code half changed.
		if(refused is not null)
			throw new PhysicalApplyPlanException(
				$"The change includes {(refused.Count == 1 ? "a file" : $"{refused.Count} files")} outside the workspace, which cannot be written: " +
				$"{string.Join(", ", refused.Take(5).Select(file => $"'{file}'"))}{(refused.Count > 5 ? $" and {refused.Count - 5} more" : "")}. " +
				"A file is outside when its path lies under no directory the workspace trusts, or passes through a link that leads out of them. " +
				"To make the change, open the workspace at a directory that holds these files as well, or make it by hand.");
		
		return targets;
	}
	
	/// <summary>
	///     Where one entry is written or deleted, or null when the boundary does not allow it. One
	///     resolution decides both: the boundary hands back the entry's place with every link
	///     along the way followed, and that path, which has no link left below its root, is where
	///     the entry goes (#334 for a document that is a link, #583 for every entry). A link above
	///     the root is where the user put the workspace and can remain in it.
	///     <para>
	///         A link that is not followed is met where it sits: a write replaces it by a file
	///         and a delete removes the link, neither reaches where it leads. Its place is the
	///         directory it sits in, resolved, and its own name. A link the boundary trusts as a
	///         single file (#568), in a directory that is not trusted, has no directory to
	///         resolve and keeps its path as written.
	///     </para>
	///     <para>
	///         What this narrows is the time between the answer and the write, to a path without
	///         links. It is not closed: a directory of the resolved path can still be exchanged
	///         for a link before the write, which only a write relative to an open directory
	///         would rule out. Whoever can do that can write to the workspace already.
	///     </para>
	/// </summary>
	static WriteTarget? TargetOf(PhysicalFilePlan file, SecurityBoundary boundary)
	{
		var path   = Path.GetFullPath(file.Path);
		var isLink = file.Operation != PhysicalFileOperation.Create && FileWriter.IsLink(path);
		
		if(!isLink)
			
			return boundary.ResolveAllowed(path) is { } resolved ? new WriteTarget(resolved, false, false, false) : null;
		
		if(file.Operation == PhysicalFileOperation.Write && boundary.ResolveAllowed(path) is { } destination)
			
			return new WriteTarget(destination, true, false, false);
		
		return WhereLinkSits(path, boundary) is { } place
			? new WriteTarget(place, false, file.Operation == PhysicalFileOperation.Write, false) { MeetsLink = true }
			: null
		;
	}
	
	// The place of a link that is not followed: the directory it sits in, resolved, and its own
	// name. Only a link the boundary trusts as a single file (#568), which lies under no root, has
	// no directory to resolve and keeps its path as written. A link below a root whose directory
	// the boundary refuses sits outside the workspace, behind a directory link that leads out, and
	// is not touched even when it leads back inside.
	static string? WhereLinkSits(string path, SecurityBoundary boundary)
		=> Path.GetDirectoryName(path) is { } sitsIn && boundary.ResolveAllowed(sitsIn) is { } directory ? Path.Combine(directory, Path.GetFileName(path))
		: !boundary.IsUnderARoot(path) && boundary.IsPathAllowed(path)                                     ? path
		: null
	;
	
	/// <summary>
	///     Whether <paramref name="file"/> still goes where <paramref name="target"/> says, asked
	///     immediately before the entry is written or deleted. The place was decided for the path
	///     as it was then; a document that has become a link or stopped being one since, or a link
	///     on the way to it that was pointed elsewhere, names a file that was never checked. The
	///     write would still go to the place that was, and the document would not be the file
	///     that changed.
	///     <para>
	///         A link that is met where it sits is asked only whether it is still a link at that
	///         place, not where it leads now: an earlier entry of the same change may have
	///         replaced a link it led through.
	///     </para>
	/// </summary>
	static bool StillLeadsTo(PhysicalFilePlan file, WriteTarget target, SecurityBoundary boundary)
	{
		var path   = Path.GetFullPath(file.Path);
		var isLink = file.Operation != PhysicalFileOperation.Create && FileWriter.IsLink(path);
		
		if(isLink != (target.FollowsLink || target.MeetsLink))
			
			return false;
		
		var now = target.MeetsLink ? WhereLinkSits(path, boundary) : boundary.ResolveAllowed(path);
		
		return string.Equals(now, target.Path, StringComparison.Ordinal);
	}
	
	/// <summary>
	///     The links that were replaced by a regular file: planned that way, and written.
	/// </summary>
	static string[] ReplacedLinks(PhysicalSolutionApplyPlan plan, WriteTarget?[] targets, PhysicalFileResult[] results)
	{
		var replaced = new List<string>();
		
		for(var index = 0; index < targets.Length; index++)
			if(targets[index] is { ReplacesLink: true } && results[index].State == PhysicalApplyState.Written)
				replaced.Add(plan.Files[index].Path);
		
		return [..replaced];
	}
	
	async Task ApplyWritesAsync(
		PhysicalSolutionApplyPlan plan,
		WriteTarget?[] targets,
		string projectPath,
		CancellationToken cancellationToken)
	{
		var boundary = workspace.GetSecurityBoundary(projectPath);
		
		// Links that are replaced where they sit go first. Their stale check reads through the
		// link, so it would take a write to the file behind it — when that file is part of the
		// same change — for an outside edit. Once replaced, the link is a file of its own.
		var order = Enumerable.Range(0, plan.Files.Length)
			.OrderBy(index => targets[index] is { ReplacesLink: true } ? 0 : 1)
		;
		
		foreach(var index in order) {
			
			var file = plan.Files[index];
			
			if(file.Operation == PhysicalFileOperation.Delete || targets[index] is not { } target)
				continue;
			
			// Only safe cancellation boundary: between whole files, before this file's temp write and
			// atomic swap. Never mid-swap — a half-replaced file is worse than an honest partial apply.
			// Already-swapped files remain; not-yet-started files stay untouched (same as any per-file
			// failure, which the report already models as partial).
			cancellationToken.ThrowIfCancellationRequested();
			
			if(target.SharedWithEarlier) {
				
				// Already on disk through the entry that shares the file. The document at this
				// path still has to learn about it.
				workspace.InvalidateFile(projectPath, file.Path);
				
				continue;
			}
			
			// The swap is at target.Path: the place the boundary resolved for the document's path.
			var directory = Path.GetDirectoryName(target.Path)
				?? throw new IOException($"File '{target.Path}' has no parent directory.");
			var temporaryPath = Path.Combine(
				directory,
				$".{Path.GetFileName(target.Path)}.{Guid.NewGuid():N}.tmp");
			
			try {
				
				// Created with the permissions of the file it replaces: the swap puts the temp
				// file in the target's place with the temp file's own mode.
				var mode = file.Operation == PhysicalFileOperation.Write ? FileWriter.UnixModeOf(target.Path) : null;
				
				await FileWriter.WriteAllBytesAsync(temporaryPath, file.IntendedBytes!, mode);
				
				await workspace.WriteAndInvalidate(projectPath, file.Path, () => {
					
					// The swap is retried, like every other disk write. On Windows a virus scanner
					// or indexer that has the target open for a moment makes File.Replace fail with
					// "Unable to remove the file to be replaced"; the target is left exactly as it
					// was and the temp file is still there, so trying again is safe. Without the
					// retry the whole apply failed on such a blip (#330). Five attempts wait up to
					// about 750 ms in total — a scan of a source file is over well before that.
					FileWriter.WriteWithRetry(() => {
						
						// Innermost stale check, before every attempt: re-verify this one file
						// immediately before the swap, at the place it is swapped. Backups, the temp
						// write and a retry's wait take real wall-clock time during which the target
						// could change on disk; this is the last TOCTOU gate that still lets us abort
						// without corrupting the file.
						if(PhysicalSolutionApplyPlan.ValidateCurrentState(file, target.Path) is { } staleError)
							throw new IOException(staleError);
						
						// Where to write was decided for the path as it was then. Asked for every entry
						// (#583): a file about to be created has no content to be found stale, and was
						// the one a repointed directory link sent elsewhere unseen.
						if(!StillLeadsTo(file, target, boundary))
							throw new IOException(RepointedError(file));
						
						// A link that is replaced where it sits needs a move: on Windows File.Replace
						// refuses a target that is a symbolic link, and the apply failed there (#334).
						// The move swaps the link itself for the new file, on every platform.
						if(file.Operation == PhysicalFileOperation.Create)
							File.Move(temporaryPath, target.Path);
						else if(target.ReplacesLink)
							File.Move(temporaryPath, target.Path, overwrite: true);
						else
							File.Replace(temporaryPath, target.Path, null);
					}, 5, file.Path);
					
					return Task.CompletedTask;
				});
				
				// The file behind a followed link needs nothing more here: WriteAndInvalidate
				// sees that file.Path is a link and brings the document at its target up to
				// date in the same step (#338).
			}
			finally {
				
				try {
					
					if(File.Exists(temporaryPath))
						File.Delete(temporaryPath);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			}
		}
	}
	
	// A delete goes to the place the boundary resolved for it, as a write does (#583), and removes
	// what is there: for a document that is a link, the link. No content is compared here: the
	// file a deleted link leads to may be one this same change has just written.
	void ApplyDeletes(PhysicalSolutionApplyPlan plan, WriteTarget?[] targets, string projectPath, CancellationToken cancellationToken)
	{
		var boundary = workspace.GetSecurityBoundary(projectPath);
		
		for(var index = 0; index < plan.Files.Length; index++) {
			
			var file = plan.Files[index];
			
			if(file.Operation != PhysicalFileOperation.Delete || targets[index] is not { } target)
				continue;
			
			cancellationToken.ThrowIfCancellationRequested();
			
			if(!StillLeadsTo(file, target, boundary))
				throw new IOException(RepointedError(file));
			
			if(File.Exists(target.Path))
				File.Delete(target.Path);
			
			workspace.InvalidateFile(projectPath, file.Path);
		}
	}
	
	static string RepointedError(PhysicalFilePlan file)
		=> $"Apply aborted — '{file.Path}' became or stopped being a symbolic link after preview, or a link on the way to it was pointed elsewhere."
	;
}

internal sealed class PhysicalApplyPlanException : Exception
{
	public PhysicalApplyPlanException(string message)
		: base(message)
	{ }
}

/// <summary>
///     Per-file outcome of a physical apply, shared across every apply tool built on
///     <see cref="PhysicalSolutionApplier"/> (code fix, refactoring, rename, signature change).
/// </summary>
internal sealed record ApplyFileResult(
	string  Path,
	string  State,
	string? Error,
	string? Recovery
);

/// <summary>
///     Maps a <see cref="PhysicalApplyReport"/> to the shared <see cref="ApplyFileResult"/> shape
///     and produces the local-history recovery guidance shown per file — one implementation reused
///     by every apply tool built on <see cref="PhysicalSolutionApplier"/>, instead of repeating
///     this projection logic in each.
/// </summary>
internal static class PhysicalApplyResultMapper
{
	public static ApplyFileResult[] MapFiles(
		PhysicalApplyReport report,
		PhysicalSolutionApplyPlan plan,
		Func<string, string> toRelativePath,
		bool backupsEnabled,
		string changeNoun)
	{
		var plannedFiles = plan.Files.ToDictionary(file => file.Path, SecurityBoundary.PathComparer);
		
		return report.Files
			.Select(file => {
				
				var relativePath = toRelativePath(file.Path);
				var plannedFile  = plannedFiles[file.Path];
				
				// An existing file that was written, in an apply that succeeded, is the ordinary
				// case: how to undo it is said once for the answer (UndoHint), where it used to be
				// more than half of every answer and repeated per file (#490). Every other state
				// keeps its own guidance, which differs by file and is what matters then.
				var ordinary = report.Succeeded && file.State == PhysicalApplyState.Written && plannedFile.Operation == PhysicalFileOperation.Write;
				
				return new ApplyFileResult(
					relativePath,
					file.State.ToString().ToLowerInvariant(),
					file.Error,
					ordinary ? null : RecoveryGuidance(file.State, plannedFile.Operation, relativePath, backupsEnabled, changeNoun));
			})
			.ToArray()
		;
	}
	
	/// <summary>
	///     How to undo the written files of an apply that succeeded, said once (#490); null for an
	///     apply that did not, whose files each carry their own guidance, and for one that wrote no
	///     existing file (it only created or deleted, and those files say what undoes them).
	/// </summary>
	public static string? UndoHint(PhysicalApplyReport report, PhysicalSolutionApplyPlan plan, bool backupsEnabled)
	{
		if(!report.Succeeded || !plan.Files.Any(file => file.Operation == PhysicalFileOperation.Write))
			
			return null;
		
		return backupsEnabled
			? "To undo a written file: roslyn_local_history with action 'list' and its filePath, then 'preview' and 'apply' its 'pre' snapshot."
			: "Local history is disabled: use source control or another backup to undo a written file.";
	}
	
	/// <summary>
	///     The caution for an apply that replaced symbolic links by regular files, or null when it
	///     replaced none. Without it the change is silent: the file has the new content and looks
	///     fine, and nothing says that it is no longer the link it was.
	/// </summary>
	public static string? LinkCaution(PhysicalApplyReport report, Func<string, string> toRelativePath)
	{
		if(!report.ReplacedLinks.Any())
			
			return null;
		
		var links = string.Join(", ", report.ReplacedLinks.Select(path => $"'{toRelativePath(path)}'"));
		
		return $"Symbolic links that lead out of the workspace, or whose target could not be checked, were replaced by regular files holding the new content: {links}. " +
			"The files they pointed at were not changed through these links, and restoring a backup does not bring the links back.";
	}
	
	public static string RecoveryGuidance(
		PhysicalApplyState state,
		PhysicalFileOperation operation,
		string filePath,
		bool backupsEnabled,
		string changeNoun)
	{
		if(state == PhysicalApplyState.Untouched)
			return "No recovery is needed; the file still matches its preview baseline.";
		
		if(!backupsEnabled)
			return "Local history is disabled. Inspect the file and use source control or another backup to recover it.";
		
		var listStep = $"Use roslyn_local_history with action 'list' and filePath '{filePath}', " +
			"then call action 'preview' with the selected backup token before applying it.";
		
		return (state, operation) switch {
			
			(PhysicalApplyState.Written, PhysicalFileOperation.Write) =>
				$"{listStep} Apply the 'pre' snapshot to restore the original file.",
			
			(PhysicalApplyState.Written, PhysicalFileOperation.Create) =>
				$"This file did not exist before the {changeNoun}, so there is no 'pre' snapshot. " +
				$"Delete it to roll back. To restore the intended content, {listStep} Apply the 'post' snapshot.",
			
			(PhysicalApplyState.Deleted, _) =>
				$"{listStep} Apply the 'pre' snapshot to recreate the deleted original file.",
			
			(PhysicalApplyState.Truncated or PhysicalApplyState.Uncertain, PhysicalFileOperation.Create) =>
				$"Inspect the file first. It had no original version, so delete it to roll back. " +
				$"To complete the {changeNoun}, {listStep} Apply the 'post' snapshot.",
			
			(PhysicalApplyState.Truncated or PhysicalApplyState.Uncertain, PhysicalFileOperation.Delete) =>
				$"Inspect the file first. {listStep} Apply the 'pre' snapshot to restore the original content.",
			
			_ =>
				$"Inspect the file first. {listStep} Apply the 'pre' snapshot to restore the original content, " +
				$"or the 'post' snapshot to complete the intended {changeNoun}."
		};
	}
}
