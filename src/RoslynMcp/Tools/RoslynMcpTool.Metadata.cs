using Microsoft.CodeAnalysis;

namespace RoslynMcp.Tools;

// Symbols of referenced assemblies by name, and the names close to one that was not found (#602).
internal abstract partial class RoslynMcpTool
{
	/// <summary>Whether a symbol is declared in source of the solution, and not only in a referenced assembly.</summary>
	protected static bool IsInSource(ISymbol symbol) => symbol.Locations.Any(location => location.IsInSource);
	
	/// <summary>
	///     Whether code outside its assembly can name the symbol: public or protected, and so is every
	///     type it is in. What a referenced assembly keeps to itself is no answer to "what does this
	///     package offer", and there is a great deal of it.
	/// </summary>
	protected static bool IsVisibleOutside(ISymbol symbol)
	{
		for(var current = symbol; current is not null; current = current.ContainingType)
			if(current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
				
				return false;
		
		return true;
	}
	
	/// <summary>
	///     The assemblies a compilation references from a file. Another project of the solution is
	///     referenced as a compilation and is source, which the lookups of source answer.
	/// </summary>
	protected static IEnumerable<IAssemblySymbol> ReferencedAssemblies(Compilation compilation) =>
		compilation.SourceModule.ReferencedAssemblySymbols.Where(assembly => compilation.GetMetadataReference(assembly) is PortableExecutableReference);
	
	/// <summary>The types of an assembly that code outside it can name, nested ones included.</summary>
	protected static IEnumerable<INamedTypeSymbol> VisibleTypes(IAssemblySymbol assembly)
	{
		var pending = new Stack<INamespaceOrTypeSymbol>();
		
		pending.Push(assembly.GlobalNamespace);
		
		while(pending.TryPop(out var container)) {
			
			if(container is INamedTypeSymbol type) {
				
				if(!IsVisibleOutside(type))
					continue;
				
				yield return type;
				
				foreach(var nested in type.GetTypeMembers())
					pending.Push(nested);
				
				continue;
			}
			
			foreach(var member in ((INamespaceSymbol) container).GetMembers())
				pending.Push(member);
		}
	}
	
	/// <summary>
	///     The types of referenced assemblies a name means: by its simple, partly qualified or full
	///     name as <see cref="IsNamed"/> reads one, an exact qualified name before the names it is only
	///     the end of, or by its metadata name where that says more (an arity, a nested type's
	///     <c>+</c>). Several when the name is that of types in several namespaces (<c>Timer</c>), or
	///     of one name with several arities (<c>Task</c> and <c>Task&lt;T&gt;</c>): a name without an
	///     arity means all of them.
	/// </summary>
	static INamedTypeSymbol[] MetadataTypesNamed(Compilation compilation, string name)
	{
		name = ClrSpelling(name);
		
		INamedTypeSymbol[] Direct() => GetTypeByMetadataNameOrBest(compilation, name) is { } direct && !IsInSource(direct) ? [direct] : [];
		
		if(name.AsSpan().IndexOfAny('`', '+') >= 0 && Direct() is { Length: > 0 } exact)
			
			return exact;
		
		var simple = SimpleNameOf(name);
		var arity  = ArityOf(name);
		
		// The simple name first: the qualified display of every type of every reference is not built for a miss.
		INamedTypeSymbol[] found = [..
			ReferencedAssemblies(compilation)
				.SelectMany(VisibleTypes)
				.Where(type => type.Name == simple && (arity is null || type.Arity == arity) && IsNamed(type, name))
				.Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
		];
		
		return found.Length > 0 ? ExactFirst(found, name, type => type) : Direct();
	}
	
	/// <summary>
	///     A name with its type arguments written as C# writes them, in the spelling of metadata:
	///     <c>Ns.Batch&lt;T&gt;.Run</c> → <c>Ns.Batch`1.Run</c>. The answers print a generic type the
	///     first way, and a name copied from one must find the type it was printed for.
	/// </summary>
	static string ClrSpelling(string name)
	{
		// A name that starts with '<' is the compiler's (<Main>$), not a type with arguments.
		if(name.IndexOf('<') <= 0)
			
			return name;
		
		var text  = new System.Text.StringBuilder(name.Length);
		var depth = 0;
		var count = 0;
		
		foreach(var character in name) {
			
			if(character == '<') {
				
				if(depth++ == 0)
					count = 1;
			}
			else if(character == '>' && depth > 0) {
				
				if(--depth == 0)
					text.Append('`').Append(count);
			}
			else if(depth > 0) {
				
				if(depth == 1 && character == ',')
					count++;
			}
			else
				text.Append(character);
		}
		
		return text.ToString();
	}
	
	/// <summary>The arity the last part of a metadata name says (<c>Ns.Batch`1</c> → 1), or <see langword="null"/> when it says none: the name then means every arity.</summary>
	static int? ArityOf(string name)
	{
		var tick = name.LastIndexOf('`');
		
		return tick > name.LastIndexOf('.') && int.TryParse(name.AsSpan(tick + 1), out var arity) ? arity : null;
	}
	
	/// <summary>
	///     The members of a name a type of a referenced assembly has: every overload, and the
	///     constructors for the type's own name. The members it inherits count, each where it is
	///     declared (<c>JsonObject.ToJsonString</c> is <c>JsonNode</c>'s), since that is the symbol
	///     its uses refer to: an overload a derived type adds does not hide the ones of its base. A
	///     member that is overridden on the way is listed once, as the override.
	/// </summary>
	static ISymbol[] MetadataMembersNamed(INamedTypeSymbol type, string name)
	{
		if(name == type.Name)
			
			return [..type.InstanceConstructors.Where(IsVisibleOutside)];
		
		var found = new List<ISymbol>();
		
		for(var current = type; current is not null; current = current.BaseType)
			found.AddRange(current.GetMembers(name).Where(IsVisibleOutside));
		
		if(found.Count == 0)
			foreach(var contract in type.AllInterfaces)
				found.AddRange(contract.GetMembers(name).Where(IsVisibleOutside));
		
		return [..found.Where(member => !found.Exists(other => Overrides(other, member)))];
	}

	/// <summary>
	///     What the answer for one method of a referenced assembly says when the name has further
	///     overloads: a lookup of one symbol takes the first, and nothing in its signature says that
	///     there are others. Empty for anything else.
	/// </summary>
	protected static string OverloadNote(ISymbol symbol)
	{
		// Counted as roslyn_find_overloads lists them, the tool the note names: the ordinary methods
		// of the name the type itself declares, so no constructor and nothing inherited.
		if(symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary, ContainingType: { } type } method)
			
			return "";
		
		var count = type.GetMembers(method.Name).Count(member => member is IMethodSymbol { MethodKind: MethodKind.Ordinary });
		
		return count > 1 ? $"One of {count} overloads: roslyn_find_overloads lists them all. " : "";
	}
	
