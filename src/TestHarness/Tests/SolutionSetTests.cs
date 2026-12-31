using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
///     A root that holds several solutions, each below it in a directory of its own (#501): the
///     directory a session is opened in when a product is many repositories side by side. Before,
///     such a root had no default workspace, so every call without a projectPath failed, and the
///     root named outright became an AdhocWorkspace over every source file of every solution.
///     <para>
///         The fixture is such a root: <c>Alpha/Alpha.slnx</c> one level down,
///         <c>Beta/src/Beta.slnx</c> two levels down, <c>Alpha/tools/Nested/Nested.slnx</c> below
///         another solution's directory, and <c>Gamma/Gamma.slnx</c>, which no test names a file
///         of. Beta lists Alpha's project as well, as a consumer lists a contracts project it
///         references as a project, so one project file is part of two solutions. A server of
///         the group's own is started with the root as <c>--root</c>; nothing is mocked. The
///         tests run in order and each builds on what the ones before it loaded, so the group is
///         run whole.
///     </para>
/// </summary>
static class SolutionSetTests
{
	const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
	
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fx   = TestFixtures.NewAdhocDir("SolutionSet");
		var lone = TestFixtures.NewAdhocDir("SolutionSetLone");
		
		// Written before the server starts. Greet is declared on line 5, its name at column 16.
		fx.Write("README.md", "# root\n\nGreet is mentioned here too.\n");
		fx.Write("Alpha/Alpha.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
		fx.Write("Alpha/App/App.csproj", Project);
		fx.Write("Alpha/App/Greeter.cs", "namespace App;\n\npublic class Greeter\n{\n\tpublic string Greet() => \"alpha\";\n}\n");
		fx.Write("Alpha/tools/Nested/Nested.slnx", "<Solution>\n  <Project Path=\"N/N.csproj\" />\n</Solution>\n");
		fx.Write("Alpha/tools/Nested/N/N.csproj", Project);
		fx.Write("Alpha/tools/Nested/N/Inner.cs", "namespace N;\n\npublic class Inner { }\n");
		fx.Write("Beta/src/Beta.slnx", "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n  <Project Path=\"../../Alpha/App/App.csproj\" />\n</Solution>\n");
		fx.Write("Beta/src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"../../../Alpha/App/App.csproj\" />\n  </ItemGroup>\n</Project>\n");
		fx.Write("Beta/src/Lib/Worker.cs", "namespace Lib;\n\npublic class Worker\n{\n\tpublic string Work() => new App.Greeter().Greet();\n}\n");
		fx.Write("Gamma/Gamma.slnx", "<Solution>\n  <Project Path=\"Tool/Tool.csproj\" />\n</Solution>\n");
		// Gamma consumes Alpha's project by a ProjectReference its solution file does not list (#551): only
		// Gamma's loaded workspace can say that it holds the project.
		fx.Write("Gamma/Tool/Tool.csproj", Project.Replace("</Project>", "  <ItemGroup>\n    <ProjectReference Include=\"../../Alpha/App/App.csproj\" />\n  </ItemGroup>\n</Project>"));
		fx.Write("Gamma/Tool/Tool.cs", "namespace Tool;\n\npublic class Hammer { }\n");
		
		// One name for a type in two projects that no solution shares.
		fx.Write("Alpha/tools/Nested/N/Twin.cs", "namespace N;\n\npublic class Twin { }\n");
		fx.Write("Beta/src/Lib/Twin.cs", "namespace Lib;\n\npublic class Twin { }\n");
		
		// The root as a repository of its own that ignores the repositories in it by name, which
		// must not hide them from a listing or a search of the root; and a directory no solution
		// is above, for a source file written through the root alone.
		fx.Write(".gitignore", "Alpha/\nBeta/\nGamma/\n");
		fx.Write("Loose/keep.txt", "kept\n");
		
		// A path that names a file from the root and another from Alpha's own directory (#626).
		fx.Write("Alpha/Twice626.txt", "root reading\n");
		fx.Write("Alpha/Alpha/Twice626.txt", "own reading\n");
		
		// A bare name the root also has a file of (README.md, above), which Alpha has below its own
		// directory only.
		fx.Write("Alpha/App/README.md", "# app\n");
		
		// A path whose root reading is a file outside every solution while Alpha's own reading is
		// a file of Alpha's: an overwrite writes Alpha's, as a read serves it.
		fx.Write("Docs626/Shadow626.txt", "outside\n");
		fx.Write("Alpha/Docs626/Shadow626.txt", "alpha\n");
		
		// A directory named by both readings, one of them directly in Alpha's directory.
		fx.Write("Alpha/Nest626/keep.txt", "kept\n");
		fx.Write("Alpha/Alpha/Nest626/keep.txt", "kept\n");
		
		// Five levels down, one past where solutions are looked for: no member of the set.
		fx.Write("Deep/a/b/c/d/Deep.slnx", "<Solution />\n");
		
		// The other shape: one solution below the root, which is then the default itself.
		lone.Write("Only/Only.slnx", "<Solution>\n  <Project Path=\"P/P.csproj\" />\n</Solution>\n");
		lone.Write("Only/P/P.csproj", Project);
		lone.Write("Only/P/One.cs", "namespace P;\n\npublic class One { }\n");
		
		var logDir = Path.Combine(TestFixtures.TempRoot, "logs");
		
		var (process, server)         = await DefaultWorkspaceTests.StartServerLoggingToAsync(ctx, fx.Dir, Path.Combine(logDir, $"solutionset-{Guid.NewGuid():N}.log"));
		var (loneProcess, loneServer) = await DefaultWorkspaceTests.StartServerLoggingToAsync(ctx, lone.Dir, Path.Combine(logDir, $"solutionset-lone-{Guid.NewGuid():N}.log"));
		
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
				.Select(member => Slashed(member?["path"]?.GetValue<string>()))];
		}
		
		// Every file a search or a reference answer names, with forward slashes.
		static string[] FilesOf(JsonNode? answer, string list)
			=> [..(answer?[list]?.AsArray() ?? []).Select(group => Slashed(group?["file"]?.GetValue<string>()))];
		
		List<TestCase> tests = [
			
			// The root has no solution of its own, so there is no path an omitted projectPath
			// stands for. roslyn_info must say what there is instead: the four solutions, relative
			// to the root, none of them loaded by the question. The one five levels down is not
			// among them: the search has a depth, or a root above a large tree would walk all of it.
			new("solution set: roslyn_info lists the solutions below the root, none loaded", async () => {
				
				var sw   = Stopwatch.StartNew();
				var info = (await Call("roslyn_info", new { }))?["default_workspace"];
				
				string[] members = [..(info?["solutions"]?.AsArray() ?? []).Select(member => Slashed(member?["path"]?.GetValue<string>()))];
				
				return Verdict(info?["path"] is null && info?["unavailable"] is null
					&& members.Order().SequenceEqual(new[] { "Alpha/Alpha.slnx", "Alpha/tools/Nested/Nested.slnx", "Beta/src/Beta.slnx", "Gamma/Gamma.slnx" }.Order())
					&& (await LoadedAsync()).Length == 0,
					$"expected four solutions and none loaded; got {info?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Listing, searching and reading need files and no workspace. One call must cover the
			// whole root, with paths relative to it, a hit in source under its declaration though
			// no project was loaded to parse it, and a hit in a file no solution is above. And
			// none of the three may load a solution: a search across twenty repositories that
			// loaded what it touched would take minutes and empty the cache of what is in use.
			new("solution set: list, search and read cover the whole root and load nothing", async () => {
				
				var sw     = Stopwatch.StartNew();
				var listed = await Call("roslyn_list_files", new { pattern = "**/*.cs" });
				var found  = await Call("roslyn_search_files", new { pattern = "Greet", filePattern = "*" });
				var source = await Call("roslyn_search_files", new { pattern = "Greet\\(" });
				var read   = await Call("roslyn_read_file", new { filePath = "Alpha/App/Greeter.cs" });
				
				string[] files  = [..(listed?["files"]?.AsArray() ?? []).Select(file => Slashed(file?.GetValue<string>()))];
				var      hits   = FilesOf(found, "files");
				var      inCode = source?["files"]?.AsArray().FirstOrDefault(group => Slashed(group?["file"]?.GetValue<string>()) == "Alpha/App/Greeter.cs");
				
				return Verdict(
					files.Contains("Alpha/App/Greeter.cs") && files.Contains("Beta/src/Lib/Worker.cs") && files.Contains("Gamma/Tool/Tool.cs")
					&& hits.Contains("README.md") && hits.Contains("Alpha/App/Greeter.cs") && hits.Contains("Beta/src/Lib/Worker.cs")
					&& inCode?["in"]?[0]?["declaration"]?.GetValue<string>() == "method Greet"
					&& Slashed(read?["file"]?.GetValue<string>()) == "Alpha/App/Greeter.cs" && read?["source"]?.GetValue<string>() == "disk"
					&& (await LoadedAsync()).Length == 0,
					$"expected root-relative files from every solution, 'method Greet' for the hit in source, a disk read and nothing loaded; " +
					$"listed {listed?.ToJsonString() ?? "null"} / found {found?.ToJsonString() ?? "null"} / source {source?.ToJsonString() ?? "null"} / read {read?.ToJsonString() ?? "null"} / loaded {string.Join(", ", await LoadedAsync())}", sw);
			}),
			
			// A call that needs code and names neither a file nor a solution cannot be answered,
			// and must not pick: the answer is the solutions to choose from, in the form a
			// projectPath is given in. Before, it was missing_project_path with no way forward.
			new("solution set: a call that names nothing is refused with the solutions", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_get_diagnostics", new { take = 0 });
				
				string[] solutions = [..(answer?["found_solutions"]?.AsArray() ?? []).Select(solution => Slashed(solution?.GetValue<string>()))];
				
				return Verdict(answer?["error"]?.GetValue<string>() == "root_needs_solution" && solutions.Length == 4 && solutions.Contains("Beta/src/Beta.slnx"),
					$"expected root_needs_solution with four found_solutions; got {answer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// The same for every tool that covers a whole solution or runs dotnet on one. Each has
			// its own way to its workspace, and one that slipped past the refusal would build,
			// clean or restore the root directory, or answer for an AdhocWorkspace over all of it.
			new("solution set: every tool that covers a solution is refused the same way", async () => {
				
				var sw       = Stopwatch.StartNew();
				var failures = new List<string>();
				
				(string Tool, object Args)[] calls = [
					("roslyn_check_drift",         new { }),
					("roslyn_build_project",       new { }),
					("roslyn_restore_packages",    new { }),
					("roslyn_clean_solution",      new { }),
					("roslyn_pack_project",        new { }),
					("roslyn_list_types",          new { }),
					("roslyn_find_unused",         new { }),
					("roslyn_get_project_info",    new { }),
					("roslyn_semantic_search",     new { pattern = "Greet" }),
					("roslyn_find_string_literal", new { pattern = "alpha" }),
				];
				
				foreach(var (tool, args) in calls) {
					
					var answer = await Call(tool, args);
					
					if(answer?["error"]?.GetValue<string>() != "root_needs_solution")
						failures.Add($"{tool}: {answer?.ToJsonString() ?? "null"}");
				}
				
				return Verdict(failures.Count == 0 && (await LoadedAsync()).Length == 0 && !Directory.Exists(fx.PathOf("obj")),
					$"expected root_needs_solution from each and nothing loaded; got {string.Join(" | ", failures)}", sw);
			}),
			
			// A call that names only a symbol is looked for in the loaded solutions, and here none
			// is loaded. The answer must say so and must not load one to find out; what it can
			// offer is the solutions whose source mentions the name, read from disk: Alpha, which
			// declares Greet, and Beta, which calls it, and not Gamma or Nested, which do neither.
			// A later page of a search over the root runs again from its position, since no
			// watcher stands behind the root to say a kept result is stale: both pages answer.
			new("solution set: a symbol is not looked for in solutions that are not loaded, and the answer names where it could be", async () => {
				
				var sw     = Stopwatch.StartNew();
				var answer = await Call("roslyn_find_references", new { symbolName = "Greet" });
				
				string[] could = [..(answer?["found_solutions"]?.AsArray() ?? []).Select(solution => Slashed(solution?.GetValue<string>()))];
				
				var first  = await Call("roslyn_search_files", new { pattern = "class", take = 1 });
				var second = await Call("roslyn_search_files", new { pattern = "class", take = 1, page_token = first?["page_token"]?.GetValue<string>() });
				
				return Verdict(answer?["error"]?.GetValue<string>() == "symbol_not_in_loaded_solutions"
					&& could.SequenceEqual(["Alpha/Alpha.slnx", "Beta/src/Beta.slnx"]) && answer?["searched_solutions"] is null
					&& (await LoadedAsync()).Length == 0
					&& first?["has_more"]?.GetValue<bool>() == true && second?["error"] is null && FilesOf(second, "files").Length == 1
					&& second?["files"]?[0]?.ToJsonString() != first?["files"]?[0]?.ToJsonString(),
					$"expected symbol_not_in_loaded_solutions naming Alpha and Beta, nothing loaded, and two different pages; got {answer?.ToJsonString() ?? "null"} / {first?.ToJsonString() ?? "null"} / {second?.ToJsonString() ?? "null"}", sw);
			}),
			
			// The mode itself: a call that names a file lands in the solution above the file
			// without naming it, and that solution alone is loaded. The path is taken relative to
			// the root and answered relative to the root, so it can go into the next call as it is.
			new("solution set: a call that names a file lands in the solution above it", async () => {
				
				var sw      = Stopwatch.StartNew();
				var outline = await Call("roslyn_get_file_outline", new { filePath = "Alpha/App/Greeter.cs" });
				var loaded  = await LoadedAsync();
				
				return Verdict(outline?["error"] is null && Slashed(outline?["file"]?.GetValue<string>()) == "Alpha/App/Greeter.cs"
					&& loaded.SequenceEqual(["Alpha/Alpha.slnx"]),
					$"expected the outline of Alpha/App/Greeter.cs and only Alpha/Alpha.slnx loaded; got {outline?.ToJsonString() ?? "null"} / loaded {string.Join(", ", loaded)}", sw);
			}),
			
			// With Alpha loaded, a symbol it declares is found by its name alone and the call
			// lands there, with root-relative paths. Its project is also listed by Beta, which is
			// not loaded: the reference search stopped at Alpha's edge and must say so, naming
			// Beta, or the answer reads as every use there is. A symbol of a solution that is not
			// loaded is not found, and the answer says what was searched and where it could be.
			new("solution set: a symbol of a loaded solution is found by name, and the answer says where the search stopped", async () => {
				
				var sw      = Stopwatch.StartNew();
				var found   = await Call("roslyn_find_references", new { symbolName = "Greet" });
				var missing = await Call("roslyn_find_references", new { symbolName = "Hammer" });
				
				string[] searched = [..(missing?["searched_solutions"]?.AsArray() ?? []).Select(solution => Slashed(solution?.GetValue<string>()))];
				string[] could    = [..(missing?["found_solutions"]?.AsArray() ?? []).Select(solution => Slashed(solution?.GetValue<string>()))];
				
				return Verdict(found?["error"] is null
					&& FilesOf(found, "declarations").SequenceEqual(["Alpha/App/Greeter.cs"])
					&& Slashed(found?["_caution"]?.GetValue<string>()).Contains("Beta/src/Beta.slnx")
					&& (found?["_caution"]?.GetValue<string>() ?? "").Contains("not loaded")
					&& (found?["_caution"]?.GetValue<string>() ?? "").Contains("Searched 1 of 4 solution(s)")
					&& (missing?["message"]?.GetValue<string>() ?? "").Contains("searched 1 of 4 solution(s)")
					&& missing?["error"]?.GetValue<string>() == "symbol_not_in_loaded_solutions"
					&& searched.SequenceEqual(["Alpha/Alpha.slnx"]) && could.SequenceEqual(["Gamma/Gamma.slnx"])
					&& (await LoadedAsync()).SequenceEqual(["Alpha/Alpha.slnx"]),
					$"expected Greet declared in Alpha/App/Greeter.cs with a caution naming Beta, and Hammer not found with Alpha searched and Gamma offered; got {found?.ToJsonString() ?? "null"} / {missing?.ToJsonString() ?? "null"}", sw);
			}),
			
			// A solution below another solution's directory: the nearest one above the file owns
			// it, which is Nested.slnx and not Alpha.slnx, three levels above.
			new("solution set: the nearest solution above the file wins over one further up", async () => {
				
				var sw      = Stopwatch.StartNew();
				var outline = await Call("roslyn_get_file_outline", new { filePath = "Alpha/tools/Nested/N/Inner.cs" });
				var loaded  = await LoadedAsync();
				
				return Verdict(outline?["error"] is null && loaded.Contains("Alpha/tools/Nested/Nested.slnx"),
					$"expected Inner.cs through Nested.slnx; got {outline?.ToJsonString() ?? "null"} / loaded {string.Join(", ", loaded)}", sw);
			}),
			
			// One project file in two loaded solutions. Beta is loaded after Alpha and lists
			// Alpha's project, so the server's index of project files now leads to Beta. A call
			// that lands in Alpha by a file of that project must still be answered from Alpha:
			// there Greet has no caller, in Beta it has Worker. Asked through Beta outright, the
			// caller is there, which shows the two answers do differ. And a solution named
			// outright holds its call the same way, with the file relative to that solution.
			new("solution set: a project that two loaded solutions share is answered from the solution the call landed in", async () => {
				
				var sw = Stopwatch.StartNew();
				
				await Call("roslyn_get_file_outline", new { filePath = "Beta/src/Lib/Worker.cs" });
				
				var landed   = await Call("roslyn_find_references", new { symbolName = "Greet", filePath = "Alpha/App/Greeter.cs", line = 5, column = 16 });
				var named    = await Call("roslyn_find_references", new { symbolName = "Greet", projectPath = "Alpha/Alpha.slnx", filePath = "App/Greeter.cs", line = 5, column = 16 });
				var consumer = await Call("roslyn_find_references", new { symbolName = "Greet", projectPath = "Beta/src/Beta.slnx", filePath = "Lib/Worker.cs", line = 5, column = 43 });
				
				return Verdict(
					landed?["error"] is null && !FilesOf(landed, "references").Any(file => file.EndsWith("Worker.cs"))
					&& named?["error"] is null && !FilesOf(named, "references").Any(file => file.EndsWith("Worker.cs"))
					&& FilesOf(consumer, "references").Any(file => file.EndsWith("Worker.cs")),
					$"expected no reference in Worker.cs from Alpha, landed or named, and one from Beta; got {landed?.ToJsonString() ?? "null"} / {named?.ToJsonString() ?? "null"} / {consumer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// A relative path that lands in a solution of the set and names no file of it was
			// answered without the directory it had been looked for in (#617): the path is
			// replaced by a full one on the way to the solution, and a full path gets no such
			// hint. The path as the caller gave it is relative to the set's root, so that root is
			// the one to name, not the root of the solution the call landed in.
			new("solution set: a file in no project of the solution it lands in names the set's root", async () => {
				
				var sw      = Stopwatch.StartNew();
				var missing = await Call("roslyn_get_file_outline", new { filePath = "Beta/src/Missing617.cs" });
				var hint    = missing?["hint"]?.GetValue<string>() ?? "";
				
				return Verdict(missing?["error"] is not null
					&& hint.Contains("taken from the workspace root") && hint.Contains(Path.GetFileName(fx.Dir.TrimEnd('/', '\\')) + "'"),
					$"expected an error whose hint names the set's root as where the path was taken from; got {missing?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Three solutions are loaded now. A name one of them declares lands there. A name two
			// projects declare is answered with both candidates. And a name declared in the
			// project Alpha and Beta share is refused with those two solutions: its references
			// differ between them (the test above), so neither is picked.
			new("solution set: by name, one declaration lands, two are candidates, and a shared project is refused with its solutions", async () => {
				
				var sw     = Stopwatch.StartNew();
				var one    = await Call("roslyn_find_references", new { symbolName = "Work" });
				var two    = await Call("roslyn_find_references", new { symbolName = "Twin" });
				var shared = await Call("roslyn_find_references", new { symbolName = "Greet" });
				
				string[] holding = [..(shared?["found_solutions"]?.AsArray() ?? []).Select(solution => Slashed(solution?.GetValue<string>()))];
				
				// The shared project named outright is answered from its own solution, Alpha, whatever
				// was loaded last (Beta, where Greet has a caller), and says that Beta lists it too.
				// And a type of a referenced assembly is not looked for with several solutions
				// loaded: the answer must say that, not send the agent after a misspelling.
				var viaProject = await Call("roslyn_find_references", new { symbolName = "Greet", projectPath = "Alpha/App/App.csproj" });
				var framework  = await Call("roslyn_find_implementations", new { symbolName = "IDisposable" });
				
				if(viaProject?["error"] is not null || FilesOf(viaProject, "references").Any(file => file.EndsWith("Worker.cs"))
					|| !Slashed(viaProject?["_caution"]?.GetValue<string>()).Contains("Beta/src/Beta.slnx")
					|| framework?["error"]?.GetValue<string>() != "symbol_not_in_loaded_solutions"
					|| !(framework?["hint"]?.GetValue<string>() ?? "").Contains("searched_solutions"))
					
					return Verdict(false, $"expected Greet through App.csproj answered from Alpha with a caution naming Beta, and IDisposable not looked for with a hint saying so; got {viaProject?.ToJsonString() ?? "null"} / {framework?.ToJsonString() ?? "null"}", sw);
				
				// Each Twin candidate names the loaded solution it was found in, and that solution with the
				// candidate's qualified name picks it there (#552): the way back in that names a solution.
				var libTwin = two?["candidates"]?.AsArray().FirstOrDefault(candidate => candidate?["qualifiedName"]?.GetValue<string>() == "Lib.Twin");
				var picked  = await Call("roslyn_find_references", new { symbolName = "Lib.Twin", projectPath = libTwin?["solution"]?.GetValue<string>() ?? "" });
				
				if(libTwin is null || Slashed(libTwin["solution"]?.GetValue<string>()) != "Beta/src/Beta.slnx" || picked?["error"] is not null
					// Relative to the set's root, though the call named Beta's solution (#626).
					|| !FilesOf(picked, "declarations").SequenceEqual(["Beta/src/Lib/Twin.cs"])
					|| two?["candidates"]?.AsArray().Any(candidate => candidate?["solution"] is null) != false)
					
					return Verdict(false, $"expected each Twin candidate with its solution, and Lib.Twin picked through Beta's; got {two?.ToJsonString() ?? "null"} / {picked?.ToJsonString() ?? "null"}", sw);
				
				return Verdict(one?["error"] is null && FilesOf(one, "declarations").SequenceEqual(["Beta/src/Lib/Worker.cs"])
					&& two?["candidates"]?.AsArray().Count == 2
					&& shared?["error"]?.GetValue<string>() == "symbol_in_shared_project"
					&& holding.Order().SequenceEqual(new[] { "Alpha/Alpha.slnx", "Beta/src/Beta.slnx" }.Order()),
					$"expected Work in Beta, two candidates for Twin, and Greet refused with Alpha and Beta; got {one?.ToJsonString() ?? "null"} / {two?.ToJsonString() ?? "null"} / {shared?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Edits land the same way: a source file in its solution, and a file no solution is
			// above through the root alone. Both are read back by their root-relative paths.
			new("solution set: an edit lands in the file's solution, and a file above every solution is edited through the root", async () => {
				
				var sw     = Stopwatch.StartNew();
				var code   = await Call("roslyn_replace_in_file", new { filePath = "Alpha/App/Greeter.cs", pattern = "\"alpha\"", replacement = "\"ALPHA\"" });
				var text   = await Call("roslyn_replace_in_file", new { filePath = "README.md", pattern = "# root", replacement = "# the root" });
				var onDisk = File.ReadAllText(fx.PathOf("Alpha/App/Greeter.cs")).Contains("\"ALPHA\"") && File.ReadAllText(fx.PathOf("README.md")).Contains("# the root");
				
				// Asked of Alpha's workspace, whose documents the search reads: the edit reached it.
				var inWorkspace = await Call("roslyn_search_files", new { pattern = "ALPHA", projectPath = "Alpha/Alpha.slnx" });
				
				
				// A new source file no solution is above concerns no loaded workspace. Passed to all
				// of them, each took the unknown file for its own and flagged a full reload.
				var loose = await Call("roslyn_write_file", new { filePath = "Loose/Gen.cs", content = "class Gen { }\n", createNew = true });
				var drift = await Call("roslyn_check_drift", new { projectPath = "Alpha/Alpha.slnx" });
				
				// And of Beta's, which holds the same file as a document of the shared project: the
				// write was made through Alpha, and Beta must not wait for a file watcher to see it.
				var inConsumer = await Call("roslyn_search_files", new { pattern = "ALPHA", projectPath = "Beta/src/Beta.slnx" });
				
				if(inConsumer?["total_matches"]?.GetValue<int>() != 1)
					
					return Verdict(false, $"expected the edit in Beta's workspace too; got {inConsumer?.ToJsonString() ?? "null"}", sw);
				
				return Verdict(code?["error"] is null && text?["error"] is null && onDisk && inWorkspace?["total_matches"]?.GetValue<int>() == 1
					&& loose?["error"] is null && File.Exists(fx.PathOf("Loose/Gen.cs")) && drift?["reload_pending"]?.GetValue<bool>() != true,
					$"expected both edits on disk, the new text in Alpha's workspace, and a loose file written with no reload flagged; got {code?.ToJsonString() ?? "null"} / {text?.ToJsonString() ?? "null"} / on disk {onDisk} / workspace {inWorkspace?.ToJsonString() ?? "null"} / loose {loose?.ToJsonString() ?? "null"} / drift {drift?.ToJsonString() ?? "null"}", sw);
			}),
			
			// #626. A call that names a solution of the set answers its paths from the set's root, as
			// one that landed there by itself does: an agent that mixes the two kinds of answer must
			// not have to know which base each one used. A path is still taken relative to the
			// solution's own directory as well as to the root, and a listing or a search of files
			// that named the solution stays inside its directory: the root as the base of the walk
			// would cover every repository beside it, and find 'App/Greeter.cs' wherever it is.
			new("solution set: a solution named outright answers paths from the set's root and still lists and searches only itself", async () => {
				
				var sw       = Stopwatch.StartNew();
				var listed   = await Call("roslyn_list_files", new { pattern = "App/*.cs", projectPath = "Alpha/Alpha.slnx" });
				var fromRoot = await Call("roslyn_list_files", new { pattern = "Alpha/App/*.cs", projectPath = "Alpha/Alpha.slnx" });
				var all      = await Call("roslyn_list_files", new { pattern = "**/*.cs", projectPath = "Alpha/Alpha.slnx" });
				var found    = await Call("roslyn_search_files", new { pattern = "Greet", filePattern = "*", projectPath = "Alpha/Alpha.slnx" });
				var own      = await Call("roslyn_read_file", new { filePath = "App/Greeter.cs", projectPath = "Alpha/Alpha.slnx" });
				var rooted   = await Call("roslyn_read_file", new { filePath = "Alpha/App/Greeter.cs", projectPath = "Alpha/Alpha.slnx" });
				var outline  = await Call("roslyn_get_file_outline", new { filePath = "App/Greeter.cs", projectPath = "Alpha/Alpha.slnx" });
				
				// A new file has no path to look up: one relative to the solution is put in the
				// solution's directory, and answered from the root. Not a source file, so no reload.
				var created  = await Call("roslyn_write_file", new { filePath = "App/notes626.txt", content = "made\n", createNew = true, projectPath = "Alpha/Alpha.slnx" });
				
				// A path both readings name a file for is neither picked: answers give the root's, an
				// agent may have meant the solution's. And roslyn_ignore takes a directory as the other
				// answers name it, explained relative to the config file it would be written in.
				var twice    = await Call("roslyn_read_file", new { filePath = "Alpha/Twice626.txt", projectPath = "Alpha/Alpha.slnx" });
				var ignore   = await Call("roslyn_ignore", new { action = "list", path = "Alpha/App", projectPath = "Alpha/Alpha.slnx" });
				
				// An overwrite of that path is no less ambiguous. And an entry from the root that is one
				// part in the solution's config file would be a name hiding every 'App': refused.
				var over     = await Call("roslyn_write_file", new { filePath = "Alpha/Twice626.txt", content = "x\n", createNew = true, projectPath = "Alpha/Alpha.slnx" });
				var widened  = await Call("roslyn_ignore", new { action = "add", entry = "Alpha/App", projectPath = "Alpha/Alpha.slnx" });
				
				// A bare name is the solution's own file, found by its name, though the root has one.
				var bare     = await Call("roslyn_read_file", new { filePath = "README.md", projectPath = "Alpha/Alpha.slnx" });
				
				// The root's reading outside every solution does not refuse a write Alpha's own reading
				// names a file for. And an exception that names two directories keeps its '!' in the
				// advice, which offers no one-part name for the one directly in Alpha's directory.
				var shadow   = await Call("roslyn_write_file", new { filePath = "Docs626/Shadow626.txt", content = "written\n", projectPath = "Alpha/Alpha.slnx" });
				var nested   = await Call("roslyn_ignore", new { action = "add", entry = "!Alpha/Nest626", projectPath = "Alpha/Alpha.slnx" });
				var advice   = nested?["message"]?.GetValue<string>() ?? nested?.ToJsonString() ?? "";
				
				static string[] Listed(JsonNode? answer) => [..(answer?["files"]?.AsArray() ?? []).Select(file => Slashed(file?.GetValue<string>()))];
				
				var hits = FilesOf(found, "files");
				
				return Verdict(
					Listed(listed).SequenceEqual(["Alpha/App/Greeter.cs"]) && Listed(fromRoot).SequenceEqual(["Alpha/App/Greeter.cs"])
					&& Listed(all).Contains("Alpha/App/Greeter.cs") && Listed(all).All(file => file.StartsWith("Alpha/", StringComparison.Ordinal))
					&& hits.Contains("Alpha/App/Greeter.cs") && hits.All(file => file.StartsWith("Alpha/", StringComparison.Ordinal))
					&& Slashed(own?["file"]?.GetValue<string>()) == "Alpha/App/Greeter.cs" && Slashed(rooted?["file"]?.GetValue<string>()) == "Alpha/App/Greeter.cs"
					&& outline?["error"] is null
					&& File.Exists(fx.PathOf("Alpha/App/notes626.txt")) && Slashed(created?["file"]?.GetValue<string>()) == "Alpha/App/notes626.txt"
					&& twice?["error"]?.GetValue<string>() == "ambiguous_file" && twice.ToJsonString().Replace("\\\\", "/") is var both && both.Contains("\"Alpha/Twice626.txt\"") && both.Contains("Alpha/Alpha/Twice626.txt")
					&& over?["error"]?.GetValue<string>() == "ambiguous_file" && File.ReadAllText(fx.PathOf("Alpha/Twice626.txt")) == "root reading\n"
					&& widened?["error"]?.GetValue<string>() == "invalid_entry" && !File.Exists(fx.PathOf("Alpha/.madq_roslynmcp.json"))
					&& Slashed(bare?["file"]?.GetValue<string>()) == "Alpha/App/README.md"
					&& shadow?["error"] is null && File.ReadAllText(fx.PathOf("Alpha/Docs626/Shadow626.txt")) == "written\n" && File.ReadAllText(fx.PathOf("Docs626/Shadow626.txt")) == "outside\n"
					&& nested?["error"]?.GetValue<string>() == "invalid_entry" && advice.Contains("'!Alpha/Alpha/Nest626'") && !advice.Contains("Pass '!Nest626'") && !advice.Contains("Pass 'Nest626'") && !File.Exists(fx.PathOf("Alpha/.madq_roslynmcp.json"))
					&& ignore?["path"]?.GetValue<string>() == "App" && ignore?["exists"]?.GetValue<bool>() == true,
					$"expected root-relative paths from Alpha only, Greeter.cs read by either path, the new file in Alpha/App, Twice626.txt ambiguous and Alpha/App explained as App; created {created?.ToJsonString() ?? "null"}; twice {twice?.ToJsonString() ?? "null"}; ignore {ignore?.ToJsonString() ?? "null"}; over {over?.ToJsonString() ?? "null"}; widened {widened?.ToJsonString() ?? "null"}; bare {bare?.ToJsonString() ?? "null"}; shadow {shadow?.ToJsonString() ?? "null"}; nested {advice}; got {listed?.ToJsonString() ?? "null"} / {fromRoot?.ToJsonString() ?? "null"} / {all?.ToJsonString() ?? "null"} / {found?.ToJsonString() ?? "null"} / {own?.ToJsonString() ?? "null"} / {rooted?.ToJsonString() ?? "null"} / {outline?.ToJsonString() ?? "null"}", sw);
			}),
			
			// Loading stays lazy to the end: Gamma was listed, searched and counted among the
			// solutions, and no call named a file of it.
			new("solution set: a solution no call named a file of was never loaded", async () => {
				
				var sw     = Stopwatch.StartNew();
				var loaded = await LoadedAsync();
				
				return Verdict(loaded.Length == 3 && !loaded.Contains("Gamma/Gamma.slnx"),
					$"expected Alpha, Nested and Beta loaded and Gamma not; got {string.Join(", ", loaded)}", sw);
			}),
			
			// #551. Gamma, loaded now, consumes Alpha's project without listing it in its solution file: the
			// note on a search through that project must name it from Gamma's workspace, beside Beta, which
			// both lists and holds it. With every solution loaded, a refusal says it searched all of them, and
			// a landing says nothing about solutions it did not search, since there are none.
			new("solution set: a loaded consumer is named from its workspace, and answers say how much of the set was searched", async () => {
				
				var sw = Stopwatch.StartNew();
				
				await Call("roslyn_get_file_outline", new { filePath = "Gamma/Tool/Tool.cs" });
				
				var viaProject = await Call("roslyn_find_references", new { symbolName = "Greet", projectPath = "Alpha/App/App.csproj" });
				var twin       = await Call("roslyn_find_references", new { symbolName = "Twin" });
				var hammer     = await Call("roslyn_find_references", new { symbolName = "Hammer" });
				var caution    = Slashed(viaProject?["_caution"]?.GetValue<string>());
				
				return Verdict(viaProject?["error"] is null
					&& caution.Contains("Gamma/Gamma.slnx") && caution.Contains("Beta/src/Beta.slnx") && caution.Contains("loaded, and holding it")
					&& (twin?["error"]?.GetValue<string>() ?? "").Contains("searched 4 of 4 solution(s)")
					&& hammer?["error"] is null && !(hammer?["_caution"]?.GetValue<string>() ?? "").Contains("Searched"),
					$"expected Gamma and Beta named as loaded holders, 'searched 4 of 4' on the Twin candidates, and no coverage note on Hammer; got {viaProject?.ToJsonString() ?? "null"} / {twin?.ToJsonString() ?? "null"} / {hammer?.ToJsonString() ?? "null"}", sw);
			}),
			
			// One solution below the root is no set: it is the default as if it stood in the
			// root, which used to be missing_project_path as well.
			new("solution set: a single solution below the root is the default workspace", async () => {
				
				var sw   = Stopwatch.StartNew();
				var info = (await loneServer!.CallToolJsonAsync("roslyn_info", new { }))?["default_workspace"];
				var list = await loneServer.CallToolJsonAsync("roslyn_list_types", new { });
				
				return Verdict(Slashed(info?["path"]?.GetValue<string>()).EndsWith("Only/Only.slnx") && info?["solutions"] is null
					&& (list?.ToJsonString() ?? "").Contains("One"),
					$"expected Only/Only.slnx as the default and its type listed; got {info?.ToJsonString() ?? "null"} / {list?.ToJsonString() ?? "null"}", sw);
			}),
		];
		
		if(server is null || loneServer is null)
			tests = [new("solution set: the servers start", () => Task.FromResult((false, "FAIL  (a server did not answer initialize)")))];
		
		return new TestGroup($"Solution Set ({tests.Count} tests)", tests, Teardown: async () => {
			
			await DefaultWorkspaceTests.StopServerAsync(process, server);
			await DefaultWorkspaceTests.StopServerAsync(loneProcess, loneServer);
			
			fx.Dispose();
			lone.Dispose();
		});
	}
}
