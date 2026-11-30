using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
///     One search across the solutions of a set that hold a symbol's project (#555). "Who uses
///     this type, everywhere?" was one <c>roslyn_find_references</c> per solution, each a load,
///     and the agent did not know which solutions to ask.
///     <para>
///         The fixture is a root of five solutions around one shared project,
///         <c>Shared/Lib/Lib.csproj</c>, each consumer standing for one way a solution can relate
///         to it:
///     </para>
///     <list type="bullet">
///         <item><c>Shared</c> declares <c>Tool</c> and <c>IContract</c> and uses both itself.</item>
///         <item><c>One</c> lists the project in its solution file and uses both. It has five projects more, so that its load takes a while.</item>
///         <item>
///             <c>Two</c> does not list it and its project file does not name it: the reference
///             is in <c>build/Common.props</c>, which the project file imports. It uses
///             <c>Tool</c> and not <c>IContract</c>.
///         </item>
///         <item><c>Three</c> references the project and uses nothing of it.</item>
///         <item><c>Four</c> has a <c>Tool</c> of its own and no reference to the project.</item>
///     </list>
///     <para>
///         The group's server keeps two workspaces (<c>ROSLYNMCP_MAX_CACHED_WORKSPACES</c>), so
///         that with <c>Shared</c> loaded one searched solution finds a free place and the next
///         does not. Nothing is mocked. The tests run in order and each builds on what the ones
///         before it loaded, so the group is run whole.
///     </para>
/// </summary>
static class AcrossSolutionsTests
{
	const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
	
	static string Referencing(string include)
		=> Project.Replace("</Project>", $"  <ItemGroup>\n    <ProjectReference Include=\"{include}\" />\n  </ItemGroup>\n</Project>");
	
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("AcrossSolutions");
		
		// Written before the server starts.
		fx.Write("Shared/Shared.slnx", "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n</Solution>\n");
		fx.Write("Shared/Lib/Lib.csproj", Project);
		fx.Write("Shared/Lib/Contract.cs", "namespace Lib;\n\npublic interface IContract\n{\n\tstring Name();\n}\n\npublic static class Tool\n{\n\tpublic static string Use() => \"lib\";\n}\n");
		fx.Write("Shared/Lib/Local.cs", "namespace Lib;\n\npublic class Local : IContract\n{\n\tpublic string Name() => Tool.Use();\n}\n");
		
		fx.Write("One/One.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n  <Project Path=\"../Shared/Lib/Lib.csproj\" />\n"
			+ string.Concat(Enumerable.Range(1, 5).Select(pad => $"  <Project Path=\"Pad{pad}/Pad{pad}.csproj\" />\n")) + "</Solution>\n");
		fx.Write("One/App/App.csproj", Referencing("../../Shared/Lib/Lib.csproj"));
		// Five projects more, of nothing: what makes the load of One reliably longer than a second,
		// which the test of the time limit stands on.
		for(var pad = 1; pad <= 5; pad++) {
			
			fx.Write($"One/Pad{pad}/Pad{pad}.csproj", Project);
			fx.Write($"One/Pad{pad}/Empty.cs", $"namespace Pad{pad};\n\npublic class Empty {{ }}\n");
		}
		
		fx.Write("One/App/Uses.cs", "namespace App;\n\npublic class FromOne : Lib.IContract\n{\n\tpublic string Name() => Lib.Tool.Use();\n}\n");
		
		fx.Write("Two/Two.slnx", "<Solution>\n  <Project Path=\"App2/App2.csproj\" />\n</Solution>\n");
		fx.Write("Two/build/Common.props", "<Project>\n  <ItemGroup>\n    <ProjectReference Include=\"$(MSBuildThisFileDirectory)../../Shared/Lib/Lib.csproj\" />\n  </ItemGroup>\n</Project>\n");
		fx.Write("Two/App2/App2.csproj", Project.Replace("</Project>", "  <Import Project=\"../build/Common.props\" />\n</Project>"));
		fx.Write("Two/App2/Uses.cs", "namespace App2;\n\npublic class FromTwo\n{\n\tpublic string Go() => Lib.Tool.Use();\n}\n");
		
		fx.Write("Three/Three.slnx", "<Solution>\n  <Project Path=\"App3/App3.csproj\" />\n</Solution>\n");
		fx.Write("Three/App3/App3.csproj", Referencing("../../Shared/Lib/Lib.csproj"));
		fx.Write("Three/App3/Idle.cs", "namespace App3;\n\npublic class Idle { }\n");
		
		fx.Write("Four/Four.slnx", "<Solution>\n  <Project Path=\"App4/App4.csproj\" />\n</Solution>\n");
		fx.Write("Four/App4/App4.csproj", Project);
		fx.Write("Four/App4/Own.cs", "namespace App4;\n\npublic static class Tool\n{\n\tpublic static string Use() => \"own\";\n}\n\npublic class FromFour\n{\n\tpublic string Go() => Tool.Use();\n}\n");
		
		var logPath = Path.Combine(TestFixtures.TempRoot, "logs", $"across-{Guid.NewGuid():N}.log");
		
