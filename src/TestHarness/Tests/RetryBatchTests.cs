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
		
		foreach(var name in new[] { "Unmade", "Syntax", "Compile", "Moved", "Dry", "Whole", "Numbers", "Bound", "StaysDry", "Place", "Habit", "Changed", "NoOp", "Many", "Patch", "PatchTwo", "PatchMiss", "PatchDry", "PatchEdge", "PatchOp", "PatchBreak" })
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
			
			// A dry run that is refused was asked to write nothing, and correcting it is no request
			// to write: the retry, which does not say dryRun again, must leave the file alone and
			// answer as a dry run that passed. Only the token of that writes. Written at the first
			// retry, the batch would be in the file of someone who asked what it would do.
			new("retry batch: a refused dry run stays a dry run when corrected, and its token then writes", async () =>
			{
				var refused   = await Edit(new { projectPath = fx.Csproj, dryRun = true, edits = new[] { Replace("StaysDry.cs", "=> 3", "=> 30") } });
				var corrected = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, pattern = "=> 2" } } });
				var between   = Read("StaysDry.cs");
				var written   = await Edit(new { retry = Token(corrected) });
				
				return Verdict(Message(refused).Contains("stays a dry run") && !Applied(corrected) && Message(corrected).StartsWith("Dry run:") && between == CodeOf("StaysDry")
					&& Applied(written) && Read("StaysDry.cs") == CodeOf("StaysDry").Replace("=> 2", "=> 30"), corrected, between);
			}),
			
			// The token of a dry run that passed writes the batch that passed, and no other. With a
			// change it is a batch nobody has seen the result of: a dry run again, of the changed
			// batch, whose token then writes. Written at once, the correction of what a dry run
			// showed would have gone into the file unseen.
			new("retry batch: a change to a dry run that passed is a dry run of the changed batch", async () =>
			{
				var dry     = await Edit(new { projectPath = fx.Csproj, dryRun = true, edits = new[] { Replace("Changed.cs", "=> 1", "=> 10") } });
				var changed = await Edit(new { retry = Token(dry), edits = new object[] { new { edit = 1, replacement = "=> 11" } } });
				var between = Read("Changed.cs");
				var written = await Edit(new { retry = Token(changed) });
				
				return Verdict(!Applied(changed) && Message(changed).StartsWith("Dry run:") && between == CodeOf("Changed")
					&& Applied(written) && Read("Changed.cs") == CodeOf("Changed").Replace("=> 1", "=> 11"), changed, between);
			}),
			
			// An edit that was refused for having no op is corrected by its op, and by nothing else:
			// the path, the pattern and the replacement are the kept ones. Taken as an edit anew,
			// since its op is another than the none it had, the correction lost all three.
			new("retry batch: an edit without an op is corrected by the op alone", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { filePath = "NoOp.cs", pattern = "=> 1", replacement = "=> 10" } } });
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file" } } });
				
				return Verdict(!Applied(refused) && Applied(retried) && Read("NoOp.cs") == CodeOf("NoOp").Replace("=> 1", "=> 10"), retried, Read("NoOp.cs"));
			}),
			
			// A retry that adds more edits than a batch may have is refused, and what the token
			// names is still the batch from before it: the same token, with the one correction,
			// writes one edit. Kept with the hundred added, the token would name a batch that can
			// never run.
			new("retry batch: a retry past 100 edits is refused and leaves the kept batch as it was", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Many.cs", "=> 3", "=> 30") } });
				var tooMany = await Edit(new { retry = Token(refused), edits = Enumerable.Range(0, 100).Select(_ => Replace("Many.cs", "=> 1", "=> 10")).ToArray() });
				var written = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, pattern = "=> 2" } } });
				
				return Verdict((tooMany?["error"]?.GetValue<string>() ?? "").Contains("the most is 100")
					&& Applied(written) && written?["edit_count"]?.GetValue<int>() == 1 && Read("Many.cs") == CodeOf("Many").Replace("=> 2", "=> 30"), tooMany, Read("Many.cs"));
			}),
			
			// Where an insertion goes is said in one of three fields. The kept edit names a line
			// past the end of the file, which puts its text behind the class and is refused for the
			// syntax error that makes; the retry gives an anchor instead. Merged field by field
			// the edit had both and was refused for it, at this retry and at every later one.
			new("retry batch: a new place for an insertion takes the place of the old one", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { op = "roslyn_insert_lines", filePath = "Place.cs", atLine = 400, text = "\tint Three() => 3;" } } });
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, insertAfter = "int Two() => 2;" } } });
				
				return Verdict(!Applied(refused) && Applied(retried)
					&& Read("Place.cs") == "class Place\n{\n\tint One() => 1;\n\tint Two() => 2;\n\tint Three() => 3;\n}\n", retried, Read("Place.cs"));
			}),
			
			// An agent repeats the op of the edit it corrects, out of habit, with the one field that
			// changes. That is a change to the edit and not a new one: the file path and the
			// replacement, which were not sent again, are still the kept ones. And replaceAll,
			// which the kept edit had on, can be taken back, since a field that is given counts
			// whatever its value: with it still on, the pattern that matches twice would be
			// replaced twice instead of refused.
			new("retry batch: the same op with one field is a change to the edit, and false is a value", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { op = "roslyn_replace_in_file", filePath = "Habit.cs", pattern = "=> 3", replacement = "=> 30", replaceAll = true } } });
				var token   = Token(refused);
				var twice   = await Edit(new { retry = token, edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file", pattern = "=> ", replaceAll = false } } });
				var between = Read("Habit.cs");
				var written = await Edit(new { retry = token, edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file", pattern = "=> 2" } } });
				
				return Verdict(!Applied(twice) && Token(twice) == token && between == CodeOf("Habit")
					&& Applied(written) && Read("Habit.cs") == CodeOf("Habit").Replace("=> 2", "=> 30"), twice, Read("Habit.cs"));
			}),
			
			// An entry that names another op is the edit anew, with nothing of the old one: the kept
			// edit's pattern and replacement must not be made beside the insertion.
			new("retry batch: an entry that names another op replaces the kept edit whole", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Whole.cs", "=> 3", "=> 30") } });
				var retried = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, op = "roslyn_insert_lines", filePath = "Whole.cs", atLine = 1, text = "// whole" } } });
				
				return Verdict(Applied(retried) && retried?["edit_count"]?.GetValue<int>() == 1
					&& Read("Whole.cs") == "// whole\n" + CodeOf("Whole"), retried, Read("Whole.cs"));
			}),
			
			// The ways a retry can be written wrongly, each with its own answer and none of them a
			// write: a token nobody gave, a blank one (which is none, so the batch refused with it
			// gets a token of its own and not the blank one, under which no call could find it), a number that names no edit of the batch, one number
			// twice, and a number in a call that retries nothing. A retry that was refused for its
			// numbers has not used the batch up: the same token still writes it.
			new("retry batch: a wrong token and wrong numbers are refused, and the batch stays kept", async () =>
			{
				var unknown = await Edit(new { retry = "nosuch", edits = new object[] { new { edit = 1, pattern = "x" } } });
				var blank   = await Edit(new { retry = " ", projectPath = fx.Csproj, edits = new[] { Replace("Numbers.cs", "=> 4", "=> 40") } });
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("Numbers.cs", "=> 3", "=> 30") } });
				var token   = Token(refused);
				var beyond  = await Edit(new { retry = token, edits = new object[] { new { edit = 2, pattern = "=> 2" } } });
				var twice   = await Edit(new { retry = token, edits = new object[] { new { edit = 1, pattern = "=> 2" }, new { edit = 1, pattern = "=> 1" } } });
				var alone   = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file", filePath = "Numbers.cs", pattern = "=> 2", replacement = "=> 9" } } });
				var written = await Edit(new { retry = token, edits = new object[] { new { edit = 1, pattern = "=> 2" } } });
				
				static string Error(JsonNode? answer) => answer?["error"]?.GetValue<string>() ?? "";
				
				return Verdict(Error(unknown) == "retry_expired" && Token(blank).Length == 6
					&& Error(beyond).Contains("names no edit of the kept batch") && Error(twice).Contains("Two entries have edit: 1")
					&& Error(alone).Contains("the call has no retry")
					&& Applied(written) && Read("Numbers.cs") == CodeOf("Numbers").Replace("=> 2", "=> 30"),
					written, $"{Error(unknown)} | {Error(beyond)} | {Error(twice)} | {Error(alone)} | {Read("Numbers.cs")}");
			}),
			
			// The case of #674. A batch creates a file and uses it, and the compile check refuses it
			// for one name in the new file. The field of a write is its whole content, so the retry
			// used to carry the file again. Here it carries the one name: the file on disk must then
			// be the content as first sent with that name changed, which is only so when the rest
			// came from the kept batch, and the edit that uses the file must be made too.
			new("retry batch: a patch corrects one place in the kept content of a new file", async () =>
			{
				const string content = "static class PatchHelper\n{\n\t// Kept as sent, apart from one name.\n\tinternal static int Value => NoSuch674.Value;\n}\n";
				
				var refused = await Edit(new { projectPath = fx.Csproj, checkCompiles = true, edits = new object[] {
					new { op = "roslyn_write_file", filePath = "PatchHelper.cs", content, createNew = true },
					Replace("Patch.cs", "=> 1", "=> PatchHelper.Value"),
				} });
				var written = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, patch = new[] { new { find = "NoSuch674.Value", with = "674" } } } } });
				
				return Verdict(refused?["added_error_count"]?.GetValue<int>() >= 1 && Message(refused).Contains("patch: [{ find, with }]")
					&& Applied(written) && written?["edit_count"]?.GetValue<int>() == 2
					&& Read("PatchHelper.cs") == content.Replace("NoSuch674.Value", "674")
					&& Read("Patch.cs") == CodeOf("Patch").Replace("=> 1", "=> PatchHelper.Value"), written, Read("Patch.cs"));
			}),
			
			// Patches are made in order, each in the text the one before left: the second finds
			// what the first wrote. And the text patched is the op's own: the replacement of a
			// replace, the text of an insertion, with a find of two lines against a kept text
			// whose lines end as the call's did.
			new("retry batch: patches are made in order, in a replacement and in an insertion's text", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] {
					Replace("PatchTwo.cs", "=> 1", "=> (10"),
					new { op = "roslyn_insert_lines", filePath = "PatchTwo.cs", insertAfter = "int Two() => 2;", text = "\tint Three() => 3;\n\tint Four( => 4;" },
				} });
				var written = await Edit(new { retry = Token(refused), edits = new object[] {
					new { edit = 1, patch = new[] { new { find = "(10", with = "(100)" }, new { find = "(100)", with = "100" } } },
					new { edit = 2, patch = new[] { new { find = "3;\r\n\tint Four( =>", with = "3;\n\tint Four() =>" } } },
				} });
				
				return Verdict(!Applied(refused) && Applied(written)
					&& Read("PatchTwo.cs") == "class PatchTwo\n{\n\tint One() => 100;\n\tint Two() => 2;\n\tint Three() => 3;\n\tint Four() => 4;\n}\n", written, Read("PatchTwo.cs"));
			}),
			
			// What a patch cannot be made of is refused with the reason, and none of them uses the
			// batch up or changes it: a find the text does not hold, one it holds twice, a patch
			// beside the field it patches, one without a number, one with another op, and one in a
			// call that retries nothing. A patch applied in part would leave a kept batch nobody
			// has seen, so the last retry, which is right, must write the batch as first sent with
			// that one change.
			new("retry batch: a patch that cannot be made is refused, and the batch stays as it was", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new[] { Replace("PatchMiss.cs", "=> 3", "=> 30 + 30") } });
				var token   = Token(refused);
				
				Task<JsonNode?> Retry(object entry) => Edit(new { retry = token, edits = new[] { entry } });
				
				var absent  = await Retry(new { edit = 1, pattern = "=> 1", patch = new[] { new { find = "40", with = "4" } } });
				var twice   = await Retry(new { edit = 1, patch = new[] { new { find = "30", with = "3" } } });
				var second  = await Retry(new { edit = 1, patch = new[] { new { find = "30 +", with = "3 +" }, new { find = "30 +", with = "" } } });
				var both    = await Retry(new { edit = 1, replacement = "=> 5", patch = new[] { new { find = "30 +", with = "" } } });
				var added   = await Retry(new { op = "roslyn_replace_in_file", filePath = "PatchMiss.cs", pattern = "=> 2", replacement = "=> 5", patch = new[] { new { find = "5", with = "6" } } });
				var other   = await Retry(new { edit = 1, op = "roslyn_insert_lines", filePath = "PatchMiss.cs", atLine = 1, patch = new[] { new { find = "30 +", with = "" } } });
				var alone   = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { op = "roslyn_replace_in_file", filePath = "PatchMiss.cs", pattern = "=> 2", replacement = "=> 5", patch = new[] { new { find = "5", with = "6" } } } } });
				var before  = Read("PatchMiss.cs");
				var written = await Retry(new { edit = 1, pattern = "=> 2", patch = new[] { new { find = "30 +", with = "3 +" } } });
				
				static string Error(JsonNode? answer) => answer?["error"]?.GetValue<string>() ?? "";
				
				return Verdict(Error(absent).Contains("is not in the kept replacement") && Error(twice).Contains("2 times")
					&& Error(second).Contains("Patch 2 of edit: 1") && Error(second).Contains("as the patches before it left it")
					&& Error(both).Contains("patch and replacement") && Error(added).Contains("patch and no edit")
					&& Error(other).Contains("another op") && Error(alone).Contains("the call has no retry")
					&& before == CodeOf("PatchMiss")
					&& Applied(written) && Read("PatchMiss.cs") == CodeOf("PatchMiss").Replace("=> 2", "=> 3 + 30"),
					written, $"{Error(absent)} | {Error(twice)} | {Error(second)} | {Error(both)} | {Error(added)} | {Error(other)} | {Error(alone)} | {Read("PatchMiss.cs")}");
			}),
			
			// The ways a patch went wrong without saying so, each of which wrote a text nobody
			// asked for. A 'with' under another name is dropped by the binder and was read as
			// empty, which removed the text found: the call must not run at all, and a patch with
			// no 'with' is refused. A find that fits at two places that share a character ("00"
			// in "1000") was counted once and the first taken. Refused too: no find, and an edit
			// that has no text of the kind (a node edit that deletes). What must work: an LF find
			// against a kept text with CRLF, beside a pattern corrected in the same entry.
			new("retry batch: a patch without a readable 'with', an overlapping find and an edit without text are refused", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] {
					Replace("PatchEdge.cs", "=> 3", "=> 1000"),
					new { op = "roslyn_replace_in_code", filePath = "PatchEdge.cs", nodeKind = "method", textPattern = "One" },
					new { op = "roslyn_insert_lines", filePath = "PatchEdge.cs", insertAfter = "int Two() => 2;", text = "\tint A() => 7;\r\n\tint B() => 8;" },
				} });
				var token   = Token(refused);
				
				Task<JsonNode?> Retry(params object[] entries) => Edit(new { retry = token, edits = entries });
				
				var misnamed = await Retry(new { edit = 1, patch = new object[] { new { find = "1000", replace = "5" } } });
				var without  = await Retry(new { edit = 1, patch = new object[] { new { find = "1000" } } });
				var overlap  = await Retry(new { edit = 1, patch = new[] { new { find = "00", with = "" } } });
				var nothing  = await Retry(new { edit = 1, patch = new[] { new { find = "", with = "5" } } });
				var textless = await Retry(new { edit = 2, patch = new[] { new { find = "One", with = "Two" } } });
				var before   = Read("PatchEdge.cs");
				var written  = await Retry(
					new { edit = 1, pattern = "=> 2", patch = new[] { new { find = "1000", with = "5" } } },
					new { edit = 3, patch = new[] { new { find = "7;\n\tint B() => 8", with = "7;\n\tint B() => 9" } } });
				var file     = Read("PatchEdge.cs");
				
				static string Error(JsonNode? answer) => answer?["error"]?.GetValue<string>() ?? "";
				static string Hint(JsonNode? answer)  => answer?["hint"]?.GetValue<string>() ?? "";
				
				return Verdict(Error(misnamed) == "unknown_argument" && Hint(misnamed).Contains("'replace' is no parameter of an entry of edits[].patch (entry 1)") && Hint(misnamed).Contains("takes: find, with")
					&& Error(without).Contains("has no with") && Error(overlap).Contains("2 times") && Error(nothing).Contains("has no find")
					&& Error(textless).Contains("has no replacement to patch")
					&& before == CodeOf("PatchEdge")
					&& Applied(written) && file.Contains("int Two() => 5;") && file.Contains("int A() => 7;") && file.Contains("int B() => 9;") && !file.Contains("One"),
					written, $"{Error(misnamed)}: {Hint(misnamed)} | {Error(without)} | {Error(overlap)} | {Error(nothing)} | {Error(textless)} | {file}");
			}),
			
			// An edit refused for a misspelled op is corrected by the op alone, and a patch of its
			// text in the same entry is part of that correction: which text is meant is the op's to
			// say, and the op is the corrected one. Read off the kept op, the entry was refused
			// for an op it had just put right.
			new("retry batch: one entry corrects a misspelled op and patches the text", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] { new { op = "roslyn_replace_file", filePath = "PatchOp.cs", pattern = "=> 1", replacement = "=> 100" } } });
				var written = await Edit(new { retry = Token(refused), edits = new object[] { new { edit = 1, op = "roslyn_replace_in_file", patch = new[] { new { find = "100", with = "10" } } } } });
				
				return Verdict(!Applied(refused) && Applied(written) && Read("PatchOp.cs") == CodeOf("PatchOp").Replace("=> 1", "=> 10"), written, Read("PatchOp.cs"));
			}),
			
			// A patch that takes a line out is typed with a line feed at its start, and the kept
			// text has carriage returns before its line feeds. Matched as typed, the find begins
			// behind the carriage return and leaves it standing alone, which the write does not
			// repair and every tool then counts as a line break of its own. So the file must hold
			// the two lines left and no carriage return that is not part of a pair.
			new("retry batch: a patch that begins with a line break takes the whole break of the kept text", async () =>
			{
				var refused = await Edit(new { projectPath = fx.Csproj, edits = new object[] {
					Replace("PatchBreak.cs", "=> 3", "=> 20"),
					new { op = "roslyn_insert_lines", filePath = "PatchBreak.cs", insertAfter = "int Two() => 2;", text = "\tint A() => 7;\r\n\tint B() => 8;\r\n\tint C() => 9;" },
				} });
				var written = await Edit(new { retry = Token(refused), edits = new object[] {
					new { edit = 1, pattern = "=> 2" },
					new { edit = 2, patch = new[] { new { find = "\n\tint B() => 8;", with = "" } } },
				} });
				var file    = Read("PatchBreak.cs");
				
				return Verdict(!Applied(refused) && Applied(written)
					&& file == "class PatchBreak\n{\n\tint One() => 1;\n\tint Two() => 20;\n\tint A() => 7;\n\tint C() => 9;\n}\n", written, file.Replace("\r", "\\r"));
			}),
			
			// A dry run that passed may be written as it passed and no other way: a patch makes it
			// another batch, whose result nobody has seen. So the patched retry writes nothing and
			// answers as a dry run, and only the retry after it, with no edits, writes the patched
			// text.
			new("retry batch: a dry run that passed is a dry run again after a patch", async () =>
			{
				var dry     = await Edit(new { projectPath = fx.Csproj, dryRun = true, edits = new[] { Replace("PatchDry.cs", "=> 1", "=> 10") } });
				var patched = await Edit(new { retry = Token(dry), edits = new object[] { new { edit = 1, patch = new[] { new { find = "10", with = "11" } } } } });
				var between = Read("PatchDry.cs");
				var written = await Edit(new { retry = Token(patched) });
				
				return Verdict(!Applied(patched) && Message(patched).Contains("and no edits") && between == CodeOf("PatchDry")
					&& Applied(written) && Read("PatchDry.cs") == CodeOf("PatchDry").Replace("=> 1", "=> 11"), written, Read("PatchDry.cs"));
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
