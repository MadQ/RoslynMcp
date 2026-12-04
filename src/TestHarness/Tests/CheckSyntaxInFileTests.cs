using System.Text.Json.Nodes;

/// <summary>
///     #625: <c>roslyn_check_syntax</c> with <c>includeSemantics</c> and <c>filePath</c> checks a snippet
///     as if it were pasted into that file. The file used to name only the project: the snippet was a
///     file of its own, which saw global usings and nothing of the file it was meant for, so a type
///     the file imported was CS0246 in the check and its private members CS0103.
/// </summary>
/// <remarks>
///     Every test reads the answer only: the file is never written, and nothing on disk changes. The
///     fixture's files are written before the first call, so the first load holds all of them.
/// </remarks>
static class CheckSyntaxInFileTests
{
	// An import that is not one of the SDK's implicit usings (System.Text), an alias of it, a private
	// field and two methods: what a snippet of this file uses without saying so.
	const string Placed =
		"using System.Text;\nusing Sb = System.Text.StringBuilder;\n\nnamespace Fx625;\n\npublic class Placed\n{\n\tprivate int secret = 42;\n\n\tpublic int Twice(int x) => x * 2;\n\n\tpublic string Name() => \"a\";\n}\n";
	
	// Two types at namespace level and one nested: a snippet's members need the type named.
	const string Two =
		"namespace Fx625\n{\n\tpublic class First\n\t{\n\t\tint a;\n\t}\n\n\tpublic class Second\n\t{\n\t\tint b;\n\n\t\tpublic class Inner\n\t\t{\n\t\t\tint c;\n\t\t}\n\t}\n}\n";
	
	// No type at all: members go into a class of their own, which still sees the file's usings.
	const string Loose = "using System.Text;\n\nnamespace Fx625.Loose;\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("CheckSyntax625", targetFrameworks: "net10.0");
		
		fx.Write("Placed.cs", Placed);
		fx.Write("Two.cs", Two);
		fx.Write("Loose.cs", Loose);
		
