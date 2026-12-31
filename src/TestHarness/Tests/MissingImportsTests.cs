using System.Text.Json.Nodes;

/// <summary>
///     A project that imports a file which is not there (#707).
///     <para>
///         The load passes over such an import and says nothing: the project was held without
///         whatever the file sets and counted as healthy, while every build of it failed with
///         MSB4019. The server now reads the imports off the project files at each load and says
///         so, for the ones a build is certain to fail on. What is pinned here is where that line
///         runs (a condition, a <c>Choose</c> and a path that needs evaluating are not claimed),
///         that the finding follows the disk in both directions, and that a reload which has it
///         is taken in: the edit that caused it is as real as any other.
///     </para>
///     <para>
///         One throwaway solution, written before the first call. <c>Bad</c> imports a file
///         that is not there. <c>Deep</c> imports <c>Chain.props</c>, which is there and imports
///         one that is not. <c>Quiet</c> has three imports of files that are not there and that
///         are not claimed. <c>Good</c> has none, until a test gives it one. The tests run in
///         order: the restore first, so that nothing else makes the load unhealthy.
///     </para>
/// </summary>
static class MissingImportsTests
{
	static string Project(string body = "")
		=> $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n{body}</Project>\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("MissingImports");
		
		fx.Write("M.slnx", "<Solution>\n  <Project Path=\"Good/Good.csproj\" />\n  <Project Path=\"Bad/Bad.csproj\" />\n  <Project Path=\"Deep/Deep.csproj\" />\n  <Project Path=\"Quiet/Quiet.csproj\" />\n</Solution>\n");
		
		fx.Write("Good/Good.csproj", Project());
		fx.Write("Good/GoodType.cs", "class GoodType { }\n");
		
		// The import is on line 5.
		fx.Write("Bad/Bad.csproj", Project("  <Import Project=\"..\\Missing.props\" />\n"));
		fx.Write("Bad/BadType.cs", "class BadType { }\n");
		
		fx.Write("Deep/Deep.csproj", Project("  <Import Project=\"..\\Chain.props\" />\n"));
		fx.Write("Deep/DeepType.cs", "class DeepType { }\n");
		fx.Write("Chain.props", "<Project>\n  <Import Project=\"Gone.props\" />\n</Project>\n");
		
		// Under a condition; in a Choose; behind a property only an evaluation knows. The last is
		// set by the project itself to a directory that has the file, so a build passes.
		fx.Write("Quiet/Quiet.csproj", Project(
			"  <PropertyGroup>\n    <Where>$(MSBuildThisFileDirectory)Has\\</Where>\n  </PropertyGroup>\n" +
			"  <Import Project=\"..\\Nope1.props\" Condition=\"Exists('..\\Nope1.props')\" />\n" +
			"  <ImportGroup Condition=\"'$(Never)' == 'true'\">\n    <Import Project=\"..\\Nope2.props\" />\n  </ImportGroup>\n" +
			"  <Import Project=\"$(Where)There.props\" />\n"));
		fx.Write("Quiet/Has/There.props", "<Project />\n");
		fx.Write("Quiet/QuietType.cs", "class QuietType { }\n");
		
