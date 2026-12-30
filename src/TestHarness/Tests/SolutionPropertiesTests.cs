using System.Text.Json.Nodes;

/// <summary>
///     A project of a solution is told its solution (#697): <c>SolutionDir</c> and the four
///     properties beside it, which MSBuild sets for every project of a solution it builds.
///     <para>
///         A project that imports <c>$(SolutionDir)Shared.props</c> evaluates only with that. An
///         <c>.slnx</c> is loaded project by project, and a command on one project names no
///         solution, so the project loaded with MSBuild's failure and default options, and its
///         restore and build alone failed with MSB4019.
///     </para>
///     <para>
///         One throwaway directory, written before the first call, with three solutions that
///         each have one project and a <c>Shared.props</c> beside the solution file, which
///         defines a compilation symbol; the project's one source file declares a type by that
///         symbol, so the type a listing names says which props file the load imported.
///         <c>Sol Dir</c> has an <c>.slnx</c>, and a space in its name, since the directory ends
///         in a separator and goes on a command line. <c>Legacy</c> has an <c>.sln</c>, where
///         Roslyn sets the directory itself and the server now sets it too. <c>Pinned</c> has a
///         config file that sets <c>SolutionDir</c> to another directory, which must win. The
///         tests of <c>Sol Dir</c> run in order: the restore is what the load's health and the
///         build stand on.
///     </para>
/// </summary>
static class SolutionPropertiesTests
{
	const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <Import Project=\"$(SolutionDir)Shared.props\" />\n</Project>\n";
	
	const string Probe = "#if FROM_SOLUTION\nclass WithSolutionDir { }\n#elif FROM_SETTING\nclass WithSetDir { }\n#else\nclass WithoutSolutionDir { }\n#endif\n";
	
	static string Defining(string symbol)
		=> $"<Project>\n  <PropertyGroup>\n    <DefineConstants>$(DefineConstants);{symbol}</DefineConstants>\n  </PropertyGroup>\n</Project>\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("SolutionProperties");
		
