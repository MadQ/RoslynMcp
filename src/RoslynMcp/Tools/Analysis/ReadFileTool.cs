using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class ReadFileTool : RoslynMcpTool
{
	public ReadFileTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpMeta(UpfrontTools.MetaKey, true)]
	[McpServerTool(Name = "roslyn_read_file", ReadOnly = true, Title = "Read File", OpenWorld = false, Idempotent = true)]
	[Description(
		"Use this to read the raw content of any file in the project. " +
		"For text documents Roslyn tracks — .cs source, declared AdditionalFiles items, and .editorconfig/.globalconfig — " +
		"content is served from the in-memory workspace, always reflecting the latest state of the compilation " +
		"(including edits not yet written to disk). Every other file (.csproj, an untracked .json, .props, …) is read from disk. " +
		"A disk file over 64 MB (a large log, a data file) is read line by line: ask for a line range, total_lines is still reported, " +
		"and a single line over 1,000,000 characters is refused with line_too_long. " +
		"Always use startLine/endLine to narrow the range for large files — returning the full file of a large .cs " +
		"file can overflow the context window. Use roslyn_get_file_outline to find the line range of a specific member first. " +
		"For reading a single method or property body, prefer roslyn_get_member_body — it's more token-efficient. " +
		"The response is a one-line JSON header (file, source: 'roslyn' or 'disk', total_lines, start_line, end_line) " +
		"followed by the requested lines as raw text: unescaped and unnumbered, so they can be copied verbatim into an edit. " +
		"Line N of the text is line start_line + N - 1 of the file. Lines are joined with '\\n' and one newline is added after the last.")]
	public async Task<object> ReadFile(
		[Description("Relative path to the file, e.g. 'Core/WindowTracker.cs' or 'Directory.Build.props'. Path is relative to the project root.")] string filePath,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("1-based line to start reading from. Default: 1 (start of file). Combine with endLine to read a specific section.")] int startLine = 1,
		[Description("1-based line to stop reading at (inclusive). Default: end of file. Use roslyn_get_file_outline to find a member's line range.")] int endLine = int.MaxValue)
	{
		using var scope = BeginTool("roslyn_read_file", filePath, new { startLine, endLine });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError, reads: true))
			
			return scope.Error(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		
		SourceText? sourceText = null;
		Streamed?   streamed   = null;
		string      canonicalPath;
		string      source;
		
		var normalized = NormalizePath(filePath);
		var fullPath   = ResolveFilePath(filePath, rootPath, boundary, PathUse.Read, out var ambiguousOnDisk);
		
		var refused    = ambiguousOnDisk is { Error: OutsideWorkspace } ? ambiguousOnDisk : null;
		
		if(fullPath is not null) {
			
			// Soft resolve: a file on disk reads correctly with no workspace at all, so a transient
			// load failure must degrade to the disk path rather than failing the whole call. Only a
			// tracked document needs the solution — and it is classified against that same snapshot,
			// never a second one, so the ids can never belong to a solution that has moved on.
			var textDocument = TryResolveSolution(projectPath, out var solution, out _)
				? WorkspaceTextDocumentInfo.Resolve(solution, fullPath).GetDocument(solution)
				: null;
			
			if(textDocument is not null) {
				
				sourceText    = await textDocument.GetTextAsync();
				canonicalPath = textDocument.FilePath ?? fullPath;
				source        = "roslyn";
			}
			else {
				
				// The file existed when ResolveFilePath looked, but the read can still fail: another
				// program has it open for writing — any writer, also one that shares for reading
				// (a log being written), because the read keeps writers out — or holds it without
				// sharing it, the file vanished in between, or there is no read permission.
				// Unguarded, the exception reached the client as an opaque "An error occurred
				// invoking" (#370); the editing tools guard their reads the same way.
				try {
					
					// Bytes, not a string: SourceText decodes them itself, with the same encoding
					// detection as from a stream. Bounded, because the whole file is read to count
					// its lines whatever range was asked for (#230). FileReader.ReadSharing, not
					// ObservingSharing: what this returns is copied into edits, so a file another
					// program is saving must not be read half-done (#349).
					var bytes = await FileReader.ReadAllBytesAsync(fullPath, FileReader.DocumentLimit);
					
					// Decoded by the rule the edit tools read and write by (#601), so a line read here is one
			// an edit's pattern matches, a legacy code page's characters included.
			var (text, encoding) = FileReader.Decode(bytes);
			
			sourceText = SourceText.From(text, encoding);
				}
				catch(FileTooLargeException) {
					
					// Past what is read whole (#401): the lines asked for are small whatever the
					// file holds, so they are streamed out of it and the rest is only counted.
					try {
						streamed = ReadStreamed(fullPath, startLine, endLine, cancellationToken);
					}
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
						return scope.Error(ReadFailure(ex));
					}
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					return scope.Error(ReadFailure(ex));
				}
				
				canonicalPath = fullPath;
				source        = "disk";
			}
		}
		else if(IsCSharpSourcePath(normalized) && !workspace.IsSolutionSet(projectPath)) {
			
			// Source files can exist in Roslyn's workspace even when the direct disk lookup misses.
			if(!TryGetCompilation(projectPath, out var compilation, out var error))
				
				return scope.Error(error!);
			
			SyntaxTree? tree;
			
			// A path the boundary refuses (#575) is answered from a document the workspace holds at
			// exactly that path, as the symbol tools answer from it (a link out of the root that the
			// workspace loaded), and from nothing else: a C# file whose path only ends the same way
			// is another file.
			if(refused is not null) {
				
				tree = ExactTree(compilation, filePath, rootPath);
				
				if(tree is null)
					
					return scope.Error(refused);
			}
			else {
				
				tree = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
				
				if(ambiguous.Length > 0)
					
					return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
				
				if(tree is null)
					
					return scope.Failed("file not found", NotInCompilationError(filePath, rootPath));
			}
			
			sourceText    = await tree.GetTextAsync();
			canonicalPath = tree.FilePath;
			source        = "roslyn";
		}
		else {
			
			// A C# file was looked for in the compilation above, where the project may hold one
			// of the files a path ends; for any other file the files on disk are all there is,
			// and so they are for the root of a solution set, which has no compilation (#501).
			return ambiguousOnDisk is not null
				? scope.Error(ambiguousOnDisk)
				: scope.Failed("file not found", FileNotFoundError(filePath, rootPath));
		}
		
		if(streamed is { TooMuch: true })
			
			return scope.Failed("range too large", new ErrorResult(
				$"The lines asked for ({(endLine == int.MaxValue ? $"{Math.Max(startLine, 1)} to the end" : $"{Math.Max(startLine, 1)}-{endLine}")}) hold more than {FileReader.Describe(FileReader.DocumentLimit)} of text.",
				"Ask for fewer lines with startLine and endLine: a file this large is read line by line, and only the lines asked for are kept."));
		
		var totalLines = streamed?.Total ?? sourceText!.Lines.Count;
		
		// Clamp range to actual file bounds.
		var first = Math.Clamp(startLine, 1, totalLines)
		;
		var last  = Math.Clamp(endLine,   1, totalLines);
		
		if(first > last)
			
			return scope.Failed("invalid range", new ErrorResult($"startLine ({startLine}) must be ≤ endLine ({endLine})."));
		
		string[] result;
		
		if(streamed is { } range)
			result = range.Lines;
		else {
			
			var lines = sourceText!.Lines;
			
			result = new string[last - first + 1];
			
			for(var i = first; i <= last; i++)
				result[i - first] = lines[i - 1].ToString();
		}
		
		var relative = Path.GetRelativePath(rootPath, canonicalPath);
		
		// In the log, which lines were read: with the lines a search reported for a declaration
		// (#460) it says whether a read took them up, or still fetched the whole file.
		scope.Record($"lines {first}-{last}");
		
		// Joined with '\n' whatever the file uses: the text is exact per line, not byte-exact for a
		// CRLF file.
		return scope.Outcome($"{result.Length}/{totalLines} line(s)", new ReadFileResult(
			File:       relative,
			Source:     source,
			TotalLines: totalLines,
			StartLine:  first,
			EndLine:    last)
		{
			Caution = AdhocCaution(projectPath)
		}, string.Join("\n", result));
	}
	
	// What a streamed read came to: the lines of the range as the clamped range has them, and the
	// file's line count. TooMuch when the range itself holds more than is returned at once.
	readonly record struct Streamed(string[] Lines, int Total, bool TooMuch);
	
	/// <summary>
	///     The lines <paramref name="startLine"/> to <paramref name="endLine"/> of a file too large
	///     to read whole (#401), and its line count: one pass, which keeps the lines of the range
	///     and counts the rest. The range is clamped to the file as for a file read whole, which
	///     is only known at the end: a range that lies past the last line, or is reversed and
	///     ends there, comes to the last line alone, so the line last read is kept as well.
	/// </summary>
	static Streamed ReadStreamed(string fullPath, int startLine, int endLine, CancellationToken cancellationToken)
	{
		var wantFirst = Math.Max(startLine, 1);
		var wantLast  = Math.Max(endLine, 1);
		var kept      = new List<string>();
		var keptChars = 0L;
		var tail      = Array.Empty<char>();
		var tailChars = 0;
		
		using var reader = FileReader.OpenLines(fullPath, () => { cancellationToken.ThrowIfCancellationRequested(); return false; });
		
		while(reader.Read(out var line)) {
			
			var number = reader.LineNumber;
			
			if((number & 0xFFF) == 0)
				cancellationToken.ThrowIfCancellationRequested();
			
			if(number >= wantFirst && number <= wantLast) {
				
				keptChars += line.Length + 1;
				
				if(keptChars > FileReader.DocumentLimit)
					
					return new([], 0, TooMuch: true);
				
				kept.Add(line.ToString());
				
				continue;
			}
			
			if(tail.Length < line.Length)
				tail = new char[Math.Max(line.Length, tail.Length * 2)];
			
			line.CopyTo(tail);
			
			tailChars = line.Length;
		}
		
		// Nothing of the range was in the file, and the clamped range is not reversed: it is the
		// last line. A reversed one is refused by the caller, which does not look at the lines.
		return new(kept.Count > 0 ? [..kept] : [new string(tail, 0, tailChars)], reader.LineNumber, TooMuch: false);
	}
}
