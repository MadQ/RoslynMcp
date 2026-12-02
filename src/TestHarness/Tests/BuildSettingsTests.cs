using System.Text.Json.Nodes;

/// <summary>
///     Covers the configuration and the MSBuild properties a workspace is loaded, restored and
///     built under (#603): <c>--configuration</c> / <c>--property</c>, their environment
///     variables, and <c>configuration</c> / <c>properties</c> in <c>.madq_roslynmcp.json</c>.
///     <para>
///         The report: a solution whose projects reference packages under one configuration and
///         projects under another could only be loaded under the default one, whatever had been
///         restored, and nothing said so. The fixtures need no package and no feed: what a
///         configuration and a property change here is a preprocessor symbol, and a source file
///         holds an error wherever the symbol is missing. <c>REFS</c> is defined under the
///         configuration <c>DebugRefs</c> and <c>BLUE</c> under the property <c>Flavor=blue</c>,
///         so a load that got both has no error, one that got neither has two, and each test can
///         say which of the two did not arrive.
///     </para>
///     <para>
///         Fixture <c>fromFile</c> has the settings in its config file, beside six entries
///         that must be refused (<c>Configuration</c> and <c>TargetFramework</c> as properties,
///         values that would set a second property, and a name MSBuild does not take). Fixture <c>plain</c> is the same
///         project without a config file: the control for the harness's own server, and the
///         root of a server started with the settings on its command line, with an environment
///         variable that names another flavor to show that the command line's list wins whole.
///         Fixture <c>refs</c> is the state of the report for the restore: a package that exists
///         nowhere, referenced under every configuration but <c>DebugRefs</c>. A restore under
///         <c>DebugRefs</c> needs nothing and succeeds; under any other it fails on the package.
///         Fixture <c>inSolution</c> is a project under a solution file that declares no
///         configurations of its own, so it has Debug and Release: a command on that solution
///         under <c>DebugRefs</c> fails in MSBuild, and the answer must say why.
///     </para>
///     Every fixture is written before the server first sees it.
/// </summary>
static class BuildSettingsTests
{
	// The symbols a load must have been given for the source to have no error.
	const string Symbols = """
		<PropertyGroup Condition="'$(Configuration)' == 'DebugRefs'"><DefineConstants>$(DefineConstants);REFS</DefineConstants></PropertyGroup>
		<PropertyGroup Condition="'$(Flavor)' == 'blue'"><DefineConstants>$(DefineConstants);BLUE</DefineConstants></PropertyGroup>
		""";
	
	// One error per symbol that is missing, each in a type that names the symbol.
	const string Source = "#if !REFS\nclass WithoutRefs { int number = \"text\"; }\n#endif\n#if !BLUE\nclass WithoutBlue { int number = \"text\"; }\n#endif\nclass Always { }\n";
	
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fromFile = TestFixtures.NewMsBuildProject("SettingsFromFile", extraProjectXml: Symbols);
		var plain    = TestFixtures.NewMsBuildProject("SettingsPlain", extraProjectXml: Symbols);
		var refs     = TestFixtures.NewMsBuildProject("SettingsRefs", extraProjectXml:
			"""<ItemGroup><PackageReference Include="Fake.Gateway" Version="2.0.1" Condition="'$(Configuration)' != 'DebugRefs'" /></ItemGroup>""");
		
		fromFile.Write("Code.cs", Source);
		plain.Write("Code.cs", Source);
		refs.Write("Code.cs", "class Whole { }\n");
		
		// Six entries the server must leave out, and the one it takes. The last is a property
		// MSBuild reserves: taken, it would fail the load this group's second test asserts on. A ',' splits a value on a
		// dotnet command line as a ';' does, and MSBuild refuses a '.' in a name it is to set: each
		// would load and then fail, or change, every command.
		fromFile.Write(".madq_roslynmcp.json", """
			{
			  "configuration": "DebugRefs",
			  "properties": { "Configuration": "Release", "TargetFramework": "net48", "Twice": "a;Flavor=red", "Comma": "a,Flavor=red", "Dotted.Name": "1", "MSBuildProjectDirectory": "x", "Flavor": "blue" }
			}
			""");
		refs.Write(".madq_roslynmcp.json", "{ \"configuration\": \"DebugRefs\" }\n");
		
		var inSolution = TestFixtures.NewMsBuildProject("SettingsSln");
		
		inSolution.Write("Code.cs", "class Whole { }\n");
		inSolution.Write("Settings.slnx", $"<Solution>\n  <Project Path=\"{Path.GetFileName(inSolution.Csproj!)}\" />\n</Solution>\n");
		inSolution.Write(".madq_roslynmcp.json", "{ \"configuration\": \"DebugRefs\" }\n");
		
