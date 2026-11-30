using System.Diagnostics;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;

namespace RoslynMcp.Tools;

// One search across the solutions of a set that hold a symbol's project (#555).
internal abstract partial class RoslynMcpTool
{
	protected const string AllSolutionsDescription =
		"In a session whose root holds several solutions: true also searches the other solutions that hold the symbol's project, " +
		"one after another, and answers once for all of them, each place listed once. A solution that is not loaded is loaded for " +
		"the search when its project files name the project and its source mentions the symbol's name, and is unloaded again unless " +
		"the server has a place free for it. The answer's solutions[] says what was done with each: searched, skipped and why, " +
		"failed, or not reached. Slow: every load is a design-time build. Default: false.";
	
	protected const string MaxSecondsDescription =
		"With allSolutions: how many seconds the search across the other solutions may take before no further solution is started " +
		"(1 to 600); the first is always started. A solution not reached is named in solutions[]; asking again gets further when the server kept what it loaded. Default: 60.";
	
	/// <summary>
	///     The root the places of a call are reported against: the root of the set for a search
	///     across solutions, whatever the call named, since a place in another solution has no
	///     path below the one the call was answered from.
	/// </summary>
	protected string ReportRootFor(bool allSolutions, string rootPath)
		=> allSolutions && workspace.SolutionSetRoot is { } root ? root : rootPath
	;
	
	/// <summary>
	///     The places of the solution a call was answered from and of the others, each once, in an
	///     answer's order, and for each file the solutions it was seen from where that is not all
	///     of them. <paramref name="across"/> names the call's own solution first in its report.
	/// </summary>
	protected static (SourcePlace[] Places, Dictionary<string, string[]> SeenFrom) Merge(SourcePlace[] here, Across<SourcePlace> across)
	{
		if(across.Report.Length == 0)
			
			return (here, []);
		
		var perFile = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		
		void Seen(string solution, SourcePlace[] places)
		{
			foreach(var file in places.Select(place => place.File).Distinct(StringComparer.Ordinal)) {
				
				if(!perFile.TryGetValue(file, out var from))
					perFile[file] = from = [];
				
				from.Add(solution);
			}
		}
		
		Seen(across.Report[0].Solution, here);
		
		foreach(var found in across.Found)
			Seen(found.Solution, found.Items);
		
		var searched = 1 + across.Found.Length;
		
		return (
			SourcePlace.Sorted([..here, ..across.Found.SelectMany(found => found.Items)]),
			perFile.Where(entry => entry.Value.Count < searched).ToDictionary(entry => entry.Key, entry => entry.Value.ToArray(), StringComparer.Ordinal));
	}
	
	/// <summary>A page of merged places as an answer lists them, each file with the solutions it was seen from where <see cref="Merge"/> kept them.</summary>
	protected static SearchFileGroup[] GroupAcross(IReadOnlyList<SourcePlace> page, Dictionary<string, string[]> seenFrom)
		=> [..SourcePlace.Group(page, sayDeclares: false).Select(group => seenFrom.TryGetValue(group.File, out var from) ? group with { Solutions = from } : group)]
	;
	
	/// <summary>What an answer across solutions says in place of a page token.</summary>
	protected const string AcrossPagingHint =
		"A search across solutions has no page token: for the next places pass skip with the same arguments, which runs the search again " +
		"(a solution the server kept loaded answers at once), or ask one solution alone with it as projectPath.";
	
	// Members the language calls without their name being written: foreach, await, using, a
	// deconstruction, a collection initializer, a query expression, fixed, an index or a range,
	// an interpolated string handed to a handler. A member of one of these names is often called
	// by its name too; taking it for unwritten costs loads, and never a use.
	static readonly HashSet<string> CalledByPattern = new(StringComparer.Ordinal) {
		"GetEnumerator", "GetAsyncEnumerator", "MoveNext", "MoveNextAsync", "Current", "GetAwaiter", "GetResult", "IsCompleted",
		"Deconstruct", "Dispose", "DisposeAsync", "Add",
		"Select", "SelectMany", "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "GroupBy", "Join", "GroupJoin", "Cast",
		"GetPinnableReference", "Slice", "Length", "Count", "AppendLiteral", "AppendFormatted",
	};
	