	/// <summary>Whether a member is the override of another.</summary>
	static bool Overrides(ISymbol member, ISymbol overridden)
	{
		ISymbol? target = member switch {
			
			IMethodSymbol method     => method.OverriddenMethod,
			IPropertySymbol property => property.OverriddenProperty,
			IEventSymbol raised      => raised.OverriddenEvent,
			_                        => null,
		};
		
		return target is not null && SymbolEqualityComparer.Default.Equals(target.OriginalDefinition, overridden.OriginalDefinition);
	}
	
	/// <summary>
	///     The symbols of referenced assemblies a name means: a type by its name, or a member named
	///     with its type (<c>JsonSerializer.Deserialize</c>, every overload). A member's name alone
	///     is not looked for: every referenced assembly has a <c>ToString</c> and a <c>Create</c>, and
	///     the union of their uses answers nothing.
	/// </summary>
	static ISymbol[] MetadataNamed(Compilation compilation, string name)
	{
		name = ClrSpelling(name);
		
		if(MetadataTypesNamed(compilation, name) is { Length: > 0 } types)
			
			return [..types];
		
		if(SplitMember(name) is not var (owner, member))
			
			return [];
		
		return MembersOf(MetadataTypesNamed(compilation, owner), member);
	}

	/// <summary>
	///     A name as a type and a member of it, split at its last dot, or <see langword="null"/> when
	///     it has no such two parts. The type keeps an arity it was written with
	///     (<c>Batch`1.Run</c> is <c>Batch&lt;T&gt;</c>'s <c>Run</c> alone); the member loses its own.
	/// </summary>
	static (string Owner, string Member)? SplitMember(string name)
	{
		var dot = name.LastIndexOf('.');
		
		return dot <= 0 || dot == name.Length - 1 ? null : (name[..dot], WithoutArity(name[(dot + 1)..]));
	}
	
