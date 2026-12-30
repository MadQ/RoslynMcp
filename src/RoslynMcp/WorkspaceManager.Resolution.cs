using RoslynMcp.Tools;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	// ── Path resolution ──────────────────────────────────────────────────────
	
	/// <summary>
	///     Resolves a project path using smart inference:
	///     - .sln/.slnx file → use directly
	///     - .csproj file → use directly
	///     - directory → its one .csproj, else its one (or pinned) .sln/.slnx; never one above or below it
	///     - source file → walk up to find .csproj
	///     - bare filename → scan cached MSBuild workspaces
	/// </summary>
	public (string Path, ResolutionKind Kind) ResolveProjectPath(string inputPath)
	{
		// Deliberately not the default workspace: only tools whose projectPath is optional opt in to it,
		// explicitly, via ResolveDefaultWorkspacePath. An empty string sent to a tool that requires
		// projectPath must fail as missing rather than silently land on the default solution.
		if(string.IsNullOrWhiteSpace(inputPath))
			throw new ArgumentException("projectPath is required by this tool and cannot be empty.", nameof(inputPath));
		
		// Short (8.3) names expanded before anything routes by extension: SAME~1.CSP is Same.csproj (#386).
		var fullPath = FileIdentity.LongPath(RootedPath(inputPath, out _));
		
		if(SecurityBoundary.IsDangerousProjectPath(fullPath))
			throw new InvalidProjectPathException(fullPath, "Path is not a valid project location");
		
		if(IsSolutionPath(fullPath)) {
			
			if(!File.Exists(fullPath))
				throw new InvalidProjectPathException(fullPath, "File does not exist");
			
			return (fullPath, ResolutionKind.Solution);
		}
		
		// Already a .csproj file — explicit, no inference needed.
		if(fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
			
			if(!File.Exists(fullPath))
				throw new InvalidProjectPathException(fullPath, "File does not exist");
			
			return (fullPath, ResolutionKind.Explicit);
		}
		
		// Directory — its one .csproj, else its one solution, else loose sources.
		if(Directory.Exists(fullPath)) {
			
			// The root of the session's solution set is no directory of loose sources (#501): as
			// an AdhocWorkspace it would be every source file of every solution below it. Asked
			// before anything is looked for in it: a project or solution file made in the root
			// while the session runs (an umbrella solution an agent writes) would otherwise take
			// over every call that names nothing, while the default and the listings still went
			// by the set. The root is read anew after roslyn_reload.
			if(IsSolutionSetRoot(fullPath))
				
				return (Path.TrimEndingDirectorySeparator(fullPath), ResolutionKind.SolutionSet);
			
			var csprojFiles = GetFilesSafe(fullPath, "*.csproj");
			
			if(csprojFiles.Length == 1)
				
				return (csprojFiles[0], ResolutionKind.Directory);
			
			// A folder with a solution and its projects in folders below it is how most repositories
			// are laid out (#656). As loose sources it was answered without references or type
			// information, and with a caution that named the solution in this very folder and asked
			// for the call to be made again. Several project files beside the one solution are
			// the solution's to name, and no longer a refusal.
			if(SolutionIn(fullPath) is { } solution)
				
				return (solution, ResolutionKind.Solution);
			
			if(csprojFiles.Length > 1)
				throw new MultipleProjectsFoundException(fullPath, csprojFiles);
			
			return (fullPath, ResolutionKind.Adhoc);
		}
		
		// File path — walk up to find .csproj.
		if(File.Exists(fullPath))
			
			return (FindProjectFileUpwards(fullPath), ResolutionKind.FileWalkUp);
		
		// Last resort: bare filename — scan cached MSBuild workspaces.
		var inferred = TryInferWorkspaceFromFileName(Path.GetFileName(fullPath))
		;
		
		if(inferred is not null)
			
			return (inferred, ResolutionKind.InferredFromCache);
		
		throw new InvalidProjectPathException(fullPath, "Path does not exist");
	}
	
	/// <summary>
	///     Makes a projectPath absolute. A relative one is taken against the directory of the default
	///     workspace first, when there is one and the path names something in it, and against the
	///     working directory otherwise (#298). Tools report paths relative to the workspace root, so
	///     that is what an agent passes back, and a client often starts the server somewhere else,
	///     which is why <c>--root</c> exists. The working directory stays the fallback, so every
	///     path that resolved before still resolves; with no default workspace nothing changes.
	///     One thing does change: a path that names something under both directories ("." or "src",
	///     with the server started in another checkout) now means the one under the default root.
	///     The root is what the user pointed the server at, and it is what the paths in tool
	///     results are relative to. Only the startup inputs and the file system decide, never which
	///     workspaces are loaded.
	/// </summary>
	public string RootedPath(string inputPath, out bool underDefaultRoot)
	{
		underDefaultRoot = false;
		
		// An empty path is left for the caller to reject.
		if(string.IsNullOrWhiteSpace(inputPath))
			
			return inputPath;
		
		if(Path.IsPathFullyQualified(inputPath))
			
			return Path.GetFullPath(inputPath);
		
		var underWorkingDirectory = Path.GetFullPath(inputPath);
		
		if(DefaultWorkspaceDirectory() is not { } root)
			
			return underWorkingDirectory;
		
		var underRoot = Path.GetFullPath(inputPath, root);
		
		// The same place either way, as when the server was started in the repository.
		if(SecurityBoundary.PathComparer.Equals(underRoot, underWorkingDirectory) || !(File.Exists(underRoot) || Directory.Exists(underRoot)))
			
			return underWorkingDirectory;
		
		underDefaultRoot = true;
		
		return underRoot;
	}
	
	// When the search for a default workspace last came up empty. The search lists directories and
	// walks up to the drive root, and RootedPath asks several times per tool call, so an empty
	// answer is kept for a moment. Not for good: a solution may be created while the server runs,
	// and an omitted projectPath, which always searches, would find it. One created in the root
	// or above it is found by the next call; one created below a root that had none is found
	// within a minute, since the walk down is kept longer (NothingBelowRetryMs).
	const int NoDefaultRetryMs = 2_000;
	
	// Starts one interval before any tick count, so the first question always searches.
	long noDefaultSince = -NoDefaultRetryMs;
	int  lookupFailureLogged;
	
	/// <summary>
	///     The directory of the default workspace, which relative paths are tried against first;
	///     <see langword="null"/> when there is no default workspace.
	/// </summary>
	string? DefaultWorkspaceDirectory()
	{
		if(Volatile.Read(ref defaultWorkspacePath) is null && Environment.TickCount64 - Volatile.Read(ref noDefaultSince) < NoDefaultRetryMs)
			
			return null;
		
		try {
			
			var path = ResolveDefaultWorkspacePath();
			
			// A solution set is its own directory (#501); a solution or a project is a file in one.
			return IsSolutionSetPath(path) ? path : Path.GetDirectoryName(path);
		}
		catch(Exception ex) when(IsDefaultLookupFailure(ex)) {
			
			// "Nothing found" is the ordinary answer. Anything else is said once, since it is
			// swallowed here and the path quietly goes to the working directory.
			if(ex is not NoDefaultWorkspaceException && Interlocked.Exchange(ref lookupFailureLogged, 1) == 0)
				logger.LogInfo("Workspace", $"Default workspace lookup failed, relative paths resolve against the working directory: {ex.GetType().Name}: {ex.Message}");
			
			Volatile.Write(ref noDefaultSince, Environment.TickCount64);
			
			return null;
		}
	}
	
	/// <summary>
	///     What the search for a default workspace fails with: nothing found, several found, a
	///     directory that cannot be read, or a configured root that is not a path at all.
	/// </summary>
	static bool IsDefaultLookupFailure(Exception ex)
		=> ex is NoDefaultWorkspaceException or MultipleProjectsFoundException or IOException or UnauthorizedAccessException
			or ArgumentException or NotSupportedException or System.Security.SecurityException
	;
	
	/// <summary>
	///     Walks upward from <paramref name="startDir"/> looking for a single .sln or .slnx file.
	///     Returns null if none found or if multiple solutions exist in the same directory (ambiguous).
	///     Silently skips inaccessible directories.
	/// </summary>
	static string? FindSolutionFileUpwards(string startDir)
	{
		var dir = startDir;
		
		while(dir is not null) {
			
			var slnxFiles = GetFilesSafe(dir, "*.slnx");
			var slnFiles  = GetFilesSafe(dir, "*.sln");
			
			// Prefer .slnx (newer format) over .sln.
			if(slnxFiles.Length == 1 && slnFiles.Length == 0)
				
				return slnxFiles[0];
			
			if(slnFiles.Length == 1 && slnxFiles.Length == 0)
				
				return slnFiles[0];
			
			// Multiple solutions or both formats present — ambiguous, fall back to project-level.
			if(slnxFiles.Length + slnFiles.Length > 1)
				
				return null;
			
			dir = Directory.GetParent(dir)?.FullName;
		}
		
		return null;
	}
	
	/// <summary>
	///     Scans cached workspaces for a document whose file path ends with
	///     <paramref name="fileName"/>. Returns the .csproj path of the containing project.
	/// </summary>
	string? TryInferWorkspaceFromFileName(string fileName)
	{
		if(string.IsNullOrEmpty(fileName))
			
			return null;
		
		var suffix = Path.DirectorySeparatorChar + fileName;
		
		List<string>? matches = null;
		
		lock(cacheLock) {
			
			foreach(var (_, entry) in cache) {
				
				if(!entry.Instance.IsMSBuild)
					continue;
				
				var csproj = entry.Instance.FindCsprojForFileSuffix(suffix, fileName);
				
				if(csproj is null)
					continue;
				
				matches ??= [];
				matches.Add(csproj);
			}
		}
		
		if(matches is null)
			
			return null;
		
		if(matches.Count == 1)
			
			return matches[0];
		
		throw new AmbiguousFileException(fileName, matches.ToArray());
	}
	
	/// <summary>
	///     The solution a directory given as <c>projectPath</c> stands for (#656): the one the
	///     config file in that directory pins, else the only one in it, as the session's root is
	///     read (<see cref="FindDefaultWorkspaceCandidate"/>). Only the directory itself: with a
	///     solution found above it, a folder inside a repository would get that repository's root,
	///     and a listing or a search that named the folder to stay inside it would cover the
	///     whole solution, or read its pattern from the wrong place.
	/// </summary>
	/// <returns>
	///     <c>null</c> for several solutions with none pinned, for none, and where the workspace
	///     mode is adhoc: a solution path loads as loose sources there too, and the directory
	///     keeps the answer it had.
	/// </returns>
	string? SolutionIn(string directory)
	{
		var solutions = SolutionFilesIn(directory);
		
		if(solutions.Length == 0)
			
			return null;
		
		if(MSBuildBootstrap.ResolvedMode == WorkspaceMode.Adhoc || ProjectConfig.EffectiveWorkspaceMode(directory, logger) == WorkspaceMode.Adhoc)
			
			return null;
		
		// The nearest config file may lie above the directory, and the solution it pins is then
		// not one of this directory's.
		if(ProjectConfig.ForPath(directory, logger).Solution is { } pinned && solutions.Contains(pinned, SecurityBoundary.PathComparer))
			
			return pinned;
		
		return solutions.Length == 1 ? solutions[0] : null;
	}
	
	static string? FindProjectInDirectory(string directory)
	{
		var csprojFiles = GetFilesSafe(directory, "*.csproj");
		
		if(csprojFiles.Length == 0)
			
			return null;
		
		if(csprojFiles.Length == 1)
			
			return csprojFiles[0];
		
		throw new MultipleProjectsFoundException(directory, csprojFiles);
	}
	
	static string FindProjectFileUpwards(string startPath)
	{
		var dir = File.Exists(startPath)
			? Path.GetDirectoryName(startPath)
			: startPath;
		
		if(dir is null)
			throw new ProjectNotFoundException(startPath);
		
		while(true) {
			
			var csprojFiles = GetFilesSafe(dir, "*.csproj");
			
			if(csprojFiles.Length == 1)
				
				return csprojFiles[0];
			
			if(csprojFiles.Length > 1)
				throw new MultipleProjectsFoundException(dir, csprojFiles);
			
			var parent = Directory.GetParent(dir);
			
			if(parent is null)
				throw new ProjectNotFoundException(startPath);
			
			dir = parent.FullName;
		}
	}
	
	// ── Default workspace ────────────────────────────────────────────────────
	
	// Resolved once, on the first call that omits projectPath, and again after it was forgotten: when
	// the workspaces were unloaded on request (ForgetDefaultWorkspace, #554) or the config file changed
	// through roslyn_ignore (ForgetDefault, #545). Its inputs — the configured root and the process
	// CWD — are fixed for the process lifetime; what is on disk below them, the config file's solution
	// pin included, is looked at again then.
	// Failures are not cached: they are cheap to recompute and carry the reason back to the caller.
	string? defaultWorkspacePath;
	
	/// <summary>
	///     The session default workspace — a .sln/.slnx or .csproj path — used whenever a tool is called
	///     without <c>projectPath</c>. Deterministic by construction: it depends on startup inputs and the
	///     config file's <c>solution</c> pin, never on which workspaces happen to be cached, which is what
	///     separates it from a guess.
	///     Throws <see cref="NoDefaultWorkspaceException"/> when nothing usable is found. Filesystem-only:
	///     never loads a workspace.
	/// </summary>
	public string ResolveDefaultWorkspacePath()
	{
		if(Volatile.Read(ref defaultWorkspacePath) is not { } path) {
			
			var (root, source) = DefaultWorkspaceRoot();
			
			var found = FindDefaultWorkspace(root, source, logger);
			
			// What the exchange found there, never a second read of the field: it is no longer
			// written once, and a reload on request between the two would hand back null (#554).
			var earlier = Interlocked.CompareExchange(ref defaultWorkspacePath, found, null);
			
			if(earlier is null)
				logger.LogInfo("Workspace", IsSolutionSetPath(found)
					? $"Default workspace: none, {found} is a root of several solutions; each call lands in the solution above the file it names (from {source} '{root}')"
					: $"Default workspace: {found} (from {source} '{root}')");
			
			path = earlier ?? found;
		}
		
		return path;
	}
	
	/// <summary>
	///     Forgets the default workspace and what its search kept, for a change of the ignore
	///     rules made through the server (#545): a directory that is hidden or shown again can
	///     hold a solution of the set, or the one the default was.
	/// </summary>
	public void ForgetDefault() => ForgetDefaultWorkspace();
	
	/// <summary>
	///     Forgets the default workspace and what the search for it kept, so that the next call looks
	///     again as the first call of a new server would (#554): a solution made since, or another
	///     set of solutions below the root.
	/// </summary>
	void ForgetDefaultWorkspace()
	{
		Volatile.Write(ref defaultWorkspacePath, null);
		Volatile.Write(ref noDefaultSince, -NoDefaultRetryMs);
		Volatile.Write(ref lookupFailureLogged, 0);
		
		nothingBelow = null;
		members      = null;
	}

	
	/// <summary>
	///     The directory or file the default workspace is looked for in, and what named it. Both are
	///     fixed at startup.
	/// </summary>
	static (string Root, string Source) DefaultWorkspaceRoot()
		=> ServerArgs.Current.Root is { } configured
			? (Path.GetFullPath(configured), "configured root")
			: (Environment.CurrentDirectory, "server working directory")
	;
	
	/// <summary>
	///     The default workspace as <c>roslyn_info</c> reports it (#298): the path an omitted
	///     <c>projectPath</c> stands for, or the reason there is none, with the root it was looked
	///     for in and the setting that named the root. The same cached answer as
	///     <see cref="ResolveDefaultWorkspacePath"/>, and like it filesystem-only: asking never
	///     loads a workspace.
	/// </summary>
	public DefaultWorkspaceInfo DescribeDefaultWorkspace()
	{
		var source = ServerArgs.Current.RootSource ?? "server working directory";
		
		// The root as it was given, until it has been made a full path: that step fails for a
		// root that is not a path, and the answer must still name it.
		var root = ServerArgs.Current.Root ?? Environment.CurrentDirectory;
		
		try {
			
			(root, _) = DefaultWorkspaceRoot();
			
			var path = ResolveDefaultWorkspacePath();
			
			if(SolutionSetRoot is not { } set)
				
				return new(path, root, source, null);
			
			// A solution set (#501): no path an omitted projectPath stands for, and the solutions a
			// call can land in, each with whether the server holds it now.
			return new(null, root, source, null) {
				Solutions = [..SolutionSet.Find(set, logger).Select(solution => new SolutionSetMember(Path.GetRelativePath(set, solution), IsLoaded(solution)))]
			};
		}
		catch(Exception ex) when(IsDefaultLookupFailure(ex)) {
			
			return new(null, root, source, ex.Message);
		}
	}
	
	/// <summary>
	///     Picks the default workspace for <paramref name="root"/>: a file root names it outright;
	///     a directory root prefers a <c>solution</c> pinned in <see cref="ProjectConfig"/>, then the one
	///     solution in the directory, then the nearest solution above it, then the one .csproj in it.
	///     Last, and only below a root the user named, the solutions a few levels down (#501): one is
	///     the default, several make the root a <see cref="SolutionSet"/>, which is returned as the
	///     directory itself. The working directory is never searched downward: it is wherever a
	///     client started the server, not a place the user pointed at (#295).
	/// </summary>
	static string FindDefaultWorkspace(string root, string source, FileLogger logger)
	{
		// Checked before anything else, so a file root inside a sensitive tree (~/.ssh/X.slnx) is
		// rejected exactly like the directory itself would be.
		if(SecurityBoundary.IsDangerousProjectPath(root))
			throw new NoDefaultWorkspaceException(root, source, "it is, or lies inside, a drive root or system directory");
		
		var found = FindDefaultWorkspaceCandidate(root, source, logger);
		
		// The upward walk can land on a solution whose own directory is dangerous — a .sln at a drive
		// root. Loading it would scope the workspace, its watcher, and its security boundary to that
		// whole tree, so the result is held to the same rule as the root.
		// A solution set is the root itself, which was checked above.
		if(!IsSolutionSetPath(found) && SecurityBoundary.IsDangerousProjectPath(Path.GetDirectoryName(found)!))
			throw new NoDefaultWorkspaceException(root, source, $"it resolves to '{found}', whose directory is a drive root or system directory");
		
		return found;
	}
	
	// The root last walked for solutions below it without finding one, and when (see the walk).
	// A reference, so that it is read and written whole.
	sealed record NothingBelow(string Root, long At);
	
	static volatile NothingBelow? nothingBelow;
	
	const int NothingBelowRetryMs = 60_000;
	
	static string FindDefaultWorkspaceCandidate(string root, string source, FileLogger logger)
	{
		if(File.Exists(root))
			
			return IsSolutionPath(root) || root.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
				? root
				: throw new NoDefaultWorkspaceException(root, source, "it is a file, but not a .sln, .slnx, or .csproj")
			;
		
		if(!Directory.Exists(root))
			throw new NoDefaultWorkspaceException(root, source, "the directory does not exist");
		
		if(ProjectConfig.ForPath(root, logger).Solution is { } pinned)
			
			return pinned;
		
		var solutions = SolutionFilesIn(root);
		
		if(solutions.Length == 1)
			
			return solutions[0];
		
		if(solutions.Length > 1)
			throw new NoDefaultWorkspaceException(root, source,
				$"it holds {solutions.Length} solutions ({string.Join(", ", solutions.Select(Path.GetFileName))}) — " +
				$"pin one with \"solution\" in {ProjectConfig.FileName}, or pass a solution path as --root");
		
		if(Directory.GetParent(root) is { } parent && FindSolutionFileUpwards(parent.FullName) is { } above)
			
			return above;
		
		if(FindProjectInDirectory(root) is { } project)
			
			return project;
		
		// Looked for below the root only where the user pointed the server at it (#501). The
		// working directory is wherever a client happened to start the server, often a home
		// directory, and a search downward from there is the crawl #295 ended: it would make
		// every repository under a home directory a solution set, with the home directory as
		// its boundary. A home directory is not searched even when it is named, and neither is
		// a directory above one (C:\Users, /home): a root given as "." is a named root, and is
		// still wherever the client started the server.
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		
		if(ServerArgs.Current.Root is null || (home.Length > 0 && SecurityBoundary.StartsWithPath(home, Path.TrimEndingDirectorySeparator(root))))
			throw new NoDefaultWorkspaceException(root, source, "no .sln, .slnx, or .csproj was found in it, and no solution above it");
		
		// A root with nothing below it is not walked again for a minute. The lookup is repeated
		// every two seconds while there is no default, by whichever tool call comes next, and the
		// walk is what costs: the steps above list a few directories, this one a tree.
		if(nothingBelow is (var walked, var at) && SecurityBoundary.PathComparer.Equals(walked, root) && Environment.TickCount64 - at < NothingBelowRetryMs)
			throw new NoDefaultWorkspaceException(root, source, $"no .sln, .slnx, or .csproj was found in it, no solution above it, and none in the {SolutionSet.Depth} directory levels below it (looked for below it less than a minute ago, and again once a minute)");
		
		var below = SolutionSet.Find(root, logger);
		
		if(below.Length == 0)
			nothingBelow = new(root, Environment.TickCount64);
		
		// Nothing in the root and nothing above it: the solutions below it. One of them is
		// the default as if it were in the root. Several make the root a solution set, which is
		// answered as a directory: no workspace, and each call lands in one of them.
		return below switch {
			
			[]         => throw new NoDefaultWorkspaceException(root, source, $"no .sln, .slnx, or .csproj was found in it, no solution above it, and none in the {SolutionSet.Depth} directory levels below it"),
			[var only] => only,
			_          => Path.TrimEndingDirectorySeparator(root),
		};
	}
	
	// A default workspace path that is neither a solution nor a project is the root of a solution
	// set (#501): the one value says both, so the two cannot come apart.
	static bool IsSolutionSetPath(string defaultPath)
		=> !IsSolutionPath(defaultPath) && !defaultPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
	;
	
	/// <summary>
	///     The root of the session's solution set, or <see langword="null"/> when the default is a
	///     solution, a project, or nothing. Looks the default up when that has not happened yet:
	///     a call may name the root outright before any call has omitted its projectPath.
	/// </summary>
	public string? SolutionSetRoot {
		get {
			if(Volatile.Read(ref defaultWorkspacePath) is null)
				DefaultWorkspaceDirectory();
			
			return Volatile.Read(ref defaultWorkspacePath) is { } path && IsSolutionSetPath(path) ? path : null;
		}
	}
	
	/// <summary>
	///     The root of the session's solution set when <paramref name="workspaceRoot"/> lies below it,
	///     else <see langword="null"/> (#626): a workspace there answers its paths from that root,
	///     however the call reached it, so that two answers never use two bases.
	/// </summary>
	public string? SolutionSetRootAbove(string workspaceRoot)
	{
		if(SolutionSetRoot is not { } root)
			
			return null;
		
		var own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
		
		return own.Length > root.Length
			&& own[root.Length] is var next && (next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar)
			&& SecurityBoundary.StartsWithPath(own, root)
			? root
			: null
		;
	}
	
	bool IsSolutionSetRoot(string fullPath)
		=> SolutionSetRoot is { } root && SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(fullPath), root)
	;
	
	/// <summary>The solutions of the session's solution set as they are on disk now; empty without a set.</summary>
	public string[] SolutionSetMembers()
	{
		if(SolutionSetRoot is not { } root)
			
			return [];
		
		// Kept for a few seconds: an answer that names the other solutions of a project asks
		// with every call, and the walk is a fifth of a second on a root of twenty repositories.
		// The list of a refusal comes from here too, so a solution made or removed in the last
		// seconds can be missing from it or still in it.
		if(members is (var found, var at) && Environment.TickCount64 - at < 5_000)
			
			return found;
		
		var walked = SolutionSet.Find(root, logger);
		
		members = new(walked, Environment.TickCount64);
		
		return walked;
	}
	
	sealed record Members(string[] Found, long At)
	{
		// The project files each solution lists, read when first asked for and kept as long as
		// the list of solutions is.
		public System.Collections.Concurrent.ConcurrentDictionary<string, string[]> Projects { get; } = new(SecurityBoundary.PathComparer);
	}
	
	/// <summary>
	///     The project files a solution of the set lists, going by the solution file alone
	///     (<see cref="MSBuildBootstrap.ReadSolutionProjects"/>): nothing is loaded for it.
	/// </summary>
	public string[] ProjectsListedBy(string solutionPath)
	{
		SolutionSetMembers();
		
		return members is { } kept
			? kept.Projects.GetOrAdd(solutionPath, MSBuildBootstrap.ReadSolutionProjects)
			: MSBuildBootstrap.ReadSolutionProjects(solutionPath);
	}
	
	/// <summary>Whether the loaded workspace of a solution holds a project file; false when it is not loaded.</summary>
	public bool Holds(string solutionPath, string projectFile)
	{
		lock(cacheLock)
			
			return cache.TryGetValue(Path.GetFullPath(solutionPath), out var entry) && entry.Instance.HoldsProject(projectFile);
	}
	
	/// <summary>
	///     The solution above a project file that is answered apart from it, or null: for a project
	///     with no solution above it, and for one a solution answers for. Such a project is a
	///     workspace of its own (#693), and an answer that is only as wide as its workspace says so.
	///     Asked of the workspace that answers for the project where one is loaded, since that is
	///     what the answer came from: a project loaded on its own before its solution listed it is
	///     still apart from the solution. Only for a project nothing is loaded for is the solution
	///     file asked.
	/// </summary>
	public string? SolutionAboveWithout(string projectFile)
	{
		string? servedBy;
		
		lock(cacheLock)
			servedBy = TryMapped(projectFile, out var mapped) && cache.ContainsKey(mapped) ? mapped
				: cache.ContainsKey(projectFile) ? projectFile
				: null;
		
		// A solution answers for it, or a workspace that is no project's (an AdhocWorkspace).
		if(servedBy is not null && !servedBy.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			
			return null;
		
		if(Path.GetDirectoryName(projectFile) is not { } directory || FindSolutionFileUpwards(directory) is not { } above)
			
			return null;
		
		var solution = Path.GetFullPath(above);
		
		return servedBy is null && SolutionHolds(solution, projectFile, ListedBy(solution)) ? null : solution;
	}
	
	/// <summary>
	///     Whether a project file belongs to the solution above it (#693). The solution file is asked
	///     first and nothing is loaded for the answer: a project it lists is the solution's, by its
	///     path or as another name of a listed project's own file (<see cref="FileIdentity"/>),
	///     also while the loaded workspace does not hold it yet (a project just added, with the
	///     reload still to come). One it does not list is the solution's only where the loaded
	///     workspace holds it: a project that a listed one references. A solution that is not
	///     loaded is not loaded to find that out, so such a project is a workspace of its own until
	///     the solution is loaded, which then answers for it (<see cref="Publish"/>, and the fast
	///     path of <see cref="GetOrLoadInstance"/> for a solution that came to hold it by a reload).
	///     <paramref name="listed"/> is what <see cref="ListedBy"/> read. Null, a solution file
	///     that could not be read, counts as holding the project: the file is being saved, or is
	///     broken, and the solution's own load says so, where a project of the solution loaded on
	///     its own would be a quiet wrong answer.
	///     Never called under <see cref="cacheLock"/>: it reads files.
	/// </summary>
	bool SolutionHolds(string solutionKey, string projectFile, string[]? listed)
	{
		if(listed is null || listed.Contains(projectFile, SecurityBoundary.PathComparer))
			
			return true;
		
		if(FileIdentity.OfProject(projectFile) is { } identity)
			foreach(var one in listed)
				if(SecurityBoundary.PathComparer.Equals(FileIdentity.EntryName(one), identity.Name)
					&& FileIdentity.OfProject(one) is { } other
					&& other.Matches(identity))
					
					return true;
		
		WorkspaceInstance? loaded;
		
		lock(cacheLock)
			loaded = cache.TryGetValue(solutionKey, out var entry) ? entry.Instance : null;
		
		return loaded?.FindCsprojForPath(projectFile) is not null;
	}

	/// <summary>
	///     The projects a solution file lists, or null when the file could not be read. Read anew
	///     each time, and not from the set's kept lists: the answer decides where a project is
	///     loaded, and a project added to the solution a moment ago must count.
	/// </summary>
	static string[]? ListedBy(string solutionKey)
		=> MSBuildBootstrap.TryReadSolutionProjects(solutionKey, out var listed) ? listed : null
	;
	
	volatile Members? members;
	
	/// <summary>The solutions of the session's solution set whose workspace is loaded now.</summary>
	public string[] LoadedSetMembers()
	{
		if(SolutionSetRoot is not { } root)
			
			return [];
		
		lock(cacheLock)
			
			return [..cache.Keys.Where(key => IsSolutionPath(key) && SecurityBoundary.StartsWithPath(key, root)).Order(StringComparer.OrdinalIgnoreCase)];
	}
	
	/// <summary>Whether the workspace of a solution file is loaded, without loading it.</summary>
	public bool IsLoaded(string solutionPath)
	{
		lock(cacheLock)
			
			return cache.ContainsKey(Path.GetFullPath(solutionPath));
	}
	
	// The boundary of the set's root: every solution below it is inside. Made once.
	SecurityBoundary? solutionSetBoundary;
	
	/// <summary>
	///     The root and the boundary of the session's solution set, for the calls that only list,
	///     search or read files and so need no workspace; <see langword="null"/> when
	///     <paramref name="resolvedPath"/> is not that root.
	/// </summary>
	public (string Root, SecurityBoundary Boundary)? SolutionSetContext(string resolvedPath)
	{
		if(!IsSolutionSetRoot(Path.GetFullPath(resolvedPath)))
			
			return null;
		
		var root = SolutionSetRoot!;
		
		return (root, LazyInitializer.EnsureInitialized(ref solutionSetBoundary, () => new SecurityBoundary(root)));
	}
	
	/// <summary>True for a .sln or .slnx path.</summary>
	internal static bool IsSolutionPath(string path)
		=> path.EndsWith(".sln",  StringComparison.OrdinalIgnoreCase)
		|| path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
	;
	
	// Filtered on the exact extension rather than trusting the search pattern's extension matching.
	static string[] SolutionFilesIn(string directory)
		=> [..GetFilesSafe(directory, "*.sln*").Where(IsSolutionPath)];
	
	// ── IO helper ────────────────────────────────────────────────────────────
	
	/// <summary>
	///     <see cref="Directory.GetFiles"/> with filesystem exception guarding.
	///     Returns an empty array if the directory is inaccessible or missing.
	/// </summary>
	static string[] GetFilesSafe(string directory, string pattern)
	{
		try {
			return Directory.GetFiles(directory, pattern);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) {
			return [];
		}
	}
}
