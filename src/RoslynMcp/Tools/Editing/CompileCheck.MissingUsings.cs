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
	/// </summary>
	sealed class MissingUsings(Compilation compilation)
	{
		readonly Dictionary<(string Name, int Arity, bool Attribute), string?> known = [];
		
		// Walked once, for the first name that is looked for.
		INamespaceSymbol[]? namespaces;
		
		/// <summary>The name an error is for and the namespace its type is in, or null when the error is of another kind or no one type fits.</summary>
		public (string Name, string Namespace)? For(Diagnostic error, CancellationToken cancellationToken)
		{
			if(error.Id is not ("CS0246" or "CS0103") || error.Location.SourceTree is not { } tree)
				
				return null;
			
			if(tree.GetRoot(cancellationToken).FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true) is not SimpleNameSyntax name)
				
				return null;
			
			// A name in an expression is a type only where a member is taken of it (Regex.IsMatch):
			// anywhere else it is as likely a variable that is not there.
			if(error.Id == "CS0103" && !(name.Parent is MemberAccessExpressionSyntax access && access.Expression == name))
				
				return null;
			
			// One using directive does not reach into another, and there the name is mostly a namespace.
			if(name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null)
				
				return null;
			
			var key = (Name: name.Identifier.ValueText, Arity: name is GenericNameSyntax generic ? generic.Arity : 0, Attribute: name.Parent is AttributeSyntax);
			
			if(!known.TryGetValue(key, out var found))
				known[key] = found = NamespaceOf(key.Name, key.Arity, key.Attribute, cancellationToken);
			
			return found is null ? null : (key.Name, found);
		}
		
		string? NamespaceOf(string name, int arity, bool attribute, CancellationToken cancellationToken)
		{
			string[] names = attribute ? [name, name + "Attribute"] : [name];
			
			INamedTypeSymbol? only = null;
			
			foreach(var space in namespaces ??= [..Within(compilation.GlobalNamespace)]) {
				
				cancellationToken.ThrowIfCancellationRequested();
				
				foreach(var type in names.SelectMany(one => space.GetTypeMembers(one, arity))) {
					
					if(type.IsFileLocal || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly) || attribute && !IsAttribute(type))
						continue;
					
					if(only is not null)
						
						return null;
					
					only = type;
				}
			}
			
			return only?.ContainingNamespace.ToDisplayString();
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