		var (process, server) = await DefaultWorkspaceTests.StartServerLoggingToAsync(ctx, fx.Dir, logPath,
			new Dictionary<string, string> { ["ROSLYNMCP_MAX_CACHED_WORKSPACES"] = "2" });
		
		Task<JsonNode?> Call(string tool, object args) => server!.CallToolJsonAsync(tool, args);
		
		static (bool pass, string msg) Verdict(bool pass, string detail, Stopwatch sw)
			=> (pass, pass ? $"PASS  [{sw.ElapsedMilliseconds}ms]" : $"FAIL  ({detail}) [{sw.ElapsedMilliseconds}ms]");
		
		static string Slashed(string? path) => (path ?? "").Replace('\\', '/');
		
		// Which solutions of the set the server holds now, as roslyn_info says it.
		async Task<string[]> LoadedAsync()
		{
			var info = await Call("roslyn_info", new { });
			
			return [..(info?["default_workspace"]?["solutions"]?.AsArray() ?? [])
				.Where(member => member?["loaded"]?.GetValue<bool>() == true)
				.Select(member => Slashed(member?["path"]?.GetValue<string>()))
				.Order()];
		}
		
		static string[] FilesOf(JsonNode? answer, string list)
			=> [..(answer?[list]?.AsArray() ?? []).Select(group => Slashed(group?["file"]?.GetValue<string>()))];
		
		// What the answer's report says about one solution.
		static JsonNode? ReportOf(JsonNode? answer, string solution)
			=> answer?["solutions"]?.AsArray().FirstOrDefault(entry => Slashed(entry?["solution"]?.GetValue<string>()) == solution);
		
		static string StateOf(JsonNode? answer, string solution) => ReportOf(answer, solution)?["state"]?.GetValue<string>() ?? "(absent)";
		
