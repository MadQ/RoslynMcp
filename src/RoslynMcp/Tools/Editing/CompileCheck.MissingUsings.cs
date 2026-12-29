using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Tools;

internal sealed partial class CompileCheck
{
	/// <summary>
	///     The using directive an unknown name lacks (#688): the namespace of the one type of that
	///     name a project can use. A batch refused for <c>Regex</c> needs one line, and the refusal
	///     said only that the name was not found. Where several types have the name (<c>Timer</c>)
	///     nothing is said: which one is meant is not in the code, and a wrong directive compiles
	///     as readily as the right one.
	///     <para>
	///         Nor is anything said for a name the batch itself took away (#691): a type that
	///         <paramref name="before"/>, the project as it was, could use under that name and the
	///         project as the batch leaves it cannot. A batch that renames the project's own
	///         <c>Options</c> leaves the files it did not touch with an unknown name, and a
	///         package's <c>Options</c> is then the one type of the name: its directive would bind
	///         those files to a type they never meant.
	///     </para>
	/// </summary>
	sealed class MissingUsings(Compilation compilation, Compilation? before)
	{
		readonly Dictionary<(string Name, int Arity, bool Attribute), INamedTypeSymbol?> known = [];
		
		// Walked once, for the first name that is looked for.
		INamespaceSymbol[]? namespaces;
		INamespaceSymbol[]? namespacesBefore;
		
		/// <summary>The name an error is for and the namespace its type is in, or null when the error is of another kind or no one type fits.</summary>
		public (string Name, string Namespace)? For(Diagnostic error, CancellationToken cancellationToken)
		{
			if(error.Id is not ("CS0246" or "CS0103") || error.Location.SourceTree is not { } tree)
				
				return null;
			
			if(tree.GetRoot(cancellationToken).FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true) is not SimpleNameSyntax name)
				
				return null;
			
			// A name in an expression is a type only where a member is taken of it (Regex.IsMatch):
			// anywhere else it is as likely a variable that is not there.
			var access = name.Parent is MemberAccessExpressionSyntax taken && taken.Expression == name ? taken : null;
			
			if(error.Id == "CS0103" && access is null)
				
				return null;
			
			// One using directive does not reach into another, and there the name is mostly a namespace.
			// Behind an alias (global::Name) no directive is asked.
			if(name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null || name.Parent is AliasQualifiedNameSyntax)
				
				return null;
			
			var key = (Name: name.Identifier.ValueText, Arity: name is GenericNameSyntax generic ? generic.Arity : 0, Attribute: name.Parent is AttributeSyntax);
			
			if(!known.TryGetValue(key, out var found))
				known[key] = found = TypeOf(key.Name, key.Arity, key.Attribute, cancellationToken);
			
			if(found is null)
				
				return null;
			
			// The name before a dot is a namespace as often as a type (#691: Json.JsonSerializer): the
			// type's directive is the missing one only where the type has what follows the dot.
			var follows = access?.Name.Identifier.ValueText
				?? (name.Parent is QualifiedNameSyntax qualified && qualified.Left == name ? qualified.Right.Identifier.ValueText : null);
			
			if(follows is not null && !Has(found, follows))
				
				return null;
			
			return (key.Name, found.ContainingNamespace.ToDisplayString());
		}
		
		// A member or a nested type of the name, the type's own or one it inherits. Not found, and so
	// without a directive: an extension member, and a member of an interface's base interface.
		static bool Has(INamedTypeSymbol type, string member)
		{
			for(var at = type; at is not null; at = at.BaseType)
				if(!at.GetMembers(member).IsEmpty)
					
					return true;
			
			return false;
		}
		
		INamedTypeSymbol? TypeOf(string name, int arity, bool attribute, CancellationToken cancellationToken)
		{
			string[] names = attribute ? [name, name + "Attribute"] : [name];
			
			IEnumerable<INamedTypeSymbol> Fitting(Compilation within, INamespaceSymbol[] spaces)
			{
				foreach(var space in spaces) {
					
					cancellationToken.ThrowIfCancellationRequested();
					
					foreach(var type in names.SelectMany(one => space.GetTypeMembers(one, arity)))
						if(!type.IsFileLocal && within.IsSymbolAccessibleWithin(type, within.Assembly) && (!attribute || IsAttribute(type)))
							yield return type;
				}
			}
			
			INamedTypeSymbol? only = null;
			
			foreach(var type in Fitting(compilation, namespaces ??= [..Within(compilation.GlobalNamespace)])) {
				
				if(only is not null)
					
					return null;
				
				only = type;
			}
			
			if(only is null || before is null)
				
				return only;
			
			// With the global namespace here: a type there needed no directive, and is as gone.
			var place = only.ContainingNamespace.ToDisplayString();
			
			// Taken away is: the one type left was there before, and another of the name beside
			// it, which the code meant. A type the batch moved to another namespace is new where
			// it is now, and its directive is the line the other files lack.
			var wasThere  = false;
			var elsewhere = false;
			
			foreach(var type in Fitting(before, namespacesBefore ??= [before.GlobalNamespace, ..Within(before.GlobalNamespace)]))
				if(!type.ContainingNamespace.IsGlobalNamespace && type.ContainingNamespace.ToDisplayString() == place)
					wasThere = true;
				else
					elsewhere = true;
			
			return wasThere && elsewhere ? null : only;
		}
		
		static bool IsAttribute(INamedTypeSymbol type)
		{
			for(var above = type.BaseType; above is not null; above = above.BaseType)
				if(above is { Name: "Attribute", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
					
					return true;
			
			return false;
		}
		
		// Without the global namespace itself: its types need no directive.
		static IEnumerable<INamespaceSymbol> Within(INamespaceSymbol above)
		{
			foreach(var space in above.GetNamespaceMembers()) {
				
				yield return space;
				
				foreach(var below in Within(space))
					yield return below;
			}
		}
	}
}
