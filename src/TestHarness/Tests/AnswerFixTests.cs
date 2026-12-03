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
				
				var applied = await Call("roslyn_apply_rename", new { token, approval = "y", projectPath = solution });
				var after   = File.ReadAllText(o.PathOf("App/Shapes.cs"));
				
				return after.Contains("var message = \"MessageId\";") && after.Contains("return message.Length")
					? (true, "PASS  (the local was renamed, both of its uses)")
					: (false, $"FAIL  (apply: {Show(applied)}; file: {after})");
			}),
		};
		
		return new TestGroup($"Answer Fixes ({tests.Count} tests)", tests, Teardown: () => {
			
			o.Dispose();
			s.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
