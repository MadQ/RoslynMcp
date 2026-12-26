using System.Text;
using System.Xml;

namespace RoslynMcp.Tools;

/// <summary>
///     A project or props file as its elements with the place of each in the text (#527): what
///     a structured edit needs to change one element and leave every other character of the
///     file as it is. An XML document object knows what a file says and not where: written back
///     from one, a file comes out with its attributes requoted, its blank lines and comments
///     moved, and a diff nobody asked for. So the file is read once by the XML reader, which
///     says for each element and attribute the line and column it starts at, and an edit is a
///     span of the text and what replaces it.
///     <para>
///         Only elements and attributes are kept, and an element's own text. Comments and
///         processing instructions are not, since no edit names one: they are characters between
///         the spans. A file the reader refuses is not edited at all.
///     </para>
/// </summary>
internal sealed class ProjectXml
{
	/// <summary>An attribute, with where its value lies between its quotes.</summary>
	internal sealed record Attribute(string Name, string Value, int NameStart, int ValueStart, int ValueEnd);
	
	internal sealed class Element
	{
		public required string Name      { get; init; }
		
		/// <summary>The name as written, with a prefix where it has one: what a closing tag repeats.</summary>
		public required string Written   { get; init; }
		public required int    Line      { get; init; }
		public Element?        Parent    { get; init; }
		public List<Element>   Children  { get; } = [];
		public List<Attribute> Attributes { get; } = [];
		
		/// <summary>The <c>&lt;</c> of the start tag.</summary>
		public int Start { get; init; }
		
		/// <summary>Behind the name in the start tag.</summary>
		public int NameEnd { get; init; }
		
		/// <summary>Behind the <c>&gt;</c> of the start tag.</summary>
		public int OpenEnd { get; set; }
		
		/// <summary>The <c>&lt;</c> of the end tag; <see cref="OpenEnd"/> for an element written without one.</summary>
		public int ContentEnd { get; set; }
		
		/// <summary>Behind the element's last character.</summary>
		public int End { get; set; }
		
		/// <summary>Written as <c>&lt;Name /&gt;</c>.</summary>
		public bool SelfClosing { get; set; }
		
		internal StringBuilder? Content;
		
		/// <summary>The element's own text, unescaped and as written otherwise.</summary>
		public string Value => Content?.ToString() ?? "";
		
		public Attribute? Find(string attribute) => Attributes.FirstOrDefault(one => one.Name.Equals(attribute, StringComparison.OrdinalIgnoreCase));
		
		public string? this[string attribute] => Find(attribute)?.Value;
		
		public Element? Child(string name) => Children.FirstOrDefault(child => child.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
	}
	
	/// <summary>A span of the text and what takes its place; a span of no length is an insertion.</summary>
	internal readonly record struct Edit(int Start, int Length, string Text);
	
	public string  Text { get; }
	public Element Root { get; }
	
	/// <summary>The file's line break: that of its first line, and the platform's for a file of one line.</summary>
	public string Eol { get; }
	
	/// <summary>What a child is indented by beyond its parent, read off the first child that is: two spaces where none says.</summary>
	public string Unit { get; }
	
	ProjectXml(string text, Element root)
	{
		Text = text;
		Root = root;
		
		var firstBreak = text.IndexOf('\n');
		
		Eol  = firstBreak < 0 ? Environment.NewLine : firstBreak > 0 && text[firstBreak - 1] == '\r' ? "\r\n" : "\n";
		Unit = "  ";
		
		foreach(var element in Descendants()) {
			
			if(element.Parent is not { } parent || LineStart(element.Start) == LineStart(parent.Start))
				continue;
			
			var (outer, inner) = (Indent(parent), Indent(element));
			
			if(inner.Length > outer.Length && inner.StartsWith(outer, StringComparison.Ordinal)) {
				
				Unit = inner[outer.Length..];
				break;
			}
		}
	}
	
