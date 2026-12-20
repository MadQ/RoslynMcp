using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Tools;

/// <summary>
///     Whether an edit separated a doc comment or an attribute from the declaration it belongs to
///     (#578). The file still compiles and nothing said so: a member inserted between a method's
///     <c>///</c> lines and the method took them over, and the method was left undocumented; a
///     member deleted with its doc comment left behind handed that comment to the next one, or to
///     nothing (CS1587, reported only where documentation is generated). Attributes move the same
///     way: inserted between <c>[Fact]</c> and its method, new code is the test.
///     <para>
///         Judged on the two syntax trees, before and after, for every doc comment and attribute
///         list the edit left unchanged: which declaration it belongs to after the edit. A
///         declaration is known by what it is (kind, containing type, name, parameter types), not by
///         where it is. One that is still there must still have its comment and attributes. One the
///         edit removed or renamed leaves them behind when they now belong to another declaration
///         that was there before, or to none; a declaration the edit wrote in its place, a rename
///         included, takes them over.
///         A blank line between a doc comment and its member splits nothing: Roslyn attaches it.
///     </para>
///     <para>
///         A split by an insertion the caller allows to move (one of <c>roslyn_insert_lines</c>,
///         alone or in a batch) is corrected: the insertion goes to the line where the declaration's
///         doc comment and attributes begin, and the answer says so. Nobody puts a member between a
///         doc comment and the member it documents on purpose. A replacement is never moved, since it
///         may have meant to drop or rewrite the comment, and nothing is refused: a split compiles.
///         Plain <c>//</c> comments are not judged, since which member one belongs to is a guess.
///     </para>
/// </summary>
internal static class DocAttachment
{
	enum Fault { Taken, Orphaned, LeftBehind, LeftWithNothing }
	
	// One doc comment or attribute list whose declaration is not the one it had. Line is the line it
	// is on after the edit; BlockStart and Head, before it, bound where an insertion separates it.
	sealed record Split(Fault Fault, bool Attribute, int Line, string Member, string? Owner, int BlockStart, int Head);
	
