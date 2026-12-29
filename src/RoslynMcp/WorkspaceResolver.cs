using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp;

/// <summary>
///     Helper class that encapsulates project path resolution and workspace access.
///     Provides a clean API for tools to get compilations without directly managing resolution logic.
/// </summary>
internal sealed class WorkspaceResolver
{
	readonly WorkspaceManager  manager;
	readonly PaginationCache   paginationCache;
	
	public WorkspaceResolver(WorkspaceManager manager, PaginationCache paginationCache)
	{
		this.manager         = manager;
		this.paginationCache = paginationCache;
	}
	
	/// <summary>
	///     Resolves a project path and returns both the resolved path and how it was resolved.
	/// </summary>
	private (string Resolved, ResolutionKind Kind) ResolveWithKind(string projectPath)
	{
		return manager.ResolveProjectPath(projectPath);
	}
	
	/// <summary>
	///     The session default workspace path (.sln/.slnx or .csproj) for tools whose projectPath is
	///     optional. Throws <see cref="Tools.NoDefaultWorkspaceException"/> when there is none.
	/// </summary>
	public string GetDefaultWorkspacePath()
		=> manager.ResolveDefaultWorkspacePath();
	
	/// <summary>The default workspace, or why there is none, for <c>roslyn_info</c>. Loads nothing.</summary>
	public Tools.DefaultWorkspaceInfo DescribeDefaultWorkspace()
		=> manager.DescribeDefaultWorkspace();
	
	/// <summary>The file watching of every workspace the server holds (#495), and its projects never restored (#549), without loading one.</summary>
	public (string Root, WatchStatus? Status, ProjectKey[] NotRestored, BuildSettings Settings)[] DescribeWatching()
		=> manager.DescribeWatching();
	
	/// <summary>
	///     A projectPath made absolute as resolution makes it: against the default workspace root
	///     when it names something there, else against the working directory (#298).
	/// </summary>
	public string RootedPath(string projectPath)
		=> manager.RootedPath(projectPath, out _);
	
	/// <summary>Whether a projectPath is a relative one that resolves against the default workspace root.</summary>
	public bool IsRootRelative(string projectPath)
	{
		manager.RootedPath(projectPath, out var underDefaultRoot);
		
		return underDefaultRoot;
	}
	
	/// <summary>
	///     Resolves a projectPath to the .sln/.slnx, .csproj, or directory it stands for. Throws the same
	///     typed path exceptions as every other member; call it after a guarded resolution has already
	///     succeeded for the same path.
	/// </summary>
	public (string Path, ResolutionKind Kind) Resolve(string projectPath)
		=> ResolveWithKind(projectPath);
	
	/// <summary>
	///     Returns how the given projectPath would be resolved (explicit, solution, directory, file walk-up,
	///     inferred from the cache, adhoc, or the root of a solution set).
	///     Tools use this to annotate log entries when non-obvious resolution occurred.
	/// </summary>
	public ResolutionKind GetResolutionKind(string projectPath)
	{
		var (_, kind) = ResolveWithKind(projectPath);
		
		return kind;
	}
	
	/// <summary>
	///     Resolves the project path and returns the compilation.
	/// </summary>
	public Compilation GetCompilation(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetCompilation(resolved);
	}
	
	/// <summary>
	///     Resolves the project path and returns the solution.
	/// </summary>
	public Solution GetSolution(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetSolution(resolved);
	}
	
	public string[] GetLoadWarnings(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);

