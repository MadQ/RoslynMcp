using Microsoft.CodeAnalysis;

namespace RoslynMcp.Tools;

/// <summary>
///     What <c>roslyn_get_diagnostics</c> and the Roslyn check of <c>roslyn_build_project</c> do with
///     the errors that follow from a load and not from the code, and with the findings of files
///     nobody changed (#603).
///     <para>
///         A project that loaded without the references of its packages has an error for every use
///         of their types and namespaces. 485 of them came back after a small edit and read as if
///         the edit had broken 485 things. Such errors are counted, with their codes and a few of
///         their messages, and the answer leads with the load. They are not listed one by one.
///     </para>
///     <para>
///         The same for a build's 27 warnings in files the agent had not touched, sent again
///         with every call: with <c>changedOnly</c>, a finding that is no error is listed only for
///         a file the git working tree changes, and the others are counted.
///     </para>
///     Both tools hold their findings in a form of their own, so a finding is read through a
///     function the caller gives.
/// </summary>
internal static class LoadErrors
{
	/// <summary>What the filters need of one finding. <paramref name="File"/> is its full path, or null for a finding with no place in a file.</summary>
	internal readonly record struct Finding(string Code, string Severity, string? File, string Message)
	{
		public bool IsError => Severity == "error";
	}
	
	/// <summary>A project whose restore lacks packages it declares.</summary>
	internal sealed record Stale(string Project, string File, string[] Packages);
	
	// A type or namespace that was not found, a name that does not exist, a namespace without the
	// member, a type of an assembly that is not referenced: what a missing reference comes out as.
	static readonly HashSet<string> Codes = ["CS0246", "CS0103", "CS0234", "CS0012"];
	
	// A flood: many errors, most of them of those codes, across many files. One file with twenty
	// unknown names is a file with a missing using directive.
	const int    FloodErrors   = 20;
	const double FloodFraction = 0.60;
	const int    FloodFiles    = 5;
	
	// Up to this many, the errors are listed as they are: counting them saves nothing.
	const int ListedWhole = 5;
	
	// The projects asked about a stale restore in one call: each is a few files read.
	const int ProjectsAsked = 64;
	
	public static bool IsOne(string code) => Codes.Contains(code);
	
	/// <summary>Whether the errors have the shape of a load that came up short, counted over every error diagnosed.</summary>
	public static bool IsFlood(int errors, int ofTheCodes, int files)
		=> errors >= FloodErrors && (double) ofTheCodes / errors >= FloodFraction && files >= FloodFiles
	;
	
	/// <summary>
	///     The source files of the targets a short load explains errors in: those of a project that is
	///     <paramref name="isShort"/>, and with <paramref name="andBuiltOn"/> of every project built on
	///     one, since a type it does not find can be one its dependency was to hand on. A project
	///     beside them is not among them: an unknown name there is the code's, and counting it would
	///     hide it.
	/// </summary>
	public static HashSet<string> FilesOf((Compilation Compilation, Project? Project)[] targets, Func<Project, bool> isShort, bool andBuiltOn)
	{
		var files = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var (compilation, project) in targets) {
			
			if(project is null)
				continue;
			
			var explained = isShort(project) || andBuiltOn && project.Solution.GetProjectDependencyGraph()
				.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id)
				.Any(id => project.Solution.GetProject(id) is { } dependency && isShort(dependency))
			;
			
			if(!explained)
				continue;
			
