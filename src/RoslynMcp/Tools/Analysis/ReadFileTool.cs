using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     One place of a <c>roslyn_read_file</c> call that reads several (#649): a file, and its lines
///     either as a search or a definition reports them (<c>108-158</c>) or as two numbers.
/// </summary>
internal sealed class ReadRange
{
	[Description("Relative path to the file, as the tool's filePath.")]
	public string FilePath { get; set; } = "";
	
	[Description("The lines to read, 'first-last' or one line number: '108-158', as roslyn_search_files and roslyn_get_symbol_definition report the lines of a declaration. Instead of startLine and endLine.")]
	[System.Text.Json.Serialization.JsonConverter(typeof(LinesConverter))]
	public string? Lines { get; set; }
	
	/// <summary>
	///     The text of a <c>lines</c> argument, whatever JSON it was written as: a string is itself,
	///     and a number (<c>"lines": 108</c>) or anything else is its JSON text, which is then either
	///     a line number or answered as no line range. A value the binding refuses fails the whole
	///     call, and with it every other range: one range written wrongly must not cost the others.
	///     The schema says no type for it, so that a number is as valid as a text.
	/// </summary>
	internal static string LinesText(System.Text.Json.JsonElement value)
		=> value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText()
	;
	
	sealed class LinesConverter : System.Text.Json.Serialization.JsonConverter<string?>
	{
		public override string? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
		{
			using var document = System.Text.Json.JsonDocument.ParseValue(ref reader);
			
			return LinesText(document.RootElement);
		}
		
		public override void Write(System.Text.Json.Utf8JsonWriter writer, string? value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue(value);
	}
	
	[Description("1-based first line. Default: 1.")]
	public int? StartLine { get; set; }
	
	[Description("1-based last line, inclusive. Default: the end of the file.")]
	public int? EndLine { get; set; }
	
	/// <summary>The first and last line asked for, or the error for a <see cref="Lines"/> that is no range.</summary>
	public bool TryGetLines(out int first, out int last, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ErrorResult? error)
	{
		(first, last, error) = (StartLine ?? 1, EndLine ?? int.MaxValue, null);
		
		if(string.IsNullOrWhiteSpace(Lines))
			
			return true;
		
		if(StartLine is not null || EndLine is not null) {
			
			error = new("lines was given together with startLine or endLine.", "Give a range either as lines ('108-158') or as startLine and endLine.");
			
			return false;
		}
		
		var text = Lines.AsSpan().Trim();
		var dash = text.IndexOf('-');
		
		// 'first-last', 'first-' to the end of the file, or one line.
		var parsed = dash < 0
			? int.TryParse(text, out first) && (last = first) > 0
			: int.TryParse(text[..dash].Trim(), out first) && first > 0
				&& (text[(dash + 1)..].Trim() is { Length: > 0 } end ? int.TryParse(end, out last) && last >= first : (last = int.MaxValue) > 0)
		;
		
		if(!parsed)
			error = new($"lines '{Lines}' is no line range.", "Write it as 'first-last' with 1-based line numbers, e.g. '108-158', or as one line number.");
		
		return parsed;
	}
}

[McpServerToolType]
internal sealed class ReadFileTool : RoslynMcpTool
{
	public ReadFileTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	/// <summary>The most places one call reads: ranges here, names in <c>roslyn_get_member_body</c> (#649).</summary>
	internal const int MaxPlaces = 20;

	/// <summary>
	///     The lines a call for several places returns at most (#649). A client cuts an answer that is
	///     too long, and what it cuts is the end: places nobody could tell were missing. The first
	///     place is read whatever it holds, as a call for it alone would be; a later one that does not
	///     fit is marked as not read, to be asked for again.
	/// </summary>
	internal const int MaxLines = 2000;

	/// <summary>What a place that did not fit into <see cref="MaxLines"/> is answered with.</summary>
	internal static string NotReadNote(int linesSoFar)
		=> $"Not read: the places before it took {linesSoFar:N0} of the {MaxLines:N0} lines one call returns. Ask for it in another call.";

	/// <summary>What the first line of an answer says when places were left unread.</summary>
	internal static string? NotReadHint(int notRead)
		=> notRead == 0 ? null : $"{notRead} place(s) were not read: one call returns at most {MaxLines:N0} lines. Each is marked not_read; ask for them in another call.";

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
		"Line N of the text is line start_line + N - 1 of the file. Lines are joined with '\\n' and one newline is added after the last. " +
		"To read several places, make ONE call with ranges instead of a call per place: up to 20 entries of { filePath, lines } " +
		"(or startLine and endLine), in one file or several. The answer then starts with a line that counts them (ranges, read, failed, not_read), " +
		"and each range follows in the order asked with its own header and text; a range that cannot be read has its own error (failed) " +
		"and does not fail the others. Such a call returns 2,000 lines at most: a range past that is marked not_read, to ask for again.")]
	public async Task<object> ReadFile(
		[Description("Relative path to the file, e.g. 'Core/WindowTracker.cs' or 'Directory.Build.props'. Path is relative to the project root. Required unless ranges is given.")] string? filePath = null,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("1-based line to start reading from. Default: 1 (start of file). Combine with endLine to read a specific section.")] int startLine = 1,
		[Description("1-based line to stop reading at (inclusive). Default: end of file. Use roslyn_get_file_outline to find a member's line range.")] int endLine = int.MaxValue,
		[Description("The lines to read, instead of startLine and endLine: 'first-last' or one line number, e.g. '108-158', as roslyn_search_files and roslyn_get_symbol_definition report the lines of a declaration.")] System.Text.Json.JsonElement? lines = null,
		[Description("Several places to read in one call, instead of filePath: up to 20 entries, each a filePath with lines ('108-158', as a search reports a declaration's lines) or with startLine and endLine. Without either, the whole file.")] ReadRange[]? ranges = null,
		CancellationToken cancellationToken = default)
	{
		using var scope = BeginTool("roslyn_read_file", ranges is { Length: > 0 } ? $"{ranges.Length} range(s)" : filePath, new { startLine, endLine, lines });
		
		// A number is as good as a text, as in an entry of ranges.
		var linesText = lines is { ValueKind: not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined) } given ? ReadRange.LinesText(given) : null;
		
		if(ranges is { Length: > 0 }) {
			
			if(!string.IsNullOrWhiteSpace(filePath) || !string.IsNullOrWhiteSpace(linesText) || startLine != 1 || endLine != int.MaxValue)
				
				return scope.Error(new ErrorResult(
					"ranges was given together with filePath, lines, startLine or endLine.",
					"Give either one place (filePath, with lines or with startLine and endLine) or ranges, where each entry has its own filePath and lines."));
			
			if(ranges.Length > MaxPlaces)
				
				return scope.Error(new ErrorResult($"{ranges.Length} ranges in one call; the most is {MaxPlaces}.", "Ask for the rest in another call."));
			
			var several = await ReadRangesAsync(ranges, projectPath, cancellationToken);
			
			foreach(var note in several.Notes)
				scope.Record(note);
			
			return several.Read > 0
				? scope.Outcome(several.Detail, several.Header, several.Parts)
				: scope.Failed(several.Detail, several.Header, several.Parts);
		}
		
		if(string.IsNullOrWhiteSpace(filePath))
			
			return scope.Error(new ErrorResult("filePath is required.", "Pass filePath for one place, or ranges for several."));
		
		// One place may give its lines as an entry of ranges does: an agent that has seen the one
		// form writes it in the other, and an argument that was left out returned the whole file.
		if(!string.IsNullOrWhiteSpace(linesText)) {
			
			var asked = new ReadRange { FilePath = filePath, Lines = linesText, StartLine = startLine == 1 ? null : startLine, EndLine = endLine == int.MaxValue ? null : endLine };
			
			if(!asked.TryGetLines(out startLine, out endLine, out var badLines))
				
				return scope.Error(badLines);
		}
		
		var place = await ReadPlaceAsync(filePath, projectPath, startLine, endLine, cancellationToken);
		
		if(place.Error is not null)
			
			return place.Failure is null ? scope.Error(place.Error) : scope.Failed(place.Failure, place.Error);
		
		// In the log, which lines were read: with the lines a search reported for a declaration
		// (#460) it says whether a read took them up, or still fetched the whole file.
		scope.Record($"lines {place.Header!.StartLine}-{place.Header.EndLine}");
		
		return scope.Outcome($"{place.Header.EndLine - place.Header.StartLine + 1}/{place.Header.TotalLines} line(s)", place.Header, place.Source!);
	}

	/// <summary>What a call for several ranges came to: the first line of its answer, each range's header and text, and what the log says.</summary>
	readonly record struct Several(ReadRangesResult Header, List<(object? Header, string? Source)> Parts, int Read, string Detail, List<string> Notes);

	/// <summary>
	///     Several ranges in one call (#649): each is read as a call for it alone reads it, with the
	///     project its own file is in, and answered with its own header or its own error. Gathering
	///     ten small ranges for one change was ten calls, and one shell command.
	/// </summary>
	async Task<Several> ReadRangesAsync(ReadRange[] ranges, string? projectPath, CancellationToken cancellationToken)
	{
		var parts   = new List<(object? Header, string? Source)>(ranges.Length);
		var notes   = new List<string>();
		var read    = 0;
		var failed  = 0;
		var notRead = 0;
		var lines   = 0;
		
		string? caution = null;
		
		for(var index = 0; index < ranges.Length; index++) {
			
			var range = ranges[index];
			
			if(range is null || string.IsNullOrWhiteSpace(range.FilePath)) {
				
				failed++;
				notes.Add($"range {index + 1}: no filePath");
				parts.Add((new PlaceNotRead(index + 1, null, null, null, new ErrorResult("filePath is required.", "Each entry of ranges is { filePath, lines } or { filePath, startLine, endLine }."), null), null));
				
				continue;
			}
			
			if(!range.TryGetLines(out var first, out var last, out var badLines)) {
				
				failed++;
				notes.Add($"{range.FilePath}: {badLines.Error}");
				parts.Add((new PlaceNotRead(index + 1, null, range.FilePath, null, badLines, null), null));
				
				continue;
			}
			
			// Nothing more fits: the file is not opened for a range that cannot be answered.
			if(lines >= MaxLines) {
				
				notRead++;
				parts.Add((new PlaceNotRead(index + 1, null, range.FilePath, null, null, NotReadNote(lines)), null));
				
				continue;
			}
			
			var place = await ReadPlaceAsync(range.FilePath, projectPath, first, last, cancellationToken);
			
			if(place.Error is not null) {
				
				failed++;
				notes.Add($"{range.FilePath}: {place.Failure ?? place.Error.Error}");
				parts.Add((new PlaceNotRead(index + 1, null, range.FilePath, null, place.Error, null), null));
				
				continue;
			}
			
			var header = place.Header!;
			var count  = header.EndLine - header.StartLine + 1;
			
			if(read > 0 && lines + count > MaxLines) {
				
				notRead++;
				parts.Add((new PlaceNotRead(index + 1, null, header.File, $"{header.StartLine}-{header.EndLine}", null, NotReadNote(lines)), null));
				
				continue;
			}
			
			read++;
			lines   += count;
			caution ??= header.Caution;
			
			notes.Add($"{header.File} {header.StartLine}-{header.EndLine}");
			
			// Said once, on the answer's first line.
			parts.Add((header with { Caution = null }, place.Source));
		}
		
		var answer = new ReadRangesResult(ranges.Length, read, failed, notRead > 0 ? notRead : null) {
			Hint    = NotReadHint(notRead),
			Caution = caution,
		};
		
		return new(answer, parts, read, read > 0 ? $"{read}/{ranges.Length} range(s), {lines} line(s)" : $"none of {ranges.Length} range(s) read", notes);
	}

	/// <summary>One place read: its header and text, or the answer it fails with and, where that is not the answer's own error, the reason for the log.</summary>
	readonly record struct Place(ReadFileResult? Header, string? Source, ToolResult? Error, string? Failure)
	{
		public static Place Failed(ToolResult error, string? failure = null) => new(null, null, error, failure);
	}

	/// <summary>The lines of one file, for a call that reads one place and for each range of one that reads several.</summary>
	async Task<Place> ReadPlaceAsync(string filePath, string? projectPath, int startLine, int endLine, CancellationToken cancellationToken)
	{
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError, reads: true))
			
			return Place.Failed(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return Place.Failed(resolveError);
		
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
						return Place.Failed(ReadFailure(ex));
					}
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					return Place.Failed(ReadFailure(ex));
				}
				
				canonicalPath = fullPath;
				source        = "disk";
			}
		}
		else if(IsCSharpSourcePath(normalized) && !workspace.IsSolutionSet(projectPath)) {
			
			// Source files can exist in Roslyn's workspace even when the direct disk lookup misses.
			if(!TryGetCompilation(projectPath, out var compilation, out var error))
				
				return Place.Failed(error!);
			
			SyntaxTree? tree;
			
			// A path the boundary refuses (#575) is answered from a document the workspace holds at
			// exactly that path, as the symbol tools answer from it (a link out of the root that the
			// workspace loaded), and from nothing else: a C# file whose path only ends the same way
			// is another file.
			if(refused is not null) {
				
				tree = ExactTree(compilation, filePath, rootPath);
				
				if(tree is null)
					
					return Place.Failed(refused);
			}
			else {
				
				tree = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
				
				if(ambiguous.Length > 0)
					
					return Place.Failed(AmbiguousSourceFileError(filePath, ambiguous));
				
				if(tree is null)
					
					return Place.Failed(NotInCompilationError(filePath, rootPath), "file not found");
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
				? Place.Failed(ambiguousOnDisk)
				: Place.Failed(FileNotFoundError(filePath, rootPath), "file not found");
		}
		
		if(streamed is { TooMuch: true })
			
			return Place.Failed(new ErrorResult(
				$"The lines asked for ({(endLine == int.MaxValue ? $"{Math.Max(startLine, 1)} to the end" : $"{Math.Max(startLine, 1)}-{endLine}")}) hold more than {FileReader.Describe(FileReader.DocumentLimit)} of text.",
				"Ask for fewer lines with startLine and endLine: a file this large is read line by line, and only the lines asked for are kept."), "range too large");
		
		var totalLines = streamed?.Total ?? sourceText!.Lines.Count;
		
		// Clamp range to actual file bounds.
		var first = Math.Clamp(startLine, 1, totalLines)
		;
		var last  = Math.Clamp(endLine,   1, totalLines);
		
		if(first > last)
			
			return Place.Failed(new ErrorResult($"startLine ({startLine}) must be ≤ endLine ({endLine})."), "invalid range");
		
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
		
		// Joined with '\n' whatever the file uses: the text is exact per line, not byte-exact for a
		// CRLF file.
		return new(new ReadFileResult(
			File:       relative,
			Source:     source,
			TotalLines: totalLines,
			StartLine:  first,
			EndLine:    last)
		{
			Caution = AdhocCaution(projectPath)
		}, string.Join("\n", result), null, null);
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