	/// <summary>
	///     The changes as they are to be made, with any insertion that separated a declaration from
	///     its doc comment or attributes moved above them, and a caution naming what was moved and
	///     every separation that is left; null when there is none.
	/// </summary>
	/// <param name="before">The file's tree before the edit, parsed with the options the file has.</param>
	/// <param name="changes">The edit's changes to the text of <paramref name="before"/>, in any order.</param>
	/// <param name="movable">For each change, whether it is an insertion the caller allows to move.</param>
	internal static (TextChange[] Changes, string? Caution) Check(SyntaxTree before, IReadOnlyList<TextChange> changes, IReadOnlyList<bool> movable)
	{
		var original = before.GetText().ToString();
		var order    = Enumerable.Range(0, changes.Count).OrderBy(index => changes[index].Span.Start).ToArray();
		var sorted   = order.Select(index => changes[index]).ToArray();
		var splits   = Find(before, sorted);
		
		if(splits.Count == 0)
			
			return ([..changes], null);
		
		var adjusted = sorted.ToArray();
		var moves    = new List<(int Index, Split Split, int From)>();
		
		// The tree of the edit as it was given, parsed once however many insertions ask it.
		SyntaxNode? given = null;
		
		foreach(var split in splits) {
			
			if(split.Fault is not (Fault.Taken or Fault.Orphaned) || moves.Any(move => move.Split.BlockStart == split.BlockStart))
				continue;
			
			var lineStart = LineStart(original, split.BlockStart);
			
			for(var i = 0; i < adjusted.Length; i++) {
				
				var change = adjusted[i];
				
				if(!movable[order[i]] || change.Span.Length != 0 || change.Span.Start <= lineStart || change.Span.Start > split.Head
					|| !IsLineStart(original, change.Span.Start) || !change.NewText!.EndsWith('\n')
					|| BringsBlock(given ??= CSharpSyntaxTree.ParseText(before.GetText().WithChanges(sorted).ToString(), (CSharpParseOptions) before.Options, before.FilePath).GetRoot(), sorted, i))
					continue;
				
				// Not across another edit of the same batch: the text between is that edit's, and two
				// insertions at one place have no order.
				if(adjusted.Where((other, j) => j != i && other.Span.End >= lineStart && other.Span.Start <= change.Span.Start).Any())
					continue;
				
				moves.Add((i, split, change.Span.Start));
				adjusted[i] = new TextChange(new TextSpan(lineStart, 0), change.NewText);
				
				break;
			}
		}
		
		var notes = new List<string>();
		
		if(moves.Count > 0) {
			
			var resorted = adjusted.OrderBy(change => change.Span.Start).ToArray();
			var left     = Find(before, resorted);
			
			// A move is kept only where it mends what it was made for; otherwise the edit is made as
			// it was given, and said.
			if(moves.All(move => !left.Any(other => other.BlockStart == move.Split.BlockStart && other.Fault is Fault.Taken or Fault.Orphaned))) {
				
				var lines = before.GetText().Lines;
				
				foreach(var (_, split, from) in moves)
					notes.Add($"The insertion at line {lines.GetLineFromPosition(from).LineNumber + 1} was moved up to line {lines.GetLineFromPosition(split.BlockStart).LineNumber + 1}, above the doc comment and attributes of '{split.Member}', which it would have separated from '{split.Member}'.");
				
				splits = left;
			}
			else {
				
				adjusted = sorted;
				moves.Clear();
			}
		}
		
		notes.AddRange(splits.DistinctBy(split => (split.Member, split.Fault)).Select(Describe));
		
		// In the order the caller gave, so that a caller that keeps its own list of changes per edit
		// can take each one back where it was.
		var result = new TextChange[changes.Count];
		
		for(var i = 0; i < order.Length; i++)
			result[order[i]] = adjusted[i];
		
		return (result, notes.Count == 0 ? null : string.Join(" ", notes));
	}
	
