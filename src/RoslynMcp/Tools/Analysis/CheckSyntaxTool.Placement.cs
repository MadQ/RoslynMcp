using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Tools;

internal sealed partial class CheckSyntaxTool
{
	/// <summary>
	///     A snippet checked as if it were pasted into a file (#625). The snippet goes into a copy of the
	///     file's tree in the project's compilation, so the file's usings, aliases, namespace, nullable
	///     context and type (its type parameters, its private members, those of its other parts) all
	///     apply: the snippet was added as a file of its own before, which saw only global usings.
	///     Members go before the closing brace of the file's type, types and a snippet without a type
	///     at the end of the file's namespace, and a snippet with using directives, a namespace or
	///     top-level statements is the file's whole new content. What the snippet declares takes the
	///     place of what the file's type or namespace already declares of the same kind and name (a
	///     method: the same parameter types), since the commonest snippet is a member about to be
	///     replaced, and a copy beside the original was a CS0111 and every call to it ambiguous.
	/// </summary>
	private static class Placement
	{
		/// <summary>
		///     The snippet's place in the compilation it is checked in, what it was placed in, what it
		///     replaced, and what it would have replaced but for a part below it in the same file.
		/// </summary>
		internal sealed record Placed(Compilation Compilation, SyntaxTree Tree, TextSpan Snippet, string Where, string[] Replaced, string[] Kept);
		
		/// <summary>
		///     Places <paramref name="code"/> in <paramref name="file"/>. Null when the file has several
		///     types and <paramref name="containingType"/> picks none of them: <paramref name="candidates"/>
		///     are the types to choose from, and <paramref name="unmatched"/> says whether a name was given.
		/// </summary>
		public static Placed? Place(Compilation compilation, SyntaxTree file, string code, bool wrapInClass, string? containingType,
			out TypeDeclarationSyntax[] candidates, out bool unmatched, CancellationToken cancellationToken)
		{
			candidates = [];
			unmatched  = false;
			
			var root = (CompilationUnitSyntax) file.GetRoot(cancellationToken);
			var text = file.GetText(cancellationToken);
			
			if(!wrapInClass && IsWholeFile(code, file.Options)) {
				
				var whole = file.WithChangedText(text.Replace(new TextSpan(0, text.Length), code));
				
				return new(compilation.ReplaceSyntaxTree(file, whole), whole, new TextSpan(0, code.Length), "the whole file", [], []);
			}
			
			// Where it goes: (position, length replaced, text before the snippet, text after it). The
			// text after it begins with a line break, which is what finds the snippet again after the
			// replaced declarations are taken out (Replace).
			int    position;
			var    removed = 0;
			string prefix;
			string suffix;
			string where;
			var    replaces = true;
			
			var types = Types(root);
			
			if(wrapInClass && Choose(types, containingType, out candidates, out unmatched) is { } type) {
				
				where = $"{Kind(type)} {Display(type)}";
				
				// A type without a body ('record R(int X);') gets one in place of its semicolon.
				if(type.OpenBraceToken.IsKind(SyntaxKind.None) || type.OpenBraceToken.IsMissing) {
					
					position = type.SemicolonToken.SpanStart;
					removed  = type.SemicolonToken.Span.Length;
					prefix   = "\n{\n";
					suffix   = "\n}";
				}
				else {
					
					position = type.CloseBraceToken.SpanStart;
					prefix   = "\n";
					suffix   = "\n";
				}
			}
			else {
				
				// Several types and none named, or a name that matches none: the caller chooses.
				if(wrapInClass && (types.Length > 0 || unmatched))
					
					return null;
				
				// No type to put members in, or a snippet of types: the end of the file's namespace.
				var ns = types.FirstOrDefault()?.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()
					?? root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<BaseNamespaceDeclarationSyntax>().LastOrDefault()
				;
				
				position = ns is NamespaceDeclarationSyntax block ? block.CloseBraceToken.SpanStart : root.EndOfFileToken.FullSpan.Start;
				where    = ns is null ? "the end of the file" : $"the end of namespace {ns.Name}";
				
				if(wrapInClass) {
					
					// Members with no type of the file to go in: the wrapper class, in the file's namespace.
					where    = $"a class of its own at {where}";
					prefix   = "\nclass __CheckSyntax__ {\n";
					suffix   = "\n}\n";
					replaces = false;
				}
				else {
					
					prefix = "\n";
					suffix = "\n";
				}
			}
			
			var start  = position + prefix.Length;
			var placed = file.WithChangedText(text.WithChanges(new TextChange(new TextSpan(position, removed), prefix + code + suffix)));
			var first  = new Placed(compilation.ReplaceSyntaxTree(file, placed), placed, new TextSpan(start, code.Length), where, [], []);
			
			// A snippet that does not parse declares nothing to replace, and could have taken the
			// file's closing braces for its own.
			return replaces && !placed.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error && first.Snippet.IntersectsWith(d.Location.SourceSpan))
				? TryReplace(first, cancellationToken)
				: first
			;
		}
		
