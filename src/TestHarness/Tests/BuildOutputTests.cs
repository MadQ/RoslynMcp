using System.Text.Json.Nodes;

/// <summary>
///     Where a build put its output, and a build that puts it elsewhere (#660).
///     <c>roslyn_build_project</c> said that a build succeeded and not where the assembly was, so
///     an agent about to run it looked the folder up by hand; and where the binaries in the usual
///     folder were in use, the only way to build beside them was <c>dotnet build
///     --artifacts-path</c> in the shell.
///     <para>
///         Pinned: a build that ran names each project's assembly by a path that exists
///         (<c>outputs[]</c>, read off MSBuild's own output, so a wrong pattern or verbosity shows
///         as an empty list); a build with <c>artifactsPath</c> succeeds in a project that was
///         never restored, which without the parameter cannot be built, writes below
///         the folder named and puts no assembly into the project's own <c>bin</c>; and a folder outside the
///         workspace is refused before anything is built or created.
///     </para>
///     <para>
///         Two throwaway MSBuild projects without package references, so a restore needs no
///         feed. Nothing is mocked: the server runs <c>dotnet</c>, and the tests read the disk.
///     </para>
/// </summary>
static class BuildOutputTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var usual = TestFixtures.NewMsBuildProject("BuildOutputUsual");
		var apart = TestFixtures.NewMsBuildProject("BuildOutputApart");
		
		usual.Write("One.cs", "static class One660 { }\n");
		apart.Write("Two.cs", "static class Two660 { }\n");
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string? more = null) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"}{(more is null ? "" : $"; {more}")})");
		
		// The paths of outputs[], as the answer gives them: relative to the workspace root.
		static string[] Paths(JsonNode? answer) => [..(answer?["outputs"]?.AsArray() ?? []).Select(output => (output?["path"]?.GetValue<string>() ?? "").Replace('\\', '/'))];
		
		var tests = new List<TestCase> {
			
			new("build output: a build that ran names the assembly each project wrote, by a path that exists", async () => {
				
				var restore = await ctx.CallToolJsonAsync("roslyn_restore_packages", new { projectPath = usual.Csproj });
				var answer  = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = usual.Csproj, forceBuild = true });
				var paths   = Paths(answer);
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == true
					&& paths is [var only] && only.StartsWith("bin/") && only.EndsWith(".dll")
					&& File.Exists(usual.PathOf(only))
					&& answer?["outputs"]?[0]?["project"]?.GetValue<string>() is { Length: > 0 }
					&& answer?["output_count"] is null, answer, restore?.ToJsonString());
			}),
			
			// The project was never restored, so a build with --no-restore fails for the assets
			// file (NETSDK1004): that this one succeeds is the restore into the folder. No build
			// without the parameter is run on this fixture, so an assembly in the project's own
			// bin could only be this build's. The folder itself may be there: loading the project
			// makes it, empty.
			new("build output: artifactsPath builds a project that was never restored, below that folder alone", async () => {
				
				var answer  = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = apart.Csproj, artifactsPath = "alt" });
				var paths   = Paths(answer);
				var own     = Directory.Exists(apart.PathOf("bin")) ? Directory.GetFiles(apart.PathOf("bin"), "*.dll", SearchOption.AllDirectories) : [];
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == true
					&& paths is [var only] && only.StartsWith("alt/bin/") && only.EndsWith(".dll")
					&& File.Exists(apart.PathOf(only))
					&& own.Length == 0, answer, $"assemblies in the project's own bin: {string.Join(", ", own)}");
			}),
			
			new("build output: an artifactsPath outside the workspace is refused and nothing is built there", async () => {
				
				var name    = $"outside660.{Guid.NewGuid():N}";
				var outside = Path.GetFullPath(Path.Combine(apart.PathOf("."), "..", name));
				var answer  = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = apart.Csproj, artifactsPath = $"../{name}" });
				
				return Verdict((answer?["error"]?.GetValue<string>() ?? "").Contains("outside")
					&& answer?["succeeded"] is null
					&& !Directory.Exists(outside), answer);
			}),
		};
		
		return new TestGroup($"Build Output ({tests.Count} tests)", tests, Teardown: () => { usual.Dispose(); apart.Dispose(); return Task.CompletedTask; });
	}
}
