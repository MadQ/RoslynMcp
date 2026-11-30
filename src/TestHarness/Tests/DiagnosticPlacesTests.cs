using System.Text.Json.Nodes;

/// <summary>
///     #487: <c>roslyn_get_diagnostics</c> lists its findings by file, by the declaration each is
///     in, and there once per code and message with every place it was found. A finding used to
///     be a flat item that repeated the file's path, and what an agent did with it next was read
///     the member around the line.
/// </summary>
/// <remarks>
///     One file, one method, three findings: the same warning twice (an empty statement, whose
///     message names nothing, so the two are one entry) and one error.
/// </remarks>
static class DiagnosticPlacesTests
{
	// One starts on line 3 and ends on line 8; the empty statements are on lines 5 and 6, the
	// unknown name on line 7.
	const string Source = "class Places\n{\n\tint One(bool a)\n\t{\n\t\tif(a) ;\n\t\tif(!a) ;\n\t\treturn missing;\n\t}\n}\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("DiagnosticPlaces");
		
		fx.Write("Places.cs", Source);
		
		Task<JsonNode?> Diagnose(object args) => ctx.CallToolJsonAsync("roslyn_get_diagnostics", args);
		
		static (bool, string) Verdict(bool pass, JsonNode? answer) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"})");
		
		var tests = new List<TestCase> {
			
			// The whole shape in one answer: the file once, the method with the lines to read
			// it and the place to edit it, the warning once with its two places, the error
			// with the text of its line.
			new("diagnostic places: findings are listed under their declaration, the same finding once with its places", async () => {
				
				var answer = await Diagnose(new { filePath = "Places.cs", projectPath = fx.Csproj });
				var file   = answer?["files"]?.AsArray() is [var only] ? only : null;
				var group  = file?["in"]?.AsArray() is [var one] ? one : null;
				
				var findings = group?["findings"]?.AsArray() ?? [];
				var empty    = findings.FirstOrDefault(finding => finding?["code"]?.GetValue<string>() == "CS0642");
				var unknown  = findings.FirstOrDefault(finding => finding?["code"]?.GetValue<string>() == "CS0103");
				
				return Verdict(answer?["error_count"]?.GetValue<int>() == 1
					&& answer["warning_count"]?.GetValue<int>() == 2
					&& answer["returned"]?.GetValue<int>() == 3
					&& answer["general"] is null
					&& (file?["file"]?.GetValue<string>() ?? "").EndsWith("Places.cs")
					&& group?["declaration"]?.GetValue<string>() == "method One"
					&& group["lines"]?.GetValue<string>() == "3-8"
					&& group["at"]?.GetValue<string>() == "3:2"
					&& findings.Count == 2
					&& empty?["places"]?.AsArray().Select(place => place?["line"]?.GetValue<int>()).SequenceEqual(new int?[] { 5, 6 }) == true
					&& unknown?["severity"]?.GetValue<string>() == "error"
					&& unknown["places"]?[0]?["line"]?.GetValue<int>() == 7
					&& unknown["places"]?[0]?["text"]?.GetValue<string>() == "return missing;", answer);
			}),
			
			// take counts places, as it counted items: a page of two holds two of the three, and
			// the page after it the third, under the same file and declaration said again.
			new("diagnostic places: take counts places, and a group cut by a page is named again on the next", async () => {
				
				var first  = await Diagnose(new { filePath = "Places.cs", take = 2, projectPath = fx.Csproj });
				var second = await Diagnose(new { filePath = "Places.cs", page_token = first?["page_token"]?.GetValue<string>(), projectPath = fx.Csproj });
				
				return Verdict(DiagnosticItems.Of(first)?.Count == 2
					&& first?["has_more"]?.GetValue<bool>() == true
					&& DiagnosticItems.Of(second) is [var last]
					&& last?["declaration"]?.GetValue<string>() == "method One"
					&& last["line"]?.GetValue<int>() == 7, new JsonArray(first?.DeepClone(), second?.DeepClone()));
			}),
			
			// A declaration says what it is, the lines it takes and where it starts only when it
			// is a member or type of its own. A parameter is declared in a method: with the
			// method's range and position beside it, an edit made from the answer replaced the
			// method. Its uses are still listed under the method they are in.
			new("diagnostic places: a parameter's declaration does not borrow the enclosing method's range", async () => {
				
				var parameter = await ctx.CallToolJsonAsync("roslyn_find_references", new { symbolName = "a", filePath = "Places.cs", line = 3, column = 15, projectPath = fx.Csproj });
				var method    = await ctx.CallToolJsonAsync("roslyn_find_references", new { symbolName = "One", projectPath = fx.Csproj });
				
				var declared = parameter?["declarations"]?.AsArray() is [var only] ? only : null;
				var uses     = SearchHits.In(parameter?["references"]) ?? [];
				
				return Verdict(declared?["line"]?.GetValue<int>() == 3
					&& declared["declaration"] is null && declared["lines"] is null && declared["at"] is null
					&& uses.Select(use => use.Line).SequenceEqual(new[] { 5, 6 })
					&& uses.All(use => use.Declaration == "method One")
					&& method?["declarations"]?[0]?["declaration"]?.GetValue<string>() == "method One"
					&& method["declarations"]?[0]?["at"]?.GetValue<string>() == "3:2", new JsonArray(parameter?.DeepClone(), method?.DeepClone()));
			}),
			
			// The count-only call lists nothing: no files, as it had no items.
			new("diagnostic places: take 0 answers the counts without the findings", async () => {
				
				var answer = await Diagnose(new { filePath = "Places.cs", take = 0, projectPath = fx.Csproj });
				
				return Verdict(answer?["total"]?.GetValue<int>() == 3 && answer["files"] is null && answer["general"] is null, answer);
			}),
			
			// The counts are of everything diagnosed, here the file, whatever is listed (#579).
			// Counted after the filter, 'warnings' answered "0 errors" here, where there is one, and
			// an agent took it for the file's. The summary says what the list holds.
			new("diagnostic severities: the counts are of what was diagnosed, whatever is listed", async () => {
				
				var answer = await Diagnose(new { filePath = "Places.cs", severity = "warnings", projectPath = fx.Csproj });
				
				return Verdict(answer?["error_count"]?.GetValue<int>() == 1
					&& answer["warning_count"]?.GetValue<int>() == 2
					&& answer["returned"]?.GetValue<int>() == 2
					&& answer["summary"]?.GetValue<string>() == "1 error(s), 2 warning(s); listing warnings: 2", answer);
			}),
			
			// Each word is its level only, a list is the levels it names in any order and spelling,
			// and the default list is said as nothing more than the counts.
			new("diagnostic severities: a list names exactly its levels", async () => {
				
				var errors   = await Diagnose(new { filePath = "Places.cs", severity = "error", projectPath = fx.Csproj });
				var both     = await Diagnose(new { filePath = "Places.cs", severity = " Warnings ,ERRORS", projectPath = fx.Csproj });
				var messages = await Diagnose(new { filePath = "Places.cs", severity = "messages", projectPath = fx.Csproj });
				
				return Verdict(errors?["returned"]?.GetValue<int>() == 1
					&& errors["summary"]?.GetValue<string>() == "1 error(s), 2 warning(s); listing errors: 1"
					&& both?["returned"]?.GetValue<int>() == 3
					&& both["summary"]?.GetValue<string>() == "1 error(s), 2 warning(s)"
					&& messages?["error"] is null
					&& messages?["summary"]?.GetValue<string>() == "1 error(s), 2 warning(s); listing info: 0", new JsonArray(errors?.DeepClone(), both?.DeepClone(), messages?.DeepClone()));
			}),
			
			// A word that names no level is an error naming the ones that do: it used to fall back to
			// errors and warnings without a word.
			new("diagnostic severities: an unknown level is an error naming the accepted ones", async () => {
				
				var answer = await Diagnose(new { filePath = "Places.cs", severity = "warning, warn", projectPath = fx.Csproj });
				
				return Verdict(answer?["error"]?.GetValue<string>() is { } error && error.Contains("'warn'") && error.Contains("'hidden'") && error.Contains("'all'"), answer);
			}),
			
			// The IDE analyzers report mostly info and hidden findings. A list without those levels
			// says how many it left out and how to list them, or a partial list would read as
			// complete; 'all' lists them and needs no note.
			new("diagnostic severities: analyzer findings left out by the levels are counted in a note", async () => {
				
				var narrow = await Diagnose(new { filePath = "Places.cs", includeAnalyzers = true, projectPath = fx.Csproj });
				var wide   = await Diagnose(new { filePath = "Places.cs", includeAnalyzers = true, severity = "all", projectPath = fx.Csproj });
				
				// The note counts what 'all' then adds, no more: a count over the whole project's
				// analyzer output, generated files included, promised findings no level would list.
				static int Counted(string hint, string level)
					=> System.Text.RegularExpressions.Regex.Match(hint, $@"(\d+) {level}\b") is { Success: true } match ? int.Parse(match.Groups[1].Value) : 0;
				
				var hint  = narrow?["hint"]?.GetValue<string>() ?? "";
				var added = (wide?["total"]?.GetValue<int>() ?? 0) - (narrow?["total"]?.GetValue<int>() ?? 0);
				
				return Verdict(hint.Contains("leave out") && hint.Contains("'all'")
					&& added > 0 && Counted(hint, "info") + Counted(hint, "hidden") == added
					&& wide?["hint"]?.GetValue<string>()?.Contains("leave out") != true, new JsonArray(narrow?.DeepClone(), wide?.DeepClone()));
			}),
		};
		
		return new TestGroup($"Diagnostic Places ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