	/// <summary>
	///     Every symbol a name means to a search for its uses (<c>roslyn_find_references</c>,
	///     <c>roslyn_find_callers</c>): the symbols of that name in source, as
	///     <see cref="FindSymbols"/> finds them, and only where there are none the ones of referenced
	///     assemblies (#602). With a containing type, every member of the name in it: the first
	///     overload alone left the uses of the others out.
	///     <para>
	///         Names of referenced assemblies that mean types in several namespaces, or members of
	///         several types, are not searched as one: <paramref name="Ambiguous"/> lists them, each
	///         with the qualified name that picks it. The union of source symbols of one name is the
	///         project's own vocabulary; the union of <c>System.Threading.Timer</c> and
	///         <c>System.Timers.Timer</c> is two unrelated searches.
	///     </para>
	/// </summary>
	protected static (ISymbol[] Symbols, AmbiguousSymbolResult? Ambiguous) FindEverySymbol(Compilation compilation, string symbolName, string? containingType)
	{
		(symbolName, containingType) = WithoutRepeatedType(symbolName, containingType);
		
		if(containingType is not null) {
			
			if(FindContainingType(compilation, containingType) is not { } type)
				
				return ([], null);
			
			if(IsInSource(type))
				
				return ([..type.GetMembers(symbolName)], null);
			
			// The first type of the name was the answer for any type; for one of referenced
			// assemblies it is whichever the walk met first, of Newtonsoft's JsonSerializer and the
			// framework's. The name is read as it is without a containing type.
			var types = MetadataTypesNamed(compilation, containingType);
			
			if(types.Length == 0)
				types = [type];
			
			types = Having(types, symbolName);
			
			return SeveralNames(types)
				? ([], AmbiguousMetadataError(compilation, types, null, containingType, "containingType"))
				: (MembersOf(types, symbolName), null);
		}
		
		if(FindSymbols(compilation, symbolName, null) is { Length: > 0 } source)
			
			return (source, null);
		
		if(MetadataTypesNamed(compilation, symbolName) is { Length: > 0 } named)
			
			return SeveralNames(named) ? ([], AmbiguousMetadataError(compilation, named, null, symbolName, "the name")) : ([..named], null);
		
		if(SplitMember(ClrSpelling(symbolName)) is not var (owner, member))
			
			return ([], null);
		
		// Ambiguous by the types the name's first part means, never by where a member is declared:
		// a type's own overload and the one it inherits are one name in one type. Only the types
		// that have the member count, so that Timer.Elapsed is the one Timer with an Elapsed.
		var owners = Having(MetadataTypesNamed(compilation, owner), member);
		
		return SeveralNames(owners)
			? ([], AmbiguousMetadataError(compilation, owners, member, symbolName, "the name"))
			: (MembersOf(owners, member), null);
	}

	/// <summary>The types that have a member of a name, their own or inherited: a type without it is no candidate for it.</summary>
	static INamedTypeSymbol[] Having(INamedTypeSymbol[] types, string member) => [..types.Where(type => MetadataMembersNamed(type, member).Length > 0)];
	
	/// <summary>Whether types are of more than one qualified name; the arities of one name are one.</summary>
	static bool SeveralNames(INamedTypeSymbol[] types) => types.Select(OwnerOf).Distinct(StringComparer.Ordinal).Count() > 1;

	/// <summary>The members of a name in types of one name, each once: a member <c>Task&lt;T&gt;</c> inherits is the one <c>Task</c> declares.</summary>
	static ISymbol[] MembersOf(INamedTypeSymbol[] types, string member) =>
		[..types.SelectMany(type => MetadataMembersNamed(type, member)).Distinct(SymbolEqualityComparer.Default)];

	/// <summary>
	///     What a symbol of a referenced assembly is a candidate by: the qualified name of the type it
	///     is, or is a member of, without type arguments. <c>Task</c> and <c>Task&lt;T&gt;</c> are one
	///     name, and no qualified name an answer could give tells them apart.
	/// </summary>
	static string OwnerOf(ISymbol symbol) => (symbol as INamedTypeSymbol ?? symbol.ContainingType)?.ToDisplayString(QualifiedName) ?? "";
	
