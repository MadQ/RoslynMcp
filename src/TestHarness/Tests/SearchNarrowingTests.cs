using System.Text;
using System.Text.Json.Nodes;

/// <summary>
///     Two cases of a text search that answers more than was asked (#702), both from the feedback
///     log of agents.
///     <para>
///         A search for a namespace's last name (<c>\.Diagnostics\b</c>) lists every file that
///         imports the namespace: <c>includeUsings: false</c> leaves the using directives out, and
///         an answer of which they are a good part says so. They stay by default, since which
///         files import a namespace is as often the question.
///     </para>
///     <para>
///         A search for a name and an opening parenthesis (<c>Describe\(</c>) is a search for
///         calls, and lists every method of the name: where several types declare one, the hint
///         names them and <c>roslyn_find_callers</c>. What is pinned is also where the hints stay
///         away, since a hint on every search is read by nobody.
///     </para>
///     <para>
///         One throwaway project, written before the first call: six files that import
///         <c>System.Diagnostics</c> and two lines that use it in code; two types with a method
///         <c>Describe</c> and one with a method <c>Solo</c>, each called on more than twenty lines.
///     </para>
/// </summary>
static class SearchNarrowingTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("SearchNarrow", targetFrameworks: "net10.0");
		
		for(int i = 1; i <= 6; i++)
			fx.Write($"Imports{i}.cs", $"using System.Diagnostics;\n\nclass Imports{i} {{ }}\n");
		
		fx.Write("Uses.cs", "class Uses\n{\n\tvoid Run()\n\t{\n\t\tSystem.Diagnostics.Debug.Assert(true);\n\t\tSystem.Diagnostics.Debug.Assert(true);\n\t}\n}\n");
		
		// Two using directives among eleven hits for '.Text': too few to be worth a sentence.
		var text = new StringBuilder("using System.Text;\nusing System.Text.Json;\n\nclass Texts\n{\n\tvoid Run()\n\t{\n");
		
		for(int i = 0; i < 9; i++)
			text.Append("\t\t_ = new System.Text.StringBuilder();\n");
		
		fx.Write("Texts.cs", text.Append("\t}\n}\n").ToString());
		
		var calls = new StringBuilder("class First { public string Describe() => \"\"; }\nclass Second { public string Describe() => \"\"; }\nclass Third { public string Solo() => \"\"; }\n\nclass Calls\n{\n\tvoid Run(First first, Second second, Third third)\n\t{\n");
		
		for(int i = 0; i < 12; i++)
			calls.Append("\t\tfirst.Describe();\n\t\tsecond.Describe();\n\t\tthird.Solo();\n\t\tthird.Solo();\n");
		
		fx.Write("Calls.cs", calls.Append("\t}\n}\n").ToString());
		
		Task<JsonNode?> Search(string pattern, bool includeUsings = true, string? mode = null)
			=> ctx.CallToolJsonAsync("roslyn_search_files", new { projectPath = fx.Csproj, pattern, includeUsings, mode, caseSensitive = true, take = 200 });
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer is null ? "null" : answer.ToJsonString() is { Length: > 900 } json ? json[..900] : answer.ToJsonString()))})");
		
		static string Hint(JsonNode? answer) => answer?["hint"]?.GetValue<string>() ?? "";
		
		static int Total(JsonNode? answer) => answer?["total_matches"]?.GetValue<int>() ?? -1;
		
		var tests = new List<TestCase> {
			
			// Six of eight hits are imports: the answer keeps them, as it always did, and says how
			// to leave them out.
			new("search narrowing: using directives stay by default, and an answer full of them says how to leave them out", async () => {
				
				var answer = await Search(@"\.Diagnostics\b");
				
				return Verdict(Total(answer) == 8 && Hint(answer).Contains("6 of the 8 hits are using directives") && Hint(answer).Contains("includeUsings: false"), answer);
			}),
			
			// The same search without them: the two uses in code are what is left, and the count
			// of what was left out is said, so that nobody takes two for the whole.
			new("search narrowing: includeUsings: false leaves the using directives out and counts them", async () => {
				
				var answer = await Search(@"\.Diagnostics\b", includeUsings: false);
				
				return Verdict(Total(answer) == 2 && !answer!.ToJsonString().Contains("using System") && Hint(answer).Contains("6 hit(s) in using directives were left out"), answer);
			}),
			
			// Two imports among eleven hits: nothing is said. A hint on every search that touches
			// one using directive would be on most searches.
			new("search narrowing: a few using directives among many hits are not worth a hint", async () => {
				
				var answer = await Search(@"\.Text\b");
				
				return Verdict(Total(answer) == 11 && !Hint(answer).Contains("using directives"), answer);
			}),
			
			// Twenty-six lines hold 'Describe(': two declarations and the calls of two types' methods.
			// The hint names both types and the tool that tells their calls apart, for the regex
			// an agent writes and for the same text as a literal.
			new("search narrowing: a search for the calls of a name several types declare names roslyn_find_callers", async () => {
				
				var regex   = await Search(@"Describe\(");
				var literal = await Search("Describe(", mode: "literal");
				
				return Verdict(Total(regex) == 26 && Hint(regex).Contains("roslyn_find_callers") && Hint(regex).Contains("First, Second")
					&& Hint(literal).Contains("roslyn_find_callers"), regex, literal);
			}),
			
			// Where it stays away: a name one type declares, whose calls the search already lists
			// alone; and a pattern that says more than a name, which a caller search would not answer.
			new("search narrowing: no callers hint for a name one type declares, or for a pattern that is more than a name", async () => {
				
				var solo = await Search(@"Solo\(");
				var more = await Search(@"\w+\.Describe\(\);");
				
				return Verdict(Total(solo) == 25 && !Hint(solo).Contains("roslyn_find_callers") && Total(more) == 24 && !Hint(more).Contains("roslyn_find_callers"), solo, more);
			}),
		};
		
		return new TestGroup($"Search Narrowing ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
