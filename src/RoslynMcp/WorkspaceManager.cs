using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp;

/// <summary>How a projectPath argument was resolved to a .csproj or directory.</summary>
enum ResolutionKind
{
	/// <summary>Agent passed a .csproj path directly — ideal path, no inference needed.</summary>
	Explicit,
	/// <summary>A .sln/.slnx path — passed by the agent, or the session default when projectPath was omitted.</summary>
	Solution,
	/// <summary>Agent passed a directory; a single .csproj was found inside it.</summary>
	Directory,
	/// <summary>Agent passed a source file; walked up the tree to find the .csproj.</summary>
	FileWalkUp,
	/// <summary>Agent passed a bare filename; matched to a cached MSBuild workspace by SyntaxTree scan.</summary>
	InferredFromCache,
	/// <summary>No .csproj found — running in AdhocWorkspace with reduced functionality.</summary>
	Adhoc,
	/// <summary>The root of the session's solution set (#501): no workspace, a place files are listed, searched and read in.</summary>
	SolutionSet,
}

/// <summary>
///     Load-health snapshot for a workspace. Two signals, both authoritative, each naming the projects
///     whose compilation cannot be trusted. <paramref name="ProjectsWithoutReferences"/>: a successfully
///     built project always references at least the core library, so a non-empty set means the
///     design-time build silently dropped them, and symbol queries over those projects return
///     wrong-but-plausible results rather than failing (#235). <paramref name="ProjectsWithLoadFailures"/>:
///     MSBuild reported a failure processing the project's own file, so the load can have kept its
///     references while its compilation options fell back to defaults — <c>Nullable</c> off in a project
///     that enables it, and hundreds of phantom CS8632 warnings (#300).
/// </summary>
/// <param name="ProjectsWithoutReferences">Projects the live workspace holds with zero metadata references.</param>
/// <param name="ProjectsWithLoadFailures">
///     Projects of the live workspace whose own project file a <c>WorkspaceFailed</c> failure of the load
///     that produced it names.
/// </param>
/// <param name="ProjectsNotRestored">
///     Projects with no assets file (<c>project.assets.json</c>) that either have no references or declare a
///     package: never restored. A newer SDK's design-time build resolves no references for them at all, an
///     older one the framework's but none of the packages' (#549), and no reload repairs either — a restore
///     does (#399). Not a subset of <paramref name="ProjectsWithoutReferences"/>.
/// </param>
/// <param name="LoadWarnings">Warnings from the most recent load, which may be a reload that was discarded.</param>
/// <param name="LastUnhealthyLoad">
///     Timestamped record of the most recent unhealthy load, retained across the healing reload
///     that clears <paramref name="LoadWarnings"/>. Non-null after an episode even once recovered.
/// </param>
/// <param name="ReloadPending">
///     A file change could not be applied incrementally and the reload servicing it has not
///     completed, so the workspace is behind disk. Distinct from drift: drift compares mtimes of
///     files the workspace already knows about, and cannot see a file that is not a document yet.
/// </param>
internal sealed record WorkspaceHealth(
	ProjectKey[] ProjectsWithoutReferences,
	ProjectKey[] ProjectsWithLoadFailures,
	ProjectKey[] ProjectsNotRestored,
	string[]     LoadWarnings,
	string?      LastUnhealthyLoad,
	bool         ReloadPending)
{
	// The warnings as the load left them, and as an answer may say them (#681): MSBuild's text
	// can quote an environment variable of the server. Made on the first read, since most
	// readers of a health ask whether it is healthy and never for the warnings, and making
	// them reads the project files.
	string[]  rawWarnings = LoadWarnings;
	string[]? toldWarnings;
	
	/// <summary>Warnings from the most recent load, with what <see cref="Tell"/> takes out of them.</summary>
	public string[] LoadWarnings {
		get => toldWarnings ??= Tell?.Invoke(rawWarnings) ?? rawWarnings;
		init {
			rawWarnings  = value;
			toldWarnings = null;
		}
	}
	
	/// <summary>What makes the warnings fit for an answer; none gives them as they are.</summary>
	public Func<string[], string[]>? Tell { get; init; }
	
	/// <summary>
	///     The file watching of the workspace (#495): null before its watchers were planned. Not part
	///     of <see cref="IsHealthy"/>, which is about what was loaded: an unwatched root leaves the
	///     compilation sound and its future changes unseen.
	/// </summary>
	public WatchStatus? Watching { get; init; }
	
	/// <summary>
	///     The projects that resolved only part of their package references (#456), as the load that
	///     produced the workspace found them.
	/// </summary>
	public PartialReferences[] ProjectsWithMissingReferences { get; init; } = [];
	
	/// <summary>
	///     True when every loaded project resolved its metadata references, all of them, was restored where it
	///     declares packages, and loaded without an MSBuild failure. A project never restored can have the
	///     framework's references and none of its packages' (#549), so it is not covered by the first.
	/// </summary>
	public bool IsHealthy =>
		ProjectsWithoutReferences.Length == 0 && ProjectsNotRestored.Length == 0 && ProjectsWithLoadFailures.Length == 0 && ProjectsWithMissingReferences.Length == 0
		&& ProjectsWithMissingImports.Length == 0;
	
	/// <summary>
	///     The projects that import a file which is not there (#707), as the load that produced the
	///     workspace found them: loaded without what that file sets, and unhealthy for it.
	/// </summary>
	public MissingImport[] ProjectsWithMissingImports { get; init; } = [];
	
	/// <summary>
	///     Unhealthy for a missing import alone: no reload and no restore mends it, the file or the
	///     import does.
	/// </summary>
	public bool OnlyMissingImports =>
		ProjectsWithMissingImports.Length > 0
		&& ProjectsWithoutReferences.Length == 0 && ProjectsNotRestored.Length == 0 && ProjectsWithLoadFailures.Length == 0 && ProjectsWithMissingReferences.Length == 0;
	
	/// <summary>Whether a project loaded with no references at all, or was never restored: every name of a package is unknown there.</summary>
	public bool HasNoReferences(ProjectKey project) => ProjectsWithoutReferences.Contains(project) || ProjectsNotRestored.Contains(project);
	
	/// <summary>
	///     Whether <paramref name="project"/> itself loaded short of references: with none, never restored, or
	///     with only part of its packages'. A failure of its project file alone is not that: its options may be
	///     defaults, and its references are all there, so an unknown type in it is the code's (#603).
	/// </summary>
	public bool LacksReferences(ProjectKey project) =>
		HasNoReferences(project) || ProjectsWithMissingReferences.Any(partial => partial.Project == project);
	
	/// <summary>
	///     Unhealthy only for want of a restore: every project without references is one that was never
	///     restored, every project short of references is short of files the package cache lost, and
	///     nothing failed. The advice is then <c>roslyn_restore_packages</c>, not a reload.
	/// </summary>
	public bool OnlyNeedsRestore =>
		(ProjectsNotRestored.Length > 0 || ProjectsWithMissingReferences.Length > 0)
		&& ProjectsWithLoadFailures.Length == 0
		&& ProjectsWithoutReferences.All(ProjectsNotRestored.Contains)
		&& ProjectsWithMissingReferences.All(partial => partial.PackagesGone)
	;
	
	/// <summary>
	///     This snapshot narrowed to what the projects of <paramref name="projectFiles"/> are compiled from: every
	///     project of those files (one per target framework), and every project they depend on, directly or
	///     not. A project's compilation is only as sound as the references it is built against, so a broken
	///     dependency counts; a broken project beside it does not. Without this, one project that always fails
	///     its design-time build made every project of the solution report phantom diagnostics, and every build
	///     skip the Roslyn check (#300 review). Pass a solution that is already at hand — a peeked one, for a
	///     caller that does not need a compilation: getting one runs a pending reload.
	/// </summary>
	public WorkspaceHealth Covering(Solution solution, IEnumerable<string> projectFiles)
	{
		var graph   = solution.GetProjectDependencyGraph();
		var files   = new HashSet<string>(projectFiles, SecurityBoundary.PathComparer);
		var covered = new HashSet<ProjectKey>();
		
		foreach(var project in solution.Projects) {
			
			if(project.FilePath is null || !files.Contains(project.FilePath))
				continue;
			
			covered.Add(ProjectKey.Of(project));
			
			foreach(var dependency in graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id))
				if(solution.GetProject(dependency) is { } referenced)
					covered.Add(ProjectKey.Of(referenced));
		}
		
		return this with {
			ProjectsWithoutReferences = [..ProjectsWithoutReferences.Where(covered.Contains)],
			ProjectsWithLoadFailures  = [..ProjectsWithLoadFailures.Where(covered.Contains)],
			ProjectsNotRestored       = [..ProjectsNotRestored.Where(covered.Contains)],
			
			ProjectsWithMissingReferences = [..ProjectsWithMissingReferences.Where(partial => covered.Contains(partial.Project))],
			ProjectsWithMissingImports    = [..ProjectsWithMissingImports.Where(import => covered.Contains(import.Project))],
		};
	}
	
	/// <summary>
	///     What is wrong, as a clause for a hint that follows "the workspace": one part per cause that applies,
	///     joined. A project that was never restored is named as such, not as one whose references were
	///     dropped: the remedy differs. Empty when healthy.
	/// </summary>
	public string Problem {
		get {
			var dropped = ProjectsWithoutReferences.Except(ProjectsNotRestored).ToArray();
			var parts   = new List<string>(4);
			
			if(dropped.Length > 0)
				parts.Add($"loaded without metadata references on: {ProjectKey.Names(dropped)}");
			
			// Two clauses, as for the projects without references: the remedy differs.
			if(ProjectsWithMissingReferences.Where(partial => !partial.PackagesGone).ToArray() is { Length: > 0 } loadedShort)
				parts.Add($"loaded with only part of its package references on: {PartialReferences.Describe(loadedShort)}");
			
			if(ProjectsWithMissingReferences.Where(partial => partial.PackagesGone).ToArray() is { Length: > 0 } gone)
				parts.Add($"holds projects whose packages are no longer in the package cache: {PartialReferences.Describe(gone)} (roslyn_restore_packages downloads them again and reloads the workspace)");
			
			if(ProjectsNotRestored.Length > 0)
				parts.Add($"holds projects that were never restored, so their packages' types are not found: {ProjectKey.Names(ProjectsNotRestored)} (no project.assets.json — roslyn_restore_packages restores them and reloads the workspace)");
			
			if(ProjectsWithLoadFailures.Length > 0)
				parts.Add($"loaded with an MSBuild failure on the project file of: {ProjectKey.Names(ProjectsWithLoadFailures)}, so its compilation options (Nullable, LangVersion, …) may be defaults rather than the project's own");
			
			if(ProjectsWithMissingImports.Length > 0)
				parts.Add($"holds projects that import a file that is not there: {MissingImport.Describe(ProjectsWithMissingImports)} (a build fails on it with MSB4019, and the project is loaded without whatever the file sets; create the file or correct the import: no reload helps while the file is missing, and the workspace loads anew by itself once it is there)");
			
			return string.Join(", and ", parts);
		}
	}
}

