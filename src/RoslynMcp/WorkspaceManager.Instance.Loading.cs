using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using System.Collections.Concurrent;
using RoslynMcp.Tools;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	sealed partial class WorkspaceInstance
	{
		// ── Workspace loading ────────────────────────────────────────────────
		
		
		/// <summary>
		///     When workspace mode is Auto, peeks at the project to detect SDK vs Framework style,
		///     then calls EnsureReady with the detected mode. Logs the result.
		/// </summary>
		static void AutoDetectAndBootstrap(string path, FileLogger logger)
		{
			// Start from the user's explicit choice (CLI arg or env var), falling back to a
			// committed project-local config file; auto-detect only if neither specifies a mode.
			var mode = ProjectConfig.EffectiveWorkspaceMode(path, logger);
			
			if(mode != ServerArgs.Current.WorkspaceMode)
				logger.LogInfo("Workspace", $"mode={mode} (from {ProjectConfig.FileName})");
			
			// Same precedence for the Visual Studio version pin. It steers the .NET Framework
			// BuildHost in every mode but adhoc — see MSBuildBootstrap.EnsureReady.
			var vsVersion = ProjectConfig.EffectiveVsVersion(path, logger);
			
			if(vsVersion is not null && !ServerArgs.Current.VsVersionSpecified)
				logger.LogInfo("Workspace", $"vsVersion={vsVersion} (from {ProjectConfig.FileName})");
			
			if(mode == WorkspaceMode.Auto) {
				
				// A solution is judged by the projects it references — the first .csproj the file
				// system happens to enumerate may be a stale copy that is not even in the solution.
				var (detected, detail) = MSBuildBootstrap.DetectLoadStyle(path);
				
				logger.LogInfo("Workspace", $"auto-detected {detected}: {detail}");
				
				mode = detected;
			}
			
			WarnIfLargeSolution(path, mode, logger);
			
			var bootstrapFailure = MSBuildBootstrap.EnsureReady(mode, vsVersion);
			
			if(bootstrapFailure is not null)
				throw new WorkspaceUnavailableException($"MSBuild initialization failed: {bootstrapFailure}",
					"Not transient: the same call gives the same answer until what the message names has changed. Where it still does after that, restart the server from the client: MSBuild is set up once per server process.");
			
			logger.LogInfo("MSBuild", MSBuildBootstrap.DiscoveryMethod);
		}
		
		
		
		const int LargeSolutionThreshold = 30;
		
		/// <summary>
		///     Counts the projects a load is about to open — the ones a solution lists, or a bounded
		///     scan of a directory — and logs a warning before a potentially long MSBuild load when
		///     the count is over the threshold.
		/// </summary>
		static void WarnIfLargeSolution(string path, WorkspaceMode mode, FileLogger logger)
		{
			if(mode == WorkspaceMode.Adhoc)
				
				return;
			
			// A lone .csproj is one project by definition; counting its neighbours says nothing
			// about the load.
			if(path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
				
				return;
			
			var isSolution = path.EndsWith(".sln",  StringComparison.OrdinalIgnoreCase)
			              || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
			
			// Never an unbounded recursive enumeration: this runs on the first tool call, and a
			// walk through node_modules or .git on a network share takes longer than an MCP
			// client waits (#309). The solution's own project list is exact; the directory scan is
			// pruned and capped (just above the threshold), so its count is a lower bound.
			int count;
			
			// Advisory only: a warning that cannot be computed must never fail the load. Both
			// helpers swallow the I/O failures they expect; this covers whatever they do not.
			try {
				
				count = isSolution             ? MSBuildBootstrap.ReadSolutionProjects(path).Length
				      : Directory.Exists(path) ? MSBuildBootstrap.FindCsprojCandidates(path).Length
				      : 0;
			}
			catch(Exception) {
				return;
			}
			
			if(count > LargeSolutionThreshold)
				logger.LogInfo("Workspace",
					$"Large solution detected: {(isSolution ? "" : "at least ")}{count} projects. " +
					$"MSBuild loading may take several minutes. " +
					$"For a faster load, use --workspace adhoc or set ROSLYNMCP_WORKSPACE=adhoc.");
		}
		
		
		/// <summary>
		///     Cancellation source bounding a single MSBuild workspace load. Fires after
		///     <see cref="ServerArgs.LoadTimeoutSeconds"/>; never fires when the timeout is disabled.
		/// </summary>
		static CancellationTokenSource CreateLoadTimeoutCts()
		{
			var cts     = new CancellationTokenSource();
			var seconds = ServerArgs.Current.LoadTimeoutSeconds;
			
			if(seconds > 0)
				cts.CancelAfter(TimeSpan.FromSeconds(seconds));
			
			return cts;
		}
		
		static WorkspaceLoadTimeoutException LoadTimeout(string path) =>
			new(
				$"Loading '{path}' timed out after {ServerArgs.Current.LoadTimeoutSeconds}s. " +
				"The workspace may be too large or MSBuild may be stuck. Try loading a single .csproj " +
				"instead of the full solution, or raise ROSLYNMCP_LOAD_TIMEOUT_SECONDS.");
		
		/// <summary>
		///     Projects whose design-time build produced zero metadata references. A successfully
		///     built project always references at least the core library, so an empty set means the
		///     build silently dropped them and symbol queries over that project would return
		///     wrong-but-plausible results. The BuildHost-contention cause and the retry-on-fresh-
		///     workspace mitigation are undocumented MSBuild behavior, documented empirically by
		///     MarcelRoozekrans/roslyn-codelens-mcp (no code reused).
		/// </summary>
		static ProjectKey[] ProjectsWithoutReferences(Solution solution) =>
			[..solution.Projects
				.Where(p => p.MetadataReferences.Count == 0)
				.Select(ProjectKey.Of)
				.Distinct()];

		static ProjectKey[] ProjectsWithoutReferences(Workspace ws) => ProjectsWithoutReferences(ws.CurrentSolution);
		
		/// <summary>
		///     The projects of <paramref name="solution"/> that were never restored: no <c>project.assets.json</c>
		///     where their build would read it, and something only a restore provides. The design-time build runs
		///     in Roslyn's BuildHost on the MSBuild of whatever SDK the project's directory resolves, and a newer
		///     SDK's resolves no references at all for a project with no assets file — no failure reported
		///     (11.0.100-rc.3 does). A reload repeats that; a restore fixes it (#399).
		///     <para>
		///         10.0.302 resolves the framework's references without an assets file, and none of a package's
		///         (#549): eight projects of one solution loaded so, the comparison of #456 had no assets file to
		///         compare them with, and the first sign was 171 errors for the packages' types. So a project with
		///         references counts too when it declares a package (<see cref="DeclaresPackages"/>). One that
		///         references the framework alone is not: it loads as it builds, restored or not.
		///     </para>
		/// </summary>
		static ProjectKey[] ProjectsNotRestored(Solution solution, string rootPath)
		{
			SecurityBoundary? boundary = null;
			var               declares = new Dictionary<string, bool>(SecurityBoundary.PathComparer);
			
			// Per project file, since every target framework of a project is a project here.
			bool Declares(string path)
			{
				if(!declares.TryGetValue(path, out var found))
					declares[path] = found = DeclaresPackages(path, boundary ??= Trusting());
				
				return found;
			}
			
			// The boundary this solution will have (#541): its own does not exist while a load is
			// still being judged, and with the root alone a project outside it was never read,
			// so one that declares a package and was never restored went unreported. With the
			// files it will trust as well (#568): a package such a project gets only from a
			// Directory.Build.props or Directory.Packages.props of its own repository is declared
			// above its directory.
			SecurityBoundary Trusting()
			{
				var trusting = new SecurityBoundary(rootPath);
				
				trusting.TrustProjects(solution.Projects.Select(project => project.FilePath).OfType<string>(), FilesUsedBy(solution), NotOwn(solution));
				
				return trusting;
			}
			
			return [..solution.Projects
				.Where(p => !HasAssetsFile(p) && (p.MetadataReferences.Count == 0 || p.FilePath is { } path && Declares(path)))
				.Select(ProjectKey.Of)
				.Distinct()];
		}
		
		/// <summary>
		///     Whether <paramref name="projectFile"/> declares a package: a <c>PackageReference</c> or
		///     <c>GlobalPackageReference</c> element in the project file, the nearest <c>Directory.Build.props</c>,
		///     <c>Directory.Build.targets</c> and <c>Directory.Packages.props</c> above it, or what those import by a
		///     literal path, inside <paramref name="boundary"/> (<see cref="Tools.ProjectEvaluation.AuthoredFiles"/>,
		///     the files <c>roslyn_get_project_info</c> reads a property's origins from). Read off the text, so no
		///     MSBuild runs at load: a condition is not evaluated, and a package the SDK adds by itself is not
		///     seen. The first errs towards "not restored", whose remedy is a restore and costs nothing else.
		///     Runs inside a load, so a file system that refuses to answer is taken as no package declared:
		///     the project is then judged by its references, as before.
		///     <para>
		///         A legacy (non-SDK) project counts by its own file only. A shared <c>Directory.Build.props</c>
		///         often adds packages under <c>'$(UsingMicrosoftNETSdk)' == 'true'</c>, which a text reading cannot
		///         see, and a <c>packages.config</c> project that imports it never gets an assets file: it would be
		///         "not restored" for good, under a hint no restore can satisfy. A legacy project with a
		///         <c>PackageReference</c> of its own does get one, so that case is still seen.
		///     </para>
		/// </summary>
		static bool DeclaresPackages(string projectFile, SecurityBoundary boundary)
		{
			try {
				IEnumerable<System.Xml.Linq.XDocument> documents = MSBuildBootstrap.DetectProjectStyle(projectFile) == WorkspaceMode.Vs
					? boundary.IsPathAllowed(projectFile) ? [FileReader.LoadXml(projectFile)] : []
					: Tools.ProjectEvaluation.AuthoredFiles(projectFile, boundary).Select(file => file.Document)
				;
				
				return documents.Any(document => document.Descendants().Any(element => element.Name.LocalName is "PackageReference" or "GlobalPackageReference"));
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException) {
				return false;
			}
		}
		
		/// <summary>
		///     Whether a restore left an assets file for <paramref name="project"/>. The file sits in the
		///     project's MSBuild extensions directory, which is obj\ unless a build sets it elsewhere — under
		///     the artifacts layout, <c>artifacts\obj\&lt;project&gt;\</c>. Roslyn does not report the directory,
		///     so it is looked for in obj\ and in every directory above the intermediate assembly up to the
		///     project's own: <c>obj\Debug\net10.0\Foo.dll</c> and <c>artifacts\obj\Foo\debug\Foo.dll</c> both
		///     lead to it. "Not restored" is only an answer where it was looked for: with no intermediate assembly
		///     reported, a project counts as not restored only when its default obj\ exists — a design-time build
		///     wrote there, so that is where the assets file belongs — and holds none. An obj\ moved elsewhere
		///     (<c>BaseIntermediateOutputPath</c>) is then given the benefit of the doubt (#399 review), as is a
		///     project with no file path, or one whose files cannot be checked.
		/// </summary>
		static bool HasAssetsFile(Project project) => FindAssetsFile(project) is not (null, true);
		
		/// <summary>
		///     <see cref="ReferenceCheck.DeclaredNotRestored"/> for the configuration a workspace is loaded in:
		///     its <see cref="Settings"/>' own, or Debug, a project's default, where the session set none.
		/// </summary>
		internal static string[] DeclaredNotRestored(Project project, SecurityBoundary boundary, string configuration)
			=> ReferenceCheck.DeclaredNotRestored(project, boundary, configuration);
		
		/// <summary>
		///     The assets file of <paramref name="project"/>, and whether the places it belongs in could be
		///     looked at: no path with <c>Looked</c> set is a project that was not restored, no path without
		///     it one nothing can be said about. The search is the one <see cref="HasAssetsFile"/> describes.
		/// </summary>
		static (string? Path, bool Looked) FindAssetsFile(Project project)
		{
			if(Path.GetDirectoryName(project.FilePath) is not { Length: > 0 } projectDirectory)
				
				return (null, false);
			
			try {
				
				var defaultObj = Path.Combine(projectDirectory, "obj");
				var inDefault  = Path.Combine(defaultObj, "project.assets.json");
				
				if(File.Exists(inDefault))
					
					return (inDefault, true);
				
				if(Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath) is not { } directory)
					
					return (null, Directory.Exists(defaultObj));
				
				// At most a few levels: configuration, target framework, runtime identifier, project name.
				for(var level = 0; directory is not null && level < 5; level++, directory = Path.GetDirectoryName(directory)) {
					
					var candidate = Path.Combine(directory, "project.assets.json");
					
					if(File.Exists(candidate))
						
						return (candidate, true);
					
					if(SecurityBoundary.PathComparer.Equals(directory, projectDirectory))
						break;
				}
				
				return (null, true);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException) {
				return (null, false);
			}
		}
		
		/// <summary>
		///     What a load found wrong beyond its references, taken once, straight after it, and kept with the
		///     workspace it describes: the projects a <c>WorkspaceFailed</c> failure names, and those that were
		///     never restored. Taken at load, not read from disk when asked: between a restore and the reload it
		///     flags, the disk already has the assets file the load did not, and every decision about one reload
		///     must see the same answer (#399 review). <c>Partial</c>: the projects that resolved only part of
		///     their package references (#456, <see cref="ReferenceCheck"/>), taken at load for the same reason.
		///     <c>Imports</c>: the imports of a file that is not there (#707), which are no part of what the
		///     retries and the weighing of a reload go by (<see cref="UnhealthyProjects"/>): they are the disk's
		///     own state, the same at every load.
		/// </summary>
		readonly record struct LoadFindings(ProjectKey[] Failed, ProjectKey[] NotRestored, PartialReferences[] Partial, MissingImport[] Imports);
		
		/// <summary>
		///     The imports of the projects of <paramref name="solution"/> that name a file which is not there
		///     (<see cref="Tools.ProjectEvaluation.MissingImports"/>), each project file read once and its
		///     finding entered for every target framework of it. <paramref name="files"/> counts the project
		///     files. A file that cannot be read has no finding: the load says what is wrong with it.
		/// </summary>
		MissingImport[] MissingImportsOf(Solution solution, out int files)
		{
			var globals = Settings.GlobalProperties();
			var found   = new List<MissingImport>();
			
			files = 0;
			
			foreach(var projects in solution.Projects.Where(project => project.FilePath is not null).GroupBy(project => project.FilePath!, SecurityBoundary.PathComparer)) {
				
				files++;
				
				try {
					
					foreach(var place in Tools.ProjectEvaluation.MissingImports(projects.Key, globals, directoryFiles: !Settings.ChangesImports))
						foreach(var project in projects)
							found.Add(new(ProjectKey.Of(project), place.File, place.Line, place.Import, place.Path));
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
					
					// Never a failed load for a check of it.
					logger.LogInfo("Load", $"Imports of {Path.GetFileName(projects.Key)} not read: {ex.GetType().Name}: {ex.Message}");
				}
			}
			
			return [..found];
		}
		
		/// <summary>The <see cref="LoadFindings"/> of the load that just produced <paramref name="ws"/> — see <see cref="LoadFailedProjects"/>.</summary>
		LoadFindings FindingsOf(Workspace ws)
		{
			var sw      = System.Diagnostics.Stopwatch.StartNew();
			var partial = ReferenceCheck.Find(ws.CurrentSolution, out var compared, out var assetsFiles, out var foreign);
			
			var notRestored = ProjectsNotRestored(ws.CurrentSolution, rootPath);
			
			// Nothing to say for a workspace with neither a restored project nor one that needs a restore: a
			// project with only the framework's references loads the same restored or not, and the line would
			// only repeat itself. The projects without an assets file are counted, since a comparison over
			// eight of sixteen projects reads as one over the solution otherwise (#549).
			if(compared > 0 || foreign > 0 || notRestored.Length > 0) {
				
				var withoutAssets = ws.CurrentSolution.Projects.Where(p => !HasAssetsFile(p)).Select(p => p.FilePath).Distinct(SecurityBoundary.PathComparer).Count();
				var leftOut       = foreign > 0 ? $"; {foreign} project(s) not compared, their assets file names another project file" : "";
				
				if(withoutAssets > 0)
					leftOut += $"; {withoutAssets} project(s) not compared, no assets file";
				
				logger.LogInfo("Load", $"Package references of {compared} project(s) compared with {assetsFiles} assets file(s) in {sw.ElapsedMilliseconds} ms: {(partial.Length == 0 ? "none missing" : PartialReferences.Describe(partial))}{leftOut}");
			}
			
			var importsSw = System.Diagnostics.Stopwatch.StartNew();
			var imports   = MissingImportsOf(ws.CurrentSolution, out var projectFiles);
			
			logger.LogInfo("Load", $"Imports of {projectFiles} project file(s) read in {importsSw.ElapsedMilliseconds} ms: {(imports.Length == 0 ? "none missing" : MissingImport.Describe(imports))}");
			
			return new(LoadFailedProjects(ws), notRestored, partial, imports);
		}
		
		/// <summary>
		///     The unhealthy projects of <paramref name="ws"/> that a reload might heal — all of them but those
		///     never restored, and those short of files the package cache lost: only a restore heals either.
		///     A project of the latter kind whose project file also failed is still one: that failure a reload
		///     can heal. What the retries and the healing retries decide on.
		/// </summary>
		static ProjectKey[] RetryableUnhealthy(Workspace ws, LoadFindings findings) =>
			[..UnhealthyProjects(ws, findings)
				.Except(findings.NotRestored)
				.Except(findings.Partial.Where(partial => partial.PackagesGone).Select(partial => partial.Project).Except(findings.Failed))];
		
		/// <summary>
		///     Projects of <paramref name="solution"/> that one of the load's <c>WorkspaceFailed</c> failures is
		///     about (#300). Such a project can keep its references while its compilation options fall back to
		///     defaults — a design-time build that could not write a file under obj\ loaded <c>Nullable</c> off
		///     in a project that enables it. Roslyn reports these failures as text only, with no project id and
		///     in the user's language, so a project file's full path in the message is what identifies the
		///     project. A message can quote other projects too — a reference that cannot be resolved, an
		///     import — so only the project whose path comes first is blamed: the one MSBuild was processing
		///     (<c>Msbuild failed when processing the file '…' with message: …</c>). Every project of that file
		///     is, one per target framework, unless its options show that the compiler step ran
		///     (<see cref="HasCompilerCommandLine"/>): those options are the project's own whatever the message
		///     said, which is then as a rule a warning that Roslyn words as a failure (#547).
		///     <para>
		///         Text search cannot ask the file system how it compares names, so a match is found ignoring case
		///         where the platform usually does (<see cref="SecurityBoundary.PathInTextComparison"/>) and then
		///         confirmed with <see cref="SecurityBoundary.PathComparer"/>: in a case-sensitive directory,
		///         <c>foo.csproj</c> in a message is not <c>Foo.csproj</c> beside it (#300 review).
		///     </para>
		/// </summary>
		static ProjectKey[] ProjectsWithLoadFailures(Solution solution, string[] failures)
		{
			if(failures.Length == 0)
				
				return [];
			
			var comparison = SecurityBoundary.PathInTextComparison;
			var blamed     = new HashSet<ProjectKey>();
			
			foreach(var failure in failures) {
				
				Project[] subject = [];
				var       at      = int.MaxValue;
				
				foreach(var project in solution.Projects) {
					
					if(project.FilePath is not { } path)
						continue;
					
					var index = failure.IndexOf(path, comparison);
					
					while(index >= 0 && !IsWholePath(failure, index, path))
						index = failure.IndexOf(path, index + 1, comparison);
					
					if(index < 0 || index > at)
						continue;
					
					// The same file at the same place: another target framework of the project found first.
					subject = index == at ? [..subject, project] : [project];
					at      = index;
				}
				
				foreach(var project in subject)
					if(!HasCompilerCommandLine(project))
						blamed.Add(ProjectKey.Of(project));
			}
			
			return [..blamed];
		}
		
		/// <summary>
		///     Whether the options of <paramref name="project"/> came from the compiler's own command line, so that
		///     a failure naming its file did not leave them at defaults (#547). Roslyn reports every error <b>and
		///     warning</b> of the design-time build as a <c>WorkspaceFailed</c> failure, in the same words and with
		///     neither severity nor code: a NuGet warning such as NU1608 or NU1510, which the SDK raises again from
		///     the assets file at every build, read as a failure and cost every load a second one. What #300 is
		///     about is a build that stopped before the compiler step: Roslyn then rebuilds a command line from the
		///     project's properties (<c>CSharpCommandLineArgumentReader</c>), which passes neither <c>/nullable</c>
		///     nor <c>/deterministic</c>. A build that only warned runs the compiler step, and its options are the
		///     project's own whatever the message says.
		///     <para>
		///         So either option set is proof: <c>Deterministic</c>, which the SDK turns on by default, or a
		///         nullable context. A project with neither (deterministic builds off, nullable off, or a legacy
		///         project that never set <c>Deterministic</c>) cannot be told apart from a defaulted one and stays
		///         blamed, as it was before.
		///     </para>
		/// </summary>
		static bool HasCompilerCommandLine(Project project) =>
			project.CompilationOptions is { Deterministic: true } or { NullableContextOptions: not NullableContextOptions.Disable };
		
		/// <summary>
		///     Whether <paramref name="path"/>, found at <paramref name="index"/> of <paramref name="text"/>, is
		///     that path and not the start of a longer one: the file system must agree on the spelling, and what
		///     follows must end a path in a message — the end of the text, whitespace, a quote, or closing
		///     punctuation, or a period followed by one of those. What may end a path is listed rather than what
		///     may continue one, because a file name can hold almost anything: <c>…\Core.csproj</c> is found inside
		///     <c>…\Core.csproj.Tests.csproj</c>, <c>…\Core.csproj+Tests.csproj</c> and <c>…\Core.csproj.d\X.csproj</c>,
		///     and is none of them (#300 review).
		/// </summary>
		static bool IsWholePath(string text, int index, string path)
		{
			if(!SecurityBoundary.PathComparer.Equals(text.Substring(index, path.Length), path))
				
				return false;
			
			var end = index + path.Length;
			
			if(end < text.Length && text[end] == '.')
				end++;
			
			return end == text.Length || EndsPath(text[end]);
		}
		
		// Characters a message puts after a path: whitespace, quotes in the forms MSBuild and translations use,
		// and closing punctuation.
		static bool EndsPath(char c) =>
			char.IsWhiteSpace(c) || c is '\'' or '"' or '`' or '‘' or '’' or '“' or '”' or '«' or '»' or ',' or ';' or ':' or ')' or ']' or '>';
		
		/// <summary>
		///     <see cref="ProjectsWithLoadFailures"/> for the load that just produced <paramref name="ws"/>.
		///     Call it straight after the load: until a finding is recorded, <see cref="loadWarnings"/> holds that
		///     load's <c>WorkspaceFailed</c> failures and nothing else.
		/// </summary>
		ProjectKey[] LoadFailedProjects(Workspace ws) => ProjectsWithLoadFailures(ws.CurrentSolution, [..loadWarnings]);
		
		/// <summary>
		///     Every project of <paramref name="ws"/> that is unhealthy for any reason, deduplicated. A project never
		///     restored is one even with references (#549): a reload that loses the assets file of a project the live
		///     workspace had restored (obj\ deleted) is worse, though the framework's references are still there.
		/// </summary>
		static ProjectKey[] UnhealthyProjects(Workspace ws, LoadFindings findings) =>
			[..ProjectsWithoutReferences(ws).Union(findings.NotRestored).Union(findings.Failed).Union(findings.Partial.Select(partial => partial.Project))];
		
		/// <summary>Why <paramref name="ws"/> is unhealthy, for a log line: one clause per reason that applies.</summary>
		static string UnhealthyReason(Workspace ws, LoadFindings findings)
		{
			var dropped = ProjectsWithoutReferences(ws).Except(findings.NotRestored).ToArray();
			var parts   = new List<string>(4);
			
			if(dropped.Length > 0)
				parts.Add($"no metadata references on: {ProjectKey.Names(dropped)}");
			
			if(findings.Partial.Length > 0)
				parts.Add($"package references missing on: {PartialReferences.Describe(findings.Partial)}");
			
			if(findings.NotRestored.Length > 0)
				parts.Add($"never restored (no project.assets.json): {ProjectKey.Names(findings.NotRestored)}");
			
			if(findings.Failed.Length > 0)
				parts.Add($"an MSBuild failure on the project file of: {ProjectKey.Names(findings.Failed)}");
			
			return string.Join("; ", parts);
		}
		
		// How many projects the reference line names before it sums the rest.
		const int ReferenceLineProjects = 60;
		
		/// <summary>
		///     The metadata references each project of <paramref name="solution"/> resolved, as one log
		///     line (#456). The health check knows a project with no references at all; one that loaded
		///     with only part of them is healthy to it, and looks like a project whose types are "not
		///     found" (#447). Nothing recorded how many references a project had, so that state could
		///     only be guessed at afterwards. A count per project and load makes it readable: the same
		///     project with fewer references than in its other loads came up short.
		///     <para>
		///         Fewest first, since a short project is what the line is read for; past
		///         <see cref="ReferenceLineProjects"/> projects the rest are counted.
		///     </para>
		/// </summary>
		static string ReferenceCounts(Solution solution)
		{
			var counts = solution.Projects
				.Select(project => (project.Name, Metadata: project.MetadataReferences.Count, Projects: project.ProjectReferences.Count()))
				.OrderBy(entry => entry.Metadata)
				.ThenBy(entry => entry.Name, StringComparer.Ordinal)
				.ToArray()
			;
			
			var named = counts
				.Take(ReferenceLineProjects)
				.Select(entry => entry.Projects > 0 ? $"{entry.Name} {entry.Metadata} (+{entry.Projects} project)" : $"{entry.Name} {entry.Metadata}")
			;
			
			var more = counts.Length > ReferenceLineProjects ? $", and {counts.Length - ReferenceLineProjects} project(s) with more" : "";
			
			return $"metadata references per project: {string.Join(", ", named)}{more}";
		}
		
		void WarnIfUnhealthy(Workspace ws, LoadFindings findings)
		{
			if(ProjectsWithoutReferences(ws).Except(findings.NotRestored).ToArray() is { Length: > 0 } dropped)
				RecordUnhealthyLoad($"Projects loaded without metadata references — symbol results may be incomplete: {ProjectKey.Names(dropped)}");
			
			if(findings.NotRestored.Length > 0)
				RecordUnhealthyLoad(
					$"Projects never restored, so their design-time build resolved none of their packages' references: {ProjectKey.Names(findings.NotRestored)} "
					+ "— no project.assets.json. Call roslyn_restore_packages: it restores them and reloads the workspace; a reload alone does not help"
				);
			
			if(findings.Partial.Length > 0)
				RecordUnhealthyLoad(
					$"Projects loaded with only part of their package references: {PartialReferences.Describe(findings.Partial)} "
					+ "— types of the missing assemblies are not found, and diagnostics that name them can be phantom"
				);
			
			if(findings.Failed.Length > 0)
				RecordUnhealthyLoad(
					$"MSBuild failed on the project file of: {ProjectKey.Names(findings.Failed)} — their compilation options "
					+ "(Nullable, LangVersion, …) may be defaults rather than the projects' own, so diagnostics can be phantom"
				);
			
			if(findings.Imports.Length > 0)
				RecordUnhealthyLoad(
					$"Projects that import a file that is not there: {MissingImport.Describe(findings.Imports)} — a build fails on it (MSB4019), "
					+ "and the workspace holds the project without whatever the file sets (symbols, options, package versions), so diagnostics "
					+ "can be phantom. Create the file or correct the import: no reload helps"
				);
		}
		
		/// <summary>
		///     Tells the next tool answer about this workspace that <paramref name="imports"/> name files which
		///     are not there (#707), as <see cref="AnnounceNotRestored"/> does for its finding: the load itself
		///     says nothing, and the first sign was otherwise an error nobody could place.
		/// </summary>
		void AnnounceMissingImports(MissingImport[] imports)
		{
			if(imports.Length > 0)
				WatchNews.Post(Changes, $"{WatchNews.MissingImports}: {MissingImport.Describe(imports)} (in '{loadPath}'). A build fails on it (MSB4019), and the workspace "
					+ "holds the project without whatever the file sets. Create the file or correct the import: no reload helps.");
		}

		/// <summary>
		///     Tells the next tool answer about this workspace that <paramref name="projects"/> were never
		///     restored (#549). The health fields say it to whoever asks, but nothing asks before the first errors
		///     come: 171 of them, for every type of the packages, were the first sign in a session. Through
		///     <see cref="WatchNews"/>, which hands a notice to the next answer of a call that used this workspace;
		///     that is the loading call's own answer when it succeeds. A workspace with its fill of notices drops
		///     it: the fields still say it.
		/// </summary>
		void AnnounceNotRestored(ProjectKey[] projects)
		{
			if(projects.Length > 0)
				WatchNews.Post(Changes, $"{WatchNews.NotRestored}, so their packages' types are not found: {ProjectKey.Names(projects)} "
					+ $"(in '{loadPath}', no project.assets.json). roslyn_restore_packages restores them and reloads the workspace.");
		}
		
		/// <summary>
		///     Records a load-health finding in both the per-load queue and the retained
		///     <see cref="LastUnhealthyLoad"/> slot. The queue is cleared by every subsequent load,
		///     so without the retained copy the evidence disappears at exactly the moment a healthy
		///     reload fixes the symptom — leaving the episode undiagnosable (issue #235).
		/// </summary>
		void RecordUnhealthyLoad(string message)
		{
			ownWarnings.TryAdd(message, 0);
			loadWarnings.Enqueue(message);
			lastUnhealthyLoad = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z] {message}";
		}
		
		/// <summary>
		///     Loads a solution as the only MSBuild run in the process (<see cref="MSBuildGate"/>, #379). The
		///     load timeout starts once the gate is held, so time spent queued is not held against the load.
		///     <paramref name="abandon"/> gives up a wait for the gate (see <see cref="EnterMSBuildGate"/>).
		/// </summary>
		static Workspace LoadSolution(string solutionPath, BuildSettings settings, FileLogger? log, ConcurrentQueue<string> warnings, CancellationToken abandon)
		{
			EnterMSBuildGate(solutionPath, log, abandon);
			
			try {
				return LoadSolutionUngated(solutionPath, settings, log, warnings);
			}
			finally {
				MSBuildGate.Release();
			}
		}
		
		/// <summary>
		///     Loads a project as the only MSBuild run in the process (<see cref="MSBuildGate"/>, #379). The
		///     load timeout starts once the gate is held, so time spent queued is not held against the load.
		///     <paramref name="abandon"/> gives up a wait for the gate (see <see cref="EnterMSBuildGate"/>).
		/// </summary>
		static (Workspace workspace, ProjectId projectId) LoadMSBuildWorkspace(string csprojPath, BuildSettings settings, FileLogger? log, ConcurrentQueue<string> warnings, CancellationToken abandon)
		{
			EnterMSBuildGate(csprojPath, log, abandon);
			
			try {
				return LoadMSBuildWorkspaceUngated(csprojPath, settings, log, warnings);
			}
			finally {
				MSBuildGate.Release();
			}
		}
		
		/// <summary>
		///     Takes <see cref="MSBuildGate"/> for a load of <paramref name="path"/>, waiting at most the load
		///     timeout (as long as it takes when the timeout is disabled). A load that waited that long fails
		///     rather than run beside what holds the gate: the collision on obj\ is what the gate prevents, and
		///     a long <c>dotnet build</c> is not a stuck one. The failure is not kept — the next call loads
		///     afresh (#377), and a reload stays pending. <paramref name="abandon"/> ends the wait with an
		///     <see cref="OperationCanceledException"/>: a reload queued here when its instance is disposed.
		/// </summary>
		static void EnterMSBuildGate(string path, FileLogger? log, CancellationToken abandon)
		{
			var seconds = ServerArgs.Current.LoadTimeoutSeconds;
			var limit   = seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan;
			
			if(!MSBuildGate.Enter($"a workspace load ({Path.GetFileName(path)})", limit, note => log?.LogInfo("Load", $"{note}: {path}"), abandon, out var behind))
				
				throw new WorkspaceLoadTimeoutException(
					$"Loading '{path}' waited {seconds}s for {behind} to finish and gave up: loading beside it would " +
					"write the same obj\\ files. Try again once it is done, or raise ROSLYNMCP_LOAD_TIMEOUT_SECONDS.");
		}
		
		/// <summary>The load of <see cref="LoadSolution"/>, without the gate; call that instead.</summary>
		static Workspace LoadSolutionUngated(string solutionPath, BuildSettings settings, FileLogger? log, ConcurrentQueue<string> warnings)
		{
			using var loadCts = CreateLoadTimeoutCts();
			
			var msbuildWorkspace = MSBuildWorkspace.Create(settings.GlobalProperties(), MefComposition.HostServices);
			MefComposition.LogOnce(log);
			msbuildWorkspace.RegisterWorkspaceFailedHandler(e =>
			{
				var level = e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure ? "ERROR" : "WARN";
				log?.LogInfo("WorkspaceFailed", $"[{level}] {e.Diagnostic.Message}");
				
				if(e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
					warnings.Enqueue(e.Diagnostic.Message);
			}, options: null);
			
			
			try {
				
				if(solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) {
					
					// .slnx — parse XML and load each project into the same workspace.
					var doc    = FileReader.LoadXml(solutionPath)
					;
					var slnDir = Path.GetDirectoryName(solutionPath)!;
					
					var projectPaths = doc.Root!
						.Descendants("Project")
						.Select(e => e.Attribute("Path")?.Value)
						.Where(p => p is not null)
						.Select(p => Path.GetFullPath(Path.Combine(slnDir, p!)))
						.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
					;
					
					// The project files the workspace holds so far. Opening a project also loads the
					// projects it references, so one listed after its referrer is there already
					// (#557). Opened again it was evaluated by MSBuild a second time and then
					// refused by Roslyn ("'Name' is already part of the workspace", which goes by
					// the project's id, not its name), and the load logged a skip for it: seven of
					// 22 projects in one solution, on every load. Known by its file, so two project
					// files with one name are two projects.
					var loaded = new HashSet<string>(SecurityBoundary.PathComparer);
					
					foreach(var projectPath in projectPaths) {
						
						if(loaded.Contains(projectPath))
							continue;
						
						try {
							msbuildWorkspace.OpenProjectAsync(projectPath, cancellationToken: loadCts.Token).GetAwaiter().GetResult();
						}
						catch(Exception ex) when(ex is not OperationCanceledException) {
							
							// A project file that cannot be opened. The rest of the solution still
							// loads.
							log?.LogInfo("Load", $"Skipped {Path.GetFileName(projectPath)}: {ex.GetType().Name}: {ex.Message}")
							;
						}
						
						loaded.UnionWith(msbuildWorkspace.CurrentSolution.Projects.Select(project => project.FilePath).OfType<string>());
					}
				}
				
				else
					msbuildWorkspace.OpenSolutionAsync(solutionPath, cancellationToken: loadCts.Token).GetAwaiter().GetResult();
				
				return msbuildWorkspace;
			}
			catch(OperationCanceledException) when(loadCts.IsCancellationRequested) {
				
				log?.LogError("LoadSolution", $"Load timed out after {ServerArgs.Current.LoadTimeoutSeconds}s: {solutionPath}");
				msbuildWorkspace.Dispose();
				throw LoadTimeout(solutionPath);
			}
			catch(Exception ex) when(ex is not OperationCanceledException) {
				
				log?.LogError("LoadSolution", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
				msbuildWorkspace.Dispose();
				throw new InvalidOperationException($"Failed to load solution '{solutionPath}': {ex.Message}", ex);
			}
		}
		
		/// <summary>The load of <see cref="LoadMSBuildWorkspace"/>, without the gate; call that instead.</summary>
		static (Workspace workspace, ProjectId projectId) LoadMSBuildWorkspaceUngated(string csprojPath, BuildSettings settings, FileLogger? log, ConcurrentQueue<string> warnings)
		{
			using var loadCts = CreateLoadTimeoutCts();
			
			var msbuildWorkspace = MSBuildWorkspace.Create(settings.GlobalProperties(), MefComposition.HostServices);
			MefComposition.LogOnce(log);
			
			msbuildWorkspace.RegisterWorkspaceFailedHandler(e =>
			{
				var level = e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure ? "ERROR" : "WARN";
				log?.LogInfo("WorkspaceFailed", $"[{level}] {e.Diagnostic.Message}");
				
				if(e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
					warnings.Enqueue(e.Diagnostic.Message);
			}, options: null);
			
			try {
				
				var project = msbuildWorkspace.OpenProjectAsync(csprojPath, cancellationToken: loadCts.Token).GetAwaiter().GetResult();
				
				return (msbuildWorkspace, project.Id);
			}
			catch(OperationCanceledException) when(loadCts.IsCancellationRequested) {
				msbuildWorkspace.Dispose();
				throw LoadTimeout(csprojPath);
			}
			catch(Exception ex) when(ex is not OperationCanceledException) {
				msbuildWorkspace.Dispose();
				throw new InvalidOperationException($"Failed to load MSBuildWorkspace for '{csprojPath}': {ex.Message}", ex);
			}
		}
		
		(Workspace workspace, ProjectId projectId) LoadAdhocWorkspace()
		{
			var adhocWorkspace = new AdhocWorkspace(MefComposition.HostServices);
			MefComposition.LogOnce(logger);
			
			var projectInfo = ProjectInfo.Create(
				id:             ProjectId.CreateNewId(),
				version:        VersionStamp.Create(),
				name:           Path.GetFileName(rootPath),
				assemblyName:   Path.GetFileName(rootPath),
				language:       LanguageNames.CSharp,
				compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
				parseOptions:       new CSharpParseOptions(LanguageVersion.Preview)
			);
			
			adhocWorkspace.AddProject(projectInfo);
			
			return (adhocWorkspace, projectInfo.Id);
		}
	}
}
