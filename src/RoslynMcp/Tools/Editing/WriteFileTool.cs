using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class WriteFileTool : RoslynMcpTool
{
	readonly BackupStore backups;
	
	public WriteFileTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups)
		: base(workspace, logger, paginationCache)
	{
		this.backups = backups;
	}
	
	[McpServerTool(Name = "roslyn_write_file", Destructive = true, Title = "Write File", OpenWorld = false)]
	[Description(
		"Writes full file content — the nuclear option when surgical edits are impractical. " +
		"Use roslyn_replace_in_file, roslyn_replace_in_code, or roslyn_insert_lines for targeted edits instead. " +
		"Agents should reach for this when creating a new file or when the content is so restructured that anchored edits would be fragile. " +
		"By default (createNew: false) the file must already exist — prevents accidental path creation. " +
		"Set createNew: true to create a new file or overwrite an existing one. " +
		"For existing files, a crash-safe backup is taken automatically before writing; the returned backup_token " +
		"can be passed to roslyn_local_history (action: apply) to restore (backups are branch-agnostic — verify your current branch before restoring). " +
		"SDK-style .NET projects auto-include new .cs files via implicit glob — no .csproj edit required. " +
		"Write is atomic: content is written to a temp file then renamed, preventing partial writes on crash. " +
		"Supports dryRun: true to preview line count without touching disk."
	)]
	public async Task<object> WriteFile(
		[Description("Relative path to the file from the workspace root.")]                                                                          string  filePath,
		[Description("Full file content to write.")]                                                                                                 string  content,
		[Description(OptionalProjectPathDescription)]                                                                                                string? projectPath = null,
		[Description("false (default): file must already exist. true: create new file or overwrite existing.")]                                      bool    createNew = false,
		[Description("Preview without writing — returns the line count. Default: false.")]                                                           bool    dryRun    = false
	)
	{
		using var scope   = BeginTool("roslyn_write_file", filePath, new { createNew, dryRun });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		
		string fullPath;
		
		if(createNew) {
			
			if(!TryResolveTargetPath(filePath, rootPath, boundary, out var target, out var pathError))
				
				return scope.Error(pathError);
			
			fullPath = target;
		}
		else {
			
			var existing = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
			
			if(ambiguousFile is not null)
				
				return scope.Error(ambiguousFile);
			
			if(existing is null)
				
				return scope.Failed("file not found", new ErrorResult($"File not found: {filePath}. Set createNew: true to create a new file.") { Hint = TakenFrom(filePath, rootPath) });
			
			fullPath = existing;
		}
		
		// Attempt to read the existing file to detect line-ending style.
		// Catching FileNotFoundException is more correct than File.Exists — avoids the
		// TOCTOU race and correctly treats access-denied as an error rather than "new file".
		string? existingContent = null
		;
		
		Encoding targetEncoding = FileWriter.Utf8NoBom;
		
		try {
			// A file that is written over keeps its encoding, byte order mark included (#601).
			(existingContent, targetEncoding) = await FileReader.ReadForEditAsync(fullPath, FileReader.DocumentLimit);
		}
		catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) { }
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			// Refused before anything is written: the pre-write backup could not be taken either.
			return scope.Error(ReadFailure(ex));
		}
		
		var isNewFile = existingContent is null;
		
		// The file as the other tools name one: relative to the workspace root. The argument may be
		// the end of a path or a full one, and an answer that only echoed it did not say which
		// file was written (#622).
		var relative = TryMakeRelative(fullPath, rootPath) ?? filePath;
		
		// Detect line ending style from existing file; a new file is UTF-8 without a byte order mark.
		var hasCrlf        = existingContent?.Contains("\r\n") ?? true; // CRLF default for new files on Windows
		var normalizedContent = NormalizeContentLineEndings(content, hasCrlf);
		
		var lineCount = CountLines(normalizedContent);
		
		// A file of a legacy code page keeps it (#601): a character it cannot hold refuses the
		// write, before the dry-run exit, so that a dry run's verdict is the write's.
		if(!FileWriter.TryEncode(normalizedContent, targetEncoding, out var writeBytes, out var unencodable))
			
			return scope.Failed("character not in the file's encoding", Unencodable(filePath, unencodable!, targetEncoding));
		
		if(dryRun)
			
			return scope.Outcome("dry run", new WriteFileResult(
				Written:      false,
				FilePath:     relative,
				LineCount:    lineCount,
				Created:      isNewFile,
				BackupToken:  null,
				Message:      $"Dry run: {lineCount} line(s) would be written to '{filePath}'."
			));
		
		// Compute the exact bytes that will land on disk so we can pass them to BackupStore.
		// This lets Save() do correct dedup (skip if identical) and store PostWriteHash upfront.
		
		// Save pre-change snapshot (existing files only) and post-change snapshot (always).
		// Abort without touching the file if either snapshot fails to save.
		var (preToken, backupErr) = await SaveBackupsAsync(
			backups, fullPath, projectPath, "roslyn_write_file", writeBytes,
			skipPre: isNewFile, fileState: isNewFile ? "created" : "modified");
		
		if(backupErr is not null)
			
			return scope.Error(backupErr);
		
		// Atomic write: temp file in the same directory → rename. ReplaceAtomicAsync creates a
		// missing directory, keeps an existing file's Unix permissions (an executable script stays
		// executable), writes through a symbolic link instead of replacing it, and removes its
		// temp file when the write fails. A link is only reachable here when it stays inside
		// the workspace — the boundary refuses the others.
		try {
			
			await workspace.WriteAndInvalidate(projectPath, fullPath,
				() => FileWriter.ReplaceAtomicAsync(fullPath, writeBytes, AtomicReplace.FollowLink));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return scope.Error(new ErrorResult(
				$"Write failed — '{filePath}' may be in an inconsistent state: {ex.Message}.",
				BackupRecoveryHint(filePath, newFile: isNewFile)));
		}
		
		// Verify the rename produced a non-empty file — filesystem/AV interference can silently empty it.
		if(writeBytes.Length > 4 && FileWriter.ContentLength(fullPath) <= 4)
			
			return scope.Error(new ErrorResult(
				$"Write appeared to succeed but '{filePath}' is empty on disk — filesystem or antivirus interference is suspected.",
				BackupRecoveryHint(filePath, newFile: isNewFile)));
		
		return scope.Outcome($"{lineCount} line(s) written", new WriteFileResult(
			Written:     true,
			FilePath:    relative,
			LineCount:   lineCount,
			Created:     isNewFile,
			BackupToken: preToken
		));
	}
	
	static string NormalizeContentLineEndings(string content, bool hasCrlf)
	{
		// Normalize to LF first, then to CRLF if the target file uses CRLF.
		var lf = content.Replace("\r\n", "\n")
		;
		
		return hasCrlf ? lf.Replace("\n", "\r\n") : lf;
	}
	
	static int CountLines(string content)
	{
		if(content.Length == 0)
			
			return 0;
		
		var count = 1;
		
		foreach(var ch in content.AsSpan())
			if(ch == '\n')
				count++;
		
		// Don't count a trailing newline as an extra line.
		if(content[^1] == '\n')
			count--;
		
		return count;
	}

}

// Named as the other edit tools name theirs (#622). The record was serialized by the naming
// policy alone, which made it the one answer with backupToken, lineCount and filePath: an agent
// that undid a write looked for the backup_token every other edit answers and found none.
internal sealed record WriteFileResult(
	bool    Written,
	[property: JsonPropertyName("file")]         string  FilePath,
	[property: JsonPropertyName("line_count")]   int     LineCount,
	bool    Created,
	[property: JsonPropertyName("backup_token")] string? BackupToken,
	string? Message = null
);