/// <summary>
///     Which project of a workspace a health finding is about, in a form that survives a reload — a reload
///     is a new workspace with new <see cref="ProjectId"/>s, and an unhealthy reload is compared with the
///     live workspace project by project. The file says which project it is: two projects in different
///     directories can share a name (<c>Client/Common.csproj</c>, <c>Server/Common.csproj</c>), and a health
///     keyed by name pinned one's failure on the other (#300 review). The name says which target framework:
///     a multi-targeting project is one project per framework, <c>Foo(net8.0)</c> and <c>Foo(net10.0)</c>.
///     Shown by <see cref="Name"/> only; files compare as the file system does (<see cref="SecurityBoundary.PathComparer"/>).
/// </summary>
internal readonly record struct ProjectKey(string File, string Name)
{
	public static ProjectKey Of(Project project) => new(project.FilePath ?? "", project.Name);
	
	/// <summary>The keys' names, comma-separated, for a message or a hint.</summary>
	public static string Names(IEnumerable<ProjectKey> keys) => string.Join(", ", keys.Select(key => key.Name));
	
	public bool Equals(ProjectKey other) =>
		SecurityBoundary.PathComparer.Equals(File, other.File) && string.Equals(Name, other.Name, StringComparison.Ordinal);
	
	public override int GetHashCode() => HashCode.Combine(SecurityBoundary.PathComparer.GetHashCode(File), StringComparer.Ordinal.GetHashCode(Name));
}

/// <summary>
///     A project that loaded with only part of its package references (#456): its assets file lists
///     compile-time assemblies that none of its metadata references is. The two health findings before this
///     one know a project with no references and one whose project file failed; a project short of a few
///     was healthy to both, and a type of a missing assembly was "not found" as a misspelled name is.
/// </summary>
/// <param name="Project">The project that came up short.</param>
/// <param name="Expected">How many compile-time assemblies its packages have for its target framework.</param>
/// <param name="Missing">The file names of those no metadata reference has, sorted.</param>
/// <param name="PackagesGone">
///     At least one of the missing files is in no package folder any more: the cache lost it, and a restore
///     brings it back where a reload cannot. One is enough: a lost package can cost a project the assemblies
///     of its other packages too, and the reload a restore flags heals the rest.
/// </param>
internal sealed record PartialReferences(ProjectKey Project, int Expected, string[] Missing, bool PackagesGone)
{
	/// <summary>How many missing assemblies a message or an answer names before it counts the rest.</summary>
	public const int NamedAssemblies = 5;
	
	/// <summary>The project and what it lacks, for a message: <c>Foo (2 of 57 missing: A.dll, B.dll)</c>.</summary>
	public string Description {
		get {
			var names = string.Join(", ", Missing.Take(NamedAssemblies));
			var more  = Missing.Length > NamedAssemblies ? $", and {Missing.Length - NamedAssemblies} more" : "";
			
			return $"{Project.Name} ({Missing.Length} of {Expected} missing: {names}{more})";
		}
	}
	
	/// <summary>The descriptions of several, joined for a message or a hint.</summary>
	public static string Describe(IEnumerable<PartialReferences> projects) => string.Join("; ", projects.Select(project => project.Description));
}

