using System.Text.Json.Nodes;

/// <summary>
///     A batch of <c>roslyn_multi_edit</c> that was not written is kept, and the next call sends
///     only what changes (#652).
///     <para>
///         A batch of sixty edits refused for one wrong name was sent again whole: twenty kilobytes
///         to change a word, and a second chance to mistype the other fifty-nine. So what is
///         checked here is that the edits which were <em>not</em> sent again are still made, as
///         they were given, and that the retry is the same batch to every check: it is resolved
///         against the files as they are at the retry, and a compile check the first call asked
///         for is not lost by leaving it out.
///     </para>
///     <para>
///         One fixture project, one small file per test, since a test that writes its file leaves
///         it changed. Each file is <c>class {Name} { int One() => 1; int Two() => 2; }</c> over
///         five lines, so a test names a line of it by its text.
///     </para>
/// </summary>
static class RetryBatchTests
{
	/// <param name="ctx">The harness server.</param>
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("RetryBatch");
		
		static string CodeOf(string name) => $"class {name}\n{{\n\tint One() => 1;\n\tint Two() => 2;\n}}\n";
		
		foreach(var name in new[] { "Unmade", "Syntax", "Compile", "Moved", "Dry", "Whole", "Numbers", "Bound" })
			fx.Write($"{name}.cs", CodeOf(name));
		
		string Read(string name) => File.ReadAllText(Path.Combine(fx.Dir, name)).Replace("\r\n", "\n");
		
		Task<JsonNode?> Edit(object args) => ctx.CallToolJsonAsync("roslyn_multi_edit", args);
		
		static object Replace(string file, string pattern, string replacement) => new { op = "roslyn_replace_in_file", filePath = file, pattern, replacement };
		
		static string Token(JsonNode? answer) => answer?["retry_token"]?.GetValue<string>() ?? "";
		
		static string Message(JsonNode? answer) => answer?["message"]?.GetValue<string>() ?? "";
		
		static bool Applied(JsonNode? answer) => answer?["applied"]?.GetValue<bool>() == true;
		
		static (bool, string) Verdict(bool ok, JsonNode? answer, string? file = null)
			=> ok ? (true, "PASS") : (false, $"FAIL  ({answer?.ToJsonString() ?? "no result"}{(file is null ? "" : $"; file: {file.Replace("\n", "\\n")}")})");
		
		var tests = new List<TestCase> {
			
			// The case of the issue. Edit 2 names text the file does not hold, so nothing is
			// written and the answer has a token. The retry sends one field of edit 2 and nothing
			// of edit 1: both must be in the file afterwards, which is only so when edit 1 came
			// from the kept batch. The answer counts two edits, not one. And the token is spent:
			// a batch that was written is no longer one to correct.
			new("retry batch: a refused batch is written by a retry that sends one field of the one wrong edit", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Unmade.cs", "=> 1", "=> 10"), Replace("Unmade.cs", "=> 3", "=> 20") } });
				var token   = Token(refused);
				var before  = Read("Unmade.cs");
				var retried = await Edit(new { retry = token, edits = new object[] { new { edit = 2, pattern = "=> 2" } } });
				var again   = await Edit(new { retry = token });
				
				return Verdict(!Applied(refused) && token.Length > 0 && Message(refused).Contains($"retry: '{token}'") && before == CodeOf("Unmade")
					&& Applied(retried) && retried?["edit_count"]?.GetValue<int>() == 2
					&& Read("Unmade.cs") == CodeOf("Unmade").Replace("=> 1", "=> 10").Replace("=> 2", "=> 20")
					&& (again?["error"]?.GetValue<string>() ?? "") == "retry_expired", retried, Read("Unmade.cs"));
			}),
			
