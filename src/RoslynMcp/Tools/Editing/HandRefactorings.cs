using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Tools;

/// <summary>
///     What a text edit did that a refactoring of the server does (#442): a declaration renamed, a
///     type moved to a new file. A month of logs had 3,911 edits and one listing of refactorings,
///     and no way to say how many of the edits were such a change made by hand, since an edit's
///     text is not logged. Read off the syntax trees before and after, with no compilation, and
///     conservative: a change that is more than the rename or the move is not reported, since a
///     wrong note costs more than a missed one. Asked after the write, so nothing here may fail
///     the call: whatever goes wrong is no finding.
/// </summary>
internal static class HandRefactorings
{
	/// <param name="Private">Whether no other file can name the declaration, so that a rename inside the file is complete.</param>
	internal readonly record struct Rename(string Kind, string From, string To, bool Private);
	
	/// <summary>The declarations whose name changed and nothing else of them, each in the place it had.</summary>
	public static List<Rename> RenamesIn(SyntaxTree before, string newContent)
	{
		try {
			return RenamesIn(before, Parse(before, newContent));
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			return [];
		}
	}
	
	public static List<Rename> RenamesIn(SyntaxTree before, CompilationUnitSyntax? now)
	{
		var found = new List<Rename>();
		
		if(before.GetRoot() is CompilationUnitSyntax was && now is not null)
			Compare(was.Members, now.Members, null, false, found);
		
		return found;
	}
	
	/// <summary>The types declared outside any type, by kind and name with the namespace: what a file holds for a move.</summary>
	public static HashSet<(string Kind, string Name)> TypesOf(CompilationUnitSyntax? unit)
	{
		var types = new HashSet<(string, string)>();
		
		if(unit is not null)
			Collect(unit.Members, "");
		
		return types;
		
		void Collect(SyntaxList<MemberDeclarationSyntax> members, string within)
		{
			foreach(var member in members) {
				
				if(member is BaseNamespaceDeclarationSyntax space)
					Collect(space.Members, $"{within}{space.Name}.");
				
				else if(member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && NameOf(member) is { } name)
					types.Add((KindOf(member), within + name));
			}
			
			// A file-scoped namespace holds the types that follow it, which the tree lists as its own.
		}
	}
	
	public static CompilationUnitSyntax? Parse(SyntaxTree? like, string content)
		=> CSharpSyntaxTree.ParseText(content, like?.Options as CSharpParseOptions).GetRoot() as CompilationUnitSyntax;
	
	// hidden: the container, or one around it, is private or file-local, so nothing in it is seen
	// from another file whatever its own modifiers say.
	static void Compare(SyntaxList<MemberDeclarationSyntax> was, SyntaxList<MemberDeclarationSyntax> now, MemberDeclarationSyntax? container, bool hidden, List<Rename> found)
	{
		// A member added or removed moves the places, and by place is how the two sides are paired.
		if(was.Count != now.Count)
			return;
		
		for(var i = 0; i < was.Count; i++) {
			
			var (old, changed) = (was[i], now[i]);
			
			if(old.RawKind != changed.RawKind || NameOf(old) is not { } from || NameOf(changed) is not { } to)
				continue;
			
			if(from == to) {
				
				if(old is BaseNamespaceDeclarationSyntax oldSpace && changed is BaseNamespaceDeclarationSyntax newSpace)
					Compare(oldSpace.Members, newSpace.Members, null, false, found);
				
				else if(old is TypeDeclarationSyntax oldType && changed is TypeDeclarationSyntax newType)
					Compare(oldType.Members, newType.Members, old, hidden || IsPrivate(old, container), found);
				
				else if(old is EnumDeclarationSyntax oldEnum && changed is EnumDeclarationSyntax newEnum)
					Compare([..oldEnum.Members], [..newEnum.Members], old, hidden || IsPrivate(old, container), found);
				
				continue;
			}
			
			// A namespace is renamed by no tool of the server. Neither side may hold the other's
			// name beside it: that is an overload added or taken away, or two members swapped.
			if(old is BaseNamespaceDeclarationSyntax || !SameButName(old, changed, from, to)
				|| now.Any(member => NameOf(member) == from) || was.Any(member => NameOf(member) == to))
				continue;
			
			found.Add(new(KindOf(old), from, to, hidden || IsPrivate(old, container)));
		}
	}
	
