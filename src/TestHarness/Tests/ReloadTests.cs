using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
///     <c>roslyn_reload</c> is the remedy the hints of the diagnostics, drift, build and reload paths name
///     for a workspace that loaded badly (#554). It took the place of a tool that ended the server process:
///     Claude Code does not start a stdio server again when it exits, so an agent that followed a hint lost
///     every tool. What the harness can check is the contract that replaced the exit: the tool answers with
///     the workspaces it unloaded, the process is the same one afterwards, and the next call loads from
///     disk again, as a first load and not from anything kept. That a client keeps its tools follows from
///     the process staying, and is not something a harness can see. Nothing is mocked: each test starts a
///     real server of its own on a throwaway project, so the log read is that server's alone and the
///     harness's own server keeps its workspaces.
/// </summary>
static class ReloadTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx     = TestFixtures.NewMsBuildProject("Reload", targetFrameworks: "net10.0");
		var logDir = Path.Combine(TestFixtures.TempRoot, "logs");
		
		// Three lines that match one pattern, so a search of one hit a page has a second page to ask for.
		fx.Write("Probe.cs", "class Probe\n{\n\tint probeOne;\n\tint probeTwo;\n\tint probeThree;\n}\n");
		
		async Task<(bool pass, string msg)> WithServerAsync(string stem, Func<TestContext, string, Task<string?>> body)
		{
			var sw      = Stopwatch.StartNew();
			var logStem = $"{stem}-{Guid.NewGuid():N}";
			var (process, server) = await DefaultWorkspaceTests.StartServerLoggingToAsync(ctx, fx.Dir, Path.Combine(logDir, $"{logStem}.log"));
			
			try {
				
				if(server is null)
					
					return (false, "FAIL  (server did not answer initialize)");
				
				var failure = await body(server, logStem);
				
				return failure is null
					? (true,  $"PASS  [{sw.ElapsedMilliseconds}ms]")
					: (false, $"FAIL  ({failure}) [{sw.ElapsedMilliseconds}ms]");
			}
			finally {
				await DefaultWorkspaceTests.StopServerAsync(process, server);
			}
		}
		
		// How often the server's log says it started a load. A load of an unrestored fixture may be
		// tried twice, so the tests compare counts and never expect a number.
		int Loads(string logStem) => Logged(logStem, "Loading project: ") + Logged(logStem, "Loading solution: ");
		
		int Logged(string logStem, string text)
			=> ServerLog.TryRead(logDir, $"{logStem}.*.log*", 1, out var lines, out _)
				? lines.Count(line => line.Contains(text, StringComparison.Ordinal))
				: 0
		;
		
		// The file is written while no workspace is loaded and nothing watches the directory: only a
		// load that reads the disk finds it. The outline of a file the workspace does not hold is an
		// error, which is what a workspace kept across the reload would answer.
		Task<(bool pass, string msg)> RunReload() => WithServerAsync("reload", async (server, logStem) =>
		{
			var firstPid = (await server.CallToolJsonAsync("roslyn_info", new { }))?["pid"]?.GetValue<int>();
			
			// Without a projectPath: the server's root is the fixture, so its default workspace is
			// looked up here, and has to be looked up again after the reload.
			await server.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = "Probe.cs" });
			
			var loadsBefore    = Loads(logStem);
			var defaultsBefore = Logged(logStem, "Default workspace: ");
			var heldBefore     = (await server.CallToolJsonAsync("roslyn_info", new { }))?["workspaces"]?.AsArray().Count ?? 0;
			
			if(loadsBefore == 0 || defaultsBefore == 0 || heldBefore != 1)
				
				return $"before the reload the log shows {loadsBefore} load(s) and {defaultsBefore} default workspace(s), and roslyn_info lists {heldBefore} workspace(s): expected one of each";
			
			var reload   = await server.CallToolJsonAsync("roslyn_reload", new { });
			var unloaded = reload?["unloaded"]?.AsArray();
			
			if(unloaded is not { Count: 1 })
				
				return $"roslyn_reload answered {reload?.ToJsonString() ?? "nothing"}, expected one unloaded workspace";
			
			fx.Write("Extra.cs", "class Extra { }\n");
			
			var after     = await server.CallToolJsonAsync("roslyn_info", new { });
			var secondPid = after?["pid"]?.GetValue<int>();
			
			if(firstPid is null || secondPid != firstPid)
				
				return $"pid {firstPid?.ToString() ?? "unknown"} before the reload, {secondPid?.ToString() ?? "no answer"} after: the process must stay";
			
			if((after?["workspaces"]?.AsArray().Count ?? 0) != 0)
				
				return $"roslyn_info still lists a workspace right after the reload: {after?["workspaces"]?.ToJsonString()}";
			
			var outline = await server.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = "Extra.cs" });
			
			if(outline?["error"] is not null || outline?.ToJsonString().Contains("Extra", StringComparison.Ordinal) != true)
				
				return $"a file written while nothing was loaded is not in the workspace loaded next: {outline?.ToJsonString() ?? "nothing"}";
			
			var loadsAfter    = Loads(logStem);
			var defaultsAfter = Logged(logStem, "Default workspace: ");
			
			if(defaultsAfter <= defaultsBefore)
				
				return $"the default workspace was looked up {defaultsBefore} time(s) before the reload and {defaultsAfter} after the next call: it was not looked up again";
			
			return loadsAfter > loadsBefore
				? null
				: $"the log shows {loadsBefore} load(s) before the reload and {loadsAfter} after the next call: the workspace was not loaded again";
		});
		
		// A page token from before the reload names a result that is gone. It carries its position,
		// so the query runs again from there: the second page, and no error. The second page alone
		// would also come from a result that was kept, so the log has to say it was not: MISS is
		// the tag of a token whose result was gone, and the only call that can have it here.
		Task<(bool pass, string msg)> RunPageToken() => WithServerAsync("reload-page", async (server, logStem) =>
		{
			var search = new { projectPath = fx.Csproj, pattern = "int probe", take = 1 };
			var first  = await server.CallToolJsonAsync("roslyn_search_files", search);
			var token  = first?["page_token"]?.GetValue<string>();
			
			if(token is null)
				
				return $"the search answered no page token: {first?.ToJsonString() ?? "nothing"}";
			
			await server.CallToolJsonAsync("roslyn_reload", new { });
			
			var second = await server.CallToolJsonAsync("roslyn_search_files", new { projectPath = fx.Csproj, pattern = "int probe", page_token = token });
			
			if(second?["error"] is not null || FirstLine(second) is not { } line || line == FirstLine(first))
				
				return $"the page token of before the reload answered {second?.ToJsonString() ?? "nothing"}, expected the second hit";
			
			return Logged(logStem, "\"cache_tag\":\"MISS\"") == 1
				? null
				: "the second page was not logged as a MISS: it was cut from a result the reload should have dropped";
		});
		
		Task<(bool pass, string msg)> RunNothingLoaded() => WithServerAsync("reload-empty", async (server, _) =>
		{
			var reload = await server.CallToolJsonAsync("roslyn_reload", new { });
			
			return reload?["unloaded"]?.AsArray() is { Count: 0 } && reload["error"] is null
				? null
				: $"roslyn_reload with nothing loaded answered {reload?.ToJsonString() ?? "nothing"}";
		});
		
		List<TestCase> tests = [
			new("roslyn_reload unloads the workspace, the process stays, and the next call loads from disk again", RunReload),
			new("a page token from before a reload runs its query again from its position", RunPageToken),
			new("roslyn_reload with no workspace loaded says so and is no error", RunNothingLoaded),
		];
		
		return new TestGroup($"Reload ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
	
	// The line of the first hit of a search answer.
	static int? FirstLine(JsonNode? answer)
		=> answer?["files"]?[0]?["in"]?[0]?["matches"]?[0]?["line"]?.GetValue<int>()
	;
}
