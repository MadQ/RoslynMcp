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
	///     The types of referenced assemblies a name means: by its full metadata name, or by its
	///     simple or partly qualified name as <see cref="IsNamed"/> reads one, an exact qualified
	///     name before the names it is only the end of. Several when the name is that of types in
	///     several namespaces (<c>Timer</c>).
	/// </summary>
	static INamedTypeSymbol[] MetadataTypesNamed(Compilation compilation, string name)
	{
		if(GetTypeByMetadataNameOrBest(compilation, name) is { } direct && !IsInSource(direct))
			
			return [direct];
		
		var simple = SimpleNameOf(name);
		
		// The simple name first: the qualified display of every type of every reference is not built for a miss.
		INamedTypeSymbol[] found = [..
			ReferencedAssemblies(compilation)
				.SelectMany(VisibleTypes)
				.Where(type => type.Name == simple && IsNamed(type, name))
				.Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
		];
		
		return ExactFirst(found, name, type => type);
	}
	
	/// <summary>
	///     The members of a name a type of a referenced assembly has: every overload, and the
	///     constructors for the type's own name. A member the type inherits is found where it is
	///     declared (<c>JsonObject.ToJsonString</c> is <c>JsonNode</c>'s), since that is the symbol
	///     its uses refer to.
	/// </summary>
	static ISymbol[] MetadataMembersNamed(INamedTypeSymbol type, string name)
	{
		if(name == type.Name)
			
			return [..type.InstanceConstructors.Where(IsVisibleOutside)];
		
		for(var current = type; current is not null; current = current.BaseType)
			if(current.GetMembers(name).Where(IsVisibleOutside).ToArray() is { Length: > 0 } own)
				
				return own;
		
		foreach(var contract in type.AllInterfaces)
			if(contract.GetMembers(name).Where(IsVisibleOutside).ToArray() is { Length: > 0 } inherited)
				
				return inherited;
		
		return [];
	}
	
	/// <summary>
	///     The symbols of referenced assemblies a name means: a type by its name, or a member named
	///     with its type (<c>JsonSerializer.Deserialize</c>, every overload). A member's name alone
	///     is not looked for: every referenced assembly has a <c>ToString</c> and a <c>Create</c>, and
	///     the union of their uses answers nothing.
	/// </summary>
	static ISymbol[] MetadataNamed(Compilation compilation, string name)
	{
		if(MetadataTypesNamed(compilation, name) is { Length: > 0 } types)
			
			return [..types];
		
		var plain = WithoutArity(name);
		var dot   = plain.LastIndexOf('.');
		
		if(dot <= 0 || dot == plain.Length - 1)
			
			return [];
		
		var member = plain[(dot + 1)..];
		
		return [..MetadataTypesNamed(compilation, plain[..dot]).SelectMany(type => MetadataMembersNamed(type, member))];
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
		if(containingType is not null) {
			
			if(FindContainingType(compilation, containingType) is not { } type)
				
				return ([], null);
			
			ISymbol[] members = IsInSource(type) ? [..type.GetMembers(symbolName)] : MetadataMembersNamed(type, symbolName);
			
			return (members, null);
		}
		
		if(FindSymbols(compilation, symbolName, null) is { Length: > 0 } source)
			
			return (source, null);
		
		var metadata = MetadataNamed(compilation, symbolName);
		
		var owners = metadata
			.Select(symbol => symbol as INamedTypeSymbol ?? symbol.ContainingType)
			.Distinct<INamedTypeSymbol?>(SymbolEqualityComparer.Default)
			.Count()
		;
		
		return owners > 1 ? ([], AmbiguousMetadataError(compilation, metadata, symbolName)) : (metadata, null);
	}
	
	/// <summary>
	///     The failure for a name that several types of referenced assemblies answer to: one candidate
	///     per type (the members of one type are one candidate), each with its qualified name, which
	///     picks it, and the package or assembly it is from.
	/// </summary>
	static AmbiguousSymbolResult AmbiguousMetadataError(Compilation compilation, ISymbol[] symbols, string symbolName)
	{
		SymbolCandidate[] candidates = [..
			symbols
				.DistinctBy(symbol => symbol as INamedTypeSymbol ?? symbol.ContainingType, SymbolEqualityComparer.Default)
				.Select(symbol => new SymbolCandidate(
					symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
					symbol.Kind.ToString().ToLowerInvariant(),
					symbol.ContainingType?.ToDisplayString(QualifiedName),
					null,
					0) {
					
					QualifiedName = symbol.ToDisplayString(QualifiedName),
					Assembly      = ReferenceOrigin.Of(compilation, symbol.ContainingAssembly)?.Label,
				})
		];
		
		return new AmbiguousSymbolResult(
			$"'{symbolName}' is the name of {candidates.Length} symbols of referenced assemblies.",
			candidates,
			"Re-call with one candidate's qualifiedName as the name. If the user's intent is not clear from the conversation, ask them which candidate they meant.");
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
	///         In source, types and members; in referenced assemblies, types only, since listing the
	///         members of every reference for each miss costs more than a miss should. Closest first:
	///         the same name elsewhere (another namespace, another type), the same name in another
	///         case, a name that contains it, a name one or two characters off. Within one closeness,
	///         source before packages before the framework, then the shorter name.
	///     </para>
	/// </summary>
	protected static string[]? NearMatches(IEnumerable<Compilation> compilations, string name)
	{
		var simple = SimpleNameOf(name);
		
		if(simple.Length == 0)
			
			return null;
		
		var found = new Dictionary<string, (int Closeness, int Origin)>(StringComparer.Ordinal);
		
		void Consider(Compilation compilation, ISymbol symbol, int origin)
		{
			if(Closeness(symbol.Name, simple) is not { } closeness)
				
				return;
			
			var text = WithOrigin(compilation, symbol, symbol.ToDisplayString(QualifiedName));
			
			if(!found.TryGetValue(text, out var known) || (closeness, origin).CompareTo(known) < 0)
				found[text] = (closeness, origin);
		}
		
		foreach(var compilation in compilations.Take(NearMatchCompilations)) {
			
			var finder = new SourceNames();
			
			finder.Visit(compilation.Assembly.GlobalNamespace);
			
			foreach(var symbol in finder.Results)
				Consider(compilation, symbol, 0);
			
			foreach(var assembly in ReferencedAssemblies(compilation)) {
				
				// Asked per assembly, and only for one that has a name close enough: the origin reads the disk once per path.
				int? origin = null;
				
				foreach(var type in VisibleTypes(assembly))
					if(Closeness(type.Name, simple) is not null)
						Consider(compilation, type, origin ??= ReferenceOrigin.Of(compilation, assembly) is { IsFramework: true } ? 2 : 1);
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
	protected string[]? NearMatchesIn(string projectPath, string name)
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
			
			return NearMatches(compilations, name);
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			return null;
		}
	}
}
