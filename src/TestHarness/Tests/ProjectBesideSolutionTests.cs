using System.Text.Json.Nodes;

/// <summary>
///     A project that lies below a solution's directory and is no project of that solution (#693):
///     an editor extension kept beside the product, a project made a moment ago.
///     <para>
///         A <c>.csproj</c> was answered from the nearest solution above it, which did not hold
///         such a project, so every tool over a compilation refused the path
///         (<c>project_not_in_workspace</c>) that restore, build and the edit tools took. It is
///         now a workspace of its own. What is pinned here is where the line runs: a project the
///         solution holds without listing it (one a listed project references) stays the
///         solution's, and what a project's own workspace loads beside it does not take a
///         solution's project away from the solution.
///     </para>
///     <para>
///         One throwaway directory, written before the first call: <c>Out.slnx</c> lists
///         <c>Main</c>; <c>Main</c> references <c>Dep</c>, which the solution does not list;
///         <c>Ext</c> is neither listed nor referenced, and references <c>Main</c>. The
///         projects are not restored: only source is asked about. The tests run in order, since
///         which workspaces are loaded is what they are about.
///     </para>
/// </summary>
static class ProjectBesideSolutionTests
{
	const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
	
	static string Referencing(string include)
		=> Project.Replace("</Project>", $"  <ItemGroup>\n    <ProjectReference Include=\"{include}\" />\n  </ItemGroup>\n</Project>");
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("BesideSolution");
		
		fx.Write("Out.slnx", "<Solution>\n  <Project Path=\"Main/Main.csproj\" />\n</Solution>\n");
		// #694: a project file at the root that the solution does not hold, beside the solution
		// file, as a repository with a build script project has it. Everything below the root is
		// below a project that is not loaded, and the edits of Out.slnx further down must still
		// reload the solution: only a source file and a project file are that project's alone.
		fx.Write("Build.proj", "<Project />\n");
		fx.Write("Main/Main.csproj", Referencing("../Dep/Dep.csproj"));
		fx.Write("Main/MainType.cs", "namespace Main;\n\npublic class MainType\n{\n\tpublic int Go() => Dep.DepType.Give();\n}\n");
		fx.Write("Dep/Dep.csproj", Project);
		fx.Write("Dep/DepType.cs", "namespace Dep;\n\npublic static class DepType\n{\n\tpublic static int Give() => 1;\n}\n");
		fx.Write("Ext/Ext.csproj", Referencing("../Main/Main.csproj"));
		fx.Write("Ext/ExtType.cs", "namespace Ext;\n\npublic class ExtType\n{\n\tpublic int Near() => new Main.MainType().Go();\n}\n");
		