		List<TestCase> tests = [
			
			// The search of one solution stays what it was, and its caution must now name the way
			// to go on: before, it named the other solutions and left the agent one call each.
			// Asked through Shared, which is thereby the one loaded solution of the tests below.
			new("across solutions: without the switch one solution is searched, and the caution names the switch", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_find_references", new { symbolName = "Tool", projectPath = "Shared/Shared.slnx" });
				var files  = FilesOf(answer, "references");
				
				return Verdict(files.SequenceEqual(["Lib/Local.cs"]) && answer?["solutions"] is null
					&& (answer?["_caution"]?.GetValue<string>() ?? "").Contains("allSolutions: true"),
					$"expected the one reference in Shared, no solutions[] and a caution naming allSolutions; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// The search itself. Expected, each for the reason the fixture gives it:
			//   - three lines, one per file: the line in the shared project is seen from all three
			//     solutions searched and must be listed once;
			//   - Two is found although neither its solution file nor its project file names the
			//     project: only the props file it imports does;
			//   - Three holds the project and never writes the name, so it is not loaded;
			//   - Four writes the name and has nothing to do with the project, so it is not loaded
			//     either, and is told how to be searched;
			//   - a file of a consumer names the solution it was seen from, the shared file none.
			new("across solutions: the references of every solution that holds the project, each place once", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_find_references", new { symbolName = "Tool", allSolutions = true });
				var files  = FilesOf(answer, "references");
				
				JsonNode? Group(string file) => answer?["references"]?.AsArray().FirstOrDefault(group => Slashed(group?["file"]?.GetValue<string>()) == file);
				
				var seenFromOne = Group("One/App/Uses.cs")?["solutions"]?.AsArray().Select(solution => Slashed(solution?.GetValue<string>())).ToArray() ?? [];
				
				return Verdict(
					files.SequenceEqual(["One/App/Uses.cs", "Shared/Lib/Local.cs", "Two/App2/Uses.cs"])
					&& answer?["total_references"]?.GetValue<int>() == 3
					&& StateOf(answer, "Shared/Shared.slnx") == "searched" && StateOf(answer, "One/One.slnx") == "searched" && StateOf(answer, "Two/Two.slnx") == "searched"
					&& StateOf(answer, "Three/Three.slnx") == "skipped" && (ReportOf(answer, "Three/Three.slnx")?["reason"]?.GetValue<string>() ?? "").Contains("no source file")
					&& StateOf(answer, "Four/Four.slnx") == "skipped" && (ReportOf(answer, "Four/Four.slnx")?["reason"]?.GetValue<string>() ?? "").Contains("projectPath")
					&& seenFromOne.SequenceEqual(["One/One.slnx"]) && Group("Shared/Lib/Local.cs")?["solutions"] is null,
					$"expected three files, Shared, One and Two searched, Three and Four skipped with their reasons; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// What the search cost the cache. The server keeps two workspaces and held Shared: One
			// found the free place and must be kept, so that a search cut short gets further when
			// asked again; Two found none and must be gone again, and Shared, which the session
			// works in, must not have been pushed out for either.
			new("across solutions: a solution loaded for the search is kept where there is room, and pushes nothing out", async () => {
				
				var sw     = Stopwatch.StartNew();
				var loaded = await LoadedAsync();
				
				return Verdict(loaded.SequenceEqual(["One/One.slnx", "Shared/Shared.slnx"]),
					$"expected One and Shared loaded and Two unloaded again; loaded: {string.Join(", ", loaded)}", sw);
			}),
			
			// The report must say the same, per solution: an agent reads there why the second call
			// is quicker, and that Two costs a load each time.
			new("across solutions: the report says which solutions were loaded for the search, and what became of them", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_find_callers", new { symbolName = "Use", containingType = "Tool", allSolutions = true });
				var files  = FilesOf(answer, "callers");
				
				return Verdict(
					files.SequenceEqual(["One/App/Uses.cs", "Shared/Lib/Local.cs", "Two/App2/Uses.cs"])
					&& ReportOf(answer, "One/One.slnx")?["loaded"] is null
					&& (ReportOf(answer, "Two/Two.slnx")?["loaded"]?.GetValue<string>() ?? "").Contains("unloaded again")
					&& ReportOf(answer, "Two/Two.slnx")?["found"]?.GetValue<int>() == 2,
					$"expected the callers of three files, One already loaded and Two loaded and unloaded again with two found; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Implementations go the same way, and the name decides which solutions are loaded:
			// Two uses Tool and never writes IContract, so for this symbol it is skipped where it
			// was searched for the other.
			new("across solutions: implementations are found in the solutions that write the name", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_find_implementations", new { symbolName = "IContract", allSolutions = true });
				
				string[] names = [..(answer?["implementations"]?.AsArray() ?? []).Select(entry => entry?["name"]?.GetValue<string>() ?? "")];
				
				return Verdict(names.SequenceEqual(["App.FromOne", "Lib.Local"]) && StateOf(answer, "One/One.slnx") == "searched" && StateOf(answer, "Two/Two.slnx") == "skipped",
					$"expected App.FromOne and Lib.Local, One searched and Two skipped; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// A search that takes minutes must not look like a call that hangs. A client that asks
			// for progress (a progressToken on the request) gets a notification per solution
			// before the answer. Sent as a raw request: the harness's own call has no token.
			new("across solutions: a client that asks for progress is told per solution", async () => {
				
				var sw    = Stopwatch.StartNew();
				var id    = server!.NextId();
				var notes = new List<string>();
				
				await server.SendAsync(new {
					jsonrpc = "2.0", id, method = "tools/call",
					@params = new { name = "roslyn_find_references", arguments = new { symbolName = "Tool", allSolutions = true }, _meta = new { progressToken = "across-1" } },
				});
				
				JsonNode? answer = null;
				
				for(var read = 0; read < 50 && answer is null; read++) {
					
					if(await server.ReceiveAsync() is not { } message)
						break;
					
					if(message["method"]?.GetValue<string>() == "notifications/progress")
						notes.Add(message["params"]?["message"]?.GetValue<string>() ?? "");
					else if(message["id"] is not null)
						answer = message;
				}
				
				return Verdict(answer?["result"] is not null && notes.Any(note => Slashed(note).Contains("One/One.slnx")) && notes.Any(note => Slashed(note).Contains("Two/Two.slnx")),
					$"expected a progress notification naming One and one naming Two before the answer; notifications: [{string.Join(" | ", notes)}], answer {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// The time limit. After a reload nothing is loaded, so both consumers are loads, and
			// the load of One, with its six projects, is longer than the second the call allows.
			// One was started, so it must be finished and searched; Two must not be started, and
			// the answer must say that it was not reached and still hold what One found.
			new("across solutions: when the time runs out the rest is named as not reached", async () => {
				
				var sw = Stopwatch.StartNew();
				
				await Call("roslyn_reload", new { });
				
				var answer = await Call("roslyn_find_references", new { symbolName = "Tool", projectPath = "Shared/Shared.slnx", allSolutions = true, maxSeconds = 1 });
				var files  = FilesOf(answer, "references");
				
				return Verdict(StateOf(answer, "One/One.slnx") == "searched" && StateOf(answer, "Two/Two.slnx") == "not reached"
					&& files.Contains("One/App/Uses.cs") && !files.Contains("Two/App2/Uses.cs"),
					$"expected One searched and Two not reached; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Outside a set there is nothing to go on to. The switch must not fail the call or
			// change its answer: the one workspace is searched and the caution says why no more.
			new("across solutions: with a single solution the switch changes nothing but a note", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await ctx.CallToolJsonAsync("roslyn_find_references", new { symbolName = "SolutionSearched", allSolutions = true, take = 1 });
				
				return Verdict(answer?["solutions"] is null && answer?["total_references"]?.GetValue<int>() > 0
					&& (answer?["_caution"]?.GetValue<string>() ?? "").Contains("single workspace"),
					$"expected the references of the one workspace and a caution saying so; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
		];
		
		if(server is null)
			tests = [new("across solutions: the server starts", () => Task.FromResult((false, "FAIL  (the server did not answer initialize)")))];
		
		return new TestGroup($"Search Across Solutions ({tests.Count} tests)", tests, Teardown: async () => {
			
			await DefaultWorkspaceTests.StopServerAsync(process, server);
			
			fx.Dispose();
		});
	}
}
