using System.Text;

namespace RoslynMcp.Tools;

internal sealed partial class ReplaceInFileTool
{
	/// <summary>
	///     Why a literal pattern is not in a file (#698). "No matches found." alone cost a read of the
	///     place and a second call, for what was mostly one tab too few.
	/// </summary>
	static class NotFound
	{
		const int MaxQuoted = 80;
		const int MaxRuns   = 8;
		
		// The comparison holds a second copy of the file and a position per character: for source and
		// config, not for a log of many megabytes.
		const int MaxContent = 4_000_000;
		
		/// <summary>
		///     The place that is most likely meant and the first thing that differs there: the same text
		///     with other whitespace, the same in another case, or for a pattern of several lines the
		///     place where most of its lines are. Null where the file has nothing like it.
		/// </summary>
		internal static string? Why(string content, string pattern, bool caseSensitive)
		{
			var sought = Squeeze(pattern);
			
			if(sought.Text.Length == 0 || content.Length > MaxContent)
				
				return null;
			
			var file = Squeeze(content);
			var at   = file.Text.IndexOf(sought.Text, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
			
			if(at >= 0 && Whitespace(content, file.Origin, at, pattern, sought.Origin) is { } differs)
				
				return $"A literal pattern is matched with its whitespace. The text is on line {LineOf(content, file.Origin[at])} with other whitespace: {differs}.";
			
			if(caseSensitive && (at = file.Text.IndexOf(sought.Text, StringComparison.OrdinalIgnoreCase)) >= 0) {
				
				var line = LineOf(content, file.Origin[at]);
				
				return Whitespace(content, file.Origin, at, pattern, sought.Origin) is { } also
					? $"The text is on line {line} in another case and with other whitespace: {also}."
					: $"The text is on line {line} in another case; caseSensitive: false matches it.";
			}
			
			var parts = InsertLinesTool.AnchorLines(pattern);
			
			if(parts.Length < 2)
				
				return null;
			
			var lines = content.Split('\n');
			var (nearest, most, off) = InsertLinesTool.NearestPlace(lines, parts);
			
			// A place that shares only braces and blank lines with the pattern is any place.
			if(nearest < 0 || !parts.Where((part, index) => part.Any(char.IsLetterOrDigit) && nearest + index < lines.Length && InsertLinesTool.PartMatches(parts, index, lines[nearest + index])).Any())
				
				return null;
			
			return $"The nearest place is line {nearest + 1}, where {most} of the pattern's {parts.Length} lines match: its line {off + 1}, '{Cut(parts[off])}', " +
				(nearest + off >= lines.Length
					? "would be past the end of the file."
					: $"is '{Cut(lines[nearest + off])}' in the file, on line {nearest + off + 1}.");
		}
		
		// The text without its whitespace, and where each character of that is in the text.
		static (string Text, List<int> Origin) Squeeze(string text)
		{
			var squeezed = new StringBuilder(text.Length);
			var origin   = new List<int>();
			
			for(var i = 0; i < text.Length; i++)
				if(!char.IsWhiteSpace(text[i])) {
					
					squeezed.Append(text[i]);
					origin.Add(i);
				}
			
			return (squeezed.ToString(), origin);
		}
		
		/// <summary>
		///     The first whitespace that differs between the pattern and the place in the file that has its
		///     other characters, from the <paramref name="at"/>th on. Null where none does.
		/// </summary>
		static string? Whitespace(string content, List<int> inFile, int at, string pattern, List<int> inPattern)
		{
			for(var i = 0; i <= inPattern.Count; i++) {
				
				var written = Gap(pattern, inPattern, i);
				var has     = Gap(content, inFile, at + i);
				var plain   = has.Replace("\r\n", "\n");
				
				// A line feed of the pattern matches a CRLF too. Before its first character and behind
				// its last the pattern need not have all the whitespace that is there.
				if(i == 0             ? has.EndsWith(written, StringComparison.Ordinal)   || plain.EndsWith(written, StringComparison.Ordinal)
					: i == inPattern.Count ? has.StartsWith(written, StringComparison.Ordinal) || plain.StartsWith(written, StringComparison.Ordinal)
					: has == written || plain == written)
					continue;
				
				var where = i < inPattern.Count
					? $"before '{Word(pattern, inPattern[i])}' on line {LineOf(content, inFile[at + i])}"
					: "behind its last character";
				
				return $"{where} the file has {Describe(has)}, the pattern {Describe(written)}";
			}
			
			return null;
		}
		
		// The whitespace before the character at an index of the squeezed text.
		static string Gap(string text, List<int> origin, int index)
		{
			var start = index == 0 ? 0 : origin[index - 1] + 1;
			var end   = index == origin.Count ? text.Length : origin[index];
			
			return text[start..end];
		}
		
		// Whitespace in words, as runs of one kind: "1 line break, 3 tabs".
		static string Describe(string whitespace)
		{
			var runs = new List<(string Kind, int Count)>();
			
			for(var i = 0; i < whitespace.Length; i++) {
				
				string kind;
				
				if(whitespace[i] == '\r' && i + 1 < whitespace.Length && whitespace[i + 1] == '\n') {
					
					kind = "CRLF line break";
					i++;
				}
				else
					kind = whitespace[i] switch {
						'\t' => "tab",
						' '  => "space",
						'\n' => "line break",
						var other => $"U+{(int) other:X4}"
					};
				
				if(runs.Count > 0 && runs[^1].Kind == kind)
					runs[^1] = (kind, runs[^1].Count + 1);
				else
					runs.Add((kind, 1));
			}
			
			return runs.Count == 0
				? "none"
				: string.Join(", ", runs.Take(MaxRuns).Select(run => $"{run.Count} {run.Kind}{(run.Count == 1 ? "" : "s")}")) + (runs.Count > MaxRuns ? ", …" : "");
		}
		
		static string Word(string text, int start)
		{
			var end = start;
			
			while(end < text.Length && end - start < 30 && !char.IsWhiteSpace(text[end]))
				end++;
			
			return text[start..end];
		}
		
		static string Cut(string line) => line.Trim() is { Length: > MaxQuoted } wide ? wide[..MaxQuoted] + "…" : line.Trim();
		
		static int LineOf(string content, int position) => content.AsSpan(0, position).Count('\n') + 1;
	}
}