	/// <summary>
	///     The failure for a name that types of several qualified names in referenced assemblies answer
	///     to: one candidate per name, with the package or assembly it is from and the qualified name
	///     that picks it, which is the type's, or the type's with <paramref name="member"/> where a
	///     member of it was asked for.
	/// </summary>
	static AmbiguousSymbolResult AmbiguousMetadataError(Compilation compilation, INamedTypeSymbol[] types, string? member, string asked, string passedAs)
	{
		SymbolCandidate[] candidates = [..
			types
				.DistinctBy(OwnerOf, StringComparer.Ordinal)
				.Select(type => {
					
					var qualified = type.ToDisplayString(QualifiedName);
					
					return new SymbolCandidate(
						member is null ? type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) : $"{type.Name}.{member}",
						member is null ? "namedtype" : "member",
						member is null ? type.ContainingType?.ToDisplayString(QualifiedName) : qualified,
						null,
						0) {
						
						QualifiedName = member is null ? qualified : $"{qualified}.{member}",
						Assembly      = ReferenceOrigin.Of(compilation, type.ContainingAssembly)?.Label,
					};
				})
		];
		
		return new AmbiguousSymbolResult(
			$"'{asked}' is the name of {candidates.Length} symbols of referenced assemblies.",
			candidates,
			$"Re-call with one candidate's qualifiedName as {passedAs}. If the user's intent is not clear from the conversation, ask them which candidate they meant.");
	}
	
	/// <summary>
	///     A name as an answer writes it for a symbol of a referenced assembly: the name and, in
	///     brackets, the package or assembly it is from. A symbol declared in source is its name alone.
	/// </summary>
	protected static string WithOrigin(Compilation? compilation, ISymbol symbol, string name) =>
		compilation is not null && !IsInSource(symbol) && symbol.ContainingAssembly is { } assembly && ReferenceOrigin.Of(compilation, assembly) is { } origin
			? $"{name} [{origin.Label}]"
			: name
	;
	
	// How many names a miss is answered with, and how many compilations are asked for them.
	const int NearMatchLimit        = 5;
	const int NearMatchCompilations = 12;
	
	/// <summary>
	///     The names closest to one that was not found (#602), five at most, or <see langword="null"/>
	///     when nothing is close: an agent that guessed a namespace, a case or the end of a name gets
	///     the real one where it used to get "not found" and went to read the package's files.
	///     <para>
	///         In source, types and members (types alone for a tool that takes a type, which a
	///         member's name would send nowhere); in referenced assemblies, types only, since listing the
	///         members of every reference for each miss costs more than a miss should. Closest first:
	///         the same name elsewhere (another namespace, another type), the same name in another
	///         case, a name that contains it, a name one or two characters off. Within one closeness,
	///         source before packages before the framework, then the shorter name.
	///     </para>
	/// </summary>
	protected static string[]? NearMatches(IEnumerable<Compilation> compilations, string name, bool typesOnly)
	{
		var simple = SimpleNameOf(name);
		
		if(simple.Length == 0)
			
			return null;
		
		var found = new Dictionary<string, (int Closeness, int Origin)>(StringComparer.Ordinal);
		
		// The projects of a solution reference much the same: each assembly is walked once.
		var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		
		void Add(Compilation compilation, ISymbol symbol, int closeness, int origin)
		{
			var text = WithOrigin(compilation, symbol, symbol.ToDisplayString(QualifiedName));
			
			if(!found.TryGetValue(text, out var known) || (closeness, origin).CompareTo(known) < 0)
				found[text] = (closeness, origin);
		}
		
		foreach(var compilation in compilations.Take(NearMatchCompilations)) {
			
			var finder = new SourceNames();
			
			finder.Visit(compilation.Assembly.GlobalNamespace);
			
			foreach(var symbol in finder.Results)
				if((!typesOnly || symbol is INamedTypeSymbol) && Closeness(symbol.Name, simple) is { } closeness)
					Add(compilation, symbol, closeness, 0);
			
			foreach(var assembly in ReferencedAssemblies(compilation)) {
				
				if(!walked.Add(assembly.Identity.GetDisplayName()))
					continue;
				
				// Asked per assembly, and only for one that has a name close enough: the origin reads the disk once per path.
				int? origin = null;
				
				foreach(var type in VisibleTypes(assembly))
					if(Closeness(type.Name, simple) is { } closeness)
						Add(compilation, type, closeness, origin ??= ReferenceOrigin.Of(compilation, assembly) is { IsFramework: true } ? 2 : 1);
			}
		}
		
		string[] nearest = [..
			found
				.OrderBy(entry => entry.Value.Closeness)
				.ThenBy(entry => entry.Value.Origin)
				.ThenBy(entry => entry.Key.Length)
				.ThenBy(entry => entry.Key, StringComparer.Ordinal)
				.Take(NearMatchLimit)
				.Select(entry => entry.Key)
		];
		
		return nearest.Length > 0 ? nearest : null;
	}
	
	/// <summary>How close a symbol's name is to the one asked for: 0 the same, 1 the same but for case, 2 contains it, 3 one or two characters off; <see langword="null"/> when it is not close.</summary>
	static int? Closeness(string candidate, string asked)
	{
		if(candidate.Length == 0 || candidate[0] == '<')
			
			return null;
		
		if(candidate == asked)
			
			return 0;
		
		if(candidate.Equals(asked, StringComparison.OrdinalIgnoreCase))
			
			return 1;
		
		// A short name is part of too many others, and one or two characters off it is another word.
		if(asked.Length >= 4 && candidate.Contains(asked, StringComparison.OrdinalIgnoreCase))
			
			return 2;
		
		return asked.Length >= 5 && Math.Abs(candidate.Length - asked.Length) <= 2 && WithinTwoEdits(candidate, asked) ? 3 : null;
	}
	
	/// <summary>Whether two names are at most two single-character edits apart, case ignored.</summary>
	static bool WithinTwoEdits(string left, string right)
	{
		Span<int> previous = stackalloc int[right.Length + 1];
		Span<int> current  = stackalloc int[right.Length + 1];
		
		for(var column = 0; column <= right.Length; column++)
			previous[column] = column;
		
		for(var row = 1; row <= left.Length; row++) {
			
			current[0] = row;
			
			var least = row;
			
			for(var column = 1; column <= right.Length; column++) {
				
				var same = char.ToUpperInvariant(left[row - 1]) == char.ToUpperInvariant(right[column - 1]);
				
				current[column] = Math.Min(Math.Min(previous[column] + 1, current[column - 1] + 1), previous[column - 1] + (same ? 0 : 1));
				least           = Math.Min(least, current[column]);
			}
			
			// No cell of this row is within reach, so none of the next will be.
			if(least > 2)
				
				return false;
			
			var swap = previous;
			
			previous = current;
			current  = swap;
		}
		
		return previous[right.Length] <= 2;
	}
	
	/// <summary>The types and members a compilation declares in source, without what the compiler adds.</summary>
	sealed class SourceNames
	{
		public List<ISymbol> Results { get; } = [];
		
		public void Visit(INamespaceSymbol container)
		{
			foreach(var member in container.GetMembers())
				if(member is INamespaceSymbol inner)
					Visit(inner);
				else if(member is INamedTypeSymbol type)
					Visit(type);
		}
		
		void Visit(INamedTypeSymbol type)
		{
			if(type.IsImplicitlyDeclared)
				
				return;
			
			Results.Add(type);
			
			foreach(var member in type.GetMembers()) {
				
				if(member is INamedTypeSymbol nested)
					Visit(nested);
				else if(member is { IsImplicitlyDeclared: false } and not IMethodSymbol { MethodKind: not MethodKind.Ordinary })
					Results.Add(member);
			}
		}
	}
	
	/// <summary>
	///     <see cref="NearMatches"/> for a miss in the workspace a path stands for: the project's
	///     compilation for a project, every project's for a solution. Only compilations that are
	///     already there are asked, so a miss never compiles anything: the lookup that missed has
	///     compiled what it looked in. Never throws; a workspace that does not resolve has no names.
	/// </summary>
	protected string[]? NearMatchesIn(string projectPath, string name, bool typesOnly)
	{
		try {
			
			var (path, kind) = workspace.Resolve(projectPath);
			var solution     = workspace.PeekSolution(projectPath);
			
			var compilations = new List<Compilation>();
			
			foreach(var project in solution.Projects) {
				
				if(kind != ResolutionKind.Solution && project.FilePath is { } file && !SecurityBoundary.PathComparer.Equals(file, path))
					continue;
				
				if(project.TryGetCompilation(out var compilation))
					compilations.Add(compilation);
			}
			
			return NearMatches(compilations, name, typesOnly);
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			return null;
		}
	}
}
