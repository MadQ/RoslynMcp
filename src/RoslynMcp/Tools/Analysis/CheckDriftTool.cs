using System.ComponentModel;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class CheckDriftTool : RoslynMcpTool
{
	public CheckDriftTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	// FS timestamp granularity plus the 300ms FSW debounce window — changes younger than this
	// relative to the last sync may still be syncing and are not reported as drift.
	private static readonly TimeSpan DriftTolerance = TimeSpan.FromSeconds(2);
	
	private const int MaxReportedFiles = 200;
	
	[McpServerTool(Name = "roslyn_check_drift", ReadOnly = true, Title = "Check Drift", OpenWorld = false, Idempotent = true)]
	[Description(
		"Workspace health probe — the tool to reach for when symbol results look wrong or stale, or when " +
		"roslyn_get_diagnostics reports errors you do not believe. Checks three independent axes. " +
		"(1) Source drift: files whose on-disk state changed without the workspace noticing — a " +
		"FileSystemWatcher miss (network drives, event buffer overflow, excluded directories). A healthy " +
		"workspace reports drifted: false. Newer files are compared with workspace text, so the server's own " +
		"edits and timestamp-only touches are not drift. Changes within the sync clock's ~2-second tolerance " +
		"are not compared. (2) Load health: workspace_healthy is false when a project loaded with zero " +
		"metadata references (projects_without_references), which happens when a contended MSBuild design-time " +
		"build silently drops them, or when MSBuild failed on a project's own file (projects_with_load_failures), " +
		"which can leave its compilation options at defaults — Nullable off in a project that enables it. " +
		"A project that has no project.assets.json and either no references or a PackageReference is listed in " +
		"projects_not_restored: it was never restored, its packages' types are not found, and roslyn_restore_packages " +
		"(not a reload) fixes it. " +
		"A project that has references but not every compile-time assembly its restored packages list is in " +
		"projects_with_missing_references, with the count and the first file names: a load that came up short, " +
		"where a type of a missing assembly reads as 'not found'. " +
		"A project that imports a file which is not there is in projects_with_missing_imports, with the file and line of the Import element, " +
		"its path as written and the file looked for: the load passes over such an import, so the project is held without whatever the file " +
		"sets while a build of it fails (MSB4019), and creating the file or correcting the import is the remedy, not a reload. " +
		"That state makes symbol results wrong-but-plausible and makes roslyn_get_diagnostics report phantom " +
		"CS0246/CS0234 errors or CS8632 warnings for code that builds fine — source can be perfectly in sync " +
		"while this is broken. " +
		"(3) Pending reload: reload_pending is true when a change could not be applied incrementally and the " +
		"reload servicing it has not finished — the workspace is behind disk. This is the only axis that can " +
		"account for a newly added file, because drifted_files is built from documents the workspace already " +
		"has and a brand-new file is not one of them. " +
		"Drift, a pending reload and a load that came up short are fixed by roslyn_reload, which unloads the workspace so that the next " +
		"call loads it afresh; a project never restored needs roslyn_restore_packages, and a failure in a project's own file needs " +
		"that file fixed first. Drift alone can also be cleared by re-saving the files " +
		"through roslyn editing tools. last_unhealthy_load is present when an unhealthy load happened " +
		"at any point, even if the workspace has since recovered. " +
		"Beside the three axes, unwatched_roots lists the directories whose file watcher could not start or has stopped, with the reason " +
		"(on Linux, usually the limit on inotify instances): changes made there outside the server are not noticed, and a new " +
		"file is not seen until a reload. degraded_roots lists the directories whose watcher runs and reported that it cannot " +
		"watch everything under them (on Linux, usually the limit on inotify watches): changes in some of their subdirectories " +
		"are not noticed. A reload helps with either only once the cause is gone: the hint says what that is.")]
	public async Task<object> CheckDrift(CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null)
	{
		using var scope = BeginTool("roslyn_check_drift", null);
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		// Resolved before the peek so a bad or missing path — including an omitted projectPath with no
		// default workspace — surfaces as the structured path error, not an exception the peek's
		// filter below does not cover. GetWorkspaceInfo never runs a pending reload, so the peek
		// still observes the workspace as-is.
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out _, out var wsError))
			
			return scope.Error(wsError);
		
		// PeekSolution, not GetSolution: forcing the pending reload would re-sync the workspace
		// and hide exactly the staleness this probe exists to measure.
		Microsoft.CodeAnalysis.Solution solution;
		
		try {
			solution = workspace.PeekSolution(projectPath);
		}
		catch(Exception ex) when(ex is InvalidOperationException or IOException or DirectoryNotFoundException) {
			
			return scope.Error(new ErrorResult(ex.Message));
		}
		
		var lastSynced        = workspace.GetLastSyncedUtc(projectPath);
		var cutoff            = lastSynced + DriftTolerance;
		
		var drifted      = new List<string>();
		var checkedCount = 0;
		
		foreach(var document in solution.Projects.SelectMany(p => p.Documents)) {
			
			// In-memory / source-generated documents have nothing on disk to drift against.
			if(document.FilePath is not { Length: > 0 } path)
				continue;
			
			checkedCount++;
			
			// An own edit can precede its watcher flush. Advancing the global clock for it
			// would also hide unrelated missed writes, so confirm only this document's text.
			var differs = !File.Exists(path);
			
			if(!differs && File.GetLastWriteTimeUtc(path) > cutoff) {
				
				try {
					
					var inWorkspace = await document.GetTextAsync(cancellationToken);
					using var stream = FileReader.OpenUnbounded(path);
					var onDisk       = SourceText.From(stream, inWorkspace.Encoding ?? FileWriter.Utf8NoBom);
					
					differs = !onDisk.ContentEquals(inWorkspace);
				}
				catch(FileNotFoundException) {
					differs = true;
				}
				catch(DirectoryNotFoundException) {
					differs = true;
				}
				catch(System.Text.DecoderFallbackException) {
					
					// The file holds bytes the document's encoding rejects — saved since in another
					// encoding, or damaged. Either way it is not the workspace's text: drift, not a
					// failure of the whole probe.
					differs = true;
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					return scope.Error(new ErrorResult($"Cannot compare '{path}' with workspace text: {ex.Message}"));
				}
			}
			
			// Missing counts as drift too — the workspace still serves the deleted file's text.
			if(differs)
				drifted.Add(TryMakeRelative(path, rootPath) ?? path);
		}
		
		// Dedupe (multi-TFM projects surface the same file per framework) and sort for
		// deterministic output.
		string[] driftedFiles = [..drifted
			.Distinct(SecurityBoundary.PathComparer)
			.Order(StringComparer.Ordinal)];
		
		// Second axis: a workspace can be perfectly in sync with disk and still be useless if its
		// design-time build dropped every metadata reference, or failed on a project file and left its
		// options at defaults. Report both.
		var health        = TryGetHealth(projectPath);
		var unhealthy     = health is { IsHealthy: false };
		var reloadPending = health is { ReloadPending: true };

		var result = new CheckDriftResult(
			driftedFiles.Length > 0,
			driftedFiles.Length,
			driftedFiles[..Math.Min(driftedFiles.Length, MaxReportedFiles)],
			checkedCount,
			lastSynced.ToString("O"),
			isMSBuild,
			WorkspaceHealthy:          !unhealthy,
			ProjectsWithoutReferences: health is { ProjectsWithoutReferences: { Length: > 0 } dropped } ? [..dropped.Select(key => key.Name)] : null,
			ProjectsWithLoadFailures:  health is { ProjectsWithLoadFailures: { Length: > 0 } failed } ? [..failed.Select(key => key.Name)] : null,
			ProjectsNotRestored:       health is { ProjectsNotRestored: { Length: > 0 } unrestored } ? [..unrestored.Select(key => key.Name)] : null,
			ProjectsWithMissingReferences: health is { ProjectsWithMissingReferences: { Length: > 0 } partial }
				? [..partial.Select(project => new MissingReferencesInfo(project.Project.Name, project.Missing.Length, project.Expected, project.Missing[..Math.Min(project.Missing.Length, PartialReferences.NamedAssemblies)]))]
				: null,
			LastUnhealthyLoad:         health?.LastUnhealthyLoad,
			ReloadPending:             reloadPending)
		{
			ProjectsWithMissingImports = health is { ProjectsWithMissingImports: { Length: > 0 } imports }
				? [..imports.Select(import => new MissingImportInfo(import.Project.Name, TryMakeRelative(import.File, rootPath) ?? import.File, import.Line, import.Import, TryMakeRelative(import.Path, rootPath) ?? import.Path))]
				: null,
			
			// reload_pending is reported first when set: it is the only signal that can account
			// for a file the workspace has never seen, which drifted_files structurally cannot.
			Hint = reloadPending
				? "A file change is waiting on a workspace reload that has not completed, so the workspace is "
					+ "behind disk — a newly added file may not appear in symbol results at all. This usually "
					+ "clears on its own within seconds; if it persists, something is holding a file the MSBuild "
					+ "design-time build needs. Call roslyn_reload to load the workspace afresh."
				: (driftedFiles.Length > 0, unhealthy) switch {

				// An import of a file that is not there (#707): the file or the import is the remedy.
				(var anyDrift, true) when health!.OnlyMissingImports =>
					$"The workspace {health.Problem}."
					+ (reloadPending ? " A reload is pending and runs at the next call that needs the solution." : "")
					+ (anyDrift ? " Files also changed on disk without the workspace noticing: roslyn_reload picks those up." : ""),

				// Never restored: a restore, not a reload, is the remedy (#399).
				(var anyDrift, true) when health!.OnlyNeedsRestore =>
					$"The workspace {health.Problem}. No reload helps until then."
					+ (anyDrift ? " Files also changed on disk without the workspace noticing; the reload after the restore picks them up." : ""),

				(true, true) =>
					"Two separate problems. Files changed on disk without the workspace noticing, AND the workspace "
					+ $"{health!.Problem}. Call roslyn_reload — it fixes both, unless the load failure is the project "
					+ "file's own (see load_warnings from roslyn_get_project_info), which only fixing the file does.",

				// No promise that a real build succeeds: a failure of the project file itself (an import that
				// is not there) breaks that build too, and no reload repairs it (#300 review).
				(false, true) =>
					$"Source is in sync, but the workspace {health!.Problem}. Symbol results are unreliable and "
					+ "roslyn_get_diagnostics may report phantom errors or warnings. Usually that is contention — "
					+ "something else writing the same obj\\ files — and roslyn_reload loads it afresh; if load_warnings "
					+ "(roslyn_get_project_info) show a failure of the project file itself, fix that instead. "
					+ "roslyn_build_project runs a real build and tells the two apart.",

				(true, false) =>
					"Files changed on disk without the workspace noticing. Symbol results may be stale — call "
					+ "roslyn_reload, or re-save the files through roslyn editing tools.",

				_ => null,
			}
		};

		// Fourth axis (#495): a directory whose watcher is not running, or (#499) runs with holes.
		// It explains drift that keeps coming back, and it is the one state in which a new file is
		// found by nothing.
		var watching = health?.Watching is { HasProblem: true } partly ? partly : null;
		
		if(watching is not null) {
			
			var problem = $"File watching is off for {watching.Extent}: {watching.Problem}";
			
			// Relative where that names a directory below the root. The root itself (".") and a
			// directory outside it ("..\\..\\x") are given whole, as roslyn_info gives them.
			string Shown(string path)
				=> TryMakeRelative(path, rootPath) is { } relative && relative != "." && !relative.StartsWith("..", StringComparison.Ordinal) ? relative : path;
			
			result = result with {
				
				UnwatchedRoots = watching.Unwatched.Length > 0 ? [..watching.Unwatched.Select(root => new WatchRootProblemInfo(Shown(root.Path), root.Reason))] : null,
				DegradedRoots  = watching.Degraded.Length > 0 ? [..watching.Degraded.Select(root => new WatchRootProblemInfo(Shown(root.Path), root.Reason))] : null,
				Hint           = result.Hint is null ? problem : $"{result.Hint} Also: {problem}"
			};
		}
		
		var outcome = (driftedFiles.Length > 0, unhealthy) switch {

			(true, true)  => $"{driftedFiles.Length} drifted, unhealthy load",
			(false, true) => "in sync, unhealthy load",
			(true, false) => $"{driftedFiles.Length} drifted",
			_             => "in sync",
		};

		if(reloadPending)
			outcome += ", reload pending";
		
		if(watching is { Unwatched.Length: > 0 })
			outcome += $", {watching.Unwatched.Length} unwatched root(s)";
		
		if(watching is { Degraded.Length: > 0 })
			outcome += $", {watching.Degraded.Length} degraded root(s)";

		return scope.Outcome(outcome, result);
	}
}
