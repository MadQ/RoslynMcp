using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	/// <summary>
	///     The change counter of the workspace a resolved path is served by.
	///     <paramref name="reloadFirst"/> is for a caller that is about to read code: a reload that
	///     is pending is brought in first. It would otherwise happen inside the caller's own read
	///     and move the count the caller has just taken, and whatever the caller kept would be
	///     stale the moment it was stored. A caller that reads no code leaves the reload to
	///     whoever needs the workspace next.
	/// </summary>
	public WorkspaceChangeCounter GetChangeCounter(string resolvedProjectPath, bool reloadFirst)
	{
		var instance = GetOrLoadInstance(resolvedProjectPath);
		
		if(reloadFirst)
			instance.GetSolution();
		
		return instance.Changes;
	}
	
	sealed partial class WorkspaceInstance
	{
		/// <summary>
		///     Counted wherever the compilations are dropped, which is every place this workspace
		///     takes a change, and wherever a reload is flagged without dropping them: the
		///     workspace is then known to be behind disk, though nothing in it has changed yet.
		///     One counter for the life of the instance: a reload swaps the
		///     workspace inside it and counts as a change like any other.
		/// </summary>
		public WorkspaceChangeCounter Changes { get; } = new();
		
		// ── Workspace reload ────────────────────────────────────────────────
		
		/// <summary>
		///     Loads a fresh workspace for this instance's load mode, resetting the per-load warning
		///     queue first. Never called for <see cref="LoadMode.Adhoc"/>, which cannot reload.
		/// </summary>
		(Workspace Workspace, ProjectId ProjectId) LoadForMode()
		{
			loadWarnings.Clear();

			if(loadMode is LoadMode.Solution) {

				var solutionWorkspace = LoadSolution(loadPath, Settings, logger, loadWarnings, disposing.Token)
				;

				return (
					solutionWorkspace,
					solutionWorkspace.CurrentSolution.Projects.FirstOrDefault()?.Id ?? defaultProjectId
				);
			}

			return LoadMSBuildWorkspace(loadPath, Settings, logger, loadWarnings, disposing.Token);
		}

		void ReloadIfNeeded()
		{
			// Fast path — no pending reload.
			var gen = reloadVersion
			;

			// A retired instance is read as it is: its replacement is the one that loads.
			if(gen == 0 || retired)

				return;

			if(loadMode is LoadMode.Adhoc) {

				// Adhoc workspaces don't support full reload — just clear the pending flag.
				Interlocked.CompareExchange(ref reloadVersion, 0, gen)
				;

				return;
			}

			// A retry is already scheduled: the last attempt could not resolve references, so
			// blocking here would pay a full load to arrive at the same stale answer.
			if(Volatile.Read(ref deferredRetryScheduled) != 0)

				return;

			// Single-flight. Waiting is the point — the caller needs the reloaded workspace, and
			// joining one load beats running a duplicate.
			reloadGate.Wait();

			try {

				// Re-read under the gate: another caller may have completed the reload while we
				// waited, or scheduled a deferral.
				if(reloadVersion == 0 || Volatile.Read(ref deferredRetryScheduled) != 0 || Gone)

					return;

				ReloadAttempt();
			}
			catch(OperationCanceledException) when(disposing.IsCancellationRequested) {

				// Queued on MSBuildGate when disposal began: the reload is abandoned, and this caller
				// reads the workspace it already had, as any call racing a disposal does.
				logger.LogInfo("Reload", $"Reload abandoned: the workspace is being released ({loadPath})");
			}
			finally {
				reloadGate.Release();
			}
		}
	
		/// <summary>
		///     Fires after the deferral backoff. Runs on a timer thread, so it must never throw.
		///     <para>
		///         It does run a full workspace load, which takes seconds — what it must not do is
		///         <em>wait</em> on <see cref="reloadGate"/>. A held gate means a foreground reload
		///         is already doing this work, so the callback bails via <c>Wait(0)</c> instead of
		///         queueing a second attempt behind it.
		///     </para>
		/// </summary>
		void DeferredRetryCallback()
		{
			if(Gone)

				return;

			if(!reloadGate.Wait(0)) {

				// A foreground reload is in flight and will settle the pending generation.
				Volatile.Write(ref deferredRetryScheduled, 0);

				return;
			}

			try {

				// Cleared before the attempt so a fresh discard can schedule the next retry.
				Volatile.Write(ref deferredRetryScheduled, 0);

				if(Gone || reloadVersion == 0)

					return;

				ReloadAttempt();
			}
			catch(OperationCanceledException) when(disposing.IsCancellationRequested) {
				logger.LogInfo("Reload", $"Deferred reload retry abandoned: the workspace is being released ({loadPath})");
			}
			catch(Exception ex) {
				
				// Nothing above this on a timer thread — an escape would take the process down.
				logger.LogError("Reload", $"Deferred reload retry failed: {ex.GetType().Name}: {ex.Message}");
				
				// A healing retry that failed outright — it waited out the load timeout behind a long build,
				// say — still has its budget: nothing else retries an unhealthy workspace while no call needs a
				// compilation, so it is re-armed rather than dropped (#300 review). Still under reloadGate.
				if(!Gone && healingRetriesLeft > 0 && reloadVersion != 0) {
					
					healingRetriesLeft--;
					
					logger.LogInfo("Reload", $"Healing retry re-armed after the failure: in {MaxDeferMs} ms, {healingRetriesLeft} left after it");
					
					ScheduleDeferredRetry(MaxDeferMs);
				}
			}
			finally {
				reloadGate.Release();
			}
		}

		/// <summary>
		///     Schedules the next retry. The delay is seeded with the measured cost of the attempt
		///     that just failed, so a retry never runs more often than it costs — bounding retry
		///     work to roughly a 50% duty cycle whether a load takes one second or twenty — and
		///     doubling while contention persists.
		/// </summary>
		void ScheduleDeferredRetry(int delayMs)
		{
			lock(deferLock) {

				if(Gone)

					return;

				Volatile.Write(ref deferredRetryScheduled, 1);

				deferredRetryTimer?.Dispose();
				deferredRetryTimer = new Timer(_ => DeferredRetryCallback(), null, delayMs, Timeout.Infinite);
			}
		}

		/// <summary>
		///     One reload attempt: load, retry on dropped references, then either promote or
		///     discard and defer. Callers must hold <see cref="reloadGate"/>.
		/// </summary>
		void ReloadAttempt()
		{
			var gen = reloadVersion
			;

			// Before the load reads anything: a file edited after the load read it, in a directory
			// the current watch plan does not cover, is only caught by reconciling from here.
			var reloadStartedUtc = DateTime.UtcNow;

			// Load workspace OUTSIDE the write lock — this can take seconds for large solutions
			// and would block every concurrent reader for the duration.
			logger.LogInfo("Reload", $"Reloading workspace ({loadMode}: {loadPath})")
			;

			var sw = System.Diagnostics.Stopwatch.StartNew();

			// Nullable so the write-lock block can hand off ownership by nulling it out.
			Workspace? newWorkspace;
			ProjectId  newProjectId;

			(newWorkspace, newProjectId) = LoadForMode();
			var newFindings = FindingsOf(newWorkspace);

			// The projects the live workspace is already unhealthy on. Stable for this attempt: only a
			// reload replaces the workspace, and this one holds reloadGate.
			ProjectKey[] liveUnhealthy = [..ProjectsWithoutReferences(PeekSolution()).Union(projectsNotRestored).Union(projectsWithLoadFailures).Union(projectsShortOfReferences.Select(partial => partial.Project))];

			// Contended design-time builds can silently drop a project's references, or fail on a
			// project file and leave its options at defaults (#300) — results would be wrong, not
			// failed. The initial load retries the same way; the reload path is the likelier victim,
			// since it is often triggered by the very file writes that cause the contention.
			// Contention comes and goes, so a retry is for a project the live workspace loaded well. One
			// it is unhealthy on too is failing for good — an import that is not there, a target that
			// always fails in a design-time build — and another load would take seconds to say so again.
			var retry = 0;

			while(retry < ReloadRetries
			      && RetryableUnhealthy(newWorkspace, newFindings).Except(liveUnhealthy).Any()) {

				var retryDelayMs = Backoff.DelayMs(retry, Backoff.DefaultSeedMs, MaxRetryDelayMs)
				;

				logger.LogInfo("Reload", $"Unhealthy reload ({UnhealthyReason(newWorkspace, newFindings)}) — attempt={retry + 2} delay_ms={retryDelayMs}");

				newWorkspace.Dispose();
				Thread.Sleep(retryDelayMs);

				(newWorkspace, newProjectId) = LoadForMode();
				newFindings                = FindingsOf(newWorkspace);
				retry++;
			}

			// Never replace a healthy project with an unhealthy one. A stale-but-correct
			// compilation beats a fresh-but-wrong one: dropped references and default options
			// produce plausible-looking results rather than visible failures, so promoting this
			// would silently corrupt every subsequent query. Worse is counted project by project,
			// as the retries above count it: a reload that breaks Good is worse even while Bad has
			// been broken all along — only Bad's state was there to lose (#300 review). Where the
			// reload breaks nothing the live workspace had working there is nothing to protect, so
			// promote regardless — otherwise a bad first load could never recover. And not forever:
			// past MaxConsecutiveDiscards the failure is taken to be the project's own (an edit that
			// broke it, a new project that never loads), which no retry will clear. Discarding would
			// then keep a workspace that ignores the edit, and reload the whole solution every half
			// minute for as long as it lasts; promoting shows the edit, and the workspace says it is
			// unhealthy — and keeps retrying a while longer (see the healing retries below), since
			// contention can outlast the discards too.
			// A project that was never restored is not retried and not healed (#399): no reload fixes it,
			// roslyn_restore_packages does, and flags the reload that picks it up. It still counts as worse:
			// a reload that leaves a project the live workspace had working without references and without
			// an assets file (obj\ deleted, say) must not replace it any more than one that dropped them
			// (#399 review). Past the cap it is promoted and reported like any other.
			var stillUnhealthy  = RetryableUnhealthy(newWorkspace, newFindings);
			// A project the live workspace does not hold cannot have lost a restore (#549 review): a pull, or an
			// agent's new project file, brings one in unrestored, and discarding the reload for it kept the whole
			// workspace on its old text for four rounds of backoff, under a message that blamed contention.
			var liveProjects    = PeekSolution().Projects.Select(ProjectKey.Of).ToHashSet();
			var newIsWorse      = UnhealthyProjects(newWorkspace, newFindings)
				.Except(liveUnhealthy)
				.Any(project => !newFindings.NotRestored.Contains(project) || liveProjects.Contains(project));
			var promotedPastCap = newIsWorse && consecutiveDiscards >= MaxConsecutiveDiscards;
			var discardedBefore = consecutiveDiscards;

			if(promotedPastCap)
				logger.LogInfo("Reload", $"Promoting an unhealthy reload ({UnhealthyReason(newWorkspace, newFindings)}) after {discardedBefore} discarded in a row");

			if(newIsWorse && !promotedPastCap) {

				// Seed = what this attempt actually cost, so the retry rate self-scales to the
				// workspace instead of relying on a constant that fits neither big nor small.
				var deferMs = Backoff.DelayMs(
					consecutiveDiscards,
					(int) Math.Min(sw.ElapsedMilliseconds, MaxDeferMs),
					MaxDeferMs
				);

				consecutiveDiscards++;

				var reason = UnhealthyReason(newWorkspace, newFindings);

				newWorkspace.Dispose();

				RecordUnhealthyLoad(
					$"Reload discarded — the reloaded workspace had {reason}. "
					+ "Keeping the previous workspace, whose text may now be one edit stale. "
					+ "Once nothing else is building, call roslyn_reload if symbol results still look outdated: "
					+ "it takes the next load as it comes, where this reload kept the workspace that had its references."
				);

				logger.LogInfo("Reload", $"Discarded reload — still {reason}; keeping previous workspace, retry attempt={consecutiveDiscards} delay_ms={deferMs}");

				// reloadVersion stays set: the deferred retry picks up the newest generation.
				ScheduleDeferredRetry(deferMs);

				return;
			}

			WarnIfUnhealthy(newWorkspace, newFindings);

			// After WarnIfUnhealthy, so last_unhealthy_load says why an unhealthy workspace replaced a healthy one.
			if(promotedPastCap)
				RecordUnhealthyLoad(
					$"Reload promoted although it had {UnhealthyReason(newWorkspace, newFindings)}: {discardedBefore} reloads in a row "
					+ "were discarded for it, so it is taken to be the project's own state rather than contention. "
					+ $"Retrying every {MaxDeferMs / 1000} s up to {MaxHealingRetries} more times; call roslyn_reload once the cause is "
					+ "fixed if the workspace does not recover by then."
				);

			consecutiveDiscards = 0;

			var newProjectMap = BuildProjectMapFor(newWorkspace);
			
			// Looks at the file system, so it is done out here and only swapped in under the lock.
			var newPhysicalIndex = BuildPhysicalIndex(newWorkspace.CurrentSolution);
			
			// Out here for the same reason: a link on the way to a project directory or to a file
			// the build uses is followed.
			var newTrust = Boundary.Plan(newProjectMap.Keys, FilesUsedBy(newWorkspace.CurrentSolution), NotOwn(newWorkspace.CurrentSolution));

			Workspace? oldWorkspace = null;
			int        projectCount = 0;
			string     references   = "";

			@lock.EnterWriteLock();

			try {

				// Another thread may have loaded while we were outside the lock,
				// or another invalidation arrived — discard our load in both cases.
				// Leave newWorkspace non-null so the finally block disposes it.
				if(reloadVersion != gen)

					return;

				oldWorkspace = workspace;
				workspace    = newWorkspace;
				newWorkspace = null;     // ownership transferred; don't dispose in finally

				defaultProjectId = newProjectId;
				projectMap.Clear();

				foreach(var kvp in newProjectMap)
					projectMap[kvp.Key] = kvp.Value;

				// With the projects it now holds, under the lock they are swapped under (#541).
				Boundary.Adopt(newTrust);

				compilationCache.Clear();
				Changes.Increment();

				// Swapped in with the solution it was built from, under the same lock.
				physicalIndex            = newPhysicalIndex;
				projectsWithLoadFailures = newFindings.Failed;
				
				// Told once per project, as it becomes one: a reload of a solution still waiting for its
				// restore does not say it again at every edit.
				// A notice nobody took yet names projects as they were: once one of them is restored
				// it is taken back, and said anew for all that still are, where there was one to take.
				if(projectsNotRestored.Except(newFindings.NotRestored).Any() && WatchNews.Withdraw(Changes, WatchNews.NotRestored))
					AnnounceNotRestored(newFindings.NotRestored);
				else
					AnnounceNotRestored([..newFindings.NotRestored.Except(projectsNotRestored)]);
				
				projectsNotRestored      = newFindings.NotRestored;
				projectsShortOfReferences = newFindings.Partial;
				
				// Said anew when the imports are not the ones they were: a notice nobody took yet would
				// name an import that has since been mended.
				if(!projectsWithMissingImports.ToHashSet().SetEquals(newFindings.Imports)) {
					
					WatchNews.Withdraw(Changes, WatchNews.MissingImports);
					AnnounceMissingImports(newFindings.Imports);
				}
				
				projectsWithMissingImports = newFindings.Imports;

				// The sync clock moves before the flag is cleared (#647): a catch-up scan that found
				// the flag cleared and the clock still at its old time took the project file this
				// reload was for as written since, and flagged a second one.
				MarkSynced();
				
				// Only clear the version counter if no new invalidation arrived between
				// our load and the write-lock CAS — if one did, we'll reload again next call.
				Interlocked.CompareExchange(ref reloadVersion, 0, gen)
				;

				projectCount = workspace.CurrentSolution.Projects.Count();
				references   = ReferenceCounts(workspace.CurrentSolution);
			}
			finally {

				@lock.ExitWriteLock();

				// Dispose and log happen outside the write lock — readers are unblocked first.
				newWorkspace?.Dispose();    // only set if we lost the race
			}

			oldWorkspace?.Dispose();

			MarkSynced();
			logger.LogInfo("Reload", $"Workspace reloaded in {sw.ElapsedMilliseconds}ms ({projectCount} projects)");
			
			if(references.Length > 0)
				logger.LogInfo("Reload", references);
			
			LogTrust(newTrust);

			// Healing retries. A workspace promoted past the cap is unhealthy, and nothing else would reload
			// it until the next edit: contention that outlasted the discards — a long build outside the
			// server — would leave it broken although it is over. So it is retried at the longest deferral,
			// a bounded number of times: a failure that is the project's own costs that many loads, then
			// stops. A healthy promotion, whatever triggered it, ends the run.
			if(stillUnhealthy.Length == 0)
				healingRetriesLeft = 0;
			else if(promotedPastCap)
				healingRetriesLeft = MaxHealingRetries;

			if(stillUnhealthy.Length > 0 && healingRetriesLeft > 0) {

				healingRetriesLeft--;

				// Pending, as it is: the deferred retry only runs while a reload is.
				Interlocked.Increment(ref reloadVersion);

				logger.LogInfo("Reload", $"Still unhealthy ({UnhealthyReason(workspace, new LoadFindings(projectsWithLoadFailures, projectsNotRestored, projectsShortOfReferences, projectsWithMissingImports))}); healing retry in {MaxDeferMs} ms, {healingRetriesLeft} left after it");

				ScheduleDeferredRetry(MaxDeferMs);
			}

			// A reload can add or remove projects; the watch set ignores this when the directories
			// it planned for are unchanged. When it does replace watchers there is a moment with
			// the old ones gone and the new ones not yet live, so edits since the reload began
			// are reconciled by timestamp once they are.
			ApplyWatchPlan(PeekSolution(), reloadStartedUtc);
		}


	// ── Compilation cache ────────────────────────────────────────────────
		
		Compilation RebuildCompilation(ProjectId projectId, Solution solution, int capturedGen)
		{
			var project = solution.GetProject(projectId)!;
			
			// GetCompilationAsync can take seconds — run outside the lock so concurrent
			// readers are not blocked.
			var compilation = project.GetCompilationAsync().GetAwaiter().GetResult() ?? CSharpCompilation.Create("empty")
			;
			
			// Briefly take the write lock only to cache the result.
			// A concurrent thread may have compiled and stored first — prefer theirs.
			// Only cache if the workspace generation hasn't changed — a concurrent reload
			// clears compilationCache and bumps reloadVersion; storing here would reinsert
			// a stale entry that callers would pick up before the next reload.
			// And only the current solution's: a change applied to the live solution clears the
			// cache without a new generation, and a compilation from before it, stored after it,
			// would answer every call until the next change (#685).
			@lock.EnterWriteLock()
			;
			
			try {
				
				if(compilationCache.TryGetValue(projectId, out var concurrent))
					
					return concurrent;
				
				if(reloadVersion == capturedGen && ReferenceEquals(workspace.CurrentSolution, solution))
					compilationCache[projectId] = compilation;
				
				return compilation;
			}
			finally {
				@lock.ExitWriteLock();
			}
		}
		
		void InvalidateCompilation()
		{
			@lock.EnterWriteLock();
			
			try {
				
				compilationCache.Clear();
				Changes.Increment();
			}
			finally {
				@lock.ExitWriteLock();
			}
		}
	}
}