	// A rename and nothing else: the declaration's tokens are the same on both sides once the old
	// name is read as the new one, which also covers a type's constructors and a method that calls
	// itself. A member replaced by another of the same signature is no rename, and was taken for
	// one while only the signature was compared.
	static bool SameButName(MemberDeclarationSyntax old, MemberDeclarationSyntax changed, string from, string to)
		=> old.DescendantTokens().Select(token => token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == from ? to : token.Text)
			.SequenceEqual(changed.DescendantTokens().Select(token => token.IsKind(SyntaxKind.IdentifierToken) ? token.ValueText : token.Text), StringComparer.Ordinal);
	
	static string? NameOf(MemberDeclarationSyntax member) => member switch {
		BaseNamespaceDeclarationSyntax space                               => space.Name.ToString(),
		BaseTypeDeclarationSyntax type                                     => type.Identifier.ValueText,
		DelegateDeclarationSyntax type                                     => type.Identifier.ValueText,
		EnumMemberDeclarationSyntax value                                  => value.Identifier.ValueText,
		MethodDeclarationSyntax { ExplicitInterfaceSpecifier: null } method => method.Identifier.ValueText,
		PropertyDeclarationSyntax { ExplicitInterfaceSpecifier: null } property => property.Identifier.ValueText,
		EventDeclarationSyntax { ExplicitInterfaceSpecifier: null } declared => declared.Identifier.ValueText,
		BaseFieldDeclarationSyntax { Declaration.Variables: [var one] }     => one.Identifier.ValueText,
		_                                                                  => null,
	};
	
	static string KindOf(MemberDeclarationSyntax member) => member switch {
		ClassDeclarationSyntax       => "class",
		StructDeclarationSyntax      => "struct",
		InterfaceDeclarationSyntax   => "interface",
		RecordDeclarationSyntax      => "record",
		EnumDeclarationSyntax        => "enum",
		DelegateDeclarationSyntax    => "delegate",
		EnumMemberDeclarationSyntax  => "enum member",
		MethodDeclarationSyntax      => "method",
		PropertyDeclarationSyntax    => "property",
		EventDeclarationSyntax       => "event",
		EventFieldDeclarationSyntax  => "event",
		FieldDeclarationSyntax       => "field",
		_                            => "declaration",
	};
	
	// Whether no other file can name the declaration. A file-local type is seen in its file
	// alone. A private member is seen in its type, which is one file unless the type is partial.
	static bool IsPrivate(MemberDeclarationSyntax member, MemberDeclarationSyntax? container)
	{
		if(member.Modifiers.Any(SyntaxKind.FileKeyword))
			return true;
		
		if(container is not null && container.Modifiers.Any(SyntaxKind.PartialKeyword))
			return false;
		
		if(member.Modifiers.Any(SyntaxKind.PrivateKeyword))
			return !member.Modifiers.Any(SyntaxKind.ProtectedKeyword);
		
		if(member.Modifiers.Any(modifier => modifier.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword))
			return false;
		
		// Without a modifier, a member of a class, struct or record is private; an interface's
		// and an enum's are as visible as the type, and so is a type outside a type.
		return member is not EnumMemberDeclarationSyntax && container is ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax;
	}
	
	/// <summary>The renames as the log names them: <c>renamed by hand: method Foo→Bar</c>.</summary>
	public static string? LogNote(IReadOnlyCollection<Rename> renames)
		=> renames.Count == 0 ? null : $"renamed by hand: {string.Join(", ", renames.Take(5).Select(rename => $"{rename.Kind} {rename.From}→{rename.To}{(rename.Private ? " (private)" : "")}"))}{(renames.Count > 5 ? $" and {renames.Count - 5} more" : "")}";
	
	/// <summary>
	///     What the answer says of renames another file can see: the edit changed the declaration,
	///     and the uses in other files are the half a text edit leaves. Null when no other file can
	///     name any of them.
	/// </summary>
	public static string? Hint(IReadOnlyCollection<Rename> renames)
	{
		Rename[] seen = [..renames.Where(rename => !rename.Private)];
		
		if(seen.Length == 0)
			return null;
		
		var which = string.Join(", ", seen.Take(3).Select(rename => $"{rename.Kind} '{rename.From}' to '{rename.To}'"));
		
		return $"The edit renamed {which}{(seen.Length > 3 ? $" and {seen.Length - 3} more" : "")} as text: a use in a file the edit did not touch still has the old name. roslyn_preview_rename renames a symbol with every use of it, in one preview and one apply.";
	}
}
