using System.ComponentModel;
using ModelContextProtocol.Server;
namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class LocalHistoryTool : RoslynMcpTool
{
	readonly BackupStore backups;
	
	public LocalHistoryTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups)
		: base(workspace, logger, paginationCache)
	{
		this.backups = backups;
	}
	
	[McpServerTool(Name = "roslyn_local_history", Destructive = true, Title = "Local History", OpenWorld = false)]
	[Description(
		"Browse and restore crash-safe file backups created automatically before destructive writes. " +
		"Modelled after VS Code's Local History feature. " +
		"Use action: \"list\" to enumerate restorable backups (optionally filtered by filePath). " +
		"Use action: \"preview\" with a token to check whether a restore would conflict " +
		"(i.e. the file has changed since the backup was taken). " +
		"Use action: \"apply\" with a token to restore a file from backup. " +
		"If the file was modified after the backup, apply returns a conflict response rather than silently overwriting — " +
		"pass force: true to overwrite unconditionally. " +
		"Backup tokens are returned by the tools that write files (roslyn_write_file, roslyn_replace_in_file, roslyn_replace_in_code, " +
		"roslyn_insert_lines, roslyn_multi_edit, roslyn_ignore) and survive process restarts. " +
		"Backups are branch-agnostic: a backup taken on one branch can be restored on any branch. " +
		"The list response includes a caution field when any backup was taken on a different branch than the current one — verify your branch before applying."
	)]
	public async Task<object> LocalHistory(
		[Description("Action to perform: \"list\" (enumerate backups), \"preview\" (conflict check), or \"apply\" (restore from backup).")]
		string  action,
		[Description(OptionalProjectPathDescription)]
		string? projectPath = null,
		[Description("Backup token returned by a tool that writes files (roslyn_write_file, roslyn_replace_in_file, roslyn_replace_in_code, roslyn_insert_lines, roslyn_multi_edit, roslyn_ignore). Required for preview and apply; optional filter for list.")]
		string? token  = null,
		[Description("Relative path to filter list results to a specific file. Optional.")]
		string? filePath = null,
		[Description("For apply: overwrite the current file even if it was modified since the backup. Default: false.")]
		bool    force  = false
	)
	{
		using var scope = BeginTool("roslyn_local_history", token ?? filePath ?? action, new { action, filePath, force });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		Task<object> task = action.ToLowerInvariant() switch {
			
			"list"    => Task.FromResult<object>(HandleList(projectPath, token, filePath)),
			"preview" => HandlePreviewAsync(token),
			"apply"   => HandleApply(projectPath, token, force),
			_         => Task.FromResult<object>(new ErrorResult($"Unknown action '{action}'. Valid values: list, preview, apply."))
		};
		
		object result = await task;
		
		return result is IToolError
			? scope.Error((ToolResult) result)
			: scope.Outcome(action, result);
	}
	
	// ── Action handlers ────────────────────────────────────────────────────
	
	object HandleList(string projectPath, string? token, string? filePath)
	{
		string? absolutePath = null;
		
		if(filePath is not null) {
			
			if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
				
				return resolveError;
			
			// Resolved as for an edit: what the list answers are tokens that restore a file, and a
			// file that only shares the path's name is not the one meant (#575). That answer counts
			// as no file, so that a deleted file still lists its own history below.
			absolutePath = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
			
			// Without a path the list is every file's: an ambiguous one must not widen it to that,
			// and one the boundary refuses is said to be outside the workspace (#575).
			if(ambiguousFile is { Error: not NamedElsewhere })
				
				return ambiguousFile;
			
			// Nor a path that resolves to no file, such as one deleted since its backups were taken.
			// It is taken as written, against the root, so a deleted file still lists its own history
			// and any other path lists none.
			if(absolutePath is null) {
				
				try {
					// Placed as a new file would be, which reads a path relative to the workspace's own
					// directory where paths are reported from the root of a set above it (#626).
					absolutePath = TryResolveTargetPath(filePath, rootPath, boundary, out var target, out _)
						? target
						: Path.GetFullPath(Path.IsPathRooted(filePath) ? filePath : Path.Combine(rootPath, NormalizePath(filePath)));
				}
				catch(Exception ex) when(ex is ArgumentException or NotSupportedException) {
					
					return new ErrorResult($"Invalid path: {filePath}");
				}
				
				// A file named relative to its project (Foo.cs, Proj/Foo.cs) is found by the lookup
				// above only while it exists, and its backups are kept under the full path it had.
				// When the path as written has none, the stored paths are matched by the end of the
				// path, as the lookup matches files; a bare name is matched that way too. Not by the
				// name alone, which would answer a mistyped directory with another file, and never for
				// a path the boundary refuses, which the lookup has already refused: a list for it
				// would name another file's history, and its tokens restore that file. One
				// match is the answer, several are named, and the list never widens past one file.
				if(!Path.IsPathRooted(filePath) && boundary.IsPathAllowed(absolutePath)) {
					
					var written = absolutePath;
					var stored  = backups.List();
					
					if(!stored.Any(entry => SecurityBoundary.PathComparer.Equals(entry.Meta.AbsolutePath, written))) {
						
						var suffix = Path.DirectorySeparatorChar + NormalizePath(filePath);
						
						// Every workspace's backups are in the one store: only this one's are candidates,
						// and the boundary is asked about the few that end in the path, not all of them.
						string[] matches = [..stored
							.Select(entry => entry.Meta.AbsolutePath)
							.Where(path => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
							.Distinct(SecurityBoundary.PathComparer)
							.Where(boundary.IsPathAllowed)];
						
						if(matches is [var only])
							absolutePath = only;
						
						else if(matches.Length > 1)
							
							return AmbiguousFileError(filePath, [..matches.Select(path => Path.GetRelativePath(rootPath, path)).Order(StringComparer.Ordinal)]);
					}
				}
			}
		}
		
		else if(token is not null) {
			
			// Token used as a file-scope filter: extract path from backup metadata.
			var entries = backups.List()
			;
			absolutePath = entries.FirstOrDefault(e => e.Token == token)?.Meta.AbsolutePath;
		}
		
		var all           = backups.List(absolutePath);
		
		if(!TryResolveFileContext(projectPath, out var rootDir, out _, out var rootError))
			
			return rootError;
		
		var currentBranch = backups.GetCurrentBranch(WalkRootOf(rootDir));
		
		var items = all.Select(e => new LocalHistoryEntry(
			Token:           e.Token,
			AbsolutePath:    e.Meta.AbsolutePath,
			Operation:       e.Meta.Operation,
			Timestamp:       e.Meta.Timestamp,
			FileSizeBytes:   e.Meta.FileSizeBytes,
			Phase:           e.Meta.Phase,
			ChangedLineHint: e.Meta.ChangedLineHint,
			GitBranch:       e.Meta.GitBranch
		)).ToArray();
		
		string? caution = null;
		
		if(currentBranch is not null && all.Any(e => e.Meta.GitBranch is not null && e.Meta.GitBranch != currentBranch))
			caution = "One or more backups were taken on a different branch. Verify branch context before restoring.";
		
		return new LocalHistoryListResult(items, items.Length, caution);
	}
	
	async Task<object> HandlePreviewAsync(string? token)
	{
		if(token is null)
			
			return new ErrorResult("token is required for action: preview.");
		
		// Find the entry metadata (pure meta read — no disk I/O).
		var entries = backups.List()
		;
		var entry   = entries.FirstOrDefault(e => e.Token == token);
		
		if(entry is null)
			
			return new ErrorResult($"No backup found for token '{token}'.");
		
		// Run the conflict check on demand rather than eagerly at list time.
		var (failure, checkedRestore) = await backups.TryCheckAsync(token, force: false)
		;
		
		if(failure is not null) {
			
			if(failure.IsConflict)
				
				return new LocalHistoryConflictResult(
					Conflict:     true,
					AbsolutePath: failure.AbsolutePath!,
					Message:      "File has been modified since this backup was taken. Use force: true to overwrite, or resolve manually.",
					CurrentHash:  failure.CurrentHash,
					BackupHash:   failure.BackupHash
				);
			
			// Any other failure (not found, invalid token, read error) — surface it as an error.
			
			return new ErrorResult(failure.ErrorMessage ?? "Preview failed.");
		}
		
		return new LocalHistoryPreviewResult(
			Token:        token,
			AbsolutePath: entry.Meta.AbsolutePath,
			Operation:    entry.Meta.Operation,
			Timestamp:    entry.Meta.Timestamp,
			Phase:        entry.Meta.Phase,
			Message:      checkedRestore?.Warning is null
				? "No conflict detected — safe to apply."
				: $"No conflict detected, but a warning was raised: {checkedRestore.Warning}"
		);
	}
	
	async Task<object> HandleApply(string projectPath, string? token, bool force)
	{
		if(token is null)
			
			return new ErrorResult("token is required for action: apply.");
		
		var (failure, checkedRestore) = await backups.TryCheckAsync(token, force);
		
		if(failure is not null) {
			
			if(failure.IsConflict)
				
				return new LocalHistoryConflictResult(
					Conflict:     true,
					AbsolutePath: failure.AbsolutePath!,
					Message:      "File was modified after backup was taken. Pass force: true to overwrite, or use preview to inspect.",
					CurrentHash:  failure.CurrentHash,
					BackupHash:   failure.BackupHash
				);
			
			return new ErrorResult(failure.ErrorMessage ?? "Restore failed.");
		}
		
		// The backup names an absolute path, and what is on the way to it now need not be what
		// was there when the backup was taken: the file, or a directory above it, can have been
		// replaced by a symbolic link since. So the path is put to the workspace boundary like
		// the path of any other write.
		if(!TryResolveFileContext(projectPath, out _, out var boundary, out var resolveError))
			
			return resolveError;
		
		var restorePath = checkedRestore!.AbsolutePath;
		AtomicReplace options;
		
		if(boundary.IsPathAllowed(restorePath))
			options = AtomicReplace.FollowLink;
		
		// The file itself is a link that leads out, in a directory that is inside: the link is
		// replaced where it sits and its target is never reached.
		else if(Path.GetDirectoryName(restorePath) is { } directory && boundary.IsPathAllowed(directory))
			options = AtomicReplace.None;
		
		// Anything else would be written outside the workspace — a directory on the way is a
		// link that leads out, or the backup belongs to a file of another workspace.
		else
			
			return new ErrorResult(
				$"'{restorePath}' is outside this workspace, or reaches it through a symbolic link that leads out of it. Nothing was restored.",
				"Pass the projectPath of the workspace the file belongs to.");
		
		// Temp file plus rename, cleaned up on failure. A file that still exists keeps its Unix
		// permissions: restoring content must not also reset who may read or run the file.
		await workspace.WriteAndInvalidate(projectPath, checkedRestore!.AbsolutePath,
			() => FileWriter.ReplaceAtomicAsync(checkedRestore.AbsolutePath, checkedRestore.Content, options));
		
		await backups.CompleteRestoreAsync(checkedRestore);
		
		var message = checkedRestore.Warning is null
			? $"Restored '{checkedRestore.AbsolutePath}' from backup."
			: $"Restored '{checkedRestore.AbsolutePath}' from backup. Warning: {checkedRestore.Warning}"
			;
		
		return new LocalHistoryApplyResult(
			Restored:     true,
			AbsolutePath: checkedRestore.AbsolutePath,
			Message:      message
		);
	}
}

// ── Result types ────────────────────────────────────────────────────────────

internal sealed record LocalHistoryEntry(
	string  Token,
	string  AbsolutePath,
	string  Operation,
	string  Timestamp,
	long    FileSizeBytes,
	string? Phase,
	int[]?  ChangedLineHint,
	string? GitBranch
);

internal sealed record LocalHistoryListResult(LocalHistoryEntry[] Items, int Count, string? Caution);

internal sealed record LocalHistoryPreviewResult(
	string  Token,
	string  AbsolutePath,
	string  Operation,
	string  Timestamp,
	string? Phase,
	string  Message
);

internal sealed record LocalHistoryApplyResult(bool Restored, string AbsolutePath, string Message);

internal sealed record LocalHistoryConflictResult(
	bool    Conflict,
	string  AbsolutePath,
	string  Message,
	string? CurrentHash,
	string? BackupHash
);
