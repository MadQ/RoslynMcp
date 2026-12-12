using System.Text.Json.Nodes;

/// <summary>
///     #634: an argument a tool has no parameter for is said, not dropped. The SDK binds the
///     parameters it knows and ignores every other name, so a call with <c>dry_run: true</c> wrote
///     the file it was to preview, and a call with a parameter of a newer build was answered as if
///     the parameter had been honoured.
/// </summary>
/// <remarks>
///     <para>
///         Two behaviours, by what the tool does. A tool that only reads runs and says so in
///         <c>_caution</c>, on every kind of answer it has: plain JSON, an error, and the header of
///         an answer that carries source. A tool that writes is not run at all, which the tests
///         check on the file and not on the answer alone, since an answer that says "refused"
///         after the write is the bug.
///     </para>
///     <para>
///         The names are the ones agents reach for: the snake_case spelling of a camelCase
///         parameter, a parameter in another case, and a name one letter off. One name is near
///         nothing, where no suggestion is made: a wrong one would send the next call astray.
///     </para>
/// </remarks>
static class UnknownArgumentTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("UnknownArguments");
		
		fx.Write("notes.txt", "alpha\nbeta\ngamma\n");
		
		Task<JsonNode?> Call(string tool, object arguments) => ctx.CallToolJsonAsync(tool, arguments);
		
		static string Caution(JsonNode? answer) => answer?["_caution"]?.GetValue<string>() ?? "";
		
		var tests = new List<TestCase> {
			
			new("unknown arguments: a reading tool runs and names the argument with the nearest parameter", async () => {
				
				// One letter off 'marker'. The version shows that the tool ran.
				var answer  = await Call("roslyn_info", new { markr = "x" });
				var caution = Caution(answer);
				
				return answer?["version"] is not null && caution.Contains("'markr' is no parameter of roslyn_info and was ignored; did you mean 'marker'?", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			new("unknown arguments: nothing is suggested for a name that is near no parameter", async () => {
				
				var caution = Caution(await Call("roslyn_info", new { zzzqqq = 1 }));
				
				return caution.Contains("'zzzqqq' is no parameter of roslyn_info and was ignored.", StringComparison.Ordinal) && !caution.Contains("did you mean", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  (caution: {caution})");
			}),
			
			new("unknown arguments: a call with known arguments alone has no such caution", async () => {
				
				// The control: the check must not speak of a parameter the tool has.
				var answer = await Call("roslyn_info", new { marker = "unknown-arguments control" });
				
				return answer?["version"] is not null && !Caution(answer).Contains("is no parameter", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			new("unknown arguments: an answer that carries source says it in its header", async () => {
				
				// start_line for startLine: the read is the whole file, which the header's own
				// start_line shows, and the caution explains.
				var header = await Call("roslyn_read_file", new { filePath = "notes.txt", start_line = 2, projectPath = fx.Dir });
				
				return header?["start_line"]?.GetValue<int>() == 1 && Caution(header).Contains("did you mean 'startLine'?", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  ({header?.ToJsonString()})");
			}),
			
			new("unknown arguments: an error of a reading tool says it too", async () => {
				
				// The failure terminals take another path than a success, and an ignored argument
				// explains an error as well as a result that is too wide.
				var answer = await Call("roslyn_read_file", new { filePath = "missing.txt", end_line = 3, projectPath = fx.Dir });
				
				return answer?["error"] is not null && Caution(answer).Contains("did you mean 'endLine'?", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			new("unknown arguments: a writing tool is not run with dry_run for dryRun", async () => {
				
				// The reported harm: the preview that wrote. The file must not exist afterwards.
				var answer = await Call("roslyn_write_file", new { filePath = "new.txt", content = "written\n", createNew = true, dry_run = true, projectPath = fx.Dir });
				var hint   = answer?["hint"]?.GetValue<string>() ?? "";
				
				return answer?["error"]?.GetValue<string>() == "unknown_argument" && !File.Exists(fx.PathOf("new.txt"))
					&& hint.Contains("'dry_run' is no parameter of roslyn_write_file; did you mean 'dryRun'?", StringComparison.Ordinal) && hint.Contains("Nothing was run", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  (file exists: {File.Exists(fx.PathOf("new.txt"))}, answer {answer?.ToJsonString()})");
			}),
			
			new("unknown arguments: an edit with a parameter in another case leaves the file as it was", async () => {
				
				// Names are bound by their exact spelling, so 'replaceall' was never replaceAll.
				var answer = await Call("roslyn_replace_in_file", new { filePath = "notes.txt", pattern = "a", replacement = "A", replaceall = true, projectPath = fx.Dir });
				var text   = File.ReadAllText(fx.PathOf("notes.txt"));
				
				return answer?["error"]?.GetValue<string>() == "unknown_argument" && text == "alpha\nbeta\ngamma\n" && (answer?["hint"]?.GetValue<string>() ?? "").Contains("did you mean 'replaceAll'?", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  (file: {text.ReplaceLineEndings("\\n")}, answer {answer?.ToJsonString()})");
			}),
			
			new("unknown arguments: a misspelled name inside an entry of a batch refuses the batch", async () => {
				
				// An entry of edits is an object of its own, whose unknown names the binding drops
				// as it drops one at the top. The second entry is the wrong one, and is named.
				var answer = await Call("roslyn_multi_edit", new { projectPath = fx.Dir, edits = new object[] {
					new { op = "roslyn_replace_in_file", filePath = "notes.txt", pattern = "beta", replacement = "BETA" },
					new { op = "roslyn_replace_in_file", filePath = "notes.txt", pattern = "a", replacement = "A", replace_all = true },
				} });
				var text   = File.ReadAllText(fx.PathOf("notes.txt"));
				var hint   = answer?["hint"]?.GetValue<string>() ?? "";
				
				return answer?["error"]?.GetValue<string>() == "unknown_argument" && text == "alpha\nbeta\ngamma\n"
					&& hint.Contains("'replace_all' is no parameter of an entry of edits (entry 2); did you mean 'replaceAll'?", StringComparison.Ordinal)
					? (true, "PASS")
					: (false, $"FAIL  (file: {text.ReplaceLineEndings("\\n")}, answer {answer?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Unknown Arguments ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
