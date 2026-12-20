using System.Text.Json.Nodes;

/// <summary>
///     Answers that said something other than what the code is (#624), each found by an agent on a large
///     solution: a constructor outlined as <c>void .ctor</c>, a type alias filed as a namespace, a string
///     literal answered as a reference to <c>System.String</c>, a rename on <c>var</c> that ended in an
///     unhandled exception, the internals of a sibling repository's project reported as dead code, a call
///     graph that could not leave out property reads, and a type whose base class went unnamed.
///     <para>
///         Fixture O is a solution with one project of its own, App. Fixture S is a project the solution
///         lists from a directory beside the solution's, as a solution lists a shared library it builds from
///         source. Every call names the solution, so each tool finds the project itself.
///     </para>
///     <para>The rename is the last test: it changes Shapes.cs, whose positions the others name.</para>
/// </summary>
static class AnswerFixTests
{
	// The positions in the tests below index these lines, so a line added here moves them.
	static readonly string[] Shapes = [
		/*  1 */ "using System.Text;",
		/*  2 */ "using static System.Math;",
		/*  3 */ "using Builder = System.Text.StringBuilder;",
		/*  4 */ "using Texts = System.Text;",
		/*  5 */ "",
		/*  6 */ "namespace App;",
		/*  7 */ "",
		/*  8 */ "public class Base { public int Size { get; init; } }",
		/*  9 */ "",
		/* 10 */ "public class Derived : Base",
		/* 11 */ "{",
		/* 12 */ "\tstatic Derived() { }",
		/* 13 */ "\tpublic Derived(int size) { }",
		/* 14 */ "\t~Derived() { }",
		/* 15 */ "\tpublic static Derived operator +(Derived a, Derived b) => a;",
		/* 16 */ "\tpublic static implicit operator int(Derived d) => d.Size;",
		/* 17 */ "\tpublic int Run()",
		/* 18 */ "\t{",
		/* 19 */ "\t\tvar text = \"MessageId\";",
		/* 20 */ "\t\treturn text.Length + Size + Abs(-1);",
		/* 21 */ "\t}",
		/* 22 */ "}",
	];
	
	// What the first round of review found (#624): an alias that does not bind, a call into the framework
	// on a line a rename names, the text of an interpolated string, an operator implemented explicitly.
	static readonly string[] Calls = [
		/*  1 */ "using Gone = Missing.Nowhere;",
		/*  2 */ "",
		/*  3 */ "namespace App;",
		/*  4 */ "",
		/*  5 */ "class Calls",
		/*  6 */ "{",
		/*  7 */ "\tvoid Go() { System.Console.WriteLine(1); }",
		/*  8 */ "\tstring Say(int n) => $\"n is {n}\";",
		/*  9 */ "}",
		/* 10 */ "",
		/* 11 */ "interface IAdd<T> where T : IAdd<T> { static abstract T operator +(T a, T b); }",
		/* 12 */ "struct Num : IAdd<Num> { static Num IAdd<Num>.operator +(Num a, Num b) => a; }",
		/* 13 */ "class @event { public @event() { } ~@event() { } public int @class; }",
		/* 14 */ "class Pair { public int Value; void Copy(Pair left, Other right) { left.Value = right.Value; } }",
		/* 15 */ "class Other { public int Value; }",
		/* 16 */ "class Unbound { void Go() { var value = 1; Missing(); } }",
		/* 17 */ "class Shadow { void Go() { var String = \"x\"; } }",
		/* 18 */ "class Overloads { void Amb(int a, long b) { } void Amb(long a, int b) { } void Go() { Amb(1, 1); } }",
		/* 19 */ "class Twice { Twice() { } }",
		/* 20 */ "class Ids { static T Id<T>(T x) => x; int Go() => Id<int>(1); }",
	];
	