	// A project, props or targets file name as a project file's text holds it: the last part of
	// a path, whatever the path is written with ($(MSBuildThisFileDirectory)../Lib/Lib.csproj).
	// It stops at what ends a path in MSBuild's text, a blank and a parenthesis included, since
	// a condition holds several paths with only those between them. So a file name that has one
	// of those characters itself is cut short ('My Lib.csproj' is read as 'Lib.csproj'), and is
	// looked for in the text as a whole instead: see IsUnreadable.
	static readonly System.Text.RegularExpressions.Regex ProjectFileName = new(
		@"[^\\/""'<>;()\s]+\.(?:csproj|props|targets)",
		System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
	
	// Whether ProjectFileName cannot read a file name off a text: it does not read the name
	// itself back whole (the name has a character the pattern stops at, of which a blank is
	// one of many: every Unicode space is), or XML writes the name another way. Asked of the
	// pattern, so that the two cannot come apart. Such a name is found by searching the text
	// for the whole name.
	static bool IsUnreadable(string name)
		=> ProjectFileName.Match(name) is not { Success: true } read || read.Length != name.Length || name.Contains('&')
	;
	
	// What the search of a solution that was started is given at least, whatever is left of the call's time.
	static readonly TimeSpan StartedGrace = TimeSpan.FromSeconds(10);
	
	/// <summary>What a search across solutions found in one of them, named as the report names it.</summary>
	protected sealed record FoundIn<T>(string Solution, T[] Items);
	
	/// <summary>
	///     The outcome of a search across solutions: what each other solution added, what was done
	///     with every solution of the set that came into question (empty where the search did not
	///     apply at all), and what the answer has to say about it: why it did not apply, or that
	///     the choice of solutions was made from files not all read.
	/// </summary>
	protected sealed record Across<T>(FoundIn<T>[] Found, SolutionSearched[] Report, string? Note)
	{
		public static Across<T> None(string why) => new([], [], why);
		
		/// <summary>Whether the other solutions were searched at all; the answer is that of one solution otherwise.</summary>
		public bool Applied => Report.Length > 0;
		
		/// <summary>The report with what the call's own solution found, which the search of the others does not know.</summary>
		public SolutionSearched[] ReportWith(int foundHere) => [Report[0] with { Found = foundHere }, ..Report[1..]];
	}
	
	/// <summary>
	///     Searches the other solutions of the session's set that hold the project
	///     <paramref name="symbols"/> are declared in, one after another, with
	///     <paramref name="search"/>, which is handed the same symbols as each solution has them.
	///     <para>
	///         Which solutions is decided without loading any. A loaded one says whether it holds
	///         the project. One that is not loaded is taken when its solution file lists the
	///         project or a project, props or targets file of it names the project's file
	///         (<see cref="SolutionsNamingProject"/>), and when its source mentions the symbol's
	///         name: loading the twelve consumers of a library for a type three of them use is
	///         what made #501 leave this out. Both are text, so each can be wrong in one
	///         direction, and the report says for every solution what was decided and why: one
	///         that mentions the name without naming the project is listed as skipped, with the
	///         way to search it.
	///     </para>
	///     <para>
	///         A symbol is found again in another solution by its documentation id in the project
	///         of the same file. That leaves out what has none (a local, a parameter), which is
	///         used in its own member only, and a symbol of a referenced assembly, which every
	///         solution holds.
	///     </para>
	///     <para>
	///         <paramref name="alsoNamed"/> are further names whose mention makes a solution worth
	///         loading: for a search of implementations, the types the call's own solution found,
	///         since a type that derives from one of them implements the symbol without writing
	///         its name.
	///     </para>
	///     <para>
	///         The time limit is looked at before each solution but the first, which is always
	///         started, so that every call gets somewhere: a load is not interrupted, since
	///         the design-time build it waits for takes no token. The search of a solution that
	///         was started gets what is left of the time and ten seconds at least: a solution that
	///         was loaded and then not searched was paid for with nothing to show, and where the
	///         server has no place to keep it, the next call would pay the same again.
	///     </para>
	/// </summary>
	protected async Task<Across<T>> SearchOtherSolutionsAsync<T>(
		ISymbol[] symbols,
		Solution home,
		Func<ISymbol[], Solution, CancellationToken, Task<T[]>> search,
		int maxSeconds,
		IProgress<ProgressNotificationValue>? progress,
		CancellationToken cancellationToken,
		IEnumerable<string>? alsoNamed = null)
	{
		// Said where the switch was set and did nothing inside a set: the places are reported
		// against the set's root all the same (ReportRootFor).
		const string RootNote = " Paths in this answer are relative to the root of the set.";
		
		if(workspace.SolutionSetRoot is not { } root || workspace.SolutionSetContext(root) is not { } set)
			
			return Across<T>.None("allSolutions applies in a session whose root holds several solutions; this one has a single workspace, which was searched.");
		
		if((CallLanding.Current?.Solution ?? home.FilePath) is not { } here)
			
			return Across<T>.None("allSolutions was not applied: the call was not answered from a solution of the set." + RootNote);
		
		// What to look for elsewhere: the documentation id of each symbol, and the one project
		// file all of them are declared in.
		var ids      = new List<string>();
		var projects = new HashSet<string>(SecurityBoundary.PathComparer);
		var names    = new HashSet<string>(StringComparer.Ordinal);
		
		foreach(var symbol in symbols) {
			
			// A namespace is in no one assembly, and so in no one project.
			if(symbol.ContainingAssembly is not { } assembly
				|| DocumentationCommentId.CreateDeclarationId(symbol) is not { } id
				|| home.GetProject(assembly)?.FilePath is not { } declaredIn)
				continue;
			
			ids.Add(id);
			projects.Add(Path.GetFullPath(declaredIn));
			
			// A constructor is written with its type's name, and an attribute without its suffix.
			var name = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ? symbol.ContainingType.Name : symbol.Name;
			
			names.Add(name);
			
			if(name.Length > "Attribute".Length && name.EndsWith("Attribute", StringComparison.Ordinal))
				names.Add(name[..^"Attribute".Length]);
		}
		
		// What a skipped solution is told it does not write: the symbol's own names. The names
		// added below are looked for too, and said as what they are.
		var asked = string.Join(" or ", names.Select(name => $"'{name}'"));
		
		if(alsoNamed is not null) {
			
			var own = names.Count;
			
			names.UnionWith(alsoNamed);
			
			if(names.Count > own)
				asked += $" or the name of one of the {names.Count - own} type(s) found to implement it";
		}
		
		// An operator, a conversion or an indexer is used without its name being written, and so
		// is a member the language calls by pattern (foreach, await, using, a deconstruction, a
		// collection initializer): a search of the source for the name says nothing about where
		// such a symbol is used.
		var unwritten = symbols.Any(symbol => symbol is IPropertySymbol { IsIndexer: true }
			or IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.ReducedExtension) }
			|| symbol is IMethodSymbol or IPropertySymbol && CalledByPattern.Contains(symbol.Name));
		