			// A refusal that names no edit: the file as the batch leaves it does not parse. The
			// retry replaces the replacement text of the edit at fault, and the batch is written.
			new("retry batch: a batch refused for a syntax error is corrected by its retry", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Syntax.cs", "=> 1", "=> 10"), Replace("Syntax.cs", "=> 2;", "=> (2;") } });
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 2, replacement = "=> (2);" } } });
				
				return Verdict(!Applied(refused) && Message(refused).Contains("syntax errors") && Token(refused).Length > 0
					&& Applied(retried) && Read("Syntax.cs") == CodeOf("Syntax").Replace("=> 1", "=> 10").Replace("=> 2;", "=> (2);"), retried, Read("Syntax.cs"));
			}),
			
			// The compile check is the first call's, and a retry that does not repeat it must not
			// write the batch unchecked: the first retry still does not compile, names no
			// checkCompiles, and is refused with the errors, under the same token. The second
			// corrects the edit and adds one (an entry without a number), and the answer says what
			// was compiled. Three calls, and the batch was sent once.
			new("retry batch: a retry keeps the compile check of the call it retries, and may add an edit", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, checkCompiles = true, edits = new[] { Replace("Compile.cs", "=> 1", "=> NoSuch652.Value") } });
				var token   = Token(refused);
				var still   = await Edit(new { retry = token, edits = new object[] { new { edit = 1, replacement = "=> AlsoNoSuch652.Value" } } });
				var between = Read("Compile.cs");
				var written = await Edit(new { retry = token, edits = new object[] { new { edit = 1, replacement = "=> Three()" }, new { op = "roslyn_insert_lines", filePath = "Compile.cs", insertAfter = "int Two() => 2;", text = "\tint Three() => 3;" } } });
				
				return Verdict(refused?["added_error_count"]?.GetValue<int>() >= 1 && token.Length > 0
					&& !Applied(still) && still?["added_error_count"]?.GetValue<int>() >= 1 && Token(still) == token && between == CodeOf("Compile")
					&& Applied(written) && written?["edit_count"]?.GetValue<int>() == 2 && (written?["compile_check"]?.GetValue<string>() ?? "").Contains("no new compile errors")
					&& Read("Compile.cs") == "class Compile\n{\n\tint One() => Three();\n\tint Two() => 2;\n\tint Three() => 3;\n}\n", written, Read("Compile.cs"));
			}),
			
			// What is kept is the call, not what it resolved to. Between the refusal and the retry
			// the file gets a new first line from outside. The retry must edit the file as it is
			// then: a kept text, or kept positions, would write the old file back without that
			// line, or put edit 1 a line too high.
			new("retry batch: a retry is resolved against the file as it is at the retry", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Moved.cs", "=> 1", "=> 10"), Replace("Moved.cs", "=> 3", "=> 20") } });
				
				File.WriteAllText(Path.Combine(fx.Dir, "Moved.cs"), "// added between the calls\n" + CodeOf("Moved"));
				
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 2, pattern = "=> 2" } } });
				
				return Verdict(Applied(retried)
					&& Read("Moved.cs") == "// added between the calls\n" + CodeOf("Moved").Replace("=> 1", "=> 10").Replace("=> 2", "=> 20"), retried, Read("Moved.cs"));
			}),
			
			// A dry run that passes is a batch that was not written, too: its token writes it with
			// no edit sent a second time. The dry run itself must leave the file alone.
			new("retry batch: the token of a dry run writes the batch with no edits", async () =>
			{
				var dry     = await Edit(new { projectPath = fx.Csproj, dryRun = true, edits = new[] { Replace("Dry.cs", "=> 1", "=> 10") } });
				var between = Read("Dry.cs");
				var written = await Edit(new { retry = Token(dry) });
				
				return Verdict(!Applied(dry) && Message(dry).Contains("and no edits") && between == CodeOf("Dry")
					&& Applied(written) && Read("Dry.cs") == CodeOf("Dry").Replace("=> 1", "=> 10"), written, Read("Dry.cs"));
			}),
			
			// An entry that names an op is the edit anew, with nothing of the old one: the kept
			// edit's pattern and replacement must not be made beside the insertion. Without that
			// rule a field could never be taken back.
			new("retry batch: an entry that names an op replaces the kept edit whole", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Whole.cs", "=> 3", "=> 30") } });
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, op = "roslyn_insert_lines", filePath = "Whole.cs", atLine = 1, text = "// whole" } } });
				
				return Verdict(Applied(retried) && retried?["edit_count"]?.GetValue<int>() == 1
					&& Read("Whole.cs") == "// whole\n" + CodeOf("Whole"), retried, Read("Whole.cs"));
			}),
			
			// The ways a retry can be written wrongly, each with its own answer and none of them a
			// write: a token nobody gave, a number that names no edit of the batch, one number
			// twice, and a number in a call that retries nothing. A retry that was refused for its
			// numbers has not used the batch up: the same token still writes it.
			new("retry batch: a wrong token and wrong numbers are refused, and the batch stays kept", async () =>
			{
				var unknown = await Edit(new { retry = "nosuch", edits = new object[] { new { edit = 1, pattern = "x" } } });
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Numbers.cs", "=> 3", "=> 30") } });
				var token   = Token(refused);
				var beyond  = await Edit(new { retry = token, edits = new object[] { new { edit = 2, pattern = "=> 2" } } });
				var twice   = await Edit(new { retry = token, edits = new object[] { new { edit = 1, pattern = "=> 2" }, new { edit = 1, pattern = "=> 1" } } });
				var alone   = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file", filePath = "Numbers.cs", pattern = "=> 2", replacement = "=> 9" } } });
				var written = await Edit(new { retry = token, edits = new object[] { new { edit = 1, pattern = "=> 2" } } });
				
				static string Error(JsonNode? answer) => answer?["error"]?.GetValue<string>() ?? "";
				
				return Verdict(Error(unknown) == "retry_expired"
					&& Error(beyond).Contains("names no edit of the kept batch") && Error(twice).Contains("Two entries have edit: 1")
					&& Error(alone).Contains("the call has no retry")
					&& Applied(written) && Read("Numbers.cs") == CodeOf("Numbers").Replace("=> 2", "=> 30"),
					written, $"{Error(unknown)} | {Error(beyond)} | {Error(twice)} | {Error(alone)} | {Read("Numbers.cs")}");
			}),
			
			// The store is bounded: of nine refused batches the first has given way to the ninth,
			// and says so in the words that tell an agent what to do instead. The ninth is still
			// there. Without a bound, a session of refused batches would keep every one of them.
			new("retry batch: the ninth kept batch pushes out the first", async () =>
			{
				var tokens = new List<string>();
				
				for(var index = 0; index < 9; index++)
					tokens.Add(Token(await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Bound.cs", $"=> {index + 3}0", "=> 0") } })));
				
				var first = await Edit(new { retry = tokens[0], edits = new object[] { new { edit = 1, pattern = "=> 1" } } });
				var last  = await Edit(new { retry = tokens[8], edits = new object[] { new { edit = 1, pattern = "=> 1" } } });
				
				return Verdict(tokens.Distinct().Count() == 9 && tokens.All(token => token.Length > 0)
					&& (first?["error"]?.GetValue<string>() ?? "") == "retry_expired" && (first?["hint"]?.GetValue<string>() ?? "").Contains("Send the whole batch again")
					&& Applied(last) && Read("Bound.cs") == CodeOf("Bound").Replace("=> 1", "=> 0"), first, Read("Bound.cs"));
			}),
		};
		
		return new TestGroup($"Retry Batch ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