	/// <summary>
	///     The file as its elements, or null with <paramref name="error"/> for text that is not
	///     well-formed XML, or whose positions the reader names do not hold what they must (then
	///     nothing is edited by position).
	/// </summary>
	public static ProjectXml? TryParse(string text, out string? error)
	{
		error = null;
		
		// Where each line begins, as the XML reader counts lines: \n, \r\n and a lone \r end one.
		var lines = new List<int> { 0 };
		
		for(var index = 0; index < text.Length; index++)
			if(text[index] == '\n' || text[index] == '\r' && (index + 1 == text.Length || text[index + 1] != '\n'))
				lines.Add(index + 1);
		
		int At(IXmlLineInfo info) => info.LineNumber >= 1 && info.LineNumber <= lines.Count ? lines[info.LineNumber - 1] + info.LinePosition - 1 : -1;
		
		static InvalidDataException Misplaced(string what) => new($"the XML reader's position for {what} does not hold it");
		
		var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
		
		Element? root = null, current = null;
		
		try {
			
			using var reader = XmlReader.Create(new StringReader(text), settings);
			
			var info = (IXmlLineInfo) reader;
			
			while(reader.Read()) {
				
				switch(reader.NodeType) {
					
					case XmlNodeType.Element: {
						
						var name = At(info);
						
						if(name < 1 || text[name - 1] != '<' || string.CompareOrdinal(text, name, reader.Name, 0, reader.Name.Length) != 0)
							throw Misplaced($"<{reader.Name}>");
						
						var element = new Element {
							Name = reader.LocalName, Written = reader.Name, Line = info.LineNumber, Parent = current, Start = name - 1, NameEnd = name + reader.Name.Length
						};
						
						var empty = reader.IsEmptyElement;
						var scan  = element.NameEnd;
						
						if(reader.MoveToFirstAttribute()) {
							
							do {
								
								var at = At(info);
								
								if(at < 0 || string.CompareOrdinal(text, at, reader.Name, 0, reader.Name.Length) != 0)
									throw Misplaced($"the attribute {reader.Name}");
								
								var index = at + reader.Name.Length;
								
								while(index < text.Length && char.IsWhiteSpace(text[index])) index++;
								
								if(index >= text.Length || text[index] != '=')
									throw Misplaced($"the attribute {reader.Name}");
								
								index++;
								
								while(index < text.Length && char.IsWhiteSpace(text[index])) index++;
								
								if(index >= text.Length || text[index] is not ('"' or '\'') || text.IndexOf(text[index], index + 1) is not (> 0 and var close))
									throw Misplaced($"the attribute {reader.Name}");
								
								// Namespace declarations are attributes to the reader and none to MSBuild.
								if(reader.Prefix != "xmlns" && reader.Name != "xmlns")
									element.Attributes.Add(new(reader.LocalName, reader.Value, at, index + 1, close));
								
								scan = Math.Max(scan, close + 1);
							}
							while(reader.MoveToNextAttribute());
							
							reader.MoveToElement();
						}
						
						// Behind the last attribute value there is no quote left in the tag, so the
						// next '>' ends it.
						var end = text.IndexOf('>', scan);
						
						if(end < 0 || empty != (text[end - 1] == '/'))
							throw Misplaced($"the end of <{reader.Name}>");
						
						element.OpenEnd = end + 1;
						
						if(current is null)
							root = element;
						else
							current.Children.Add(element);
						
						if(empty)
							(element.ContentEnd, element.End, element.SelfClosing) = (element.OpenEnd, element.OpenEnd, true);
						else
							current = element;
						
						break;
					}
					
					case XmlNodeType.EndElement: {
						
						var name = At(info);
						
						if(current is null || name < 2 || text[name - 1] != '/' || text[name - 2] != '<' || text.IndexOf('>', name) is not (> 0 and var close))
							throw Misplaced($"</{reader.Name}>");
						
						(current.ContentEnd, current.End) = (name - 2, close + 1);
						current = current.Parent;
						
						break;
					}
					
					case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
						
						if(current is not null && (reader.NodeType != XmlNodeType.Whitespace || current.Content is not null))
							(current.Content ??= new()).Append(reader.Value);
						
						break;
				}
			}
		}
		catch(Exception ex) when(ex is XmlException or InvalidDataException) {
			
			error = ex is XmlException xml ? $"line {xml.LineNumber}: {xml.Message}" : ex.Message;
			
			return null;
		}
		
		if(root is null) {
			
			error = "the file has no root element";
			
			return null;
		}
		
		return new(text, root);
	}
	
	/// <summary>Every element, the root first, in the order of the text.</summary>
	public IEnumerable<Element> Descendants()
	{
		var next = new Stack<Element>();
		
		next.Push(Root);
		
		while(next.TryPop(out var element)) {
			
			yield return element;
			
			for(var index = element.Children.Count - 1; index >= 0; index--)
				next.Push(element.Children[index]);
		}
	}
	
	/// <summary>
	///     The elements named <paramref name="name"/> directly inside a <paramref name="group"/>
	///     (<c>PropertyGroup</c>, <c>ItemGroup</c>) that an evaluation reads: not one inside a
	///     target, which is set when the target runs.
	/// </summary>
	public IEnumerable<Element> In(string group, string name) => Descendants().Where(element =>
		element.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
		&& element.Parent is { } parent && parent.Name == group
		&& !Ancestors(element).Any(ancestor => ancestor.Name == "Target"));
	