			foreach(var tree in compilation.SyntaxTrees)
				if(tree.FilePath is { Length: > 0 } path)
					files.Add(path);
		}
		
		return files;
	}
	
	/// <summary>
	///     The findings without the errors a missing reference comes out as in <paramref name="explained"/>
	///     (<see cref="FilesOf"/>), and those errors as a count; the findings as given, and no count,
	///     when there are too few of them to be worth it.
	/// </summary>
	public static (T[] Listed, ErrorsFromLoad? Counted) Count<T>(T[] findings, Func<T, Finding> read, HashSet<string> explained)
	{
		var counted = new List<Finding>();
		var listed  = new List<T>(findings.Length);
		
		foreach(var finding in findings) {
			
			if(read(finding) is { IsError: true, File: { } file } error && IsOne(error.Code) && explained.Contains(file))
				counted.Add(error);
			else
				listed.Add(finding);
		}
		
		if(counted.Count <= ListedWhole)
			
			return (findings, null);
		
		var codes = counted
			.GroupBy(error => error.Code)
			.OrderByDescending(code => code.Count())
			.ThenBy(code => code.Key, StringComparer.Ordinal)
			.ToDictionary(code => code.Key, code => code.Count())
		;
		
		// The messages that come most often: they name the namespaces, which is what tells a
		// reader which package is missing.
		string[] examples = [..counted
			.GroupBy(error => error.Message)
			.OrderByDescending(message => message.Count())
			.ThenBy(message => message.Key, StringComparer.Ordinal)
			.Take(3)
			.Select(message => message.Key)];
		
		var files = counted.Select(error => error.File).OfType<string>().Distinct(SecurityBoundary.PathComparer).Count();
		
		return ([..listed], new(counted.Count, codes, files, examples));
	}
	
	/// <summary>
	///     The projects among <paramref name="projects"/> that declare packages their restore does not
	///     hold (<see cref="WorkspaceManager.DeclaredNotRestored"/>), each project file once, judged
	///     for the configuration of <paramref name="settings"/>, or Debug, a project's default.
	///     None where a property of the session decides which files a project imports
	///     (<see cref="BuildSettings.ChangesImports"/>): the check reads the files MSBuild takes by
	///     default, and a package declared in one the load left out is not missing.
	/// </summary>
	public static Stale[] StaleRestores(IEnumerable<Project?> projects, SecurityBoundary boundary, BuildSettings settings)
	{
		if(settings.ChangesImports)
			
			return [];
		
		var configuration = settings.Configuration ?? "Debug";
		
		var stale = new List<Stale>();
		var seen  = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var project in projects) {
			
			if(project?.FilePath is not { } file || !seen.Add(file))
				continue;
			
			if(seen.Count > ProjectsAsked)
				break;
			
			if(WorkspaceManager.DeclaredNotRestored(project, boundary, configuration) is { Length: > 0 } packages)
				stale.Add(new(Path.GetFileNameWithoutExtension(file), file, packages));
		}
		
		return [..stale];
	}
	
	/// <summary>The stale restores in words: <c>App (Fake.Gateway, Other.Package and 3 more), Lib (Fake.Gateway)</c>, six projects at most.</summary>
	public static string Describe(Stale[] stale)
	{
		const int projects = 6, packages = 4;
		
		var named = stale.Take(projects).Select(one => {
			
			var more = one.Packages.Length > packages ? $" and {one.Packages.Length - packages} more" : "";
			
			return $"{one.Project} ({string.Join(", ", one.Packages.Take(packages))}{more})";
		});
		
		return string.Join(", ", named) + (stale.Length > projects ? $" and {stale.Length - projects} more project(s)" : "");
	}
	
	/// <summary>
	///     The sentence that leads an answer whose errors were counted: how many, and how to see them.
	/// </summary>
	public static string Lead(ErrorsFromLoad counted, int errors)
		=> $"{counted.Count} of the {errors} error(s) are for types and namespaces that were not found, in {counted.Files} file(s): "
			+ "they follow from the load, and are counted in errors_from_load instead of listed (pass filePath to list one file's). "
	;
	
	/// <summary>What an answer says of a restore that lacks declared packages; <paramref name="flood"/> when the errors have the shape of it too.</summary>
	public static string StaleHint(Stale[] stale, bool flood)
		=> (flood ? "These errors are most likely not the code's: " : "The errors for types and namespaces that were not found may not be the code's: ")
			+ $"the restore lacks packages the project files declare, on {Describe(stale)}. No target of project.assets.json lists them, "
			+ "as after a restore under another configuration, or before the packages were added. "
			+ "roslyn_restore_packages restores them, under the configuration the workspace is loaded in, and reloads the workspace. "
			+ $"Where the solution is meant to be used under another configuration, that is the configuration setting ('configuration' in {ProjectConfig.FileName}, or --configuration), which takes effect with roslyn_reload."
	;
	
	/// <summary>
	///     The findings a call with <c>changedOnly</c> lists: every error, every finding with no
	///     place in a file, and the others only for a file <paramref name="changed"/> does not have
	///     as unchanged, which one outside its repository is not either. What is left out comes
	///     back as a count: <c>25 warning(s) in 14 unchanged file(s)</c>.
	/// </summary>
	public static (T[] Listed, string? Unchanged) ChangedOnly<T>(T[] findings, Func<T, Finding> read, GitChanges.Tree changed)
	{
		var listed  = new List<T>(findings.Length);
		var left    = new Dictionary<string, int>(StringComparer.Ordinal);
		var files   = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var finding in findings) {
			
			var one = read(finding);
			
			if(one.IsError || one.File is null || !changed.HasUnchanged(one.File)) {
				
				listed.Add(finding);
				continue;
			}
			
			left[one.Severity] = left.GetValueOrDefault(one.Severity) + 1;
			files.Add(one.File);
		}
		
		if(left.Count == 0)
			
			return (findings, null);
		
		// Warnings first, as the more severe; the words are the ones the findings carry.
		var counts = left
			.OrderBy(level => level.Key == "warning" ? 0 : 1)
			.ThenBy(level => level.Key, StringComparer.Ordinal)
			.Select(level => level.Key == "warning" ? $"{level.Value} warning(s)" : $"{level.Value} {level.Key}")
		;
		
		return ([..listed], $"{string.Join(", ", counts)} in {files.Count} unchanged file(s)");
	}
	
	/// <summary>
	///     The files the git working tree changes, for a call with <c>changedOnly</c>, or the caution
	///     an answer carries when they cannot be read: the findings are then all listed.
	/// </summary>
	public static async Task<(GitChanges.Tree? Changed, string? Caution)> ChangedFilesAsync(string rootPath, CancellationToken cancellationToken)
	{
		var (changed, problem) = await GitChanges.ReadAsync(rootPath, cancellationToken);
		
		return changed is null
			? (null, $"changedOnly was not applied: {problem}. Every finding is listed.")
			: (changed, null);
	}
}
