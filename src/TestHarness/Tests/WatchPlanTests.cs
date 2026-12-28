using System.Text.Json.Nodes;

/// <summary>
///     Covers the two fallback shapes of <c>WatchPlanner.Plan</c> (#313), which no test or run had
///     ever reached. The planner first splits the whole root around the directories no build reads
///     (<c>root</c>); when that takes more than 32 watchers it watches only the project directories,
///     their ancestors and the root, the last two without recursion (<c>projects</c>); when that is
///     over 32 as well, one recursive watcher on the root (<c>fallback</c>). The shape is said in the
///     server's log (<c>Watch — N/M watch root(s) live (shape) … root</c>), and what a shape watches is
///     seen through <c>reload_pending</c> after a write made by the harness, not by a tool: a tool's
///     write reaches the workspace without the watcher.
///     <para>
///         Fixture P is a solution at its root with one project in <c>src/App</c>, and 33 package
///         directories beside it, each with a <c>node_modules</c>: splitting the root around them
///         takes a watcher for every one of them, while the project directory alone has nothing to
///         split. Fixture F is one project at its own root with the 33 package directories inside
///         it, so the project directory overflows as well and only the fallback is left.
///     </para>
///     <para>
///         Not tested, on purpose: that a props file outside the project directories and their
///         ancestors goes unseen in the <c>projects</c> shape. That is the shape's documented cost,
///         and a test would hold the gap in place.
///     </para>
/// </summary>
static partial class WatchPlanTests
{
	// One more than WatchPlanner.MaxRoots: each such directory is a watcher of its own in a split.
	const int Packages = 33;
	
	/// <param name="ctx">The harness server.</param>
	/// <param name="serverLogDir">The directory of the harness server's log.</param>
	/// <param name="serverLogGlob">The file name pattern of the harness server's log.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx, string serverLogDir, string serverLogGlob)
	{
		var projects = TestFixtures.NewAdhocDir("WatchProjects");
		var fallback = TestFixtures.NewMsBuildProject("WatchFallback");
		
		var solution = projects.PathOf("WatchProjects.slnx");
		
		projects.Write("WatchProjects.slnx", "<Solution>\n  <Project Path=\"src/App/App.csproj\" />\n</Solution>\n");
		projects.Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		projects.Write("src/App/Probe.cs", "class ProjectsProbe { }\n");
		projects.Write("src/Directory.Build.props", "<Project>\n</Project>\n");
		
		fallback.Write("Probe.cs", "class FallbackProbe { }\n");
		
		for(var i = 1; i <= Packages; i++) {
			
			projects.Write($"pkgs/p{i:00}/node_modules/index.js", "module.exports = 1;\n");
			fallback.Write($"pkgs/p{i:00}/node_modules/index.js", "module.exports = 1;\n");
		}
		
		// Null means the probe itself failed. reload_pending is omitted from the JSON when false.
		async Task<bool?> ReloadPendingAsync(string projectPath)
		{
			var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath });
			