	/// <param name="ctx">The harness server.</param>
	internal static TestGroup Build(TestContext ctx)
	{
		var s = TestFixtures.NewMsBuildProject("AnswerFixS");
		var o = TestFixtures.NewAdhocDir("AnswerFixO");
		
		var solution = o.PathOf("AnswerFixO.slnx");
		var listed   = Path.GetRelativePath(o.Dir, s.Csproj!).Replace(Path.DirectorySeparatorChar, '/');
		
		o.Write("AnswerFixO.slnx", $"<Solution>\n  <Project Path=\"App/App.csproj\" />\n  <Project Path=\"{listed}\" />\n</Solution>\n");
		o.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		o.Write("App/Shapes.cs", string.Join("\n", Shapes) + "\n");
		o.Write("App/Spare.cs", "namespace App;\n\ninternal class LocalSpare { }\n");
		s.Write("Spare.cs", "internal class SpareThing { }\n");
		o.Write("App/Calls.cs", string.Join("\n", Calls) + "\n");
		o.Write("App/Alias.cs", "using Text = System.String;\n\nnamespace App;\n\nclass UsesAlias { Text name = \"\"; }\n");
		o.Write("App/Moved.cs", "namespace App;\n\nclass Mover\n{\n\tint made;\n\n\tint Use() => made;\n\n\tint Body()\n\t{\n\t\treturn 1;\n\t}\n}\n\ninterface IRun { void Run(); }\n\nclass Cache<T> : IRun\n{\n\tint count;\n\n\tpublic int Count\n\t{\n\t\tget\n\t\t{\n\t\t\treturn count;\n\t\t}\n\t}\n\n\tvoid IRun.Run()\n\t{\n\t\tcount++;\n\t}\n\n\tpublic void Evict()\n\t{\n\t\tcount = 0;\n\t}\n}\n");
		
		// Fixture H is a repository whose solution file is in build/ and lists its project from src/: the
		// project is outside the solution's directory and still the repository's own.
		var h = TestFixtures.NewAdhocDir("AnswerFixH");
		
		h.Write(".git/HEAD", "ref: refs/heads/main\n");
		h.Write("build/Home.slnx", "<Solution>\n  <Project Path=\"../src/Lib/Lib.csproj\" />\n</Solution>\n");
		h.Write("src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		h.Write("src/Lib/Spare.cs", "internal class HomeSpare { }\n");
		
		// A text file with CRLF line breaks for the regex edit, written as it is: the edit must keep
		// every carriage return. And fixture E, a solution file that lists no project (#645).
		File.WriteAllText(o.PathOf("App/Lines.txt"), "\talpha\r\n\tbeta\r\n\tgamma\r\n");
		
		var e = TestFixtures.NewAdhocDir("AnswerFixE");
		
		e.Write("Empty.slnx", "<Solution>\n</Solution>\n");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static string Show(JsonNode? answer) => answer?.ToJsonString() ?? "no result";
		
		static string[] Strings(JsonNode? array) => array?.AsArray().Select(item => item?.GetValue<string>() ?? "").ToArray() ?? [];
		
		var tests = new List<TestCase> {
			
			// Every member kind whose metadata name is no C#: each must be written as it is declared, and
			// no signature may carry .ctor or an op_ name. The init accessor was shown as set, which
			// reads as a property that can be assigned after construction.
			new("answer fixes: an outline writes constructors, finalizers, operators and init accessors as declared", async () =>
			{
				var outline = await Call("roslyn_get_file_outline", new { filePath = "App/Shapes.cs", projectPath = solution });
				var types   = outline?["types"]?.AsArray();
				var derived = types?.FirstOrDefault(type => type?["name"]?.GetValue<string>() == "Derived");
				var baseOne = types?.FirstOrDefault(type => type?["name"]?.GetValue<string>() == "Base");
				var methods = Strings(derived?["members"]?["method"]);
				var props   = Strings(baseOne?["members"]?["property"]);
				
				string[] expected = [
					"static Derived()",
					"public Derived(int size)",
					"~Derived()",
					"public static Derived operator +(Derived a, Derived b)",
					"public static implicit operator int(Derived d)",
				];
				
				var missing = expected.Except(methods).ToArray();
				var raw     = methods.Where(signature => signature.Contains(".ctor") || signature.Contains("op_")).ToArray();
				
				return missing.Length == 0 && raw.Length == 0 && props.Contains("public int Size { get; init; }")
					? (true, "PASS  (constructors, finalizer, operators and init accessor as declared)")
					: (false, $"FAIL  (missing: [{string.Join("; ", missing)}]; metadata names: [{string.Join("; ", raw)}]; properties: [{string.Join("; ", props)}])");
			}),
			
			// A static import and an alias of a type name types; an alias of a namespace and a plain
			// import name namespaces.
			new("answer fixes: usings file an alias of a type and a static import under type", async () =>
			{
				var answer = await Call("roslyn_get_usings", new { filePath = "App/Shapes.cs", projectPath = solution });
				var usings = answer?["usings"]?.AsArray().Select(item => item!).ToArray() ?? [];
				
				JsonNode? With(string field, string value) => usings.FirstOrDefault(item => item[field]?.GetValue<string>() == value);
				
				var plain   = With("namespace", "System.Text");
				var math    = With("type", "System.Math");
				var builder = With("alias", "Builder");
				var texts   = With("alias", "Texts");
				
				var pass = plain is not null && plain["alias"] is null
					&& math?["static"]?.GetValue<bool>() == true
					&& builder?["type"]?.GetValue<string>() == "System.Text.StringBuilder" && builder["namespace"] is null
					&& texts?["namespace"]?.GetValue<string>() == "System.Text" && texts["type"] is null;
				
				return pass
					? (true, "PASS  (namespaces and types told apart)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Column 14 of line 19 is the opening quote of "MessageId".
			new("answer fixes: a string literal is a literal, with its type and value", async () =>
			{
				var answer = await Call("roslyn_get_symbol_info", new { filePath = "App/Shapes.cs", line = 19, column = 14, projectPath = solution });
				
				return answer?["kind"]?.GetValue<string>() == "literal"
					&& answer["name"]?.GetValue<string>() == "\"MessageId\""
					&& answer["type"]?.GetValue<string>() == "string"
					&& answer["constant_value"]?.GetValue<string>() == "\"MessageId\""
					? (true, "PASS  (kind literal, type string, its value)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Run reads Length and Size and calls Abs: three entries by default, one without accessors.
			new("answer fixes: a call graph leaves out property reads when asked", async () =>
			{
				var all  = await Call("roslyn_get_call_graph", new { symbolName = "Run", containingType = "Derived", projectPath = solution });
				var only = await Call("roslyn_get_call_graph", new { symbolName = "Run", containingType = "Derived", includeAccessors = false, projectPath = solution });
				
				string[] Callees(JsonNode? answer) => answer?["calls"]?.AsArray().Select(call => call?["callee"]?.GetValue<string>() ?? "").ToArray() ?? [];
				
				var withAccessors = Callees(all);
				var without       = Callees(only);
				
				return withAccessors.Any(callee => callee.EndsWith("Size", StringComparison.Ordinal))
					&& without.Length == 1 && without[0].Contains("Abs", StringComparison.Ordinal)
					? (true, $"PASS  ({withAccessors.Length} with accessors, 1 without)")
					: (false, $"FAIL  (with: [{string.Join(", ", withAccessors)}]; without: [{string.Join(", ", without)}])");
			}),
			
			// A source type and a type of a referenced assembly alike; object is no base worth naming.
			new("answer fixes: type members name the base type", async () =>
			{
				var derived = await Call("roslyn_get_type_members", new { typeName = "Derived", projectPath = solution });
				var plain   = await Call("roslyn_get_type_members", new { typeName = "Base", projectPath = solution });
				var stream  = await Call("roslyn_get_type_members", new { typeName = "System.IO.MemoryStream", projectPath = o.PathOf("App/App.csproj") });
				
				return derived?["base_type"]?.GetValue<string>() == "App.Base"
					&& plain is not null && plain["error"] is null && plain["base_type"] is null
					&& stream?["base_type"]?.GetValue<string>() == "System.IO.Stream"
					? (true, "PASS  (App.Base, none for object, System.IO.Stream)")
					: (false, $"FAIL  (Derived: {Show(derived)}; Base: {Show(plain)}; MemoryStream: {Show(stream)})");
			}),
			
			// SpareThing lies in the sibling project, LocalSpare in the solution's own: both unused, and only
			// the first is marked, since only its repository's own solution can judge it.
			new("answer fixes: an unused symbol of a project outside the solution's directory is marked", async () =>
			{
				var answer = await Call("roslyn_find_unused", new { projectPath = solution });
				var unused = answer?["unused"]?.AsArray().Select(item => item!).ToArray() ?? [];
				var spare  = unused.FirstOrDefault(item => item["name"]?.GetValue<string>().Contains("SpareThing") == true);
				var local  = unused.FirstOrDefault(item => item["name"]?.GetValue<string>().Contains("LocalSpare") == true);
				
				return spare?["outside_solution"]?.GetValue<bool>() == true
					&& local is not null && local["outside_solution"] is null
					&& answer?["_caution"]?.GetValue<string>().Contains("outside the solution's directory") == true
					? (true, "PASS  (the sibling's symbol marked, the solution's own not)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// A static abstract operator implemented explicitly has the kind ExplicitInterfaceImplementation,
			// and its name is the interface's and op_Addition.
			new("answer fixes: an operator implemented explicitly is written as declared", async () =>
			{
				var outline = await Call("roslyn_get_file_outline", new { filePath = "App/Calls.cs", projectPath = solution });
				var num     = outline?["types"]?.AsArray().FirstOrDefault(type => type?["name"]?.GetValue<string>() == "Num");
				var methods = Strings(num?["members"]?["method"]);
				
				// The interface's own member says 'abstract': 'static' alone there is a member with a body.
				var add      = outline?["types"]?.AsArray().FirstOrDefault(type => type?["name"]?.GetValue<string>().StartsWith("IAdd", StringComparison.Ordinal) == true);
				var declared = Strings(add?["members"]?["method"]).Concat(Strings(add?["members"]?["operator"])).ToArray();
				
				return methods.Contains("static Num IAdd<Num>.operator +(Num a, Num b)") && declared.Any(signature => signature.EndsWith("static abstract T operator +(T a, T b)", StringComparison.Ordinal))
					? (true, "PASS  (static Num IAdd<Num>.operator +, static abstract T operator +)")
					: (false, $"FAIL  ([{string.Join("; ", methods)}]; [{string.Join("; ", declared)}])");
			}),
			
			// A type named with a keyword: its constructor and finalizer, and a field named so, need the '@'.
			new("answer fixes: names that are keywords are escaped in signatures", async () =>
			{
				var outline = await Call("roslyn_get_file_outline", new { filePath = "App/Calls.cs", projectPath = solution });
				var keyword = outline?["types"]?.AsArray().FirstOrDefault(type => type?["name"]?.GetValue<string>() is "event" or "@event");
				var methods = Strings(keyword?["members"]?["method"]);
				var fields  = Strings(keyword?["members"]?["field"]);
				
				return methods.Contains("public @event()") && methods.Contains("~@event()") && fields.Contains("public int @class")
					? (true, "PASS  (@event, ~@event, @class)")
					: (false, $"FAIL  (methods: [{string.Join("; ", methods)}]; fields: [{string.Join("; ", fields)}])");
			}),
			
			// Line 14 holds Value twice, as two fields of two types; the column is on 'right'. The name alone
			// does not say which Value, so nothing is renamed and the answer lists both.
			new("answer fixes: a rename whose name is two symbols on the line is refused with their columns", async () =>
			{
				var column = Calls[13].IndexOf("right.Value", StringComparison.Ordinal) + 1;
				var answer = await Call("roslyn_preview_rename", new { symbolName = "Value", newName = "Amount", filePath = "App/Calls.cs", line = 14, column, projectPath = solution });
				var text   = answer?["message"]?.GetValue<string>() ?? "";
				
				return answer?["token"] is null && text.Contains("2 different symbols") && text.Contains("Pair.Value") && text.Contains("Other.Value")
					? (true, "PASS  (refused, both listed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Missing binds to nothing on line 16. From 'var' and from the name itself alike, the lookup
			// walked up to the method around it and previewed a rename of Go.
			new("answer fixes: a rename of a name that does not bind is refused, never its method", async () =>
			{
				var fromVar  = await Call("roslyn_preview_rename", new { symbolName = "Missing", newName = "Found", filePath = "App/Calls.cs", line = 16,
					column = Calls[15].IndexOf("var", StringComparison.Ordinal) + 1, projectPath = solution });
				var fromName = await Call("roslyn_preview_rename", new { symbolName = "Missing", newName = "Found", filePath = "App/Calls.cs", line = 16,
					column = Calls[15].IndexOf("Missing", StringComparison.Ordinal) + 1, projectPath = solution });
				
				static bool Refused(JsonNode? answer) => answer?["token"] is null && answer?["message"]?.GetValue<string>().Contains("does not bind") == true;
				
				return Refused(fromVar) && Refused(fromName)
					? (true, "PASS  (refused from both columns)")
					: (false, $"FAIL  (from var: {Show(fromVar)}; from the name: {Show(fromName)})");
			}),
			
			// 'var' in 'var String' resolves to System.String, whose name is the one asked for: the column is
			// still not on the name, and the local of line 17 is what is meant.
			new("answer fixes: a rename from 'var' takes the local of the name, not the type 'var' stands for", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "String", newName = "Text", filePath = "App/Calls.cs", line = 17,
					column = Calls[16].IndexOf("var", StringComparison.Ordinal) + 1, projectPath = solution });
				
				return answer?["token"]?.GetValue<string>() is { Length: > 0 }
					? (true, "PASS  (previewed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Amb(1, 1) of line 18 fits both overloads equally: no symbol, two candidates. Taking the first
			// candidate previewed a rename of an overload the call does not choose.
			new("answer fixes: a rename of an ambiguous call is refused and lists the overloads", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "Amb", newName = "Picked", filePath = "App/Calls.cs", line = 18,
					column = Calls[17].IndexOf("Amb(1", StringComparison.Ordinal) + 1, projectPath = solution });
				var text   = answer?["message"]?.GetValue<string>() ?? "";
				
				return answer?["token"] is null && text.Contains("does not bind") && text.Contains("Amb(int, long)") && text.Contains("Amb(long, int)")
					? (true, "PASS  (refused, both overloads listed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// 'Text name' on line 5 of Alias.cs binds to System.String; the name written is the alias, which
			// is in source, and a refusal as 'not in source' named the type it stands for.
			new("answer fixes: a rename with the column on a use of an alias previews the alias", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "Text", newName = "Words", filePath = "App/Alias.cs", line = 5, column = 19, projectPath = solution });
				
				return answer?["token"]?.GetValue<string>() is { Length: > 0 }
					? (true, "PASS  (previewed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Line 19 names Twice as the type and as its constructor, line 20 Id as the generic method and as
			// Id<int> called: one rename each, which a comparison of the symbols as bound took for two.
			new("answer fixes: a type and its constructor, a generic method and its call, are one symbol on the line", async () =>
			{
				var type   = await Call("roslyn_preview_rename", new { symbolName = "Twice", newName = "Once", filePath = "App/Calls.cs", line = 19, column = 1, projectPath = solution });
				var method = await Call("roslyn_preview_rename", new { symbolName = "Id", newName = "Same", filePath = "App/Calls.cs", line = 20, column = 1, projectPath = solution });
				
				return type?["token"]?.GetValue<string>() is { Length: > 0 } && method?["token"]?.GetValue<string>() is { Length: > 0 }
					? (true, "PASS  (both previewed)")
					: (false, $"FAIL  (type: {Show(type)}; method: {Show(method)})");
			}),
			
			// The alias's name in 'using Text = System.String;' is an identifier that binds to nothing by
			// itself; the alias is what the using directive declares, and it is in source.
			new("answer fixes: a rename with the column on an alias's name previews the alias", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "Text", newName = "Words", filePath = "App/Alias.cs", line = 1, column = 7, projectPath = solution });
				
				return answer?["token"]?.GetValue<string>() is { Length: > 0 }
					? (true, "PASS  (previewed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Missing.Nowhere binds to nothing: an error type, which says nothing about a type being meant.
			new("answer fixes: an alias that does not bind stays under namespace", async () =>
			{
				var answer = await Call("roslyn_get_usings", new { filePath = "App/Calls.cs", projectPath = solution });
				var gone   = answer?["usings"]?.AsArray().FirstOrDefault(item => item?["alias"]?.GetValue<string>() == "Gone");
				
				return gone?["namespace"]?.GetValue<string>() == "Missing.Nowhere" && gone["type"] is null
					? (true, "PASS  (under namespace)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Column 27 of line 8 is the 'i' of "n is ", text of the interpolated string between no holes.
			new("answer fixes: the text of an interpolated string is a literal", async () =>
			{
				var answer = await Call("roslyn_get_symbol_info", new { filePath = "App/Calls.cs", line = 8, column = 27, projectPath = solution });
				
				return answer?["kind"]?.GetValue<string>() == "literal" && answer["type"]?.GetValue<string>() == "string"
					? (true, "PASS  (kind literal, type string)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Column 2 of line 7 is 'void'; WriteLine is on the line, and is the framework's.
			new("answer fixes: a rename of a framework member named on the line says it is not in source", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "WriteLine", newName = "Write2", filePath = "App/Calls.cs", line = 7, column = 2, projectPath = solution });
				
				// A refusal says nothing of a symbol taken from the line.
				return answer?["token"] is null && answer?["message"]?.GetValue<string>().StartsWith("'WriteLine' on line 7 is", StringComparison.Ordinal) == true
					&& answer["_caution"] is null
					? (true, "PASS  (named, and not in source)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Column 29 of line 7 is WriteLine itself: the name is on the line, and the answer must not deny it.
			new("answer fixes: a rename with the column on a framework member names it, not in source", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "WriteLine", newName = "Write2", filePath = "App/Calls.cs", line = 7, column = 29, projectPath = solution });
				
				return answer?["token"] is null && answer?["message"]?.GetValue<string>().StartsWith("'WriteLine' on line 7 is", StringComparison.Ordinal) == true
					&& answer["_caution"] is null
					? (true, "PASS  (named, not in source, no caution)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// The solution file in build/ lists the repository's own project from src/: not another repository's.
			new("answer fixes: a project of the solution's own repository is not marked outside", async () =>
			{
				var answer = await Call("roslyn_find_unused", new { projectPath = h.PathOf("build/Home.slnx") });
				var spare  = answer?["unused"]?.AsArray().FirstOrDefault(item => item?["name"]?.GetValue<string>().Contains("HomeSpare") == true);
				
				return spare is not null && spare["outside_solution"] is null
					? (true, "PASS  (listed, not marked)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// Column 3 of line 19 is 'var', which binds to System.String: the renamer threw for it. With a
			// name that is not on the line, the answer says what the position is; with the name of the
			// local, the local is taken.
			new("answer fixes: a rename on a keyword is a structured error when the name is not on the line", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "missing", newName = "found", filePath = "App/Shapes.cs", line = 19, column = 3, projectPath = solution });
				
				return answer?["token"] is null && answer?["message"]?.GetValue<string>().Contains("not in source") == true
					? (true, "PASS  (structured: not in source)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			new("answer fixes: a rename on a keyword takes the identifier of the name on that line", async () =>
			{
				var preview = await Call("roslyn_preview_rename", new { symbolName = "text", newName = "message", filePath = "App/Shapes.cs", line = 19, column = 3, projectPath = solution });
				
				if(preview?["token"]?.GetValue<string>() is not { } token)
					
					return (false, $"FAIL  (no preview: {Show(preview)})");
				
				// The answer says that the name, not the column, chose the symbol.
				if(preview["_caution"]?.GetValue<string>().Contains("'text' at column 7 was taken") != true)
					
					return (false, $"FAIL  (no caution naming the column taken: {Show(preview)})");
				
				var applied = await Call("roslyn_apply_rename", new { token, approval = "y", projectPath = solution });
				var after   = File.ReadAllText(o.PathOf("App/Shapes.cs"));
				
				return after.Contains("var message = \"MessageId\";") && after.Contains("return message.Length")
					? (true, "PASS  (the local was renamed, both of its uses)")
					: (false, $"FAIL  (apply: {Show(applied)}; file: {after})");
			}),
			
			// A line number from before an edit, off by one: line 4 of Moved.cs is the class's opening
			// brace above the field 'made', and the position resolved to the class, which was previewed
			// for a rename across every file that uses it, with a token to apply (#639). The name given
			// says that the class was not meant: nothing is previewed, and the answer names the lines
			// that do hold the name (5, the field, and 7, its use), which is where the line went.
			new("answer fixes: a rename at a line that does not hold the name does not preview the declaration around it", async () =>
			{
				var answer  = await Call("roslyn_preview_rename", new { symbolName = "made", newName = "clearable", filePath = "App/Moved.cs", line = 4, column = 1, projectPath = solution });
				var message = answer?["message"]?.GetValue<string>() ?? "";
				
				return answer?["token"] is null && message.Contains("The position 4:1 resolves to") && message.Contains("Mover") && message.Contains("not to 'made'") && message.Contains("on line 5, 7")
					? (true, "PASS  (refused, naming lines 5 and 7)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// What a position inside a declaration is still for: line 11 is a line of Body's body and
			// holds no 'Body', and with the method's own name the method is previewed, as before. The
			// refusal above must not take that away.
			new("answer fixes: a rename at a line inside the member that is named still previews that member", async () =>
			{
				var answer = await Call("roslyn_preview_rename", new { symbolName = "Body", newName = "Whole", filePath = "App/Moved.cs", line = 11, column = 3, projectPath = solution });
				
				return answer?["token"]?.GetValue<string>() is { Length: > 0 }
					? (true, "PASS  (previewed)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
			
			// The name a call gives is read as the rest of the server reads names, or the check lets the
			// wrong symbol through: 'Cache<T>.Evict' cut at its type arguments is 'Cache', the class the
			// stale line 18 (its opening brace) resolves to, which was the failure of #639 again. Read
			// to its last segment it is 'Evict', declared on line 34.
			new("answer fixes: a rename names its member through a generic type, and the type around a stale line is not taken for it", async () =>
			{
				var stale   = await Call("roslyn_preview_rename", new { symbolName = "Cache<T>.Evict", newName = "Drop", filePath = "App/Moved.cs", line = 18, column = 1, projectPath = solution });
				var inside  = await Call("roslyn_preview_rename", new { symbolName = "Cache<T>.Evict", newName = "Drop", filePath = "App/Moved.cs", line = 35, column = 2, projectPath = solution });
				var message = stale?["message"]?.GetValue<string>() ?? "";
				
				return stale?["token"] is null && message.Contains("not to 'Evict'") && message.Contains("on line 34") && inside?["token"] is not null
					? (true, "PASS  (the class is refused, the member's body previews)")
					: (false, $"FAIL  (stale: {Show(stale)}; inside: {Show(inside)})");
			}),
			
			// Three declarations whose symbol is not named as the source names them, each asked for from
			// a line of its own body that holds no name (an opening brace): an explicit interface
			// implementation is 'App.IRun.Run' to the compiler, the block of a getter is 'get_Count',
			// and a name in another case is still that member's. Each previewed before the check and
			// must still.
			new("answer fixes: a rename inside an explicit implementation, an accessor and under another case still previews", async () =>
			{
				var explicitOne = await Call("roslyn_preview_rename", new { symbolName = "Run", newName = "Go", filePath = "App/Moved.cs", line = 30, column = 2, projectPath = solution });
				var accessor    = await Call("roslyn_preview_rename", new { symbolName = "Count", newName = "Size", filePath = "App/Moved.cs", line = 24, column = 3, projectPath = solution });
				var otherCase   = await Call("roslyn_preview_rename", new { symbolName = "body", newName = "Whole", filePath = "App/Moved.cs", line = 10, column = 2, projectPath = solution });
				
				// Another case counts only where the file has no identifier of the spelling given:
				// 'count' is the field beside the property 'Count', and line 22, the property's brace,
				// must not preview the property for it.
				var fieldName = await Call("roslyn_preview_rename", new { symbolName = "count", newName = "total", filePath = "App/Moved.cs", line = 22, column = 2, projectPath = solution });
				
				if(fieldName?["token"] is not null || fieldName?["message"]?.GetValue<string>().Contains("not to 'count'") != true)
					
					return (false, $"FAIL  (the property was taken for the field: {Show(fieldName)})");
				
				return explicitOne?["token"] is not null && accessor?["token"] is not null && otherCase?["token"] is not null
					? (true, "PASS  (all three previewed)")
					: (false, $"FAIL  (explicit: {Show(explicitOne)}; accessor: {Show(accessor)}; other case: {Show(otherCase)})");
			}),
			
			// The reference and caller searches resolve a position the same way, and a stale line there
			// answered with the uses of the class as if they were the member's, without a word. A
			// position is documented to resolve instead of the name, so the search is still answered,
			// and says that it is for another symbol and where the name is. Line 4 is Mover's opening
			// brace. The position of the name itself (line 5, column 6) is the control: no caution.
			new("answer fixes: a reference or caller search at a line that does not hold the name says which symbol it answered for", async () =>
			{
				var references = await Call("roslyn_find_references", new { symbolName = "made", filePath = "App/Moved.cs", line = 4, column = 1, projectPath = solution });
				var callers    = await Call("roslyn_find_callers", new { symbolName = "Use", filePath = "App/Moved.cs", line = 4, column = 1, projectPath = solution });
				var onName     = await Call("roslyn_find_references", new { symbolName = "made", filePath = "App/Moved.cs", line = 5, column = 6, projectPath = solution });
				
				static bool Said(JsonNode? answer, string name, string lines)
					=> answer?["_caution"]?.GetValue<string>() is { } caution && caution.Contains($"not to '{name}'") && caution.Contains(lines);
				
				return Said(references, "made", "on line 5, 7") && Said(callers, "Use", "on line 7") && onName?["_caution"] is null && onName?["total_references"]?.GetValue<int>() == 1
					? (true, "PASS  (both say it, with the lines of the name; the name's own position has no caution)")
					: (false, $"FAIL  (references: {Show(references)}; callers: {Show(callers)}; on the name: {Show(onName)})");
			}),
			
			// An edit's regex runs over the whole file, where a search's runs over each line: without
			// line anchors '^\tbeta$' matched nothing, and a glob, anchored at both ends, matched only
			// a file of one line (#645). The file is CRLF: '$' must be before the carriage return, and
			// '.*' must not take it, or the line replaced whole loses its CR. The file is read raw.
			new("answer fixes: a regex or glob edit matches at lines, and keeps a CRLF file's line breaks", async () =>
			{
				// Every line ends in 'a': a pattern for lines that do not must find none, and not the
				// carriage return each line has before its line break.
				var none  = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "^.*[^a\\n]$", replacement = "X", mode = "regex", projectPath = solution });
				
				if(none?["applied"]?.GetValue<bool>() == true)
					
					return (false, $"FAIL  (a line's carriage return was matched: {Show(none)})");
				
				var exact = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "^\\tbeta$", replacement = "\tBETA", mode = "regex", projectPath = solution });
				var whole = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "^(.*)gamma.*$", replacement = "$1delta", mode = "regex", projectPath = solution });
				var glob  = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "*alpha", replacement = "\tfirst", mode = "glob", projectPath = solution });
				
				// A carriage return the pattern names in a spelling that is not read off it matches
				// nothing in the text without carriage returns, and is then matched against the file.
				var named = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "BETA\\x0D\\n\\tdelta", replacement = "BETA\r\n\tDELTA", mode = "regex", projectPath = solution });
				
				// And one that names it without the line break after it: read off the pattern, since
				// its match holds no whole line break to tell it by.
				var alone = await Call("roslyn_replace_in_file", new { filePath = "App/Lines.txt", pattern = "DELTA\\x0D$", replacement = "omega\r", mode = "regex", projectPath = solution });
				var text  = File.ReadAllText(o.PathOf("App/Lines.txt"));
				
				if(alone?["applied"]?.GetValue<bool>() != true)
					
					return (false, $"FAIL  (a carriage return named as \\x0D before the line's end was not matched: {Show(alone)})");
				
				return text == "\tfirst\r\n\tBETA\r\n\tomega\r\n"
					? (true, "PASS  (each pattern replaced its one place, every CRLF kept)")
					: (false, $"FAIL  (file: {System.Text.Json.JsonSerializer.Serialize(text)}; exact: {Show(exact)}; whole: {Show(whole)}; glob: {Show(glob)}; named: {Show(named)})");
			}),
			
			// Without recursion the walk took the root's own files whatever the pattern named, so a
			// pattern with a directory found nothing (#645). It is the files directly in that directory:
			// five sources and the project file of App, nothing of its obj. A pattern that names no
			// directory is still the root alone, which has no source file.
			new("answer fixes: a listing without recursion is the files directly in the directory the pattern names", async () =>
			{
				var inApp  = await Call("roslyn_list_files", new { pattern = "App/*.{cs,csproj}", recursive = false, projectPath = solution });
				var inRoot = await Call("roslyn_list_files", new { pattern = "**/*.cs", recursive = false, projectPath = solution });
				var names  = Strings(inApp?["files"]).Select(file => file.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
				
				return names.SequenceEqual(["App/Alias.cs", "App/App.csproj", "App/Calls.cs", "App/Moved.cs", "App/Shapes.cs", "App/Spare.cs"]) && Strings(inRoot?["files"]).Length == 0
					? (true, "PASS  (the six files of App; none for the root)")
					: (false, $"FAIL  (App: {Show(inApp)}; root: {Show(inRoot)})");
			}),
			
			// A project as projectPath searched its whole solution (#645): 'class \w*Spare' is declared
			// once in App and once in the solution's other project. Named by its file or its directory,
			// App is searched alone and the hint says so; the solution, the control, finds both and
			// says nothing.
			new("answer fixes: a search with a project as projectPath searches that project alone, and says so", async () =>
			{
				var all    = await Call("roslyn_search_files", new { pattern = "class \\w*Spare", projectPath = solution });
				var byFile = await Call("roslyn_search_files", new { pattern = "class \\w*Spare", projectPath = o.PathOf("App/App.csproj") });
				var byDir  = await Call("roslyn_search_files", new { pattern = "class \\w*Spare", projectPath = o.PathOf("App") });
				
				static bool Alone(JsonNode? answer)
					=> answer?["total_matches"]?.GetValue<int>() == 1 && answer.ToJsonString().Contains("LocalSpare")
					&& answer["hint"]?.GetValue<string>().Contains("App.csproj alone") == true;
				
				return all?["total_matches"]?.GetValue<int>() == 2 && all["hint"] is null && Alone(byFile) && Alone(byDir)
					? (true, "PASS  (two in the solution; one in the project, by file and by directory, with the hint)")
					: (false, $"FAIL  (solution: {Show(all)}; by file: {Show(byFile)}; by directory: {Show(byDir)})");
			}),
			
			// A solution without a project never loads, whatever is retried, and was answered as
			// \"temporarily unavailable, retry in a moment\" after three attempts (#645). It is answered
			// as what it is, with what to do.
			new("answer fixes: a solution without a project is not answered as a transient fault", async () =>
			{
				var answer = await Call("roslyn_list_types", new { projectPath = e.PathOf("Empty.slnx") });
				var error  = answer?["error"]?.GetValue<string>() ?? "";
				var hint   = answer?["hint"]?.GetValue<string>() ?? "";
				
				return error.Contains("contains no projects") && !error.Contains("temporarily") && hint.StartsWith("Not transient", StringComparison.Ordinal) && answer?["retryable"] is null
					? (true, "PASS  (named as it is, with the remedy)")
					: (false, $"FAIL  ({Show(answer)})");
			}),
		};
		
		return new TestGroup($"Answer Fixes ({tests.Count} tests)", tests, Teardown: () => {
			
			o.Dispose();
			s.Dispose();
			h.Dispose();
			e.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