		if(ids.Count == 0)
			
			return Across<T>.None("allSolutions was not applied: the symbol is a local or a parameter, used in its own member only, or is declared in a referenced assembly and not in a project." + RootNote);
		
		if(projects.Count > 1)
			
			return Across<T>.None("allSolutions was not applied: the symbols of this name are declared in several projects. Name one with containingType, or with filePath and line." + RootNote);
		
		var project = projects.First();
		var named   = Path.GetFileName(project);
		var started = Stopwatch.GetTimestamp();
		var limit   = TimeSpan.FromSeconds(Math.Clamp(maxSeconds, 1, 600));
		
		string Relative(string path) => Path.GetRelativePath(root, path);
		
		// The solutions in question, in the order they are searched: the loaded ones that hold the
		// project, which cost a search and no load, then the ones to load.
		var loaded     = new List<string>();
		var notLoaded  = new List<string>();
		
		foreach(var member in workspace.SolutionSetMembers()) {
			
			if(SecurityBoundary.PathComparer.Equals(member, here))
				continue;
			
			if(workspace.Holds(member, project))
				loaded.Add(member);
			
			else if(!workspace.IsLoaded(member))
				notLoaded.Add(member);
		}
		
		var report  = new List<SolutionSearched>();
		var skipped = new List<SolutionSearched>();
		var toLoad  = new List<string>();
		var note   = (string?) null;
		