		// The snippet placed as it is, where taking out what it replaces fails on a shape of the file
		// nobody foresaw: a check that reports a CS0111 too many is worth more than none.
		static Placed TryReplace(Placed placed, CancellationToken cancellationToken)
		{
			try {
				
				return Replace(placed, cancellationToken);
			}
			catch(Exception ex) when(ex is InvalidOperationException or ArgumentException) {
				
				return placed;
			}
		}
		
		/// <summary>
		///     Takes out of the compilation what the snippet's own declarations stand in place of: a
		///     declaration of the snippet's container with the snippet's name and kind, outside the
		///     snippet, wherever its parts are.
		/// </summary>
		static Placed Replace(Placed placed, CancellationToken cancellationToken)
		{
			var model   = placed.Compilation.GetSemanticModel(placed.Tree);
			var root    = placed.Tree.GetRoot(cancellationToken);
			var snippet = placed.Snippet;
			var gone    = new Dictionary<SyntaxTree, HashSet<SyntaxNode>>();
			var names   = new List<string>();
			var kept    = new List<string>();
			
			foreach(var node in root.DescendantNodes(snippet)) {
				
				// The snippet's own declarations, and the members of a partial type it declares: that
				// type is one with the file's, so it replaces nothing itself, and its members are what
				// stand in place of the type's.
				if(!snippet.Contains(node.Span) || node is not MemberDeclarationSyntax member || !StandsInPlace(member, snippet))
					
					continue;
				
				foreach(var declared in Declared(model, member, cancellationToken))
				foreach(var other in Clashing(declared, member)) {
					
					// The snippet's own declaration stays.
					var parts = other.DeclaringSyntaxReferences.RemoveAll(part => part.SyntaxTree == placed.Tree && snippet.Contains(part.Span));
					var name  = other.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
					
					if(parts.IsEmpty)
						
						continue;
					
					// Only a declaration is taken out, never what holds one: a primary constructor is
					// declared by its whole type, and a positional property by a parameter.
					var syntax = parts.Select(part => (part.SyntaxTree, Node: Removable(part.GetSyntax(cancellationToken), other))).ToArray();
					
					if(Array.Exists(syntax, entry => entry.Node is null))
						
						continue;
					
					// A part in this file below the snippet, whose removal would move the snippet's end,
					// is left as it is, and the rest with it; the answer says so. One around the snippet
					// cannot be taken out without it.
					if(parts.Any(part => part.SyntaxTree == placed.Tree && part.Span.End > snippet.Start)) {
						
						if(parts.Any(part => part.SyntaxTree == placed.Tree && part.Span.Start >= snippet.End))
							kept.Add(name);
						
						continue;
					}
					
					foreach(var (from, removable) in syntax) {
						
						if(!gone.TryGetValue(from, out var nodes))
							gone[from] = nodes = [];
						
						nodes.Add(removable!);
					}
					
					names.Add(name);
				}
			}
			
			if(gone.Count == 0)
				
				return placed with { Kept = [..kept.Distinct()] };
			
			var compilation = placed.Compilation;
			var tree        = placed.Tree;
			
			foreach(var (from, nodes) in gone) {
				
				var rest = from.GetRoot(cancellationToken).RemoveNodes(nodes, SyntaxRemoveOptions.KeepDirectives)!;
				var next = from.WithRootAndOptions(rest, from.Options);
				
				compilation = compilation.ReplaceSyntaxTree(from, next);
				
				if(from == placed.Tree)
					tree = next;
			}
			
			// Everything taken out of the snippet's own file lay before it, so the text after it is
			// as long as it was.
			var text  = tree.GetText(cancellationToken);
			var end   = text.Length - (placed.Tree.GetText(cancellationToken).Length - snippet.End);
			var moved = new TextSpan(end - snippet.Length, snippet.Length);
			
			if(moved.Start < 0 || text.ToString(moved) != placed.Tree.GetText(cancellationToken).ToString(snippet))
				
				return placed with { Kept = [..kept.Distinct()] };
			
			return placed with { Compilation = compilation, Tree = tree, Snippet = moved, Replaced = [..names.Distinct()], Kept = [..kept.Distinct()] };
		}
		