/// <summary>
///     A project that imports a file which is not there (#707), by an import a build is certain to fail
///     on: see <see cref="Tools.ProjectEvaluation.MissingImports"/>. The load passes over such an import
///     and says nothing, so the project is held without whatever the file sets. Unlike the other
///     findings it is read off the disk and comes out the same at every load: it arms no retry, and a
///     reload that has it is not weighed as worse than the workspace it replaces, since the edit that
///     caused it is as real as any other.
/// </summary>
/// <param name="Project">The project; one entry per target framework.</param>
/// <param name="File">The file that has the import: the project file, or a file it imports.</param>
/// <param name="Line">The line of the <c>Import</c> element there.</param>
/// <param name="Import">Its <c>Project</c> attribute as written.</param>
/// <param name="Path">The file that was looked for.</param>
internal sealed record MissingImport(ProjectKey Project, string File, int Line, string Import, string Path)
{
	/// <summary>How many imports a message names before it counts the rest.</summary>
	public const int Named = 5;
	
	/// <summary>The imports for a message, each once whatever its project's target frameworks: <c>App (App.csproj line 3: ..\Missing.props)</c>.</summary>
	public static string Describe(IEnumerable<MissingImport> imports)
	{
		var once = imports
			.DistinctBy(import => (import.Project.File, import.File, import.Line), ByFiles.Instance)
			.Select(import => $"{System.IO.Path.GetFileNameWithoutExtension(import.Project.File)} ({System.IO.Path.GetFileName(import.File)} line {import.Line}: {import.Import})")
			.ToArray()
		;
		
		return string.Join("; ", once.Take(Named)) + (once.Length > Named ? $", and {once.Length - Named} more" : "");
	}
	
	sealed class ByFiles : IEqualityComparer<(string Project, string File, int Line)>
	{
		public static readonly ByFiles Instance = new();
		
		public bool Equals((string Project, string File, int Line) x, (string Project, string File, int Line) y)
			=> x.Line == y.Line && SecurityBoundary.PathComparer.Equals(x.Project, y.Project) && SecurityBoundary.PathComparer.Equals(x.File, y.File);
		
		public int GetHashCode((string Project, string File, int Line) place)
			=> HashCode.Combine(place.Line, SecurityBoundary.PathComparer.GetHashCode(place.Project), SecurityBoundary.PathComparer.GetHashCode(place.File));
	}
}

/// <summary>
///     Manages Roslyn workspaces with LRU caching. When a .sln/.slnx is found above a .csproj,
///     loads the full solution so cross-project semantics (references, rename, implementations)
///     work naturally. Falls back to single-project or AdhocWorkspace when no solution exists.
///     Thread-safe for parallel agent access.
/// </summary>
internal sealed partial class WorkspaceManager : IDisposable
{
	record CacheEntry(WorkspaceInstance Instance, SecurityBoundary Boundary, DateTime LastAccess);
	
	// Every path-keyed structure here compares paths as the file system does (SecurityBoundary.PathComparer):
	// where names are case-sensitive Upper/ and upper/ are two directories, and a case-blind key would let
	// one workspace answer for the other (#390 review) — on Linux, and in a case-sensitive directory on
	// Windows or macOS (#391).
	readonly Dictionary<string, CacheEntry> cache = new(SecurityBoundary.PathComparer);
	
	// Secondary index: maps normalized .csproj paths → cache keys for solution-level entries.
	// Enables O(1) lookup when a tool passes a .csproj that's part of an already-loaded solution.
	readonly Dictionary<string, string> projectToCacheKey = new(SecurityBoundary.PathComparer)
	;
	
	readonly object     cacheLock = new();
	
	// Loads in progress, by the cache key they will be stored under (#377). Guarded by cacheLock;
	// the load itself runs outside it. A caller that needs a workspace whose load has already
	// started waits for that load instead of starting a second one: two design-time builds of
	// one solution race on its obj\ files, and one of them can drop references. The entry is
	// removed once the instance is in the cache, or once the load has failed — every caller
	// waiting on it then gets the failure, and the next call tries again.
	// How often every workspace was unloaded on request; under cacheLock. A load notes it when
	// it begins and is not kept when it has moved by the time the load is done.
	int unloads;
	
	readonly Dictionary<string, Lazy<WorkspaceInstance>> pendingLoads = new(SecurityBoundary.PathComparer);
	
	readonly int        maxCachedWorkspaces;
	readonly FileLogger logger;
	
	// Deferred disposal: evicted instances, and the ones UnloadAll unloads on request (#554), are
	// held here with a grace period so concurrent callers that already hold a reference can finish
	// before the instance is disposed. Swept on each eviction, by UnloadAll and in Dispose(). See
	// issue #145 item 1.
	readonly List<(WorkspaceInstance Instance, DateTime EvictedAt)> retired = new()
	;
	const    int RetiredGraceSeconds = 30;
	
	
	public WorkspaceManager(FileLogger logger)
	{
		this.logger         = logger;
		maxCachedWorkspaces = ServerArgs.Current.MaxCachedWorkspaces;
	}
	
	// ── Cache helper ─────────────────────────────────────────────────────────
	