			return drift?["drifted"] is null ? null : drift["reload_pending"]?.GetValue<bool>() ?? false;
		}
		
		// Services a pending reload and waits for the flag to clear, as Ignored Directories does.
		async Task<bool> SettleAsync(string projectPath)
		{
			var deadline = DateTime.UtcNow.AddSeconds(15);
			
			while(DateTime.UtcNow < deadline) {
				
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath, take = 0, severity = "errors" });
				
				if(await ReloadPendingAsync(projectPath) == false)
					
					return true;
				
				await Task.Delay(250);
			}
			
			return false;
		}
		
		// The watchers start on a background thread after the load, and events are debounced for
		// 300 ms, so a flag is never immediate.
		async Task<bool> BecomesPendingAsync(string projectPath)
		{
			var deadline = DateTime.UtcNow.AddSeconds(10);
			
			while(DateTime.UtcNow < deadline) {
				
				if(await ReloadPendingAsync(projectPath) == true)
					
					return true;
				
				await Task.Delay(200);
			}
			
			return false;
		}
		
		// The messages of the log's watch lines for one fixture, found by its directory's name: a
		// path in a log line is JSON, its separators escaped.
		string[] WatchLines(FixtureProject fx) => WatchLinesOf(serverLogDir, serverLogGlob, fx);
		
		// The start line is written once the background start is over, which is after the load
		// answered: polled for, rather than read once.
		async Task<(bool Pass, string Message)> ShapeIsAsync(FixtureProject fx, string shape)
		{
			var deadline = DateTime.UtcNow.AddSeconds(15);
			
			string[] said = [];
			
			while(DateTime.UtcNow < deadline) {
				
				said = WatchLines(fx);
				
				if(said.Any(line => line.Contains("live (", StringComparison.Ordinal)))
					break;
				
				await Task.Delay(250);
			}
			
			var started = said.Where(line => line.Contains("live (", StringComparison.Ordinal)).ToArray();
			
			if(started.Length == 0)
				
				return (false, $"FAIL  (no watch start logged for the fixture within 15 s; its watch lines: {string.Join(" | ", said)})");
			
			return started.All(line => line.Contains($"live ({shape})", StringComparison.Ordinal))
				? (true, $"PASS  ({started[^1]})")
				: (false, $"FAIL  (expected the {shape} shape, the log says: {string.Join(" | ", started)})");
		}
		
		await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
		await fallback.WarmAsync(ctx);
		
		var tests = new List<TestCase> {
			
			new("watch plans: a root too big to split is watched by its projects", () => ShapeIsAsync(projects, "projects")),
			
			// A source file in a project directory, which the shape watches recursively. Written
			// by the harness, so only a watcher can tell the server. This is also the test after
			// which the watchers are known to be live.
			new("watch plans: projects shape: a new .cs in a project directory flags a reload", async () =>
			{
				if(!await SettleAsync(solution))
					
					return (false, "FAIL  (precondition: reload_pending never cleared)");
				
				projects.Write("src/App/Added.cs", "class ProjectsAdded { }\n");
				
				return await BecomesPendingAsync(solution)
					? (true, "PASS  (reload_pending after src/App/Added.cs was written)")
					: (false, $"FAIL  (reload_pending stayed false for 10 s; watch lines: {string.Join(" | ", WatchLines(projects))})");
			}),
			
			// The risky part of the shape: an evaluation input above the project. The directory
			// above it is watched for its own files alone, and a props file there is what MSBuild
			// imports into every project below it.
			new("watch plans: projects shape: an edit of Directory.Build.props above the project flags a reload", async () =>
			{
				if(!await SettleAsync(solution))
					
					return (false, "FAIL  (precondition: reload_pending never cleared)");
				
				projects.Write("src/Directory.Build.props", "<Project>\n  <!-- edited -->\n</Project>\n");
				
				return await BecomesPendingAsync(solution)
					? (true, "PASS  (reload_pending after src/Directory.Build.props was edited)")
					: (false, $"FAIL  (reload_pending stayed false for 10 s; watch lines: {string.Join(" | ", WatchLines(projects))})");
			}),
			
			new("watch plans: a project too big to split is watched by one recursive watcher", () => ShapeIsAsync(fallback, "fallback")),
			
			// A skipped directory that appears asks for a new split (#312), and here there is none
			// to be had: the planner answers with the one recursive watcher again. Taken for a
			// change, every directory an install makes would walk the whole tree once more. So the
			// server looks once and then not again before the next reload: one line in the log
			// after two directories that came further apart than the second it collects them for.
			new("watch plans: fallback shape: a node_modules that appears is looked at once and changes nothing", async () =>
			{
				if(!await SettleAsync(fallback.Csproj!))
					
					return (false, "FAIL  (precondition: reload_pending never cleared)");
				
				int Looked() => WatchLines(fallback).Count(line => line.Contains("the watchers stay as they are", StringComparison.Ordinal));
				
				Directory.CreateDirectory(fallback.PathOf("late/one/node_modules/pkg"));
				
				var deadline = DateTime.UtcNow.AddSeconds(15);
				
				while(Looked() == 0 && DateTime.UtcNow < deadline)
					await Task.Delay(200);
				
				Directory.CreateDirectory(fallback.PathOf("late/two/node_modules/pkg"));
				await Task.Delay(2500);
				
				return Looked() == 1
					? (true, "PASS")
					: (false, $"FAIL  (looked {Looked()} time(s), expected 1; watch lines: {string.Join(" | ", WatchLines(fallback))})");
			}),
			
			new("watch plans: fallback shape: a new .cs flags a reload", async () =>
			{
				if(!await SettleAsync(fallback.Csproj!))
					
					return (false, "FAIL  (precondition: reload_pending never cleared)");
				
				fallback.Write("Added.cs", "class FallbackAdded { }\n");
				
				return await BecomesPendingAsync(fallback.Csproj!)
					? (true, "PASS  (reload_pending after Added.cs was written)")
					: (false, $"FAIL  (reload_pending stayed false for 10 s; watch lines: {string.Join(" | ", WatchLines(fallback))})");
			}),
			
			// The one shape in which a change under node_modules reaches the server at all: the
			// recursive watcher reports it, and the server has to drop it. In the other shapes the
			// directory is not watched, and the same check would pass whatever the server did. The
			// drop is the rule, not a gap: node_modules is one of the directories the server takes
			// for never a compilation input (#309), although a plain SDK project would compile a
			// source file there.
			// After the test above, which shows the watcher is live; 1.5 s is the 300 ms debounce
			// several times over.
			new("watch plans: fallback shape: a new .cs under node_modules does not flag a reload", async () =>
			{
				if(!await SettleAsync(fallback.Csproj!))
					
					return (false, "FAIL  (precondition: reload_pending never cleared)");
				
				fallback.Write("pkgs/p01/node_modules/Stray.cs", "class FallbackStray { }\n");
				
				await Task.Delay(1500);
				
				var pending = await ReloadPendingAsync(fallback.Csproj!);
				
				return pending == false
					? (true, "PASS  (no reload flagged)")
					: (false, $"FAIL  (expected reload_pending false, got {pending?.ToString() ?? "no result"})");
			}),
		};
		
		var late = await BuildLateAsync(ctx);
		
		tests.AddRange(late.Tests);
		
		return new TestGroup($"Watch Plans ({tests.Count} tests)", tests, Teardown: async () =>
		{
			await late.TeardownAsync();
			
			await SettleAsync(solution);
			await SettleAsync(fallback.Csproj!);
			
			projects.Dispose();
			fallback.Dispose();
		});
	}
}
