using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class InsertLinesTool : RoslynMcpTool
{
	readonly BackupStore backups;
	static readonly string[] LineSeparators = ["\r\n", "\n"];
	
	// The answer to a call that names no location, or several; null for exactly one.
	static EditStop? CheckLocation(int? atLine, string? insertAfter, string? insertBefore)
		=> ((atLine.HasValue ? 1 : 0) + (insertAfter is not null ? 1 : 0) + (insertBefore is not null ? 1 : 0)) switch {
			
			0 => new(EditStopKind.Failed, "no location", new ErrorResult("Specify exactly one of: atLine, insertAfter, or insertBefore.")),
			1 => null,
			_ => new(EditStopKind.Failed, "multiple locations", new ErrorResult("Specify only one of: atLine, insertAfter, or insertBefore.")),
		}
	;
	
	/// <summary>
	///     The core of the tool (#475): where <paramref name="text"/> goes in
	///     <paramref name="content"/>, as a line index for the tool itself and as one change to the
	///     text for <c>roslyn_multi_edit</c>, which puts it together with the other edits of a
	///     batch. Nothing is read or written.
	/// </summary>
	internal static InsertPlan Plan(string content, string text, int? atLine, string? insertAfter, string? insertBefore, bool docComments)
	{
		if(CheckLocation(atLine, insertAfter, insertBefore) is { } noLocation)
			
			return new() { Stop = noLocation };
		
		// Detect existing line-ending style before splitting strips them.
		var eol   = content.Contains("\r\n") ? "\r\n" : "\n"
		;
		var lines = content.Split(LineSeparators, StringSplitOptions.None);
		
		// Split produces a trailing empty element when the file ends with a newline — trim it
		// so the insertion index math stays consistent with File.ReadAllLines behavior.
		if(lines.Length > 0 && lines[^1].Length == 0)
			lines = lines[..^1];
		
		// Resolve insertion index (0-based, insert BEFORE this index).
		int insertIndex
		;
		string? caution = null;
		
		if(atLine.HasValue)
			// atLine is 1-based, clamp to valid range [1, lines.Length + 1].
			insertIndex = Math.Clamp(atLine.Value, 1, lines.Length + 1) - 1
			;
		
		else {
			
			var given   = insertAfter ?? insertBefore!;
			var anchor  = AnchorLines(given);
			
			// An anchor that is a line break and nothing else names a blank line. Left as the one
			// empty line it is cut to, it was contained in every line, and the text went to line 1.
			var matches = MatchesOf(lines, anchor, blankLine: anchor.Length == 1 && anchor[0].Length < given.Length && string.IsNullOrWhiteSpace(anchor[0]));
			
			if(matches.Count == 0) {
				
				var name = insertAfter is not null ? "insertAfter" : "insertBefore";
				
				return new() { Stop = new(EditStopKind.Failed, "anchor not found", new ErrorResult($"{name} pattern not found: {insertAfter ?? insertBefore}", WhyNotFound(lines, anchor))) };
			}
			
			// After the anchor's last line, or before its first.
			insertIndex = insertAfter is not null ? matches[0] + anchor.Length : matches[0];
			
			// The first match is the one taken, as documented, and an anchor that is on other lines
			// too is said (#641): it was a doc comment in an enum above the class that was meant.
			if(matches.Count > 1)
				caution = $"The anchor is also on line {string.Join(", ", matches.Skip(1).Take(5).Select(match => match + 1))}{(matches.Count > 6 ? $" and {matches.Count - 6} more" : "")}: the first, line {matches[0] + 1}, was taken. If another was meant, a longer anchor or one with a second line names it.";
		}
		
		// A line break at the end of the text ends its last line, as every line-oriented tool reads
		// it (#601): split as it is, "a\nb\n" was three lines, the last one empty, and inserted rows
		// of a Markdown table split the table in two. One break only, so "\n" alone, or a text that
		// ends with two, still inserts a blank line.
		if(text.EndsWith("\r\n", StringComparison.Ordinal))
			text = text[..^2];
		
		else if(text.EndsWith('\n'))
			text = text[..^1];
		
		// Split on both \r\n and \n to avoid trailing \r in lines.
		var newLines = text.Split(LineSeparators, StringSplitOptions.None)
		;
		
		// Between two lines of one doc comment, text that is no doc comment itself splits the
		// comment: a new member went in between a summary's first line and its text, because the
		// anchor was the comment's second line (#641). Such text goes above the comment. Text that
		// begins and ends with a doc comment line is meant for the place: more lines of the comment,
		// or the end of it, a member and the start of the next, which makes two members of one.
		if(docComments && insertIndex > 0 && insertIndex < lines.Length && IsDocLine(lines[insertIndex - 1]) && IsDocLine(lines[insertIndex])
		   && newLines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) is { } opening && newLines.Last(line => !string.IsNullOrWhiteSpace(line)) is var closing
		   && !(IsDocLine(opening) && IsDocLine(closing))) {
			
			var inside = insertIndex;
			
			while(insertIndex > 0 && IsDocLine(lines[insertIndex - 1]))
				insertIndex--;
			
			caution = JoinNotes(caution, $"Line {inside + 1} is inside a doc comment, which the inserted text would have split: it was inserted above the comment.");
		}
		
		// The same insertion as one change to the text: before the line's first character, or at
		// the end of the text, after a line break of its own where the last line has none.
		var position = 0;
		
		for(var line = 0; line < insertIndex && position < content.Length; line++) {
			
			var lineEnd = content.IndexOf('\n', position);
			
			position = lineEnd < 0 ? content.Length : lineEnd + 1;
		}
		
		// Behind a last line without a line break the break goes in front and none behind: the
		// text ends as it ended. With one at both ends, two insertions at the end of such a file
		// had a blank line between them.
		var inserted = insertIndex >= lines.Length && content.Length > 0 && content[^1] != '\n'
			? eol + string.Join(eol, newLines)
			: string.Join(eol, newLines) + eol
		;
		
		return new() {
			
			Changes     = [new TextChange(new TextSpan(position, 0), inserted)],
			Detail      = $"{newLines.Length} line(s) inserted at line {insertIndex + 1}",
			Caution     = caution,
			Lines       = lines,
			NewLines    = newLines,
			InsertIndex = insertIndex,
			Eol         = eol,
		};
	}
	
	// Four slashes are a comment that is no doc comment: code commented out, a banner.
	static bool IsDocLine(string line) => line.AsSpan().TrimStart() is var text && text.StartsWith("///") && !text.StartsWith("////");
	
	static string JoinNotes(string? first, string second) => first is null ? second : $"{first} {second}";
	
	/// <summary>
	///     An anchor as the lines it is matched by (#641): one line, or several for an anchor with
	///     line breaks, which agents write to make an anchor unique (an attribute and the signature
	///     below it). A line break at its end ends its last line, as one at the end of the text does.
	/// </summary>
	internal static string[] AnchorLines(string anchor)
	{
		var parts = anchor.Split(LineSeparators, StringSplitOptions.None);
		
		return parts.Length > 1 && parts[^1].Length == 0 ? parts[..^1] : parts;
	}
	
	/// <summary>
	///     The 0-based lines an anchor begins on. An anchor of one line is on every line that
	///     contains it, or for <paramref name="blankLine"/> on every blank line. One of several
	///     lines is on consecutive lines, each matched as <see cref="PartMatches"/> says.
	/// </summary>
	static List<int> MatchesOf(string[] lines, string[] anchor, bool blankLine)
	{
		var matches = new List<int>();
		
		for(var start = 0; start + anchor.Length <= lines.Length; start++) {
			
			if(anchor.Length == 1) {
				
				if(blankLine ? string.IsNullOrWhiteSpace(lines[start]) : lines[start].Contains(anchor[0], StringComparison.Ordinal))
					matches.Add(start);
				
				continue;
			}
			
			var all = true;
			
			for(var part = 0; all && part < anchor.Length; part++)
				all = PartMatches(anchor, part, lines[start + part]);
			
			if(all)
				matches.Add(start);
		}
		
		return matches;
	}

	/// <summary>
	///     Whether a line of the file is one line of an anchor of several. The anchor is one text
	///     that runs over line breaks: its first line ends a line of the file, the lines between are
	///     whole lines, its last begins one. Whitespace where two lines meet is not compared, since
	///     an anchor of one line never needed its indentation and agents leave it out of the second
	///     line too. A line of the anchor that is empty is a blank line of the file, and nothing
	///     else: compared as a prefix or suffix, it was every line.
	/// </summary>
	internal static bool PartMatches(string[] anchor, int index, string line)
	{
		var part = anchor[index].AsSpan();
		var text = line.AsSpan();
		
		if(part.IsWhiteSpace())
			
			return text.IsWhiteSpace();
		
		if(index == 0)
			
			return text.TrimEnd().EndsWith(part.TrimEnd(), StringComparison.Ordinal);
		
		return index == anchor.Length - 1
			? text.TrimStart().StartsWith(part.TrimStart(), StringComparison.Ordinal)
			: text.Trim().SequenceEqual(part.Trim());
	}
	
	/// <summary>
	///     The 0-based line from which most lines of a text of several are in the file, how many are,
	///     and the first of them that is not; -1 for the line where none is. For a text that is
	///     nowhere whole: an anchor here, the pattern of <c>roslyn_replace_in_file</c> (#698).
	/// </summary>
	internal static (int Nearest, int Most, int Off) NearestPlace(string[] lines, string[] anchor)
	{
		var (nearest, most) = (-1, 0);
		
		// Also where the anchor runs past the end of the file: its first lines may be the file's last.
		for(var start = 0; start < lines.Length; start++) {
			
			var matching = 0;
			
			for(var part = 0; part < anchor.Length && start + part < lines.Length; part++)
				if(PartMatches(anchor, part, lines[start + part]))
					matching++;
			
			if(matching > most)
				(nearest, most) = (start, matching);
		}
		
		if(nearest < 0)
			
			return (-1, 0, 0);
		
		// None is off where the lines all match and the whole does not, which only whitespace does.
		var off = Enumerable.Range(0, anchor.Length).FirstOrDefault(part => nearest + part >= lines.Length || !PartMatches(anchor, part, lines[nearest + part]), -1);
		
		return (off < 0 ? -1 : nearest, most, off);
	}
	
	/// <summary>
	///     What to do about an anchor that is not in the file. For an anchor of one line, the line
	///     that differs from it in whitespace alone. For one of several, the place where most of its
	///     lines match and the first line that does not there: the first occurrence of each line on
	///     its own read as "not consecutive" where the lines were adjacent and one was off.
	/// </summary>
	static string WhyNotFound(string[] lines, string[] anchor)
	{
		static string Squeezed(string line) => string.Concat(line.Where(character => !char.IsWhiteSpace(character)));
		
		static string Cut(string line) => line.Trim() is { Length: > 80 } wide ? wide[..80] + "…" : line.Trim();
		
		if(anchor.Length == 1) {
			
			var squeezed = Squeezed(anchor[0]);
			
			return squeezed.Length > 0 && Array.FindIndex(lines, line => Squeezed(line).Contains(squeezed, StringComparison.Ordinal)) is >= 0 and var loose
				? $"The anchor is matched literally, case and whitespace exact: it is on line {loose + 1} with other whitespace (tabs and spaces are not interchangeable)."
				: "The anchor is matched literally, case and whitespace exact: it is not in the file.";
		}
		
		var (nearest, most, off) = NearestPlace(lines, anchor);
		
		var rule = $"An anchor of {anchor.Length} lines is matched by {anchor.Length} consecutive lines, case exact: its first line ends a line, its last begins one, the lines between are whole lines, and an empty line is a blank one. ";
		
		if(nearest < 0)
			
			return rule + "None of its lines is in the file that way.";
		
		return rule + $"The nearest place is line {nearest + 1}, where {most} of its {anchor.Length} lines match: its line {off + 1} " +
			(nearest + off >= lines.Length
				? "would be past the end of the file."
				: $"does not match line {nearest + off + 1}, which is '{Cut(lines[nearest + off])}'.");
	}
	
	public InsertLinesTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups)
		: base(workspace, logger, paginationCache) { this.backups = backups; }
	
	[McpServerTool(Name = "roslyn_insert_lines", Destructive = false, Title = "Insert Lines", OpenWorld = false)]
		[Description(
		"Use this to add new lines to a file at a specific location without constructing surrounding-context replacement patterns. " +
		"Specify the insertion point by 1-based line number (atLine), by a literal anchor pattern to insert after " +
		"(insertAfter), or by a literal anchor pattern to insert before (insertBefore) — exactly one specifier is required. " +
		"Lines are inserted exactly as provided; indentation is the caller's responsibility. " +
		"In a C# file, an insertion that would land between a declaration and its doc comment or attributes is moved above them, " +
		"and _caution says so: inserted_line_ranges are where the lines went. Text that itself ends with an attribute or a doc comment " +
		"line, for the declaration below it, is not moved. " +
		"Text that is no doc comment and would land between two lines of one doc comment goes above the comment, also said. " +
		"Anchor patterns use case-sensitive, whitespace-exact substring matching against line content — " +
		"tabs and spaces are NOT interchangeable. An anchor may span lines, to tell one place from another like it " +
		"(an attribute and the signature below it): it is then matched by consecutive lines, without regard to indentation or trailing whitespace where its lines meet, " +
		"an empty line of it being a blank line, and the text goes before its first line or after its last. " +
		"The first match is taken, and _caution names the other lines an anchor is on. An anchor that is not found is answered with the nearest place and the line that differs there, " +
		"or for one line the line that differs in whitespace alone. " +
		"Supports dryRun=true to preview the insertion without writing. Returns inserted_line_ranges as inclusive { start, end } 1-based line ranges; start equals end for a single inserted line. " +
		"For replacing existing C# syntax nodes, prefer roslyn_replace_in_code; " +
		"for text-level find/replace in any file type, use roslyn_replace_in_file."
	)]
	public async Task<object> InsertLines(
		[Description("Relative path to the file from the workspace root.")                                                ] string  filePath,
		[Description("The text to insert. May contain newlines for multi-line insertion; a line break at its end ends the last line and adds no blank line ('a\\nb\\n' is two lines).")                                 ] string  text,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("1-based line number to insert BEFORE. Mutually exclusive with insertAfter/insertBefore.")            ] int?    atLine       = null,
		[Description("Literal string pattern — inserts AFTER the first line that contains it; with line breaks, after the last of the consecutive lines it matches. Returns an error if no match is found. Mutually exclusive with atLine/insertBefore.")                    ] string? insertAfter  = null,
		[Description("Literal string pattern — inserts BEFORE the first line that contains it; with line breaks, before the first of the consecutive lines it matches. Returns an error if no match is found. Mutually exclusive with atLine/insertAfter.")                   ] string? insertBefore = null,
		[Description("Preview the insertion without writing. Returns what would change. Default: false.")                   ] bool    dryRun       = false
	)
	{
		using var scope = BeginTool("roslyn_insert_lines", filePath, new { atLine, insertAfter, insertBefore, dryRun });
		
		if(!TryResolveProjectArg(projectPath, filePath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		
		var fullPath = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
		
		if(ambiguousFile is not null)
			
			return scope.Error(ambiguousFile);
		
		if(fullPath is null)
			
			return scope.Failed("file not found", FileNotFoundError(filePath, rootPath));
		
		// Before the read, as it always was: a call without a location says so whatever the file is.
		if(CheckLocation(atLine, insertAfter, insertBefore) is { } noLocation)
			
			return scope.Failed(noLocation.Detail, noLocation.Answer);
		
		string   rawContent;
		Encoding encoding;
		
		try {
			(rawContent, encoding) = FileReader.ReadForEdit(fullPath, FileReader.DocumentLimit);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			return scope.Error(ReadFailure(ex));
		}
		
		var physical = boundary.ResolveAllowed(fullPath) ?? fullPath;
		var plan     = Plan(rawContent, text, atLine, insertAfter, insertBefore, IsCSharpSourcePath(physical));
		
		if(plan.Stop is { } stop)
			
			return scope.Failed(stop.Detail, stop.Answer);
		
		var (lines, newLines, insertIndex, eol) = (plan.Lines, plan.NewLines, plan.InsertIndex, plan.Eol);
		
		// An insertion that would separate a declaration from its doc comment or attributes goes
		// above them, and is said; any other separation is said (#578).
		var caution = plan.Caution;
		
		if(IsCSharpSourcePath(physical)) {
			
			var tree = CSharpSyntaxTree.ParseText(SourceText.From(rawContent), ParseOptionsOf(projectPath, fullPath, physical), fullPath);
			
			var (placed, detached) = DocAttachment.Check(tree, plan.Changes, [true]);
			
			caution = JoinCautions(caution, detached);
			
			// The lines are written from the line the change now begins on.
			if(placed[0].Span.Start != plan.Changes[0].Span.Start)
				insertIndex = rawContent.AsSpan(0, placed[0].Span.Start).Count('\n');
		}
		
		// The whole file is written again from its lines, as this tool always did: the result ends
		// in a line break and has one line-ending style. A batch inserts the plan's change into
		// the text as it is instead.
		var resultLines = new List<string>(lines.Length + newLines.Length);
		
		resultLines.AddRange(lines[..insertIndex]);
		resultLines.AddRange(newLines);
		resultLines.AddRange(lines[insertIndex..]);
		
		
		// A file of a legacy code page keeps it (#601): a character it cannot hold refuses the
		// insertion, before the dry-run exit, so that a dry run's verdict is the write's.
		if(!FileWriter.TryEncode(string.Join(eol, newLines), encoding, out _, out var unencodable))
			
			return scope.Failed("character not in the file's encoding", Unencodable(filePath, unencodable!, encoding));
		
		if(dryRun)
			
			return scope.Outcome("dry run", new InsertLinesResult(false, insertIndex + 1, newLines.Length, Enumerable.Range(insertIndex + 1, newLines.Length),
				message: $"Dry run: {newLines.Length} line(s) would be inserted at line {insertIndex + 1}.") { Caution = caution });
		
		// Preserve the file's original line-ending style — computed once, used for backup,
		// write, and post-write verification.
		var resultText  = string.Join(eol, resultLines) + eol
		;
		// In the encoding the file had, byte order mark included (#601).
		var resultBytes = FileWriter.Encode(resultText, encoding)
		;
		
		bool    preSaved  = false;
		string? backupToken = null;
		
		try {
			
			backupToken = await backups.SavePreAsync(fullPath, projectPath, "roslyn_insert_lines");
			preSaved    = backupToken is not null;
			await backups.SavePostAsync(fullPath, projectPath, "roslyn_insert_lines", resultBytes);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			var hint = preSaved
				? "Resolve the issue and retry. The pre-change snapshot that was saved is not needed since the file was not touched."
				: "Resolve the issue (disk space or permissions) and retry.";
			
			return scope.Error(new ErrorResult(
				$"Write aborted — could not save {(preSaved ? "post" : "pre")}-change backup: {ex.Message}. The file was not modified.",
				hint));
		}
		
		try {
			
			await workspace.ApplyTextChange(projectPath, fullPath, SourceText.From(resultText, encoding));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException) {
			return scope.Error(NamingBackup(new ErrorResult($"Write failed — '{filePath}' may be in an inconsistent state: {ex.Message}.", BackupRecoveryHint(filePath)), backupToken));
		}
		
		// TryRecoverTruncation subsumes CheckForTruncation: it detects the same empty-file outcome
		// and additionally self-heals before reporting. Running both would re-stat the file and, for a
		// result of four bytes or fewer, report a truncation that recovery had already cleared.
		if(await TryRecoverTruncation(filePath, fullPath, projectPath, resultBytes) is { } truncErr)
			
			return scope.Error(NamingBackup(truncErr, backupToken));
		
		return scope.Outcome("inserted", new InsertLinesResult(true, insertIndex + 1, newLines.Length, Enumerable.Range(insertIndex + 1, newLines.Length), backupToken: backupToken) { Caution = caution });
	}
}

/// <summary>The plan of one <c>roslyn_insert_lines</c> edit: its change, and the lines the tool itself writes the file from.</summary>
internal sealed record InsertPlan : EditPlan
{
	public string[] Lines       { get; init; } = [];
	public string[] NewLines    { get; init; } = [];
	public int      InsertIndex { get; init; }
	public string   Eol         { get; init; } = "\n";
}
