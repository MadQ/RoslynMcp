using System.Text.Json.Nodes;

/// <summary>
///     <c>roslyn_run_tests</c> (#662): a test run answered as data. No tool ran tests, so agents
///     ran <c>dotnet test</c> in a shell, wrote its output to a file and searched that for the
///     failures.
///     <para>
///         Pinned, on both test platforms, since each gets its results another way: the counts,
///         each failed test with its message and the place in source its stack leads to (the
///         first frame in a file of the workspace, which for a test that throws in a helper is
///         the helper and not the test), a skipped test with its reason, and a filter handed to
///         the runner by the option that runner takes. Then what must not be a test result: a
///         build that fails is answered as a failed build with its errors and no counts, and a
///         run past its limit is ended and says so, where a zero would read as "nothing failed".
///     </para>
///     <para>
///         Four throwaway MSBuild projects. One uses xunit 2 on VSTest and one TUnit on
///         Microsoft.Testing.Platform, which a <c>global.json</c> beside the project turns on, as
///         in a repository; both restore their packages from NuGet, the one thing here a machine
///         may not allow, and then the tests skip. The third references nothing and does not
///         compile, and the fourth compiles and holds no test. Nothing is mocked: the server runs <c>dotnet</c>.
///     </para>
/// </summary>
static class RunTestsTests
{
	// Line numbers are part of what is checked: FailsAssert is line 6, Helper line 8.
	const string VsSource = """
		using Xunit;
		namespace Fixture662;
		public class Calc
		{
			[Fact] public void Passes() => Assert.Equal(4, 2 + 2);
			[Fact] public void FailsAssert() => Assert.Equal(5, 2 + 2);
			[Fact] public void Throws() { Helper(); }
			static void Helper() => throw new System.InvalidOperationException("boom662");
			[Fact(Skip = "not today")] public void Skipped() { }
		}
		public class Slow
		{
			[Fact] public void Hangs() => System.Threading.Thread.Sleep(120_000);
		}
		public class Env
		{
			[Fact] public void IsSet() => Assert.Equal("on 698", System.Environment.GetEnvironmentVariable("FIXTURE_698"));
			[Fact] public void IsGone() => Assert.Null(System.Environment.GetEnvironmentVariable("ROSLYNMCP_TEST_CODE_FIXES"));
		}
		
		""";
	
	// Fails is line 6.
	const string TuSource = """
		using TUnit.Core;
		namespace Fixture662;
		public class Calc
		{
			[Test] public void Passes() { }
			[Test] public void Fails() { System.Console.WriteLine("stdout662"); throw new System.InvalidOperationException("boom662"); }
			[Test, Skip("not today")] public void Skipped() { }
		}
		
		""";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var vs = TestFixtures.NewMsBuildProject("RunTestsVs", extraProjectXml: """
			<PropertyGroup><IsPackable>false</IsPackable></PropertyGroup>
			<ItemGroup>
			  <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
			  <PackageReference Include="xunit" Version="2.9.3" />
			  <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
			</ItemGroup>
			""");
		
		var tu = TestFixtures.NewMsBuildProject("RunTestsTu", extraProjectXml: """
			<PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
			<ItemGroup><PackageReference Include="TUnit" Version="1.95.10" /></ItemGroup>
			""");
		
		var broken = TestFixtures.NewMsBuildProject("RunTestsBroken");
		var plain  = TestFixtures.NewMsBuildProject("RunTestsPlain");
		
		vs.Write("T.cs", VsSource);
		tu.Write("T.cs", TuSource);
		plain.Write("Plain.cs", "static class Plain662 { }\n");
		broken.Write("Broken.cs", "static class Broken662 { static int Value => \"text\"; }\n");
		
		// The platform is a repository's setting, in the global.json nearest above where dotnet
		// runs. That file replaces the one above it whole, so the SDK pin of the fixture root
		// goes with it.
		var pinned = Path.Combine(TestFixtures.TempRoot, "global.json");
		var global = (File.Exists(pinned) ? JsonNode.Parse(File.ReadAllText(pinned)) as JsonObject : null) ?? [];
		
