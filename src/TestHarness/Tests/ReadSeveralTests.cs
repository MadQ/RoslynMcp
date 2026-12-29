using System.Text;
using System.Text.Json.Nodes;

/// <summary>
///     Several places read in one call (#649): ranges in <c>roslyn_read_file</c>, a list of names in
///     <c>roslyn_get_member_body</c> and in <c>roslyn_find_callers</c>.
///     <para>
///         Gathering ten small ranges from several files for one change was ten calls, and one
///         shell command: the reason agents gave most for reading C# with <c>sed</c>. So what is
///         checked here is what makes one call worth as much as the ten: each place is answered
///         with its own header in the order asked, a place that cannot be read fails alone, and a
///         call that would return more than a client shows marks what it left out instead of
///         cutting its end.
///     </para>
///     <para>
///         One fixture project. <c>Alpha.cs</c> and <c>Beta.cs</c> hold two small classes whose
///         methods call each other, so that the lines of a range and the callers of a name are
///         known. <c>Left.cs</c> and <c>Right.cs</c> are the two parts of a partial class.
///         <c>Big.cs</c> (about 1,500 lines) and <c>Wide.cs</c> (about 600) are there for the limit
///         of 2,000 lines: read one after the other they do not fit into one answer.
///         <c>Huge.cs</c> (about 2,100) is over the limit by itself.
///     </para>
/// </summary>
static class ReadSeveralTests
{
	/// <param name="ctx">The harness server.</param>
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("ReadSeveral");
		
		fx.Write("Alpha.cs", "namespace Several;\n\npublic class Alpha\n{\n\tpublic int One() => 1;\n\n\tpublic int Two()\n\t{\n\t\treturn One() + 1;\n\t}\n}\n");
		fx.Write("Beta.cs", "namespace Several;\n\npublic class Beta\n{\n\tpublic int Caller(Alpha alpha) => alpha.One() + alpha.Two();\n\n\tpublic int Again(Alpha alpha) => alpha.Two();\n}\n");
		fx.Write("Left.cs", "namespace Several;\n\npublic partial class Split\n{\n\tpublic int Left => 1;\n}\n");
		fx.Write("Right.cs", "namespace Several;\n\npublic partial class Split\n{\n\tpublic int Right => 2;\n}\n");
		
		// Local functions (#672): Inner is one of its name, Twin is in two methods, and Shadow is
		// both a method of the class and a local function in Outer.
		fx.Write("Locals.cs", "namespace Several;\n\npublic class Locals\n{\n\tpublic int Outer()\n\t{\n\t\treturn Inner() + Twin() + Shadow();\n\n\t\tint Inner() => 7;\n\n\t\tint Twin() => 1;\n\n\t\tint Shadow() => 3;\n\t}\n\n\tpublic int Other()\n\t{\n\t\treturn Twin();\n\n\t\tint Twin() => 2;\n\t}\n\n\tpublic int Shadow() => 4;\n}\n");
		
		// Two projects in one solution, for a local function that is in the second only (#672).
		const string Plain = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
		
		var two = TestFixtures.NewAdhocDir("ReadSeveralTwo");
		
		two.Write("Two.slnx", "<Solution>\n  <Project Path=\"First/First.csproj\" />\n  <Project Path=\"Second/Second.csproj\" />\n</Solution>\n");
		two.Write("First/First.csproj", Plain);
		two.Write("First/Empty.cs", "namespace First;\n\npublic class Empty { }\n");
		two.Write("Second/Second.csproj", Plain);
		two.Write("Second/Uses.cs", "namespace Second;\n\npublic class Uses\n{\n\tpublic int Go()\n\t{\n\t\treturn Relative();\n\n\t\tint Relative() => 5;\n\t}\n}\n");
		
		fx.Write("Big.cs", Filler("Big", 1500));
		fx.Write("Wide.cs", Filler("Wide", 600));
		fx.Write("Huge.cs", Filler("Huge", 2100));
		fx.Write("notes.txt", "first\nsecond\nthird\n");
		