		if(notLoaded.Count > 0) {
			
			var (naming, namingCut) = SolutionsNamingProject(root, set.Boundary, project, cancellationToken);
			
			// Every solution that is not asked about is one the scan need not read.
			string[] apart = [..workspace.SolutionSetMembers().Except(notLoaded, SecurityBoundary.PathComparer)];
			
			// One pass for all the names: a pass per name was two seconds each at worst, and an
			// interface with sixty implementations is sixty names.
			var (hits, mentionCut) = SolutionsMentioning(root, set.Boundary, names, apart, cancellationToken);
			var mentioning         = new HashSet<string>(hits, SecurityBoundary.PathComparer);
			
			foreach(var member in notLoaded) {
				
				var listed   = workspace.ProjectsListedBy(member);
				var holds    = naming.Contains(member) || listed.Contains(project, SecurityBoundary.PathComparer);
				
				// The source of a solution was looked for below its directory. One that lists a
				// project from elsewhere has source there too, which the scan gave to the solution
				// above it, so for such a solution the scan proves nothing.
				var below    = Path.GetDirectoryName(member)!;
				var mentions = mentioning.Contains(member)
					|| listed.Any(other => !SecurityBoundary.PathComparer.Equals(other, project) && !SecurityBoundary.StartsWithPath(other, below));
				
				// A scan that did not read everything proves no absence: the solution is searched.
				// Nor does a name that source does not write.
				if((holds || namingCut is not null) && (mentions || mentionCut is not null || unwritten))
					toLoad.Add(member);
				
				else if(holds)
					// Not proof that it has no use: a use that does not write the name is not seen this way.
					skipped.Add(new(Relative(member), "skipped") { Reason = $"its project files name {named}, but no source file of it writes {asked}; a use that does not write the name (a target-typed new(), a type derived from an implementation in a solution not searched) is not seen this way, so pass it as projectPath to be sure" });
				
				else if(mentioning.Contains(member))
					skipped.Add(new(Relative(member), "skipped") { Reason = $"its source mentions {asked}, but neither its solution file nor a project, props or targets file of it names {named}; pass it as projectPath to search it" });
			}
			
			if((namingCut ?? mentionCut) is { } cutShort)
				note = $"Which of the solutions not loaded to search was decided from files that were not all read ({cutShort}), so the solutions in doubt were searched.";
		}
		
		string[] order = [..loaded, ..toLoad];
		var found      = new List<FoundIn<T>>();
		