		/// <summary>
		///     Whether a declaration of the snippet stands in place of the file's: one at the snippet's
		///     top, or a member of a partial type of the snippet that does, which is one type with the
		///     file's.
		/// </summary>
		static bool StandsInPlace(SyntaxNode node, TextSpan snippet)
			=> node.Parent is { } parent
				&& (!snippet.Contains(parent.Span)
					|| parent is TypeDeclarationSyntax type && type.Modifiers.Any(SyntaxKind.PartialKeyword) && StandsInPlace(type, snippet))
		;
		
		/// <summary>The symbols a member declaration of the snippet declares: one per variable of a field.</summary>
		static IEnumerable<ISymbol> Declared(SemanticModel model, MemberDeclarationSyntax member, CancellationToken cancellationToken)
		{
			if(member is BaseFieldDeclarationSyntax field) {
				
				foreach(var variable in field.Declaration.Variables)
					if(model.GetDeclaredSymbol(variable, cancellationToken) is { } symbol)
						yield return symbol;
			}
			else if(model.GetDeclaredSymbol(member, cancellationToken) is { } symbol)
				
				yield return symbol;
		}
		
		/// <summary>
		///     The declarations of the snippet symbol's container that it stands in place of: of a method,
		///     the method of its name and parameter types; of an indexer, the indexer of its parameter
		///     types; of anything else, every other member of its name that is no method, and of a type,
		///     the type of its name and arity. A partial declaration the snippet completes is the same
		///     symbol, and no other.
		/// </summary>
		static IEnumerable<ISymbol> Clashing(ISymbol declared, MemberDeclarationSyntax declaration)
		{
			// Two declarations of one type name that are not both partial are one symbol to the
			// compiler, with CS0101 on the second: the other declarations of the snippet's own symbol
			// are then what it replaces.
			if(declared is INamedTypeSymbol && declaration is BaseTypeDeclarationSyntax typeDeclaration && !typeDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword))
				
				yield return declared;
			

			IEnumerable<ISymbol> named = declared switch {
				INamedTypeSymbol { ContainingType: { } outer } type => outer.GetTypeMembers(type.Name, type.Arity),
				INamedTypeSymbol type                                => type.ContainingNamespace.GetTypeMembers(type.Name, type.Arity),
				_                                                     => declared.ContainingType?.GetMembers(declared.Name) ?? [],
			};
			
