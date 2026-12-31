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
		
		// The other forms of the directive, under a comment that names the namespace: the comment
		// belongs to the first directive's token in the tree, and is no part of it.
		fx.Write("Forms.cs", "// What System.Diagnostics has, in three forms.\nglobal using System.Diagnostics;\nusing static System.Diagnostics.Debug;\nusing Check = System.Diagnostics.Debug;\n");
		
		fx.Write("Uses.cs", "class Uses\n{\n\tvoid Run()\n\t{\n\t\tSystem.Diagnostics.Debug.Assert(true);\n\t\tSystem.Diagnostics.Debug.Assert(true);\n\t\tusing var self = System.Diagnostics.Process.GetCurrentProcess();\n\t}\n}\n");
		
		// Two using directives among eleven hits for '.Text': too few to be worth a sentence.
		var text = new StringBuilder("using System.Text;\nusing System.Text.Json;\n\nclass Texts\n{\n\tvoid Run()\n\t{\n");
		
		for(int i = 0; i < 9; i++)
			text.Append("\t\t_ = new System.Text.StringBuilder();\n");
		
		fx.Write("Texts.cs", text.Append("\t}\n}\n").ToString());
		
		var calls = new StringBuilder("class First { public virtual string Describe() => \"\"; }\nclass Fourth : First { public override string Describe() => \"\"; }\nclass Second { public string Describe() => \"\"; }\nclass Third { public string Solo() => \"\"; }\n\nclass Calls\n{\n\tvoid Run(First first, Second second, Third third)\n\t{\n");
		
		for(int i = 0; i < 12; i++)
			calls.Append("\t\tfirst.Describe();\n\t\tsecond.Describe();\n\t\tthird.Solo();\n\t\tthird.Solo();\n");
		
		fx.Write("Calls.cs", calls.Append("\t}\n}\n").ToString());
		
		Task<JsonNode?> Search(string pattern, bool includeUsings = true, string? mode = null, bool caseSensitive = true)
			=> ctx.CallToolJsonAsync("roslyn_search_files", new { projectPath = fx.Csproj, pattern, includeUsings, mode, caseSensitive, take = 200 });
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer is null ? "null" : answer.ToJsonString() is { Length: > 900 } json ? json[..900] : answer.ToJsonString()))})");
		
		static string Hint(JsonNode? answer) => answer?["hint"]?.GetValue<string>() ?? "";
		
		static int Total(JsonNode? answer) => answer?["total_matches"]?.GetValue<int>() ?? -1;
		
		var tests = new List<TestCase> {
			
			// Nine of thirteen hits are imports, in every form of the directive: the answer keeps them, as it always did, and says how
			// to leave them out.
			new("search narrowing: using directives stay by default, and an answer full of them says how to leave them out", async () => {
				
				var answer = await Search(@"\.Diagnostics\b");
				
				return Verdict(Total(answer) == 13 && Hint(answer).Contains("9 of the 13 hits are using directives") && Hint(answer).Contains("includeUsings: false"), answer);
			}),
			
			// The same search without them. What is left is the code, a using declaration in a
			// method's body, which is a statement, and the comment above the directives: counted
			// with its directive, a search of a repository whose files begin with a licence
			// comment lost every hit there. The count of what was left out is said.
			new("search narrowing: includeUsings: false leaves the using directives out and counts them", async () => {
				
				var answer = await Search(@"\.Diagnostics\b", includeUsings: false);
				
				return Verdict(Total(answer) == 4 && answer!.ToJsonString().Contains("What System.Diagnostics has") && answer.ToJsonString().Contains("using var self")
					&& !answer.ToJsonString().Contains("using System") && !answer.ToJsonString().Contains("using static") && Hint(answer).Contains("9 hit(s) in using directives were left out"), answer);
			}),
			
			// Two imports among eleven hits: nothing is said. A hint on every search that touches
			// one using directive would be on most searches.
			new("search narrowing: a few using directives among many hits are not worth a hint", async () => {
				
				var answer = await Search(@"\.Text\b");
				
				return Verdict(Total(answer) == 11 && !Hint(answer).Contains("using directives"), answer);
			}),
			
			// Twenty-seven lines hold 'Describe(': three declarations and the calls. The hint names
			// the two types that declare the method and the tool that tells their calls apart, for
			// the regex an agent writes, in the case the search matched it by, and for the same
			// text as a literal. The type that overrides one of them has no method of its own.
			new("search narrowing: a search for the calls of a name several types declare names roslyn_find_callers", async () => {
				
				var regex   = await Search(@"Describe\(");
				var literal = await Search("Describe(", mode: "literal");
				var lower   = await Search(@"describe\(", caseSensitive: false);
				
				return Verdict(Total(regex) == 27 && Hint(regex).Contains("roslyn_find_callers") && Hint(regex).Contains("2 types") && Hint(regex).Contains("(First, Second)")
					&& Hint(literal).Contains("roslyn_find_callers") && Hint(lower).Contains("(First, Second)"), regex, literal, lower);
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
