using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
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
		"A path with a directory that names no file creates one when that directory exists, and the answer says so (created: true, with a _caution, since an existing file may have been meant); " +
		"createNew: true is needed for a new file that is given by its name alone, whose directory is missing (it is created too), or whose name exactly one other file has. " +
		"A file with no line endings of its own to keep (a new one) takes them from the end_of_line of the .editorconfig files that apply to it, " +
		"else from the files of its extension beside it or in the nearest directory above, else the platform's; line_endings says which were written, whatever the content was sent with. " +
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
		[Description("true: create the file, together with any directory that is missing. false (default): a new file is created only when its path has a directory and that directory exists.")] bool    createNew = false,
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
			
			// A path that names no file while one file of its name is elsewhere is not created
			// without being asked to: that file may be the one meant. The refusal names the way
			// on for a file that is new, which it used not to (#637).
			if(ambiguousFile is not null)
				
				return scope.Error(ambiguousFile.Error == NamedElsewhere
					? ambiguousFile with { Hint = $"{ambiguousFile.Hint} For a new file at this path, set createNew: true." }
					: ambiguousFile);
			
			if(existing is null) {
				
				// A path that names no file, in a directory that exists, is created (#637). The
				// refusal came after the whole content had been sent, which was then sent a second
				// time; the answer's caution is what is left of the guard against a mistyped path.
				// A directory that is missing is still refused: a path that is wrong from its
				// first part on would otherwise make a tree. So is a name alone: that is how a file
				// that exists is named by the end of its path, and a mistyped one would become a
				// new file in the workspace root, which a project there compiles.
				if(string.IsNullOrEmpty(Path.GetDirectoryName(filePath)))
					
					return scope.Failed("file not found", new ErrorResult($"File not found: {filePath}. A name alone is not created, since it may be meant for a file that exists: give the new file's path from the workspace root, or set createNew: true.") { Hint = TakenFrom(filePath, rootPath) });
				
				if(!TryResolveTargetPath(filePath, rootPath, boundary, out var target, out var pathError))
					
					return scope.Error(pathError);
				
				if(!Directory.Exists(Path.GetDirectoryName(target)))
					
					return scope.Failed("file not found", new ErrorResult($"File not found: {filePath}, and its directory does not exist. Set createNew: true to create the file together with its directory.") { Hint = TakenFrom(filePath, rootPath) });
				
				existing = target;
			}
			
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
		
		// A file that is written over keeps its line endings. One that has none to keep (a new
		// file, or one without a line break) takes the repository's (#637): it used to get CRLF
		// on every system, in a repository whose .editorconfig said LF, and every such file was
		// converted by hand before its commit. A new file is UTF-8 without a byte order mark.
		var hasCrlf           = false;
		string? endingsFrom   = null;
		
		if(existingContent is not null && existingContent.Contains('\n'))
			hasCrlf = existingContent.Contains("\r\n");
		else if(content.Contains('\n'))
			(hasCrlf, endingsFrom) = NewFileLineEndings.For(fullPath, rootPath, boundary);
		
		var normalizedContent = NormalizeContentLineEndings(content, hasCrlf);
		var lineEndings       = normalizedContent.Contains('\n') ? hasCrlf ? "crlf" : "lf" : null;
		
		// Said for a file nobody asked to be created: the path may have been meant to name one
		// that exists, with a typing error in it.
		var createdCaution = isNewFile && !createNew
			? $"'{relative}' did not exist and was created. If a file that exists was meant, this path named none: delete the new file and name the other by its path from the workspace root."
			: null;
		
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
				Message:      $"Dry run: {lineCount} line(s) would be written to '{filePath}'.",
				LineEndings:     lineEndings,
				LineEndingsFrom: endingsFrom
			) { Caution = isNewFile && !createNew ? $"'{relative}' does not exist and would be created." : null });
		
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
			BackupToken: preToken,
			LineEndings:     lineEndings,
			LineEndingsFrom: endingsFrom
		) { Caution = createdCaution });
	}
	
	static string NormalizeContentLineEndings(string content, bool hasCrlf)
	{
		// Normalize to LF first, then to CRLF if the target file uses CRLF.
		var lf = content.Replace("\r\n", "\n")
		;
		
		return hasCrlf ? lf.Replace("\n", "\r\n") : lf;
	}
	
	/// <summary>
	///     The line endings of a file that has none of its own to keep (#637), and where they were
	///     taken from, as the answer says it: the <c>end_of_line</c> of the <c>.editorconfig</c>
	///     files that apply to the path, else the files of its extension beside it or in the
	///     nearest directory above that has one, else the platform's. A repository that says its
	///     line endings only in <c>.gitattributes</c> is covered by the second: its working tree
	///     is already in that style.
	/// </summary>
	static class NewFileLineEndings
	{
		// How much of a neighbouring file is read, and how many are tried in one directory.
		const int ProbeBytes = 64 * 1024;
		const int ProbeFiles = 8;
		
		// How far above the file a neighbour is looked for when the workspace root is not on the way.
		const int MaxLevels = 16;
		
		internal static (bool Crlf, string From) For(string fullPath, string rootPath, SecurityBoundary boundary)
		{
			// Neither lookup may fail the write: what they read is other people's files, some of
			// them above the workspace, and the content has been sent by then. Whatever one
			// throws, the next source is asked.
			(bool Crlf, string File)? found = null;
			
			try {
				found = FromEditorConfig(fullPath);
			}
			catch(Exception) { }
			
			// The config is named with its path, since it may be one above the repository that
			// nobody remembers: a bare ".editorconfig" would not say where to look.
			if(found is var (configured, config))
				
				return (configured, TryMakeRelative(config, rootPath) ?? config);
			
			try {
				found = FromNeighbours(fullPath, rootPath, boundary);
			}
			catch(Exception) { }
			
			if(found is var (crlf, file))
				
				return (crlf, TryMakeRelative(file, rootPath) ?? Path.GetFileName(file));
			
			return (Environment.NewLine == "\r\n", "the platform's default");
		}
		
		// Roslyn's own reader of .editorconfig files decides which sections apply to the path and
		// where a `root = true` ends the way up; it keeps every key, not only the compiler's. It
		// does not say which file is a root, so every file up to the drive is handed to it, and
		// not which file a value is from: the nearest one that has the key alone is that file,
		// since a nearer file overrides and the set has already left out what is above a root.
		static (bool Crlf, string File)? FromEditorConfig(string fullPath)
		{
			var configs = new List<AnalyzerConfig>();
			var paths   = new List<string>();
			
			for(var dir = Path.GetDirectoryName(fullPath); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir)) {
				
				var path = Path.Combine(dir, ".editorconfig");
				
				if(!File.Exists(path))
					continue;
				
				configs.Add(AnalyzerConfig.Parse(FileReader.ReadAllText(path, FileReader.ConfigLimit), path));
				paths.Add(path);
			}
			
			if(configs.Count == 0 || EndOfLine(configs) is not { } crlf)
				
				return null;
			
			for(var i = 0; i < configs.Count; i++)
				if(EndOfLine([configs[i]]) is not null)
					
					return (crlf, paths[i]);
			
			return (crlf, paths[0]);
			
			bool? EndOfLine(IReadOnlyList<AnalyzerConfig> of)
			{
				if(!AnalyzerConfigSet.Create(of).GetOptionsForSourcePath(fullPath).AnalyzerOptions.TryGetValue("end_of_line", out var value))
					
					return null;
				
				// `cr` alone is no style the tool writes, and is left to the next source.
				return value.Trim().ToLowerInvariant() switch {
					"lf"   => false,
					"crlf" => true,
					_      => (bool?) null,
				};
			}
		}
		
		// The first directory, from the file's own upwards, that has files of the extension with a
		// line break says it: by the majority of the first few in name order, so that one odd file
		// (a vendored one, a generated one) does not decide and two machines answer the same. The
		// file named is the first of that majority.
		static (bool Crlf, string File)? FromNeighbours(string fullPath, string rootPath, SecurityBoundary boundary)
		{
			var extension = Path.GetExtension(fullPath);
			
			if(extension.Length == 0)
				
				return null;
			
			var listing = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
			var dir     = Path.GetDirectoryName(fullPath);
			
			for(var level = 0; level < MaxLevels && !string.IsNullOrEmpty(dir) && boundary.IsPathAllowed(dir); level++, dir = Path.GetDirectoryName(dir)) {
				
				if(Directory.Exists(dir)) {
					
					string? firstCrlf = null, firstLf = null;
					int     crlf      = 0,    lf      = 0, probed = 0;
					
					foreach(var file in Directory.EnumerateFiles(dir, "*" + extension, listing).Order(StringComparer.Ordinal)) {
						
						if(SecurityBoundary.PathComparer.Equals(file, fullPath) || !boundary.IsPathAllowed(file))
							continue;
						
						if(Probe(file) is { } isCrlf) {
							
							if(isCrlf) {
								crlf++;
								firstCrlf ??= file;
							}
							else {
								lf++;
								firstLf ??= file;
							}
						}
						
						if(++probed == ProbeFiles)
							break;
					}
					
					if(crlf > lf)
						
						return (true, firstCrlf!);
					
					if(lf > 0)
						
						return (false, firstLf!);
				}
				
				if(SecurityBoundary.PathComparer.Equals(dir, rootPath))
					break;
			}
			
			return null;
		}
		
		// The line endings of the start of a file: null for one without a line break there, for
		// one that cannot be read, and for one with a NUL, which is no text of one byte a character.
		static bool? Probe(string file)
		{
			var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ProbeBytes);
			
			try {
				
				int read;
				
				using(var stream = FileReader.OpenRead(file, FileReader.DocumentLimit))
					read = stream.ReadAtLeast(buffer.AsSpan(0, ProbeBytes), ProbeBytes, throwOnEndOfStream: false);
				
				var bytes = buffer.AsSpan(0, read);
				
				if(bytes.Contains((byte) 0))
					
					return null;
				
				int crlf = 0, lf = 0;
				
				for(var i = 0; i < bytes.Length; i++)
					if(bytes[i] == (byte) '\n') {
						
						if(i > 0 && bytes[i - 1] == (byte) '\r')
							crlf++;
						else
							lf++;
					}
				
				return crlf + lf == 0 ? null : crlf > lf;
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				
				return null;
			}
			finally {
				
				System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
			}
		}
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
	string? Message = null,
	[property: JsonPropertyName("line_endings")]      string? LineEndings     = null,
	[property: JsonPropertyName("line_endings_from")] string? LineEndingsFrom = null
) : ToolResult;