			foreach(var other in named) {
				
				if(SymbolEqualityComparer.Default.Equals(other, declared) || other.IsImplicitlyDeclared || other.DeclaringSyntaxReferences.IsEmpty)
					
					continue;
				
				var clash = (declared, other) switch {
					(IMethodSymbol mine, IMethodSymbol theirs)                                         => SameSignature(mine, theirs),
					(IPropertySymbol { IsIndexer: true } mine, IPropertySymbol { IsIndexer: true } theirs) => SameParameters(mine.Parameters, theirs.Parameters),
					(IMethodSymbol, _) or (_, IMethodSymbol)                                           => false,
					_                                                                                  => true,
				};
				
				if(!clash)
					
					continue;
				
				// A partial member's two parts are two symbols, and the type's members list the
				// definition: a snippet that implements one replaces the implementation, never the
				// definition it is to be paired with. The definition is paired with the implementation
				// declared first, which is the snippet's where its place comes before the existing one;
				// that one is then a member of its own, listed beside the definition.
				if(IsPartialImplementation(declared, declaration)) {
					
					if(other is IMethodSymbol { IsPartialDefinition: false } or IPropertySymbol { IsPartialDefinition: false })
						yield return other;
					else if(PartialImplementationOf(other) is { } implementation && !SymbolEqualityComparer.Default.Equals(implementation, declared))
						yield return implementation;
				}
				else
					
					yield return other;
			}
		}
		
		// The part with the body: declared 'partial', and not the definition (paired with one or not).
		static bool IsPartialImplementation(ISymbol symbol, MemberDeclarationSyntax declaration)
			=> declaration.Modifiers.Any(SyntaxKind.PartialKeyword)
				&& symbol is IMethodSymbol { IsPartialDefinition: false } or IPropertySymbol { IsPartialDefinition: false }
		;
		
		static ISymbol? PartialImplementationOf(ISymbol symbol)
			=> symbol switch {
				IMethodSymbol   { PartialImplementationPart: { } part } => part,
				IPropertySymbol { PartialImplementationPart: { } part } => part,
				_                                                       => null,
			}
		;
		
		static bool SameSignature(IMethodSymbol mine, IMethodSymbol theirs)
			=> mine.MethodKind == theirs.MethodKind
				&& mine.Arity == theirs.Arity
				&& SameParameters(mine.Parameters, theirs.Parameters)
				&& (mine.MethodKind != MethodKind.Conversion || SameType(mine.ReturnType, theirs.ReturnType))
		;
		
		static bool SameParameters(System.Collections.Immutable.ImmutableArray<IParameterSymbol> mine, System.Collections.Immutable.ImmutableArray<IParameterSymbol> theirs)
		{
			if(mine.Length != theirs.Length)
				
				return false;
			
			for(var i = 0; i < mine.Length; i++)
				
				// 'ref' and 'out' are one signature to the compiler, and either differs from neither.
				if(!SameType(mine[i].Type, theirs[i].Type) || (mine[i].RefKind == RefKind.None) != (theirs[i].RefKind == RefKind.None))
					
					return false;
			
			return true;
		}
		
		// Two declarations of a method are the same by their types' shapes: a method's own type parameter
		// is the same in both by its position, not its name, also inside another type (IEnumerable<T>, T[]),
		// where the two T are different symbols to the compiler.
		static bool SameType(ITypeSymbol mine, ITypeSymbol theirs)
			=> (mine, theirs) switch {
				(ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } a, ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } b)
					=> a.Ordinal == b.Ordinal,
				(IArrayTypeSymbol a, IArrayTypeSymbol b)
					=> a.Rank == b.Rank && SameType(a.ElementType, b.ElementType),
				(IPointerTypeSymbol a, IPointerTypeSymbol b)
					=> SameType(a.PointedAtType, b.PointedAtType),
				(INamedTypeSymbol { IsGenericType: true } a, INamedTypeSymbol { IsGenericType: true } b)
					=> SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition)
						&& a.TypeArguments.Length == b.TypeArguments.Length
						&& a.TypeArguments.Zip(b.TypeArguments).All(pair => SameType(pair.First, pair.Second))
						&& (a.ContainingType is null || b.ContainingType is null || SameType(a.ContainingType, b.ContainingType)),
				// 'dynamic' is 'object' in a signature: the two declare the same method.
		_ when mine is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic }
			&& theirs is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic }
			=> true,
		_ => SymbolEqualityComparer.Default.Equals(mine, theirs),
			}
		;
		
		/// <summary>
		///     The node to take out for a declaration of <paramref name="symbol"/>: a field's whole statement
		///     when it declares only this variable, a member's declaration, a type's only for a type. Null for
		///     a declaration that is part of something else (a primary constructor's type, a positional
		///     property's parameter), which is not taken out.
		/// </summary>
		static SyntaxNode? Removable(SyntaxNode declaration, ISymbol symbol)
			=> declaration switch {
				VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: BaseFieldDeclarationSyntax statement } } => statement,
				VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax } }                              => declaration,
				BaseTypeDeclarationSyntax or DelegateDeclarationSyntax                                                                               => symbol is INamedTypeSymbol ? declaration : null,
				MemberDeclarationSyntax                                                                                                              => declaration,
				_                                                                                                                                    => null,
			}
		;
		
		/// <summary>
		///     A snippet that is a file of its own: using directives, an assembly attribute, a namespace or
		///     top-level statements cannot be pasted into the middle of a file, and say the snippet is the
		///     whole of it.
		/// </summary>
		static bool IsWholeFile(string code, ParseOptions options)
			=> CSharpSyntaxTree.ParseText(code, (CSharpParseOptions) options).GetRoot() is CompilationUnitSyntax unit
				&& (unit.Usings.Count > 0 || unit.Externs.Count > 0 || unit.AttributeLists.Count > 0
					|| unit.Members.Any(member => member is BaseNamespaceDeclarationSyntax or GlobalStatementSyntax))
		;
		
		/// <summary>The types of a file that can hold members: classes, structs, interfaces and records, nested ones too.</summary>
		public static TypeDeclarationSyntax[] Types(CompilationUnitSyntax root)
			=> [..root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<TypeDeclarationSyntax>()];
		
		/// <summary>
		///     The type the snippet goes in: the one <paramref name="containingType"/> names (its name, the
		///     names of the types around it, or with its namespace too), else the file's one type at file
		///     or namespace level. Null with the candidates when that is not one.
		/// </summary>
		static TypeDeclarationSyntax? Choose(TypeDeclarationSyntax[] types, string? containingType, out TypeDeclarationSyntax[] candidates, out bool unmatched)
		{
			unmatched  = false;
			candidates = [];
			
			// The parts of one partial type in the file are one candidate, which no name could tell apart:
			// its first part is where the snippet goes, and a list names it once. Every enclosing type's
			// type parameters count: Outer.Inner and Outer<T>.Inner are two types.
			static TypeDeclarationSyntax[] OnePerType(TypeDeclarationSyntax[] found)
				=> [..found.GroupBy(type => string.Join('.', Segments(type).Select(segment => $"{segment.Name}`{segment.Arity}"))).Select(parts => parts.First())];
			
			if(string.IsNullOrWhiteSpace(containingType)) {
				
				var outer = OnePerType(Array.FindAll(types, type => type.Parent is not TypeDeclarationSyntax));
				
				if(outer.Length == 1)
					
					return outer[0];
				
				candidates = OnePerType(types);
				
				return null;
			}
			
			// The name is read as C# reads it: a part without type arguments is the type without type
			// parameters ('Foo' is not 'Foo<T>'). Only where that names nothing does a part without them
			// stand for any arity, so a generic type is still found by its plain name.
			var wanted = Segments(containingType);
			var exact  = OnePerType(Array.FindAll(types, type => Matches(type, wanted, exact: true)));
			
			if(exact.Length == 1)
				
				return exact[0];
			
			var matches = exact.Length > 0 ? exact : OnePerType(Array.FindAll(types, type => Matches(type, wanted, exact: false)));
			
			if(matches.Length == 1)
				
				return matches[0];
			
			unmatched  = matches.Length == 0;
			candidates = matches.Length == 0 ? OnePerType(types) : matches;
			
			return null;
		}

		/// <summary>
		///     Whether <paramref name="wanted"/>, its parts read from the end, names <paramref name="type"/>
		///     with the types and namespaces around it: each part's name, and its arity where the part has
		///     type arguments, or with <paramref name="exact"/> none where it has none.
		/// </summary>
		static bool Matches(TypeDeclarationSyntax type, (string Name, int? Arity)[] wanted, bool exact)
		{
			var own = Segments(type);
			
			if(wanted.Length == 0 || wanted.Length > own.Length)
				
				return false;
			
			for(var i = 1; i <= wanted.Length; i++) {
				
				var (name, arity) = wanted[^i];
				var segment       = own[^i];
				
				if(name != segment.Name || (arity ?? (exact ? 0 : segment.Arity)) != segment.Arity)
					
					return false;
			}
			
			return true;
		}

		/// <summary>The parts of a type's full name: its namespaces, each of arity 0, then its types with theirs.</summary>
		static (string Name, int Arity)[] Segments(TypeDeclarationSyntax type)
			=> [
				..type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().SelectMany(ns => ns.Name.ToString().Split('.')).Select(name => (name.Trim(), 0)),
				..type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(part => (part.Identifier.ValueText, part.Arity)),
			]
		;

		/// <summary>The parts of a name as written ('A.Outer&lt;T&gt;.Inner'), each with the arity its type arguments say, or none.</summary>
		static (string Name, int? Arity)[] Segments(string name)
		{
			var parts = new List<(string, int?)>();
			var depth = 0;
			var start = 0;
			
			for(var i = 0; i <= name.Length; i++) {
				
				if(i < name.Length && name[i] == '<')
					depth++;
				else if(i < name.Length && name[i] == '>')
					depth--;
				
				if(i == name.Length || name[i] == '.' && depth == 0) {
					
					var part = name[start..i];
					
					parts.Add((WithoutTypeArguments(part), ArityOf(part)));
					start = i + 1;
				}
			}
			
			return [..parts];
		}
		
		/// <summary>The type's name as written, with the types around it and their type parameters: 'Outer<T>.Inner'.</summary>
		public static string Display(TypeDeclarationSyntax type)
			=> string.Join('.', type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(part => part.Identifier.ValueText + (part.TypeParameterList?.ToString() ?? "")));
		
		/// <summary>
		///     The containingType that picks each candidate: its name as written, and with its namespace
		///     where another candidate has the same name in another namespace.
		/// </summary>
		public static string[] Selectors(TypeDeclarationSyntax[] candidates)
		{
			var plain = Array.ConvertAll(candidates, Display);
			
			return [..plain.Select((name, i) => Array.FindAll(plain, other => other == name).Length > 1
				? string.Join('.', candidates[i].Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(ns => ns.Name.ToString()).Append(name))
				: name)];
		}
		
		/// <summary>The arity of the last part of a name: the type arguments it is written with, or null for none.</summary>
		static int? ArityOf(string name)
		{
			var depth  = 0;
			int? arity = null;
			
			foreach(var c in name) {
				
				if(c == '<' && depth++ == 0)
					arity = 1;
				else if(c == '>')
					depth--;
				else if(c == ',' && depth == 1)
					arity++;
				else if(c == '.' && depth == 0)
					arity = null;
			}
			
			return arity;
		}
		
		static string WithoutTypeArguments(string name)
		{
			var builder = new System.Text.StringBuilder(name.Length);
			var depth   = 0;
			
			foreach(var c in name) {
				
				if(c == '<')
					depth++;
				else if(c == '>')
					depth--;
				else if(depth == 0 && !char.IsWhiteSpace(c))
					builder.Append(c);
			}
			
			return builder.ToString();
		}
		
		public static string Kind(TypeDeclarationSyntax type)
			=> type switch {
				RecordDeclarationSyntax record when record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
				RecordDeclarationSyntax                                                                          => "record",
				StructDeclarationSyntax                                                                          => "struct",
				InterfaceDeclarationSyntax                                                                       => "interface",
				_                                                                                                => "class",
			}
		;
	}
}