		var solution = fx.PathOf("Out.slnx");
		var ext      = fx.PathOf("Ext/Ext.csproj");
		var main     = fx.PathOf("Main/Main.csproj");
		var dep      = fx.PathOf("Dep/Dep.csproj");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static string Text(JsonNode? answer, string property) => answer?[property]?.GetValue<string>() ?? "";
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer?.ToJsonString() ?? "null"))})");
		
		static bool Pending(JsonNode? drift) => drift?["reload_pending"]?.GetValue<bool>() == true;
		
		// The solution's workspace with nothing waiting: a call for the solution runs a reload
		// that is flagged, and the answer after it says whether one is.
		async Task<JsonNode?> Settled()
		{
			await Call("roslyn_find_references", new { symbolName = "Go", containingType = "MainType", projectPath = main });
			
			return await Call("roslyn_check_drift", new { projectPath = solution });
		}
		
		// Asks until a reload of the solution is pending, or the time is up: the watcher reports a
		// change 300 ms after the last write at the earliest.
		async Task<JsonNode?> PendingWithin(TimeSpan limit, string? of = null)
		{
			var until = DateTime.UtcNow + limit;
			
			while(true) {
				
				var drift = await Call("roslyn_check_drift", new { projectPath = of ?? solution });
				
				if(Pending(drift) || DateTime.UtcNow >= until)
					
					return drift;
				
				await Task.Delay(250);
			}
		}
		
		const string Alone = "is loaded apart from Out.slnx";
		
		var tests = new List<TestCase> {
			
			// The reported calls: tools over a compilation, given the project the solution does not
			// list. Its type's members are listed, and a search of what it references finds the
			// framework, which only a loaded project can answer.
			new("beside a solution: a project the solution does not list answers for its own types", async () => {
				
				var members = await Call("roslyn_get_type_members", new { typeName = "ExtType", projectPath = ext });
				var body    = await Call("roslyn_get_member_body", new { symbolName = "Near", containingType = "ExtType", projectPath = ext });
				
				return Verdict(members?["error"] is null && (members?.ToJsonString() ?? "").Contains("Near")
					&& body?["error"] is null && Text(body, "file").Contains("ExtType.cs"), members, body);
			}),
			
			// An edit through the project's path is seen by the workspace the next call asks: the
			// write and the read must be one workspace, or the read answers the text from before.
			new("beside a solution: an edit of such a project is seen by its own workspace", async () => {
				
				var edit  = await Call("roslyn_replace_in_file", new { projectPath = ext, filePath = "ExtType.cs", pattern = "public int Near()", replacement = "public int Far()" });
				var after = await Call("roslyn_get_member_body", new { symbolName = "Far", containingType = "ExtType", projectPath = ext });
				var gone  = await Call("roslyn_get_member_body", new { symbolName = "Near", containingType = "ExtType", projectPath = ext });
				
				return Verdict(edit?["applied"]?.GetValue<bool>() == true && after?["error"] is null && gone?["error"] is not null, edit, after, gone);
			}),
			
			// A search through it is the project's and its references', and says so: without the
			// word it reads as a search of the solution it lies in.
			new("beside a solution: a search through such a project says that the solution is not in it", async () => {
				
				var refs = await Call("roslyn_find_references", new { symbolName = "Far", containingType = "ExtType", projectPath = ext });
				
				return Verdict(refs?["error"] is null && Text(refs, "_caution").Contains("Ext.csproj " + Alone), refs);
			}),
			
			// Ext's workspace holds Main and Dep too, as the projects Ext is built from. Main is the
			// solution's: asked by its own path it must be answered from the solution, which the
			// absence of the caution shows, and a search for Give through it finds the use in Main.
			new("beside a solution: a project of the solution is still answered from the solution", async () => {
				
				var refs = await Call("roslyn_find_references", new { symbolName = "Go", containingType = "MainType", projectPath = main });
				var info = await Call("roslyn_info", new { });
				
				// Both workspaces are held, each with its own root: the solution's directory, and Ext's.
				string[] roots = [..(info?["workspaces"] as JsonArray ?? []).Select(held => Path.TrimEndingDirectorySeparator(Text(held, "root")))];
				
				// From the solution's root, the declaration is in Main/; and Ext's use of Go is not
				// in the answer, which only the solution's workspace leaves out.
				return Verdict(refs?["error"] is null && !Text(refs, "_caution").Contains(Alone)
					&& (refs?["declarations"]?[0]?["file"]?.GetValue<string>() ?? "").Replace('\\', '/') == "Main/MainType.cs"
					&& refs?["total_references"]?.GetValue<int>() == 0
					&& roots.Contains(Path.TrimEndingDirectorySeparator(fx.Dir), StringComparer.OrdinalIgnoreCase) && roots.Contains(fx.PathOf("Ext"), StringComparer.OrdinalIgnoreCase), refs, info?["workspaces"]);
			}),
			
			// Dep is in no solution file, and is the solution's all the same: Main references it,
			// so the loaded solution holds it. Loaded on its own it would not know its one use.
			new("beside a solution: a project the solution holds without listing it stays the solution's", async () => {
				
				var refs = await Call("roslyn_find_references", new { symbolName = "Give", containingType = "DepType", projectPath = dep });
				
				// The declaration's path is from the solution's root: Ext's workspace, which held Dep
				// until the solution was loaded, names it from Ext's.
				return Verdict(refs?["error"] is null && !Text(refs, "_caution").Contains(Alone)
					&& (refs?["declarations"]?[0]?["file"]?.GetValue<string>() ?? "").Replace('\\', '/') == "Dep/DepType.cs"
					&& (refs?["references"]?.ToJsonString() ?? "").Contains("MainType.cs"), refs);
			}),
			
			// The project is added to the solution while both workspaces are loaded. Which workspace
			// answers for a project file was settled at its first call, so the project stayed on
			// its own for the rest of the session, and a search through it missed the solution.
			// Once the solution has reloaded and holds it, the solution answers: the path is from
			// the solution's root, and nothing says that the project is apart.
			new("beside a solution: a project added to the loaded solution is the solution's after its reload", async () => {
				
				var edit = await Call("roslyn_replace_in_file", new { projectPath = solution, filePath = "Out.slnx", pattern = "</Solution>", replacement = "  <Project Path=\"Ext/Ext.csproj\" />\n</Solution>" });
				
				// A call for the solution runs the reload the edit flagged.
				await Call("roslyn_find_references", new { symbolName = "Go", containingType = "MainType", projectPath = main });
				
				var body = await Call("roslyn_get_member_body", new { symbolName = "Far", containingType = "ExtType", projectPath = ext });
				var refs = await Call("roslyn_find_references", new { symbolName = "Go", containingType = "MainType", projectPath = ext });
				
				return Verdict(edit?["applied"]?.GetValue<bool>() == true
					&& Text(body, "file").Replace('\\', '/') == "Ext/ExtType.cs"
					&& refs?["error"] is null && !Text(refs, "_caution").Contains(Alone), edit, body, refs);
			}),
			
			// And taken out again. The solution's workspace was remembered for the project file
			// and no longer holds it: every call was answered project_not_in_workspace, the answer
			// from before #693. The project is on its own again, and says so.
			new("beside a solution: a project taken out of the loaded solution answers on its own again", async () => {
				
				var edit = await Call("roslyn_replace_in_file", new { projectPath = solution, filePath = "Out.slnx", pattern = "  <Project Path=\"Ext/Ext.csproj\" />\n", replacement = "" });
				
				await Call("roslyn_find_references", new { symbolName = "Go", containingType = "MainType", projectPath = main });
				
				var body = await Call("roslyn_get_member_body", new { symbolName = "Far", containingType = "ExtType", projectPath = ext });
				var refs = await Call("roslyn_find_references", new { symbolName = "Far", containingType = "ExtType", projectPath = ext });
				
				return Verdict(edit?["applied"]?.GetValue<bool>() == true
					&& body?["error"] is null && Text(body, "file").Replace('\\', '/') == "ExtType.cs"
					&& Text(refs, "_caution").Contains("Ext.csproj " + Alone), edit, body, refs);
			}),
			
			// #694: Ext's files lie below the solution's root, and the solution compiles none of
			// them. A save there reached the solution's watcher as an unknown source file, and so as
			// a full reload of the solution at its next call, for every edit in Ext. Written from
			// outside the server: a changed file, a new one and the project file. That the server
			// saw them is shown by Ext's own workspace, for which the new file is a reload; only
			// then, and a second later, is the solution asked. The test after this one shows the
			// same question find a reload where one is due.
			new("beside a solution: a save in a project the solution does not hold flags no reload of the solution", async () => {
				
				var before = await Settled();
				
				File.WriteAllText(fx.PathOf("Ext/ExtType.cs"), "namespace Ext;\n\npublic class ExtType\n{\n\tpublic int Far() => 2;\n}\n");
				File.WriteAllText(fx.PathOf("Ext/ExtNew.cs"), "namespace Ext;\n\npublic class ExtNew { }\n");
				File.WriteAllText(ext, File.ReadAllText(ext) + "\n");
				
				var seen = await PendingWithin(TimeSpan.FromSeconds(15), ext);
				
				await Task.Delay(1000);
				
				var after = await Call("roslyn_check_drift", new { projectPath = solution });
				
				return Verdict(!Pending(before) && Pending(seen) && !Pending(after), before, seen, after);
			}),
			
			// The control: a new source file in a project of the solution is a new document, and
			// still a reload.
			new("beside a solution: a new source file in a project of the solution still flags a reload", async () => {
				
				var before = await Settled();
				
				File.WriteAllText(fx.PathOf("Main/MainNew.cs"), "namespace Main;\n\npublic class MainNew { }\n");
				
				var after = await PendingWithin(TimeSpan.FromSeconds(15));
				
				return Verdict(!Pending(before) && Pending(after), before, after);
			}),
			
			// A project the solution does not hold, in a folder below one it does: Main's default
			// items take every source file below Main's directory, the nested project's included.
			// A new file there is Main's new document, whatever project file is nearest above it.
			new("beside a solution: a new source file in a project nested below a project of the solution still flags a reload", async () => {
				
				Directory.CreateDirectory(fx.PathOf("Main/Inner/Sub"));
				File.WriteAllText(fx.PathOf("Main/Inner/Inner.csproj"), Project);
				
				// The project file under Main is an input of its own; the reload it flags is run first,
				// or the answer below would be about the project file.
				var inner  = await PendingWithin(TimeSpan.FromSeconds(15));
				var before = await Settled();
				
				File.WriteAllText(fx.PathOf("Main/Inner/Sub/Deep.cs"), "namespace Main.Inner;\n\npublic class Deep { }\n");
				
				var after = await PendingWithin(TimeSpan.FromSeconds(15));
				
				return Verdict(Pending(inner) && !Pending(before) && Pending(after), inner, before, after);
			}),
			
			// A project the solution file lists whose file is not there yet: a branch that lacks it,
			// a solution edited before the project is made. The load skips it, so it is no loaded
			// project, and its file's arrival must be the reload that brings it in.
			new("beside a solution: the file of a project the solution lists and could not load still flags a reload", async () => {
				
				var edit   = await Call("roslyn_replace_in_file", new { projectPath = solution, filePath = "Out.slnx", pattern = "</Solution>", replacement = "  <Project Path=\"Late/Late.csproj\" />\n</Solution>" });
				var before = await Settled();
				
				Directory.CreateDirectory(fx.PathOf("Late"));
				File.WriteAllText(fx.PathOf("Late/Late.csproj"), Project);
				
				var after = await PendingWithin(TimeSpan.FromSeconds(15));
				
				return Verdict(edit?["applied"]?.GetValue<bool>() == true && !Pending(before) && Pending(after), edit, before, after);
			}),
		};
		
		return new TestGroup($"Project Beside Solution ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
