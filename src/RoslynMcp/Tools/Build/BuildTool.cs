using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class BuildTool : RoslynMcpTool
{
	public BuildTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	// Diagnostic codes to ignore (non-actionable SDK/tooling warnings).
	private static readonly HashSet<string> IgnoredDiagnostics = new(StringComparer.OrdinalIgnoreCase) {
		"NETSDK1209", // "The current Visual Studio version does not support targeting .NET X"
	};
	
	// Matches MSBuild diagnostic lines with source location:
	//   path(line,col): error CS0103: message [proj::TargetFramework=net10.0]
	//   path(line,col): warning CS8600: message [proj]
	// The optional <context> capture contains the bracket suffix content for TFM extraction.
	private static readonly Regex DiagnosticLine = new(
		@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s+(?<severity>error|warning)\s+(?<code>\w+):\s+(?<message>.+?)(?:\s+\[(?<context>[^\]]+)\])?$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase
	);
	
	// Matches project-level diagnostics without source location, in two forms:
	//   J:\...\proj.csproj : error NU1101: Unable to find package XYZ [TargetFramework=net10.0]
	//   MSBUILD : warning MSB3245: Could not resolve assembly reference.
	//   error NETSDK1045: The current .NET SDK does not support targeting .NET 10.
	// The file prefix + separator are optional to catch bare SDK/engine errors (no source path).
	// Whitespace around ':' (when present) avoids false matches on drive-letter colons in paths.
	// Code must be letters + digits (e.g. NU1101, MSB3245, NETSDK1045) to avoid false positives.
	private static readonly Regex ProjectLevelDiagnosticLine = new(
		@"^(?:(?<file>.+?)\s+:\s+)?(?<severity>error|warning)\s+(?<code>[A-Za-z]+\d+):\s+(?<message>.+?)(?<context>(?:\s+\[[^\]]+\])+)?$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase
	);
	
	[McpServerTool(Name = "roslyn_build_project", Title = "Build Project", OpenWorld = true, Destructive = false)]
	[Description(
		"Fully validate the project — use this before committing or when you need confidence it completely builds. " +
		"Runs in two tiers: (1) Roslyn in-process C# type/symbol check — fast, no process spawn; " +
		"if errors are found, dotnet build is skipped and the Roslyn errors are returned immediately. " +
		"(2) 'dotnet build' when Roslyn is clean — catches what Roslyn cannot see: " +
		"MSBuild target errors, SDK version issues, and source generator problems. " +
		"The build runs without a restore (--no-restore): roslyn_restore_packages restores packages. " +
		"A build that ran answers outputs[], the assembly each project wrote (project, path), as MSBuild reported it. " +
		"artifactsPath puts all of the build's output below another folder and leaves the usual bin and obj alone: for when the binaries there are in use " +
		"(a running application holds them, MSB3027/MSB3021) or must not be replaced. Only such a build restores first, into that folder, and so may reach the NuGet feeds. " +
		"Does not modify source files. " +
		"To check whether code compiles, use roslyn_get_diagnostics instead — it answers in-process, without spawning a build. " +
		"Build once per solution, not once per project: projects in one solution share build output, so omit projectPath " +
		"to build the whole default solution in a single run. Do not issue several builds in parallel — the server runs " +
		"one dotnet build/clean/restore at a time and queues the rest, so parallel calls only wait. " +
		"Requires a .csproj to be present. " +
		"Returns succeeded, error_count, warning_count and the errors and warnings grouped as roslyn_get_diagnostics groups its findings: " +
		"files[] by file, in[] by the declaration each is in ('method Enqueue', with its lines to pass to roslyn_read_file and where its node starts " +
		"for roslyn_replace_in_code), and findings[] once per code and message with places[] of line, column and the line's text, " +
		"so an error can often be fixed without reading the file. " +
		"NuGet/MSBuild errors (NU*, MSB*) without a source location are under general, each with the project file MSBuild named as project. " +
		"When the Roslyn check's errors follow from a restore that lacks packages the project files declare, the answer leads with that, " +
		"counts those errors in errors_from_load instead of listing them, and runs no build: roslyn_restore_packages is the remedy. " +
		"exit_code is null when build_skipped is true (no dotnet build ran). " +
		"When succeeded is false but error_count is 0, check the error_details field — it contains the raw build " +
		"output tail (last 30 lines) and explains the failure (e.g. locked output file, linker error). " +
		"Do NOT run dotnet build in a terminal to investigate — error_details already has the output you need.")]
	public async Task<object> BuildProject(
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Target framework to build, e.g. 'net10.0'. Omit to build every target framework. When given, the Roslyn check also covers only that framework.")] string? targetFramework = null,
		[Description(
			"Default false: Roslyn errors short-circuit — dotnet build only runs when C# is clean, " +
			"validating MSBuild targets, SDK props, and source generators (without a restore: roslyn_restore_packages restores). " +
			"Set true only when you suspect an MSBuild-specific failure Roslyn cannot see " +
			"(broken .targets file, generator crash), or when roslyn_check_drift reports " +
			"workspace_healthy: false — skips the Roslyn fast-path entirely. Never set it just to confirm code compiles."
		)] bool forceBuild = false,
		[Description("When true, warnings are listed only for the files the git working tree changes (modified, added or untracked, staged or not); the ones in other files are counted in not_listed ('25 warning(s) in 14 unchanged file(s)'). Errors are always listed. warning_count still counts every warning. Default: false.")] bool changedOnly = false,
		[Description("A folder for all of this build's output, inside the workspace, relative to its root or absolute (e.g. '.artifacts/alt'): not in a project's own directory unless below a folder whose name begins with a dot, since the project would compile what the build generates there. bin and obj go below it (dotnet build --artifacts-path) and the usual output folders are not touched. The build then restores into that folder first. Needs SDK-style projects and a .NET SDK 8 or later. Omit to build where the projects build by themselves.")] string? artifactsPath = null)
	{
		using var scope = BeginTool("roslyn_build_project", null, new { targetFramework, forceBuild, changedOnly, artifactsPath });
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out var csprojPath, out var wsError))
			
			return scope.Error(wsError);
		
		if(!isMSBuild)
			
			return scope.Error(new ErrorResult("No .csproj found — build is only available in MSBuildWorkspace mode."));
		
		// The directory dotnet runs in and git is asked in: the workspace's own, where paths are
		// reported from the root of a set above it (#626). A relative path MSBuild prints is
		// relative to it.
		var buildDirectory = WalkRootOf(rootPath);
		
		// Where the output goes when the call says so (#660): a folder the boundary allows, as
		// every path a tool writes to, handed to dotnet as the boundary resolved it, so that what
		// was approved is where the build writes.
		string? artifacts = null;
		
		if(!string.IsNullOrWhiteSpace(artifactsPath)) {
			
			if(!TryResolveFileContext(projectPath, out _, out var writable, out var contextError))
				
				return scope.Error(contextError);
			
			string full;
			
			try {
				
				// A relative path is read from the root paths are reported from, as every tool
				// reads one (#626), where that names a place in this workspace; else from the
				// workspace's own root.
				var reported = Path.GetFullPath(artifactsPath, rootPath);
				
				full = SecurityBoundary.IsUnderDirectory(reported, buildDirectory) ? reported : Path.GetFullPath(artifactsPath, buildDirectory);
				
				// Read from the workspace's root, a path that begins with a directory of the
				// reported root would make that directory's name a second time, inside this
				// workspace: it was meant from the reported root, where it is another workspace's.
				// Only where the two roots differ, and not for a name the workspace has too: a
				// directory of that name in both is this workspace's.
				if(!SecurityBoundary.PathComparer.Equals(rootPath, buildDirectory) && !ReferenceEquals(full, reported) && !Path.IsPathRooted(artifactsPath)
				   && artifactsPath.Split('/', '\\').FirstOrDefault(part => part is not ("" or ".")) is { } first && first != ".."
				   && Directory.Exists(Path.Combine(rootPath, first)) && !Directory.Exists(Path.Combine(buildDirectory, first)))
					
					return scope.Error(new ErrorResult($"artifactsPath '{artifactsPath}' names a place below '{first}', which is not in the workspace being built.") {
						Hint = "Name a folder inside the workspace of the project or solution that is built, by its path from the root or as an absolute path."
					});
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
				
				return scope.Error(new ErrorResult($"artifactsPath '{artifactsPath}' is no path: {ex.Message}"));
			}
			
			if(writable.ResolveAllowed(full) is not { } approved)
				
				return scope.Error(OutsideWorkspaceError(artifactsPath, full, writable) with {
					Hint = "artifactsPath must be a folder inside the workspace: the build writes there. Name one below the workspace root, e.g. '.artifacts/alt'."
				});
			
			if(File.Exists(approved))
				
				return scope.Error(new ErrorResult($"artifactsPath '{artifactsPath}' is a file. Name a folder."));
			
			// The path reaches MSBuild as the value of a property, where a ';' or a ',' begins a
			// second one and '%xx' is unescaped: text the boundary approved as a folder's name
			// would send the output somewhere else. The rule BuildSettings has for a value.
			if(approved.AsSpan().IndexOfAny(";,\"%") >= 0 || approved.Contains("$(") || approved.Contains("@(") || approved.Any(char.IsControl))
				
				return scope.Error(new ErrorResult($"The path of artifactsPath '{artifactsPath}', '{approved}', holds a character MSBuild reads as more than a path (one of ; , \" % $( @( or a control character).") {
					Hint = "Name a folder whose path has none of them. Where the character is in the workspace's own path, no folder inside it can be named, and artifactsPath cannot be used for this workspace."
				});
			
			// The projects the folder is judged against: the loaded ones, and the one that is
			// built where the workspace does not hold it. A workspace that is being reloaded at
			// this moment has none to show, and the target alone is judged.
			Solution? held = null;
			
			try {
				held = workspace.PeekSolution(projectPath);
			}
			catch(Exception ex) when(ex is InvalidOperationException or IOException) {
				scope.Record($"the loaded projects could not be read for artifactsPath: {ex.Message}");
			}
			
			// A solution whose projects cannot be read has none to judge the folder against,
			// and unjudged it could lie in one of them.
			if(held is null && !ResolvedTargetPath(projectPath, csprojPath).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
				
				return scope.Error(new ErrorResult("The workspace's projects could not be read at this moment, so artifactsPath could not be checked against their directories.") {
					Hint = "Call again; the workspace is probably being reloaded."
				});
			
			var projectFiles = (held?.Projects ?? []).Select(project => project.FilePath).OfType<string>()
				.Append(ResolvedTargetPath(projectPath, csprojPath))
				.Where(file => file.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
				.Distinct(SecurityBoundary.PathComparer)
			;
			
			if(MisplacedArtifacts(approved, buildDirectory, projectFiles, directory => writable.ResolveAllowed(directory)) is { } misplaced)
				
				return scope.Error(new ErrorResult($"artifactsPath '{artifactsPath}' {misplaced}") {
					Hint = "Name a folder whose name begins with a dot, or one below it, e.g. '.artifacts/alt': the default items of a project leave such folders out."
				});
			
			artifacts = approved;
		}
		
		var read = Reader(rootPath);
		
		// With changedOnly, the answer with the warnings of unchanged files counted (#603): a build
		// answered 27 warnings, none in a file the agent had changed, and sent them with every call.
		async Task<BuildResult> ChangedOnlyAsync(BuildResult result, DiagnosticPlace[] findings)
		{
			if(!changedOnly)
				
				return result;
			
			var (changed, caution) = await LoadErrors.ChangedFilesAsync(buildDirectory, cancellationToken);
			
			if(changed is null)
				
				return result with { Caution = caution };
			
			var (kept, notListed) = LoadErrors.ChangedOnly(findings, read, changed);
			
			return notListed is null ? result : result with { Files = DiagnosticPlace.Group(kept), General = DiagnosticPlace.General(kept), NotListed = notListed };
		}
		
		// A solution target builds — and fast-path checks — every project in it, not just the first
		// one the workspace lists.
		var solutionPath = ResolvedSolutionPath(projectPath);
		var buildTarget  = ResolvedTargetPath(projectPath, csprojPath);
		
		// The check below skips the build on the errors it finds, so it must not find the ones of a
		// text the disk no longer has (#647): a file fixed by a script a moment before the call was
		// answered with its old errors and no build, and the binaries stayed old.
		if(!forceBuild)
			CatchUpWithDisk(projectPath);
		
		// A workspace that loaded without metadata references reports a flood of phantom
		// CS0246/CS0234 for code that compiles fine, and one whose load failed on a project file can
		// have default options (Nullable off: phantom CS8632, #300). Short-circuiting on those would
		// fail a healthy project — and worse, this tool is what callers reach for to check whether the
		// workspace is lying, so repeating the lie leaves them with no way out short of knowing about
		// forceBuild. Skip straight to the real build instead (issue #235).
		var health = TryGetHealth(projectPath)
		;
		
		// A restore flags a reload and runs none, so the health above is that of the load before
		// it (#645): a build after a restore was skipped as "never restored" again, and at every
		// further call too, since nothing on this path asks for a compilation. Where the health is
		// bad and a reload is waiting, the reload runs first and is what the build is judged by.
		if(!forceBuild && health is { IsHealthy: false, ReloadPending: true } && TryResolveSolution(projectPath, out _, out _))
			health = TryGetHealth(projectPath);
		
		// A project target is only as unhealthy as what it is built from (WorkspaceHealth.Covering); a
		// solution target builds everything, so all of it counts. Narrowed against the workspace as it
		// stands: a reload still pending here is one the health did not call for, and asking for the
		// project would run it, seconds of MSBuild that a build has no use for.
		if(health is not null && solutionPath is null && csprojPath is not null)
			health = health.Covering(workspace.PeekSolution(projectPath), [csprojPath]);
		
		var unhealthyWorkspace = health is { IsHealthy: false };
		
		// A .csproj the loaded workspace does not hold — one its solution does not list — has no
		// compilation for Roslyn to check, and checking another project's in its place would let that
		// project's errors block this build (#384). dotnet builds it all the same.
		var outsideWorkspace = solutionPath is null && csprojPath is null;
		
		if(outsideWorkspace)
			
			scope.Record("target is not a project of the loaded workspace — Roslyn check skipped");
		
		// Never restored: the build below runs with --no-restore and cannot succeed — it would hold the
		// MSBuild gate for its whole length to fail with NETSDK1004 (#399 review). The advice is the
		// answer. forceBuild still builds, as asked. Not for a target outside the loaded workspace: its
		// health was not narrowed to it, so the workspace's other projects would decide for it.
		// Nor for a build into a folder of its own, which restores there first (#660).
		if(!forceBuild && !outsideWorkspace && artifacts is null && health is { OnlyNeedsRestore: true }) {
			
			var reason = $"The workspace {health.Problem}. Builds run with --no-restore, so this one could only fail: call "
				+ "roslyn_restore_packages first, then roslyn_build_project again.";
			
			return scope.Failed("not restored — build skipped", Result(
				succeeded:    false,
				findings:     [],
				source:       "roslyn",
				buildSkipped: true,
				skipReason:   reason,
				durationMs:   0,
				exitCode:     null,
				errorDetails: null
			));
		}
		
		// Fast path: check Roslyn diagnostics first (unless forceBuild=true, the target is outside the
		// loaded workspace, or the workspace itself is unhealthy and its diagnostics cannot be trusted).
		if(!forceBuild && !unhealthyWorkspace && !outsideWorkspace) {

			// Every target the path stands for, as roslyn_get_diagnostics checks it (#383): every project of
			// a solution, and every target framework of a multi-targeted project — one Roslyn project per
			// framework, each compiled on its own, so an error under one framework's #if is not missed.
			// dotnet build -f builds that framework only, so an error under another one must not block it;
			// those are left out before they are compiled. A project without a framework suffix targets one
			// framework, which -f applies to as well. With nothing left, dotnet decides.
			var (targets, targetError) = await GetTargetsAsync(projectPath, forFile: false,
				project => targetFramework is null || FrameworkOf(project) is not { } framework
					|| string.Equals(framework, targetFramework, StringComparison.OrdinalIgnoreCase),
				cancellationToken)
			;
			
			if(targetError is not null)
				
				return scope.Error(targetError);
			
			var aggregated = new List<DiagnosticPlace>();
			
			foreach(var (compilation, _) in targets)
				aggregated.AddRange(GetRoslynDiagnostics(compilation, rootPath, anywhere: false, cancellationToken));
			
			// A project is built with the projects it references, so where the check finds errors it
			// covers them too (#614): an error in one of them came out as errors in the project named,
			// in a file where nothing was wrong, and the build that would have shown the cause was
			// skipped. Their errors only, wherever their files are: the warnings listed are those of the
			// projects named. Not gated on a single project: a solution checked for one framework leaves
			// out what it references under another. A project whose only errors are in what it is built
			// on is left to the build, which names them.
			var builtOn       = new List<(Compilation Compilation, Project? Project)>();
			var builtOnErrors = new Dictionary<DiagnosticPlace, string>();
			
			if(aggregated.Any(place => place.Severity == "error")) {
				
				// A target that another target is built on is asked again, for its files beside the
				// root: the pass over the targets left those out, and they are the cause all the same.
				var targetIds  = targets.Select(target => target.Project?.Id).OfType<ProjectId>().ToHashSet();
				var checkedIds = new HashSet<ProjectId>();
				
				foreach(var project in targets.Select(target => target.Project).OfType<Project>())
					foreach(var id in project.Solution.GetProjectDependencyGraph().GetProjectsThatThisProjectTransitivelyDependsOn(project.Id)) {
						
						if(!checkedIds.Add(id) || project.Solution.GetProject(id) is not { } dependency
							|| await dependency.GetCompilationAsync(cancellationToken) is not { } compilation)
							continue;
						
						if(!targetIds.Contains(id))
							builtOn.Add((compilation, dependency));
						
						// Materialized: the list they are compared with is the one they are added to. Only
						// the new ones are added, and all are named: the errors of a target that another
						// target is built on are listed already, and are where to start all the same.
						var errors = GetRoslynDiagnostics(compilation, rootPath, anywhere: true, cancellationToken).Where(place => place.Severity == "error").ToArray();
						
						aggregated.AddRange(errors.Except(aggregated).ToArray());
						
						// By project file: a multi-targeted project is one project to whoever fixes it.
						foreach(var error in errors)
							builtOnErrors.TryAdd(error, Path.GetFileName(dependency.FilePath) ?? dependency.Name);
					}
			}
			
			// A file linked into several projects, and every file of a multi-targeted project, is compiled —
			// and diagnosed — once per target, with identical places where the targets agree (the fast path
			// carries no per-project or TFM context to tell them apart).
			// Record equality is exact here: a place holds plain values, and no frameworks on this path.
			// What the load is asked about: the projects named and the ones diagnosed with them, so that
			// a restore one of those lacks is the remedy named, and not its errors as code to fix.
			(Compilation Compilation, Project? Project)[] diagnosed = [..targets, ..builtOn];
			
			var roslynDiagnostics = DiagnosticPlace.Sorted(aggregated.Distinct());
			var roslynHasErrors   = roslynDiagnostics.Any(d => d.Severity == "error");
			
			// Health again, of the compilations just checked: getting them can wait for a reload, and a
			// reload may promote an unhealthy workspace — past the discard cap, or one that breaks nothing
			// the live one had working. The health read above describes the workspace before it, and its
			// errors would then stop a build they have no say in (#300 review).
			if(roslynHasErrors
			   && TryGetHealth(projectPath) is { } now
			   && targets.FirstOrDefault(target => target.Project is not null).Project is { } first
			   && now.Covering(first.Solution, diagnosed.Select(target => target.Project?.FilePath).OfType<string>()) is { IsHealthy: false } narrowed) {
				
				health             = narrowed;
				unhealthyWorkspace = true;
				
				scope.Record("workspace turned unhealthy while the Roslyn check ran — building instead");
			}
			else if(roslynHasErrors) {
				
				var errors     = Array.FindAll(roslynDiagnostics, place => place.Severity == "error");
				var ofTheCodes = Array.FindAll(errors, place => LoadErrors.IsOne(place.Code));
				var flood      = LoadErrors.IsFlood(errors.Length, ofTheCodes.Length, errors.Select(place => place.File).Distinct().Count());
				
				// A healthy load can still lack packages (#603): restored under another configuration,
				// every project has an assets file and every reference it lists. Asked only of the
				// projects that have errors a missing reference comes out as.
				LoadErrors.Stale[] stale = [];
				
				if(ofTheCodes.Length > 0 && TryResolveFileContext(projectPath, out _, out var trusted, out _)) {
					
					var files = ofTheCodes.Select(place => read(place).File).OfType<string>().ToHashSet(SecurityBoundary.PathComparer);
					
					stale = LoadErrors.StaleRestores(
						diagnosed.Where(target => target.Compilation.SyntaxTrees.Any(tree => files.Contains(tree.FilePath))).Select(target => target.Project),
						trusted, BuildSettingsOf(projectPath));
				}
				
				// Counted where the stale restore and the shape of the errors agree, as
				// roslyn_get_diagnostics counts them; a real build would fail on the same errors.
				var             listed   = roslynDiagnostics;
				ErrorsFromLoad? fromLoad = null;
				
				if(stale.Length > 0 && flood)
					(listed, fromLoad) = LoadErrors.Count(roslynDiagnostics, read,
						LoadErrors.FilesOf(diagnosed, project => stale.Any(one => SecurityBoundary.PathComparer.Equals(one.File, project.FilePath)), andBuiltOn: true));
				
				var reason = fromLoad is not null
					? "The Roslyn check's errors follow from a restore without the packages the project files declare. Builds run with "
						+ "--no-restore, so this one could only fail the same way: call roslyn_restore_packages first, then roslyn_build_project again. "
						+ "The packages are read off the project files' text; where that reading is wrong, forceBuild: true runs the build all the same."
						+ (artifacts is null ? "" : " With artifactsPath the build restores into that folder for itself, so forceBuild: true may well succeed there; the workspace's own restore stays short until roslyn_restore_packages.")
					: "Roslyn reported errors — fix these first, then call roslyn_build_project again."
				;
				
				// The guess from the shape alone names the way out this tool has: a real build.
				var lead = stale.Length > 0 ? LoadErrors.StaleHint(stale, flood)
					: flood ? "High volume of CS0246/CS0103/CS0234/CS0012 across many files. If the project really does build, the workspace "
						+ "may have loaded badly: pass forceBuild: true to run a real build, or call roslyn_reload to load it afresh."
					: null
				;
				
				if(fromLoad is not null)
					lead = LoadErrors.Lead(fromLoad, errors.Length) + lead;
				
				// The cause first: what the named project is built on fails before it does. Only the
				// errors still listed: the ones a restore explains are counted above, and where a restore
				// is short at all, that remedy comes first.
				var ofBuiltOn = Array.FindAll(listed, builtOnErrors.ContainsKey);
				
				if(ofBuiltOn.Length > 0) {
					
					var one   = ofBuiltOn.Length == 1;
					var names = string.Join(", ", ofBuiltOn.Select(place => builtOnErrors[place]).Distinct());
					var note  = (one ? $"1 error is in {names}" : $"{ofBuiltOn.Length} errors are in {names}")
						+ (solutionPath is null ? ", which the project is built on" : ", which the projects checked are built on")
						+ $": fix {(one ? "it" : "those")} first. The other errors may follow from {(one ? "it" : "them")}.";
					
					lead = stale.Length > 0 ? $"{lead} {note}" : lead is null ? note : $"{note} {lead}";
				}
				
				// How the findings grouped, and what they took as flat items (#487).
				scope.Record(DiagnosticPlace.GroupingNote(listed));
				
				var answer = Result(
					succeeded:    false,
					findings:     roslynDiagnostics,
					source:       "roslyn",
					buildSkipped: true,
					skipReason:   reason,
					durationMs:   0,
					exitCode:     null,
					errorDetails: null
				) with {
					Files          = DiagnosticPlace.Group(listed),
					General        = DiagnosticPlace.General(listed),
					ErrorsFromLoad = fromLoad,
					Hint           = lead
				};
				
				return scope.Failed(fromLoad is not null ? "the restore lacks declared packages — build skipped" : reason, await ChangedOnlyAsync(answer, listed));
			}
		}
		
		// Slow path: run actual dotnet build. A solution built with -f fails for every project that
		// does not target that framework (NETSDK1005), so with both given the projects that do are
		// built one after the other; what they reference is built with them (#298). With none found
		// the solution is handed to dotnet as it is, which then says what is wrong.
		string[] buildTargets = solutionPath is not null && targetFramework is not null && !outsideWorkspace
			&& ProjectsTargeting(workspace.PeekSolution(projectPath), targetFramework) is { Length: > 0 } targeting
				? targeting
				: [buildTarget]
		;
		
		if(buildTargets.Length > 1 || buildTargets[0] != buildTarget)
			scope.Record($"{buildTargets.Length} project(s) target {targetFramework}");
		
		// Also for a target the workspace does not hold: roslyn_restore_packages and
		// roslyn_clean_solution run it under the settings of the workspace that serves its path,
		// and a build under others would not find what that restore wrote.
		var settings = BuildSettingsOf(projectPath);
		
		if(!settings.IsNone)
			scope.Record(settings.Describe());
		
		var output   = "";
		var elapsed  = TimeSpan.Zero;
		var exitCode = 0;
		
		// The output of the first build that failed, for the tail shown when no error line parses.
		string? failedOutput = null;
		
		try {
			
			foreach(var target in buildTargets) {
				
				var (text, took, code) = await RunDotnetAsync(BuildArgs(target, targetFramework, settings, artifacts), buildDirectory, scope, cancellationToken);
				
				output  += text;
				elapsed += took;
				
				// Each build is judged on its own output: read from the joined text, one project's
				// "Build succeeded." would pass for another's failure. The first failure is the one
				// reported; the projects after it are still built, as a solution build goes on past
				// a project that fails.
				if(failedOutput is null && !BuildSucceeded(text, code, rootPath, buildDirectory)) {
					
					failedOutput = text;
					exitCode     = code;
				}
				else if(failedOutput is null && exitCode == 0) {
					
					// The code dotnet gave, also for a build the output shows to have succeeded.
					exitCode = code;
				}
			}
		}
		catch(OperationCanceledException) {
			
			// Logged as a cancellation rather than an unhandled exception; the SDK answers the client.
			scope.Failed("cancelled");
			throw;
		}
		catch(InvalidOperationException ex) {
			
			return scope.Failed(ex.Message, Result(
				succeeded:    false,
				findings:     [],
				source:       "msbuild",
				buildSkipped: true,
				skipReason:   ex.Message,
				durationMs:   0,
				exitCode:     null,
				errorDetails: ex.InnerException?.Message
			));
		}
		
		// What the build said, each place with the text of its line and the declaration it is
		// in (#487). Without a boundary to ask, no file is read and the places stay bare.
		SecurityBoundary? boundary = null;
		Solution?         loaded   = null;
		
		if(TryResolveFileContext(projectPath, out _, out var allowed, out _))
			boundary = allowed;
		else
			scope.Record("the workspace's boundary could not be resolved: the build's places are listed without their lines' text");
		
		// The solution only says how a file is parsed (the symbols of its project's #if); a
		// target outside the workspace has none, and its files are parsed without. The
		// snapshot the workspace holds, not a current one: asking for that waits for a reload
		// the build itself may have caused, and no reload changes how a file is parsed here.
		if(boundary is not null && !outsideWorkspace)
			loaded = workspace.PeekSolution(projectPath);
		
		var diagnostics = await LocateAsync(ParseMSBuildDiagnostics(output, rootPath, buildDirectory), boundary, loaded, rootPath, cancellationToken);
		
		scope.Record(DiagnosticPlace.GroupingNote(diagnostics));
		
		var succeeded = failedOutput is null;
		var outputs   = OutputsOf(output, rootPath);
		var inherited = InheritedConfiguration();
		
		// When genuinely failed with no structured errors (locked file, linker, restore),
		// surface the raw output tail so agents don't need to run dotnet build themselves. Asked
		// of the failed build's own output: another project's errors do not explain this one.
		var errorDetails = failedOutput is not null && !ParseMSBuildDiagnostics(failedOutput, rootPath, buildDirectory).Any(d => d.Severity == "error")
			// Without the lines that name an output: one per project built, they would push what
			// explains the failure out of the tail.
			? TailLines(string.Join('\n', failedOutput.Split('\n').Where(line => OutputOn(line) is null)), 30)
			: null
		;
		
		return scope.Outcome("msbuild", await ChangedOnlyAsync(Result(
			succeeded,
			diagnostics,
			source:       "msbuild",
			buildSkipped: false,
			skipReason:   null,
			durationMs:   (int) elapsed.TotalMilliseconds,
			exitCode:     exitCode,
			errorDetails: errorDetails
		) with {
			// Bounded: a solution of hundreds of projects has a line each.
			Outputs     = outputs.Length == 0 ? null : outputs.Length > MaxOutputs ? outputs[..MaxOutputs] : outputs,
			OutputCount = outputs.Length > MaxOutputs ? outputs.Length : null,
			
			// What the session set; else the server's Configuration environment variable, which
			// MSBuild takes for the property and the build is started with; else Debug, said to be
			// the default it is: a project or a solution can name another, which only an
			// evaluation would show.
			Configuration       = settings.Configuration ?? inherited ?? "Debug",
			ConfigurationSource = settings.Configuration is not null ? "the session's setting"
				: inherited is not null ? "the server's Configuration environment variable, which a project or a solution can override"
				: "MSBuild's default; a project or a solution can name another, which roslyn_get_project_info (properties: 'Configuration') shows for a project",
			
			// Say so explicitly: a build that succeeds while roslyn_get_diagnostics reports
			// hundreds of errors is otherwise baffling.
			Hint = failedOutput is not null && settings.SolutionConfigurationHint(failedOutput) is { } noSuchConfiguration
				? noSuchConfiguration
				: unhealthyWorkspace && health!.OnlyNeedsRestore && artifacts is not null
				? $"The Roslyn fast-path was skipped: the workspace {health.Problem}. This build restores into artifactsPath for itself; "
					+ "the workspace is still not restored, and its diagnostics need roslyn_restore_packages."
				: unhealthyWorkspace && health!.OnlyNeedsRestore
				? $"The Roslyn fast-path was skipped: the workspace {health.Problem}. This result comes from a real "
					+ "dotnet build (forceBuild), which runs with --no-restore."
				: unhealthyWorkspace
				? $"The Roslyn fast-path was skipped: the workspace {health!.Problem}, so its diagnostics may be phantom. "
					+ "This result comes from a real dotnet build. If it fails the same way, the project file itself "
					+ "may be broken (see load_warnings from roslyn_get_project_info); if it succeeds, call "
					+ "roslyn_reload to load the workspace afresh."
				: null
		}, diagnostics));
	}
	
	// A place as the filters of LoadErrors read it: its file by full path, as the workspace and git name it.
	static Func<DiagnosticPlace, LoadErrors.Finding> Reader(string rootPath)
		=> place => new(place.Code, place.Severity, FullPathOf(place.File, rootPath), place.Message)
	;
	
	static string? FullPathOf(string? file, string rootPath)
	{
		if(file is null)
			
			return null;
		
		try {
			return Path.GetFullPath(Path.Combine(rootPath, file));
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
			
			// A path that is none names no file anything else knows.
			return file;
		}
	}
	
	static string[] BuildArgs(string csprojPath, string? tfm, BuildSettings settings, string? artifacts)
	{
		// /v:minimal: errors, warnings, the summary line, and one line per project built that
		// names what it wrote ("Foo -> path\Foo.dll"), which the answer lists (#660); quiet left
		// those out. -tl:off: disable terminal logger — it activates even with redirected output
		// in some SDK versions and produces an indented format that breaks the DiagnosticLine regex.
		var args = new List<string> { "build", csprojPath, "/nologo", "/v:minimal", "-tl:off" }
		;
		
		// --no-restore: restore is separate. Not into a folder of the call's own: the intermediate
		// output moves there with the rest, so what was restored is not there, and the build
		// restores into it first.
		if(artifacts is null)
			args.Add("--no-restore");
		else {
			
			args.Add("--artifacts-path");
			args.Add(artifacts);
		}
		
		if(tfm is not null) {
			
			args.Add("-f");
			args.Add(tfm);
		}
		
		// Built as the workspace is loaded (#603).
		args.AddRange(settings.Arguments(settings.Configuration));
		
		return [.. args];
	}
	
	/// <summary>
	///     The target framework of one Roslyn project of a multi-targeted project, which MSBuildWorkspace
	///     names <c>Name(tfm)</c>; <see langword="null"/> for a project without the suffix, which targets
	///     one framework.
	/// </summary>
	internal static string? FrameworkOf(Project project)
	{
		var name = project.Name;
		
		if(!name.EndsWith(')'))
			
			return null;
		
		var open = name.LastIndexOf('(');
		
		// Every TFM starts with "net" (net48, netstandard2.0, net10.0-windows); a project whose own name
		// merely ends in parentheses is not one framework of several.
		return open > 0 && name.AsSpan(open + 1).StartsWith("net", StringComparison.OrdinalIgnoreCase) ? name[(open + 1)..^1] : null;
	}
	
	// The line MSBuild prints for each project it built, at minimal verbosity:
	//   Foo -> E:\repo\src\Foo\bin\Debug\net10.0\Foo.dll
	// Not translated, and the one statement of where the output is that holds for an artifacts
	// layout and a redirected output folder too.
	static readonly Regex OutputLine = new(@"^(?<project>\S.*?) -> (?<path>\S.*)$");
	
	const int MaxOutputs = 30;
	
	/// <summary>
	///     What the build wrote, per project (#660), from its own output: an agent about to run
	///     what it had built looked the folder up by hand, and at the file's time to know that it
	///     was this build's. Only a rooted path counts, so that no other line with an arrow is
	///     taken for one; a multi-targeted project has a line per framework.
	/// </summary>
	static BuildOutput[] OutputsOf(string output, string rootPath)
	{
		var seen      = new HashSet<string>(SecurityBoundary.PathComparer);
		var outputs   = new List<BuildOutput>();
		var spellings = new Lazy<(string Link, string Real)?>(() => LinkAbove(rootPath));
		
		foreach(var line in output.Split('\n')) {
			
			if(OutputOn(line) is not var (project, path) || !seen.Add(path))
				continue;
			
			// Put back under the link the root is reached by, as a diagnostic's file is (#516).
			if(!SecurityBoundary.IsUnderDirectory(path, rootPath) && spellings.Value is var (link, real) && SecurityBoundary.IsUnderDirectory(path, real))
				path = Path.Combine(link, Path.GetRelativePath(real, path));
			
			outputs.Add(new(project, TryMakeRelative(path, rootPath) ?? path));
		}
		
		return [..outputs];
	}

	/// <summary>
	///     The project and the path a line of build output names as written, or null: the one rule
	///     for what an output line is. Only a rooted path counts, and a warning whose message holds
	///     an arrow and a path is none; nor is a line that explains a failure with an arrow in it
	///     (a dependency chain), which the tail of a failed build must keep.
	/// </summary>
	static (string Project, string Path)? OutputOn(string line)
	{
		line = line.Trim();
		
		if(OutputLine.Match(line) is not { Success: true } match || !Path.IsPathRooted(match.Groups["path"].Value)
		   || DiagnosticLine.IsMatch(line) || ProjectLevelDiagnosticLine.IsMatch(line))
			
			return null;
		
		return (match.Groups["project"].Value, match.Groups["path"].Value);
	}

	/// <summary>
	///     Why a folder is no place for a build's output (#660), or null. The default items of a
	///     project take every source file below its directory but the ones in its own bin and obj
	///     and in folders whose name begins with a dot; with an artifacts folder elsewhere below
	///     it, the files the build generates there (assembly attributes, global usings) are
	///     compiled by the project's next ordinary build and load, as duplicates.
	/// </summary>
	static string? MisplacedArtifacts(string folder, string workspaceRoot, IEnumerable<string> projectFiles, Func<string, string?> resolved)
	{
		static bool Dotted(string part) => part.Length > 1 && part[0] == '.' && part != "..";
		
		// As the file system names them: a project's Bin is its bin where case does not count.
		var byName = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		
		// Below the workspace's root only: a workspace that itself lies in a directory of that
		// name is not refused for it.
		if(Path.GetRelativePath(workspaceRoot, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part.Equals(".git", byName)))
			
			return "is inside a .git directory.";
		
		foreach(var file in projectFiles) {
			
			if(Path.GetDirectoryName(file) is not { } written)
				continue;
			
			// The folder has its links resolved, so a project reached through a linked directory
			// is compared by where that leads as well.
			foreach(var directory in new[] { written, resolved(written) }.OfType<string>().Distinct(SecurityBoundary.PathComparer)) {
				
				if(!SecurityBoundary.IsUnderDirectory(Path.Combine(folder, "x"), directory))
					continue;
				
				var parts = Path.GetRelativePath(directory, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				
				if(!parts.Any(Dotted) && !parts[0].Equals("bin", byName) && !parts[0].Equals("obj", byName))
					
					return $"is in the directory of {Path.GetFileName(file)}, whose later builds would compile the source files this build generates there.";
			}
		}
		
		return null;
	}
	
	/// <summary>
	///     Whether one dotnet build succeeded. dotnet build sometimes exits with a non-zero code
	///     despite a clean compilation: MSBuild analyzer diagnostics (MSBL*, NU*) can set the exit
	///     code without emitting a parseable CS error line. The output text is trusted over the exit
	///     code: "Build succeeded." with no structured error is a build that succeeded.
	/// </summary>
	static bool BuildSucceeded(string output, int exitCode, string rootPath, string buildDirectory)
		=> exitCode == 0
			|| (output.Contains("Build succeeded.", StringComparison.OrdinalIgnoreCase)
				&& !ParseMSBuildDiagnostics(output, rootPath, buildDirectory).Any(d => d.Severity == "error"))
	;
	
	/// <summary>
	///     The project files of a solution to build for a framework: those that target it, each
	///     once, without the ones another of them references, since building a project builds what
	///     it references. A multi-targeted project says what it targets in its name
	///     (<see cref="FrameworkOf"/>). A project with one framework does not, and is told by the
	///     framework directory of its output path; one whose output path shows none is kept, and
	///     dotnet decides, as it did for every project before.
	/// </summary>
	static string[] ProjectsTargeting(Solution solution, string targetFramework)
	{
		var targeting = new List<Project>();
		
		foreach(var project in solution.Projects) {
			
			if(project.FilePath is not { } file || targeting.Any(taken => SecurityBoundary.PathComparer.Equals(taken.FilePath, file)))
				continue;
			
			var targets = FrameworkOf(project) is { } framework
				? string.Equals(framework, targetFramework, StringComparison.OrdinalIgnoreCase)
				: FrameworkDirectories(project) is not { Length: > 0 } directories
					|| directories.Contains(targetFramework, StringComparer.OrdinalIgnoreCase)
			;
			
			if(targets)
				targeting.Add(project);
		}
		
		var graph = solution.GetProjectDependencyGraph();
		
		// By id, which is one framework of a project: a reference to another framework of a
		// multi-targeted project does not build the one asked for.
		var referenced = targeting
			.SelectMany(project => graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id))
			.ToHashSet()
		;
		
		return [..targeting.Where(project => !referenced.Contains(project.Id)).Select(project => project.FilePath!)];
	}
	
	/// <summary>
	///     The directories of a project's output path that are named like a target framework
	///     (<c>bin/Debug/net10.0/</c>), looked for below the project's own directory only: a
	///     checkout under <c>C:\net48-legacy\</c> says nothing about the project. Empty when the
	///     output lies elsewhere or shows no framework.
	/// </summary>
	static string[] FrameworkDirectories(Project project)
	{
		if(project.OutputFilePath is not { } outputPath || Path.GetDirectoryName(project.FilePath) is not { } projectDirectory)
			
			return [];
		
		var below = Path.GetRelativePath(projectDirectory, Path.GetDirectoryName(outputPath) ?? outputPath);
		
		if(Path.IsPathRooted(below) || below.StartsWith("..", StringComparison.Ordinal))
			
			return [];
		
		return [..below.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Where(IsFrameworkName)];
	}
	
	/// <summary>
	///     Whether a directory name reads as a target framework: "net" and a digit, or
	///     "netstandard"/"netcoreapp", and not a name that merely starts with net.
	/// </summary>
	static bool IsFrameworkName(string part)
		=> part.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)
			|| part.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase)
			|| (part.Length > 3 && part.StartsWith("net", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(part[3]))
	;
	
	async Task<(string output, TimeSpan elapsed, int exitCode)> RunDotnetAsync(string[] args, string workingDirectory, ToolScope scope, CancellationToken cancellationToken)
		=> await DotnetRunner.RunAsync(args, workingDirectory, scope.Record, cancellationToken);
	
	// The Configuration variable of the server's environment, which a build it starts inherits.
	// By name without regard to case: MSBuild takes an environment variable for a property that
	// way, and where the environment tells names apart by case, CONFIGURATION sets it as well.
	static string? InheritedConfiguration()
	{
		foreach(System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
			if(variable.Key is string name && name.Equals("Configuration", StringComparison.OrdinalIgnoreCase) && variable.Value is string { Length: > 0 } value)
				
				return value;
		
		return null;
	}
	
	// The errors and warnings of one compilation as places, each with the text of its line and
	// the declaration it is in; the caller sorts them, once for all targets. With anywhere, those
	// of every source file: a project the named one is built on may lie beside the workspace root,
	// and its errors are the cause wherever its files are.
	private static IEnumerable<DiagnosticPlace> GetRoslynDiagnostics(Compilation compilation, string rootPath, bool anywhere, CancellationToken cancellationToken)
		=> compilation.GetDiagnostics(cancellationToken)
			.Where(d => anywhere ? d.Location.Kind is LocationKind.None or LocationKind.SourceFile : IsUnderRoot(d, rootPath))
			.Where(d => d.Severity >= DiagnosticSeverity.Warning)
			.Where(d => !IgnoredDiagnostics.Contains(d.Id))
			.Select(d => DiagnosticPlace.Of(d, null, TryMakeRelative(d.Location.GetLineSpan().Path, rootPath), cancellationToken))
	;
	
	/// <summary>
	///     The answer for a build, or for the check that stood in for one, with its findings counted
	///     and listed as <c>roslyn_get_diagnostics</c> lists them (#487).
	/// </summary>
	static BuildResult Result(bool succeeded, DiagnosticPlace[] findings, string source, bool buildSkipped, string? skipReason, long durationMs, int? exitCode, string? errorDetails)
		=> new(
			succeeded,
			findings.Count(finding => finding.Severity == "error"),
			findings.Count(finding => finding.Severity == "warning"),
			DiagnosticPlace.Group(findings),
			DiagnosticPlace.General(findings),
			source,
			buildSkipped,
			skipReason,
			durationMs,
			exitCode,
			errorDetails)
	;
	
	/// <summary>
	///     The diagnostics a build printed, as places. MSBuild names a file, a line and a column;
	///     for a C# file the place gets the text of the line and the declaration it is in. They
	///     are read from the file on disk and not from the workspace: the disk is what the build
	///     compiled, a generated file under obj is no stranger to it, and a file written a moment
	///     before the build is not a document yet. Only a file the workspace's boundary allows is
	///     read; any other keeps its line and column alone. A diagnostic with no line is about
	///     the project and not about a place in a file: it has no file, and the file MSBuild
	///     named, the project's, is its <c>project</c>.
	/// </summary>
	static async Task<DiagnosticPlace[]> LocateAsync(DiagnosticItem[] items, SecurityBoundary? boundary, Solution? solution, string rootPath, CancellationToken cancellationToken)
	{
		var places = new List<DiagnosticPlace>(items.Length);
		
		// Each file once, however many diagnostics name it; null for one that is not read. By
		// the name as the build wrote it, exactly: two names that differ in case are two files
		// where the directory says so, and one file read twice is all a stricter key costs.
		var sources = new Dictionary<string, (SourceText Text, SyntaxNode Root)?>(StringComparer.Ordinal);
		
		foreach(var item in items) {
			
			var rank       = item.Severity == "error" ? (int) DiagnosticSeverity.Error : (int) DiagnosticSeverity.Warning;
			var frameworks = item.TargetFrameworks is { Length: > 0 } named ? string.Join(',', named) : null;
			
			if(item.Line <= 0 || item.File is null) {
				
				places.Add(new(item.Code, item.Severity, rank, item.Message, null, item.File, 0, 0, null, null) { Frameworks = frameworks });
				continue;
			}
			
			string?               text        = null;
			EnclosingDeclaration? declaration = null;
			
			if(!sources.TryGetValue(item.File, out var known))
				sources[item.File] = known = await ReadSourceAsync(item.File, rootPath, boundary, solution, cancellationToken);
			
			// A line past the end: the file changed since the build read it.
			if(known is var (source, root) && item.Line <= source.Lines.Count) {
				
				var line   = source.Lines[item.Line - 1];
				var column = Math.Clamp(item.Column - 1, 0, line.Span.Length);
				
				text        = SearchFilesTool.Excerpt(source.ToString(line.Span), column);
				declaration = EnclosingDeclaration.At(root, source, line.Start + column).Declaration;
			}
			
			places.Add(new(item.Code, item.Severity, rank, item.Message, item.File, null, item.Line, item.Column, text, declaration) { Frameworks = frameworks });
		}
		
		return DiagnosticPlace.Sorted(places);
	}
	
	// A C# file a build diagnostic names, parsed for its declarations; null when it is not
	// C#, lies where the workspace may not read, or cannot be read. The path comes from the
	// build's output, so the boundary is asked as for a path a caller gave, and a path that is
	// none is a file not read, never a build's answer lost.
	// Parsed as its project parses it, where the workspace has the file as a document: with
	// no symbols defined, a member inside '#if DEBUG' or '#if NET10_0' is text the parser skips,
	// and an error in it was listed under the type. A file of several target frameworks is
	// parsed as the first of them does.
	static async Task<(SourceText Text, SyntaxNode Root)?> ReadSourceAsync(string file, string rootPath, SecurityBoundary? boundary, Solution? solution, CancellationToken cancellationToken)
	{
		if(boundary is null || !IsCSharpSourcePath(file))
			
			return null;
		
		try {
			
			var fullPath = Path.GetFullPath(Path.Combine(rootPath, file));
			
			if(!boundary.IsPathAllowed(fullPath))
				
				return null;
			
			var options = solution?.GetDocumentIdsWithFilePath(fullPath) is [var id, ..]
				? solution.GetDocument(id)?.Project.ParseOptions as CSharpParseOptions
				: null;
			
			var text = SourceText.From(await FileReader.ReadAllTextAsync(fullPath, FileReader.DocumentLimit));
			
			return (text, await CSharpSyntaxTree.ParseText(text, options, cancellationToken: cancellationToken).GetRootAsync(cancellationToken));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
			
			return null;
		}
	}
	
	/// <summary>
	///     Where the path of the workspace root and its real path part ways (#516): the directory
	///     on the way to the root that is a link, as the root spells it, and the directory it
	///     leads to. Null for a root reached through no link. For a root /var/folders/x on macOS
	///     that is (/var, /private/var), and a real path under the second is the same file under
	///     the first.
	///     <para>
	///         Found from the end: the root and its real path, then their parents for as long as
	///         the two end in one name and the shorter path still leads to the shorter real one.
	///         The second half matters: /data/cur leading to /data/v2/cur ends in one name, and
	///         one step further up /data does not lead to /data/v2.
	///     </para>
	/// </summary>
	static (string Link, string Real)? LinkAbove(string rootPath)
	{
		var link = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
		
		if(FileIdentity.FinalPath(link) is not { } real || SecurityBoundary.PathComparer.Equals(link, real = Path.TrimEndingDirectorySeparator(real)))
			
			return null;
		
		while(Path.GetFileName(link) is { Length: > 0 } name && name == Path.GetFileName(real)
		      && Path.GetDirectoryName(link) is { } linkParent && Path.GetDirectoryName(real) is { } realParent
		      && FileIdentity.FinalPath(linkParent) is { } leadsTo
		      && SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(leadsTo), Path.TrimEndingDirectorySeparator(realParent))
		      && !SecurityBoundary.PathComparer.Equals(linkParent, realParent))
			(link, real) = (linkParent, realParent);
		
		return (link, real);
	}
	
	private static DiagnosticItem[] ParseMSBuildDiagnostics(string output, string rootPath, string buildDirectory)
	{
		var results = new List<(DiagnosticItem Item, string? Context)>();
		
		// MSBuild names a file by the path the build reached it by, which is the real one where
		// the workspace root is reached through a link: on macOS the temporary directory
		// /var/folders is a link to /private/var/folders, and a build started in a linked
		// directory on Linux prints the directory it leads to (#516). Such a path is under the
		// link's real path and not under the root, and came out as '../../../private/var/…':
		// no file any other tool names, and none the workspace reads as its own. It is put
		// back under the link first: a file of the root, and one of a project beside it that
		// the same link leads to. Asked for once, and only when a path needs it.
		var spellings = new Lazy<(string Link, string Real)?>(() => LinkAbove(rootPath));
		
		string? Relative(string file)
		{
			try {
				
				// A relative path is relative to where the build ran, which is below the root of a
				// set that paths are reported from (#626).
				if(!Path.IsPathRooted(file) && !ReferenceEquals(buildDirectory, rootPath))
					file = Path.GetFullPath(Path.Combine(buildDirectory, file));
				
				if(Path.IsPathRooted(file) && !SecurityBoundary.IsUnderDirectory(file, rootPath)
				   && spellings.Value is var (link, real) && SecurityBoundary.IsUnderDirectory(file, real))
					file = Path.Combine(link, Path.GetRelativePath(real, file));
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException) {
				// A path that is none is named as the build printed it.
			}
			
			return TryMakeRelative(file, rootPath);
		}
		
		foreach(var raw in output.Split('\n')) {
			
			var line = raw.Trim();
			
			if(line.Length == 0)
				continue;
			
			var m = DiagnosticLine.Match(line);
			
			if(m.Success) {
				
				var code = m.Groups["code"].Value;
				
				if(IgnoredDiagnostics.Contains(code))
					continue;
				
				var context = m.Groups["context"].Success ? m.Groups["context"].Value : null;
				
				results.Add((new DiagnosticItem(
					Code:     code,
					Severity: m.Groups["severity"].Value.ToLowerInvariant(),
					File:     Relative(m.Groups["file"].Value.Trim()),
					Line:     int.Parse(m.Groups["line"].Value),
					Column:   int.Parse(m.Groups["col"].Value),
					Message:  m.Groups["message"].Value.Trim()
				), context));
				
				continue;
			}
			
			// Project-level diagnostics have no source location (NU*, MSB*, etc.).
			// Try the looser pattern so these appear as structured findings, under general (or
			// under files[] when MSBuild named a source file), rather than only in the raw output
			// tail of error_details, which is set when a failed build parsed no error at all.
			m = ProjectLevelDiagnosticLine.Match(line)
			;
			
			if(!m.Success)
				continue;
			
			var projCode = m.Groups["code"].Value;
			
			if(IgnoredDiagnostics.Contains(projCode))
				continue;
			
			var projContext = m.Groups["context"].Success ? m.Groups["context"].Value : null;
			
			results.Add((new DiagnosticItem(
				Code:     projCode,
				Severity: m.Groups["severity"].Value.ToLowerInvariant(),
				File:     Relative(m.Groups["file"].Value.Trim()),
				Line:     0,
				Column:   0,
				Message:  m.Groups["message"].Value.Trim()
			), projContext));
		}
		
		CollapseLockedCopies(results);
		
		// Multi-target builds emit each diagnostic once per TFM — group by identity and
		// aggregate target framework names from the MSBuild bracket suffix. Sort TFMs for
		// deterministic output across MSBuild evaluation orders.
		
		return [..
			results
				.GroupBy(r => (r.Item.Severity, r.Item.Code, r.Item.File, r.Item.Line, r.Item.Column, r.Item.Message))
				.Select(g => {
					
					var tfms = g
						.Select(r => ExtractTargetFramework(r.Context))
						.OfType<string>()
						.Distinct(StringComparer.OrdinalIgnoreCase)
						.Order(StringComparer.OrdinalIgnoreCase)
						.ToArray()
						;
					
					return g.First().Item with { TargetFrameworks = tfms.Length > 0 ? tfms : null };
				})
				.OrderByDescending(d => d.Severity == "error")
				.ThenBy(d => d.File)
				.ThenBy(d => d.Line)
				.ThenBy(d => d.Column)
				.ThenBy(d => d.Code)
				.ThenBy(d => d.Message)
		];
	}
	
	// What MSBuild says about a file it could not copy: a warning for each retry, then two errors.
	static readonly HashSet<string> CopyCodes = ["MSB3026", "MSB3027", "MSB3021"];
	
	// The file copied to: the second quoted text of the message, in whatever language it is.
	static readonly Regex CopyTarget = new("\"[^\"]*\"[^\"]*\"(?<to>[^\"]*)\"");
	
	// One finding per file that could not be copied (#647). An output file held by a running
	// process came out as ten retry warnings and two errors for each file, 72 findings and about
	// 60 KB for one fact. Kept is the one that says most: the error that ends the retries, which
	// names the process that holds the file, else the other error, else a retry, which is then a
	// copy that succeeded in the end.
	static void CollapseLockedCopies(List<(DiagnosticItem Item, string? Context)> results)
	{
		static int Rank(string code) => code switch { "MSB3027" => 0, "MSB3021" => 1, _ => 2 };
		
		var kept = new Dictionary<(string? File, string To), (DiagnosticItem Item, string? Context)>();
		var rest = new List<(DiagnosticItem Item, string? Context)>(results.Count);
		
		foreach(var result in results) {
			
			if(!CopyCodes.Contains(result.Item.Code) || CopyTarget.Match(result.Item.Message) is not { Success: true } match) {
				
				rest.Add(result);
				continue;
			}
			
			var key = (result.Item.File, match.Groups["to"].Value);
			
			if(!kept.TryGetValue(key, out var held) || Rank(result.Item.Code) < Rank(held.Item.Code))
				kept[key] = result;
		}
		
		if(kept.Count == 0)
			
			return;
		
		results.Clear();
		results.AddRange(rest);
		results.AddRange(kept.Values);
	}
	
	// Extracts the TargetFramework value from an MSBuild bracket suffix context string.
	// Context format: "path/to/proj.csproj::TargetFramework=net10.0"
	// Returns null when the context is absent or carries no TargetFramework entry.
	private static string? ExtractTargetFramework(string? context)
	{
		if(context is null)
			
			return null;
		
		var idx = context.IndexOf("TargetFramework=", StringComparison.OrdinalIgnoreCase);
		
		if(idx < 0)
			
			return null;
		
		var value = context[(idx + "TargetFramework=".Length)..].Trim();
		
		// Context may include the surrounding brackets (e.g. " [proj::TargetFramework=net10.0]"),
		// so strip everything from the first terminator character onwards.
		var end = value.IndexOfAny([']', ':', ';', ' '])
		;
		
		return end >= 0 ? value[..end] : value;
	}
	
	
	private static string TailLines(string output, int count)
	{
		ReadOnlySpan<char> span  = output.AsSpan().Trim();
		var                lines = new List<Range>(count + 4);
		var                start = 0;
		
		for(var i = 0; i <= span.Length; i++) {
			
			if(i == span.Length || span[i] == '\n') {
				
				lines.Add(new Range(start, i));
				start = i + 1;
			}
		}
		
		var tail = lines.Count <= count
			? span
			: span[lines[^count].Start..]
		;
		
		return tail.Trim().ToString();
	}

}