		fx.Write("Sol Dir/One.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
		fx.Write("Sol Dir/Shared.props", Defining("FROM_SOLUTION"));
		fx.Write("Sol Dir/App/App.csproj", Project);
		fx.Write("Sol Dir/App/Probe.cs", Probe);
		
		fx.Write("Legacy/Two.sln",
			"\nMicrosoft Visual Studio Solution File, Format Version 12.00\n" +
			"Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Lib\", \"Lib\\Lib.csproj\", \"{6F0E2B0C-52A1-4E0B-9D5C-3B1F6A7C8D90}\"\nEndProject\n");
		fx.Write("Legacy/Shared.props", Defining("FROM_SOLUTION"));
		fx.Write("Legacy/Lib/Lib.csproj", Project);
		fx.Write("Legacy/Lib/Probe.cs", Probe);
		
		// The directory as a setting names it: forward slashes, which a JSON string takes as they are.
		var elsewhere = fx.PathOf("Elsewhere").Replace('\\', '/') + "/";
		
		fx.Write("Elsewhere/Shared.props", Defining("FROM_SETTING"));
		fx.Write("Pinned/.madq_roslynmcp.json", $"{{ \"properties\": {{ \"SolutionDir\": \"{elsewhere}\" }} }}\n");
		fx.Write("Pinned/Three.slnx", "<Solution>\n  <Project Path=\"Tool/Tool.csproj\" />\n</Solution>\n");
		fx.Write("Pinned/Shared.props", Defining("FROM_SOLUTION"));
		fx.Write("Pinned/Tool/Tool.csproj", Project);
		fx.Write("Pinned/Tool/Probe.cs", Probe);
		
		fx.Write("PinnedLegacy/.madq_roslynmcp.json", $"{{ \"properties\": {{ \"SolutionDir\": \"{elsewhere}\" }} }}\n");
		fx.Write("PinnedLegacy/Four.sln",
			"\nMicrosoft Visual Studio Solution File, Format Version 12.00\n" +
			"Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Old\", \"Old\\Old.csproj\", \"{0B7C1D2E-3F40-4A5B-8C6D-7E8F9A0B1C2D}\"\nEndProject\n");
		fx.Write("PinnedLegacy/Shared.props", Defining("FROM_SOLUTION"));
		fx.Write("PinnedLegacy/Old/Old.csproj", Project);
		fx.Write("PinnedLegacy/Old/Probe.cs", Probe);
		
		var one = Path.GetFullPath(fx.PathOf("Sol Dir/One.slnx"));
		var app = fx.PathOf("Sol Dir/App/App.csproj");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer?.ToJsonString() ?? "null"))})");
		
		static bool Lists(JsonNode? types, string name) => (types?["types"]?.ToJsonString() ?? "").Contains($"class {name}\"");
		
		static string? Value(JsonNode? info, string name)
			=> info?["properties"]?.AsArray().FirstOrDefault(property => property?["name"]?.GetValue<string>() == name)?["value"]?.GetValue<string>();
		
		var tests = new List<TestCase> {
			
			// What the tests after it stand on, and no proof by itself: a restore passes over an
			// import it does not find, so this one succeeded before the project was told its
			// solution too. It is here as the command that must go on working with the properties
			// on its command line, a directory with a space in them.
			new("solution properties: a restore of one project of a solution still succeeds", async () => {
				
				var restore = await Call("roslyn_restore_packages", new { projectPath = app });
				
				return Verdict(restore?["success"]?.GetValue<bool>() == true, restore);
			}),
			
			// The load of an .slnx, which opens each project on its own: the type is the one
			// under the symbol the solution's props file defines, and MSBuild did not fail on the
			// project file, which a health check after the restore's reload says.
			new("solution properties: a project of an .slnx is loaded with what it imports by SolutionDir", async () => {
				
				var types = await Call("roslyn_list_types", new { projectPath = one });
				var drift = await Call("roslyn_check_drift", new { projectPath = one });
				
				return Verdict(Lists(types, "WithSolutionDir") && !Lists(types, "WithoutSolutionDir") && drift?["workspace_healthy"]?.GetValue<bool>() == true, types, drift);
			}),
			
			// forceBuild: what is asked is the command line of the build, whatever the Roslyn
			// check makes of the project.
			new("solution properties: a build of one project of a solution succeeds", async () => {
				
				var build = await Call("roslyn_build_project", new { projectPath = app, forceBuild = true });
				
				return Verdict(build?["succeeded"]?.GetValue<bool>() == true && build?["build_skipped"]?.GetValue<bool>() != true, build);
			}),
			
			// The same command line through another command, which evaluates the project too.
			new("solution properties: a clean of one project of a solution succeeds", async () => {
				
				var clean = await Call("roslyn_clean_solution", new { projectPath = app });
				
				return Verdict(clean?["success"]?.GetValue<bool>() == true, clean);
			}),
			
			// All five, as MSBuild gives them: the directory with its separator, the file with
			// and without its directory and extension.
			new("solution properties: an evaluation of one project answers the five properties of its solution", async () => {
				
				var info      = await Call("roslyn_get_project_info", new { projectPath = app, properties = new[] { "SolutionDir", "SolutionPath", "SolutionName", "SolutionFileName", "SolutionExt" } });
				var directory = Path.GetDirectoryName(one) + Path.DirectorySeparatorChar;
				
				return Verdict(
					string.Equals(Value(info, "SolutionDir"), directory, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(Value(info, "SolutionPath"), one, StringComparison.OrdinalIgnoreCase)
					&& Value(info, "SolutionName") == "One" && Value(info, "SolutionFileName") == "One.slnx" && Value(info, "SolutionExt") == ".slnx", info);
			}),
			
			// An .sln is opened by Roslyn, which sets the directory itself: the server's own
			// value beside it must not fail the load.
			new("solution properties: a project of an .sln is still loaded with what it imports by SolutionDir", async () => {
				
				var types = await Call("roslyn_list_types", new { projectPath = fx.PathOf("Legacy/Two.sln") });
				
				return Verdict(Lists(types, "WithSolutionDir") && !Lists(types, "WithoutSolutionDir"), types);
			}),
			
			// A SolutionDir the session sets is the one a project gets: the props file beside the
			// solution defines one symbol and the one in the directory the setting names another.
			new("solution properties: a SolutionDir the session sets wins over the solution's", async () => {
				
				var types = await Call("roslyn_list_types", new { projectPath = fx.PathOf("Pinned/Three.slnx") });
				
				return Verdict(Lists(types, "WithSetDir") && !Lists(types, "WithSolutionDir"), types);
			}),
		};
		
		// The limit of the rule above: Roslyn opens an .sln itself and sets the directory over a
		// property the workspace was created with, so the load has the solution's. What is pinned
		// is that a command on the project then has it too: with the session's on its command line
		// the project was evaluated as the load did not evaluate it.
		tests.Add(new("solution properties: in an .sln the solution's directory stays, for the load and for a command alike", async () => {
			
			var four  = Path.GetFullPath(fx.PathOf("PinnedLegacy/Four.sln"));
			var types = await Call("roslyn_list_types", new { projectPath = four });
			var info  = await Call("roslyn_get_project_info", new { projectPath = fx.PathOf("PinnedLegacy/Old/Old.csproj"), properties = new[] { "SolutionDir" } });
			
			return Verdict(Lists(types, "WithSolutionDir") && !Lists(types, "WithSetDir")
				&& string.Equals(Value(info, "SolutionDir"), Path.GetDirectoryName(four) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), types, info);
		}));
		
		return new TestGroup($"Solution Properties ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
