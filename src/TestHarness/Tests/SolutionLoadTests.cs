using System.Text.Json.Nodes;

/// <summary>
///     How a <c>.slnx</c> solution is loaded project by project (#557). The server reads the
///     solution file and opens each project it lists; opening a project also loads the projects it
///     references. A project listed after one that references it was therefore opened a second time,
///     which Roslyn refuses with <c>'Name' is already part of the workspace</c>, and the load logged
///     <c>Skipped Name.csproj: ArgumentException</c> for it: seven of 22 projects in one real
///     solution, on every load, each after a second evaluation of the project by MSBuild.
///     <para>
///         Two things are pinned, on a solution of four projects that is loaded once:
///     </para>
///     <list type="bullet">
///         <item>
///             Two different project files with <b>one name</b> both load.
///             <c>Client/SlnLoadCommon.csproj</c> and <c>Server/SlnLoadCommon.csproj</c> each
///             declare a type of their own, and both types are listed. Roslyn's message names the
///             project, which read as if the refusal went by name; a project skipped for its name
///             would be missing from the workspace without a warning.
///         </item>
///         <item>
///             A project that an earlier one brought in as its reference is <b>not opened again</b>:
///             the log has no <c>Skipped</c> line for <c>SlnLoadLib.csproj</c>, which the solution
///             lists after <c>SlnLoadApp.csproj</c>, its referrer. The check requires the log line
///             of this load in which the referrer holds the library as a project, so neither a log
///             without the load nor a load that did not resolve the reference can pass it.
///         </item>
///     </list>
///     <para>
///         The projects are never restored: which projects a load holds does not depend on their
///         packages, and a restore would cost more than the tests. The fixture is written before the
///         first tool call and nothing is mocked.
///     </para>
/// </summary>
static class SolutionLoadTests
{
	internal static TestGroup Build(TestContext ctx, string serverLogDir, string serverLogGlob)
	{
		const string project = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";

		var fx = TestFixtures.NewAdhocDir("SolutionLoad");

		fx.Write("Lib/SlnLoadLib.csproj", project);
		fx.Write("Lib/LibThing.cs", "public class SlnLoadLibThing { }\n");
		fx.Write("App/SlnLoadApp.csproj", project.Replace("</Project>", "  <ItemGroup>\n    <ProjectReference Include=\"../Lib/SlnLoadLib.csproj\" />\n  </ItemGroup>\n</Project>"));
		fx.Write("App/AppThing.cs", "public class SlnLoadAppThing { }\n");
		fx.Write("Client/SlnLoadCommon.csproj", project);
		fx.Write("Client/ClientThing.cs", "public class SlnLoadClientThing { }\n");
		fx.Write("Server/SlnLoadCommon.csproj", project);
		fx.Write("Server/ServerThing.cs", "public class SlnLoadServerThing { }\n");

		// The referrer first: opening it loads SlnLoadLib, which the next entry then names again.
		var solution = fx.Write("Load.slnx", "<Solution>\n  <Project Path=\"App/SlnLoadApp.csproj\" />\n  <Project Path=\"Lib/SlnLoadLib.csproj\" />\n  <Project Path=\"Client/SlnLoadCommon.csproj\" />\n  <Project Path=\"Server/SlnLoadCommon.csproj\" />\n</Solution>\n");

		var tests = new List<TestCase> {

			new("solution load: two project files with one name both load",
				async () => {

					var types = await ctx.CallToolJsonAsync("roslyn_list_types", new { projectPath = solution, take = 200 });
					var text  = types?.ToJsonString() ?? "";

					string[] missing = [..new[] { "SlnLoadLibThing", "SlnLoadAppThing", "SlnLoadClientThing", "SlnLoadServerThing" }.Where(name => !text.Contains(name))];

					return missing.Length == 0
						? (true,  "PASS")
						: (false, $"FAIL  (types not listed: {string.Join(", ", missing)}; answer: {text})");
				}),

			// Runs after the test above, whose call loaded the solution.
			new("solution load: a project loaded as a reference is not opened a second time",
				() => {

					if(!ServerLog.TryRead(serverLogDir, serverLogGlob, 1, out var lines, out var failure))

						return Task.FromResult((false, failure));

					// The load's own line, which must also show that the referrer holds the library
					// as a project ("SlnLoadApp 0 (+1 project)"): where that reference did not
					// resolve, the library was never loaded ahead of its entry, and no skip could
					// have been logged with or without the fix.
					var counts   = lines.LastOrDefault(line => line.Contains("metadata references per project") && line.Contains("SlnLoadLib")) ?? "";
					var referred = System.Text.RegularExpressions.Regex.IsMatch(counts, @"SlnLoadApp \d+ \(\+1 project\)");
					var skipped  = lines.Where(line => line.Contains("Skipped SlnLoad")).ToArray();

					return Task.FromResult(referred && skipped.Length == 0
						? (true,  "PASS")
						: (false, $"FAIL  (the referrer holds the library as a project: {referred}; load line: {counts}; skipped lines: {string.Join(" | ", skipped)})"));
				}),
		};

		return new TestGroup($"Solution Load ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