	public static IEnumerable<Element> Ancestors(Element element)
	{
		for(var parent = element.Parent; parent is not null; parent = parent.Parent)
			yield return parent;
	}
	
	/// <summary>
	///     The conditions an element is under, its own and those of the elements around it (a
	///     group's, a <c>When</c>'s), outermost first and joined with " and "; null for none.
	/// </summary>
	public static string? ConditionOf(Element element)
	{
		var conditions = Ancestors(element).Reverse().Append(element)
			.Select(one => one["Condition"]?.Trim())
			.Where(condition => !string.IsNullOrEmpty(condition));
		
		return string.Join(" and ", conditions) is { Length: > 0 } joined ? joined : null;
	}
	
	/// <summary>Whether two conditions are one, written with other spacing or in another case; null is no condition.</summary>
	public static bool SameCondition(string? one, string? other)
	{
		static string Bare(string? condition) => string.Concat((condition ?? "").Where(character => !char.IsWhiteSpace(character)));
		
		return Bare(one).Equals(Bare(other), StringComparison.OrdinalIgnoreCase);
	}
	
	/// <summary>The values of an <c>Include</c>: several are written in one attribute with semicolons between them.</summary>
	public static string[] Includes(string? value) => (value ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
	
	/// <summary>Whether two item names are one: a package's id or a path, in either case and with either slash.</summary>
	public static bool SameInclude(string one, string other)
		=> one.Trim().Replace('\\', '/').Equals(other.Trim().Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
	
	/// <summary>Where the line of <paramref name="offset"/> begins.</summary>
	public int LineStart(int offset)
	{
		while(offset > 0 && Text[offset - 1] is not ('\n' or '\r'))
			offset--;
		
		return offset;
	}
	
	/// <summary>The whitespace an element's line begins with; empty for one that does not begin its line.</summary>
	public string Indent(Element element)
	{
		var start = LineStart(element.Start);
		var lead  = Text[start..element.Start];
		
		return string.IsNullOrWhiteSpace(lead) ? lead : "";
	}
	
	// Behind the line break that follows offset with only blanks between, or -1 where the line goes on.
	int BehindBreak(int offset)
	{
		while(offset < Text.Length && Text[offset] is ' ' or '\t')
			offset++;
		
		return offset == Text.Length ? offset
			: Text[offset] == '\n' ? offset + 1
			: Text[offset] == '\r' ? offset + (offset + 1 < Text.Length && Text[offset + 1] == '\n' ? 2 : 1)
			: -1;
	}
	
	/// <summary>
	///     The lines a span takes whole: from the start of its first line, where only whitespace
	///     stands before it, to behind the break of its last, where only blanks follow it.
	/// </summary>
	public (int Start, int End) Lines(int start, int end)
	{
		var first  = LineStart(start);
		var behind = BehindBreak(end);
		
		return string.IsNullOrWhiteSpace(Text[first..start]) && behind >= 0 ? (first, behind) : (start, end);
	}
	
	/// <summary>Lines of text put behind the line an element ends on.</summary>
	public Edit After(Element element, string lines)
		=> BehindBreak(element.End) is >= 0 and var behind && behind > element.End && Text[behind - 1] is '\n' or '\r'
			? new(behind, 0, lines + Eol)
			: new(element.End, 0, Eol + lines)
	;
	
	/// <summary>
	///     An element taken out with the lines it has to itself, and with its group where it was
	///     the group's only content. Where that leaves two blank lines together, one goes with it.
	/// </summary>
	public Edit Remove(Element element)
	{
		// Only a group that holds nothing else: a comment beside the element (an item commented
		// out, a note on the group) is somebody's, and stays with its group.
		if(element.Parent is { Children.Count: 1, Name: "ItemGroup" or "PropertyGroup" } group && group != Root
			&& string.IsNullOrWhiteSpace(Text[group.OpenEnd..element.Start]) && string.IsNullOrWhiteSpace(Text[element.End..group.ContentEnd]))
			element = group;
		
		var (start, end) = Lines(element.Start, element.End);
		
		if(start > 0 && start == LineStart(start) && end > element.End) {
			
			// The line before: blank when the break before it is directly behind another.
			var before = start - 1;
			
			if(before > 0 && Text[before] == '\n' && Text[before - 1] == '\r')
				before--;
			
			var blankBefore = string.IsNullOrWhiteSpace(Text[LineStart(before)..before]);
			
			if(blankBefore && end < Text.Length && BehindBreak(end) is > 0 and var behind && behind > end && Text[behind - 1] is '\n' or '\r')
				end = behind;
		}
		
		return new(start, end - start, "");
	}
	
	/// <summary>
	///     A new child of a group directly below the root: in the group there is for it, or in a
	///     new one. <paramref name="beside"/> names the kind of child to stand with, for items: the
	///     last group that holds one takes it, behind the last of them, and a group of other items
	///     does not, unless a condition picks it. Null for a file with nowhere to put it.
	/// </summary>
	public Edit? Add(string groupName, string? condition, string child, string? beside)
	{
		if(Root.SelfClosing)
			
			return null;
		
		bool Holds(Element group) => beside is not null && group.Children.Any(one => one.Name.Equals(beside, StringComparison.OrdinalIgnoreCase));
		
		List<Element> groups = [..Root.Children.Where(group => group.Name == groupName && !group.SelfClosing && SameCondition(group["Condition"], condition))];
		
		var into = beside is null ? groups.FirstOrDefault()
			: groups.LastOrDefault(Holds) ?? (condition is not null ? groups.LastOrDefault() : null);
		
		if(into is not null) {
			
			var last = (beside is null ? null : into.Children.LastOrDefault(one => one.Name.Equals(beside, StringComparison.OrdinalIgnoreCase))) ?? into.Children.LastOrDefault();
			
			if(last is not null && LineStart(last.Start) != LineStart(into.Start))
				
				return After(last, Indent(last) + child);
			
			if(last is null) {
				
				var inner = Indent(into) + Unit;
				var close = into.ContentEnd;
				
				// The end tag on a line of its own takes the child above it; one on the
				// line of the start tag is moved down.
				return LineStart(close) is var line && line > into.Start && string.IsNullOrWhiteSpace(Text[line..close])
					? new(line, 0, inner + child + Eol)
					: new(into.OpenEnd, close - into.OpenEnd, Eol + inner + child + Eol + Indent(into));
			}
		}
		
		var open   = condition is null ? $"<{groupName}>" : $"<{groupName} Condition=\"{EscapeAttribute(condition)}\">";
		var anchor = Root.Children.LastOrDefault(one => one.Name == groupName)
			?? (groupName == "ItemGroup" ? Root.Children.LastOrDefault(one => one.Name == "PropertyGroup") ?? Root.Children.LastOrDefault() : null);
		
		var outer  = anchor is not null ? Indent(anchor) : Root.Children.FirstOrDefault() is { } first ? Indent(first) : Indent(Root) + Unit;
		var block  = $"{outer}{open}{Eol}{outer}{Unit}{child}{Eol}{outer}</{groupName}>";
		
		// Behind the group before it, with a blank line between.
		if(anchor is not null)
			
			return After(anchor, Eol + block);
		
		// The first group of its kind and nothing to stand behind: before the first element, or
		// as the only content of the root.
		if(Root.Children.FirstOrDefault() is { } before && LineStart(before.Start) is var start && string.IsNullOrWhiteSpace(Text[start..before.Start]) && start > Root.Start)
			
			return new(start, 0, block + Eol + Eol);
		
		var end = Root.ContentEnd;
		
		return LineStart(end) is var endLine && endLine > Root.Start && string.IsNullOrWhiteSpace(Text[endLine..end])
			? new(endLine, 0, block + Eol)
			: new(end, 0, Eol + block + Eol + Indent(Root));
	}
	
	/// <summary>The text with <paramref name="edits"/> made, which must not overlap; insertions at one place are written in the order given.</summary>
	public static string Apply(string text, IReadOnlyList<Edit> edits)
	{
		var result = new StringBuilder(text.Length + edits.Sum(edit => edit.Text.Length));
		var at     = 0;
		
		foreach(var edit in edits.Select((edit, index) => (edit, index)).OrderBy(one => one.edit.Start).ThenBy(one => one.index).Select(one => one.edit)) {
			
			if(edit.Start < at)
				throw new InvalidOperationException("The edits of one file overlap.");
			
			result.Append(text, at, edit.Start - at).Append(edit.Text);
			at = edit.Start + edit.Length;
		}
		
		return result.Append(text, at, text.Length - at).ToString();
	}
	
	public static string EscapeText(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
	
	/// <summary>
	///     For a value between quotes of the kind given. Only that quote is escaped: a condition
	///     is full of single quotes, and between double quotes they stay as a person writes them.
	/// </summary>
	public static string EscapeAttribute(string value, char quote = '"')
		=> quote == '\'' ? EscapeText(value).Replace("'", "&apos;") : EscapeText(value).Replace("\"", "&quot;");
}
