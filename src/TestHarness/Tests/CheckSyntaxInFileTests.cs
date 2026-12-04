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
		"using System.Text;\nusing Sb = System.Text.StringBuilder;\n\nnamespace Fx625;\n\npublic class Placed\n{\n\tprivate int secret = 42;\n\n\tpublic int Twice(int x) => x * 2;\n\n\tpublic string Name() => \"a\";\n\n\tpublic int Each<T>(System.Collections.Generic.IEnumerable<T> items, T[] more) => 0;\n\n\tpublic int Any(object value) => 0;\n}\n";
	
	// Two types at namespace level and one nested: a snippet's members need the type named.
	const string Two =
		"namespace Fx625\n{\n\tpublic class First\n\t{\n\t\tint a;\n\t}\n\n\tpublic class Second\n\t{\n\t\tint b;\n\n\t\tpublic class Inner\n\t\t{\n\t\t\tint c;\n\t\t}\n\t}\n}\n";
	
	// No type at all: members go into a class of their own, which still sees the file's usings.
	const string Loose = "using System.Text;\n\nnamespace Fx625.Loose;\n";
	
	// A partial method with both parts: a snippet that rewrites the implementation keeps the definition.
	const string Part = "namespace Fx625;\n\npublic partial class Part\n{\n\tpublic partial int Size();\n\n\tpublic partial int Size() => 1;\n}\n";
	
	// A primary constructor declared by one part of a type, and another part in a file of its own.
	const string PrimA = "namespace Fx625;\n\npublic partial class Prim(int x)\n{\n\tpublic int X => x;\n}\n";
	const string PrimB = "namespace Fx625;\n\npublic partial class Prim\n{\n}\n";
	
	// Two parts of one type in one file: one candidate, its first part, and a member of the second
	// lies below the snippet's place.
	// A partial method in the second of two parts in one file: a snippet in the first part is the
	// implementation declared first, which the definition is paired with.
	const string Pair = "namespace Fx625;\n\npublic partial class Pair\n{\n}\n\npublic partial class Pair\n{\n\tpublic partial int Size();\n\n\tpublic partial int Size() => 1;\n}\n";
	
	// One name with and without a type parameter, and one name in two namespaces: each needs a
	// containingType that tells it from the other.
	const string Gen = "namespace Fx625\n{\n\tpublic class Foo\n\t{\n\t\tint a;\n\t}\n\n\tpublic class Foo<T>\n\t{\n\t\tT b = default!;\n\t}\n}\n";
	const string Spaces = "namespace Fx625.A\n{\n\tpublic class C\n\t{\n\t\tint a;\n\t}\n}\n\nnamespace Fx625.B\n{\n\tpublic class C\n\t{\n\t\tint b;\n\t}\n}\n";
	
	const string Twin = "namespace Fx625;\n\npublic partial class Twin\n{\n\tint a;\n}\n\npublic partial class Twin\n{\n\tpublic int Size() => 1;\n}\n";
	
	// A partial type rewritten whole with wrapInClass: false, its member in the part the file has.
	const string PartX = "namespace Fx625;\n\npublic partial class PX\n{\n\tint X => 0;\n}\n";
	// Inner in Outer and in Outer<T>: the enclosing type's arity tells them apart.
	const string Nest = "namespace Fx625\n{\n\tpublic class Outer\n\t{\n\t\tpublic class Inner\n\t\t{\n\t\t\tint a;\n\t\t}\n\t}\n\n\tpublic class Outer<T>\n\t{\n\t\tpublic class Inner\n\t\t{\n\t\t\tT b = default!;\n\t\t}\n\t}\n}\n";
	// A struct without a constructor: a field initializer in it is an error the compiler reports on the struct.
	const string Plain = "namespace Fx625;\n\npublic struct Plain\n{\n}\n";
	// A member that does not compile: a rewrite that keeps its error is still invalid.
	const string Broken = "namespace Fx625;\n\npublic class Broken\n{\n\tint M() => missing;\n}\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("CheckSyntax625", targetFrameworks: "net10.0");
		
		fx.Write("Placed.cs", Placed);
		fx.Write("Two.cs", Two);
		fx.Write("Loose.cs", Loose);
		fx.Write("Part.cs", Part);
		fx.Write("PrimA.cs", PrimA);
		fx.Write("PrimB.cs", PrimB);
		fx.Write("Twin.cs", Twin);
		fx.Write("Pair.cs", Pair);
		fx.Write("Gen.cs", Gen);
		fx.Write("Spaces.cs", Spaces);
		fx.Write("PartX.cs", PartX);
		fx.Write("Nest.cs", Nest);
		fx.Write("Plain.cs", Plain);
		fx.Write("Broken.cs", Broken);
		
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
				
				return Verdict(Valid(answer) && answer?["placed_in"]?.GetValue<string>() == "a class of its own at the end of namespace Fx625.Loose", answer);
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
		
		tests.AddRange([
			
			// A generic method whose type parameter is inside other types: the snippet's U and the
			// file's T are different symbols, and IEnumerable<U> was not IEnumerable<T> to a symbol
			// comparison, so the rewrite was a CS0111 beside the original.
			new("check syntax: a rewrite of a generic method replaces it, its type parameter inside other types", async () => {
				
				var answer = await Check("public int Each<U>(System.Collections.Generic.IEnumerable<U> items, U[] more) => 1;", "Placed.cs");
				
				return Verdict(Valid(answer) && Replaced(answer).Any(name => name.Contains("Each", StringComparison.Ordinal)), answer);
			}),
			
			// The type lists a partial method's definition; the snippet is an implementation, and
			// replaces the implementation. Taking the definition out left two implementations and none
			// to pair them with (CS0759).
			new("check syntax: a rewrite of a partial method's implementation keeps its definition", async () => {
				
				var answer = await Check("public partial int Size() => 2;", "Part.cs");
				
				return Verdict(Valid(answer) && Replaced(answer).Any(name => name.Contains("Size", StringComparison.Ordinal)), answer);
			}),
			
			// A constructor of the primary constructor's parameters clashes with it, and the primary
			// constructor is declared by the whole of PrimA's part: taking that out took X with it, a
			// CS0103 that is not the snippet's. Its own duplicate stays reported.
			new("check syntax: a clash with a primary constructor does not take the type's other part out", async () => {
				
				var answer = await Check("public Prim(int x) : this() { }\npublic int Read() => X;", "PrimB.cs");
				
				return Verdict(answer?["error"] is null && answer?["valid"]?.GetValue<bool>() == false && !Codes(answer).Contains("CS0103") && answer?["replaced"] is null, answer);
			}),
			
			// Two parts of one type in a file are one candidate; the snippet goes in the first, and
			// the member it rewrites lies in the second, below it: not replaced. The compiler reports
			// the duplicate on that later declaration, outside the snippet, so only the caution says it.
			new("check syntax: a partial type's parts in one file are one type, and a member below the snippet is named", async () => {
				
				var answer = await Check("public int Size() => 2;", "Twin.cs");
				
				return Verdict(answer?["placed_in"]?.GetValue<string>() == "class Twin" && answer?["error"] is null
					&& answer?["_caution"]?.GetValue<string>() is { } caution && caution.Contains("Twin.Size()", StringComparison.Ordinal), answer);
			}),
			
			// The snippet's implementation comes first and is the one paired with the definition; the
			// existing one below it is the duplicate (CS0757, reported there), not replaced, and named.
			new("check syntax: a partial implementation placed above the existing one names it", async () => {
				
				var answer = await Check("public partial int Size() => 2;", "Pair.cs");
				
				return Verdict(answer?["error"] is null && answer?["_caution"]?.GetValue<string>() is { } caution && caution.Contains("Pair.Size()", StringComparison.Ordinal), answer);
			}),
			
			// Checked in the file of the primary constructor, the clash is with the type around the
			// snippet: nothing below it, so no caution, and the duplicate stays the snippet's finding.
			new("check syntax: a primary constructor around the snippet is not named as declared below it", async () => {
				
				var answer = await Check("public Prim(int x) : this() { }", "PrimA.cs");
				
				return Verdict(answer?["error"] is null && answer?["valid"]?.GetValue<bool>() == false && answer?["_caution"] is null, answer);
			}),
			
			// 'dynamic' is 'object' in a signature: the rewrite is of the same method, not a CS0111.
			new("check syntax: a rewrite that writes object as dynamic replaces the method", async () => {
				
				var answer = await Check("public int Any(dynamic value) => 1;", "Placed.cs");
				
				return Verdict(Valid(answer) && Replaced(answer).Any(name => name.Contains("Any", StringComparison.Ordinal)), answer);
			}),
			
			// Foo and Foo<T> are offered with their type parameters, and 'Foo<T>' picks the generic one.
			// Without the arity every selector matched both, and neither could be checked.
			new("check syntax: containingType tells a generic type from its namesake by its type parameters", async () => {
				
				var needed = await Check("T Get() => b;", "Gen.cs");
				var picked = await Check("T Get() => b;", "Gen.cs", "Foo<T>");
				
				string[] Names(JsonNode? answer) => [..(answer?["candidates"]?.AsArray() ?? []).Select(candidate => candidate?["containingType"]?.GetValue<string>() ?? "")];
				
				return Verdict(Names(needed).SequenceEqual(["Foo", "Foo<T>"]) && Valid(picked) && picked?["placed_in"]?.GetValue<string>() == "class Foo<T>", needed, picked);
			}),
			
			// C in two namespaces is offered with each namespace, which picks it; 'C' alone picked neither.
			new("check syntax: types of one name in two namespaces are offered with their namespaces", async () => {
				
				var needed = await Check("int Get() => b;", "Spaces.cs");
				var picked = await Check("int Get() => b;", "Spaces.cs", "Fx625.B.C");
				
				string[] Names(JsonNode? answer) => [..(answer?["candidates"]?.AsArray() ?? []).Select(candidate => candidate?["containingType"]?.GetValue<string>() ?? "")];
				
				return Verdict(Names(needed).SequenceEqual(["Fx625.A.C", "Fx625.B.C"]) && Valid(picked), needed, picked);
			}),
			
			// The snippet's part of a partial type replaces the member the file's part declares: the rewrite of a partial type, not a CS0102.
			new("check syntax: a partial type rewritten whole replaces the members of the file's part", async () => {
				
				var answer = await Check("public partial class PX\n{\n\tint X => 1;\n}\n", "PartX.cs", wrapInClass: false);
				
				return Verdict(Valid(answer) && Replaced(answer).Any(name => name.Contains("X", StringComparison.Ordinal)), answer);
			}),
			
			// Outer.Inner and Outer<T>.Inner are two types: each selector picks its own, and neither is ambiguous.
			new("check syntax: containingType tells nested types apart by the arity of the type around them", async () => {
				
				var generic = await Check("T Get() => b;", "Nest.cs", "Outer<T>.Inner");
				var plain   = await Check("int Get() => a;", "Nest.cs", "Outer.Inner");
				
				return Verdict(Valid(generic) && Valid(plain), generic, plain);
			}),
			
			// CS8983 is reported on the struct's name, outside the snippet: an error the snippet causes counts wherever it is reported.
			new("check syntax: an error the snippet causes on its container is reported", async () => {
				
				var answer = await Check("int x = 1;", "Plain.cs");
				
				return Verdict(answer?["valid"]?.GetValue<bool>() == false && answer?.ToJsonString().Contains("CS8983", StringComparison.Ordinal) == true, answer);
			}),
			
			// The file has the same CS0103 in the member the snippet replaces: an error in the snippet is its own, whatever the file had.
			new("check syntax: a rewrite of a broken member that keeps its error is invalid", async () => {
				
				var answer = await Check("int M() => missing + 1;", "Broken.cs");
				
				return Verdict(answer?["valid"]?.GetValue<bool>() == false && answer?.ToJsonString().Contains("CS0103", StringComparison.Ordinal) == true, answer);
			}),
			
			// A type name says nothing where the snippet is not put in a type: said, not dropped.
			new("check syntax: containingType without wrapInClass is named as unused", async () => {
				
				var answer = await Check("public class Extra { }", "Two.cs", "First", wrapInClass: false);
				
				return Verdict(Valid(answer) && answer?["_caution"]?.GetValue<string>() is { } caution && caution.Contains("containingType was not used", StringComparison.Ordinal), answer);
			}),
		]);
		
		return new TestGroup("Check Syntax In File (#625)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