		global["test"] = new JsonObject { ["runner"] = "Microsoft.Testing.Platform" };
		tu.Write("global.json", global.ToJsonString());
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string? more = null) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"}{(more is null ? "" : $"; {more}")})");
		
		static int? Count(JsonNode? answer, string name) => answer?[name]?.GetValue<int>();
		
		static JsonNode? Failed(JsonNode? answer, string name) => (answer?["failed_tests"]?.AsArray() ?? []).FirstOrDefault(test => test?["name"]?.GetValue<string>() == name);
		
		static string Text(JsonNode? node, string name) => node?[name]?.GetValue<string>() ?? "";
		
		// Restored once per fixture, by the test that needs it first; a later one reads the verdict.
		var restored = new Dictionary<string, JsonNode?>();
		
		async Task<string?> RestoreAsync(FixtureProject fx)
		{
			if(!restored.TryGetValue(fx.PathOf("."), out var restore))
				restored[fx.PathOf(".")] = restore = await ctx.CallToolJsonAsync("roslyn_restore_packages", new { projectPath = fx.Csproj });
			
			return restore?["success"]?.GetValue<bool>() == true ? null : $"dotnet restore failed here, which needs the NuGet feed: {restore?["message"]?.GetValue<string>()}";
		}
		
		var tests = new List<TestCase> {
			
			new("run tests: VSTest, the counts and each failed test with its message and its place in source", async () => {
				
				if(await RestoreAsync(vs) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Calc" });
				var assert = Failed(answer, "Fixture662.Calc.FailsAssert");
				var throws = Failed(answer, "Fixture662.Calc.Throws");
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == false
					&& Text(answer, "platform") == "VSTest" && Text(answer, "results_from") == "trx"
					&& Count(answer, "total") == 4 && Count(answer, "passed") == 1 && Count(answer, "failed") == 2 && Count(answer, "skipped") == 1
					&& Text(assert, "message").Contains("Expected: 5") && Text(assert, "message").Contains("Actual:   4")
					&& Text(assert, "file") == "T.cs" && Count(assert, "line") == 6 && Text(assert, "in") == "method FailsAssert" && Text(assert, "text").Contains("Assert.Equal(5")
					// The first frame in source is where it threw, which is not the test method.
					&& Text(throws, "message").Contains("boom662") && Count(throws, "line") == 8 && Text(throws, "in") == "method Helper"
					&& throws?["stack"]?.AsArray() is { Count: 2 } stack && (stack[1]?.GetValue<string>() ?? "").EndsWith("T.cs:7")
					&& answer?["skipped_tests"]?.AsArray() is [var skip] && Text(skip, "name") == "Fixture662.Calc.Skipped" && Text(skip, "reason") == "not today"
					&& answer?["output"] is null && answer?["build_failed"] is null, answer);
			}),
			
			// noBuild: the binaries of the run above. One test, which passes, so the run succeeds
			// and lists nothing.
			new("run tests: VSTest, a filter runs the tests it names, without a build", async () => {
				
				if(await RestoreAsync(vs) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Calc.Passes", noBuild = true });
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == true && Count(answer, "total") == 1 && Count(answer, "passed") == 1
					&& answer?["failed_tests"] is null && answer?["hint"] is null, answer);
			}),
			
			new("run tests: a filter that matches no test is no success, and the hint names the filter's syntax", async () => {
				
				if(await RestoreAsync(vs) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Nothing662", noBuild = true });
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == false && answer?["failed_tests"] is null
					&& Text(answer, "hint").Contains("FullyQualifiedName~"), answer);
			}),
			
			// One variable the run is given, and one the harness gave the server, which the tests
			// inherit unless null takes it away. The second run, without the argument, fails both:
			// that is what shows that the argument made the first one pass.
			new("run tests: environment sets a variable for the run and removes an inherited one", async () => {
				
				if(await RestoreAsync(vs) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var environment = new Dictionary<string, string?> { ["FIXTURE_698"] = "on 698", ["ROSLYNMCP_TEST_CODE_FIXES"] = null };
				var given       = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Env", environment });
				var without     = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Env", noBuild = true });
				
				return Verdict(given?["succeeded"]?.GetValue<bool>() == true && Count(given, "passed") == 2 && Count(without, "failed") == 2, given, without?.ToJsonString());
			}),
			
			new("run tests: a variable name the system refuses is an error that names it", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, environment = new Dictionary<string, string?> { ["A=B"] = "1" } });
				
				return Verdict(Text(answer, "error").Contains("'A=B' cannot be set"), answer);
			}),
			
			// The test sleeps two minutes and the call allows ten seconds, the least it takes. The
			// answer must come soon after, say that the run was ended, and name no counts: the
			// process tree was ended with the test host in it, or the call would wait for the test.
			new("run tests: a run past maxSeconds is ended and answered as timed out, without counts", async () => {
				
				if(await RestoreAsync(vs) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var clock  = System.Diagnostics.Stopwatch.StartNew();
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = vs.Csproj, filter = "FullyQualifiedName~Slow", noBuild = true, maxSeconds = 10 });
				
				return Verdict(answer?["timed_out"]?.GetValue<bool>() == true && answer?["succeeded"]?.GetValue<bool>() == false
					&& answer?["total"] is null && answer?["failed"] is null && answer?["exit_code"] is null
					&& Text(answer, "hint").Contains("maxSeconds")
					&& clock.Elapsed < TimeSpan.FromSeconds(60), answer, $"took {clock.Elapsed.TotalSeconds:F0} s");
			}),
			
			// TUnit writes a test's name without its class into the result file, and its frames
			// without the word "line": both are read here. That the run lists tests at all is the
			// option for the result file, chosen by what the project references.
			new("run tests: Microsoft.Testing.Platform, the same answer for a TUnit project", async () => {
				
				if(await RestoreAsync(tu) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = tu.Csproj });
				var fails  = Failed(answer, "Fixture662.Calc.Fails");
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == false
					&& Text(answer, "platform") == "Microsoft.Testing.Platform" && Text(answer, "results_from") == "trx"
					&& Count(answer, "total") == 3 && Count(answer, "passed") == 1 && Count(answer, "failed") == 1 && Count(answer, "skipped") == 1
					&& Text(fails, "message").Contains("boom662") && Text(fails, "file") == "T.cs" && Count(fails, "line") == 6 && Text(fails, "in") == "method Fails"
					&& Text(fails, "output").Contains("stdout662")
					&& answer?["skipped_tests"]?.AsArray() is [var skip] && Text(skip, "reason") == "not today", answer);
			}),
			
			// The same parameter, another option: TUnit knows no --filter, and a test application
			// handed an option it does not know runs nothing.
			new("run tests: Microsoft.Testing.Platform, a filter is handed to TUnit as a tree filter", async () => {
				
				if(await RestoreAsync(tu) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = tu.Csproj, filter = "/*/*/Calc/Passes", noBuild = true });
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == true && Count(answer, "total") == 1 && Count(answer, "passed") == 1, answer);
			}),
			
			// dotnet test ends such a run with exit code 0 and names no count. Taken for passed,
			// a call that named the wrong project would read as a green test run.
			new("run tests: a project without tests is not a run that passed", async () => {
				
				if(await RestoreAsync(plain) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = plain.Csproj });
				
				return Verdict(answer?["succeeded"]?.GetValue<bool>() == false && answer?["build_failed"] is null
					&& Count(answer, "passed") is null or 0
					&& Text(answer, "hint").Contains("no test project"), answer);
			}),
			
			// Restored, since a build without a restore fails for the assets file and not for the
			// code; the project has no package, so that needs no feed.
			new("run tests: a build that fails is answered with its errors and no counts", async () => {
				
				if(await RestoreAsync(broken) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_run_tests", new { projectPath = broken.Csproj });
				
				return Verdict(answer?["build_failed"]?.GetValue<bool>() == true && answer?["succeeded"]?.GetValue<bool>() == false
					&& Count(answer, "error_count") == 1 && Text(answer?["files"]?[0], "file") == "Broken.cs"
					&& answer?["total"] is null && answer?["exit_code"] is null, answer);
			}),
		};
		
		return new TestGroup($"Run Tests ({tests.Count} tests)", tests, Teardown: () => { vs.Dispose(); tu.Dispose(); broken.Dispose(); plain.Dispose(); return Task.CompletedTask; });
	}
}
