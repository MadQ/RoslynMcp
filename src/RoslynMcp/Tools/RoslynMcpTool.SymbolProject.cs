using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

// The project a symbol named by a tool call is declared in, for a call that names no project
// (#296): projectPath omitted, or given as a solution.
internal abstract partial class RoslynMcpTool
{
	/// <summary>
	///     What a tool that names a symbol is looking for. It decides which declarations of the
	///     name count, across the projects of a solution, before any project is picked: a tool
	///     that works on a method must not be sent to the project of a type that shares its name.
	/// </summary>
	protected enum SymbolSought
	{
		/// <summary>A type of the name before any member of it, as <see cref="FindSymbol"/> finds a name in one compilation.</summary>
		Any,
		
		/// <summary>
		///     Every declaration of the name, types and members alike, as <see cref="FindSymbols"/>
		///     collects them: for the tools that search or rename by name, where a type must not
		///     win over a member of the same name in another project without the caller knowing.
		/// </summary>
		All,
		
		/// <summary>Types only: the name is a type's by the tool's own contract.</summary>
		Type,
		
		/// <summary>Methods only.</summary>
		Method,
		
		/// <summary>Anything but a type: a method, property, field or event, for the tool that reads a member's body (the call graph).</summary>
		Member,
	}
	
	/// <summary>
	///     Normalizes an optional <c>projectPath</c> argument for a tool that looks a symbol up by
	///     name. A project is taken as given. A solution, the default one or one passed, names no
	///     project, so the symbol's declaration is looked for in every project of it, and the call
	///     goes on with the one project that declares it. A source symbol is visible from every
	///     project that references its own, so only the declaring project counts.
	///     <para>
	///         No declaration is a "symbol not found" error. Declarations in several projects are
	///         never resolved by preference: the call fails with the candidates, one per project,
	///         each with the project to pass back. Within one project nothing changes; several
	///         matches there are the tool's own to handle, as before.
	///     </para>
	///     <para>
	///         With a <paramref name="filePath"/>, for a tool that can also be pointed at a
	///         position, the file decides the project, as for every file-anchored tool, and the
	///         name is not looked up. Returns the project path to go on with, or the error.
	///         Awaited, with the call's token: the lookup reads the declaration index of the
	///         solution, and for a name outside it compiles project after project, which a
	///         cancelled call must not sit through (#444).
	///     </para>
	/// </summary>
	protected Task<(string Resolved, ToolResult? Error)> ResolveSymbolProjectArgAsync(
		string? projectPath,
		string symbolName,
		string? containingType,
		SymbolSought sought,
		string? filePath,
		CancellationToken cancellationToken)
		=> ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, sought, filePath, null, cancellationToken)
	;
	
	/// <summary>
	///     The same for the tools that change code by a symbol's name, which may ask the user: with
	///     a <paramref name="server"/>, where elicitation is on
	///     (<see cref="ProjectConfig.EffectiveElicit"/>) and the client supports it, declarations
	///     in several projects are put to the user before the call fails with the candidates.
	/// </summary>
	protected async Task<(string Resolved, ToolResult? Error)> ResolveSymbolProjectArgAsync(
		string? projectPath,
		string symbolName,
		string? containingType,
		SymbolSought sought,
		string? filePath,
		McpServer? server,
		CancellationToken cancellationToken)
	{
		// Per name: a call that asks several names must not carry one name's landing to the next.
		CallLanding.Current?.Clear();
		
		if(CallLanding.Current is { } asked)
			asked.Symbol = symbolName;
		
		(symbolName, containingType) = WithoutRepeatedType(symbolName, containingType);
		
		if(!string.IsNullOrWhiteSpace(filePath))
			
			return TryResolveProjectArg(projectPath, filePath, out var byFile, out var fileError) ? (byFile, null) : (byFile, fileError);
		
		if(!TryResolveProjectArg(projectPath, out var resolved, out var error))
			
			return (resolved, error);
		
		// The root of a solution set names no solution (#501): the name is looked for in the
		// solutions of the set that are loaded.
		if(workspace.SolutionSetContext(resolved) is { } set)
			
			return await ResolveSymbolInSetAsync(set, resolved, symbolName, containingType, sought, cancellationToken);
		
		LandProjectInOwnSolution(resolved);
		
		if(await DeclaringProjectsOfAsync(resolved, symbolName, containingType, sought, indexOnly: false, cancellationToken) is not { } found)
			
			return (resolved, null);
		
		var (candidates, rootPath) = found;
		
		// Whichever project is picked is answered from this solution, also where another loaded
		// solution holds the same project file (#501).
		if(CallLanding.Current is { } landing && ResolvedSolutionPath(resolved) is { } within)
			landing.Solution = Path.GetFullPath(within);
		
		if(candidates.Length == 1)
			
			return (PickProject(candidates[0]), null);
		
		if(candidates.Length == 0)
			
			return (resolved, SymbolNotFoundError(symbolName, resolved, typesOnly: sought == SymbolSought.Type));
		
		// The solution's own config file, not one above the root of a set its paths are reported
		// from (#626).
		if(server is not null && ProjectConfig.EffectiveElicit(WalkRootOf(rootPath), logger)) {
			
			ISymbol[] symbols = [..candidates.Select(candidate => candidate.Symbol)];
			
			if(await TryElicitSymbolChoice(server, symbols, symbolName, rootPath, cancellationToken) is { } chosen
				&& candidates.FirstOrDefault(candidate => SymbolEqualityComparer.Default.Equals(candidate.Symbol, chosen)) is { } pick)
				
				return (PickProject(pick), null);
		}
		
		return (resolved, AmbiguousProjectError(candidates, symbolName, rootPath));
	}
	
	/// <summary>
	///     The project a name is declared in, for a call that names neither a file nor a solution in
	///     a session whose root is a solution set (#501). Only the solutions that are loaded are
	///     searched, and none is loaded for the search: a session works on two or three of twenty.
	///     <para>
	///         Declared in one project of one loaded solution, the call lands there, as a call
	///         that named a file of it would. Declared in several projects, the call fails with
	///         the candidates. Declared in one project that several loaded solutions hold (a
	///         contracts project its consumers reference as a project), the call fails with those
	///         solutions: the answer differs by solution, a reference search most of all, and none
	///         is preferred. Declared in none, the answer says which solutions were searched and
	///         which of the others have source that mentions the name.
	///     </para>
	///     <para>
	///         With several solutions loaded only the declaration index is asked. A name outside
	///         it (a type of a referenced assembly, a constructor by its metadata name) would cost
	///         a compilation of every project of every loaded solution, a misspelled name included.
	///         With one solution loaded the lookup is the one a single solution always had.
	///         The user is not asked to choose here, whatever the elicitation setting: the choice
	///         is between solutions as often as between symbols, and the candidates say both.
	///     </para>
	/// </summary>
	async Task<(string Resolved, ToolResult? Error)> ResolveSymbolInSetAsync((string Root, SecurityBoundary Boundary) set, string resolved, string symbolName, string? containingType, SymbolSought sought, CancellationToken cancellationToken)
	{
		var root = set.Root;
		
		var loaded    = workspace.LoadedSetMembers();
		var indexOnly = loaded.Length > 1;
		var found     = new List<(string Solution, DeclaringProject Declaring)>();
		var searched  = new List<string>();
		
		foreach(var solution in loaded) {
			
			// One pushed out of the cache since the list was read is not loaded again for this:
			// the lookup loads nothing.
			if(!workspace.IsLoaded(solution) || await DeclaringProjectsOfAsync(solution, symbolName, containingType, sought, indexOnly, cancellationToken) is not { } inSolution)
				continue;
			
			searched.Add(solution);
			found.AddRange(inSolution.Candidates.Select(declaring => (solution, declaring)));
		}
		
		string Relative(string path) => Path.GetRelativePath(root, path);
		
		// Every answer of a lookup by name says how much of the set it covered (#551): "declared in two
		// projects" or "the only one" reads as the whole truth, where it is the truth of the solutions
		// loaded so far.
		// Counted over the members of the set alone: a loaded solution that is none (one named outright
		// below the depth the set is found at, or made in the seconds the member list is kept) would
		// make a count of more than all, and stand in for a member that was not searched.
		var members  = workspace.SolutionSetMembers();
		var total    = members.Length;
		var covered  = members.Count(member => searched.Contains(member, SecurityBoundary.PathComparer));
		var coverage = $"searched {covered} of {total} solution(s) under the root";
		
		// Named apart, so that searched_solutions and the count do not disagree.
		if(searched.Count > covered)
			coverage += $", and {searched.Count - covered} loaded outside the set";
		
		if(found.Count == 0) {
			
			var (mentioning, cutShort) = SolutionsMentioning(root, set.Boundary, [SimpleNameOf(symbolName)], loaded, cancellationToken);
			var complete               = cutShort is null;
			
			// Each part says only what was covered: a hint that sends an agent after a typo for a
			// name that was not looked for, or in files that were not reached, costs it the search.
			var hint = mentioning.Length > 0
				? "found_solutions are the solutions not loaded whose source mentions the name: pass one as projectPath, or name a file with filePath, and the call lands in that file's solution."
				: complete
					? "No source file of a solution that is not loaded mentions the name."
					: $"No mention of the name was found in the other solutions' source, which was not all searched: {cutShort}.";
			
			if(mentioning.Length > 0 && !complete)
				hint += $" Their source was not all searched ({cutShort}), so there may be more.";
			
			if(indexOnly && searched.Count > 0)
				hint += " With several solutions loaded, only declarations in source are looked for: for a type of a referenced assembly (IDisposable) or a constructor by its metadata name, pass one of searched_solutions as projectPath.";
			
			return (resolved, new PathErrorResult(
				searched.Count == 0
					? $"'{symbolName}' was not looked for: none of the solutions below the root is loaded, and a symbol is looked for in the loaded ones."
					: $"'{symbolName}' is declared in none of the solutions searched ({coverage}).",
				ProvidedPath: root,
				FoundSolutions: mentioning.Length > 0 ? [..mentioning.Select(Relative)] : null,
				SearchedSolutions: searched.Count > 0 ? [..searched.Select(Relative)] : null)
			{
				Error = "symbol_not_in_loaded_solutions",
				Hint  = hint,
			});
		}
		
		var perProject = found.DistinctBy(entry => entry.Declaring.Project, SecurityBoundary.PathComparer).ToArray();
		
		DeclaringProject[] projects = [..perProject.Select(entry => entry.Declaring)];
		
		if(projects.Length > 1)
			
			return (resolved, AmbiguousProjectError(projects, symbolName, root, $"the loaded solutions ({coverage})", [..perProject.Select(entry => Relative(entry.Solution))]));
		
		string[] holding = [..found.Select(entry => entry.Solution).Distinct(SecurityBoundary.PathComparer)];
		
		// A call that searches every solution holding the project (#555) starts in the first and
		// goes on in the others, so there is nothing to choose.
		if(holding.Length > 1 && CallLanding.Current is not { AllSolutions: true })
			
			return (resolved, new PathErrorResult(
				$"'{symbolName}' is declared in {Path.GetFileName(projects[0].Project)}, which {holding.Length} loaded solutions hold ({coverage}). The answer differs by solution, so none is picked.",
				ProvidedPath: root,
				FoundSolutions: [..holding.Select(Relative)])
			{
				Error = "symbol_in_shared_project",
				Hint  = "Pass one of found_solutions as projectPath: the solution whose uses of the symbol are meant. roslyn_find_references, roslyn_find_callers and roslyn_find_implementations search all of them with allSolutions: true.",
			});
		
		// Of several, which only a search across all of them gets here with, the project's own
		// solution where it is among them: the answer starts where the symbol lives, whatever
		// the names of the others sort to.
		if(holding.Length > 1
			&& SolutionSet.Above(projects[0].Project, root, IgnoreRules.ForRoot(root, logger), out _) is { } above
			&& holding.FirstOrDefault(solution => SecurityBoundary.PathComparer.Equals(solution, Path.GetFullPath(above))) is { } own)
			holding = [own];
		
		if(CallLanding.Current is { } landing)
			(landing.ReportRoot, landing.Solution) = (root, holding[0]);
		
		// Said here, where the call lands, for every tool that looks a symbol up by name: a declaration
		// answer is as unsure of being the only one as a reference search. Nothing is said when every
		// solution was searched: there is nothing it could have missed.
		if(covered < total)
			activeScope.Value?.AddCaution($"{char.ToUpperInvariant(coverage[0])}{coverage[1..]}, the loaded ones: {Relative(holding[0])} declares '{symbolName}'; the {total - covered} others were not searched and may declare it too.");
		
		activeScope.Value?.Record($"lands in {Path.GetFileName(holding[0])}");
		
		return (PickProject(projects[0]), null);
	}
	
	// How long the search for solutions that mention a name may take: it runs on an error path,
	// over source no workspace holds.
	static readonly TimeSpan MentionBudget = TimeSpan.FromSeconds(2);
	
	/// <summary>
	///     The solutions of the set, <paramref name="loaded"/> ones left out, that have a source
	///     file mentioning one of <paramref name="names"/> as a whole word: where a symbol that no loaded
	///     solution declares could be. A text scan from disk, since nothing is loaded for it, of
	///     the files a search of the root would read (the same pruning, and no file a link leads
	///     out of the root to); read line by line, so a hit ends its file and a cancelled call or
	///     the end of <see cref="MentionBudget"/> ends the scan inside a file too. A solution found
	///     is not read further. It narrows twenty solutions to the few worth naming and proves
	///     nothing: a mention is not a declaration. <c>CutShort</c> is why not every file was
	///     searched, or null when all were: the caller's answer must not claim more.
	/// </summary>
	(string[] Solutions, string? CutShort) SolutionsMentioning(string root, SecurityBoundary boundary, IReadOnlyCollection<string> names, string[] loaded, CancellationToken cancellationToken)
	{
		var started  = System.Diagnostics.Stopwatch.GetTimestamp();
		var skip     = new HashSet<string>(loaded, SecurityBoundary.PathComparer);
		var hits     = new List<string>();
		var listing  = new SolutionSet.Listing(root, logger);
		var rules    = IgnoreRules.ForRoot(root, logger);
		var timedOut = false;
		var unread   = 0;
		
		// The solution above a file is the same for every file of a directory.
		var owners   = new Dictionary<string, string?>(SecurityBoundary.PathComparer);
		
		bool OutOfTime() => System.Diagnostics.Stopwatch.GetElapsedTime(started) > MentionBudget;
		
		try {
			
			var files = WorkspaceWalker.EnumerateFiles(root, "*.cs", recursive: true,
				(ref System.IO.Enumeration.FileSystemEntry directory) => listing.IsPruned(WorkspaceWalker.RelativeParent(ref directory), directory.FileName));
			
			foreach(var file in files) {
				
				cancellationToken.ThrowIfCancellationRequested();
				
				if(timedOut = OutOfTime())
					break;
				
				var directory = Path.GetDirectoryName(file)!;
				
				if(!owners.TryGetValue(directory, out var owner))
					owners[directory] = owner = SolutionSet.Above(file, root, rules, out _) is { } above ? Path.GetFullPath(above) : null;
				
				if(owner is null || skip.Contains(owner) || !boundary.IsPathAllowed(file))
					continue;
				
				try {
					
					// The encoding pass of a large file is held to the budget and the call's token too.
					using var reader = FileReader.OpenLines(file, () => { cancellationToken.ThrowIfCancellationRequested(); return OutOfTime(); });
					
					if(reader.LooksBinary())
						continue;
					
					while(reader.Read(out var line)) {
						
						if((reader.LineNumber & 0xFFF) == 0) {
							
							cancellationToken.ThrowIfCancellationRequested();
							
							if(timedOut = OutOfTime())
								break;
						}
						
						if(!MentionsAny(line, names))
							continue;
						
						hits.Add(owner);
						skip.Add(owner);
						break;
					}
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					// A file that cannot be read, or holds a line past the limit, was not searched.
					unread++;
				}
				
				if(timedOut)
					break;
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			// The walk itself failed part way: what it did not list was not read.
			unread++;
		}
		
		// Why not everything was searched, in the answer's words: the time running out and a file
		// that cannot be read are two things, and a retry helps for neither in the same way.
		var cutShort = (timedOut, unread) switch {
			
			(true, > 0)  => $"the {MentionBudget.TotalSeconds:N0} seconds it is given ran out, and {unread} file(s) or directories could not be read",
			(true, _)    => $"the {MentionBudget.TotalSeconds:N0} seconds it is given ran out",
			(false, > 0) => $"{unread} file(s) or directories could not be read",
			_            => null,
		};
		
		return ([..hits.Order(StringComparer.OrdinalIgnoreCase)], cutShort);
	}
	
	// Whether a line holds one of the names as a whole word.
	static bool MentionsAny(ReadOnlySpan<char> line, IReadOnlyCollection<string> names)
	{
		foreach(var name in names)
			if(MentionsWord(line, name))
				
				return true;
		
		return false;
	}
	
	// Whether a line holds a name with no identifier character on either side of it.
	static bool MentionsWord(ReadOnlySpan<char> line, string name)
	{
		if(name.Length == 0)
			
			return false;
		
		for(var from = 0; from <= line.Length - name.Length; ) {
			
			var found = line[from..].IndexOf(name, StringComparison.Ordinal);
			
			if(found < 0)
				
				return false;
			
			var at     = from + found;
			var before = at == 0 || !IsIdentifierPart(line[at - 1]);
			var after  = at + name.Length == line.Length || !IsIdentifierPart(line[at + name.Length]);
			
			if(before && after)
				
				return true;
			
			from = at + 1;
		}
		
		return false;
		
		static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
	}
	
	/// <summary>
	///     Says in the answer where a search or a change stopped, for a tool whose answer is only
	///     as wide as its workspace (#501): the references, callers and implementations of a symbol,
	///     a rename, a signature change. In a session whose root is a solution set two things can
	///     be outside it. The symbol's project can be part of other solutions than the one the
	///     call is answered from, and code there that uses the symbol is in no answer from here.
	///     A loaded solution is asked whether it holds the project; for one that is not loaded, its
	///     solution file is read, with nothing loaded, so one that uses the project without listing
	///     it is not seen until it is loaded, which the note says (#551). That a call which landed
	///     by the symbol's name searched only the loaded solutions is said where it landed
	///     (<c>ResolveSymbolInSetAsync</c>), for every tool. Joined to the answer's caution,
	///     whatever else that says; nothing is said where it does not apply.
	/// </summary>
	protected void NoteSolutionEdge(string projectPath, bool changes = false)
	{
		try {
			
			// A project that is a workspace of its own below a solution that does not hold it
			// (#693): the answer is that project's and its references', and reads as the solution's.
			if(workspace.Resolve(projectPath) is (var alone, not ResolutionKind.Solution and not ResolutionKind.SolutionSet and not ResolutionKind.Adhoc)
				&& alone.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
				&& workspace.SolutionAboveWithout(alone) is { } above)
				activeScope.Value?.AddCaution(changes
					? $"{Path.GetFileName(alone)} is loaded apart from {Path.GetFileName(above)}, the solution above it: this change is made in the projects it is loaded with, and not in the rest of that solution."
					: $"{Path.GetFileName(alone)} is loaded apart from {Path.GetFileName(above)}, the solution above it: the search covers the projects it is loaded with, and not the rest of that solution.");
			
			// A search that goes on in the other solutions (#555) says per solution what it did.
			if(workspace.SolutionSetRoot is not { } root || CallLanding.Current is not { Solution: { } solution, AllSolutions: false } landing)
				
				return;
			
			var here  = Path.GetRelativePath(root, solution);
			
			// Named, since a call that asks several names joins the notes of all of them.
			var asked = landing.Symbol is { } symbol ? $"'{symbol}'" : "the symbol";
			
			if(workspace.Resolve(projectPath) is not (var project, not ResolutionKind.Solution and not ResolutionKind.SolutionSet) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
				
				return;
			
			// A loaded solution is asked whether its workspace holds the project (#551): a consumer that pulls a
			// shared project in through a ProjectReference, behind a props file or not, does not list it in its
			// solution file, and the files alone named three solutions for a library some twelve consume. The
			// solution files are read for the solutions that are not loaded, the only source there is for them.
			// A loaded solution that does not hold the project is still named when its file lists it: MSBuild may
			// have failed on that project there. Holds is false for a solution that is not loaded, so each member
			// is asked once and cannot fall between the two lists while it is being loaded.
			var held   = new List<string>();
			var listed = new List<string>();
			
			foreach(var member in workspace.SolutionSetMembers()) {
				
				if(SecurityBoundary.PathComparer.Equals(member, solution))
					continue;
				
				if(workspace.Holds(member, project))
					held.Add(Path.GetRelativePath(root, member));
				
				else if(workspace.ProjectsListedBy(member).Contains(project, SecurityBoundary.PathComparer))
					listed.Add(Path.GetRelativePath(root, member));
			}
			
			if(held.Count == 0 && listed.Count == 0)
				
				return;
			
			var named = Path.GetFileName(project);
			var parts = new List<string>(2);
			
			if(held.Count > 0)
				parts.Add($"{string.Join(", ", held)} (loaded, and holding it)");
			
			if(listed.Count > 0)
				parts.Add($"{string.Join(", ", listed)} (going by the solution files; a solution not loaded that uses the project without listing it is only seen once it is loaded)");
			
			var also = string.Join(", and ", parts);
			
			activeScope.Value?.AddCaution(changes
				? $"This change to {asked} is made in {here} only. {named} is also a project of {also}: code there that uses the symbol is not changed, and may no longer compile once this is applied."
				: $"The search for {asked} covers {here} only. {named} is also a project of {also}: uses there are not in this answer. Ask again with allSolutions: true to search them too, or with one of them as projectPath.");
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			// A note on an answer the call already has: it must not fail the call.
			logger.LogInfo("NoteSolutionEdge", $"{ex.GetType().Name}: {ex.Message}");
		}
	}

	/// <summary>
	///     Settles a project file named outright on its own solution, in a session whose root is a
	///     solution set (#501): the one above it, loaded if it is not. A project file can be part
	///     of several loaded solutions, and the index would answer it from whichever was loaded
	///     last, so the same call gave another answer after an unrelated load. Its own solution is
	///     the one the file system names, and where a path to the project alone loads it anyway
	///     when nothing is loaded. Nothing is settled where the project has no solution above it,
	///     or that solution does not hold it: the index answers then, as before.
	/// </summary>
	protected void LandProjectInOwnSolution(string projectPath)
	{
		try {
			
			if(workspace.SolutionSetRoot is not { } root || CallLanding.Current is not { Solution: null } landing)
				
				return;
			
			if(workspace.Resolve(projectPath) is not (var project, not ResolutionKind.Solution and not ResolutionKind.SolutionSet and not ResolutionKind.Adhoc)
				|| !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
				|| !SecurityBoundary.StartsWithPath(project, root)
				|| SolutionSet.Above(project, root, IgnoreRules.ForRoot(root, logger), out _) is not { } own)
				
				return;
			
			own = Path.GetFullPath(own);
			
			ResolveWithRetry("LandProjectInOwnSolution", () => workspace.GetSolution(own));
			
			// The solution alone, and not the root paths are relative to: a call that names a
			// path takes and reports paths relative to what it named, as always.
			if(workspace.Holds(own, project))
				landing.Solution = own;
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			// The tool's own resolution guard reports a path or a load that fails.
			logger.LogInfo("LandProjectInOwnSolution", $"{ex.GetType().Name}: {ex.Message}");
		}
	}
	
	/// <summary>One declaration of a looked-up name, and the file of the project that declares it.</summary>
	sealed record DeclaringProject(string Project, ISymbol Symbol);
	
	string PickProject(DeclaringProject declaring)
	{
		activeScope.Value?.Record($"→ {Path.GetFileName(declaring.Project)}");
		
		return declaring.Project;
	}
	
	/// <summary>
	///     The projects of the solution a resolved <paramref name="projectPath"/> stands for that
	///     declare the name, one entry per project; <see langword="null"/> when the path is not a
	///     solution, when the workspace has no project files to tell projects by (an adhoc
	///     workspace), or when the lookup fails — the tool's own resolution guard then reports the
	///     fault through its structured mapping. A cancelled call is not such a failure.
	/// </summary>
	async Task<(DeclaringProject[] Candidates, string RootPath)?> DeclaringProjectsOfAsync(string projectPath, string symbolName, string? containingType, SymbolSought sought, bool indexOnly, CancellationToken cancellationToken)
	{
		try {
			
			if(ResolvedSolutionPath(projectPath) is null)
				
				return null;
			
			var solution = ResolveWithRetry("ResolveSymbolProjectArg", () => workspace.GetSolution(projectPath));
			
			if(solution.Projects.Any(project => project.FilePath is null))
				
				return null;
			
			var declared = await DeclaringProjectsAsync(solution, symbolName, containingType, sought, cancellationToken);
			
			// Not in the declaration index, the name may still be a symbol: one of a referenced
			// assembly (IDisposable, for its implementations), which is the same symbol from every
			// project that can see it, or one the index does not list by that name.
			if(declared.Length == 0 && !indexOnly)
				declared = await ProjectsResolvingAsync(solution, symbolName, containingType, sought, cancellationToken);
			
			return (declared, workspace.GetRootPath(projectPath));
		}
		catch(Exception ex) when(ex is not OperationCanceledException && !IsFatal(ex)) {
			
			logger.LogInfo("ResolveSymbolProjectArg", $"{ex.GetType().Name}: {ex.Message}");
			
			return null;
		}
	}
	
	/// <summary>
	///     Finds the source declarations of a name in a solution, through Roslyn's declaration
	///     index, which needs no compilation of every project: inside
	///     <paramref name="containingType"/> when one is given, and of the kind the tool is after
	///     (<see cref="SymbolSought"/>). The targets of a multi-targeted project are one project
	///     here: one project file.
	/// </summary>
	static async Task<DeclaringProject[]> DeclaringProjectsAsync(Solution solution, string symbolName, string? containingType, SymbolSought sought, CancellationToken cancellationToken)
	{
		ISymbol[] found = [..
			(await SymbolFinder.FindSourceDeclarationsAsync(solution, SimpleNameOf(symbolName), ignoreCase: false, cancellationToken))
				.Where(symbol => symbol.Kind != SymbolKind.Namespace)
		];
		
		// A qualified name must match as one. Where it matches nothing here — a type of a
		// referenced assembly (System.Threading.Timer, beside a Timer in source), a form the
		// display string does not reproduce, a namespace mistyped — there is no source
		// declaration of that name, and the caller's fallback asks each compilation, which reads
		// a name exactly as the tool itself will. Keeping the matches of the last part instead
		// would hand the call to a declaration it did not name.
		found = [..found.Where(symbol => IsNamed(symbol, symbolName))];
		
		if(containingType is not null)
			found = [..found.Where(symbol => symbol.ContainingType is { } type && IsNamed(type, containingType))];
		
		found = sought switch {
			
			SymbolSought.Type   => [..found.OfType<INamedTypeSymbol>()],
			SymbolSought.Method => [..found.OfType<IMethodSymbol>()],
			SymbolSought.Member => [..found.Where(symbol => symbol is not INamedTypeSymbol)],
			SymbolSought.All    => found,
			
			// A type of the name before any member of it, and only without a containing type,
			// which a top-level type does not have.
			_ => containingType is null && found.Any(symbol => symbol is INamedTypeSymbol)
				? [..found.OfType<INamedTypeSymbol>()]
				: found,
		};
		
		// An exact qualified name picks its own symbol over those it is only the end of: the qualifiedName
		// an ambiguity answer hands out (Lib.Options) must pick that candidate, not Contoso.Lib.Options too.
		// After the kind is settled, so that an exact match of a kind the tool does not want (a property
		// Lib.Options, for a type tool) does not push out the suffix match it does.
		found = ExactFirst(found, symbolName, symbol => symbol);
		
		if(containingType is not null)
			found = ExactFirst(found, containingType, symbol => symbol.ContainingType!);
		
		var byProject = new List<DeclaringProject>();
		
		foreach(var symbol in found) {
			
			if(solution.GetProject(symbol.ContainingAssembly, cancellationToken)?.FilePath is not { } file)
				continue;
			
			if(!byProject.Any(taken => SecurityBoundary.PathComparer.Equals(taken.Project, file)))
				byProject.Add(new DeclaringProject(file, symbol));
		}
		
		return [..byProject];
	}
	
	/// <summary>
	///     The projects whose compilation resolves the name, for a name the declaration index does
	///     not have; empty when none does. The projects whose own assembly declares the symbol
	///     come before one that merely sees it: a constructor or an explicit interface
	///     implementation is in the index under another name, and its declaring project is the
	///     one a tool can read its source from. Compiles every project, to find each that declares
	///     the name, and stops early only for a symbol of a referenced assembly whose containing
	///     type, if one was given, is no type in source either; that is what a name outside the
	///     index costs here, a misspelled one included.
	/// </summary>
	static async Task<DeclaringProject[]> ProjectsResolvingAsync(Solution solution, string symbolName, string? containingType, SymbolSought sought, CancellationToken cancellationToken)
	{
		var declaring = new List<DeclaringProject>();
		
		DeclaringProject? seeing = null;
		
		// Whether a symbol of a referenced assembly ends the search (see below). The index is
		// asked once. It costs no compilation the loop would not do: where it finds the name it
		// may compile the projects that hold it, and those are compiled below in any case.
		var typeInSource = containingType is not null
			&& (await SymbolFinder.FindSourceDeclarationsAsync(solution, SimpleNameOf(containingType), ignoreCase: false, cancellationToken)).Any(symbol => symbol is INamedTypeSymbol)
		;
		
		foreach(var project in solution.Projects.DistinctBy(candidate => candidate.FilePath, SecurityBoundary.PathComparer)) {
			
			if(project.FilePath is not { } file || await project.GetCompilationAsync(cancellationToken) is not { } compilation)
				continue;
			
			// Read as the tool itself reads the name in one compilation, and of the kind it is
			// after: a type-first answer would hide a member of the same name from a tool that
			// wants the member (a constructor named as its type, for the call graph).
			var symbol = sought switch {
				
				SymbolSought.Type   => FindSymbol(compilation, symbolName, containingType) as INamedTypeSymbol,
				SymbolSought.Method => FindSymbols(compilation, symbolName, containingType).FirstOrDefault(candidate => candidate is IMethodSymbol),
				SymbolSought.Member => FindSymbols(compilation, symbolName, containingType).FirstOrDefault(candidate => candidate is not INamedTypeSymbol),
				
				// Any and All alike: nothing of the name is in the index here, type or member,
				// so there is no member for a type-first answer to hide.
				_                   => FindSymbol(compilation, symbolName, containingType),
			};
			
			if(symbol is null)
				continue;
			
			// A symbol of a referenced assembly: no project declares it, and every project that
			// sees it sees it alike, so the first one stands for all. Asked for by its own name
			// (IDisposable), that ends the search: a source type of the name would have been in
			// the index. Asked for inside a containing type, another project may still declare a
			// type of that name with such a member in source (a constructor, which the index
			// lists under another name), and that is then what was asked for, whichever project
			// comes first. So the search goes on only where a type of that name is in source at
			// all; for a member of a framework type (WriteLine in Console) it ends here too.
			if(!symbol.Locations.Any(location => location.IsInSource)) {
				
				if(!typeInSource && declaring.Count == 0)
					
					return [new DeclaringProject(file, symbol)];
				
				seeing ??= new DeclaringProject(file, symbol);
				continue;
			}
			
			if(SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly))
				declaring.Add(new DeclaringProject(file, symbol));
			else
				seeing ??= new DeclaringProject(file, symbol);
		}
		
		// Every project that declares it, for the caller to tell one from several: here too a
		// project is never preferred. One that only sees it stands in when none declares it.
		return declaring.Count > 0 ? [..declaring] : seeing is not null ? [seeing] : [];
	}
	
	// Namespaces, containing types and the name, without type arguments: the form a qualified name
	// is given in once its generic arity is dropped (Ns.Outer`1 → Ns.Outer).
	static readonly SymbolDisplayFormat QualifiedName = new(
		typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
		genericsOptions:        SymbolDisplayGenericsOptions.None,
		memberOptions:          SymbolDisplayMemberOptions.IncludeContainingType)
	;
	
	/// <summary>
	///     Whether a symbol answers to a name as a caller gives it: the simple name, or a qualified
	///     one, whole or from any of its dots on (<c>Outer.Inner</c> for <c>Ns.Outer.Inner</c>). A
	///     generic arity in the given name is ignored.
	/// </summary>
	static bool IsNamed(ISymbol symbol, string given)
	{
		var name = WithoutArity(given);
		
		// A leading dot is part of a name (.ctor), not a qualifier.
		if(name.LastIndexOf('.') <= 0)
			
			return symbol.Name == name;
		
		var qualified = symbol.ToDisplayString(QualifiedName);
		
		return qualified == name || qualified.EndsWith("." + name, StringComparison.Ordinal);
	}
	
	/// <summary>
	///     <paramref name="named"/>, narrowed to the symbols whose qualified name (that of <paramref name="by"/>)
	///     is <paramref name="given"/> as a whole, when there are any (#552 review). <see cref="IsNamed"/> lets a
	///     qualified name match from any of its dots on, so that <c>Outer.Inner</c> finds <c>Ns.Outer.Inner</c>;
	///     but a name that is some symbol's whole name means that one, and not the others it is the end of. A
	///     name without a qualifier is left as it matched.
	/// </summary>
	static T[] ExactFirst<T>(T[] named, string given, Func<T, ISymbol> by)
	{
		var plain = WithoutArity(given);
		
		if(plain.LastIndexOf('.') <= 0)
			
			return named;
		
		T[] exact = [..named.Where(item => by(item).ToDisplayString(QualifiedName) == plain)];
		
		return exact.Length > 0 ? exact : named;
	}
	
	/// <summary>
	///     A name and the type it is asked in, where the name names that type too (#687):
	///     <c>Type.Member</c> with <c>containingType: "Type"</c> is the member <c>Member</c> of
	///     <c>Type</c>, not a member called <c>Type.Member</c> of it. Agents give both when a call
	///     names several members and one of them with its type, and the lookup, which takes a name
	///     inside a containing type for a simple one, answered "not found" with the very member
	///     among its near matches. The name's qualifier must agree with the type, one being the
	///     other or its ending at a dot; the more qualified of the two is the type. A qualifier that
	///     names another type is left as it is: that call asks for something there is not.
	///     <para>
	///         One reading is given up for it: an explicit interface implementation named by its
	///         metadata name (<c>IFoo.Bar</c>) inside a type that is itself called <c>IFoo</c>, or
	///         whose qualified name ends in the interface's. Two types of one name, one
	///         implementing the other explicitly, are rarer than a member named with its type.
	///     </para>
	/// </summary>
	protected static (string Name, string? ContainingType) WithoutRepeatedType(string name, string? containingType)
	{
		if(string.IsNullOrEmpty(containingType))
			
			return (name, containingType);
		
		// The last dot outside type arguments, and not the one a constructor's name begins with.
		var end   = name.EndsWith("..ctor", StringComparison.Ordinal) ? name.Length - ".ctor".Length : name.EndsWith("..cctor", StringComparison.Ordinal) ? name.Length - ".cctor".Length : name.Length;
		var dot   = -1;
		var depth = 0;
		
		for(var at = 0; at < end; at++)
			switch(name[at]) {
				case '<': depth++; break;
				case '>': depth--; break;
				case '.' when depth == 0: dot = at; break;
			}
		
		if(end < name.Length)
			dot = end - 1;
		
		if(dot <= 0 || dot == name.Length - 1)
			
			return (name, containingType);
		
		var qualifier = name[..dot];
		
		// Compared without type arguments and arities, as the lookups compare a type's name:
		// Repo<T>.Save in Repo is one type said two ways.
		static string Bare(string type)
		{
			var plain = WithoutArity(type);
			
			if(!plain.Contains('<'))
				
				return plain;
			
			var bare  = new System.Text.StringBuilder(plain.Length);
			var depth = 0;
			
			foreach(var c in plain)
				switch(c) {
					case '<': depth++; break;
					case '>': depth--; break;
					default:
						if(depth == 0)
							bare.Append(c);
						break;
				}
			
			return bare.ToString();
		}
		
		static bool Ends(string longer, string shorter) =>
			longer.Length > shorter.Length && longer.EndsWith(shorter, StringComparison.Ordinal) && longer[longer.Length - shorter.Length - 1] == '.';
		
		var (asked, within) = (Bare(qualifier), Bare(containingType));
		
		if(asked == within || Ends(within, asked))
			
			return (name[(dot + 1)..], containingType);
		
		return Ends(asked, within) ? (name[(dot + 1)..], qualifier) : (name, containingType);
	}
	
	/// <summary>The last part of a possibly qualified or generic metadata name: <c>Ns.Outer`1</c> → <c>Outer</c>.</summary>
	static string SimpleNameOf(string name)
	{
		var plain = WithoutArity(name);
		
		// A leading dot is a name of its own (.ctor), not a qualifier.
		var dot = plain.LastIndexOf('.');
		
		return dot <= 0 ? plain : plain[(dot + 1)..];
	}
	
	/// <summary>A metadata name without its generic arities: <c>Ns.Outer`1.Inner`2</c> → <c>Ns.Outer.Inner</c>.</summary>
	static string WithoutArity(string name)
	{
		var tick = name.IndexOf('`');
		
		if(tick < 0)
			
			return name;
		
		var plain = new System.Text.StringBuilder(name.Length);
		
		for(var i = 0; i < name.Length; i++) {
			
			if(name[i] != '`') {
				
				plain.Append(name[i]);
				continue;
			}
			
			while(i + 1 < name.Length && char.IsAsciiDigit(name[i + 1]))
				i++;
		}
		
		return plain.ToString();
	}
	
	/// <summary>
	///     The failure for a name declared in several projects of a solution: one candidate per
	///     project, each with what to pass back to pick it without leaving the solution (#552). A
	///     candidate's project file as projectPath would be answered from the solution above that
	///     project (#542), which for a shared library is its own solution and not the one asked about:
	///     another load, and an answer without the consumers the caller was after. The qualified name
	///     (or containing type) with the same projectPath keeps the call where it is; where two
	///     candidates share their qualified name (one file linked into two projects), only their
	///     position tells them apart. In a solution set, <paramref name="solutions"/> gives each
	///     candidate the loaded solution it was found in, which is then the projectPath to pass.
	/// </summary>
	static AmbiguousSymbolResult AmbiguousProjectError(DeclaringProject[] candidates, string symbolName, string rootPath, string within = "the solution", string[]? solutions = null)
	{
		var named = AmbiguousSymbolError([..candidates.Select(candidate => candidate.Symbol)], symbolName, rootPath);
		
		SymbolCandidate[] listed = [..named.Candidates.Select((candidate, index) => candidate with { Project = candidates[index].Project, Solution = solutions?[index] })];
		
		var where = solutions is null
			? "the same projectPath"
			: "the candidate's solution as projectPath"
		;
		
		// A constructor has no qualifiedName and is named by its containingType, which is qualified: two
		// constructors of one type in two projects are alike all the same. In a solution set the solution is
		// part of what picks a candidate, so two of one name in two solutions are not alike (null elsewhere).
		var alike = listed.GroupBy(candidate => (candidate.Solution, candidate.QualifiedName ?? $"{candidate.ContainingType}..ctor")).Any(group => group.Count() > 1)
			? " Candidates with the same name cannot be told apart by it: pick one by filePath and line, where the tool takes them."
			: ""
		;
		
		return new AmbiguousSymbolResult(
			$"'{symbolName}' is declared in {candidates.Length} projects of {within}.",
			listed,
			$"Re-call with {where} and one candidate's qualifiedName as the name (or its containingType, for a member), " +
			"or its filePath and line where the tool takes them: the call then stays in that solution. A candidate's project as projectPath " +
			"is answered from the solution above that project, which may be another one." + alike + " " +
			"If the user's intent is not clear from the conversation, ask them which candidate they meant.");
	}
	
	/// <summary>What a list of names says when the call asked for a search across solutions, which a list does not make (#649).</summary>
	protected const string AllSolutionsNotForList =
		"allSolutions does not apply to a list of names: each name was searched in the one solution it was found in. Ask a name alone with allSolutions: true."
	;
	
	/// <summary>The parameter text for a <c>symbolName</c> that may hold several names (#459).</summary>
	protected const string SeveralNamesDescription =
		" Several names in one call: separate them with '|' or ',' (e.g. 'InvalidateFile|RequestReload'); each is looked up on its own and gets its own result or error."
	;
	
	/// <summary>
	///     The names in a <c>symbolName</c> argument (#459). Agents ask about several symbols at once:
	///     nearly every symbol lookup in the logs was a text search for names joined by <c>|</c>,
	///     because the tools that know symbols took one name a call. So a name list is split at
	///     <c>|</c>, which is what they already write, and at a comma that is not between angle
	///     brackets (<c>Dictionary&lt;TKey, TValue&gt;</c> is one name). Order kept, repeats dropped.
	/// </summary>
	protected static string[] SplitSymbolNames(string symbolName)
	{
		var names = new List<string>();
		var depth = 0;
		var start = 0;
		
		for(var index = 0; index <= symbolName.Length; index++) {
			
			var c = index < symbolName.Length ? symbolName[index] : '|';
			
			if(c == '<')
				depth++;
			else if(c == '>' && depth > 0)
				depth--;
			
			if(c != '|' && (c != ',' || depth > 0))
				continue;
			
			if(symbolName[start..index].Trim() is { Length: > 0 } name) {
				
				// The chat prefix a client puts before a symbol it was shown comes once per name, and
				// the tools take it off the argument's start alone.
				if(HasChatSymbolRefPrefix(name, out var bare) && bare.Length > 0)
					name = bare;
				
				if(!names.Contains(name))
					names.Add(name);
			}
			
			start = index + 1;
		}
		
		return [..names];
	}

}