		for(var index = 0; index < order.Length; index++) {
			
			cancellationToken.ThrowIfCancellationRequested();
			
			var member = order[index];
			var spent  = Stopwatch.GetElapsedTime(started);
			
			if(index > 0 && spent >= limit) {
				
				foreach(var late in order[index..])
					report.Add(new(Relative(late), "not reached") { Reason = $"the {limit.TotalSeconds:N0} seconds of maxSeconds ran out" });
				
				break;
			}
			
			progress?.Report(new() { Progress = index, Total = order.Length, Message = $"Searching {Relative(member)} ({index + 1} of {order.Length})" });
			
			var began = Stopwatch.GetTimestamp();
			
			try {
				
				using var borrowed = workspace.Borrow(member);
				
				var how = borrowed.Kind switch {
					
					WorkspaceManager.BorrowKind.Kept     => "for this search, and kept",
					WorkspaceManager.BorrowKind.Unloaded => "for this search, and unloaded again",
					_                                    => null,
				};
				
				// A multi-targeted project is one project per framework.
				Project[] there = [..borrowed.Solution.Projects.Where(candidate => candidate.FilePath is { } file && SecurityBoundary.PathComparer.Equals(Path.GetFullPath(file), project))];
				
				if(there.Length == 0) {
					
					report.Add(new(Relative(member), "skipped") { Loaded = how, Ms = Elapsed(began), Reason = $"it does not hold {named}" });
					
					continue;
				}
				
				using var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				
				var left    = limit - Stopwatch.GetElapsedTime(started);
				var granted = left > StartedGrace ? left : StartedGrace;
				
				timed.CancelAfter(granted);
				
				try {
					
					// The first framework that has the symbol: one declared inside #if is in some and
					// not in others. Only what the project itself declares counts: a referenced
					// assembly can declare a type of the same full name (an older package of the
					// library beside the project), and its uses are another symbol's.
					ISymbol[] same = [];
					var compiled   = false;
					
					foreach(var candidate in there) {
						
						if(await candidate.GetCompilationAsync(timed.Token) is not { } compilation)
							continue;
						
						compiled = true;
						
						same = [..
							ids.SelectMany(id => DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
								.Where(symbol => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly))
								.Distinct<ISymbol>(SymbolEqualityComparer.Default)
						];
						
						if(same.Length > 0)
							break;
					}
					
					if(same.Length == 0) {
						
						report.Add(new(Relative(member), "failed") { Loaded = how, Ms = Elapsed(began), Reason = compiled ? $"the symbol was not found in {named} as that solution has it" : $"{named} has no compilation there" });
						
						continue;
					}
					
					var items = await search(same, borrowed.Solution, timed.Token);
					
					found.Add(new(Relative(member), items));
					report.Add(new(Relative(member), "searched") {
						
						Loaded = how, Ms = Elapsed(began), Found = items.Length,
						
						// A project that lost its references is not seen to use the symbol at all (#550).
						Reason = borrowed.Healthy ? null : "its workspace loaded with problems, so uses there may be missing: roslyn_check_drift with it as projectPath says which",
					});
				}
				catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested) {
					
					report.Add(new(Relative(member), "not reached") { Loaded = how, Ms = Elapsed(began), Reason = $"its search was stopped after the {granted.TotalSeconds:N0} seconds that were left for it (what remained of maxSeconds, and {StartedGrace.TotalSeconds:N0} seconds at least)" });
				}
			}
			catch(Exception ex) when(ex is not OperationCanceledException && !IsFatal(ex)) {
				
				// One solution that does not load must not cost the answer of the others.
				logger.LogInfo("AcrossSolutions", $"{member}: {ex.GetType().Name}: {ex.Message}");
				report.Add(new(Relative(member), "failed") { Ms = Elapsed(began), Reason = $"{ex.GetType().Name}: {ex.Message}" });
			}
		}
		
		progress?.Report(new() { Progress = order.Length, Total = order.Length, Message = "Searched" });
		
		activeScope.Value?.Record($"across solutions: {found.Count} searched of {order.Length}, {skipped.Count + report.Count(entry => entry.State == "skipped")} skipped, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:N0} ms");
		
		// The call's own solution, then the others in the order they were taken, then the ones not taken.
		return new([..found], [new(Relative(here), "searched"), ..report, ..skipped], note);
		
		static long Elapsed(long began) => (long) Stopwatch.GetElapsedTime(began).TotalMilliseconds;
	}
	
	/// <summary>
	///     The solutions of the set that a project file is named in: by a project file of theirs,
	///     or by a props or targets file such a project file leads to. Text alone, and nothing is
	///     loaded or evaluated. A solution's own file is not enough: a consumer that pulls a
	///     shared project in through a <c>ProjectReference</c>, in its project file or behind a
	///     props file, does not list it (#551).
	///     <para>
	///         Followed by file name: a file that names the project hands its own name on, so a
	///         project that imports <c>Shared.props</c>, which references the project, counts,
	///         and so does a project that references a project that references it, however
	///         many steps that takes. A solution counts for
	///         a project file that lies below it and for one it lists from elsewhere. A
	///         <c>Directory.Build.props</c>, <c>Directory.Build.targets</c> or
	///         <c>Directory.Packages.props</c> is imported by no name, so one that names the
	///         project counts for every solution at or below its directory, and every project
	///         file there counts as naming it. A name in a comment
	///         or behind a condition counts too: too many solutions cost a load each, too few an
	///         answer that reads as complete.
	///     </para>
	///     <c>CutShort</c> is why not every file was read, or null when all were.
	/// </summary>
	(HashSet<string> Solutions, string? CutShort) SolutionsNamingProject(string root, SecurityBoundary boundary, string project, CancellationToken cancellationToken)
	{
		var started = Stopwatch.GetTimestamp();
		var listing = new SolutionSet.Listing(root, logger);
		var rules   = IgnoreRules.ForRoot(root, logger);
		var cut     = (string?) null;
		var unread  = 0;
		
		// Each file with the project, props and targets file names its text holds. Read off once:
		// the steps below are then lookups, where a search of every text for every name was the
		// product of the two for each step. The text is kept for the names the pattern cannot
		// read off (see IsUnreadable).
		var files   = new List<(string Path, HashSet<string> Names, string Text)>();
		
		void Cut(string why) => cut = cut is null ? why : $"{cut}, and {why}";
		
		try {
			
			foreach(var file in WorkspaceWalker.EnumerateFiles(root, ["*.csproj", "*.props", "*.targets"], recursive: true,
				(ref System.IO.Enumeration.FileSystemEntry directory) => listing.IsPruned(WorkspaceWalker.RelativeParent(ref directory), directory.FileName))) {
				
				cancellationToken.ThrowIfCancellationRequested();
				
				if(Stopwatch.GetElapsedTime(started) > MentionBudget) {
					
					Cut($"the {MentionBudget.TotalSeconds:N0} seconds it is given ran out");
					
					break;
				}
				
				if(!boundary.IsPathAllowed(file))
					continue;
				
				try {
					
					var text = FileReader.ReadAllText(file, FileReader.ConfigLimit);
					
					files.Add((file, new(ProjectFileName.Matches(text).Select(match => match.Value), StringComparer.OrdinalIgnoreCase), text));
				}
				catch(FileTooLargeException) {
					
					// Not a file a person wrote references into, and not counted as unread: one such
					// file under the root would put every answer in doubt, and so every solution
					// that mentions a name would be loaded, for good.
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					unread++;
				}
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			unread++;
		}
		
		if(unread > 0)
			Cut($"{unread} file(s) or directories could not be read");
		
		var carriers  = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFileName(project) };
		var naming    = new HashSet<string>(SecurityBoundary.PathComparer);
		var solutions = new HashSet<string>(SecurityBoundary.PathComparer);
		var members   = workspace.SolutionSetMembers();
		
		// The names handed on in the step before: only a file that holds one of them is new.
		List<string> fresh = [Path.GetFileName(project)];
		
		// A project file that holds the shared project: the solution above it does, and so does
		// whatever references this project in turn.
		void Holds(string path, List<string> next)
		{
			if(!naming.Add(path))
				
				return;
			
			if(SolutionSet.Above(path, root, rules, out _) is { } above)
				solutions.Add(Path.GetFullPath(above));
			
			if(carriers.Add(Path.GetFileName(path)))
				next.Add(Path.GetFileName(path));
		}
		
		// Ends by itself: a name is handed on once, when it is first added to the carriers, and
		// there are no more names than files.
		while(fresh.Count > 0) {
			
			cancellationToken.ThrowIfCancellationRequested();
			
			var next = new List<string>();
			
			// The few names the pattern cannot read off a text are looked for in the text itself,
			// as written and as XML writes them.
			// With an ampersand that is fully escaped, or the ampersand alone, as a file written
			// by hand has it inside a quoted attribute.
			string[] unreadable = [..fresh.Where(IsUnreadable).SelectMany(name => new[] { name, System.Security.SecurityElement.Escape(name), name.Replace("&", "&amp;") }).Distinct()];
			
			foreach(var (path, names, text) in files) {
				
				// Per file: a step with names to look for in every text is the long one.
				cancellationToken.ThrowIfCancellationRequested();
				
				if(naming.Contains(path) || !(fresh.Any(names.Contains) || unreadable.Any(name => text.Contains(name, StringComparison.OrdinalIgnoreCase))))
					continue;
				
				var name = Path.GetFileName(path);
				
				if(name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
					Holds(path, next);
				
				else if(name.StartsWith("Directory.", StringComparison.OrdinalIgnoreCase)) {
					
					// Imported by every project at or below its directory, by no name: each of
					// them holds the project as if its own file named it.
					naming.Add(path);
					
					var directory = Path.GetDirectoryName(path)!;
					
					foreach(var member in members)
						if(SecurityBoundary.StartsWithPath(member, directory))
							solutions.Add(member);
					
					foreach(var (other, _, _) in files)
						if(other.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && SecurityBoundary.StartsWithPath(other, directory))
							Holds(other, next);
				}
				else {
					
					naming.Add(path);
					
					if(carriers.Add(name))
						next.Add(name);
				}
			}
			
			fresh = next;
		}
		
		// A solution can list a project that lies in another solution's directory, and is then
		// not the one above it: it holds whatever that project names all the same.
		foreach(var member in members)
			if(workspace.ProjectsListedBy(member).Any(naming.Contains))
				solutions.Add(member);
		
		return (solutions, cut);
	}
}