		var solution = fx.PathOf("M.slnx");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer?.ToJsonString() ?? "null"))})");
		
		// The finding for a project, or null.
		static JsonNode? Import(JsonNode? drift, string project)
			=> drift?["projects_with_missing_imports"]?.AsArray().FirstOrDefault(import => import?["project"]?.GetValue<string>() == project);
		
		static string Text(JsonNode? node, string property) => node?[property]?.GetValue<string>() ?? "";
		
		// The health after a call that runs a pending reload: roslyn_check_drift itself only looks.
		async Task<JsonNode?> Health()
		{
			await Call("roslyn_list_types", new { projectPath = solution });
			
			return await Call("roslyn_check_drift", new { projectPath = solution });
		}
		
		// Asks until the finding for a project is there, or gone, or the time is up: a change made
		// outside the server is reported by the watcher 300 ms after the last write at the earliest.
		async Task<JsonNode?> HealthWhen(string project, bool reported)
		{
			var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
			
			while(true) {
				
				var drift = await Health();
				
				if((Import(drift, project) is not null) == reported || DateTime.UtcNow >= until)
					
					return drift;
				
				await Task.Delay(300);
			}
		}
		
		var tests = new List<TestCase> {
			
			// The answer of the call that loads the workspace carries what the load found: nothing
			// asks about the health before the first error nobody can place. The restore after it
			// is no proof of anything, since a restore passes over an import it does not find: it
			// is here so that the missing imports are all that is wrong with the loads that follow.
			new("missing imports: the first answer about the workspace says that an import names no file", async () => {
				
				var first   = await Call("roslyn_list_types", new { projectPath = solution });
				var restore = await Call("roslyn_restore_packages", new { projectPath = solution });
				
				return Verdict(restore?["success"]?.GetValue<bool>() == true && Text(first, "_caution").Contains("An import names a file that is not there")
					&& Text(first, "_caution").Contains("Missing.props"), first, restore);
			}),
			
			// The reported state: healthy by every other count, and a build fails. The finding names
			// the project, the file and line of the import, the path as written and the file looked
			// for, and the hint sends nobody to a reload.
			new("missing imports: an import of a file that is not there makes the load unhealthy and is named", async () => {
				
				var drift = await Health();
				var bad   = Import(drift, "Bad");
				
				return Verdict(drift?["workspace_healthy"]?.GetValue<bool>() == false
					&& Text(bad, "file").Replace('\\', '/') == "Bad/Bad.csproj" && bad?["line"]?.GetValue<int>() == 5
					&& Text(bad, "import") == "..\\Missing.props" && Text(bad, "looked_for") == "Missing.props"
					&& Text(drift, "hint").Contains("import a file that is not there") && !Text(drift, "hint").Contains("Call roslyn_reload")
					&& drift?["projects_not_restored"] is null, drift);
			}),
			
			// Through a file that is there: the finding names the file that has the import, which is
			// where it is mended, not the project file.
			new("missing imports: one in a file the project imports is named with that file", async () => {
				
				var drift = await Health();
				var deep  = Import(drift, "Deep");
				
				return Verdict(Text(deep, "file") == "Chain.props" && deep?["line"]?.GetValue<int>() == 2 && Text(deep, "looked_for") == "Gone.props", drift);
			}),
			
			// Where the line runs: nothing is said of an import a condition may keep out, or of one
			// whose path the text does not settle. Said of one, a project that builds was unhealthy.
			new("missing imports: an import under a condition, in a group under one, or behind a property is not claimed", async () => {
				
				var drift = await Health();
				
				return Verdict(Import(drift, "Bad") is not null && Import(drift, "Quiet") is null && Import(drift, "Good") is null, drift);
			}),
			
			// The file arrives, written outside the server: a props file flags a reload, and the
			// load after it no longer has the finding.
			new("missing imports: creating the file clears the finding", async () => {
				
				fx.Write("Missing.props", "<Project />\n");
				
				var drift = await HealthWhen("Bad", reported: false);
				
				return Verdict(Import(drift, "Bad") is null && Import(drift, "Deep") is not null, drift);
			}),
			
			// The other direction, and the reason the finding is no part of what a reload is weighed
			// by: a project that loaded well is given a bad import. Counted as worse than the live
			// workspace, that reload was discarded, and the server went on answering from the
			// project file as it was. The source file written with it shows that it was taken in.
			new("missing imports: a reload that brings one in is taken, not discarded", async () => {
				
				var edit = await Call("roslyn_replace_in_file", new { projectPath = solution, filePath = "Good/Good.csproj", pattern = "</Project>", replacement = "  <Import Project=\"Absent.props\" />\n</Project>" });
				
				fx.Write("Good/Later.cs", "class LaterType { }\n");
				
				var drift = await HealthWhen("Good", reported: true);
				var types = await Call("roslyn_list_types", new { projectPath = solution });
				
				return Verdict(edit?["applied"]?.GetValue<bool>() == true && Import(drift, "Good") is not null
					&& (types?["types"]?.ToJsonString() ?? "").Contains("LaterType")
					&& !Text(drift, "last_unhealthy_load").Contains("Reload discarded"), edit, drift, types);
			}),
		};
		
		return new TestGroup($"Missing Imports ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
