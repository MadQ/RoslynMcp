using System.Collections.Concurrent;

namespace RoslynMcp;

/// <summary>
///     A watch root that is not watched as it should be, with what its watcher said. Either the
///     watcher is not running (it could not start, or it stopped), or it runs and misses part of
///     what is under it (#499).
/// </summary>
internal sealed record WatchRootProblem(string Path, string Reason);

/// <summary>
///     What a workspace's file watching amounts to (#495): how many roots are watched, and the ones
///     that are not. Under an unwatched root a change made outside the server is not seen: an
///     existing file still shows as drift when <c>roslyn_check_drift</c> is asked, a new file does
///     not show anywhere until a reload.
///     <para>
///         A degraded root (#499) is counted in <paramref name="Live"/>: its watcher runs, and some
///         directory under it has no watch. On Linux that is the limit on watches, which the watcher
///         reports for each directory it could not add and then goes on.
///     </para>
/// </summary>
internal sealed record WatchStatus(int Live, WatchRootProblem[] Unwatched, WatchRootProblem[] Degraded)
{
	/// <summary>Whether any root is not watched as it should be.</summary>
	public bool HasProblem => Unwatched.Length + Degraded.Length > 0;
	
	/// <summary>What is not watched, for a sentence: all of the workspace, or part of it.</summary>
	public string Extent => Live == 0 ? "the workspace" : "part of the workspace";
	
	/// <summary>
	///     The state as sentences for an agent, empty when every root is watched: what failed, what
	///     that costs, and what helps. On Linux the cause is nearly always one of the two inotify
	///     limits, which a reload does not lift, so the limit is named before the reload.
	/// </summary>
	public string Problem {
		get {
			var parts = new List<string>(2);
			
			if(Unwatched.Length > 0) {
				
				var remedy = OperatingSystem.IsLinux()
					? "On Linux this is usually the limit on inotify instances: raise fs.inotify.max_user_instances (sysctl), then call roslyn_reload."
					: "Call roslyn_reload once the cause is gone.";
				
				parts.Add($"{Unwatched.Length} of {Live + Unwatched.Length} watch root(s) are not watched ({Unwatched[0].Reason}). "
					+ "Files created or changed there outside the server are not noticed; a new file is not seen at all until the workspace reloads. "
					+ remedy);
			}
			
			if(Degraded.Length > 0) {
				
				var remedy = OperatingSystem.IsLinux()
					? "On Linux this is usually the limit on inotify watches: raise fs.inotify.max_user_watches (sysctl), then call roslyn_reload."
					: "Call roslyn_reload once the cause is gone.";
				
				parts.Add($"{Degraded.Length} watch root(s) are watched only in part ({Degraded[0].Reason}). "
					+ "In some directories under them, files created or changed outside the server are not noticed. "
					+ remedy);
			}
			
			return string.Join(' ', parts);
		}
	}
}

/// <summary>
///     What a workspace has to say unasked, waiting to be told (#495). A watcher fails to start on
///     a background thread, after the call that loaded its workspace has answered, so there is no
///     call to put the news in: it is posted here and a later tool answer carries it as a caution.
///     A load that finds projects never restored posts here too (#549), so the first answer after
///     it says so, not the first errors.
///     <para>
///         Kept per workspace, by its change counter, and told only on the answer of a call that
///         used that workspace (#654). One queue for the process put a solution's note on
///         whichever answer came next: roslyn_info carried the note of a solution a search over
///         several had loaded and unloaded again, and that search's own answer named one solution
///         of the four that had the problem. A caution reads as being about its answer. What a
///         retired workspace had to say is dropped: nobody asks about it any more, and the one
///         loaded in its place posts its own.
///     </para>
/// </summary>
internal static class WatchNews
{
	static readonly Lock gate = new();
	static readonly Dictionary<WorkspaceChangeCounter, List<string>> pending = [];
	
	// More than a few for one workspace are one cause seen several times; the rest is in roslyn_check_drift.
	const int Limit = 4;
	
	// How each kind of notice begins, which is what it is withdrawn by.
	internal const string NotRestored = "Never restored";
	internal const string Unwatched   = "File watching is off";
	internal const string MissingImports = "An import names a file that is not there";
	
	// False when the workspace has its fill: the caller then has not said it, and says it again later.
	internal static bool Post(WorkspaceChangeCounter about, string news)
	{
		lock(gate) {
			
			Prune();
			
			// Said, as far as the caller is concerned: there is nobody left to tell.
			if(about.Retired)
				
				return true;
			
			if(!pending.TryGetValue(about, out var notes))
				pending[about] = notes = [];
			
			if(notes.Contains(news))
				
				return true;
			
			if(notes.Count >= Limit)
				
				return false;
			
			notes.Add(news);
			
			return true;
		}
	}
	
	// Everything the workspaces a call used have to say, joined, or null. All of it at once: told
	// one note an answer, the rest of one load's findings came with calls about something else.
	internal static string? Take(IReadOnlyCollection<WorkspaceChangeCounter> used)
	{
		lock(gate) {
			
			Prune();
			
			List<string>? taken = null;
			
			foreach(var workspace in used)
				if(pending.Remove(workspace, out var notes))
					(taken ??= []).AddRange(notes);
			
			return taken is null ? null : string.Join(' ', taken);
		}
	}
	
	// Takes back what a workspace was going to say of one kind, once it is no longer so: a
	// notice waits for an answer about its workspace, and after a restore and a reload, or a
	// reload that started the watchers, the first such answer named a problem that was gone.
	// True when something was waiting: the caller then knows there is a notice to say anew.
	internal static bool Withdraw(WorkspaceChangeCounter about, string kind)
	{
		lock(gate) {
			
			if(!pending.TryGetValue(about, out var notes))
				
				return false;
			
			var taken = notes.RemoveAll(note => note.StartsWith(kind, StringComparison.Ordinal)) > 0;
			
			if(notes.Count == 0)
				pending.Remove(about);
			
			return taken;
		}
	}
	
	static void Prune()
	{
		List<WorkspaceChangeCounter>? gone = null;
		
		foreach(var workspace in pending.Keys)
			if(workspace.Retired)
				(gone ??= []).Add(workspace);
		
		if(gone is not null)
			foreach(var workspace in gone)
				pending.Remove(workspace);
	}
}