	/// <summary>
	///     Resolves a path to a cached WorkspaceInstance, loading if necessary.
	///     For .csproj paths, searches upward for a .sln/.slnx and loads the full solution
	///     so all projects share one workspace. Falls back to single-project loading when
	///     no solution is found. Handles LRU eviction.
	/// </summary>
	WorkspaceInstance GetOrLoadInstance(string resolvedPath)
	{
		var normalizedPath = Path.GetFullPath(resolvedPath);
		
		// The root of a solution set is no workspace (#501). Whatever asks for one by it gets the
		// solutions to choose from, and never an AdhocWorkspace over all of them.
		if(IsSolutionSetRoot(normalizedPath))
			throw new Tools.SolutionSetNeedsSolutionException(SolutionSetRoot!, SolutionSetMembers());
		
		// Fast path: cache hit under short lock — doesn't block on workspace loading.
		WorkspaceInstance? hit    = null;
		string?            hitKey = null;
		
		// The loaded solutions, for a project file answered from a workspace that is none (below).
		(string Key, WorkspaceInstance Instance)[] solutions = [];
		
		var isProject = normalizedPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
		
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey) && cache.TryGetValue(mappedKey, out var mappedEntry)) {
				
				cache[mappedKey] = mappedEntry with { LastAccess = DateTime.UtcNow };
				
				(hit, hitKey) = (mappedEntry.Instance, mappedKey);
			}
			else if(cache.TryGetValue(normalizedPath, out var entry)) {
				
				cache[normalizedPath] = entry with { LastAccess = DateTime.UtcNow };
				
				(hit, hitKey) = (entry.Instance, normalizedPath);
			}
			
			if(hit is not null && isProject && hitKey!.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
				solutions = [..cache.Where(held => IsSolutionPath(held.Key)).Select(held => (held.Key, held.Value.Instance))];
		}
		
		if(hit is not null && !isProject)
			
			return hit;
		
		// Which workspace answers for a project file was settled when it was first asked for, and a
		// solution's projects change while it is loaded (#693). Asked of the loaded workspaces
		// alone, outside the lock: no file is read for a project that is where it was.
		if(hit is not null && IsSolutionPath(hitKey!)) {
			
			if(hit.FindCsprojForPath(normalizedPath) is not null)
				
				return hit;
			
			// The solution no longer holds it (taken out of the solution file, and reloaded), or
			// does not hold it yet: decided anew below, as for a path seen for the first time.
			lock(cacheLock)
				if(projectToCacheKey.TryGetValue(normalizedPath, out var stale) && SecurityBoundary.PathComparer.Equals(stale, hitKey))
					projectToCacheKey.Remove(normalizedPath);
		}
		else if(hit is not null) {
			
			// A project loaded on its own that a loaded solution has come to hold (added to the
			// solution file, or referenced by one of its projects, and reloaded) is that
			// solution's from here on, as it is when a solution is loaded after it (Publish).
			// Its own workspace stays cached until it is the one used longest ago.
			foreach(var (key, solution) in solutions)
				if(solution.HoldsProject(normalizedPath))
					lock(cacheLock)
						if(cache.TryGetValue(key, out var held) && ReferenceEquals(held.Instance, solution)) {
							
							projectToCacheKey[normalizedPath] = key;
							
							return solution;
						}
			
			return hit;
		}
		
		// Slow path: load outside lock so other tool calls can still hit the cache.
		// The cache key is decided first, from the path alone, so that a load in progress can be
		// found by it (#377). Cheap: a mode lookup and, for a .csproj, a walk up for a solution.
		var (cacheKey, load) = PlanLoad(normalizedPath);
		
		Lazy<WorkspaceInstance> pending;
		bool                    waiting;
		
		lock(cacheLock) {
			
			// Loaded while the key was being worked out.
			if(cache.TryGetValue(cacheKey, out var loaded)) {
				
				TouchAndAlias(cacheKey, loaded, normalizedPath);
				
				return loaded.Instance;
			}
			
			waiting = pendingLoads.TryGetValue(cacheKey, out pending!);
			
			if(!waiting) {
				
				// The load stores its own result, once, from inside the Lazy: a caller that waited on
				// it only ever reads the cache afterwards. Were every caller to store what it was
				// handed, one arriving after the instance had been stored and evicted again would put
				// a retired instance back — and the sweep would dispose it while it was cached.
				Lazy<WorkspaceInstance>? created = null;
				
				var began = unloads;
				
				created = new(() => Publish(load(), cacheKey, normalizedPath, created!, began), LazyThreadSafetyMode.ExecutionAndPublication);
				pending = created;
				pendingLoads[cacheKey] = created;
			}
		}
		
		// Logged outside the lock, which is kept free of anything slow (#277).
		if(waiting)
			logger.LogInfo("Load", $"Waiting for the load already in progress: {cacheKey}");
		
		WorkspaceInstance instance;
		
		try {
			instance = pending.Value;
		}
		catch {
			
			// Every caller waiting on this load gets the same exception (Lazy keeps it). The entry
			// goes, so that the next call loads afresh.
			lock(cacheLock)
				if(pendingLoads.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, pending))
					pendingLoads.Remove(cacheKey);
			
			throw;
		}
		
		// The path this caller came in by is remembered as well — but only while the cache still
		// holds this very instance. One evicted since is on its way to disposal, and never goes back.
		if(waiting)
			lock(cacheLock)
				if(cache.TryGetValue(cacheKey, out var entry) && ReferenceEquals(entry.Instance, instance))
					TouchAndAlias(cacheKey, entry, normalizedPath);
		
		return instance;
	}
	
	/// <summary>
	///     The cache key a project file is answered under. Callers hold <see cref="cacheLock"/>.
	///     A project file can be part of several loaded solutions (a contracts project its consumers
	///     reference as a project), and the index knows only the one loaded last. So a call that has
	///     settled on a solution (<see cref="CallLanding"/>) is answered from that solution wherever
	///     it holds the project: by every lookup alike, since the read that found a file and the
	///     write that changes it must not be two workspaces (#501).
	///     <para>
	///         The landing is the call's, read from an <see cref="AsyncLocal{T}"/>. Work that
	///         outlives the call (a timer, a watcher thread, a load another call waits on) captures
	///         it too, so nothing that runs in the background may come through here: it would be
	///         answered for a call that has ended. The watcher flush and the reload work on their
	///         own instance and never look one up.
	///     </para>
	/// </summary>
	bool TryMapped(string normalizedPath, out string key)
	{
		if(CallLanding.Current?.Solution is { } landed
			&& cache.TryGetValue(landed, out var entry)
			&& entry.Instance.HoldsProject(normalizedPath)) {
			
			key = landed;
			
			return true;
		}
		
		return projectToCacheKey.TryGetValue(normalizedPath, out key!);
	}
	
	// Callers hold cacheLock. Marks the entry used and lets the path find it directly next time.
	void TouchAndAlias(string cacheKey, CacheEntry entry, string normalizedPath)
	{
		cache[cacheKey] = entry with { LastAccess = DateTime.UtcNow };
		
		if(!SecurityBoundary.PathComparer.Equals(normalizedPath, cacheKey))
			projectToCacheKey[normalizedPath] = cacheKey;
	}
	
	/// <summary>
	///     Stores a workspace that has just been loaded, from inside the load's <see cref="Lazy{T}"/>
	///     — once per load, whoever else waits on it (#377). Returns the instance callers are to use:
	///     the one loaded, or one already cached for the same workspace under another path, in which
	///     case the one loaded is torn down.
	/// </summary>
	WorkspaceInstance Publish(WorkspaceInstance instance, string cacheKey, string normalizedPath, Lazy<WorkspaceInstance> pending, int began)
	{
		// A load that began before an unload on request (#603): it is the workspace the request
		// was to be rid of, loaded under the settings from before it. The calls that waited on
		// it use it, as calls in flight use an unloaded one, and it is not kept.
		var outlived = false;
		
		// Instances this insert must tear down: the one just loaded when another thread won the
		// race, or retired instances whose grace period has expired. Collected under cacheLock,
		// disposed after it (#277): WorkspaceInstance.Dispose waits on timer callbacks and
		// in-flight reloads, and every tool call resolves its workspace through cacheLock — one
		// teardown that stalled inside the lock stopped the whole server answering.
		List<WorkspaceInstance>? doomed = null;
		
		// The workspace this insert pushed out, said in the log once the lock is released.
		string? unloaded = null;
		
		// A solution answers for every project it holds. A project's own workspace also holds the
		// projects it is built from, and answers for those only where no solution above them
		// would (#693): a project beside a solution that references one of the solution's took
		// that project over for every later call, with less than its solution knows. Worked out
		// here, since it reads solution files and the lock is kept free of that.
		HashSet<string>? answersFor = null;
		
		if(!IsSolutionPath(cacheKey)) {
			
			answersFor = new(SecurityBoundary.PathComparer) { cacheKey };
			
			// Each directory is walked up from once and each solution file read once: the
			// projects a project is built from are mostly below one solution.
			var aboveOf = new Dictionary<string, string?>(SecurityBoundary.PathComparer);
			var listed  = new Dictionary<string, string[]?>(SecurityBoundary.PathComparer);
			
			try {
				
				foreach(var csproj in instance.ProjectPaths) {
					
					if(Path.GetDirectoryName(csproj) is not { } directory) {
						
						answersFor.Add(csproj);
						continue;
					}
					
					if(!aboveOf.TryGetValue(directory, out var above))
						aboveOf[directory] = above = FindSolutionFileUpwards(directory) is { } found ? Path.GetFullPath(found) : null;
					
					if(above is null) {
						
						answersFor.Add(csproj);
						continue;
					}
					
					if(!listed.TryGetValue(above, out var projects))
						listed[above] = projects = ListedBy(above);
					
					if(!SolutionHolds(above, csproj, projects))
						answersFor.Add(csproj);
				}
			}
			catch(Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or ArgumentException) {
				
				// Not a reason to lose the workspace that was just loaded: it answers for its own
				// project file, and for the rest as far as this got.
				logger.LogInfo("Load", $"Which of its projects {cacheKey} answers for was not worked out to the end: {ex.GetType().Name}: {ex.Message}");
			}
		}
		
		try {
			
			lock(cacheLock) {
				
				if(pendingLoads.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, pending))
					pendingLoads.Remove(cacheKey);
				
				if(began != unloads) {
					
					outlived = true;
					
					retired.Add((instance, DateTime.UtcNow));
					
					return instance;
				}
				
				if(TryMapped(normalizedPath, out var raceKey)
					&& cache.TryGetValue(raceKey, out var raceEntry)) {
					
					doomed         = [instance];
					cache[raceKey] = raceEntry with { LastAccess = DateTime.UtcNow };
					
					return raceEntry.Instance;
				}
				
				if(cache.TryGetValue(cacheKey, out var existing)) {
					
					doomed = [instance];
					
					// Record the alias even on a lost race, or the next call for this path would
					// slow-path load-and-discard again (see below).
					TouchAndAlias(cacheKey, existing, normalizedPath);
					
					return existing.Instance;
				}
				
				// Nor one that a loaded workspace answers for already.
				foreach(var csproj in instance.ProjectPaths)
					if(answersFor is null
						|| answersFor.Contains(csproj) && (SecurityBoundary.PathComparer.Equals(csproj, cacheKey) || !cache.ContainsKey(projectToCacheKey.GetValueOrDefault(csproj) ?? "")))
						projectToCacheKey[csproj] = cacheKey;
				
				// Adhoc instances are keyed by RootPath (the containing directory) but don't populate
				// ProjectPaths, so a .csproj-resolving request in adhoc mode would miss both fast-path
				// lookups on every call — re-loading and discarding a full AdhocWorkspace each time,
				// and bypassing the keyed lookups in WriteAndInvalidate/ApplyChanges/InvalidateFile
				// (losing FSW suppression). Alias the requested path to the cache key it landed on.
				if(!SecurityBoundary.PathComparer.Equals(normalizedPath, cacheKey))
					projectToCacheKey[normalizedPath] = cacheKey;
				
				if(cache.Count >= maxCachedWorkspaces) {
					
					var lru = cache.OrderBy(kvp => kvp.Value.LastAccess).First();
					
					cache.Remove(lru.Key);
					
					unloaded = lru.Key;
					
					var staleKeys = projectToCacheKey
						.Where(kvp => SecurityBoundary.PathComparer.Equals(kvp.Value, lru.Key))
						.Select(kvp => kvp.Key)
						.ToArray()
					;
					
					foreach(var k in staleKeys)
						projectToCacheKey.Remove(k);
					
					// Defer disposal — concurrent callers may still hold a reference.
					retired.Add((lru.Value.Instance, DateTime.UtcNow))
					;
					doomed = SweepRetired();
				}
				
				// The instance's own, which it keeps in step with the projects it holds (#541).
				var boundary = instance.Boundary;
				
				cache[cacheKey] = new CacheEntry(instance, boundary, DateTime.UtcNow);
				
				return instance;
			}
		}
		finally {
			
			// A session that works across more solutions than the server keeps sees one load
			// again at its next use (#501): without this line the log showed the load and not why.
			if(unloaded is not null)
				logger.LogInfo("Load", $"Unloaded {unloaded} to make room for {cacheKey}: the server keeps {maxCachedWorkspaces} workspaces, and this one was used longest ago. It loads again at its next use.");
			
			if(doomed is { Count: > 0 })
				DisposeDetached(doomed);
			
			if(outlived) {
				
				logger.LogInfo("Load", $"A load of {cacheKey} that began before an unload on request is not kept. It loads again at its next use.");
				
				try {
					instance.Retire();
				}
				catch(Exception ex) {
					logger.LogError("Dispose", $"A workspace loaded across an unload was not retired cleanly: {ex.GetType().Name}: {ex.Message}");
				}
				
				SweepRetiredLater();
			}
		}
	}
	
	/// <summary>
	///     Where a path's workspace will be cached, and how to load it — decided before the load, so
	///     that a load in progress can be found by its key (#377). The routing is the one the load
	///     always followed: adhoc when the effective mode says so, a solution as itself, a .csproj
	///     through the solution above it when there is one, and anything else as a directory.
	/// </summary>
	(string CacheKey, Func<WorkspaceInstance> Load) PlanLoad(string normalizedPath)
	{
		// Route on the *requested* effective mode, not just the post-hoc ResolvedMode — on a
		// fresh process ResolvedMode is still Auto (EnsureReady only runs inside the
		// WorkspaceInstance constructor, after routing has committed), so the first .csproj
		// load in adhoc mode would wrongly take the MSBuild branch and fail (#229).
		// ResolvedMode == Adhoc stays as a fallback: once the process has skipped MSBuild
		// registration, MSBuildWorkspace can never work, whatever this path requests.
		if(MSBuildBootstrap.ResolvedMode == WorkspaceMode.Adhoc
			|| ProjectConfig.EffectiveWorkspaceMode(normalizedPath, logger) == WorkspaceMode.Adhoc) {
			
			// An adhoc instance is keyed by its RootPath, which is exactly this directory.
			var directory = Directory.Exists(normalizedPath) ? normalizedPath : Path.GetDirectoryName(normalizedPath)!;
			
			return (directory, () => WorkspaceInstance.ForDirectory(directory, logger));
		}
		
		if(IsSolutionPath(normalizedPath))
			
			return (normalizedPath, () => WorkspaceInstance.ForSolution(normalizedPath, logger));
		
		if(normalizedPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
			
			var solutionPath = FindSolutionFileUpwards(Path.GetDirectoryName(normalizedPath)!);
			
			if(solutionPath is not null) {
				
				var solutionKey = Path.GetFullPath(solutionPath);
				
				if(SolutionHolds(solutionKey, normalizedPath, ListedBy(solutionKey)))
					
					return (solutionKey, () => WorkspaceInstance.ForSolution(solutionPath, logger));
				
				// A project the solution above it does not hold (#693): an editor extension kept
				// beside the solution, a project made a moment ago. Loaded with that solution it was
				// in no workspace at all, and every tool over a compilation refused it, while
				// restore, build and the edit tools took the same path. Without a solution above
				// it, it was always a workspace of its own.
				logger.LogInfo("Load", $"{normalizedPath} is neither listed in {solutionKey}, the solution above it, nor held by it as loaded: a workspace of its own.");
			}
			
			return (normalizedPath, () => WorkspaceInstance.ForProject(normalizedPath, logger));
		}
		
		return (normalizedPath, () => WorkspaceInstance.ForDirectory(normalizedPath, logger));
	}
	
	// ── Public API ───────────────────────────────────────────────────────────
	
	public Compilation GetCompilation(string resolvedProjectPath)
	{
		var instance = GetOrLoadInstance(resolvedProjectPath);
		
		return instance.GetCompilation(Path.GetFullPath(resolvedProjectPath));
	}
	
	public Solution GetSolution(string resolvedProjectPath)
	{
		var instance = GetOrLoadInstance(resolvedProjectPath);
		
		return instance.GetSolution();
	}
	
	/// <summary>
	///     Load-health warnings for the workspace serving this path: MSBuild load failures and
	///     projects whose metadata references were silently dropped by the design-time build.
	/// </summary>
	public string[] GetLoadWarnings(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).LoadWarnings;

	/// <summary>Load-health snapshot for the workspace serving this path — see <see cref="WorkspaceHealth"/>.</summary>
	public WorkspaceHealth GetHealth(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).Health;
	
	/// <summary>
	///     The packages <paramref name="project"/> declares that its restore does not hold (#603), read off its
	///     project files and its assets file as they are on disk now; empty where nothing can be said. Not part
	///     of <see cref="WorkspaceHealth"/>: it is asked only by an answer that has errors to explain.
	/// </summary>
	internal static string[] DeclaredNotRestored(Project project, SecurityBoundary boundary, string configuration)
		=> WorkspaceInstance.DeclaredNotRestored(project, boundary, configuration);
	
	/// <summary>The configuration and properties the workspace serving this path is evaluated under (#603).</summary>
	public BuildSettings GetBuildSettings(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).Settings;
	
	/// <summary>UTC time of the last disk-sync event for the workspace serving this path.</summary>
	public DateTime GetLastSyncedUtc(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).LastSyncedUtc;
	
	/// <summary>Solution snapshot without triggering a pending reload — see WorkspaceInstance.PeekSolution.</summary>
	public Solution PeekSolution(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).PeekSolution();
	
	public Project GetProject(string resolvedProjectPath)
	{
		var instance = GetOrLoadInstance(resolvedProjectPath);
		
		return instance.GetProject(Path.GetFullPath(resolvedProjectPath));
	}
	
	public (string RootPath, bool IsMSBuild, string? CsprojPath) GetWorkspaceInfo(string resolvedProjectPath)
	{
		var instance   = GetOrLoadInstance(resolvedProjectPath);
		var csprojPath = instance.FindCsprojForPath(Path.GetFullPath(resolvedProjectPath));
		
		return (instance.RootPath, instance.IsMSBuild, csprojPath);
	}
	
	public SecurityBoundary GetSecurityBoundary(string resolvedProjectPath)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey)
				&& cache.TryGetValue(mappedKey, out var mapped))
				
				return mapped.Boundary;
			
			if(cache.TryGetValue(normalizedPath, out var direct))
				
				return direct.Boundary;
		}
		
		// Not cached yet — load the workspace (which creates and caches the boundary). Twice at
		// most: a reload on request can empty the cache between the load and the lookup (#554),
		// which only an eviction could before, and the workspace is then simply loaded again.
		for(var attempt = 0; attempt < 2; attempt++) {
			
			GetOrLoadInstance(resolvedProjectPath);
			
			lock(cacheLock) {
				
				if(TryMapped(normalizedPath, out var mappedKey2)
					&& cache.TryGetValue(mappedKey2, out var mapped2))
					
					return mapped2.Boundary;
				
				if(cache.TryGetValue(normalizedPath, out var direct2))
					
					return direct2.Boundary;
			}
		}
		
		throw new InvalidOperationException($"Workspace loaded but no boundary found for '{normalizedPath}'.");
	}
	
	
	/// <summary>
	///     Takes in what changed on disk in the workspace serving this path, before a call
	///     compiles — see <c>WorkspaceInstance.CatchUp</c>. Outside the cache lock: it reads files.
	/// </summary>
	public void CatchUp(string resolvedProjectPath)
		=> GetOrLoadInstance(resolvedProjectPath).CatchUp();
	
	
	/// <summary>
	///     Flags a full reload of the workspace serving this path — see <c>WorkspaceInstance.RequestReload</c>.
	///     A workspace that is not loaded has nothing to flag: its first load reads the new state.
	/// </summary>
	public void RequestReload(string resolvedProjectPath, string reason)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey) && cache.TryGetValue(mappedKey, out var entry))
				entry.Instance.RequestReload(reason);
			else if(cache.TryGetValue(normalizedPath, out var directEntry))
				directEntry.Instance.RequestReload(reason);
		}
	}
	

	public void InvalidateFile(string resolvedProjectPath, string fullPath)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		
		// Written through the root of a solution set (#501): a file no solution is above, which a
		// loaded one may still be evaluated from (a Directory.Build.props beside the repositories).
		// Only a workspace with something at or below the file's directory can be: MSBuild
		// imports upward, and a source file is a project's from its directory down. Passed to
		// every workspace, a new source file or a props file anywhere under the root would flag
		// a full reload of all of them, since each takes an unknown one for its own.
		if(IsSolutionSetRoot(normalizedPath)) {
			
			WorkspaceInstance[] held;
			
			lock(cacheLock)
				held = [..cache.Values.Select(entry => entry.Instance)];
			
			if(Path.GetDirectoryName(Path.GetFullPath(fullPath)) is not { } directory)
				
				return;
			
			// And a workspace the file is inside, or that holds it already from wherever it is:
			// a source a project compiles from beside its own directory, a props file imported
			// by its path. Those are the workspace's own to classify, as before.
			foreach(var instance in held)
				if(SecurityBoundary.StartsWithPath(fullPath, instance.RootPath)
					|| SecurityBoundary.StartsWithPath(instance.RootPath, directory)
					|| instance.ProjectPaths.Any(project => SecurityBoundary.StartsWithPath(project, directory))
					|| instance.PeekSolution().GetDocumentIdsWithFilePath(fullPath).Length > 0)
					instance.InvalidateFile(fullPath);
			
			return;
		}
		
		WorkspaceInstance? own = null;
		
		lock(cacheLock) {
			
			// Check secondary index (solution-level entries).
			if(TryMapped(normalizedPath, out var mappedKey)
				&& cache.TryGetValue(mappedKey, out var entry))
				own = entry.Instance;
			else if(cache.TryGetValue(normalizedPath, out var directEntry))
				own = directEntry.Instance;
			
			own?.InvalidateFile(fullPath);
		}
		
		InvalidateInOthers(own, fullPath);
	}
	
	
	/// <summary>
	///     Passes a file the server has just written to every other loaded workspace that holds it
	///     as a document (#501). One file is a document of several workspaces where solutions share
	///     a project, and the write updated the one the call was in. The others would take the new
	///     text from their file watcher, a debounce later and only where the watcher covers the
	///     directory, so the next call through a consumer's solution could still read the old text.
	/// </summary>
	void InvalidateInOthers(WorkspaceInstance? own, string fullPath, string? movedFromPath = null)
	{
		WorkspaceInstance[] held;
		
		lock(cacheLock) {
			
			// With no workspace of its own (it was pushed from the cache before the write), every
			// loaded one is another.
			if(cache.Count < (own is null ? 1 : 2))
				
				return;
			
			held = [..cache.Values.Select(entry => entry.Instance).Where(instance => !ReferenceEquals(instance, own))];
		}
		
		var directory = Path.GetDirectoryName(fullPath);
		
		foreach(var instance in held) {
			
			// A workspace on its way out (pushed from the cache while this call ran) is disposed
			// on another thread. The file is written by now: telling the others is a courtesy,
			// and must not turn a write that succeeded into a failed call.
			try {
				
				var solution = instance.PeekSolution();
				
				// A document already, or a file in the directory of one of its projects: a new
				// source file of a shared project is no document yet, and is the workspace's own
				// to classify as it is for the one the call was in.
				if(solution.GetDocumentIdsWithFilePath(fullPath).Length > 0
					|| (directory is not null && instance.ProjectPaths.Any(project => Path.GetDirectoryName(project) is { } projectDirectory && SecurityBoundary.StartsWithPath(directory, projectDirectory))))
					instance.InvalidateFile(fullPath);
				
				// The name a file was moved from is a document that is gone.
				if(movedFromPath is not null && solution.GetDocumentIdsWithFilePath(movedFromPath).Length > 0)
					instance.InvalidateFile(movedFromPath);
			}
			catch(Exception ex) when(ex is ObjectDisposedException or InvalidOperationException) {
				logger.LogInfo("Sync", $"A workspace being unloaded was not told of the write to {fullPath}: {ex.GetType().Name}");
			}
		}
	}
	
	/// <summary>
	///     Applies an updated solution to the workspace and writes changed documents to disk
	///     (MSBuildWorkspace only). The file watchers stay live during the write (#358): their reports of
	///     the written files are held back (<c>applyingPaths</c>) until the apply ends, and are then recognised
	///     as the server's own write, so no reload loop starts. Use this instead of direct file I/O + <see cref="InvalidateFile"/>
	///     for tools that already hold the updated <see cref="Solution"/> in memory.
	/// </summary>
	public bool ApplyChanges(string resolvedProjectPath, Solution newSolution)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey)
				&& cache.TryGetValue(mappedKey, out var entry)) {
				
				if(entry.Instance.ApplyChangesToDisk(newSolution))
					
					return true;
				
				entry.Instance.MarkReloadNeeded(normalizedPath);
				
				return false;
			}
			
			if(cache.TryGetValue(normalizedPath, out var directEntry)) {
				
				if(directEntry.Instance.ApplyChangesToDisk(newSolution))
					
					return true;
				
				directEntry.Instance.MarkReloadNeeded(normalizedPath);
				
				return false;
			}
			
			return false;
		}
	}
	
	public bool TryApplyTextChange(string resolvedProjectPath, string fullPath, SourceText text)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		
		WorkspaceInstance? own = null;
		
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey)
				&& cache.TryGetValue(mappedKey, out var entry))
				own = entry.Instance;
			else if(cache.TryGetValue(normalizedPath, out var directEntry))
				own = directEntry.Instance;
			
			if(own is null || !own.TryApplyTextChange(fullPath, text))
				
				return false;
		}
		
		// The file is written. A workspace that did not apply it is told by the fallback's write.
		InvalidateInOthers(own, fullPath);
		
		return true;
	}
	
	public Task WriteAndInvalidate(string resolvedProjectPath, string fullPath, Func<Task> write)
	=> WriteAndInvalidate(resolvedProjectPath, fullPath, null, write);
	
	public async Task WriteAndInvalidate(string resolvedProjectPath, string fullPath, string? movedFromPath, Func<Task> write)
	{
		var normalizedPath = Path.GetFullPath(resolvedProjectPath);
		WorkspaceInstance? instance = null;
		
		// Grab the instance reference under the lock but await the write outside it.
		lock(cacheLock) {
			
			if(TryMapped(normalizedPath, out var mappedKey)
				&& cache.TryGetValue(mappedKey, out var entry))
				
				instance = entry.Instance;
			
			else if(cache.TryGetValue(normalizedPath, out var directEntry))
				instance = directEntry.Instance;
		}
		
		if(instance is not null) {
			
			await instance.WriteAndInvalidate(fullPath, movedFromPath, write);
			
			InvalidateInOthers(instance, fullPath, movedFromPath);
		}
		else
			// No cached workspace — write directly. A concurrent thread could load the
			// workspace between the null-check and the write, but the resulting FSW event
			// is self-healing: the debounce timer re-reads the (correct) file from disk.
			await write()
			;
		
		if(instance is not null)
			
			return;
		
		// Through the root of a solution set no instance was looked up; see InvalidateFile.
		if(IsSolutionSetRoot(normalizedPath))
			InvalidateFile(normalizedPath, fullPath);
		
		// The workspace the call resolved was pushed from the cache before its write (#605: a
		// batch whose edits name more workspaces than the cache holds). Another that is still
		// loaded may hold the file as a document, from outside the root its watcher covers, and
		// would keep the old text.
		else
			InvalidateInOthers(null, fullPath, movedFromPath);
	}
	
	
	// ── Retired instance management ──────────────────────────────────────
	
	/// <summary>
	///     Collects retired instances whose grace period has elapsed for disposal after the lock is released.
	///     Must be called under <see cref="cacheLock"/> while mutating <see cref="retired"/>.
	/// </summary>
	List<WorkspaceInstance> SweepRetired()
	{
		var cutoff  = DateTime.UtcNow.AddSeconds(-RetiredGraceSeconds);
		var expired = new List<WorkspaceInstance>();
		
		for(var i = retired.Count - 1; i >= 0; i--) {
			
			if(retired[i].EvictedAt < cutoff) {
				
				expired.Add(retired[i].Instance);
				retired.RemoveAt(i);
			}
		}
		
		return expired;
	}
	
	/// <summary>
	///     Disposes evicted instances on the thread pool, never under <see cref="cacheLock"/>.
	///     <see cref="WorkspaceInstance.Dispose"/> bounds each of its waits, so a stalled teardown
	///     costs one pool thread for a few quiesce timeouts, logs, and leaks that one instance —
	///     it can no longer block tool calls for unrelated workspaces (#277).
	/// </summary>
	void DisposeDetached(List<WorkspaceInstance> instances)
	{
		_ = Task.Run(() => {
			
			foreach(var instance in instances) {
				
				try {
					instance.Dispose();
				}
				catch(Exception ex) {
					// Nothing above this on a pool thread — an escape would take the process down.
					logger.LogError("Dispose", $"Evicted workspace teardown failed: {ex.GetType().Name}: {ex.Message}");
				}
			}
		});
	}
	
	/// <summary>
	///     The file watching of every workspace the server holds (#495): how many watch roots each
	///     has live, which is how many watcher instances the server takes from the system, and the
	///     roots that are not watched. Read from the cache without loading anything.
	/// </summary>
	public (string Root, WatchStatus? Status, ProjectKey[] NotRestored, BuildSettings Settings)[] DescribeWatching()
	{
		WorkspaceInstance[] held;
		
		lock(cacheLock)
			held = [..cache.Values.Select(entry => entry.Instance)];
		
		return [..held.Select(instance => (instance.Watching.Root, instance.Watching.Status, instance.Health.ProjectsNotRestored, instance.Settings))];
	}
	
	/// <summary>
	///     Disposes what was retired once its grace period is over. Nothing else sweeps the retired
	///     list until the next eviction, which may never come.
	/// </summary>
	void SweepRetiredLater()
		=> _ = Task.Run(async () => {
			
			await Task.Delay(TimeSpan.FromSeconds(RetiredGraceSeconds + 1));
			
			List<WorkspaceInstance> expired;
			
			lock(cacheLock)
				expired = SweepRetired();
			
			if(expired.Count > 0)
				DisposeDetached(expired);
		});
	
	/// <summary>
	///     Unloads every workspace the server holds, so that the next call for each loads it from disk
	///     as a server that has just started would (#554): a first load, where a reload weighs its
	///     result against the live workspace and may keep the old one. This is what ending the
	///     process was for, without the process ending: a client that does not start a stdio server
	///     again left the agent without any tool.
	///     <para>
	///         The instances are retired as an evicted one is, since calls in flight still hold
	///         them, but they stop watching and reloading at once (<c>WorkspaceInstance.Retire</c>):
	///         a new workspace over the same tree would otherwise share the system's watchers and
	///         the MSBuild gate with them for the grace period, and a server short of watchers or
	///         stuck in a reload is what this is the remedy for. Nothing else sweeps
	///         the retired list until the next eviction, which may never come, so the sweep is
	///         scheduled here. A load in progress is not waited for by any later call and does
	///         not store its result (#603): it would be the workspace from before the request,
	///         under the settings from before it.
	///     </para>
	/// </summary>
	public string[] UnloadAll()
	{
		string[]                keys;
		WorkspaceInstance[]     unloaded;
		List<WorkspaceInstance> doomed;
		
		lock(cacheLock) {
			
			keys     = [..cache.Keys];
			unloaded = [..cache.Values.Select(entry => entry.Instance)];
			
			cache.Clear();
			projectToCacheKey.Clear();
			
			// A load in progress began before this request: no call from here on waits for it,
			// and it does not store what it loads (Publish).
			pendingLoads.Clear();
			unloads++;
			
			var now = DateTime.UtcNow;
			
			foreach(var instance in unloaded)
				retired.Add((instance, now));
			
			doomed = SweepRetired();
		}
		
		foreach(var instance in unloaded) {
			
			try {
				instance.Retire();
			}
			catch(Exception ex) {
				// The workspace is out of the cache either way; its teardown disposes the watchers again.
				logger.LogError("Dispose", $"An unloaded workspace was not retired cleanly: {ex.GetType().Name}: {ex.Message}");
			}
		}
		
		if(doomed.Count > 0)
			DisposeDetached(doomed);
		
		if(unloaded.Length > 0)
			SweepRetiredLater();
		
		ForgetDefaultWorkspace();
		
		foreach(var key in keys)
			logger.LogInfo("Load", $"Unloaded {key} on request. It loads again at its next use.");
		
		return keys;
	}
	

	// ── A solution for one search (#555) ─────────────────────────────────
	
	/// <summary>How a borrowed solution came to be loaded.</summary>
	internal enum BorrowKind
	{
		/// <summary>The cache held it already.</summary>
		Loaded,
		
		/// <summary>Loaded for the borrower and kept: the cache had a free place.</summary>
		Kept,
		
		/// <summary>Loaded for the borrower alone, and unloaded when it is given back.</summary>
		Unloaded,
	}
	
	/// <summary>
	///     A solution to search, how it was had, and whether its workspace loaded without the
	///     problems that leave a search of it short (<see cref="WorkspaceHealth.IsHealthy"/>).
	///     Disposed when the search is over, which unloads a workspace that was loaded for it alone.
	/// </summary>
	internal sealed class Borrowed(Solution solution, BorrowKind kind, bool healthy, Action? giveBack) : IDisposable
	{
		public Solution   Solution => solution;
		public BorrowKind Kind     => kind;
		public bool       Healthy  => healthy;
		
		public void Dispose() => Interlocked.Exchange(ref giveBack, null)?.Invoke();
	}
	
	/// <summary>
	///     The solution of a solution file, for a search across the solutions of a set (#555),
	///     without the cache paying for it: a loaded workspace is read where it is, and one that is
	///     not loaded is loaded and never pushes another out. #501 left a search over every
	///     solution out because loading twenty one after another empties the cache of what the
	///     session works on; a load that is given back does not.
	///     <para>
	///         A workspace loaded here is kept when the cache has a free place: a search cut short
	///         by its time limit then gets further when it is asked again, where it would start
	///         over each time. It is kept as the one used longest ago, so that it is the first to
	///         go when a call needs the place. With no place free it is retired as soon as it is
	///         loaded (its watchers and reloads serve nobody) and disposed when it is given back;
	///         the solution it was loaded into is a snapshot, and is read after that.
	///     </para>
	///     <para>
	///         Such a load is in nobody's way but the MSBuild gate's, which every load takes. It
	///         is not entered in <see cref="pendingLoads"/>: a call that waited on it would be
	///         handed an instance this method disposes. A load of the same solution that another
	///         call has started is waited for instead, and is that call's to store.
	///     </para>
	/// </summary>
	public Borrowed Borrow(string solutionPath)
	{
		var (cacheKey, load) = PlanLoad(Path.GetFullPath(solutionPath));
		
		WorkspaceInstance? held;
		bool               loading;
		
		// Not marked as used: the search is not what the session works on, and must not decide
		// which workspace goes next.
		lock(cacheLock) {
			
			held    = cache.TryGetValue(cacheKey, out var entry) ? entry.Instance : null;
			loading = held is null && pendingLoads.ContainsKey(cacheKey);
		}
		
		if(held is null && loading)
			held = GetOrLoadInstance(cacheKey);
		
		if(held is not null)
			
			return new(held.GetSolution(), BorrowKind.Loaded, held.Health.IsHealthy, null);
		
		var instance = load();
		var kept     = false;
		
		lock(cacheLock) {
			
			// Loaded by another call in the meantime: that one is the workspace, and this one goes.
			held = cache.TryGetValue(cacheKey, out var entry) ? entry.Instance : null;
			
			if(held is null && cache.Count < maxCachedWorkspaces && !pendingLoads.ContainsKey(cacheKey)) {
				
				// A project another loaded solution holds stays answered from there: this load
				// was asked for by a search, not by a call that works in the solution.
				foreach(var csproj in instance.ProjectPaths)
					projectToCacheKey.TryAdd(csproj, cacheKey);
				
				cache[cacheKey] = new CacheEntry(instance, instance.Boundary, DateTime.MinValue);
				kept            = true;
			}
		}
		
		if(kept) {
			
			logger.LogInfo("Load", $"Kept {cacheKey}, loaded for a search across solutions: the server keeps {maxCachedWorkspaces} workspaces and had a place free.");
			
			return new(instance.GetSolution(), BorrowKind.Kept, instance.Health.IsHealthy, null);
		}
		
		if(held is not null) {
			
			DisposeDetached([instance]);
			
			return new(held.GetSolution(), BorrowKind.Loaded, held.Health.IsHealthy, null);
		}
		
		Solution solution;
		bool     healthy;
		
		try {
			
			solution = instance.PeekSolution();
			healthy  = instance.Health.IsHealthy;
			instance.Retire();
		}
		catch {
			
			DisposeDetached([instance]);
			
			throw;
		}
		
		return new(solution, BorrowKind.Unloaded, healthy, () => {
			
			DisposeDetached([instance]);
			logger.LogInfo("Load", $"Unloaded {cacheKey} again, loaded for a search across solutions: the server keeps {maxCachedWorkspaces} workspaces and had no place free.");
		});
	}
	
	
	public void Dispose()
	{
		// Snapshot under the lock, tear down outside it — the same rule as eviction (#277).
		// Shutdown stays synchronous so the host waits for the teardown, which
		// WorkspaceInstance.Dispose bounds per instance.
		List<WorkspaceInstance> all;
		
		lock(cacheLock) {
			
			all = [.. cache.Values.Select(entry => entry.Instance), .. retired.Select(r => r.Instance)];
			
			cache.Clear();
			projectToCacheKey.Clear();
			retired.Clear();
		}
		
		foreach(var instance in all) {
			
			try {
				instance.Dispose();
			}
			catch(Exception ex) {
				// One failed teardown must not skip the rest on shutdown.
				logger.LogError("Dispose", $"Workspace teardown failed on shutdown: {ex.GetType().Name}: {ex.Message}");
			}
		}
	}

}