		return manager.GetLoadWarnings(resolved);
	}

	public WorkspaceHealth GetHealth(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);

		return manager.GetHealth(resolved);
	}
	
	/// <summary>The configuration and properties the workspace of <paramref name="projectPath"/> is evaluated under (#603).</summary>
	public BuildSettings GetBuildSettings(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetBuildSettings(resolved);
	}
	
	public DateTime GetLastSyncedUtc(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetLastSyncedUtc(resolved);
	}
	
	/// <summary>
	///     The change counter of the workspace that serves the project path (#435).
	///     <paramref name="reloadFirst"/> brings a pending reload in before it is handed out, for a
	///     caller that is about to read code and would trigger that reload itself.
	/// </summary>
	public WorkspaceChangeCounter GetChangeCounter(string projectPath, bool reloadFirst)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetChangeCounter(resolved, reloadFirst);
	}
	
	public Solution PeekSolution(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.PeekSolution(resolved);
	}
	
	/// <summary>
	///     Gets the root path for a resolved project.
	///     Used for computing relative paths in tool responses.
	/// </summary>
	public string GetRootPath(string projectPath)
	{
		var (rootPath, _, _) = GetWorkspaceInfo(projectPath);
		
		return rootPath;
	}
	
	/// <summary>
	///     Resolves the project path and returns the project.
	/// </summary>
	public Project GetProject(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetProject(resolved);
	}
	
	/// <summary>
	///     Gets workspace metadata for the resolved project (root path, MSBuild flag, .csproj path).
	/// </summary>
	public (string RootPath, bool IsMSBuild, string? CsprojPath) GetWorkspaceInfo(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		var info = manager.GetWorkspaceInfo(resolved);
		
		// A workspace below the root of a solution set takes and reports paths relative to that
		// root, whether the call landed there by itself (#501, see CallLanding) or named its
		// solution or project (#626). Its own root is kept on the landing for the lookup of a path
		// given relative to it, and for a walk that must stay inside it.
		var root = CallLanding.Current?.ReportRoot ?? manager.SolutionSetRootAbove(info.RootPath);
		
		// Set or cleared on every lookup: a call that resolves several workspaces (a batch of edits)
		// must not walk one of them from another's root.
		if(CallLanding.Current is { } landing)
			landing.WorkspaceRoot = root is null ? null : info.RootPath;
		
		return root is null ? info : info with { RootPath = root };
	}
	
	/// <summary>
	///     The same, with the root the workspace itself has: for an answer about the workspace's own
	///     directory, which the root of a solution set a call landed through is not (#604).
	/// </summary>
	public (string RootPath, bool IsMSBuild, string? CsprojPath) GetOwnWorkspaceInfo(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetWorkspaceInfo(resolved);
	}
	
	/// <summary>
	///     The root and boundary of the session's solution set when <paramref name="projectPath"/>
	///     names its root (#501), for a call that needs files and no workspace; else
	///     <see langword="null"/>, also for a path that does not resolve, which the caller's own
	///     resolution then reports.
	/// </summary>
	public (string Root, SecurityBoundary Boundary)? SolutionSetContext(string projectPath)
	{
		if(manager.SolutionSetRoot is null)
			
			return null;
		
		try {
			return ResolveWithKind(projectPath) is (var resolved, ResolutionKind.SolutionSet) ? manager.SolutionSetContext(resolved) : null;
		}
		catch(Exception ex) when(ex is not OutOfMemoryException and not OperationCanceledException) {
			return null;
		}
	}
	
	/// <summary>Whether <paramref name="projectPath"/> names the root of the session's solution set.</summary>
	public bool IsSolutionSet(string projectPath)
		=> SolutionSetContext(projectPath) is not null
	;
	
	/// <summary>The solutions of the session's solution set as they are on disk now; empty without a set.</summary>
	public string[] SolutionSetMembers()
		=> manager.SolutionSetMembers()
	;
	
	/// <summary>The solutions of the session's solution set whose workspace is loaded now.</summary>
	public string[] LoadedSetMembers()
		=> manager.LoadedSetMembers()
	;
	
	/// <summary>The project files a solution of the set lists, by its solution file alone.</summary>
	public string[] ProjectsListedBy(string solutionPath)
		=> manager.ProjectsListedBy(solutionPath)
	;
	
	/// <summary>The solution above a project file that does not hold it, so that the project is a workspace of its own (#693); else null.</summary>
	public string? SolutionAboveWithout(string projectFile)
		=> manager.SolutionAboveWithout(projectFile)
	;
	
	/// <summary>Whether the loaded workspace of a solution holds a project file.</summary>
	public bool Holds(string solutionPath, string projectFile)
		=> manager.Holds(solutionPath, projectFile)
	;
	
	/// <summary>A solution to search without the workspace cache paying for it; see <see cref="WorkspaceManager.Borrow"/>.</summary>
	public WorkspaceManager.Borrowed Borrow(string solutionPath)
		=> manager.Borrow(solutionPath)
	;
	
	/// <summary>The root of the session's solution set, or <see langword="null"/>.</summary>
	public string? SolutionSetRoot
		=> manager.SolutionSetRoot
	;
	
	/// <summary>Whether the workspace of a solution file is loaded, without loading it.</summary>
	public bool IsLoaded(string solutionPath)
		=> manager.IsLoaded(solutionPath)
	;
	
	/// <summary>
	///     Returns true when the resolved workspace is an AdhocWorkspace (no .csproj found).
	///     Tools use this to attach a caution to success responses.
	/// </summary>
	public bool IsAdhoc(string projectPath)
	{
		var (_, isMSBuild, _) = GetWorkspaceInfo(projectPath);
		
		return !isMSBuild;
	}
	
	/// <summary>
	///     Returns the <see cref="SecurityBoundary"/> for the workspace, creating it if the workspace
	///     is not yet loaded. Use to validate file paths before accessing files outside the normal
	///     tool flow.
	/// </summary>
	public SecurityBoundary GetSecurityBoundary(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.GetSecurityBoundary(resolved);
	}
	
	/// <summary>
	///     Applies an updated solution and writes changed documents to disk (MSBuild only).
	///     Prefer this over direct file I/O + <see cref="InvalidateFile"/> when the caller
	///     already holds the updated <see cref="Solution"/> in memory.
	/// </summary>
	public bool ApplyChanges(string projectPath, Solution newSolution)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		return manager.ApplyChanges(resolved, newSolution);
	}
	
	
	/// <summary>
	///     Takes in what changed on disk in the workspace serving <paramref name="projectPath"/>,
	///     for a call that is about to compile (#647).
	/// </summary>
	public void CatchUpWithDisk(string projectPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		manager.CatchUp(resolved);
	}
	
	
	/// <summary>Flags a full reload of the workspace serving <paramref name="projectPath"/> (#399).</summary>
	public void RequestReload(string projectPath, string reason)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		manager.RequestReload(resolved, reason);
		paginationCache.InvalidateAll();
	}
	

	/// <summary>
	///     After the server wrote the project's config file (#545): every cached config is read
	///     again at its next use, the default workspace is looked for again, and no page kept
	///     under the old rules is served.
	/// </summary>
	public void ConfigChanged()
	{
		ProjectConfig.Forget();
		manager.ForgetDefault();
		paginationCache.InvalidateAll();
	}
	
	/// <summary>
	///     Unloads every workspace (#554) and the pages kept from them. Returns the paths the
	///     workspaces were loaded from.
	/// </summary>
	public string[] UnloadAll()
	{
		// A reload is how a changed configuration or property of the project's file comes to
		// apply (#603), and a workspace keeps what it is loaded under for good. The cached file
		// is compared with the disk only once a second, so an edit followed at once by the
		// reload would give the next load the settings from before the edit.
		ProjectConfig.Forget();
		
		var unloaded = manager.UnloadAll();
		
		paginationCache.InvalidateAll();
		
		return unloaded;
	}
	

	/// <summary>
	///     Invalidates the cached compilation for a file after edits.
	///     Tools that modify files should call this to ensure fresh diagnostics on subsequent queries.
	/// </summary>
	public void InvalidateFile(string projectPath, string fullPath)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		manager.InvalidateFile(resolved, fullPath);
		paginationCache.InvalidateAll();
	}
	
	/// <summary>
	///     Writes a text change to a tracked text document via the workspace-managed path.
	///     For MSBuild-tracked files: single write via TryApplyChanges (ApplyChangesToDisk).
	///     For untracked/Adhoc: FileWriter write with per-file FSW suppression, then InvalidateFile.
	/// </summary>
	public async Task ApplyTextChange(string projectPath, string fullPath, SourceText text)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		if(!manager.TryApplyTextChange(resolved, fullPath, text))
			await manager.WriteAndInvalidate(resolved, fullPath,
				() => FileWriter.WriteAllTextAsync(fullPath, text.ToString(), text.Encoding ?? FileWriter.Utf8NoBom));
		
		paginationCache.InvalidateAll();
	}
	
	/// <summary>
	///     Writes to a file with per-file FSW suppression and syncs the workspace in-memory state.
	///     Use for .cs files where callers manage the write (e.g. atomic tmp→rename).
	/// </summary>
	public Task WriteAndInvalidate(string projectPath, string fullPath, Func<Task> write)
	=> WriteAndInvalidate(projectPath, fullPath, null, write);
	
	public Task WriteAndInvalidate(string projectPath, string fullPath, string? movedFromPath, Func<Task> write)
	{
		var (resolved, _) = ResolveWithKind(projectPath);
		
		paginationCache.InvalidateAll();
		
		return manager.WriteAndInvalidate(resolved, fullPath, movedFromPath, write);
	}
}
