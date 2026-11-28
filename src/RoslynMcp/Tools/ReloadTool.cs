using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     Unloads every workspace so that the next call loads it from disk: the remedy the hints of the
///     diagnostics, drift, build and reload paths name for a workspace that loaded badly and that no
///     reload repaired. It took the place of a tool that ended the server process and left the restart
///     to the client (#554). Claude Code does not start a stdio server again when it exits: an agent
///     that followed a hint lost every tool of the server until the user reconnected it by hand, and a
///     call made into the exit was answered by a new process and the tools were withdrawn all the same.
///     A remedy an agent is sent to must not depend on what a client does with a closed pipe, so the
///     process stays. What only a new process gives (another MSBuild, watcher instances the runtime
///     leaked) is the user's to do from the client, and the texts that mean it say so.
/// </summary>
[McpServerToolType]
internal sealed class ReloadTool : RoslynMcpTool
{
	public ReloadTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache)
		: base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_reload", Title = "Reload Workspaces", OpenWorld = false, ReadOnly = false, Destructive = false, Idempotent = true)]
	[Description(
		"Unloads every workspace the server holds; the next call that needs one loads it from disk, as a server that has just started would. " +
		"Use when a workspace loaded badly and did not recover by itself — roslyn_check_drift reports workspace_healthy false or reload_pending " +
		"that does not clear, or roslyn_get_diagnostics reports phantom errors that a real build does not. " +
		"Returns the workspaces that were unloaded (unloaded: the solution, project or directory each was loaded from). " +
		"Nothing has to be waited for and the server keeps running: the next call simply takes as long as a first load. " +
		"Files on disk are not touched, and a preview token from before the reload can still be applied. Page tokens re-run their query. " +
		"Not a restart of the server: its settings and the configuration file are not read again, and a new build of the server is not loaded. " +
		"For those the server is restarted from the client.")]
	public object Reload()
	{
		using var scope = BeginTool("roslyn_reload");
		
		var unloaded = workspace.UnloadAll();
		
		return unloaded.Length == 0
			? scope.Outcome("nothing loaded", new ReloadResult("No workspace was loaded. The next call loads the one it needs from disk.", unloaded))
			: scope.Outcome($"{unloaded.Length} workspace(s) unloaded", new ReloadResult(
				$"{unloaded.Length} workspace(s) unloaded. The next call that needs one loads it from disk.",
				unloaded
			) { Hint = "roslyn_check_drift loads the workspace again and reports its health." });
	}
}
