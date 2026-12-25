using System.Text.Json.Nodes;

/// <summary>
///     A whole file as an edit of a batch (#658): the op <c>roslyn_write_file</c> of
///     <c>roslyn_multi_edit</c>. A batch could change files and not make one, so a change that
///     adds a type in a new file and uses it elsewhere was two calls that no check saw as one:
///     with <c>checkCompiles</c> the half that uses the type was refused, since the file that
///     declares it was not there, and written first the new file was in the tree before anything
///     said whether the change compiles.
///     <para>
///         What is pinned is what makes the file part of the batch and not a write beside it:
///         it is compiled with the edits that use it, in both directions (the batch that fits is
///         written, the one that calls a member the new file lacks is refused and leaves no
///         file); a dry run and a refusal make neither the file nor its directory; another edit
///         of the same file is refused and told why; a retry corrects the content; and the
///         rules of the tool alone hold (where a new file may be made, the line endings of a
///         file written over). A project that lists its Compile items itself compiles no new
///         file, and the answer must say so instead of vouching for it.
///     </para>
///     <para>
///         Two throwaway MSBuild projects, written before the first tool call and never restored.
///         Nothing is mocked: every test sends the batch to the server and reads the disk.
///     </para>
/// </summary>
static class BatchWriteTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("BatchWrite");
		
		string UserOf(string name) => $"static class User_{name}\n{{\n\tstatic int Use() => 0;\n}}\n";
		
		foreach(var name in new[] { "fits", "lacks", "both", "over", "nested" })
			fx.Write($"User_{name}.cs", UserOf(name));
		
		fx.Write("sub/Keep.cs", "static class Keep658 { }\n");
		fx.Write("Crlf.txt", "one\r\ntwo\r\n");
		
		// A project that names its source files: a new file beside them is compiled by nothing.
		var listed = TestFixtures.NewMsBuildProject("BatchWriteListed",
			extraProjectXml: "<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include=\"Listed.cs\" /></ItemGroup>");
		
		listed.Write("Listed.cs", "static class Listed658 { }\n");
		
		string Read(string file) => File.ReadAllText(fx.PathOf(file)).Replace("\r\n", "\n");
		
		Task<JsonNode?> Batch(bool checkCompiles, params object[] edits) => ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits, checkCompiles, projectPath = fx.Csproj });
		
		static bool Applied(JsonNode? answer) => answer?["applied"]?.GetValue<bool>() == true;
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string? more = null) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"}{(more is null ? "" : $"; {more}")})");
		
		// The entry of files[] for a file, by the end of its path.
		static JsonNode? FileOf(JsonNode? answer, string name) => (answer?["files"]?.AsArray() ?? []).FirstOrDefault(file => (file?["file"]?.GetValue<string>() ?? "").Replace('\\', '/').EndsWith(name));
		
		var tests = new List<TestCase> {
			
			// The reported case. The new file declares what the other edit calls, in a directory
			// that does not exist yet. The compile check must have compiled both together: without
			// the new file in it, the call is an unknown name and the batch is refused, which is
			// what the server answered before the op existed (then as an unknown op).
			new("batch write: a new file and the edit that uses it are checked and written as one", async () => {
				
				var answer = await Batch(true,
					new { op = "roslyn_write_file", filePath = "made/Made_fits.cs", createNew = true, content = "static class Made_fits\n{\n\tpublic static int Four() => 4;\n}\n" },
					new { op = "roslyn_replace_in_file", filePath = "User_fits.cs", pattern = "=> 0;", replacement = "=> Made_fits.Four();" });
				
				var made = FileOf(answer, "made/Made_fits.cs");
				
				return Verdict(Applied(answer)
					&& (answer?["compile_check"]?.GetValue<string>() ?? "").Contains("no new compile errors")
					&& made?["created"]?.GetValue<bool>() == true
					&& File.Exists(fx.PathOf("made/Made_fits.cs")) && Read("made/Made_fits.cs").Contains("Four() => 4;")
					&& Read("User_fits.cs").Contains("Made_fits.Four()"), answer);
			}),
			
			// The other direction, which a check that left the new file out would also pass in the
			// test above only by not running: here the new file is there and lacks the member the
			// edit calls. One added error, nothing written, and neither the file nor its directory
			// made.
			new("batch write: a batch whose new file lacks what the edit calls is refused and leaves no file", async () => {
				
				var before = Read("User_lacks.cs");
				
				var answer = await Batch(true,
					new { op = "roslyn_write_file", filePath = "gone/Made_lacks.cs", createNew = true, content = "static class Made_lacks\n{\n\tpublic static int Four() => 4;\n}\n" },
					new { op = "roslyn_replace_in_file", filePath = "User_lacks.cs", pattern = "=> 0;", replacement = "=> Made_lacks.Five();" });
				
				return Verdict(!Applied(answer)
					&& answer?["added_error_count"]?.GetValue<int>() == 1
					// The error of a type that is there and lacks the member (CS0117). With the new
					// file left out of the check it would be one error too, for the type's name.
					&& (answer?["added_errors"]?.ToJsonString() ?? "").Contains("CS0117")
					&& !Directory.Exists(fx.PathOf("gone"))
					&& Read("User_lacks.cs") == before, answer);
			}),
			
			// Build output is bin and obj directly in the project's directory. A folder of that
			// name further down holds sources the build compiles, so a new file there must be in
			// the check: left out, the edit that uses it is an unknown name and the batch is refused
			// for an error no build has.
			new("batch write: a new file in a folder named Obj below the project's own is compiled with the batch", async () => {
				
				var answer = await Batch(true,
					new { op = "roslyn_write_file", filePath = "Models/Obj/Made_nested.cs", createNew = true, content = "static class Made_nested\n{\n\tpublic static int Four() => 4;\n}\n" },
					new { op = "roslyn_replace_in_file", filePath = "User_nested.cs", pattern = "=> 0;", replacement = "=> Made_nested.Four();" });
				
				return Verdict(Applied(answer)
					&& (answer?["compile_check"]?.GetValue<string>() ?? "").Contains("no new compile errors")
					&& File.Exists(fx.PathOf("Models/Obj/Made_nested.cs")), answer);
			}),
			
			new("batch write: a dry run names the file it would create and makes nothing", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { dryRun = true, projectPath = fx.Csproj, edits = new object[] {
					new { op = "roslyn_write_file", filePath = "dry/Dry658.cs", createNew = true, content = "static class Dry658 { }\n" } } });
				
				return Verdict(!Applied(answer)
					&& answer?["retry_token"]?.GetValue<string>() is { Length: > 0 }
					&& FileOf(answer, "dry/Dry658.cs")?["created"]?.GetValue<bool>() == true
					&& !Directory.Exists(fx.PathOf("dry")), answer);
			}),
			
			// The content given is the file, so a change beside it has nothing to apply to. Both
			// kinds: a file the batch creates, with the other edit given first (it finds no file,
			// and must be told why and not "file not found"), and a file that exists.
			new("batch write: another edit of a file the batch writes whole is refused and told why", async () => {
				
				var before = Read("User_both.cs");
				
				var created = await Batch(false,
					new { op = "roslyn_insert_lines", filePath = "sub/Both658.cs", atLine = 1, text = "// first" },
					new { op = "roslyn_write_file", filePath = "sub/Both658.cs", content = "static class Both658 { }\n" });
				
				var existing = await Batch(false,
					new { op = "roslyn_write_file", filePath = "User_both.cs", content = "static class User_both { }\n" },
					new { op = "roslyn_replace_in_file", filePath = "User_both.cs", pattern = "=> 0;", replacement = "=> 1;" });
				
				static string Detail(JsonNode? answer) => answer?["edits"]?.AsArray() is [var only] ? only?["detail"]?.GetValue<string>() ?? "" : "";
				
				return Verdict(!Applied(created) && Detail(created).Contains("writes the whole of") && Detail(created).Contains("does not exist yet")
					&& !File.Exists(fx.PathOf("sub/Both658.cs"))
					&& !Applied(existing) && Detail(existing).Contains("writes the whole of")
					&& Read("User_both.cs") == before, created, existing?.ToJsonString());
			}),
			
			// A file written over keeps its line endings and has a backup; it is not "created".
			new("batch write: a file that exists is written over in its own line endings, with a backup", async () => {
				
				var answer = await Batch(false,
					new { op = "roslyn_write_file", filePath = "Crlf.txt", content = "three\nfour\n" });
				
				var file = FileOf(answer, "Crlf.txt");
				
				return Verdict(Applied(answer)
					&& File.ReadAllText(fx.PathOf("Crlf.txt")) == "three\r\nfour\r\n"
					&& file?["created"] is null
					&& file?["line_endings"]?.GetValue<string>() == "crlf"
					&& file?["backup_token"]?.GetValue<string>() is { Length: > 0 }, answer);
			}),
			
			// The tool's own rules for a path that names no file: a name alone is not created
			// without createNew (it may be meant for a file that exists), and a path into a
			// directory that exists is, with a caution.
			new("batch write: a new file without createNew goes by the rules of roslyn_write_file", async () => {
				
				var lone = await Batch(false,
					new { op = "roslyn_write_file", filePath = "Lone658.cs", content = "static class Lone658 { }\n" });
				
				var inDirectory = await Batch(false,
					new { op = "roslyn_write_file", filePath = "sub/Made658.cs", content = "static class Made658 { }\n" });
				
				return Verdict(!Applied(lone) && (lone?.ToJsonString() ?? "").Contains("createNew") && !File.Exists(fx.PathOf("Lone658.cs"))
					&& Applied(inDirectory) && File.Exists(fx.PathOf("sub/Made658.cs"))
					&& (inDirectory?["_caution"]?.GetValue<string>() ?? "").Contains("is created by the batch"), lone, inDirectory?.ToJsonString());
			}),
			
			// A new C# file is parsed as any file of a batch, and the refused batch is corrected
			// by its content alone.
			new("batch write: a new file with a syntax error is refused, and a retry corrects its content", async () => {
				
				var refused = await Batch(false,
					new { op = "roslyn_write_file", filePath = "sub/Retry658.cs", content = "static class Retry658 {\n" });
				
				var token = refused?["retry_token"]?.GetValue<string>();
				
				if(Applied(refused) || token is null || File.Exists(fx.PathOf("sub/Retry658.cs")))
					
					return Verdict(false, refused);
				
				var written = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { retry = token, edits = new object[] {
					new { edit = 1, content = "static class Retry658 { }\n" } } });
				
				return Verdict(Applied(written) && File.Exists(fx.PathOf("sub/Retry658.cs")) && Read("sub/Retry658.cs") == "static class Retry658 { }\n", written, refused?.ToJsonString());
			}),
			
			// The check adds a new file to the project it lies in, which is right for a project
			// that takes every file of its directory. This one names its files, so nothing will
			// compile the new one: the answer says that, and not that no project has the file,
			// which reads as a path that is wrong.
			new("batch write: a new file in a project that lists its Compile items is said not to be compiled", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { checkCompiles = true, projectPath = listed.Csproj, edits = new object[] {
					new { op = "roslyn_write_file", filePath = "Extra658.cs", createNew = true, content = "static class Extra658 { int Bad() => NoSuchName658; }\n" } } });
				
				var caution = answer?["_caution"]?.GetValue<string>() ?? "";
				
				return Verdict(Applied(answer) && caution.Contains("lists its Compile items itself") && !caution.Contains("no loaded project has it")
					&& answer?["compile_check"] is null, answer);
			}),
		};
		
		return new TestGroup($"Batch Write ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); listed.Dispose(); return Task.CompletedTask; });
	}
}
