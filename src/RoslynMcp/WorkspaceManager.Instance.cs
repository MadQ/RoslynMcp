using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	/// <summary>
	///     Encapsulates a single Roslyn workspace — loaded from a solution, a single .csproj,
	///     or a directory (AdhocWorkspace). Supports multi-project solutions with per-project
	///     compilation caching.
	/// </summary>
	sealed partial class WorkspaceInstance : IDisposable
	{
		enum LoadMode { Solution, Project, Adhoc }
		
		private Workspace            workspace;
		private readonly string      rootPath;
		private readonly bool        isMSBuild;
		private ProjectId            defaultProjectId;
		private readonly ReaderWriterLockSlim @lock = new();
		private          WorkspaceWatchSet?   watchSet;
		
		// Which directories this workspace stays out of. Fixed for the life of the instance, like
		// the rest of the project configuration: read once the root is known, before any walk.
		private          IgnoreRules          ignoreRules = IgnoreRules.BuiltIn;
		
		// Two parts of the work that need none of this instance's state, only what is fixed at
		// construction, and are nested types for that reason: what a changed path means for the
		// workspace, and where a path leads when links are followed. Each is given what it
		// needs and cannot reach back into the instance.
		private readonly EditClassifier       edits;
		private readonly LinkResolver         links;
		
		// When construction began. Changes made on disk after this and before the watchers are
		// live produced no event; ReconcileMissedChanges picks them up by timestamp.
		private readonly DateTime             constructedUtc = DateTime.UtcNow;
		
		// Maps normalized .csproj paths → ProjectIds for all projects in the workspace. Keyed as the file
		// system compares names: on Linux Same/same.csproj is not Same/Same.csproj (#390 review).
		private readonly Dictionary<string, ProjectId> projectMap = new(SecurityBoundary.PathComparer)
		;
		
		// Per-project compilation cache — cleared on any file change.
		private readonly Dictionary<ProjectId, Compilation> compilationCache = new()
		;
		
		// Incremented on each file-system change that requires a reload; cleared after reload completes.
		// Using a generation counter rather than a bool so a change arriving during a load is not lost.
		private volatile int reloadVersion
		;
		
		// Set early in Dispose so the timer callback can exit cleanly before the workspace is torn down.
		private volatile bool disposed
		;
		
		// Set when the instance leaves the cache on request (Retire), a grace period before it is
		// disposed (#554). Whatever the instance would start by itself from then on is for nobody:
		// a reload, a retry, a flush of changes. The calls still holding it read it as it is.
		private volatile bool retired;
		
		bool Gone => disposed || retired;
		

		// The path used to load this workspace (solution or csproj), for reloading.
		private readonly string     loadPath
		;
		private readonly LoadMode   loadMode;
		private readonly FileLogger logger;
		
		// Load-health warnings: WorkspaceFailed failures captured during the MSBuild load, plus
		// post-load findings (projects whose metadata references were silently dropped by a
		// contended design-time build). Repopulated on every full load/reload.
		private readonly ConcurrentQueue<string> loadWarnings = new();
		
		/// <summary>Snapshot of load-health warnings, for surfacing in info tools: as <see cref="Told"/> gives them.</summary>
		public string[] LoadWarnings => Told([..loadWarnings]);
		
		// The warnings as last handed out, for the workspace and the warnings they were made from:
		// a reload brings new ones before it is known whether its workspace is kept.
		sealed record HeldInText(Workspace For, string[] Raw, string[] Told);
		
		private volatile HeldInText? heldInText;
		
		/// <summary>
		///     <paramref name="warnings"/> as an answer may say them (#681): MSBuild's message for a
		///     project it failed on quotes the value it could not use, and that value can be an
		///     environment variable of the server which the project file reads. The values of such
		///     variables are taken out (<see cref="Tools.ProjectEvaluation.ReadInText"/>). Only what
		///     is handed out: <see cref="loadWarnings"/> itself keeps MSBuild's text, which the health
		///     check reads project paths from, and the log's own lines are the user's. The server's
		///     own sentences (<see cref="RecordUnhealthyLoad"/>) are given as they are: they name
		///     projects, and quote nothing.
		///     <para>
		///         The warnings are those of the last load, which may be a reload that was discarded,
		///         while the workspace is still the one before it: so the files read are those of the
		///         live solution's projects and of every project file a warning names, and what is kept
		///         is kept for these warnings and this workspace, not for the workspace alone.
		///     </para>
		/// </summary>
		string[] Told(string[] warnings)
		{
			if(warnings.Length == 0 || !isMSBuild)
				
				return warnings;
			
			Workspace live;
			
			@lock.EnterReadLock();
			
			try {
				live = workspace;
			}
			finally {
				@lock.ExitReadLock();
			}
			
			if(heldInText is { } kept && ReferenceEquals(kept.For, live) && kept.Raw.AsSpan().SequenceEqual(warnings))
				
				return kept.Told;
			
			bool SetBySession(string name) => Settings.Properties.Any(set => set.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
			
			Tools.ProjectEvaluation.EnvironmentValues values;
			
			try {
				var projectFiles = new HashSet<string>(live.CurrentSolution.Projects.Select(project => project.FilePath).OfType<string>(), SecurityBoundary.PathComparer);
				var unread       = false;
				
				foreach(var warning in warnings)
					if(!ownWarnings.ContainsKey(warning))
						foreach(System.Text.RegularExpressions.Match named in projectFileInText.Matches(warning)) {
							
							// A project file the boundary refuses cannot be asked what it reads.
							if(!Boundary.IsPathAllowed(named.Value))
								unread = true;
							
							else if(File.Exists(named.Value))
								projectFiles.Add(Path.GetFullPath(named.Value));
						}
				
				values = Tools.ProjectEvaluation.ReadInText(projectFiles, Boundary, SetBySession, everyVariable: unread);
			}
			catch(Exception ex) when(ex is not OperationCanceledException) {
				
				// The files could not be asked: every variable that is no path counts as read.
				logger.LogInfo("Workspace", $"WARN: the project files could not be read for the load warnings ({ex.GetType().Name}: {ex.Message}); every environment value is taken out of them");
				
				values = Tools.ProjectEvaluation.ReferencedEnvironment([], SetBySession, everyVariable: true, notPaths: true);
			}
			
			string[] told = [..warnings.Select(warning => ownWarnings.ContainsKey(warning) ? warning : values.Redact(warning))];
			
			heldInText = new(live, warnings, told);
			
			return told;
		}

		// A rooted path to a project file in a message, up to its extension: MSBuild names the
		// file it failed on in quotes that differ by language. What is found is asked of the file
		// system, so a match that began too early in the sentence is no file and is passed over.
		static readonly System.Text.RegularExpressions.Regex projectFileInText = new(@"(?:[A-Za-z]:[\\/]|\\\\|/)[^'""\r\n<>|*?]*?\.[A-Za-z]{2}proj\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

		// The server's own sentences among the warnings, by their text: few, and the same at every load.
		readonly ConcurrentDictionary<string, byte> ownWarnings = new(StringComparer.Ordinal);

		// Most recent unhealthy load, retained across the healing reload that clears loadWarnings.
		// volatile: written by the reload thread, read by tool threads without the lock.
		private volatile string? lastUnhealthyLoad;

		/// <summary>Timestamped record of the last load that produced projects without metadata references.</summary>
		public string? LastUnhealthyLoad => lastUnhealthyLoad;
		
		// Projects of the live workspace whose own project file a failure of the load that produced it
		// names (#300). Kept apart from loadWarnings, which every reload clears and refills before it
		// knows whether its workspace will be promoted: this is set only with the workspace it describes.
		private volatile ProjectKey[] projectsWithLoadFailures = [];
		
		// Projects of the live workspace that the load that produced it found never restored (#399). Taken
		// at load and swapped in with the workspace, like projectsWithLoadFailures (see LoadFindings).
		private volatile ProjectKey[] projectsNotRestored = [];
		
		// Projects of the live workspace that the load that produced it found short of package references
		// (#456). Taken at load and swapped in with the workspace, like the two above.
		private volatile PartialReferences[] projectsShortOfReferences = [];
		
		// Projects of the live workspace that import a file which is not there (#707). Taken at load and
		// swapped in with the workspace, like the three above.
		private volatile MissingImport[] projectsWithMissingImports = [];

		// ── Reload scheduling ────────────────────────────────────────────────
		//
		// One loader at a time. Concurrent accessors join the in-flight reload instead of each
		// running their own full load and throwing all but one result away.
		private readonly SemaphoreSlim reloadGate = new(1, 1);

		// Cancelled when disposal starts, or earlier when the instance is retired (#554), where the
		// same reload is one nobody will read. A reload holds reloadGate while it queues on MSBuildGate, which can
		// take as long as another workspace's load or a whole dotnet build (#379) — far past the bounded wait
		// in Dispose, which would then skip teardown. Cancelling ends that wait, and the reload is abandoned.
		private readonly CancellationTokenSource disposing = new();

		// Consecutive reloads discarded for dropped references. Drives the deferral backoff and
		// resets to 0 on any successful promotion.
		private int consecutiveDiscards;

		// 1 while a deferred retry is scheduled. Accessors check this and return immediately
		// rather than blocking: the workspace is known to be unable to reload right now, so
		// waiting would burn a full load and still hand back stale text. Staleness is reported by
		// roslyn_check_drift as reload_pending — not as drift, which is a mtime comparison over
		// documents the workspace already has and therefore cannot see a file it has never loaded.
		private int deferredRetryScheduled;

#if NET9_0_OR_GREATER
		private readonly Lock             deferLock = new();
#else
		private readonly object           deferLock = new();
#endif
		private          Timer?           deferredRetryTimer;

		// Up to three loads per attempt, matching FileWriter's default retry count, with the same
		// 50/100 ms backoff between them. Contention is usually held for milliseconds, so an
		// immediate retry tends to hit the same lock — the pause is what makes the retry worth
		// making, and it is negligible against a load measured in seconds.
		private const int ReloadRetries       = 2;
		private const int MaxRetryDelayMs     = 1_000;

		// Upper bound on the deferral. The lower bound is not a constant: it is the measured
		// duration of the attempt that just failed (see ReloadAttempt).
		private const int MaxDeferMs          = 30_000;

		// Reloads discarded in a row as unhealthy before the next unhealthy one is promoted anyway
		// (see ReloadAttempt). Contention clears within a few deferrals; a failure that outlasts this
		// many is the project's own, and discarding would hide the edit that caused it.
		private const int MaxConsecutiveDiscards = 4;

		// Retries, at MaxDeferMs apart, of a workspace that a promotion past MaxConsecutiveDiscards left
		// unhealthy (see ReloadAttempt): about three minutes more for contention to end. Read and written
		// only by ReloadAttempt, under reloadGate.
		private const int MaxHealingRetries = 6;
		private int       healingRetriesLeft;

		// How long Dispose waits for an in-flight reload before giving up and leaking the
		// instance. Bounded so shutdown and LRU eviction cannot wedge behind a pathological load.
		private static readonly TimeSpan ReloadQuiesceTimeout = TimeSpan.FromSeconds(30);

		/// <summary>
		///     The workspace is behind disk: a change arrived that could not be applied
		///     incrementally, and the reload servicing it has not completed. Drift cannot report
		///     this on its own — a file that is not yet a document is not enumerated by
		///     <c>roslyn_check_drift</c>, and the sync clock says nothing about work still pending.
		/// </summary>
		public bool ReloadPending => reloadVersion != 0;
		
		/// <summary>The root this workspace was loaded for, and its file watching: for roslyn_info (#495).</summary>
		public (string Root, WatchStatus? Status) Watching => (rootPath, watchSet?.Status);

		/// <summary>
		///     Load-health snapshot: projects the live workspace holds with zero metadata references,
		///     the current load's warnings, the retained last-unhealthy-load record, and whether a
		///     reload is still pending. Peeks — never forces a pending reload. The solution and its load
		///     failures are read under one read lock, as a reload swaps them under the write lock: read
		///     apart, a reload in between gave a snapshot of two workspaces (#300 review).
		/// </summary>
		public WorkspaceHealth Health {
			get {
				Solution     solution;
				ProjectKey[] loadFailed;
				ProjectKey[] notRestored;
				
				PartialReferences[] shortOfReferences;
				MissingImport[]     missingImports;
				
				@lock.EnterReadLock();
				
				try {
					solution    = workspace.CurrentSolution;
					loadFailed  = projectsWithLoadFailures;
					notRestored = projectsNotRestored;
					
					shortOfReferences = projectsShortOfReferences;
					missingImports    = projectsWithMissingImports;
				}
				finally {
					@lock.ExitReadLock();
				}
				
				// A missing import whose file has arrived (#707): the finding is the load's, so only a
				// reload takes it back, and nothing else may flag one: the file can have any extension
				// and lie outside what is watched. Asked here, where the finding is about to be told.
				if(isMSBuild && !ReloadPending && missingImports.Any(import => File.Exists(import.Path)))
					RequestReload("an imported file that was missing is there");
				
				return new(
					// MSBuild only. Reference health is a property of the design-time build; an
					// AdhocWorkspace project is constructed with no metadata references at all
					// (see LoadAdhocWorkspace), so applying the same check would flag every adhoc
					// workspace as broken.
					isMSBuild ? ProjectsWithoutReferences(solution) : [],
					loadFailed,
					isMSBuild ? notRestored : [],
					[..loadWarnings],
					lastUnhealthyLoad,
					ReloadPending
				) { Tell = Told, Watching = watchSet?.Status, ProjectsWithMissingReferences = isMSBuild ? shortOfReferences : [], ProjectsWithMissingImports = isMSBuild ? missingImports : [] };
			}
		}
		
		// UTC ticks of the last event that synchronized this workspace with disk: initial load,
		// FSW debounce flush, workspace reload, or an RM-owned write. roslyn_check_drift compares
		// on-disk mtimes against this to detect FileSystemWatcher misses.
		private long lastSyncedUtcTicks = DateTime.UtcNow.Ticks;
		
		public DateTime LastSyncedUtc => new(Interlocked.Read(ref lastSyncedUtcTicks), DateTimeKind.Utc);
		
		private void MarkSynced() => Interlocked.Exchange(ref lastSyncedUtcTicks, DateTime.UtcNow.Ticks);
		
		/// <summary>
		///     Current solution snapshot WITHOUT running a pending reload. The drift probe must
		///     observe the workspace as-is — syncing first would hide exactly what it measures.
		/// </summary>
		public Solution PeekSolution()
		{
			@lock.EnterReadLock();
			
			try {
				return workspace.CurrentSolution;
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		// Debounce: accumulate FSW events for 300ms before processing.
#if NET9_0_OR_GREATER
		private readonly Lock             debounceLock   = new();
#else
		private readonly object           debounceLock   = new();
#endif
		private readonly HashSet<string>  pendingChanges = new(SecurityBoundary.PathComparer);
		private readonly HashSet<string>  pendingDeletes = new(SecurityBoundary.PathComparer);
		// The most entries ownedLinkTargets holds before it makes room.
		private const    int                       MaxOwnedLinkTargets = 50;
		// Files RM wrote through a symbolic link that are sources no project compiles, with the
		// size and write time they were left with (#338). The watcher reports such a write at
		// the link's target, any number of times and on its own schedule; FlushMSBuild drops
		// those reports for as long as the file still has this stamp, and forgets the entry the
		// moment it does not — someone else has written the file since. Guarded by debounceLock.
		// An entry also lapses on its own after OwnedLinkTargetWindow: long enough for any report
		// of the write to arrive, short enough that a stamp cannot go on vouching for a file
		// that someone has since rewritten to the same length and the same write time.
		// Keyed the way the file system compares names: on Linux Foo.cs and foo.cs are two files
		// and must not share a stamp.
		private readonly Dictionary<string, (long Length, DateTime WriteUtc, DateTime UntilUtc)> ownedLinkTargets = new(SecurityBoundary.PathComparer)
		;
		private static readonly TimeSpan OwnedLinkTargetWindow = TimeSpan.FromSeconds(30)
		;
		// The tracked documents that are another file's name (#341). In an MSBuild workspace it
		// is built by a load and swapped in with the solution it was built from, under the
		// workspace write lock, and never changed in between (see FlagLinkChanged for what
		// that leaves open). An adhoc workspace never reloads and updates it in place,
		// under indexLock. Either way an instance is immutable and read without a lock.
		private volatile PhysicalFileIndex physicalIndex = PhysicalFileIndex.Empty;
		private readonly object            indexLock     = new();
		// Serialises SyncAdhocDocument: it looks whether a file is already a document under
		// another name and then adds one, and a tool's write and the watcher flush both get there.
		private readonly object            adhocSyncLock = new();
		// Per-file FSW suppression — ref-counted for concurrent-write safety.
		// A path is added before each RM-owned write and decremented in the finally block.
		// ScheduleDebounced skips non-Deleted events where the count is > 0 (Deleted events
		// use ownedDeletePaths below instead — they are intentionally excluded here).
		private readonly ConcurrentDictionary<string, int> ignoredPaths    = new(SecurityBoundary.PathComparer)
		;
		// Per-path owned-delete suppression for file rename operations. When RM moves a file
		// (old → new), the FSW fires Deleted(oldPath) which is excluded from ignoredPaths by
		// design. This set tracks the old paths whose delete events should be consumed rather
		// than dispatched. Ref-counted for concurrent-rename safety; consumed on first match in
		// ScheduleDebounced.
		private readonly ConcurrentDictionary<string, int> ownedDeletePaths = new(SecurityBoundary.PathComparer)
		;
		// The files an ApplyChangesToDisk is writing at this moment — its documents, and the files
		// behind those that are links — ref-counted like ignoredPaths (#358). Unlike ignoredPaths
		// nothing is dropped for them: their reports are queued as usual, and FlushPendingChanges
		// holds them back until the apply is over. A flush in the middle of an apply would compare
		// the file with the solution from before it and start a stale second apply; afterwards the
		// comparison tells RM's own write (equal) from a save someone made meanwhile (applied).
		private readonly ConcurrentDictionary<string, int> applyingPaths    = new(SecurityBoundary.PathComparer)
		;
		private          Timer?           debounceTimer;
		private const    int              DebounceMs     = 300;
		
		// ── Factory methods ──────────────────────────────────────────────────
		
		public static WorkspaceInstance ForSolution(string solutionPath, FileLogger logger)	=> new(solutionPath, LoadMode.Solution, logger);
		public static WorkspaceInstance ForProject(string csprojPath, FileLogger logger)	=> new(csprojPath, LoadMode.Project, logger);
		public static WorkspaceInstance ForDirectory(string dir, FileLogger logger)			=> new(dir, LoadMode.Adhoc, logger);
		
		/// <summary>
		///     The configuration and properties this workspace is evaluated under (#603), settled
		///     here and used by every load and reload of the instance: a reload under another
		///     configuration than the first load's would be weighed against it as a worse or better
		///     load of the same thing. <see cref="BuildSettings.None"/> for an AdhocWorkspace, which
		///     evaluates nothing.
		/// </summary>
		public BuildSettings Settings { get; }
		
		private WorkspaceInstance(string path, LoadMode mode, FileLogger logger)
		{
			loadPath    = path;
			loadMode    = mode;
			this.logger = logger;
			Settings    = mode is LoadMode.Adhoc ? BuildSettings.None : BuildSettings.For(path, logger) with { SolutionFile = mode is LoadMode.Solution ? path : null };
			
			if(!Settings.IsNone)
				logger.LogInfo("Load", $"Evaluated under {Settings.Describe()}: {path}");
			
			// Said, since a project that reads the property then loads as it did before #697.
			if(mode is LoadMode.Solution && BuildSettings.InvalidValue(path) is { } unsaid)
				logger.LogInfo("Load", $"WARN: the projects are not told their solution (SolutionDir and its kin): {unsaid}: {path}");
			
			switch(mode) {
				
				case LoadMode.Solution:
					
					rootPath = Path.GetDirectoryName(path)!;
					ignoreRules = IgnoreRules.ForRoot(rootPath, logger);
					edits       = new(rootPath, ignoreRules, mode is LoadMode.Solution ? path : null);
					links       = new(rootPath);
					AutoDetectAndBootstrap(path, logger);
					
					logger.LogInfo("Load", $"Loading solution: {path}");
					var slnSw = System.Diagnostics.Stopwatch.StartNew();
					workspace = LoadSolution(path, Settings, logger, loadWarnings, CancellationToken.None);
					
					// Contended design-time builds can silently drop a project's references, or fail on a
					// project file and leave its options at defaults — results would be wrong, not
					// failed. One fresh reload usually clears it.
					var slnFindings = FindingsOf(workspace);
					
					// Not for a project that was never restored: the second load would be the same (#399).
					if(RetryableUnhealthy(workspace, slnFindings).Length > 0) {
						
						logger.LogInfo("Load", $"Unhealthy load ({UnhealthyReason(workspace, slnFindings)}) — reloading once");
						workspace.Dispose();
						loadWarnings.Clear();
						workspace   = LoadSolution(path, Settings, logger, loadWarnings, CancellationToken.None);
						slnFindings = FindingsOf(workspace);
					}
					
					WarnIfUnhealthy(workspace, slnFindings);
					projectsWithLoadFailures = slnFindings.Failed;
					projectsNotRestored      = slnFindings.NotRestored;
					projectsShortOfReferences = slnFindings.Partial;
					projectsWithMissingImports = slnFindings.Imports;
					isMSBuild = true;
					
					foreach(var kvp in BuildProjectMapFor(workspace))
						projectMap[kvp.Key] = kvp.Value;
					
					defaultProjectId = workspace.CurrentSolution.Projects
						.FirstOrDefault()?.Id
						?? throw new Tools.WorkspaceUnavailableException($"Solution '{path}' contains no projects.", "Not transient: add a project to the solution file, and the next call loads it.")
					;
					logger.LogInfo("Load", $"Solution loaded in {slnSw.ElapsedMilliseconds}ms ({workspace.CurrentSolution.Projects.Count()} projects)");
					logger.LogInfo("Load", ReferenceCounts(workspace.CurrentSolution));
					// Before the watcher starts: its flush updates the index, and an update made
					// while the index was still being built would be overwritten by it.
					physicalIndex = BuildPhysicalIndex(workspace.CurrentSolution);
					StartWatcher();
					break;
				
				case LoadMode.Project:
					
					rootPath = Path.GetDirectoryName(path)!;
					ignoreRules = IgnoreRules.ForRoot(rootPath, logger);
					edits       = new(rootPath, ignoreRules, mode is LoadMode.Solution ? path : null);
					links       = new(rootPath);
					AutoDetectAndBootstrap(path, logger);
					
					logger.LogInfo("Load", $"Loading project: {path}");
					var projSw = System.Diagnostics.Stopwatch.StartNew();
					
					var (msbuildWs, projectId) = LoadMSBuildWorkspace(path, Settings, logger, loadWarnings, CancellationToken.None);
					
					var projFindings = FindingsOf(msbuildWs);
					
					if(RetryableUnhealthy(msbuildWs, projFindings).Length > 0) {
						
						logger.LogInfo("Load", $"Unhealthy load ({UnhealthyReason(msbuildWs, projFindings)}) — reloading once");
						msbuildWs.Dispose();
						loadWarnings.Clear();
						(msbuildWs, projectId) = LoadMSBuildWorkspace(path, Settings, logger, loadWarnings, CancellationToken.None);
						projFindings           = FindingsOf(msbuildWs);
					}
					
					WarnIfUnhealthy(msbuildWs, projFindings);
					projectsWithLoadFailures = projFindings.Failed;
					projectsNotRestored      = projFindings.NotRestored;
					projectsShortOfReferences = projFindings.Partial;
					projectsWithMissingImports = projFindings.Imports;
					workspace        = msbuildWs;
					defaultProjectId = projectId;
					isMSBuild        = true;
					
					// OpenProjectAsync also loads referenced projects — map them all.
					foreach(var kvp in BuildProjectMapFor(workspace))
						projectMap[kvp.Key] = kvp.Value;
					
					logger.LogInfo("Load", $"Project loaded in {projSw.ElapsedMilliseconds}ms ({workspace.CurrentSolution.Projects.Count()} projects)");
					logger.LogInfo("Load", ReferenceCounts(workspace.CurrentSolution));
					
					// Before the watcher starts: its flush updates the index, and an update made
					// while the index was still being built would be overwritten by it.
					physicalIndex = BuildPhysicalIndex(workspace.CurrentSolution);
					StartWatcher();
					break;
				
				case LoadMode.Adhoc:
					
					// Deliberately no AutoDetectAndBootstrap/EnsureReady here: adhoc needs no
					// MSBuild, and EnsureReady is one-shot process-global — spending it on
					// "register nothing" would permanently lock MSBuild out, crashing a later
					// load of a different repo whose effective mode is Sdk/Vs (#229/#220).
					// Consequences: ResolvedMode stays Auto (routing in GetOrLoadInstance
					// checks the requested effective mode instead) and roslyn_info reports
					// MSBuild discovery as "not attempted", which is accurate.
					rootPath = path;
					var dirInfo = new DirectoryInfo(path);
					
					if(dirInfo.Parent is null)
						throw new InvalidOperationException($"Cannot create AdhocWorkspace for root directory '{path}'. Specify a subdirectory or use a .csproj file.");
					
					ignoreRules = IgnoreRules.ForRoot(rootPath, logger);
					edits       = new(rootPath, ignoreRules);
					links       = new(rootPath);
					
					var (adhocWs, adhocPid) = LoadAdhocWorkspace();
					workspace        = adhocWs;
					defaultProjectId = adhocPid;
					isMSBuild        = false;
					
					// Loads the documents and builds the index in one pass, before the watcher
					// starts: its flush updates the index, and an update made while the index
					// was still being built would be overwritten by it.
					LoadAllFiles((AdhocWorkspace) workspace, defaultProjectId);
					
					StartWatcher();
					break;
				
				default:
					throw new ArgumentOutOfRangeException(nameof(mode));
			}
			
			Boundary = new(rootPath);
			LogTrust(Boundary.TrustProjects(projectMap.Keys, FilesUsedBy(workspace.CurrentSolution), NotOwn(workspace.CurrentSolution)));
			
			MarkSynced();
			
			// Last, when nothing can fail any more: a notice is dropped with its workspace, and an
			// instance whose constructor threw is never retired, so its notice would stay for good.
			AnnounceNotRestored(projectsNotRestored);
			AnnounceMissingImports(projectsWithMissingImports);
		}
		
		/// <summary>
		///     What a file tool may reach through this workspace: its root, the directory of every
		///     project it has loaded from outside the root (#541), and the single files its build uses
		///     from outside those (#568). One object for the life of the instance, whose roots and
		///     files a reload replaces with what it brought.
		/// </summary>
		public SecurityBoundary Boundary { get; }
		
		// A loaded project whose directory is not trusted is said, or its files being refused while
		// its symbols are found would have no explanation anywhere. Once per set of directories, not
		// at every reload: a workspace that is edited reloads often.
		string loggedUntrusted    = "";
		string loggedTrustedFiles = "";
		string loggedRepository   = "";
		
		void LogTrust(SecurityBoundary.Trust plan)
		{
			var directories = plan.Refused;
			var set         = string.Join('|', directories.Order(StringComparer.Ordinal));
			
			if(set != Interlocked.Exchange(ref loggedUntrusted, set) && directories.Length > 0)
				logger.LogInfo("Boundary", $"Not trusted, although a loaded project lies there or it is the root of the workspace's git repository (a drive root, a system directory or one that holds one, or the home directory or one above it, as written or by a link): {string.Join(", ", directories)}");
			
			// The repository above the root is said too (#605): it is why a path outside the
			// workspace root is allowed.
			var repository = plan.Repository ?? "";
			
			if(repository != Interlocked.Exchange(ref loggedRepository, repository) && repository.Length > 0)
				logger.LogInfo("Boundary", $"Trusted the git repository the workspace root is in: {repository}");
			
			// The other way round for the files: one the file tools take outside every root is said,
			// since nothing else tells why that one path is allowed.
			string[] files = [..plan.DistinctFiles.Order(StringComparer.Ordinal)];
			
			set = string.Join('|', files);
			
			if(set != Interlocked.Exchange(ref loggedTrustedFiles, set) && files.Length > 0)
				logger.LogInfo("Boundary", $"Trusted {files.Length} file(s) the build uses from outside the trusted directories: {string.Join(", ", files.Take(10))}{(files.Length > 10 ? ", …" : "")}");
		}

		/// <summary>
		///     The files the build of <paramref name="solution"/> uses, for the boundary to pick the ones
		///     outside its roots from (#568): every document, and the props files above every project.
		/// </summary>
		static IEnumerable<string> FilesUsedBy(Solution solution)
			=> solution.Projects
				.SelectMany(project => project.Documents.Concat<TextDocument>(project.AdditionalDocuments).Concat(project.AnalyzerConfigDocuments))
				.Select(document => document.FilePath)
				.OfType<string>()
				.Concat(Tools.ProjectEvaluation.DirectoryFilesAbove(solution.Projects.Select(project => project.FilePath).OfType<string>()))
		;
		
		/// <summary>
		///     Says of a path that it is not the user's, wherever it lies (#568): the boundary trusts no
		///     such file by itself. Two questions. Whether the path is below a directory of the toolchain,
		///     read off what <paramref name="solution"/> itself references, so that no install location
		///     has to be known: the SDK is where the framework's reference assemblies are
		///     (<c>…/packs/…</c>), a package folder is what lies three levels above a package's
		///     <c>lib</c>, <c>ref</c> or <c>analyzers</c> directory, and a project's intermediate output
		///     is where its assembly is compiled to; with the server's own runtime and the configured
		///     package cache, for a solution that references neither yet. And whether the file itself lies
		///     in an extracted package, since a package of source files alone is referenced by no
		///     assembly, and a load that lost its references names no folder at all.
		///     <para>Nothing is worked out before the first path is asked about.</para>
		/// </summary>
		static Func<string, bool> NotOwn(Solution solution)
		{
			string[]? directories = null;
			var       inPackage   = new Dictionary<string, bool>(SecurityBoundary.PathComparer);
			
			return path => {
				
				// As written and as they resolve: the boundary asks about a path in both forms.
				directories ??= [..FindNotOwnDirectories(solution)
					.SelectMany(directory => (string?[]) [directory, SecurityBoundary.ResolveLinks(directory)])
					.OfType<string>()
					.Distinct(SecurityBoundary.PathComparer)];
				
				foreach(var directory in directories.AsSpan())
					if(SecurityBoundary.IsUnderDirectory(path, directory))
						return true;
				
				if(Path.GetDirectoryName(path) is not { Length: > 0 } parent)
					return false;
				
				// Per directory: a folder of linked files is many files in one.
				if(!inPackage.TryGetValue(parent, out var answer))
					inPackage[parent] = answer = IsInExtractedPackage(parent);
				
				return answer;
			};
		}

		// Whether the directory, or one of the few above it, is where NuGet extracted a package: it then
		// holds the file NuGet writes there, or the package's nuspec under the name of the directory above
		// (folder/id/version/id.nuspec). The nuspec counts only in a directory named as a version is:
		// a project that is packed with a nuspec keeps one named after the folder above too
		// (Foo/Foo/Foo.nuspec), and its files are the user's own.
		static bool IsInExtractedPackage(string directory)
		{
			try {
				for(var levels = 0; levels < 8 && Path.GetDirectoryName(directory) is { Length: > 0 } above; levels++, directory = above)
					if(File.Exists(Path.Combine(directory, ".nupkg.metadata"))
					|| LooksLikeVersion(Path.GetFileName(directory.AsSpan())) && File.Exists(Path.Combine(directory, Path.GetFileName(above) + ".nuspec")))
						return true;
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { }
			
			return false;
		}

		// A directory name as a package version has it: 1.0.0, 10.0.0-preview.3.
		static bool LooksLikeVersion(ReadOnlySpan<char> name) => name.Length > 2 && char.IsAsciiDigit(name[0]) && name.Contains('.');
		
		// Whether the directory is an installation of .NET, by what every one holds: the host. A directory
		// three levels above the runtime is anything at all for a server published with its own runtime,
		// and a repository can have folders named packs and shared.
		static bool IsDotnetRoot(string? directory)
		{
			try {
				return directory is { Length: > 0 } && File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) {
				return false;
			}
		}
		
		static List<string> FindNotOwnDirectories(Solution solution)
		{
			var found = new List<string>();
			
			void Add(string? directory)
			{
				if(directory is { Length: > 0 } && !found.Exists(known => SecurityBoundary.IsUnderDirectory(directory, known)))
					found.Add(directory);
			}
			
			// Each on its own: a DOTNET_ROOT that is no path must not cost the package cache.
			void AddFrom(Func<string?> source, bool dotnet)
			{
				try {
					if(source() is { Length: > 0 } directory && Path.GetFullPath(directory) is var full && (!dotnet || IsDotnetRoot(full)))
						Add(full);
				}
				catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
			}
			
			AddFrom(() => Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."), dotnet: true);
			AddFrom(() => Environment.GetEnvironmentVariable("DOTNET_ROOT"), dotnet: true);
			AddFrom(() => NuGetPackageLocator.Root, dotnet: false);
			
			foreach(var project in solution.Projects) {
				
				Add(Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath));
				
				foreach(var path in project.MetadataReferences.OfType<PortableExecutableReference>().Select(reference => reference.FilePath)
					.Concat(project.AnalyzerReferences.Select(reference => reference.FullPath))) {
					
					if(path is not { Length: > 0 } || found.Exists(known => SecurityBoundary.IsUnderDirectory(path, known)))
						continue;
					
					Add(ToolchainDirectoryOf(path));
				}
			}
			
			return found;
		}
		
		// The SDK root or the package folder a referenced file lies in, or null for a file that is in
		// neither layout: a project's own output, an assembly checked in beside the code.
		static string? ToolchainDirectoryOf(string path)
		{
			var directory = Path.GetDirectoryName(path);
			
			for(var levels = 0; !string.IsNullOrEmpty(directory) && levels < 8; levels++, directory = Path.GetDirectoryName(directory)) {
				
				var name = Path.GetFileName(directory.AsSpan());
				
				// A folder of the user's own can have the name.
				if(name.Equals("packs", StringComparison.OrdinalIgnoreCase)
				&& Path.GetDirectoryName(directory) is { } root
				&& IsDotnetRoot(root))
					
					return root;
				
				if(!name.Equals("lib", StringComparison.OrdinalIgnoreCase) && !name.Equals("ref", StringComparison.OrdinalIgnoreCase) && !name.Equals("analyzers", StringComparison.OrdinalIgnoreCase))
					continue;
				
				// folder/id/version/lib, with the file NuGet writes beside an extracted package: a
				// folder of versioned assemblies checked in beside the code has the shape and not the
				// file, and taking it for a package folder would rule out the directory above it.
				if(Path.GetDirectoryName(directory) is { } version
				&& LooksLikeVersion(Path.GetFileName(version.AsSpan()))
				&& Path.GetDirectoryName(version) is { } id
				&& (File.Exists(Path.Combine(version, ".nupkg.metadata")) || File.Exists(Path.Combine(version, Path.GetFileName(id) + ".nuspec"))))
					
					return Path.GetDirectoryName(id);
			}
			
			return null;
		}
		
		static Dictionary<string, ProjectId> BuildProjectMapFor(Workspace ws)
		{
			var map = new Dictionary<string, ProjectId>(SecurityBoundary.PathComparer);
			
			foreach(var p in ws.CurrentSolution.Projects)
				if(p.FilePath is not null)
					map[Path.GetFullPath(p.FilePath)] = p.Id;
			
			return map;
		}
		
		// ── Properties ───────────────────────────────────────────────────────
		
		public string              RootPath     => rootPath;
		public bool                IsMSBuild    => isMSBuild;
		public IEnumerable<string> ProjectPaths
		{
			get {
				
				@lock.EnterReadLock();
				
				try {
					return [..projectMap.Keys];
				}
				finally {
					@lock.ExitReadLock();
				}
			}
		}
		
		/// <summary>Whether a project file is one of this workspace's, without the copy <see cref="ProjectPaths"/> makes.</summary>
		public bool HoldsProject(string projectFile)
		{
			@lock.EnterReadLock();
			
			try {
				return projectMap.ContainsKey(projectFile);
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		// ── Queries ──────────────────────────────────────────────────────────
		
		public Solution GetSolution()
		{
			ReloadIfNeeded();
			
			// Snapshot under read lock — prevents use-after-dispose if ReloadIfNeeded
			// swaps and disposes the old workspace on a concurrent thread.
			@lock.EnterReadLock()
			;
			try {
				return workspace.CurrentSolution;
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		public Compilation GetCompilation(string? csprojPath = null)
		{
			ReloadIfNeeded();
			
			ProjectId projectId;
			Solution  solution;
			int       gen;
			
			@lock.EnterReadLock();
			
			try {
				
				projectId = ResolveProjectId_NoLock(csprojPath);
				solution  = workspace.CurrentSolution;
				gen       = reloadVersion;
				
				if(compilationCache.TryGetValue(projectId, out var cached))
					
					return cached;
			}
			finally {
				@lock.ExitReadLock();
			}
			
			return RebuildCompilation(projectId, solution, gen);
		}
		
		public Project GetProject(string? csprojPath = null)
		{
			ReloadIfNeeded();
			
			@lock.EnterReadLock();
			
			try {
				
				var projectId = ResolveProjectId_NoLock(csprojPath);
				
				return workspace.CurrentSolution.GetProject(projectId)
					?? throw new InvalidOperationException($"Project '{projectId}' not found in current solution.");
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		// The project a path names. An AdhocWorkspace has one project and no project files, so every
		// path gets it. In an MSBuild workspace a path that names none of its projects is an error
		// rather than a guess: the first project used to answer for a solution, a misspelled
		// .csproj, or a project the solution does not contain, and every lookup in it came back
		// wrong with nothing to say so (#376).
		ProjectId ResolveProjectId_NoLock(string? csprojPath)
		{
			// No project file is known at all — nothing to choose between.
			if(csprojPath is null || !isMSBuild || projectMap.Count == 0)
				
				return defaultProjectId;
			
			// A solution of one project answers with the default project, as it always has.
			if(NamedProjectKey_NoLock(csprojPath) is { } key)
				
				return IsSolutionPath(csprojPath) ? defaultProjectId : projectMap[key];
			
			throw new Tools.ProjectNotInWorkspaceException(
				csprojPath,
				// Absolute: a relative projectPath resolves against the server's working directory,
				// which need not be the workspace root (--root), so only a full path can be passed
				// back as it is.
				[..projectMap.Keys.Order(StringComparer.OrdinalIgnoreCase)],
				IsSolutionPath(csprojPath))
			;
		}
		
		// The projectMap key of the project a path names, or null — the one set of rules shared by
		// ResolveProjectId_NoLock (which tools look in) and FindCsprojForPath (which a preview binds its
		// token to), so the two can never name different projects (#384).
		string? NamedProjectKey_NoLock(string path)
		{
			if(projectMap.ContainsKey(path))
				
				return path;
			
			// A solution of one project names that project; a solution of several names none. Checked
			// before the file comparison below: the default workspace is usually a solution, and its
			// path reaches here on every call.
			if(IsSolutionPath(path))
				
				return projectMap.Count == 1 ? projectMap.Keys.First() : null;
			
			// Only a project file names a project; a directory or a source file is not asked about the
			// file system for every project below. Judged by the long name: SAME~1.CSP is a .csproj.
			if(!Path.GetExtension(FileIdentity.LongPath(path)).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
				
				return null;
			
			// Another name of one project — a directory link, a substituted drive, a short name — asked of
			// the operating system, not read off the name: the same file evaluated from the same directory
			// under the same name (FileIdentity.ProjectIdentity). A different file that merely shares the
			// name (Twin/Lib.csproj beside Lib/Lib.csproj) is not that project, nor is a link to its file
			// placed in another directory, which MSBuild evaluates from there, or one beside it under
			// another name, which MSBuild names after the link. Any other .csproj — one the solution does
			// not list — is not one of these.
			if(FileIdentity.OfProject(path) is not { } identity)
				
				return null;
			
			// A key under another name cannot match, and its name is read without the file system: only the
			// one or two keys that share the name pay for OfProject's opens.
			foreach(var key in projectMap.Keys)
				
				if(SecurityBoundary.PathComparer.Equals(FileIdentity.EntryName(key), identity.Name)
					&& FileIdentity.OfProject(key) is { } keyIdentity
					&& keyIdentity.Matches(identity))
					
					return key;
			
			return null;
		}
		
		/// <summary>
		///     The .csproj of the project <paramref name="normalizedPath"/> names — by the same rules as every
		///     project lookup: the project itself, a solution of one project, or another name of the project's
		///     own file (<see cref="FileIdentity"/>) — else
		///     <c>null</c>: a solution of several projects, a project the workspace does not hold, or an adhoc
		///     workspace. Never a guess: answering a solution with its first .csproj bound apply checks to the
		///     wrong project (#384).
		/// </summary>
		public string? FindCsprojForPath(string normalizedPath)
		{
			@lock.EnterReadLock();
			
			try {
				
				return isMSBuild ? NamedProjectKey_NoLock(normalizedPath) : null;
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		/// <summary>Searches all projects for a document matching a file suffix. Returns the .csproj of the first match.</summary>
		public string? FindCsprojForFileSuffix(string suffix, string fileName)
		{
			@lock.EnterReadLock();
			
			try {
				
				foreach(var (csproj, projectId) in projectMap) {
					
					var project = workspace.CurrentSolution.GetProject(projectId);
					
					if(project is null)
						continue;
					
					var hasFile = project.Documents.Any(d =>
						d.FilePath is not null && (
							d.FilePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
							|| string.Equals(Path.GetFileName(d.FilePath), fileName, StringComparison.OrdinalIgnoreCase)
						)
					);
					
					if(hasFile)
						
						return csproj;
				}
				
				return null;
			}
			finally {
				@lock.ExitReadLock();
			}
		}
		
		/// <summary>
		///     Ends what an instance does by itself once it has left the cache on request and is kept
		///     only for the calls still holding it (#554): its file watching, and its reloads. Nothing
		///     computed from it is current any more, as at its disposal, which comes after the grace
		///     period and disposes the watch set a second time without effect.
		///     <para>
		///         The reloads matter most. A workspace is unloaded on request because it is
		///         unhealthy or has a reload that does not finish, which is when it has a retry armed
		///         or a load queued: each a design-time build that holds the MSBuild gate ahead of the
		///         load of the workspace that replaces it, for a result nobody reads. So the retry
		///         timer is stopped, no new attempt starts (<see cref="Gone"/>), and a reload queued
		///         on the gate gives up as it does at disposal: the token is the reload's alone, and
		///         a call that waited for it reads the workspace it had. A load already running is
		///         not interrupted.
		///     </para>
		/// </summary>
		public void Retire()
		{
			retired = true;
			
			Changes.Retire();
			
			// The cancel first: a reload queued on the MSBuild gate must not win it while the
			// watchers are being disposed, which takes a moment per watch root. The rest is in
			// a finally, each step in its own, so that none of the three depends on the one
			// before it having gone well: the watchers are what the next workspace needs from
			// the system, and the timer is what would start the next reload.
			try {
				disposing.Cancel();
			}
			finally {
				
				try {
					
					// Stopped, not disposed: Dispose waits on this timer's callback through the same field.
					lock(deferLock) {
						
						try {
							deferredRetryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
						}
						catch(ObjectDisposedException) {
							// A timer that is gone fires no more, which is all that was wanted.
						}
					}
				}
				finally {
					watchSet?.Dispose();
				}
			}
		}
		

		public void Dispose()
		{
			var started = Stopwatch.GetTimestamp();
			
			// Signal FlushPendingChanges to bail early on any in-flight or pending callbacks.
			disposed = true
			;
			
			// Nothing computed from this instance is current any more: the next call for the path
			// loads another one, with a counter of its own (#435).
			Changes.Retire();
			
			// And a reload still queued on MSBuildGate to give up, so that the waits below are short.
			disposing.Cancel();
			
			watchSet?.Dispose();
			
			// Quiesce the timer: wait for any in-flight callback to complete before
			// tearing down @lock and workspace, which the callback accesses.
			Timer? timerToQuiesce
			;
			
			lock(debounceLock) {
				
				timerToQuiesce = debounceTimer;
				debounceTimer  = null;
			}
			
			if(!QuiesceTimer(timerToQuiesce, "Debounce callback"))
				
				return;

			// Same treatment for the deferred reload retry — its callback touches @lock and
			// workspace, so it must be off the thread before either is torn down.
			Timer? deferToQuiesce
			;

			lock(deferLock) {

				deferToQuiesce     = deferredRetryTimer;
				deferredRetryTimer = null;
			}

			if(!QuiesceTimer(deferToQuiesce, "Deferred reload retry"))
				
				return;

			// Wait out an in-flight reload rather than pulling @lock and workspace from under it.
			// Bounded so a pathological load cannot wedge cache eviction or shutdown.
			//
			// On timeout, skip teardown entirely. A reload that is still running holds references
			// to @lock, workspace and reloadGate; disposing them under it converts a slow load into
			// an ObjectDisposedException on another thread — and @lock.Dispose() while a writer is
			// inside it is worse than that. Leaking one instance is the strictly safer outcome:
			// the process is either shutting down, evicting a single LRU cache entry, or unloading its
			// workspaces on request (UnloadAll, #554).
			if(!reloadGate.Wait(ReloadQuiesceTimeout)) {

				logger.LogError(
					"Dispose",
					$"Reload still in flight after {ReloadQuiesceTimeout.TotalSeconds:0}s for '{loadPath}' — "
					+ "skipping teardown rather than disposing state it is still using."
				);

				return;
			}

			// Deliberately not released: nothing may acquire the gate between here and Dispose.
			reloadGate.Dispose();

			@lock.Dispose();
			workspace.Dispose();
			
			// disposing is deliberately left undisposed: it has no timer, so there is nothing to free, and a
			// call racing this teardown that reads its Token must not meet an ObjectDisposedException.
			
			// One line per teardown — eviction is rare — and the line a stalled watcher.Dispose()
			// or workspace.Dispose() would be missing from the log (#277).
			logger.LogInfo("Dispose", $"Released '{loadPath}' in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms");
		}
		
		/// <summary>
		///     Disposes <paramref name="timer"/> and waits, bounded by <see cref="ReloadQuiesceTimeout"/>,
		///     for an in-flight callback to leave. Returns false when it did not — the caller must
		///     then skip teardown, for the same reason as the reload branch in <see cref="Dispose"/>:
		///     the callback still holds @lock and workspace. Both waits used to be unbounded and ran
		///     under WorkspaceManager.cacheLock, so one wedged callback stopped every tool call in
		///     the process (#277).
		/// </summary>
		bool QuiesceTimer(Timer? timer, string what)
		{
			if(timer is null)
				
				return true;
			
			var done = new ManualResetEvent(false);
			
			// False means the timer was already disposed: nothing will ever signal the handle.
			if(!timer.Dispose(done)) {
				
				done.Dispose();
				
				return true;
			}
			
			if(done.WaitOne(ReloadQuiesceTimeout)) {
				
				done.Dispose();
				
				return true;
			}
			
			// Deliberately leaked on this path: the timer signals the handle when the callback
			// finally leaves, and a disposed handle would turn that into an ObjectDisposedException
			// on a pool thread.
			logger.LogError(
				"Dispose",
				$"{what} still running after {ReloadQuiesceTimeout.TotalSeconds:0}s for '{loadPath}' — "
				+ "skipping teardown rather than disposing state it is still using."
			);
			
			return false;
		}
	}
}