		Task<JsonNode?> Check(string code, string? filePath, string? containingType = null, bool wrapInClass = true)
			=> ctx.CallToolJsonAsync("roslyn_check_syntax", new { code, includeSemantics = true, filePath, containingType, wrapInClass, projectPath = fx.Csproj });
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" | ", answers.Select(answer => answer?.ToJsonString() ?? "null"))})");
		
		static bool Valid(JsonNode? answer) => answer?["valid"]?.GetValue<bool>() == true && answer?["error"] is null;
		
		static string[] Codes(JsonNode? answer) => [..(answer?["items"]?.AsArray() ?? []).Select(item => item?["code"]?.GetValue<string>() ?? "")];
		
		static string[] Replaced(JsonNode? answer) => [..(answer?["replaced"]?.AsArray() ?? []).Select(name => name?.GetValue<string>() ?? "")];
		
		var tests = new List<TestCase> {
			
			// The case of the issue: a type the file imports. Checked in the file it is valid; checked
			// as a file of its own, as before, it is CS0246, which shows the file is what made the
			// difference.
			new("check syntax: a snippet checked in its file sees the file's using directives", async () => {
				
				const string code = "StringBuilder Make() => new StringBuilder();";
				
				var inFile = await Check(code, "Placed.cs");
				var alone  = await ctx.CallToolJsonAsync("roslyn_check_syntax", new { code, includeSemantics = true, projectPath = fx.Csproj });
				
				return Verdict(Valid(inFile) && inFile?["placed_in"]?.GetValue<string>() == "class Placed"
					&& Codes(alone).Contains("CS0246"), inFile, alone);
			}),
			
			// An alias and a private field of the type: both resolve only from inside the file's type.
			new("check syntax: a snippet in its file's type sees an alias and the type's private members", async () => {
				
				var answer = await Check("int Peek() => secret + new Sb().Length;", "Placed.cs");
				
				return Verdict(Valid(answer), answer);
			}),
			
			// A rewrite of an existing method, the check before roslyn_replace_in_code: next to the
			// original it was CS0111 (already defines a member with the same parameter types). It
			// takes the original's place, and the answer says so.
			new("check syntax: a snippet that rewrites a member of the file's type replaces it", async () => {
				
				var answer = await Check("public int Twice(int x) => x * 3;", "Placed.cs");
				
				return Verdict(Valid(answer) && Replaced(answer).Any(name => name.Contains("Twice", StringComparison.Ordinal)), answer);
			}),
			
			// An overload has other parameter types, so it replaces nothing, and its call to the
			// original binds: removing every member of the name would have broken it.
			new("check syntax: a new overload that calls the existing one replaces nothing", async () => {
				
				var answer = await Check("public int Twice(long x) => Twice((int) x);", "Placed.cs");
				
				return Verdict(Valid(answer) && answer?["replaced"] is null, answer);
			}),
			
			// The finding's place is the snippet's: line 3 of the snippet, the column of the name
			// (one tab, 'int y = ' is nine characters before it), not the line in the file.
			new("check syntax: a finding in a snippet checked in its file is placed on the snippet's line", async () => {
				
				var answer = await Check("void M()\n{\n\tint y = undefinedThing;\n}", "Placed.cs");
				var item   = (answer?["items"]?.AsArray() ?? []).FirstOrDefault(entry => entry?["code"]?.GetValue<string>() == "CS0103");
				
				return Verdict(answer?["valid"]?.GetValue<bool>() == false
					&& item?["line"]?.GetValue<int>() == 3 && item?["column"]?.GetValue<int>() == 10, answer);
			}),
			
			// An unclosed brace is reported past the snippet, at the end of the file: still the
			// snippet's error, never a valid answer.
			new("check syntax: a snippet that leaves a brace open in its file is invalid", async () => {
				
				var answer = await Check("void M() {", "Placed.cs");
				
				return Verdict(answer?["valid"]?.GetValue<bool>() == false && Codes(answer).Contains("CS1513"), answer);
			}),
			
			// Several types: the answer lists all three with the names that pick them, a name picks
			// the nested one, and a name that matches none lists them again.
			new("check syntax: a file of several types needs containingType, and it picks one", async () => {
				
				var needed  = await Check("int Peek() => c;", "Two.cs");
				var picked  = await Check("int Peek() => c;", "Two.cs", "Inner");
				var missing = await Check("int Peek() => c;", "Two.cs", "Nope");
				
				string[] Names(JsonNode? answer) => [..(answer?["candidates"]?.AsArray() ?? []).Select(candidate => candidate?["containingType"]?.GetValue<string>() ?? "")];
				
				return Verdict(needed?["error"]?.GetValue<string>() == "containing_type_needed" && Names(needed).SequenceEqual(["First", "Second", "Second.Inner"])
					&& Valid(picked) && picked?["placed_in"]?.GetValue<string>() == "class Second.Inner"
					&& missing?["error"]?.GetValue<string>() == "containing_type_not_found" && Names(missing).Length == 3, needed, picked, missing);
			}),
			
			// A file without a type: the members go into a class of their own at the end of the
			// file's namespace, where its usings apply.
			new("check syntax: a snippet for a file without a type still sees its usings", async () => {
				
				var answer = await Check("StringBuilder Make() => new();", "Loose.cs");
				
				return Verdict(Valid(answer) && answer?["placed_in"]?.GetValue<string>() == "the end of namespace Fx625.Loose", answer);
			}),
			
			// A whole file, as roslyn_write_file would write it: it takes the file's place, so its
			// class is no second Placed (CS0101) and its own usings are the ones that apply.
			new("check syntax: a snippet with using directives is checked as the whole file", async () => {
				
				var answer = await Check("using System.Text;\n\nnamespace Fx625;\n\npublic class Placed\n{\n\tpublic StringBuilder B() => new();\n}\n", "Placed.cs", wrapInClass: false);
				
				return Verdict(Valid(answer) && answer?["placed_in"]?.GetValue<string>() == "the whole file", answer);
			}),
			
			// A type without usings goes at the end of the file's namespace and replaces the type of
			// its name, here one declared in another file: it is not a second Placed either.
			new("check syntax: a type checked in a file replaces the type of its name, wherever it is declared", async () => {
				
				var answer = await Check("public class Placed\n{\n\tpublic int Count => 1;\n}", "Two.cs", wrapInClass: false);
				
				return Verdict(Valid(answer) && answer?["placed_in"]?.GetValue<string>() == "the end of namespace Fx625"
					&& Replaced(answer).Any(name => name.Contains("Placed", StringComparison.Ordinal)), answer);
			}),
		};
		
		return new TestGroup("Check Syntax In File (#625)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
