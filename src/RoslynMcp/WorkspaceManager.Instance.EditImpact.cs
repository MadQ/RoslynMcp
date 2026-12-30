using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	sealed partial class WorkspaceInstance
	{
		/// <summary>
		///     What an edit to a given path means for the workspace (#288). The single decision
		///     behind <see cref="InvalidateFile"/> and <see cref="FlushMSBuild"/>, which share the
		///     classification but not the flagging mechanics — InvalidateFile bumps
		///     <see cref="reloadVersion"/> unconditionally, FlushMSBuild goes through its
		///     <c>FlagReload</c> with the <c>== 0</c> guard.
		/// </summary>
		enum WorkspaceEditImpact
		{
			/// <summary>Not a compilation or evaluation input — the workspace has nothing to do.</summary>
			None,
			
			/// <summary>Tracked as a source or additional document; apply the new text in place.</summary>
			Incremental,
			
			/// <summary>A compilation/evaluation input that cannot be updated in place — reload.</summary>
			Reload
		}
		
		/// <summary>
		///     Decides what a changed path means for a workspace: nothing, a text to apply in
		///     place, or a reload — and which directories a change can be ignored under.
		///     <para>
		///         A type of its own because the decision needs no state of the workspace: only
		///         where its root is and which directories it stays out of, both fixed when the
		///         workspace is constructed, plus the solution the caller is looking at. It
		///         takes no lock and changes nothing of the workspace; what it keeps are answers
		///         of its own (the last <c>LoadsFrom</c>, each project file's declared
		///         <c>AdditionalFiles</c>). It is given what it needs and has no way
		///         back to the <see cref="WorkspaceInstance"/> that owns it.
		///     </para>
		/// </summary>
		sealed class EditClassifier(string rootPath, IgnoreRules ignoreRules, string? solutionFile = null)
		{
			/// <summary>
			///     Whether <paramref name="fullPath"/> lies under a directory not worth walking
			///     or reloading for. Two distinct uses, and the <c>bin</c>/<c>obj</c> entries
			///     mean something different in each:
			///     <list type="bullet">
			///         <item>
			///             Adhoc enumeration skips them entirely when discovering source files.
			///         </item>
			///         <item>
			///             <see cref="RequiresReload"/> consults it first, so an <em>unknown</em> file
			///             under one of them — a <c>.cs</c> build artifact, NuGet's generated
			///             <c>.props</c>/<c>.editorconfig</c> under <c>obj</c> — never forces a full
			///             reload, from the MSBuild flush or from <see cref="InvalidateFile"/>.
			///             Generated files under <c>obj</c> that really
			///             are compilation inputs (<c>*.AssemblyInfo.cs</c>,
			///             <c>*.GlobalUsings.g.cs</c>) already have document IDs, never reach that
			///             branch, and keep receiving ordinary text updates.
			///         </item>
			///     </list>
			///     For the watcher's pre-queue filter — which must not suppress those generated
			///     documents — see <see cref="IsUnderNeverInputDirectory"/>.
			/// </summary>
			public bool IsUnderExcludedDirectory(string fullPath) =>
				IsUnder(rootPath, fullPath, name => ignoreRules.IsExcluded(name));
			
			/// <summary>
			///     <see cref="IsUnderExcludedDirectory(string)"/>, and for a path outside the root the same
			///     names below the directory of a loaded project that contains it (#548). A solution
			///     may reference a project in a sibling directory, whose <c>obj</c> the root-relative
			///     rule does not reach: the generated analyzer config the load's own design-time build
			///     writes there was taken for an outside change, and every load was followed by a
			///     reload. Anchored at the project's directory and not at what the path and the root
			///     have in common: a sibling at <c>…\packages\Lib</c> would lose every change.
			/// </summary>
			public bool IsUnderExcludedDirectory(Solution solution, string fullPath)
			{
				if(IsUnderExcludedDirectory(fullPath))
					
					return true;
				
				if(SecurityBoundary.IsUnderDirectory(fullPath, rootPath))
					
					return false;
				
				// The nearest project directory above the path, not any: with a project at
				// …\shared and another at …\shared\packages\Lib, the outer one would leave out
				// everything of the inner by the name of a directory between them.
				string? nearest = null;
				
				foreach(var directory in OutsideProjectDirectories(solution))
					if((nearest is null || directory.Length > nearest.Length) && SecurityBoundary.IsUnderDirectory(fullPath, directory))
						nearest = directory;
				
				return nearest is not null && IsUnder(nearest, fullPath, name => ignoreRules.IsExcluded(name));
			}
			
			// The last answer of OutsideProjectDirectories. The catch-up scan asks for every
			// document outside the root against one solution. One reference, replaced whole, as
			// lastLoaded is. The solution is held weakly: the scan after a load is often the last
			// to ask for a long time, and its snapshot would keep the compilations of every
			// project changed since alive.
			sealed record Outside(WeakReference<Solution> Solution, string[] Directories, HashSet<string> SourceDirectories);
			
			Outside? lastOutside;
			
			// The directories of the loaded projects that lie outside the root. Asked only for a
			// path outside the root, so an ordinary edit never pays for the pass over the projects.
			string[] OutsideProjectDirectories(Solution solution) => OutsideOf(solution).Directories;
			
			// Beside them, the directories outside the root that hold a source document of a loaded
			// project (#605): a folder a project compiles from beside its own. A new file in one is
			// most likely a file of that project too. The directory itself and not what lies below
			// it: one linked file at the top of a repository would otherwise make every source file
			// of the repository an input.
			Outside OutsideOf(Solution solution)
			{
				if(lastOutside is { } last && last.Solution.TryGetTarget(out var held) && ReferenceEquals(held, solution))
					
					return last;
				
				string[] directories = [.. solution.Projects
					.Select(project => Path.GetDirectoryName(project.FilePath))
					.OfType<string>()
					.Where(directory => !SecurityBoundary.IsUnderDirectory(directory, rootPath))
					.Distinct(SecurityBoundary.PathComparer)];
				
				var sources = new HashSet<string>(SecurityBoundary.PathComparer);
				
				foreach(var project in solution.Projects)
					foreach(var document in project.Documents)
						if(Path.GetDirectoryName(document.FilePath) is { Length: > 0 } directory && !SecurityBoundary.IsUnderDirectory(directory, rootPath))
							sources.Add(directory);
				
				return lastOutside = new(new(solution), directories, sources);
			}
			
			/// <summary>
			///     Whether <paramref name="fullPath"/> lies under a directory that can never
			///     hold a compilation document, so a change there is safe to drop before it is
			///     even queued. Deliberately excludes <c>bin</c>/<c>obj</c>: SDK-style projects
			///     put generated documents there (<c>*.AssemblyInfo.cs</c>,
			///     <c>*.GlobalUsings.g.cs</c>) which are real compilation inputs and must still
			///     receive text updates. Build output is filtered later instead — only from the
			///     decision to force a full reload. See <see cref="IsUnderExcludedDirectory"/>.
			/// </summary>
			public bool IsUnderNeverInputDirectory(string fullPath) =>
				IsUnder(rootPath, fullPath, name => ignoreRules.IsNeverInput(name));
	
			// Reason literals double as the log vocabulary for "Reload — Flagged (<reason>)".
			public const string ReasonNewDocument     = "new document";
			public const string ReasonEvaluationInput = "evaluation input";
			public const string ReasonAdditionalDoc   = "additional document";
			public const string ReasonAnalyzerConfig  = "analyzer config document";
			
			const string GeneratedEditorConfigSuffix = ".GeneratedMSBuildEditorConfig.editorconfig";
			
			// Files MSBuild reads while evaluating a project — a change to any of them can alter the
			// compilation even though Roslyn never sees them as documents. Directory.Build.props,
			// Directory.Build.targets and Directory.Packages.props are covered by extension.
			static readonly FrozenSet<string> EvaluationInputExtensions = new[] {
				".csproj", ".props", ".targets", ".sln", ".slnx", ".slnf",
				
				// A shared project's item list, imported like a props file: the edit that adds a
				// file to it is the reload for that file (#694).
				".projitems",
				".editorconfig", ".globalconfig", ".ruleset", ".resx",
			}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
			
			static readonly FrozenSet<string> EvaluationInputNames = new[] {
				"global.json", "nuget.config", "packages.lock.json", "packages.config",
			}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
			
			/// <summary>
			///     For a path that is <em>not</em> a tracked source document: does a change to it alter the
			///     compilation, or the MSBuild evaluation that produced it? Shared by
			///     <see cref="InvalidateFile"/> (RM-owned writes) and <see cref="FlushMSBuild"/> (watcher
			///     batches) so both apply one rule (#273). Before this predicate existed, InvalidateFile
			///     treated every untracked path as a new compilation input, so editing CHANGELOG.md cost a
			///     full MSBuild reload on the next compilation-needing call.
			///     <para>
			///         Order matters: build output is dropped first, because <c>obj/</c> holds generated
			///         <c>*.nuget.g.props</c> and <c>*.GeneratedMSBuildEditorConfig.editorconfig</c> files
			///         that would otherwise match the evaluation-input rule. Then a new <c>.cs</c>, then
			///         evaluation inputs by extension or name, then anything the loaded projects list as an
			///         additional or analyzer-config document, then any path declared by an
			///         <c>&lt;AdditionalFiles Include="..." /&gt;</c> item even if the file did not exist
			///         when the workspace loaded. Everything else — a <c>.md</c>, a <c>.txt</c>, an
			///         unrelated <c>.json</c> — is a no-op for the workspace.
			///     </para>
			///     <para>
			///         Known limitation: MSBuild <c>EmbeddedResource</c> items are not exposed by
			///         <see cref="Project"/>, and MSBuildWorkspace discards the project instance after the
			///         design-time build, so a resource of arbitrary type cannot be recognized. Resources do
			///         not affect any Roslyn-served result — only <c>dotnet build</c>, which reads disk.
			///         <c>.resx</c> is matched by extension as the common case.
			///     </para>
			///     Paths outside the workspace root are still classified — Directory.Build.props above a
			///     csproj-mode root is a legitimate input; only the excluded-directory walk is root-relative.
			/// </summary>
			bool RequiresReload(Solution solution, string fullPath, out string reason)
			{
				reason = "";
				
				// A .cs under bin/ or obj/ that is not already a document is a compiler artifact, and a
				// .props there is NuGet's. Neither is source.
				if(IsUnderExcludedDirectory(solution, fullPath))
					
					return false;
				
				// The analyzer config the SDK generates for a project, by its name (#548): a referenced
				// project outside the root with the artifacts output layout has its intermediate
				// directory outside its own, where no rule by directory finds it. What it holds are
				// the project's properties, and a change of those is a change of a project or
				// props file, which flags the reload itself.
				if(Path.GetFileName(fullPath.AsSpan()).EndsWith(GeneratedEditorConfigSuffix, StringComparison.OrdinalIgnoreCase))
					
					return false;
				
				// A linked worktree below the root is another checkout of the repository, usually
				// another session's: every save there was an unknown .cs or project file here, and
				// so a full reload (#511). It is this workspace's business only when a project
				// reaches into it, and that shows in what the solution has loaded from it. The
				// worktrees are asked for now: they are made while a session runs, long after the
				// rules this classifier was given.
				if(GitWorktrees.For(rootPath, fresh: false).Of(fullPath) is { } worktree && !LoadsFrom(solution, worktree))
					
					return false;
				
				var extension = Path.GetExtension(fullPath);
				
				// Outside the root a file is an input only where a loaded project is (#605). Since the
				// repository above the root is inside the boundary, an edit can reach any file of it,
				// and a source or project file of a part of the repository this solution does not load
				// was a full reload each time. A source file counts below the directory of a project
				// loaded from outside the root, or beside a source file a project compiles from out
				// there; a project file and what belongs to one below such a project's directory, and
				// in a directory above the root or above such a project, where the Directory.Build
				// files and a global.json are. A props, targets or ruleset file is an input wherever
				// it lies: such a file is there to be imported, by a path only MSBuild knows, and one
				// missed is a workspace that is wrong without a sign. What a project names from
				// elsewhere as a document is found by the loop below.
				var (compiles, evaluates) = (true, true);
				
				if(!SecurityBoundary.IsUnderDirectory(fullPath, rootPath)) {
					
					var outside   = OutsideOf(solution);
					var directory = Path.GetDirectoryName(fullPath) ?? "";
					var inProject = outside.Directories.Any(project => SecurityBoundary.IsUnderDirectory(fullPath, project));
					
					compiles  = inProject || outside.SourceDirectories.Contains(directory);
					evaluates = inProject
						|| extension.Equals(".props", StringComparison.OrdinalIgnoreCase) || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ruleset", StringComparison.OrdinalIgnoreCase)
						
						// A global config has no place it applies from: a project names it, by a
						// pattern as often as by a path, so a new one is known to MSBuild alone too.
						|| extension.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase)
						|| directory.Length > 0 && (SecurityBoundary.IsUnderDirectory(rootPath, directory) || outside.Directories.Any(project => SecurityBoundary.IsUnderDirectory(project, directory)))
						
						// An analyzer config applies to the source files at and below it: a new one
						// in a folder a project compiles from, or above that folder, changes their
						// options. One that exists is a document, and found by the loop below.
						|| IsAnalyzerConfig(fullPath) && outside.SourceDirectories.Any(source => SecurityBoundary.IsUnderDirectory(source, directory));
				}
				else if((extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) && InProjectNotLoaded(solution, fullPath)) {
					
					// Inside the root, a file of a project the solution does not hold (#694): an
					// editor extension beside the product, which is a workspace of its own (#693).
					// Every save there was an unknown source or project file here, and a full reload
					// of the solution at its next call. Two kinds of file are that project's alone,
					// and only they are asked about: a source file, which counts only at or below a
					// folder a loaded project already compiles a file from (a project that takes in
					// another's tree by a pattern), and its project file. Everything else stays an input: a
					// props or targets file is imported by a path only MSBuild knows, and a config
					// file applies to what lies below it, where a loaded project can be (a
					// repository with a project file at its root beside the solution file).
					var directory = Path.GetDirectoryName(fullPath) ?? "";
					
					compiles  = extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
						&& solution.Projects.Any(project => project.Documents.Any(document => Path.GetDirectoryName(document.FilePath) is { Length: > 0 } source && SecurityBoundary.IsUnderDirectory(directory, source)));
					evaluates = !extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
				}
				
				if(compiles && extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)) {
					
					reason = ReasonNewDocument;
					
					return true;
				}
				
				if(evaluates && (EvaluationInputExtensions.Contains(extension) || EvaluationInputNames.Contains(Path.GetFileName(fullPath)))) {
					
					reason = ReasonEvaluationInput;
					
					return true;
				}
				
				foreach(var project in solution.Projects) {
					
					if(project.AdditionalDocuments.Any(d => PathEquals(d.FilePath, fullPath))) {
						
						reason = ReasonAdditionalDoc;
						
						return true;
					}
					
					if(project.AnalyzerConfigDocuments.Any(d => PathEquals(d.FilePath, fullPath))) {
						
						reason = ReasonAnalyzerConfig;
						
						return true;
					}
					
					if(MatchesDeclaredAdditionalFile(project, fullPath)) {
						
						reason = ReasonAdditionalDoc;
						
						return true;
					}
				}
				
				return false;
			}
			
			// The last answer of LoadsFrom. Another session's branch switch is a thousand events
			// in one worktree against one solution, and each asked every document again. One
			// reference, replaced whole, so a reader on another thread sees an answer or none.
			sealed record Loaded(Solution Solution, string Directory, bool Any);
			
			Loaded? lastLoaded;
			
			/// <summary>
			///     Whether a file inside the root belongs to a project this solution has not loaded
			///     (#694): a directory from the file's up to the root holds a project file, and no
			///     loaded project's directory is at or above the file. The second half is what keeps
			///     a project nested below a loaded one out of this: the loaded project's default
			///     items take every source file below its directory, whatever project file is nearer.
			///     A file with no project file above it is nobody's, and stays an input as it was.
			///     Asked of the file system each time, since a project is made while a session runs;
			///     it is reached only for a file that is no document, where the answer saves a reload.
			///     False for a workspace without project files (an AdhocWorkspace), whose sources are
			///     whatever lies below its root. A project the solution file lists is the
			///     solution's whether it is loaded or not: one whose file was not there at the load
			///     (a branch that lacks it) is skipped by it, and the file's arrival is the reload
			///     that brings it in. The solution file is read only once a project file was found.
			/// </summary>
			bool InProjectNotLoaded(Solution solution, string fullPath)
			{
				var any = false;
				
				foreach(var project in solution.Projects) {
					
					if(Path.GetDirectoryName(project.FilePath) is not { Length: > 0 } loaded)
						continue;
					
					if(SecurityBoundary.IsUnderDirectory(fullPath, loaded))
						
						return false;
					
					any = true;
				}
				
				if(!any)
					
					return false;
				
				var root = Path.TrimEndingDirectorySeparator(rootPath);
				
				for(var directory = Path.GetDirectoryName(fullPath); directory is { Length: > 0 }; directory = Path.GetDirectoryName(directory)) {
					
					try {
						
						if(Directory.EnumerateFiles(directory, "*.*proj").Any())
							
							// The solution file the workspace was loaded from, which the Solution
							// does not name: its projects are opened one by one.
							return solutionFile is null
								|| !MSBuildBootstrap.ReadSolutionProjects(solutionFile).Any(listed => Path.GetDirectoryName(listed) is { Length: > 0 } of && SecurityBoundary.IsUnderDirectory(fullPath, of));
					}
					catch(Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						
						// A directory that is gone or closed says nothing: the file is an input, as before.
						return false;
					}
					
					if(SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(directory), root))
						break;
				}
				
				return false;
			}
			
			// Whether the solution holds a project file or a document of any kind under a
			// directory. Asked only for a change inside a linked worktree, so the pass over the
			// documents is not on the path of an ordinary edit.
			bool LoadsFrom(Solution solution, string directory)
			{
				if(lastLoaded is { } last && ReferenceEquals(last.Solution, solution) && last.Directory == directory)
					
					return last.Any;
				
				var any = Scan();
				
				lastLoaded = new(solution, directory, any);
				
				return any;
				
				bool Scan()
				{
					foreach(var project in solution.Projects) {
						
						if(project.FilePath is { } projectFile && SecurityBoundary.IsUnderDirectory(projectFile, directory))
							
							return true;
						
						foreach(var document in project.Documents.Concat<TextDocument>(project.AdditionalDocuments).Concat(project.AnalyzerConfigDocuments))
							if(document.FilePath is { } file && SecurityBoundary.IsUnderDirectory(file, directory))
								return true;
					}
					
					return false;
				}
			}
			
			static bool PathEquals(string? candidate, string fullPath) =>
				candidate is not null && SecurityBoundary.PathComparer.Equals(candidate, fullPath);
			
			bool MatchesDeclaredAdditionalFile(Project project, string fullPath)
			{
				if(project.FilePath is not { } projectFile || Path.GetDirectoryName(projectFile) is not { } projectDir)
					
					return false;
				
				if(DeclaredIn(projectFile, projectDir) is not { } declared)
					
					return false;
				
				foreach(var path in declared.Paths)
					if(PathEquals(path, fullPath))
						return true;
				
				if(declared.Globs.Length == 0)
					
					return false;
				
				var relativePath = NormalizeProjectRelativePath(Path.GetRelativePath(projectDir, fullPath));
				
				foreach(var glob in declared.Globs)
					if(glob.IsMatch(relativePath))
						return true;
				
				return false;
			}
			
			// The AdditionalFiles items a project file declares, as full paths and as patterns
			// (#323). A path that is neither source nor an evaluation input is checked against
			// every project, at each change of such a file (a .md, a .txt, an unrelated .json),
			// and reading and parsing each project file every time cost a read, an XML parse
			// and a regex per wildcard, per project and per change. An entry stands while the
			// file has the write time and length it was read at; a stat costs far less than
			// the parse. The stat comes before the read, so a write in between leaves an entry
			// whose stamp is already old, and the next call reads the file again. An edit that
			// keeps the file's length within the resolution of its write time (100 ns on NTFS,
			// a nanosecond on ext4 and APFS, up to two seconds on FAT) goes unseen until the
			// next write; that is accepted, since anything that told it apart would read the
			// file at every check, which is the cost this removes.
			sealed record DeclaredAdditionalFiles(DateTime WrittenUtc, long Length, string[] Paths, Regex[] Globs);
			
			readonly ConcurrentDictionary<string, DeclaredAdditionalFiles> declaredAdditionalFiles = new(SecurityBoundary.PathComparer);
			
			// Only the project file itself is read: an AdditionalFiles item declared in an
			// imported .props or .targets is not seen, and an Include holding a property
			// ($(...)) is skipped, since neither can be resolved without MSBuild.
			DeclaredAdditionalFiles? DeclaredIn(string projectFile, string projectDir)
			{
				try {
					
					var info = new FileInfo(projectFile);
					
					if(!info.Exists)
						
						return null;
					
					var writtenUtc = info.LastWriteTimeUtc;
					var length     = info.Length;
					
					if(declaredAdditionalFiles.TryGetValue(projectFile, out var known) && known.WrittenUtc == writtenUtc && known.Length == length)
						
						return known;
					
					var doc       = FileReader.LoadXml(projectFile);
					var paths     = new List<string>();
					var globs     = new List<Regex>();
					
					foreach(var include in doc
						.Descendants()
						.Where(e => e.Name.LocalName == "AdditionalFiles")
						.SelectMany(e => SplitMsbuildIncludeList((string?) e.Attribute("Include")))) {
						
						if(include.Contains("$(", StringComparison.Ordinal))
							continue;
						
						var normalizedInclude = NormalizeProjectRelativePath(include);
						
						if(normalizedInclude.IndexOfAny(['*', '?']) < 0)
							paths.Add(Path.GetFullPath(Path.Combine(projectDir, include)));
						else
							globs.Add(new Regex(BuildPathGlobRegex(normalizedInclude), RegexOptions.IgnoreCase | RegexOptions.NonBacktracking));
					}
					
					var declared = new DeclaredAdditionalFiles(writtenUtc, length, [.. paths], [.. globs]);
					
					declaredAdditionalFiles[projectFile] = declared;
					
					return declared;
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) {
					
					return null;
				}
			}
			
			static IEnumerable<string> SplitMsbuildIncludeList(string? include) =>
				(include ?? "")
					.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			
			static string NormalizeProjectRelativePath(string path) =>
				path.Replace('\\', '/');
			
			static string BuildPathGlobRegex(string pattern)
			{
				var sb = new StringBuilder("^");
				var i  = 0;
				
				while(i < pattern.Length) {
					
					if(pattern[i] == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*') {
						
						sb.Append(".*");
						i += 2;
						
						if(i < pattern.Length && (pattern[i] == '/' || pattern[i] == '\\'))
							i++;
					}
					else if(pattern[i] == '*') {
						
						sb.Append(@"[^/\\]*");
						i++;
					}
					else if(pattern[i] == '?') {
						
						sb.Append('.');
						i++;
					}
					else {
						
						sb.Append(Regex.Escape(pattern[i].ToString()));
						i++;
					}
				}
				
				sb.Append('$');
				
				return sb.ToString();
			}
			
			/// <summary>
			///     Decides how <paramref name="fullPath"/> must be handled, and hands back the resolved
			///     <paramref name="info"/> so the caller can apply text without re-classifying.
			///     <paramref name="reason"/> is meaningful only for <see cref="WorkspaceEditImpact.Reload"/>.
			/// </summary>
			public WorkspaceEditImpact Classify(
				Solution                      solution,
				string                        fullPath,
				out WorkspaceTextDocumentInfo info,
				out string                    reason)
			{
				info   = WorkspaceTextDocumentInfo.Resolve(solution, fullPath);
				reason = "";
				
				if(info.SupportsIncrementalTextChange)
					
					return WorkspaceEditImpact.Incremental;
				
				return RequiresReload(solution, fullPath, out reason)
					? WorkspaceEditImpact.Reload
					: WorkspaceEditImpact.None;
			}
	
			/// <summary>
			///     True when any directory segment of <paramref name="fullPath"/> below
			///     <paramref name="basePath"/> matches <paramref name="excluded"/>. Name-based only — no
			///     <c>FileInfo</c> stat, because this runs on every FileSystemWatcher event.
			/// </summary>
			static bool IsUnder(string basePath, string fullPath, Func<string, bool> excluded)
			{
				string relative;
	
				try {
					relative = Path.GetRelativePath(basePath, fullPath);
				}
				catch(ArgumentException) {
					return false;
				}
	
				var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
				;
	
				// Outside the base entirely — not ours to filter. The first segment must equal ".."
				// exactly: a prefix test would also catch a directory legitimately named "..config",
				// which is inside the root and must still be subject to the exclusions below. A rooted
				// result means GetRelativePath could not relativize at all (different volume).
				if(Path.IsPathRooted(relative) || segments[0] == "..")
	
					return false;
	
				// Last segment is the filename, not a directory.
				for(var i = 0; i < segments.Length - 1; i++)
	
					if(excluded(segments[i]))
	
						return true;
	
				return false;
			}
		}
	}
}
