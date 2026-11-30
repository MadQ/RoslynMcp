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
		
		foreach(var split in splits) {
			
			if(split.Fault is not (Fault.Taken or Fault.Orphaned) || moves.Any(move => move.Split.BlockStart == split.BlockStart))
				continue;
			
			var lineStart = LineStart(original, split.BlockStart);
			
			for(var i = 0; i < adjusted.Length; i++) {
				
				var change = adjusted[i];
				
				if(!movable[order[i]] || change.Span.Length != 0 || change.Span.Start <= lineStart || change.Span.Start > split.Head
					|| !IsLineStart(original, change.Span.Start) || !change.NewText!.EndsWith('\n'))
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
				
				foreach(var (_, split, from) in moves)
					notes.Add($"The insertion at line {LineOf(original, from)} was moved up to line {LineOf(original, LineStart(original, split.BlockStart))}, above the doc comment and attributes of '{split.Member}', which it would have separated from '{split.Member}'.");
				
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
		var original = before.GetText();
		var changed  = original.WithChanges(sorted).ToString();
		var after    = CSharpSyntaxTree.ParseText(changed, (CSharpParseOptions) before.Options, before.FilePath);
		var newRoot  = after.GetRoot();
		var splits   = new List<Split>();
		
		var keysBefore = Declarations(before.GetRoot()).Select(Key).ToHashSet(StringComparer.Ordinal);
		var keysAfter  = Declarations(newRoot).Select(Key).ToHashSet(StringComparer.Ordinal);
		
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
					
					else if(Key(owner) != key)
						split = new(Fault.Taken, attribute, line, NameOf(declaration), NameOf(owner), blockStart, head);
				}
				
				// Removed or renamed: what has it now may be the declaration that took its place, but
				// not one that was there before, and not nothing.
				else if(owner is null)
					split = new(Fault.LeftWithNothing, attribute, line, NameOf(declaration), null, blockStart, head);
				
				else if(keysBefore.Contains(Key(owner)))
					split = new(Fault.LeftBehind, attribute, line, NameOf(declaration), NameOf(owner), blockStart, head);
				
				if(split is not null) {
					
					splits.Add(split);
					
					// One per declaration: its comment and its attributes went the same way.
					break;
				}
			}
		}
		
		return splits;
	}

	// What a declaration is, as far as a doc comment cares: its kind, the types it is in, its name,
	// and for what can be overloaded its parameter types.
	static string Key(MemberDeclarationSyntax declaration)
	{
		var parameters = declaration switch {
			
			BaseMethodDeclarationSyntax method  => method.ParameterList.Parameters,
			IndexerDeclarationSyntax indexer    => indexer.ParameterList.Parameters,
			DelegateDeclarationSyntax @delegate => @delegate.ParameterList.Parameters,
			_                                   => default,
		};
		
		var key = $"{declaration.Kind()} {NameOf(declaration)}({string.Join(",", parameters.Select(parameter => parameter.Type?.ToString()))})";
		
		return declaration.Parent is MemberDeclarationSyntax container and not BaseNamespaceDeclarationSyntax
			? Key(container) + "." + key
			: key;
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
	
	static MemberDeclarationSyntax? DocOwner(SyntaxNode root, int position)
	{
		var trivia = root.FindTrivia(position);
		
		if(trivia.SpanStart != position || !(trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)))
			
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
	
	static int LineStart(string text, int position) => position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
	
	static bool IsLineStart(string text, int position) => position == 0 || text[position - 1] == '\n';
	
	static int LineOf(string text, int position)
	{
		var line = 1;
		
		for(var i = 0; i < position && i < text.Length; i++)
			if(text[i] == '\n')
				line++;
		
		return line;
	}
}
