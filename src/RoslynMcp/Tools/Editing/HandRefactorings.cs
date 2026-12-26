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
///     wrong note costs more than a missed one.
/// </summary>
internal static class HandRefactorings
{
	/// <param name="Private">Whether nothing outside the declaring type can name the declaration, so that a rename inside the file may be complete.</param>
	internal readonly record struct Rename(string Kind, string From, string To, bool Private);
	
	/// <summary>The declarations whose name changed and nothing else of their signature, each in the place it had.</summary>
	public static List<Rename> RenamesIn(SyntaxTree before, string newContent)
	{
		var found = new List<Rename>();
		
		if(before.GetRoot() is not CompilationUnitSyntax was || Parse(before, newContent) is not { } now)
			return found;
		
		Compare(was.Members, now.Members, null, found);
		
		return found;
	}
	
	/// <summary>The types declared outside any type, by kind and name: what a file holds for a move.</summary>
	public static HashSet<(string Kind, string Name)> TypesOf(SyntaxTree tree)
	{
		var types = new HashSet<(string, string)>();
		
		if(tree.GetRoot() is CompilationUnitSyntax unit)
			Collect(unit.Members);
		
		return types;
		
		void Collect(SyntaxList<MemberDeclarationSyntax> members)
		{
			foreach(var member in members) {
				
				if(member is BaseNamespaceDeclarationSyntax space)
					Collect(space.Members);
				
				else if(member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && NameOf(member) is { } name)
					types.Add((KindOf(member), name));
			}
		}
	}
	
	public static CompilationUnitSyntax? Parse(SyntaxTree like, string content)
		=> CSharpSyntaxTree.ParseText(content, like.Options as CSharpParseOptions).GetRoot() as CompilationUnitSyntax;
	
	static void Compare(SyntaxList<MemberDeclarationSyntax> was, SyntaxList<MemberDeclarationSyntax> now, MemberDeclarationSyntax? container, List<Rename> found)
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
					Compare(oldSpace.Members, newSpace.Members, null, found);
				
				else if(old is TypeDeclarationSyntax oldType && changed is TypeDeclarationSyntax newType)
					Compare(oldType.Members, newType.Members, old, found);
				
				else if(old is EnumDeclarationSyntax oldEnum && changed is EnumDeclarationSyntax newEnum)
					Compare([..oldEnum.Members], [..newEnum.Members], old, found);
				
				continue;
			}
			
			// A namespace is renamed by no tool of the server. Neither side may hold the other's
			// name beside it: that is an overload added or taken away, or two members swapped.
			if(old is BaseNamespaceDeclarationSyntax || ShapeOf(old) != ShapeOf(changed)
				|| now.Any(member => NameOf(member) == from) || was.Any(member => NameOf(member) == to))
				continue;
			
			found.Add(new(KindOf(old), from, to, IsPrivate(old, container)));
		}
	}
	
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
	
	// What must be the same on both sides for the change to be a rename: the signature, and for
	// a type the names of what it declares, its constructors apart, which take the type's name.
	static string ShapeOf(MemberDeclarationSyntax member) => member switch {
		MethodDeclarationSyntax method     => $"{Flat(method.ReturnType)}{Flat(method.TypeParameterList)}{Flat(method.ParameterList)}",
		PropertyDeclarationSyntax property => Flat(property.Type),
		EventDeclarationSyntax declared    => Flat(declared.Type),
		BaseFieldDeclarationSyntax field   => Flat(field.Declaration.Type),
		DelegateDeclarationSyntax type     => $"{Flat(type.ReturnType)}{Flat(type.TypeParameterList)}{Flat(type.ParameterList)}",
		TypeDeclarationSyntax type         => $"{Flat(type.TypeParameterList)}{Flat(type.ParameterList)}:{string.Join(",", type.Members.Select(inner => inner is ConstructorDeclarationSyntax or DestructorDeclarationSyntax ? ".ctor" : NameOf(inner) ?? inner.Kind().ToString()))}",
		EnumDeclarationSyntax type         => string.Join(",", type.Members.Select(value => value.Identifier.ValueText)),
		_                                  => "",
	};
	
	static string Flat(SyntaxNode? node) => node is null ? "" : string.Concat(node.DescendantTokens().Select(token => token.Text + " "));
	
	static bool IsPrivate(MemberDeclarationSyntax member, MemberDeclarationSyntax? container)
	{
		if(member.Modifiers.Any(SyntaxKind.PrivateKeyword))
			return !member.Modifiers.Any(SyntaxKind.ProtectedKeyword);
		
		if(member.Modifiers.Any(modifier => modifier.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.FileKeyword))
			return false;
		
		// Without a modifier, a member of a class, struct or record is private; an interface's
		// and an enum's are as visible as the type, and so is a type outside a type.
		return member is not EnumMemberDeclarationSyntax && container is ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax;
	}
	
	/// <summary>The renames as the log names them: <c>renamed by hand: method Foo→Bar</c>.</summary>
	public static string? LogNote(IReadOnlyCollection<Rename> renames)
		=> renames.Count == 0 ? null : $"renamed by hand: {string.Join(", ", renames.Take(5).Select(rename => $"{rename.Kind} {rename.From}→{rename.To}{(rename.Private ? " (private)" : "")}"))}{(renames.Count > 5 ? $" and {renames.Count - 5} more" : "")}";
	
	/// <summary>
	///     What the answer says of renames other code can see: the edit changed the declaration, and
	///     the uses in other files are the half a text edit leaves. Null when every rename is of a
	///     private member, whose uses are in its own type.
	/// </summary>
	public static string? Hint(IReadOnlyCollection<Rename> renames)
	{
		Rename[] seen = [..renames.Where(rename => !rename.Private)];
		
		if(seen.Length == 0)
			return null;
		
		var which = string.Join(", ", seen.Take(3).Select(rename => $"{rename.Kind} '{rename.From}' to '{rename.To}'"));
		
		return $"The edit renamed {which}{(seen.Length > 3 ? $" and {seen.Length - 3} more" : "")} as text: uses in files the edit did not touch still have the old name. roslyn_preview_rename renames a symbol with every use of it, in one preview and one apply.";
	}
}