		// Every content block of the answer, as text: a header block, then for each place its own
		// header and its source. A test reads them by position, which is the order asked.
		async Task<string[]> Blocks(string tool, object args)
		{
			await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call", @params = new { name = tool, arguments = args } });
			
			return (await ctx.ReceiveAsync())?["result"]?["content"] is JsonArray content
				? [..content.Select(block => block?["text"]?.GetValue<string>() ?? "")]
				: [];
		}
		
		static JsonNode? Json(string[] blocks, int index)
		{
			try {
				return index < blocks.Length ? JsonNode.Parse(blocks[index]) : null;
			}
			catch(System.Text.Json.JsonException) {
				return null;
			}
		}
		
		static int Number(JsonNode? node, string name) => node?[name]?.GetValue<int>() ?? -1;
		
		static string Text(JsonNode? node, string name) => node?[name]?.GetValue<string>() ?? "";
		
		static string Show(string[] blocks) => blocks.Length == 0 ? "no result" : string.Join(" ⏎ ", blocks.Select(block => block.Length > 160 ? block[..160] + "…" : block)).Replace("\n", "\\n");
		
		var tests = new List<TestCase> {
			
			// Three ranges, written the three ways an entry can be: lines as a search reports them,
			// two numbers, and neither (the whole file). Each is answered in the order asked with the
			// header a call for it alone has, and with exactly its lines: an agent that copies a
			// range into an edit must get the text of that range and of no other.
			new("read several: ranges of two C# files and a text file come back in order, each with its header", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new {
					projectPath = fx.Csproj,
					ranges = new object[] {
						new { filePath = "Alpha.cs", lines = "5-5" },
						new { filePath = "Beta.cs", startLine = 5, endLine = 7 },
						new { filePath = "notes.txt" },
					},
				});
				
				var head = Json(blocks, 0);
				
				var ok = blocks.Length == 7
					&& Number(head, "ranges") == 3 && Number(head, "read") == 3 && Number(head, "failed") == 0 && head?["not_read"] is null
					&& Text(Json(blocks, 1), "file") == "Alpha.cs" && Number(Json(blocks, 1), "start_line") == 5 && Number(Json(blocks, 1), "end_line") == 5
					&& blocks[2] == "\tpublic int One() => 1;\n"
					&& Text(Json(blocks, 3), "file") == "Beta.cs" && Number(Json(blocks, 3), "start_line") == 5 && Number(Json(blocks, 3), "end_line") == 7
					&& blocks[4].StartsWith("\tpublic int Caller(") && blocks[4].TrimEnd().EndsWith("alpha.Two();")
					&& Text(Json(blocks, 5), "file") == "notes.txt" && Text(Json(blocks, 5), "source") == "disk"
					&& blocks[6].StartsWith("first\nsecond\nthird");
				
				return ok ? (true, "PASS  (3 ranges, 7 blocks, each range's own lines)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// A range that cannot be read must not cost the others: of four ranges, one names no
			// file and one has lines that are no range. Each of the two says which entry of the
			// call it was (range) and why, and the two good ranges are read around them.
			new("read several: a range that cannot be read has its own error and the others are read", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new {
					projectPath = fx.Csproj,
					ranges = new object[] {
						new { filePath = "Alpha.cs", lines = "1" },
						new { filePath = "Missing.cs" },
						new { filePath = "Alpha.cs", lines = "x-y" },
						new { filePath = "Beta.cs", lines = "3-3" },
					},
				});
				
				var head = Json(blocks, 0);
				
				var ok = blocks.Length == 7
					&& Number(head, "read") == 2 && Number(head, "failed") == 2
					&& blocks[2] == "namespace Several;\n"
					&& Number(Json(blocks, 3), "range") == 2 && Text(Json(blocks, 3), "file") == "Missing.cs" && Text(Json(blocks, 3)?["failed"], "error").Length > 0
					&& Number(Json(blocks, 4), "range") == 3 && Text(Json(blocks, 4)?["failed"], "error").Contains("no line range")
					&& blocks[6] == "public class Beta\n";
				
				return ok ? (true, "PASS  (2 read, 2 failed with their own errors)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// The limit. Big.cs alone is under 2,000 lines and is read; Wide.cs after it would pass
			// the limit and is marked not_read, with the lines it would have been; the one line of
			// Alpha.cs after that still fits and is read. So an answer is never cut by the client
			// at a place nobody can see, and a small range is not lost to a large one before it.
			new("read several: a range past 2,000 lines is marked not_read, and a later one that fits is read", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new {
					projectPath = fx.Csproj,
					ranges = new object[] {
						new { filePath = "Big.cs" },
						new { filePath = "Wide.cs" },
						new { filePath = "Alpha.cs", lines = "5" },
					},
				});
				
				var head   = Json(blocks, 0);
				var marked = Json(blocks, 3);
				
				var ok = blocks.Length == 6
					&& Number(head, "read") == 2 && Number(head, "failed") == 0 && Number(head, "not_read") == 1 && Text(head, "hint").Contains("not read")
					&& Text(Json(blocks, 1), "file") == "Big.cs"
					&& Number(marked, "range") == 2 && Text(marked, "file") == "Wide.cs" && Text(marked, "lines").StartsWith("1-") && Text(marked, "not_read").Contains("2,000")
					&& blocks[5] == "\tpublic int One() => 1;\n";
				
				return ok ? (true, "PASS  (Big.cs read, Wide.cs not_read, Alpha.cs read)") : (false, $"FAIL  ({Show(blocks.Length > 2 ? [blocks[0], blocks[1], ..blocks[3..]] : blocks)})");
			}),
			
			// The first range that can be read is read whatever it holds, as a call for it alone
			// would be: Huge.cs is over the limit by itself, and comes whole. A limit applied to it
			// would answer nothing at all, for a file a single call returns. 'First' is the first one
			// read, not the first entry: the entry before it names no file. What follows no longer
			// fits and is marked.
			new("read several: the first range read comes whole even when it alone passes the limit", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new {
					projectPath = fx.Csproj,
					ranges = new object[] {
						new { filePath = "Missing.cs" },
						new { filePath = "Huge.cs" },
						new { filePath = "Alpha.cs", lines = "5" },
					},
				});
				
				var head = Json(blocks, 0);
				
				var ok = blocks.Length == 5
					&& Number(head, "read") == 1 && Number(head, "failed") == 1 && Number(head, "not_read") == 1
					&& Text(Json(blocks, 2), "file") == "Huge.cs" && Number(Json(blocks, 2), "end_line") > 2000
					&& blocks[3].Contains("// line 2100")
					&& Number(Json(blocks, 4), "range") == 3 && Text(Json(blocks, 4), "not_read").Length > 0;
				
				return ok ? (true, "PASS  (Huge.cs whole after a failed entry, the next not_read)") : (false, $"FAIL  ({Show(blocks.Length > 3 ? [blocks[0], blocks[1], blocks[2], ..blocks[4..]] : blocks)})");
			}),
			
			// The same rule for bodies: the class Huge is over the limit and comes whole, after a
			// name that is declared nowhere, and the method after it is marked.
			new("read several: the first member body found comes whole even when it alone passes the limit", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Nowhere|Huge|Alpha.One" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 5
					&& Number(head, "found") == 1 && Number(head, "failed") == 1 && Number(head, "not_read") == 1
					&& Text(Json(blocks, 2), "symbol_name").EndsWith("Huge") && blocks[3].Contains("// line 2100")
					&& Text(Json(blocks, 4), "name") == "Alpha.One" && Text(Json(blocks, 4), "not_read").Length > 0;
				
				return ok ? (true, "PASS  (Huge whole after an unknown name, the next not_read)") : (false, $"FAIL  ({Show(blocks.Length > 3 ? [blocks[0], blocks[1], blocks[2], ..blocks[4..]] : blocks)})");
			}),
			
			// An entry's lines written as a number, or as something that is no range at all (true):
			// a value the binding refuses fails the whole call, and with it the other ranges, so a
			// number is read as that line and anything else is that entry's own error. And one place may give
			// its lines the way an entry does, since an agent that has seen the one form writes it
			// in the other; left unread, that argument returned the whole file.
			new("read several: lines as a number in an entry, and lines for one place by filePath", async () =>
			{
				var entry = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, ranges = new object[] { new { filePath = "Alpha.cs", lines = 5 }, new { filePath = "Beta.cs", lines = "3" } } });
				var one   = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, filePath = "Beta.cs", lines = "5-7" });
				var digit = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, filePath = "Beta.cs", lines = 3 });
				var wrong = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, ranges = new object[] { new { filePath = "Alpha.cs", lines = true }, new { filePath = "Beta.cs", lines = "3" } } });
				var both  = Json(await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, filePath = "Beta.cs", lines = "5-7", startLine = 2 }), 0);
				
				var ok = entry.Length == 5 && Number(Json(entry, 0), "read") == 2 && entry[2] == "\tpublic int One() => 1;\n" && entry[4] == "public class Beta\n"
					&& one.Length == 2 && Number(Json(one, 0), "start_line") == 5 && Number(Json(one, 0), "end_line") == 7 && !Text(Json(one, 0), "_caution").Contains("lines")
					&& digit.Length == 2 && digit[1] == "public class Beta\n"
					&& Number(Json(wrong, 0), "read") == 1 && Number(Json(wrong, 0), "failed") == 1 && Text(Json(wrong, 1)?["failed"], "error").Contains("no line range")
					&& Text(both, "error").Contains("together with startLine");
				
				return ok ? (true, "PASS  (a number is one line; lines works for one place; both ways at once is refused)") : (false, $"FAIL  (entry: {Show(entry)}; one: {Show(one)}; digit: {Show(digit)}; wrong: {Show(wrong)}; both: {both?.ToJsonString()})");
			}),
			
			// What the call refuses whole, each with the reason: a place given both ways, more ranges
			// than one call reads, and no place at all (filePath is no longer required by the schema,
			// so the tool has to say it).
			new("read several: ranges beside filePath, 21 ranges, and no place at all are refused with the reason", async () =>
			{
				var both = Json(await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, filePath = "Alpha.cs", ranges = new object[] { new { filePath = "Beta.cs" } } }), 0);
				var many = Json(await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, ranges = Enumerable.Range(0, 21).Select(_ => new { filePath = "Alpha.cs", lines = "1" }) }), 0);
				var none = Json(await Blocks("roslyn_read_file", new { projectPath = fx.Csproj }), 0);
				
				var ok = Text(both, "error").Contains("together with filePath")
					&& Text(many, "error").Contains("the most is 20")
					&& Text(none, "error").Contains("filePath is required");
				
				return ok ? (true, "PASS  (three refusals)") : (false, $"FAIL  (both: {both?.ToJsonString()}; many: {many?.ToJsonString()}; none: {none?.ToJsonString()})");
			}),
			
			// When no range can be read the answer keeps its shape: the counting line, then each
			// range's error. An agent reads one shape, whatever came of the call.
			new("read several: an answer with no range read still lists each range's error", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, ranges = new object[] { new { filePath = "Missing.cs" }, new { filePath = "" } } });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 3 && Number(head, "read") == 0 && Number(head, "failed") == 2
					&& Number(Json(blocks, 1), "range") == 1 && Number(Json(blocks, 2), "range") == 2 && Text(Json(blocks, 2)?["failed"], "error").Contains("filePath is required");
				
				return ok ? (true, "PASS  (0 read, 2 errors listed)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// The call as it was before: one place by filePath answers with one header and its text,
			// and nothing of the counting line. Every existing caller makes this call.
			new("read several: one place by filePath answers as it always did", async () =>
			{
				var blocks = await Blocks("roslyn_read_file", new { projectPath = fx.Csproj, filePath = "Alpha.cs", startLine = 5, endLine = 5 });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 2 && head?["ranges"] is null && Text(head, "file") == "Alpha.cs" && Number(head, "start_line") == 5 && blocks[1] == "\tpublic int One() => 1;\n";
				
				return ok ? (true, "PASS  (one header, one text)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// Three names, one of which is declared nowhere. The two that are found come with the
			// header and the source a call for each alone has, in the order asked; the third has
			// its name and the error, and does not fail the call.
			new("read several: member bodies of a list of names, one unknown", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Alpha.One|Beta.Caller|Nowhere" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 6
					&& Number(head, "symbols") == 3 && Number(head, "found") == 2 && Number(head, "failed") == 1
					&& Text(Json(blocks, 1), "symbol_name").EndsWith("Alpha.One") && Text(Json(blocks, 1), "file") == "Alpha.cs" && Number(Json(blocks, 1), "start_line") == 5
					&& blocks[2] == "\tpublic int One() => 1;\n"
					&& Text(Json(blocks, 3), "symbol_name").EndsWith("Beta.Caller") && blocks[4].Contains("alpha.One() + alpha.Two()")
					&& Text(Json(blocks, 5), "name") == "Nowhere" && Text(Json(blocks, 5)?["failed"], "error").Length > 0;
				
				return ok ? (true, "PASS  (2 bodies, 1 error)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// A name that names its type, in a call that also gives that type as containingType
			// (#687): agents write a list with one member bare and one qualified. The qualified one
			// was looked for as a member called 'Alpha.One' inside Alpha and answered "not found",
			// with the member itself among its near matches. Both must be found, and a qualifier that
			// names another type than the one given must still fail: Beta has no One.
			new("read several: a name qualified with the containing type the call also gives is found", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Two|Alpha.One", containingType = "Alpha" });
				var other  = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Beta.One", containingType = "Alpha" });
				var head   = Json(blocks, 0);
				
				var ok = Number(head, "symbols") == 2 && Number(head, "found") == 2
					&& Text(Json(blocks, 1), "symbol_name").EndsWith("Alpha.Two")
					&& Text(Json(blocks, 3), "symbol_name").EndsWith("Alpha.One") && blocks[4] == "\tpublic int One() => 1;\n"
					&& Text(Json(other, 0), "error").Length > 0;
				
				return ok ? (true, "PASS  (both found; another type's qualifier still fails)") : (false, $"FAIL  ({Show(blocks)} / {Show(other)})");
			}),
			
			// The same rule in the tools whose own lookup is another one (#687 review): the search
			// for uses, which asks the type for its members of the name, and the overloads, which
			// did the same with the name as given and answered that there were none. A type said
			// with its arguments on one side and without on the other is still one type.
			new("read several: the qualified name is read alike by the reference search and the overloads", async () =>
			{
				var found     = await Blocks("roslyn_find_references", new { projectPath = fx.Csproj, symbolName = "Alpha.One", containingType = "Alpha" });
				var counted   = await Blocks("roslyn_find_overloads", new { projectPath = fx.Csproj, methodName = "Alpha.One", containingType = "Alpha" });
				var generic   = await Blocks("roslyn_find_overloads", new { projectPath = fx.Csproj, methodName = "Alpha<T>.One", containingType = "Alpha" });
				var reference = Json(found, 0);
				var overloads = Json(counted, 0);
				
				var ok = reference?["error"] is null && reference?["declarations"] is System.Text.Json.Nodes.JsonArray { Count: > 0 }
					&& overloads?["error"] is null && Number(overloads, "total_overloads") == 1
					&& Number(Json(generic, 0), "total_overloads") == 1;
				
				return ok ? (true, "PASS  (declaration found; one overload, also with type arguments on one side)") : (false, $"FAIL  ({Show(found)} / {Show(counted)} / {Show(generic)})");
			}),
			
			// A partial class in a list keeps the shape it has alone: a header with the number of
			// parts, then a header and the source of each part. The name after it must still come
			// with its own header, so the parts of one name are not taken for the next name.
			new("read several: a partial type in a list of names comes as its parts, and the next name after them", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Split, Alpha.Two" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 8
					&& Number(head, "found") == 2
					&& Number(Json(blocks, 1), "parts") == 2
					&& Number(Json(blocks, 2), "part") == 1 && blocks[3].Contains("partial class Split")
					&& Number(Json(blocks, 4), "part") == 2 && blocks[5].Contains("partial class Split")
					&& Text(Json(blocks, 6), "symbol_name").EndsWith("Alpha.Two") && blocks[7].Contains("return One() + 1;");
				
				return ok ? (true, "PASS  (2 parts, then the next name)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// The limit, for bodies: the class Big is under 2,000 lines and is returned, the class
			// Wide after it would pass the limit and is marked, the method after that fits.
			new("read several: a member body past 2,000 lines is marked not_read", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Big|Wide|Alpha.One" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 6
					&& Number(head, "found") == 2 && Number(head, "not_read") == 1 && Text(head, "hint").Contains("not read")
					&& Text(Json(blocks, 3), "name") == "Wide" && Text(Json(blocks, 3), "not_read").Contains("2,000")
					&& blocks[5] == "\tpublic int One() => 1;\n";
				
				return ok ? (true, "PASS  (Big, then Wide not_read, then Alpha.One)") : (false, $"FAIL  ({Show(blocks.Length > 2 ? [blocks[0], blocks[1], ..blocks[3..]] : blocks)})");
			}),
			
			// One name answers as before: its header and its source, no counting line.
			new("read several: one name answers as it always did", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Alpha.One" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 2 && head?["symbols"] is null && Text(head, "symbol_kind") == "method" && blocks[1] == "\tpublic int One() => 1;\n";
				
				return ok ? (true, "PASS  (one header, one source)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// ── #672: a local function by name ─────────────────────────────────────────────────────
			// A local function is no member, so the symbol lookup does not know it and the answer was
			// "not found". Inner is asked the three ways an agent writes it: with its type and method,
			// with its type alone, and by its name. Each must answer the one line it is, say that it
			// is a local function, and name the member it is in.
			new("member body: a local function is found by Type.Method.Local, Method.Local, Type.Local, its name alone and with containingType", async () =>
			{
				foreach(var asked in (string[]) ["Locals.Outer.Inner", "Outer.Inner", "Locals.Inner", "Inner", "Locals:Inner"]) {
					
					// The last is the name with containingType, which narrows as a type before the name does.
					var blocks = asked.Split(':') is [var type, var local]
						? await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = local, containingType = type })
						: await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = asked });
					var head   = Json(blocks, 0);
					
					if(blocks.Length != 2 || Text(head, "symbol_kind") != "local function" || Text(head, "within") != "Locals.Outer"
						|| Text(head, "file") != "Locals.cs" || Number(head, "start_line") != 9 || blocks[1] != "\t\tint Inner() => 7;\n")
						
						return (false, $"FAIL  ({asked}: {Show(blocks)})");
				}
				
				return (true, "PASS  (five spellings, one local function)");
			}),
			
			// Twin is a local function of two methods. Nothing says which is meant, so neither is
			// answered: both are listed with the name that picks each, and that name then answers.
			new("member body: local functions of one name are candidates, and a candidate's name picks one", async () =>
			{
				var both  = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Twin" });
				
				string[] names = Json(both, 0)?["candidates"] is JsonArray listed ? [..listed.Select(candidate => Text(candidate, "qualifiedName")).Order()] : [];
				
				var one   = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Locals.Other.Twin" });
				
				var ok = both.Length == 1 && names is ["Locals.Other.Twin", "Locals.Outer.Twin"]
					&& one.Length == 2 && one[1] == "\t\tint Twin() => 2;\n";
				
				return ok ? (true, "PASS  (2 candidates, then the one named)") : (false, $"FAIL  ({Show(both)} ⏎⏎ {Show(one)})");
			}),
			
			// The fallback must never take a member's place: Shadow is a method of Locals and a
			// local function in Outer, and the name with its type is the method. A name that is
			// neither stays "not found", and says that local functions were looked for.
			new("member body: a member wins over a local function of its name, and a name that is neither is not found", async () =>
			{
				var member  = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Locals.Shadow" });
				var missing = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Locals.Outer.Nowhere" });
				
				var ok = member.Length == 2 && Text(Json(member, 0), "symbol_kind") == "method" && member[1] == "\tpublic int Shadow() => 4;\n"
					&& missing.Length == 1 && Text(Json(missing, 0), "error").Contains("not found") && Text(Json(missing, 0), "hint").Contains("No local function");
				
				return ok ? (true, "PASS  (the method, and a plain not found)") : (false, $"FAIL  ({Show(member)} ⏎⏎ {Show(missing)})");
			}),
			
			// ── #672: no source twice ──────────────────────────────────────────────────────────────
			// A method asked together with its type was sent twice. In either order the type's source
			// is sent once and the method has a header that says where its lines are, without source:
			// four blocks, not five. Asked first, the method's source was already in the answer and
			// must be taken back when the type follows.
			new("member body: a member and its type in one list send the member's source once, in either order", async () =>
			{
				var after  = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Locals|Locals.Shadow" });
				var before = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Locals.Shadow|Locals" });
				
				bool Counted(string[] blocks) => blocks.Length == 4 && Number(Json(blocks, 0), "symbols") == 2 && Number(Json(blocks, 0), "found") == 1 && Number(Json(blocks, 0), "shown_in_another") == 1;
				
				var ok = Counted(after) && Counted(before)
					&& Text(Json(after, 1), "symbol_kind") == "namedtype" && after[2].Contains("public int Shadow() => 4;")
					&& Text(Json(after, 3), "symbol_kind") == "method" && Text(Json(after, 3), "shown_in").EndsWith("Locals") && Number(Json(after, 3), "start_line") == 23
					&& Text(Json(before, 1), "symbol_kind") == "method" && Text(Json(before, 1), "shown_in").EndsWith("Locals")
					&& Text(Json(before, 2), "symbol_kind") == "namedtype" && before[3].Contains("public int Shadow() => 4;");
				
				return ok ? (true, "PASS  (4 blocks each way)") : (false, $"FAIL  ({Show(after)} ⏎⏎ {Show(before)})");
			}),
			
			// Three names nested in each other, innermost first: the local function, its method, their
			// type. Each later name takes the earlier one's source back, so only the type's is sent.
			// A header must then name the type, which has the lines, and not the method, whose own
			// source was taken back too: a reader sent to it would find a header again.
			new("member body: nested names send one source, and every header names the name that has it", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = fx.Csproj, symbolName = "Inner|Locals.Outer|Locals" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 5 && Number(head, "found") == 1 && Number(head, "shown_in_another") == 2
					&& Text(Json(blocks, 1), "symbol_kind") == "local function" && Text(Json(blocks, 1), "shown_in").EndsWith("Locals")
					&& Text(Json(blocks, 2), "symbol_kind") == "method" && Text(Json(blocks, 2), "shown_in").EndsWith("Locals")
					&& Text(Json(blocks, 3), "symbol_kind") == "namedtype" && blocks[4].Contains("int Inner() => 7;");
				
				return ok ? (true, "PASS  (two headers, one source)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// Relative is a member of System.UriKind, which every project references, and a local
			// function in the second project of a solution whose first project has none. The lookup
			// settles on a project for the framework's member, and it is whichever sees it first: the
			// search for a local function must cover what the call named, the solution, or the
			// answer depends on the order of the projects and is \"defined in metadata\".
			new("member body: a local function named like a framework member is found in any project of the solution", async () =>
			{
				var blocks = await Blocks("roslyn_get_member_body", new { projectPath = two.PathOf("Two.slnx"), symbolName = "Relative" });
				var head   = Json(blocks, 0);
				
				var ok = blocks.Length == 2 && Text(head, "symbol_kind") == "local function" && Text(head, "within") == "Uses.Go" && blocks[1] == "\t\tint Relative() => 5;\n";
				
				return ok ? (true, "PASS  (found in the second project)") : (false, $"FAIL  ({Show(blocks)})");
			}),
			
			// The callers of two names and an unknown one. One is called on two lines (in Two and in
			// Caller), Two on two (in Caller and in Again): each name has its own count and its own
			// lines, where a text search for 'One|Two' gives lines without saying whose they are.
			new("read several: callers of a list of names, each with its own count, one unknown", async () =>
			{
				var answer  = await ctx.CallToolJsonAsync("roslyn_find_callers", new { projectPath = fx.Csproj, symbolName = "One|Two|Nowhere" });
				var symbols = answer?["symbols"]?.AsArray();
				
				var ok = symbols is { Count: 3 }
					&& Number(answer, "found") == 2 && Number(answer, "failed") == 1
					&& Text(symbols[0], "name") == "One" && Number(symbols[0], "total_callers") == 2 && symbols[0]?["callers"]?.AsArray().Count == 2
					&& Text(symbols[1], "name") == "Two" && Number(symbols[1], "total_callers") == 2 && symbols[1]?["callers"]?.AsArray() is [var only] && Text(only, "file") == "Beta.cs"
					&& Text(symbols[2], "name") == "Nowhere" && Text(symbols[2]?["failed"], "error").Length > 0;
				
				return ok ? (true, "PASS  (One: 2, Two: 2, Nowhere: its error)") : (false, $"FAIL  ({answer?.ToJsonString() ?? "no result"})");
			}),
			
			// Each name of a list is a search of the whole solution, so a list has the bound the
			// reads have.
			new("read several: more than 20 names are refused by the caller search", async () =>
			{
				var answer = await ctx.CallToolJsonAsync("roslyn_find_callers", new { projectPath = fx.Csproj, symbolName = string.Join("|", Enumerable.Range(0, 21).Select(index => $"Name{index}")) });
				
				return Text(answer, "error").Contains("the most is 20")
					? (true, "PASS  (refused with the bound)")
					: (false, $"FAIL  ({answer?.ToJsonString() ?? "no result"})");
			}),
			
			// take counts each name's lines, and a name with more says so: asked alone it pages.
			new("read several: a list of names lists take calling lines per name and says when there are more", async () =>
			{
				var answer  = await ctx.CallToolJsonAsync("roslyn_find_callers", new { projectPath = fx.Csproj, symbolName = "One|Two", take = 1 });
				var symbols = answer?["symbols"]?.AsArray();
				
				var ok = symbols is { Count: 2 }
					&& Number(symbols[0], "total_callers") == 2 && symbols[0]?["has_more"]?.GetValue<bool>() == true
					&& symbols[0]?["callers"]?.AsArray().Sum(file => file?["in"]?.AsArray().Sum(group => group?["matches"]?.AsArray().Count ?? 0) ?? 0) == 1;
				
				return ok ? (true, "PASS  (1 of 2 listed, has_more)") : (false, $"FAIL  ({answer?.ToJsonString() ?? "no result"})");
			}),
		};
		
		return new TestGroup($"Read Several Places ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			two.Dispose();
			
			return Task.CompletedTask;
		});
	}
	
	// A class of that many comment lines: source with a known number of lines and nothing to compile.
	static string Filler(string name, int lines)
	{
		var text = new StringBuilder($"namespace Several;\n\npublic class {name}\n{{\n");
		
		for(var line = 1; line <= lines; line++)
			text.Append("\t// line ").Append(line).Append('\n');
		
		return text.Append("}\n").ToString();
	}
}
