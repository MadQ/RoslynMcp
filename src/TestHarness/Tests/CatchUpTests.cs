using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
///     A call that compiles takes in what changed on disk first (#647), and three answers around it.
///     <para>
///         An edit made outside the server reaches the workspace through the file watcher, a debounce
///         (300 ms) after the last report. A build or a diagnostics call inside that time answered
///         from the text before the edit: the errors of code that was fixed, and for a build no build.
///         Each test here writes a file with <see cref="File.WriteAllText(string, string)"/>, as a
///         script would, and calls the tool in the next statement, well inside the debounce. That is
///         the one place in the harness where a fixture is written after the first tool call on
///         purpose: the window is what is tested.
///     </para>
///     <para>
///         Fixture P is a plain project, restored by the first build test. Fixture T turns warnings
///         into errors. Fixture B has a file with an error that stays, for the compile check's count.
///         Fixture S is a solution with one project, for a call that names a file. Fixture R has a
///         file that takes long to parse, for a change that is made while a call compiles.
///     </para>
/// </summary>
static class CatchUpTests
{
	const string Broken = "class Probe { int Go() => missing; }\n";
	const string Fixed  = "class Probe { int Go() => 1; }\n";
	
	/// <param name="ctx">The harness server.</param>
	internal static TestGroup Build(TestContext ctx)
	{
		// The copy of a locked output file is retried twice, a tenth of a second apart, where the
		// default is ten times a second apart: the last test waits for the retries to end.
		var p = TestFixtures.NewMsBuildProject("CatchUpP", extraProjectXml: "<PropertyGroup><CopyRetryCount>2</CopyRetryCount><CopyRetryDelayMilliseconds>100</CopyRetryDelayMilliseconds></PropertyGroup>");
		var t = TestFixtures.NewMsBuildProject("CatchUpT", extraProjectXml: "<PropertyGroup><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>");
		var b = TestFixtures.NewMsBuildProject("CatchUpB");
		
		p.Write("Probe.cs", Broken);
		t.Write("Clean.cs", "class Clean { }\n");
		b.Write("Bad.cs", "class Bad { int Go() => nowhere; }\n");
		b.Write("Good.cs", "class Good { int One() => 1; }\n");
		
		// Fixture S is a solution, for a call that names a file and leaves the project to be found.
		var s = TestFixtures.NewAdhocDir("CatchUpS");
		
		s.Write("CatchUpS.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
		s.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		s.Write("App/Old.cs", "class Old { }\n");
		
		// One method of forty thousand statements: some hundred milliseconds to parse, and an answer about
		// its type is still short.
		var r = TestFixtures.NewMsBuildProject("CatchUpR");
		
		r.Write("Large.cs", $"// mark 0\nclass Large {{ int Go() {{ var x = 0;\n{string.Concat(Enumerable.Repeat("x += 1;\n", 40_000))}return x; }} }}\n");
		r.Write("Small.cs", "// end\n");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static string Show(JsonNode? answer) => answer?.ToJsonString() ?? "no result";
		
		static int Errors(JsonNode? answer) => answer?["error_count"]?.GetValue<int>() ?? -1;
		
		var tests = new List<TestCase> {
			
			// The first call loads the project and sees the error; the file is then fixed on disk and
			// the same call made at once. Before #647 it answered the error again: the watcher's
			// report was still waiting out its debounce.
			new("catch up: diagnostics right after an outside edit are of the new text", async () =>
			{
				var before = await Call("roslyn_get_diagnostics", new { projectPath = p.Csproj });
				
				if(Errors(before) != 1)
					
					return (false, $"FAIL  (the fixture's error was not seen to begin with: {Show(before)})");
				
				File.WriteAllText(p.PathOf("Probe.cs"), Fixed);
				
				var after = await Call("roslyn_get_diagnostics", new { projectPath = p.Csproj });
				
				return Errors(after) == 0
					? (true, "PASS  (0 errors in the call that followed the write)")
					: (false, $"FAIL  (answered from the text before the edit: {Show(after)})");
			}),
			
			// A file created outside the server is no document until a reload, which its report only
			// flags when it is flushed: the call that followed found the type it declares missing.
			// Both files are written before the call, the new one first, as a script writes them.
			new("catch up: diagnostics right after a new file was written outside know its type", async () =>
			{
				File.WriteAllText(p.PathOf("Fresh.cs"), "public class Fresh { public int Value => 2; }\n");
				File.WriteAllText(p.PathOf("Probe.cs"), "class Probe { int Go() => new Fresh().Value; }\n");
				
				var after = await Call("roslyn_get_diagnostics", new { projectPath = p.Csproj });
				
				return Errors(after) == 0
					? (true, "PASS  (the new file was in the compilation)")
					: (false, $"FAIL  (the new file's type was not known: {Show(after)})");
			}),
			
			// The same through a solution, with the file named: its project is looked up in the
			// solution, where a file created a moment ago is in no project until the reload. The
			// catch-up has to come before that lookup, or the answer is "not found in any project".
			new("catch up: diagnostics of a file written outside a moment ago find its project in the solution", async () =>
			{
				var solution = s.PathOf("CatchUpS.slnx");
				var before   = await Call("roslyn_get_diagnostics", new { projectPath = solution, filePath = "App/Old.cs" });
				
				if(before is null || before["error"] is not null)
					
					return (false, $"FAIL  (the fixture's own file was not diagnosed to begin with: {Show(before)})");
				
				File.WriteAllText(s.PathOf("App/Added.cs"), "class Added { int Go() => missing; }\n");
				
				var after = await Call("roslyn_get_diagnostics", new { projectPath = solution, filePath = "App/Added.cs" });
				
				return after is not null && after["error"] is null && Errors(after) >= 1
					? (true, "PASS  (found in its project, with its error)")
					: (false, $"FAIL  ({Show(after)})");
			}),
			
			// The case that cost most: the build's own check found the old error and skipped the
			// build, so the binaries stayed old. The broken text is built first (skipped, rightly),
			// then the file is fixed on disk and the build called at once: it must run and succeed.
			new("catch up: a build right after an outside fix is not skipped on the old error", async () =>
			{
				var restore = await Call("roslyn_restore_packages", new { projectPath = p.Csproj });
				
				if(restore?["success"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"dotnet restore failed here: {restore?["message"]?.GetValue<string>()}");
				
				File.WriteAllText(p.PathOf("Probe.cs"), Broken);
				
				var broken = await Call("roslyn_build_project", new { projectPath = p.Csproj });
				
				if(broken?["build_skipped"]?.GetValue<bool>() != true || Errors(broken) != 1)
					
					return (false, $"FAIL  (the broken text was not answered as one error and no build: {Show(broken)})");
				
				File.WriteAllText(p.PathOf("Probe.cs"), "class Probe { int Go() => new Fresh().Value; }\n");
				
				var built = await Call("roslyn_build_project", new { projectPath = p.Csproj });
				
				return built?["succeeded"]?.GetValue<bool>() == true && built["build_skipped"]?.GetValue<bool>() != true
					? (true, "PASS  (the build ran on the fixed text)")
					: (false, $"FAIL  (not built: {Show(built)})");
			}),
			
			// A compilation is made outside the workspace's lock and kept for the calls after it (#685).
			// One begun before a change and finished after it was kept too, and every later call was
			// answered without the change until the next one came. Each round makes that overlap likely:
			// an edit of the large file, so that the next call has to parse it; that call; and, sent
			// while it runs, an edit that declares a new type. Asked for after both have answered, the
			// type must be known. The pause before the second edit differs from round to round, since
			// how long the parse takes is the machine's to say.
			new("stale compilation: a type declared while another call compiles is known to the call after both", async () =>
			{
				const int Rounds = 16;
				
				Task Send(string tool, object args) => ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call", @params = new { name = tool, arguments = args } });
				
				var unknown = new List<int>();
				
				for(var i = 0; i < Rounds; i++) {
					
					var edited = await Call("roslyn_replace_in_file", new { projectPath = r.Csproj, filePath = "Large.cs", pattern = $"// mark {i}\n", replacement = $"// mark {i + 1}\n" });
					
					if(edited?["applied"]?.GetValue<bool>() != true)
						
						return (false, $"FAIL  (the large file was not edited: {Show(edited)})");
					
					await Send("roslyn_get_type_members", new { projectPath = r.Csproj, typeName = "Large" });
					await Task.Delay(i % 8 * 15);
					await Send("roslyn_replace_in_file", new { projectPath = r.Csproj, filePath = "Small.cs", pattern = "// end", replacement = $"class Late{i} {{ int Value; }}\n// end" });
					
					if(await ctx.ReceiveAsync() is null || await ctx.ReceiveAsync() is null)
						
						return (false, "FAIL  (no answer to the two overlapping calls)");
					
					if(!File.ReadAllText(r.PathOf("Small.cs")).Contains($"class Late{i} "))
						
						return (false, $"FAIL  (the edit that declares Late{i} was not made)");
					
					var members = await Call("roslyn_get_type_members", new { projectPath = r.Csproj, typeName = $"Late{i}" });
					
					if(members?["members"] is null)
						unknown.Add(i);
				}
				
				return unknown.Count == 0
					? (true, $"PASS  (known in all {Rounds} rounds)")
					: (false, $"FAIL  (not known in {unknown.Count} of {Rounds} rounds: {string.Join(", ", unknown)})");
			}),
			
			// No analyzer runs without includeAnalyzers, and a project that makes warnings errors fails
			// its build on analyzer findings the answer does not hold. The clean answer must say so;
			// with the analyzers run there is nothing to say, and neither for a project that does not
			// raise them (fixture P, clean since the test above).
			new("analyzer errors: a clean answer without analyzers says so where warnings are errors", async () =>
			{
				var restore = await Call("roslyn_restore_packages", new { projectPath = t.Csproj });
				
				if(restore?["success"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"dotnet restore failed here: {restore?["message"]?.GetValue<string>()}");
				
				var strict = await Call("roslyn_get_diagnostics", new { projectPath = t.Csproj });
				var ran    = await Call("roslyn_get_diagnostics", new { projectPath = t.Csproj, includeAnalyzers = true });
				var plain  = await Call("roslyn_get_diagnostics", new { projectPath = p.Csproj });
				
				static bool Says(JsonNode? answer) => (answer?["hint"]?.GetValue<string>() ?? "").Contains("Analyzers were not run");
				
				if(Errors(strict) != 0 || Errors(plain) != 0)
					
					return (false, $"FAIL  (a fixture is not clean: {Show(strict)} / {Show(plain)})");
				
				return Says(strict) && !Says(ran) && !Says(plain)
					? (true, "PASS  (said for the strict project, not with analyzers, not for the plain one)")
					: (false, $"FAIL  (strict: {Says(strict)}, with analyzers: {Says(ran)}, plain: {Says(plain)}; {Show(strict)})");
			}),
			
			// "no new compile errors" was read as "it compiles". Bad.cs has an error the batch does
			// not touch: the batch is written, and the line counts that error and names its file.
			new("compile check: errors that were there before the batch are counted beside 'no new errors'", async () =>
			{
				var answer = await Call("roslyn_multi_edit", new {
					projectPath   = b.Csproj,
					checkCompiles = true,
					edits         = new object[] { new { op = "roslyn_replace_in_file", filePath = "Good.cs", pattern = "=> 1;", replacement = "=> 2;" } },
				});
				
				var line = answer?["compile_check"]?.GetValue<string>() ?? "";
				
				return answer?["applied"]?.GetValue<bool>() == true
					&& line.Contains("no new compile errors in 1 project(s)")
					&& line.Contains("1 error(s) that were there before the batch remain")
					&& line.Contains("Bad.cs")
					? (true, "PASS  (written, with the standing error counted and its file named)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// An output file held by a running process: MSBuild warns at each retry of the copy and
			// ends with two errors, all for one file. One finding is the answer. Windows only: a file
			// held open elsewhere can still be written over.
			new("locked output: a build that cannot copy its output answers one finding for the file", async () =>
			{
				if(!OperatingSystem.IsWindows())
					
					return Skip.NotApplicable("an open file does not keep a copy from replacing it here");
				
				var output = Directory.EnumerateFiles(p.Dir, "CatchUpPFixture.dll", SearchOption.AllDirectories).FirstOrDefault(file => file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
				
				if(output is null)
					
					// The build test skips where dotnet restore cannot run, and then nothing was built.
					return Skip.SetupUnavailable("no build output to hold: the build test before this one did not build");
				
				JsonNode? built;
				
				using(new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None)) {
					
					File.WriteAllText(p.PathOf("Probe.cs"), "class Probe { int Go() => new Fresh().Value + 1; }\n");
					
					built = await Call("roslyn_build_project", new { projectPath = p.Csproj });
				}
				
				var codes = Regex.Matches(Show(built), "\"code\":\"(MSB3026|MSB3027|MSB3021)\"").Select(match => match.Groups[1].Value).ToArray();
				
				return built?["succeeded"]?.GetValue<bool>() == false && codes.Length == 1 && codes[0] != "MSB3026"
					? (true, $"PASS  (one finding, {codes[0]})")
					: (false, $"FAIL  ({codes.Length} finding(s) for the copy: {string.Join(", ", codes)}; {Show(built)})");
			}),
		};
		
		return new TestGroup($"Catch Up Before Compiling ({tests.Count} tests)", tests, Teardown: () => {
			
			p.Dispose();
			t.Dispose();
			b.Dispose();
			s.Dispose();
			r.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