	// Whether the text one change writes ends with an attribute or a doc comment for the declaration
	// below it (#613): that text was written for the place it names. Moved above the declaration's own
	// attribute, a new test method that ended with the [Fact] for the next one left that one with two
	// and itself with none. Asked of the tree of the edit as it was given, not of the text: an
	// attribute can take several lines or be followed by a comment or a directive, and a collection
	// expression is no attribute.
	static bool BringsBlock(SyntaxNode root, TextChange[] sorted, int index)
	{
		var start = sorted[index].Span.Start;
		
		for(var i = 0; i < index; i++)
			start += (sorted[i].NewText?.Length ?? 0) - sorted[i].Span.Length;
		
		var written = new TextSpan(start, sorted[index].NewText!.Length);
		
		if(written.End >= root.FullSpan.End)
			
			return false;
		
		// The first token below the text is in the declaration that has whatever the text ends with.
		return root.FindToken(written.End).Parent?.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } below
			&& (below.AttributeLists.Any(list => written.Contains(list.SpanStart)) || DocsOf(below).Any(doc => written.Contains(doc.SpanStart)));
	}

	static IEnumerable<SyntaxTrivia> DocsOf(MemberDeclarationSyntax declaration)
		=> declaration.GetFirstToken().LeadingTrivia.Where(trivia => trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));
	
	static string Describe(Split split)
	{
		var what = split.Attribute ? "an attribute" : "the doc comment";
		
		return split.Fault switch {
			
			Fault.Taken          => $"Line {split.Line}: {what} of '{split.Member}' now belongs to '{split.Owner}', which the edit put between them.",
			Fault.Orphaned       => $"Line {split.Line}: {what} of '{split.Member}' now belongs to no declaration.",
			Fault.LeftBehind     => $"Line {split.Line}: {what} of '{split.Member}', which the edit removed or replaced, was left behind and now belongs to '{split.Owner}'.",
			_                    => $"Line {split.Line}: {what} of '{split.Member}', which the edit removed or replaced, was left behind and belongs to no declaration.",
		};
	}
	
	// Every doc comment and attribute list of a declaration that the changes leave unchanged, and
	// whether it still belongs where it belonged. Declarations are told apart by what they are (their
	// kind, containing type, name and parameter types), not by where they are: a replacement that
	// rewrites a member's line moves no doc comment, and one that writes a new member in front of the
	// old one, on the old one's line, does.
	static List<Split> Find(SyntaxTree before, TextChange[] sorted)
	{
		var slid   = Slid(before.GetText().ToString(), sorted);
		var splits = FindAs(before, slid);
		
		// The placement the edit was given makes the same text, so a separation is one only when
		// that placement shows it too (#645): a class appended below one that ends in the same
		// lines slid up into that class, whose members then read as the new one's.
		// Each one on its own: in a batch, another edit's real separation must not bring back the
		// one that is only the slide's.
		if(splits.Count == 0 || slid.SequenceEqual(sorted))
			
			return splits;
		
		var given = FindAs(before, sorted);
		
		return [..splits.Where(split => given.Any(other => other.Member == split.Member && other.Attribute == split.Attribute))];
	}
	
	/// <summary>The separations of <see cref="Find"/> for one placement of the changes.</summary>
	static List<Split> FindAs(SyntaxTree before, TextChange[] sorted)
	{
		var original = before.GetText();
		
		var changed  = original.WithChanges(sorted).ToString();
		var after    = CSharpSyntaxTree.ParseText(changed, (CSharpParseOptions) before.Options, before.FilePath);
		var newRoot  = after.GetRoot();
		var splits   = new List<Split>();
		
		var keysBefore = Declarations(before.GetRoot()).Select(Key).ToHashSet(StringComparer.Ordinal);
		
		// Every declaration of a key: an edit can leave two of one name, and which is the old one is
		// not for their order to say.
		var keysAfter  = Declarations(newRoot).ToLookup(Key, StringComparer.Ordinal);
		
		// Where the text each change wrote lies after them, and where the change was made, for what
		// a declaration was handed.
		var written = new List<(TextSpan After, int From)>();
		var shift   = 0;
		
		foreach(var change in sorted) {
			
			if(change.NewText is { Length: > 0 } text)
				written.Add((new TextSpan(change.Span.Start + shift, text.Length), change.Span.Start));
			
			shift += (change.NewText?.Length ?? 0) - change.Span.Length;
		}
		
		foreach(var declaration in Declarations(before.GetRoot())) {
			
			var items = new List<(TextSpan Span, bool Attribute)>();
			
			foreach(var trivia in declaration.GetFirstToken().LeadingTrivia)
				if(trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
					items.Add((trivia.Span, false));
			
			foreach(var list in declaration.AttributeLists)
				items.Add((list.Span, true));
			
			if(items.Count == 0)
				continue;
			
			var key        = Key(declaration);
			var survives   = keysAfter.Contains(key);
			var counted    = new HashSet<int>();
			var head       = Head(declaration).SpanStart;
			var blockStart = items.Min(item => item.Span.Start);
			
			foreach(var (span, attribute) in items) {
				
				if(!Unchanged(span, sorted))
					continue;
				
				var mapped = Map(span.Start, sorted);
				var owner  = attribute ? AttributeOwner(newRoot, mapped) : DocOwner(newRoot, mapped);
				var line   = after.GetLineSpan(new TextSpan(mapped, 0)).StartLinePosition.Line + 1;
				
				Split? split = null;
				
				// Still there: it must still have what it had.
				if(survives) {
					
					if(owner is null)
						split = new(Fault.Orphaned, attribute, line, NameOf(declaration), null, blockStart, head);
					
					// Not when the edit wrote the declaration the same block again (#613): text that
					// ends with [Fact] and is put below a [Fact] gives the old one to its own member and
					// the new one to the member below, and each has what it had.
					else if(Key(owner) != key && !Handed(keysAfter[key], declaration, span, attribute, head, written, counted))
						split = Named(Fault.Taken, attribute, line, declaration, owner, blockStart, head);
				}
				
				// Removed or renamed: what has it now may be the declaration that took its place, but
				// not one that was there before, and not nothing.
				else if(owner is null)
					split = new(Fault.LeftWithNothing, attribute, line, NameOf(declaration), null, blockStart, head);
				
				else if(keysBefore.Contains(Key(owner)))
					split = Named(Fault.LeftBehind, attribute, line, declaration, owner, blockStart, head);
				
				if(split is not null) {
					
					splits.Add(split);
					
					// One per declaration: its comment and its attributes went the same way.
					break;
				}
			}
		}
		
		return splits;
	}

	// Whether a declaration has, after the edit, the attribute list or doc comment that was taken
	// from it once more, written by the change that came between the two. The same one only: another
	// attribute in its place is a declaration that lost what it had. And by that change only: an
	// attribute another edit of the batch wrote elsewhere on the declaration makes nothing good.
	// Compared as syntax, so the text's line endings and indentation need not be the file's.
	static bool Handed(IEnumerable<MemberDeclarationSyntax> now, MemberDeclarationSyntax was, TextSpan taken, bool attribute, int head, List<(TextSpan After, int From)> written, HashSet<int> counted)
	{
		// One written block makes one taken block good: of two equal attributes that were taken, a
		// text that wrote one back has lost the other.
		bool Between(int position) => written.Any(text => text.After.Contains(position) && text.From >= taken.End && text.From <= head) && !counted.Contains(position);
		
		if(attribute)
			
			return was.AttributeLists.FirstOrDefault(list => list.Span == taken) is { } lost
				&& now.SelectMany(one => one.AttributeLists).FirstOrDefault(list => Between(list.SpanStart) && SyntaxFactory.AreEquivalent(lost, list)) is { } back
				&& counted.Add(back.SpanStart);
		
		var comment = Bare(was.SyntaxTree.GetText().ToString(taken));
		
		return now.SelectMany(DocsOf).Where(doc => Between(doc.SpanStart) && Bare(doc.ToString()) == comment).Select(doc => (int?) doc.SpanStart).FirstOrDefault() is { } start
			&& counted.Add(start);
	}
	
	// A doc comment without its layout: the same comment at another indentation, or with other line
	// endings, is the same comment. The white space inside a line stays, since it is what the comment
	// says: <c>a b</c> is not <c>ab</c>.
	static string Bare(string text) => string.Join('\n', text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
	
	// What a declaration is, as far as a doc comment cares: its kind, the namespaces and types it is
	// in, an explicitly implemented interface, its name and number of type parameters, and for what can
	// be overloaded its parameters with their modifiers (M(int) and M(ref int) are two members).
	static string Key(MemberDeclarationSyntax declaration)
	{
		var parameters = declaration switch {
			
			BaseMethodDeclarationSyntax method  => method.ParameterList.Parameters,
			IndexerDeclarationSyntax indexer    => indexer.ParameterList.Parameters,
			DelegateDeclarationSyntax @delegate => @delegate.ParameterList.Parameters,
			_                                   => default,
		};
		
		var arity = declaration switch {
			
			MethodDeclarationSyntax method      => method.TypeParameterList?.Parameters.Count ?? 0,
			TypeDeclarationSyntax type          => type.TypeParameterList?.Parameters.Count ?? 0,
			DelegateDeclarationSyntax @delegate => @delegate.TypeParameterList?.Parameters.Count ?? 0,
			_                                   => 0,
		};
		
		var implemented = declaration switch {
			
			MethodDeclarationSyntax method     => method.ExplicitInterfaceSpecifier,
			BasePropertyDeclarationSyntax prop => prop.ExplicitInterfaceSpecifier,
			_                                  => null,
		};
		
		var key = $"{declaration.Kind()} {implemented?.Name}{(implemented is null ? "" : ".")}{NameOf(declaration)}`{arity}({string.Join(",", parameters.Select(parameter => $"{parameter.Modifiers} {parameter.Type}".Trim()))})";
		
		return declaration.Parent switch {
			
			BaseNamespaceDeclarationSyntax space => NamespaceOf(space) + key,
			MemberDeclarationSyntax container    => Key(container) + "." + key,
			_                                    => key,
		};
		
		static string NamespaceOf(BaseNamespaceDeclarationSyntax space)
			=> (space.Parent is BaseNamespaceDeclarationSyntax outer ? NamespaceOf(outer) : "") + space.Name + "."
		;
	}

	// A separation, named: a member and what has its comment now. Where the two share a name, with the
	// parameters; where those are the same too, with the type they are in, the interface they
	// implement and their type parameters, since "of 'Foo' now belongs to 'Foo'" says nothing.
	static Split Named(Fault fault, bool attribute, int line, MemberDeclarationSyntax member, MemberDeclarationSyntax owner, int blockStart, int head)
	{
		var (memberName, ownerName) = (NameOf(member), NameOf(owner));
		
		if(memberName == ownerName)
			(memberName, ownerName) = (Signature(member, full: false), Signature(owner, full: false));
		
		if(memberName == ownerName)
			(memberName, ownerName) = (Signature(member, full: true), Signature(owner, full: true));
		
		return new(fault, attribute, line, memberName, ownerName, blockStart, head);
		
		static string Signature(MemberDeclarationSyntax declaration, bool full)
		{
			var name = declaration switch {
				
				IndexerDeclarationSyntax indexer   => $"this[{Parameters(indexer.ParameterList.Parameters)}]",
				BaseMethodDeclarationSyntax method => $"{NameOf(declaration)}{(full && declaration is MethodDeclarationSyntax { TypeParameterList: { } generic } ? generic.ToString() : "")}({Parameters(method.ParameterList.Parameters)})",
				_                                  => NameOf(declaration),
			};
			
			if(!full)
				
				return name;
			
			var implemented = declaration switch {
				
				MethodDeclarationSyntax { ExplicitInterfaceSpecifier: { } method }       => method.Name + ".",
				BasePropertyDeclarationSyntax { ExplicitInterfaceSpecifier: { } member } => member.Name + ".",
				_                                                                         => "",
			};
			
			return (declaration.Parent is BaseTypeDeclarationSyntax type ? NameOf(type) + "." : "") + implemented + name;
		}
		
		static string Parameters(SeparatedSyntaxList<ParameterSyntax> parameters)
			=> string.Join(", ", parameters.Select(parameter => $"{parameter.Modifiers} {parameter.Type}".Trim()))
		;
	}
	
	// The declarations of types and their members, and of what a namespace or the file holds,
	// without walking into a member's body: no declaration a doc comment belongs to is in one.
	static IEnumerable<MemberDeclarationSyntax> Declarations(SyntaxNode root)
		=> root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax)
			.OfType<MemberDeclarationSyntax>()
			.Where(member => member is not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax))
	;
	
	// The first token of a declaration after its attributes: what it is, where it is kept or not.
	static SyntaxToken Head(MemberDeclarationSyntax declaration)
		=> declaration.AttributeLists.Count == 0
			? declaration.GetFirstToken()
			: declaration.AttributeLists[^1].GetLastToken().GetNextToken()
	;
	
	// The declaration a doc comment belongs to, found by a position the comment holds: its first line,
	// or a line inside it when lines were added on top of it, which makes one comment of the two.
	static MemberDeclarationSyntax? DocOwner(SyntaxNode root, int position)
	{
		var trivia = root.FindTrivia(position);
		
		if(!(trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
			|| position < trivia.SpanStart || position >= trivia.Span.End)
			
			return null;
		
		var token = trivia.Token;
		
		return token.Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault(member => member.GetFirstToken() == token && member is not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax));
	}
	
	static MemberDeclarationSyntax? AttributeOwner(SyntaxNode root, int position)
		=> root.FindToken(position).Parent?.FirstAncestorOrSelf<AttributeListSyntax>() is { } list && list.SpanStart == position
			? list.Parent as MemberDeclarationSyntax
			: null
	;
	
	static string NameOf(MemberDeclarationSyntax declaration) => declaration switch {
		
		BaseTypeDeclarationSyntax type              => type.Identifier.Text,
		DelegateDeclarationSyntax @delegate         => @delegate.Identifier.Text,
		MethodDeclarationSyntax method              => method.Identifier.Text,
		ConstructorDeclarationSyntax constructor    => constructor.Identifier.Text,
		DestructorDeclarationSyntax destructor      => "~" + destructor.Identifier.Text,
		PropertyDeclarationSyntax property          => property.Identifier.Text,
		EventDeclarationSyntax @event               => @event.Identifier.Text,
		IndexerDeclarationSyntax                    => "this[]",
		OperatorDeclarationSyntax @operator         => "operator " + @operator.OperatorToken.Text,
		ConversionOperatorDeclarationSyntax convert => "operator " + convert.Type,
		BaseFieldDeclarationSyntax field            => field.Declaration.Variables.FirstOrDefault()?.Identifier.Text ?? "field",
		EnumMemberDeclarationSyntax member          => member.Identifier.Text,
		_                                           => declaration.Kind().ToString(),
	};
	
	// A span no change touches: none overlaps it, and no insertion lands inside it.
	static bool Unchanged(TextSpan span, TextChange[] sorted)
	{
		foreach(var change in sorted)
			if(change.Span.Length == 0
				? change.Span.Start > span.Start && change.Span.Start < span.End
				: change.Span.Start < span.End && span.Start < change.Span.End)
				
				return false;
		
		return true;
	}
	
	// Where a position before the changes is after them: an insertion at the position itself comes
	// before the text that was there.
	static int Map(int position, TextChange[] sorted)
	{
		var shift = 0;
		
		foreach(var change in sorted) {
			
			if(change.Span.Start > position || change.Span.Length > 0 && change.Span.End > position)
				break;
			
			shift += change.NewText!.Length - change.Span.Length;
		}
		
		return position + shift;
	}
	
	// The changes as the alike alternative that keeps a declaration's lines together. A diff of a
	// block that repeats the lines around it can be placed several ways: deleting one of two methods
	// that both open with [Fact] came out as the deletion of the first one's head and the second
	// one's [Fact], which leaves the first [Fact] where the second was, and judged so it was left
	// behind. A whole-line insertion or deletion is moved up while the line above it is its own last
	// line, never across another change: the text it makes is the same.
	static TextChange[] Slid(string text, TextChange[] sorted)
	{
		var result = sorted.ToArray();
		
		for(var i = 0; i < result.Length; i++) {
			
			var change = result[i];
			var floor  = i == 0 ? 0 : result[i - 1].Span.End;
			
			var block = change.Span.Length == 0                          ? change.NewText!
				: string.IsNullOrEmpty(change.NewText)                     ? text.Substring(change.Span.Start, change.Span.Length)
				: null
			;
			
			if(block is not { Length: > 0 } || !IsLineStart(text, change.Span.Start) || !block.EndsWith('\n'))
				continue;
			
			var start = change.Span.Start;
			
			while(start > floor) {
				
				var above = LineStart(text, start - 1);
				var last  = LineStart(block, block.Length - 1);
				
				if(above < floor || !text.AsSpan(above, start - above).SequenceEqual(block.AsSpan(last)))
					break;
				
				block = text[above..start] + block[..last];
				start = above;
			}
			
			if(start != change.Span.Start)
				result[i] = change.Span.Length == 0
					? new TextChange(new TextSpan(start, 0), block)
					: new TextChange(new TextSpan(start, block.Length), "");
		}
		
		return result;
	}
	
	static int LineStart(string text, int position) => position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
	
	static bool IsLineStart(string text, int position) => position == 0 || text[position - 1] == '\n';
}