		// Restored outside the server, so that the loads below are of restored projects. Not
		// refs: its restore is the test.
		var setupProblem = await LoadErrorsTests.RestoreAsync(fromFile.Csproj!)
			?? await LoadErrorsTests.RestoreAsync(plain.Csproj!);
		
		if(setupProblem is null)
			foreach(var fx in new[] { fromFile, plain, refs })
				await fx.WarmAsync(ctx);
		
		// A server of its own for the command line: the harness's server has no such arguments.
		var logPath = Path.Combine(TestFixtures.TempRoot, "logs", $"settings-{Guid.NewGuid():N}.log");
		
		var (process, own) = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, plain.Dir, logPath,
			new Dictionary<string, string> { ["ROSLYNMCP_PROPERTIES"] = "Flavor=red", ["ROSLYNMCP_CONFIGURATION"] = "Release" },
			$"--configuration DebugRefs --property Flavor=blue --root \"{plain.Dir}\"");
		
		// And one for the environment alone, which the first never lets decide.
		var (envProcess, envOwn) = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, plain.Dir, Path.Combine(TestFixtures.TempRoot, "logs", $"settings-env-{Guid.NewGuid():N}.log"),
			new Dictionary<string, string> { ["ROSLYNMCP_PROPERTIES"] = "Flavor=blue;Comma=a,b", ["ROSLYNMCP_CONFIGURATION"] = "DebugRefs" },
			$"--root \"{plain.Dir}\"");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static string[] ErrorTypes(JsonNode? answer) =>
			answer?["files"] is JsonArray files
				? [..files
					.SelectMany(file => file?["in"] as JsonArray ?? [])
					.Select(group => group?["declaration"]?.GetValue<string>() ?? "")
					.Order(StringComparer.Ordinal)]
				: [];
		
		static string Show(JsonNode? node) => node?.ToJsonString() ?? "none";
		
		// The workspace of a fixture among the ones roslyn_info lists, by the fixture's directory.
		static JsonNode? Held(JsonNode? info, FixtureProject fx) =>
			(info?["workspaces"] as JsonArray)?.FirstOrDefault(held =>
				held?["root"]?.GetValue<string>().Replace('\\', '/').TrimEnd('/').EndsWith(Path.GetFileName(fx.Dir.TrimEnd('/', '\\')), StringComparison.Ordinal) == true);
		
		var tests = new List<TestCase> {
			
			// The control first: without settings the source has both errors, so that "no error"
			// below is the settings' doing and not a fixture that never had any.
			new("build settings: without a setting the project is loaded as MSBuild evaluates it by default", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Call("roslyn_get_diagnostics", new { projectPath = plain.Csproj, severity = "error" });
				var info   = await Call("roslyn_info", new { });
				
				return answer?["error_count"]?.GetValue<int>() == 2 && Held(info, plain) is { } held && held["loaded_under"] is null && info?["build_settings"] is null
					? (true, "PASS  (both errors, and no loaded_under or build_settings)")
					: (false, $"FAIL  (expected the two errors and no settings named: {Show(answer)}; {Show(Held(info, plain))})");
			}),
			
			// The config file's configuration and its one valid property reach the load: neither
			// error is there. roslyn_info names what the workspace was loaded under and where it
			// came from, with exactly the property that was taken: Configuration and
			// TargetFramework are no properties here, and a value with ';' would set a second one.
			new("build settings: the config file's configuration and properties reach the load, and roslyn_info names them", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Call("roslyn_get_diagnostics", new { projectPath = fromFile.Csproj, severity = "error" });
				
				if(answer?["error_count"]?.GetValue<int>() != 0)
					
					return (false, $"FAIL  (the load did not get both settings; errors in: {string.Join(", ", ErrorTypes(answer))}: {Show(answer)})");
				
				var under = Held(await Call("roslyn_info", new { }), fromFile)?["loaded_under"];
				
				return under?["configuration"]?.GetValue<string>() == "DebugRefs"
					&& under["configuration_source"]?.GetValue<string>() == ".madq_roslynmcp.json"
					&& under["properties"] is JsonObject { Count: 1 } properties && properties["Flavor"]?.GetValue<string>() == "blue"
					&& under["properties_source"]?.GetValue<string>() == ".madq_roslynmcp.json"
					? (true, "PASS  (no error; loaded_under names DebugRefs and Flavor=blue alone, from the file)")
					: (false, $"FAIL  (loaded_under is not DebugRefs with Flavor=blue alone from the file: {Show(under)})");
			}),
			
			// An evaluation is made as the workspace is loaded, so the answer is about the project
			// the other tools see; a configuration the call names takes the place of the
			// session's, and the session's properties still apply.
			new("build settings: roslyn_get_project_info evaluates under the session's settings, and a call's configuration replaces the session's", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				static string Value(JsonNode? answer, string name) =>
					(answer?["properties"] as JsonArray)?.FirstOrDefault(property => property?["name"]?.GetValue<string>() == name)?["value"]?.GetValue<string>() ?? "";
				
				string[] asked = ["Configuration", "Flavor", "DefineConstants"];
				
				var session = await Call("roslyn_get_project_info", new { projectPath = fromFile.Csproj, properties = asked });
				var release = await Call("roslyn_get_project_info", new { projectPath = fromFile.Csproj, properties = asked, configuration = "Release" });
				
				if(Value(session, "Configuration") != "DebugRefs" || Value(session, "Flavor") != "blue" || !Value(session, "DefineConstants").Contains("REFS") || session?["loaded_under"]?["configuration"]?.GetValue<string>() != "DebugRefs")
					
					return (false, $"FAIL  (not evaluated under DebugRefs and Flavor=blue, or loaded_under is missing: {Show(session)})");
				
				return Value(release, "Configuration") == "Release" && Value(release, "Flavor") == "blue" && !Value(release, "DefineConstants").Contains("REFS") && Value(release, "DefineConstants").Contains("BLUE")
					? (true, "PASS  (the session's by default; Release when asked, with the session's property)")
					: (false, $"FAIL  (expected Release without REFS and with BLUE: {Show(release)})");
			}),
			
			// A build is the load's configuration too: the output is where that configuration
			// puts it, and nothing is built under the default one.
			new("build settings: roslyn_build_project builds the configuration the workspace is loaded under", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Call("roslyn_build_project", new { projectPath = fromFile.Csproj });
				var name   = Path.GetFileNameWithoutExtension(fromFile.Csproj!) + ".dll";
				var built  = File.Exists(Path.Combine(fromFile.Dir, "bin", "DebugRefs", "net10.0", name));
				var other  = Directory.Exists(Path.Combine(fromFile.Dir, "bin", "Debug"));
				
				return answer?["succeeded"]?.GetValue<bool>() == true && built && !other
					? (true, "PASS  (built to bin/DebugRefs, nothing under bin/Debug)")
					: (false, $"FAIL  (succeeded with bin/DebugRefs/net10.0/{name}: {built}; a bin/Debug: {other}; {Show(answer)})");
			}),
			
			// A clean removes what that build recorded, so it must be the same configuration's:
			// under the default one it would find nothing to delete and the assembly would stay.
			// Runs after the build above, whose output it deletes.
			new("build settings: roslyn_clean_solution cleans the configuration the workspace is loaded under", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var assembly = Path.Combine(fromFile.Dir, "bin", "DebugRefs", "net10.0", Path.GetFileNameWithoutExtension(fromFile.Csproj!) + ".dll");
				
				if(!File.Exists(assembly))
					
					return (false, "FAIL  (nothing to clean: the build test before this one left no assembly under bin/DebugRefs)");
				
				var answer = await Call("roslyn_clean_solution", new { projectPath = fromFile.Csproj });
				
				return !File.Exists(assembly)
					? (true, "PASS  (the assembly under bin/DebugRefs is gone)")
					: (false, $"FAIL  (the assembly under bin/DebugRefs is still there: {Show(answer)})");
			}),
			
			// A solution's answer lists every project, and went without the settings altogether:
			// under a session configuration it read like one under the defaults. Said once for
			// the solution, since a workspace has one setting for all its projects.
			new("build settings: roslyn_get_project_info names the settings once for a solution", async () =>
			{
				var answer = await Call("roslyn_get_project_info", new { projectPath = inSolution.PathOf("Settings.slnx") });
				
				return answer?["loaded_under"]?["configuration"]?.GetValue<string>() == "DebugRefs"
					&& answer["projects"] is JsonArray { Count: 1 } projects && projects[0]?["loaded_under"] is null
					? (true, "PASS  (loaded_under on the solution's answer, not repeated on its project)")
					: (false, $"FAIL  (expected loaded_under with DebugRefs on the answer and none on the project: {Show(answer)})");
			}),
			
			// A workspace loads each project on its own, so a configuration only the projects
			// declare loads; a command on the solution asks the solution file, which has Debug and
			// Release. MSBuild's MSB4126 alone does not say that the name is the session's, nor
			// what to do, and the restore is the remedy other hints send an agent to.
			new("build settings: a command on a solution without the session's configuration says so", async () =>
			{
				var answer  = await Call("roslyn_restore_packages", new { projectPath = inSolution.PathOf("Settings.slnx") });
				var message = answer?["Message"]?.GetValue<string>() ?? answer?["message"]?.GetValue<string>() ?? "";
				
				return message.Contains("MSB4126") && message.Contains("configuration 'DebugRefs' (.madq_roslynmcp.json)") && !message.Contains("platform '") && message.Contains("pass a project file as projectPath")
					? (true, "PASS  (the failed restore names the configuration, its source and the two remedies)")
					: (false, $"FAIL  (expected a failed restore that names DebugRefs, where it is set and what to do: {Show(answer)})");
			}),
			
			// The state of the report, repaired by the tool the hint names. The project was never
			// restored. Under DebugRefs its one package is not referenced, so the restore needs
			// nothing and succeeds, and the reload it flags finds a restored project. Under any
			// other configuration the restore would fail on a package that exists nowhere.
			new("build settings: roslyn_restore_packages restores under the session's configuration", async () =>
			{
				var before  = await Call("roslyn_check_drift", new { projectPath = refs.Csproj });
				var restore = await Call("roslyn_restore_packages", new { projectPath = refs.Csproj });
				
				if(restore?["Success"]?.GetValue<bool>() != true && restore?["success"]?.GetValue<bool>() != true)
					
					return (false, $"FAIL  (the restore failed, as one under another configuration would: {Show(restore)})");
				
				var message = restore?["Message"]?.GetValue<string>() ?? restore?["message"]?.GetValue<string>() ?? "";
				
				// The restore flags a reload, which the next call that needs a compilation runs;
				// the drift check alone would only report it as pending.
				await Call("roslyn_get_diagnostics", new { projectPath = refs.Csproj, take = 0 });
				
				var after   = await Call("roslyn_check_drift", new { projectPath = refs.Csproj });
				
				return before?["projects_not_restored"] is JsonArray { Count: 1 } && message.Contains("configuration DebugRefs") && after?["projects_not_restored"] is null && after?["workspace_healthy"]?.GetValue<bool>() == true
					? (true, "PASS  (not restored before; restored under DebugRefs, said so, and healthy after)")
					: (false, $"FAIL  (before: {Show(before)}; restore: {Show(restore)}; after: {Show(after)})");
			}),
			
			// The same settings from the command line, in a server of its own, where the
			// environment names another configuration and another flavor: the command line wins,
			// each setting whole. build_settings names what the session set and by which setting.
			new("build settings: --configuration and --property reach the load and win over the environment", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				if(own is null)
					
					return (false, "FAIL  (the server with --configuration and --property did not answer initialize)");
				
				var answer = await own.CallToolJsonAsync("roslyn_get_diagnostics", new { severity = "error" });
				
				if(answer?["error_count"]?.GetValue<int>() != 0)
					
					return (false, $"FAIL  (the load did not get both settings; errors in: {string.Join(", ", ErrorTypes(answer))}: {Show(answer)})");
				
				var set = (await own.CallToolJsonAsync("roslyn_info", new { }))?["build_settings"];
				
				return set?["configuration"]?.GetValue<string>() == "DebugRefs"
					&& set["configuration_source"]?.GetValue<string>() == "--configuration"
					&& set["properties"] is JsonObject { Count: 1 } properties && properties["Flavor"]?.GetValue<string>() == "blue"
					&& set["properties_source"]?.GetValue<string>() == "--property"
					? (true, "PASS  (no error; build_settings names DebugRefs and Flavor=blue from the command line)")
					: (false, $"FAIL  (build_settings is not DebugRefs and Flavor=blue from the command line: {Show(set)})");
			}),
		};
		
		// The environment alone, in a third server: nothing on the command line, so the variables
		// decide. One of the two properties has a ',' in its value and must be left out.
		tests.Add(new("build settings: ROSLYNMCP_CONFIGURATION and ROSLYNMCP_PROPERTIES reach the load on their own", async () =>
		{
			if(setupProblem is not null)
				
				return Skip.SetupUnavailable(setupProblem);
			
			if(envOwn is null)
				
				return (false, "FAIL  (the server with the environment variables did not answer initialize)");
			
			var answer = await envOwn.CallToolJsonAsync("roslyn_get_diagnostics", new { severity = "error" });
			var set    = (await envOwn.CallToolJsonAsync("roslyn_info", new { }))?["build_settings"];
			
			return answer?["error_count"]?.GetValue<int>() == 0
				&& set?["configuration_source"]?.GetValue<string>() == "ROSLYNMCP_CONFIGURATION"
				&& set["properties"] is JsonObject { Count: 1 } properties && properties["Flavor"]?.GetValue<string>() == "blue"
				&& set["properties_source"]?.GetValue<string>() == "ROSLYNMCP_PROPERTIES"
				? (true, "PASS  (no error; build_settings names the two variables, with Flavor=blue alone)")
				: (false, $"FAIL  (errors: {Show(answer)}; build_settings: {Show(set)})");
		}));
		
		return new TestGroup($"Build Settings ({tests.Count} tests)", tests, Teardown: async () => {
			
			await DefaultWorkspaceTests.StopServerAsync(process, own);
			await DefaultWorkspaceTests.StopServerAsync(envProcess, envOwn);
			
			foreach(var fx in new[] { fromFile, plain, refs, inSolution })
				fx.Dispose();
		});
	}
}
