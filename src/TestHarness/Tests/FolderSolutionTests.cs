using System.Text.Json.Nodes;

/// <summary>
///     What a folder given as <c>projectPath</c> stands for when it holds a solution (#656). Only a
///     project file was looked for in it, so a repository's folder, with its solution and the
///     projects in folders below, was loaded as loose sources: no references, no type
///     information, and a caution that named the solution in that very folder and asked for the
///     call to be made again. Agents reported it four times, each for a repository other than
///     the session's own, where the folder is what one has at hand.
///     <para>
///         Loose sources and a loaded solution both find a class by a text search, so no test
///         here takes a hit for proof. Two things tell them apart: the caution that every answer
///         from an AdhocWorkspace carries (<c>AdhocWorkspace in use</c>), and
///         <c>roslyn_get_project_info</c>, which names a target framework only for a project
///         MSBuild loaded. A caution as such is not asserted to be absent: a fixture that was
///         never restored may rightly have one of its own.
///     </para>
///     <para>
///         Four folders, each written before the first tool call, none restored, nothing mocked:
///         one solution with its project below it; one solution beside two project files, which
///         was refused as "multiple projects"; two solutions of which the config file pins one;
///         and two solutions with none pinned, which must stay what it was, since the server
///         cannot know which is meant. The folder inside a repository, which also stays loose
///         sources, is not built here: nothing about it changed.
///     </para>
/// </summary>
static class FolderSolutionTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		const string project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
		const string adhoc   = "AdhocWorkspace in use";
		
		var one = TestFixtures.NewAdhocDir("FolderOneSolution");
		
		one.Write("One.slnx", "<Solution>\n  <Project Path=\"App/FolderOneApp.csproj\" />\n</Solution>\n");
		one.Write("App/FolderOneApp.csproj", project);
		one.Write("App/Thing.cs", "public class FolderOneThing { }\n");
		
		// Two project files in the folder itself. Each compiles only its own file, or both would
		// declare both classes.
		var beside = TestFixtures.NewAdhocDir("FolderBesideProjects");
		
		beside.Write("Beside.slnx", "<Solution>\n  <Project Path=\"First.csproj\" />\n  <Project Path=\"Second.csproj\" />\n</Solution>\n");
		beside.Write("First.csproj", project.Replace("</PropertyGroup>", "  <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n  </PropertyGroup>\n  <ItemGroup><Compile Include=\"First.cs\" /></ItemGroup>"));
		beside.Write("Second.csproj", project.Replace("</PropertyGroup>", "  <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n  </PropertyGroup>\n  <ItemGroup><Compile Include=\"Second.cs\" /></ItemGroup>"));
		beside.Write("First.cs", "public class FolderBesideFirst { }\n");
		beside.Write("Second.cs", "public class FolderBesideSecond { }\n");
		
		// The pinned solution is the second by name and lists the one project: taking the first
		// would load a solution without it.
		var pinned = TestFixtures.NewAdhocDir("FolderPinnedSolution");
		
		pinned.Write(".madq_roslynmcp.json", "{ \"solution\": \"Wanted.slnx\" }\n");
		pinned.Write("Other.slnx", "<Solution>\n</Solution>\n");
		pinned.Write("Wanted.slnx", "<Solution>\n  <Project Path=\"App/FolderPinnedApp.csproj\" />\n</Solution>\n");
		pinned.Write("App/FolderPinnedApp.csproj", project);
		pinned.Write("App/Thing.cs", "public class FolderPinnedThing { }\n");
		
		var two = TestFixtures.NewAdhocDir("FolderTwoSolutions");
		
		two.Write("Alpha.slnx", "<Solution>\n  <Project Path=\"App/FolderTwoApp.csproj\" />\n</Solution>\n");
		two.Write("Beta.slnx", "<Solution>\n  <Project Path=\"App/FolderTwoApp.csproj\" />\n</Solution>\n");
		two.Write("App/FolderTwoApp.csproj", project);
		two.Write("App/Thing.cs", "public class FolderTwoThing { }\n");
		
		static string Caution(JsonNode? answer) => answer?["_caution"]?.GetValue<string>() ?? "";
		
		// What both of the changed answers must show for a folder: a hit without the caution of
		// loose sources, and a project MSBuild loaded.
		async Task<(bool Ok, string Seen)> LoadedAsSolutionAsync(string folder, string className)
		{
			var search = await ctx.CallToolJsonAsync("roslyn_search_files", new { pattern = className, projectPath = folder });
			var info   = await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = folder });
			var found  = search?.ToJsonString() ?? "";
			var said   = info?.ToJsonString() ?? "";
			
			var ok = search?["error"] is null && found.Contains(className) && !Caution(search).Contains(adhoc)
				&& info?["error"] is null && said.Contains("net10.0");
			
			return (ok, $"search: {found} | project info: {said}");
		}
		
		var tests = new List<TestCase> {
			
			// The reported case. Before the fix the search answered from loose sources with the
			// caution, and the project info named no target framework.
			new("folder as projectPath: one solution in it is loaded, not loose sources", async () =>
			{
				var (ok, seen) = await LoadedAsSolutionAsync(one.Dir, "FolderOneThing");
				
				return ok ? (true, "PASS") : (false, $"FAIL  ({seen})");
			}),
			
			// Both projects' classes, so that the answer is the solution's and not one of the two
			// project files picked by name. Before the fix this was an error naming both files.
			new("folder as projectPath: one solution beside several project files is loaded, not refused", async () =>
			{
				var (first, seenFirst)   = await LoadedAsSolutionAsync(beside.Dir, "FolderBesideFirst");
				var (second, seenSecond) = await LoadedAsSolutionAsync(beside.Dir, "FolderBesideSecond");
				
				return first && second ? (true, "PASS") : (false, $"FAIL  ({seenFirst} || {seenSecond})");
			}),
			
			new("folder as projectPath: of several solutions the pinned one is loaded", async () =>
			{
				var (ok, seen) = await LoadedAsSolutionAsync(pinned.Dir, "FolderPinnedThing");
				
				return ok ? (true, "PASS") : (false, $"FAIL  ({seen})");
			}),
			
			// The other side: nothing says which of two solutions is meant, so the folder stays
			// loose sources and the caution says why. A rule that took the first by name would
			// pass every test above and fail here.
			new("folder as projectPath: several solutions, none pinned, stay loose sources with the reason", async () =>
			{
				var search  = await ctx.CallToolJsonAsync("roslyn_search_files", new { pattern = "FolderTwoThing", projectPath = two.Dir });
				var caution = Caution(search);
				
				return search?["error"] is null && caution.Contains(adhoc) && caution.Contains("more than one solution") && caution.Contains("Alpha.slnx")
					? (true, "PASS")
					: (false, $"FAIL  (answer: {search?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Folder Solution ({tests.Count} tests)", tests, Teardown: () => { one.Dispose(); beside.Dispose(); pinned.Dispose(); two.Dispose(); return Task.CompletedTask; });
	}
}
