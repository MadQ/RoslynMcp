using System.Text.Json.Nodes;

/// <summary>
///     #475: <c>roslyn_multi_edit</c> makes several edits in one call, and every position in the
///     call refers to the file as it was before the call. Nine of ten edits in the server's logs
///     were part of a run of edits, and the order agents make them in, top-down, is the order in
///     which a line number from the last read goes stale after the first edit.
/// </summary>
/// <remarks>
///     Every test has copies of the fixture of its own and compares whole files: "all or none" and
///     "each edit landed where the read said" are claims about the files, not about the answer.
///     The single edit tools run on the same cores since this change; their own groups
///     (<em>File Editing Tools</em>, <em>Edit Safety</em>) are what holds them to their behaviour.
/// </remarks>
static class MultiEditTests
{
	// Three methods, starting on lines 3, 8 and 13.
	const string Code  = "class A\n{\n\tint One()\n\t{\n\t\treturn 1;\n\t}\n\n\tint Two()\n\t{\n\t\treturn 2;\n\t}\n\n\tint Three()\n\t{\n\t\treturn 3;\n\t}\n}\n";
	const string Other = "class B\n{\n\tint value = 1;\n}\n";
	const string Notes = "alpha\nbeta\ngamma\n";
	
	// A props file no project imports (#245).
	const string Props = "<Project>\n  <PropertyGroup>\n    <Foo>1</Foo>\n  </PropertyGroup>\n</Project>\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("MultiEdit");
		
		string CodeOf(string name)  => Code.Replace("class A", $"class A_{name}");
		string OtherOf(string name) => Other.Replace("class B", $"class B_{name}");
		
		foreach(var name in new[] { "mixed", "order", "overlap", "miss", "syntax", "halves", "dry", "several", "same", "edge", "op", "claim", "delete", "edges", "pairs" })
			fx.Write($"{name}_A.cs", CodeOf(name));
		
		fx.Write("tail.txt", "alpha");
		
		// A second workspace with a file of the same name, for a batch across the two.
		var beside = TestFixtures.NewAdhocDir("MultiEditBeside");
		
		beside.Write("tail.txt", "alpha");
		fx.Write("nested/Deep622.cs", "class Deep622 { } // Deep622\n");
		fx.Write("halves.props", Props);
		fx.Write("lost.props", Props);
		fx.Write("adjacent.cs", "class Adjacent\n{\n\tint One() => 1;\n\tint Two() => 2;\n}\n");
		
		// #630: a library and its one caller, in two files; twice, since one pair is written. And a
		// file that does not compile as it is, with a member beside the error.
		string LibOf(string name)  => $"static class Lib_{name}\n{{\n\tpublic static int Twice(int value) => value * 2;\n}}\n";
		string UserOf(string name) => $"static class User_{name}\n{{\n\tstatic int Use() => Lib_{name}.Twice(2);\n}}\n";
		
		foreach(var name in new[] { "refused", "whole" }) {
			
			fx.Write($"compile_{name}_lib.cs", LibOf(name));
			fx.Write($"compile_{name}_user.cs", UserOf(name));
		}
		
		const string Broken = "static class CompileBroken\n{\n\tstatic int Bad() => NoSuchType630.Value;\n\tstatic int Fine() => 1;\n}\n";
		
		fx.Write("compile_broken.cs", Broken);
		fx.Write("compile.props", Props);
		fx.Write("bin/Loose630.cs", "static class Loose630\n{\n\tstatic int One() => 1;\n}\n");
		fx.Write("compile_limit.cs", "static class CompileLimit\n{\n\tstatic int One() => 1;\n}\n");
		
		// Two workspaces without a project file: one whose source names a namespace it does not
		// hold, as a directory opened without its project does, and one that compiles.
		const string Plain = "static class Plain630\n{\n\tstatic int One() => 1;\n}\n";
		
		var lacking = TestFixtures.NewAdhocDir("MultiEditLacking");
		var sound   = TestFixtures.NewAdhocDir("MultiEditSound");
		
		lacking.Write("Plain.cs", "using Missing630.Package;\n\n" + Plain);
		sound.Write("Plain.cs", Plain);
		
		var real   = fx.Write("real_A.cs", CodeOf("real"));
		var linked = false;
		
		try {
			
			File.CreateSymbolicLink(fx.PathOf("link_A.cs"), real);
			
			linked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		fx.Write("mixed_B.cs", OtherOf("mixed"));
		fx.Write("mixed_notes.txt", Notes);
		fx.Write("miss_B.cs", OtherOf("miss"));
		
		string Read(string file) => File.ReadAllText(fx.PathOf(file));
		
		Task<JsonNode?> Batch(params object[] edits)        => ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits, projectPath = fx.Csproj });
		Task<JsonNode?> DryBatch(params object[] edits)     => ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits, dryRun = true, projectPath = fx.Csproj });
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string? file) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"}{(file is null ? "" : $"; file: '{file}'")})");
		
		// Which edits of an answer are ok, in order.
		static bool[] Ok(JsonNode? answer) => [..(answer?["edits"]?.AsArray() ?? []).Select(edit => edit?["ok"]?.GetValue<bool>() == true)];
		
		var tests = new List<TestCase> {
			
			// The acceptance case: five edits of the three kinds over three files in one call. They
			// are given so that single calls would fail: the insertion before line 13 comes
			// first and would move nothing above it, but the node edit of Two adds no line and
			// the text edit above it follows last. Every file must hold exactly its change, and
			// each has a token that restores it.
			new("multi edit: five edits of mixed kinds over three files are written in one call", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_insert_lines", filePath = "mixed_A.cs", atLine = 13, text = "\t// before Three" },
					new { op = "roslyn_replace_in_code", filePath = "mixed_A.cs", nodeKind = "method", textPattern = "Two", replacement = "int Two()\n\t{\n\t\treturn 20;\n\t}" },
					new { op = "roslyn_replace_in_file", filePath = "mixed_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_replace_in_file", filePath = "mixed_B.cs", pattern = "value = 1", replacement = "value = 2" },
					new { op = "roslyn_insert_lines", filePath = "mixed_notes.txt", insertAfter = "beta", text = "delta" });
				
				var files    = answer?["files"]?.AsArray() ?? [];
				var expected = CodeOf("mixed").Replace("return 1;", "return 10;").Replace("return 2;", "return 20;").Replace("\tint Three()", "\t// before Three\n\tint Three()");
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					// Each edit changed one place, so the answer names none of them (#490).
					&& answer?["edit_count"]?.GetValue<int>() == 5
					&& answer?["edits"] is null
					&& files.Count == 3
					&& files.All(file => file?["backup_token"]?.GetValue<string>() is { Length: > 0 })
					&& Read("mixed_A.cs") == expected
					&& Read("mixed_B.cs") == OtherOf("mixed").Replace("value = 1", "value = 2")
					&& Read("mixed_notes.txt") == "alpha\nbeta\ndelta\ngamma\n", answer, Read("mixed_A.cs"));
			}),
			
			// Three insertions by line number, top-down: with single calls the second lands a line
			// early and the third two. In a batch every number is one of the file as it was read,
			// and the answer says where the lines are now.
			new("multi edit: line numbers of one read hold for every edit, in the order that goes stale", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_insert_lines", filePath = "order_A.cs", atLine = 3,  text = "\t// one" },
					new { op = "roslyn_insert_lines", filePath = "order_A.cs", atLine = 8,  text = "\t// two" },
					new { op = "roslyn_insert_lines", filePath = "order_A.cs", atLine = 13, text = "\t// three" });
				
				var expected = CodeOf("order").Replace("\tint One()", "\t// one\n\tint One()").Replace("\tint Two()", "\t// two\n\tint Two()").Replace("\tint Three()", "\t// three\n\tint Three()");
				var ranges   = answer?["files"]?[0]?["changed_line_ranges"]?.AsArray() ?? [];
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("order_A.cs") == expected
					&& ranges.Select(range => range?["start"]?.GetValue<int>()).SequenceEqual(new int?[] { 3, 9, 15 }), answer, Read("order_A.cs"));
			}),
			
			// Two edits that change the same text have no right order: each was written against
			// the text as it was. Both are named, and the file is as it was.
			new("multi edit: two edits that change the same text are an error, and nothing is written", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_code", filePath = "overlap_A.cs", nodeKind = "method", textPattern = "Two", replacement = "int Two() => 2;" },
					new { op = "roslyn_replace_in_file", filePath = "overlap_A.cs", pattern = "return 2;", replacement = "return 22;" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& Ok(answer) is [false, false]
					// Every edit of the batch: the message names both and has no word of others (#643).
					&& (answer?["message"]?.GetValue<string>() ?? "").StartsWith("Nothing was written: edits 1, 2 of 2 cannot be made. edits[] has those edits only.", StringComparison.Ordinal)
					&& (answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "").Contains("same text as edit 2")
					&& Read("overlap_A.cs") == CodeOf("overlap"), answer, Read("overlap_A.cs"));
			}),
			
			// One edit of three matches nothing. Nothing is written, in either file, and the answer
			// is read at once (#643): the message stands before every list and names the edit by its
			// number, and edits[] has that edit alone, with the answer its own tool gives. Listed
			// behind two entries that said ok: true, the refusal was read past as a batch that was
			// written. The order of the properties is read off the parsed answer, which keeps the order it was sent in.
			new("multi edit: one edit that cannot be made stops the batch and is named", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "miss_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_replace_in_code", filePath = "miss_A.cs", nodeKind = "method", textPattern = "Four", replacement = "int Four() => 4;" },
					new { op = "roslyn_replace_in_file", filePath = "miss_B.cs", pattern = "value = 1", replacement = "value = 2" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& Ok(answer) is [false]
					&& answer?["edits"]?[0]?["edit"]?.GetValue<int>() == 2
					&& answer?["edits"]?[0]?["error"]?["candidates"]?.AsArray() is { Count: 3 }
					&& (answer?["message"]?.GetValue<string>() ?? "").StartsWith("Nothing was written: edit 2 of 3 cannot be made; the other 2 are fine as given.", StringComparison.Ordinal)
					&& answer!.AsObject().Select(property => property.Key).Take(2).SequenceEqual(["applied", "message"])
					&& Read("miss_A.cs") == CodeOf("miss")
					&& Read("miss_B.cs") == OtherOf("miss"), answer, Read("miss_A.cs"));
			}),
			
			// A batch that leaves a C# file with a syntax error it did not have is refused, with
			// the parser's message under the file. No edit is listed (#643): each of them can be
			// made, and two entries saying ok: true are what a written batch looks like.
			new("multi edit: a batch that unbalances a brace is refused, quoting the parser", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "syntax_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_replace_in_file", filePath = "syntax_A.cs", pattern = "\t\treturn 2;\n\t}", replacement = "\t\treturn 2;" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& (answer?["files"]?[0]?["error"]?.GetValue<string>() ?? "").Contains("syntax error")
					&& answer?["edits"] is null
					&& Read("syntax_A.cs") == CodeOf("syntax"), answer, Read("syntax_A.cs"));
			}),
			
			// The check is on the file as the whole batch leaves it: one edit opens a block and
			// another closes it. Each alone is refused by roslyn_replace_in_file; together they
			// are one sound change.
			new("multi edit: two edits that are each half of a change pass together", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "halves_A.cs", pattern = "int One()\n\t{", replacement = "int One()\n\t{\n\t\tif(true) {" },
					new { op = "roslyn_replace_in_file", filePath = "halves_A.cs", pattern = "\t\treturn 1;\n\t}", replacement = "\t\t\treturn 1;\n\t\t}\n\n\t\treturn 0;\n\t}" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("halves_A.cs") == CodeOf("halves").Replace("int One()\n\t{\n\t\treturn 1;\n\t}", "int One()\n\t{\n\t\tif(true) {\n\t\t\treturn 1;\n\t\t}\n\n\t\treturn 0;\n\t}"), answer, Read("halves_A.cs"));
			}),
			
			// The ops written without the tools' prefix are taken, and one is reported under the
			// tool's name, the only one an answer or a description ever shows (#326). Of a batch
			// that can be made, the answer names only the edit that changed another number of
			// places than one (#490): the third, which replaces all three `int `.
			new("multi edit: a dry run resolves and checks everything and writes nothing", async () => {
				
				var answer = await DryBatch(
					new { op = "replace_in_file", filePath = "dry_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_insert_lines", filePath = "dry_A.cs", atLine = 8, text = "\t// two" },
					new { op = "replace_in_file", filePath = "dry_A.cs", pattern = "int ", replacement = "long ", replaceAll = true });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& answer?["edit_count"]?.GetValue<int>() == 3
					&& answer?["edits"]?.AsArray() is { Count: 1 }
					&& answer?["edits"]?[0]?["edit"]?.GetValue<int>() == 3
					&& (answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "").StartsWith("3 replacement")
					&& answer?["files"]?[0]?["backup_token"] is null
					&& answer?["edits"]?[0]?["op"]?.GetValue<string>() == "roslyn_replace_in_file"
					&& (answer?["message"]?.GetValue<string>() ?? "").StartsWith("Dry run")
					&& Read("dry_A.cs") == CodeOf("dry"), answer, Read("dry_A.cs"));
			}),
			
			// An edit of a batch is held to its tool's rules (#476): a literal pattern that matches
			// three times is not made, and its answer lists the places.
			new("multi edit: a literal pattern that matches several times fails its edit, with the places", async () => {
				
				var answer = await Batch(new { op = "roslyn_replace_in_file", filePath = "several_A.cs", pattern = "return", replacement = "yield return" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& Ok(answer) is [false]
					&& answer?["edits"]?[0]?["error"]?["matches"]?.AsArray() is { Count: 3 }
					&& Read("several_A.cs") == CodeOf("several"), answer, Read("several_A.cs"));
			}),
			
			// Two insertions at one place are no overlap, and are written in the order given.
			new("multi edit: two insertions at one line keep the order they were given in", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_insert_lines", filePath = "same_A.cs", atLine = 8, text = "\t// first" },
					new { op = "roslyn_insert_lines", filePath = "same_A.cs", atLine = 8, text = "\t// second" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("same_A.cs") == CodeOf("same").Replace("\tint Two()", "\t// first\n\t// second\n\tint Two()"), answer, Read("same_A.cs"));
			}),
			
			// A comment inserted before a method that the same batch replaces: the insertion is
			// at the edge of the replaced text, not inside it.
			new("multi edit: an insertion before a node the batch replaces is not an overlap", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_insert_lines", filePath = "edge_A.cs", atLine = 8, text = "\t// about Two" },
					new { op = "roslyn_replace_in_code", filePath = "edge_A.cs", nodeKind = "method", textPattern = "Two", replacement = "int Two() => 2;" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("edge_A.cs") == CodeOf("edge").Replace("\tint Two()\n\t{\n\t\treturn 2;\n\t}", "\t// about Two\n\tint Two() => 2;"), answer, Read("edge_A.cs"));
			}),
			
			// A node edit lays claim to its node, not to the characters its text happens to differ
			// in: this replacement differs from the method in one character, far from the name the
			// text edit changes. Judged by the difference, both were written and the file held
			// 'long Two()' with a body nobody had seen beside it.
			new("multi edit: a text edit inside a node the batch replaces is an overlap, wherever it is", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_code", filePath = "claim_A.cs", nodeKind = "method", textPattern = "Two", replacement = "int Two()\n\t{\n\t\treturn 20;\n\t}" },
					new { op = "roslyn_replace_in_file", filePath = "claim_A.cs", pattern = "int Two()", replacement = "long Two()" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false
					&& Ok(answer) is [false, false]
					&& Read("claim_A.cs") == CodeOf("claim"), answer, Read("claim_A.cs"));
			}),
			
			// Deleting a method takes its lines, not the indentation of the next one: a line
			// inserted before that next method in the same batch does not touch the deletion.
			new("multi edit: a deleted node does not reach into the line after it", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_code", filePath = "delete_A.cs", nodeKind = "method", textPattern = "One", replacement = "" },
					new { op = "roslyn_insert_lines", filePath = "delete_A.cs", atLine = 8, text = "\t// two" });
				
				var content = Read("delete_A.cs");
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& !content.Contains("One")
					&& content.Contains("\t// two\n\tint Two()\n"), answer, content);
			}),
			
			// The edge rule itself: an insertion exactly where a replaced span starts goes before
			// it, and one exactly where a span ends goes behind it. Neither is inside.
			new("multi edit: insertions at the very start and the very end of a replaced span are written around it", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "edges_A.cs", pattern = "\tint Two()\n", replacement = "\tlong Two()\n" },
					new { op = "roslyn_insert_lines", filePath = "edges_A.cs", atLine = 8, text = "\t// before" },
					new { op = "roslyn_insert_lines", filePath = "edges_A.cs", atLine = 9, text = "\t// behind" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("edges_A.cs") == CodeOf("edges").Replace("\tint Two()\n", "\t// before\n\tlong Two()\n\t// behind\n"), answer, Read("edges_A.cs"));
			}),
			
			// Two tangles in one file: all four edits are named in one answer, not the first pair
			// now and the second after the next call.
			new("multi edit: every overlap of a file is named, not the first", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "pairs_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_replace_in_code", filePath = "pairs_A.cs", nodeKind = "method", textPattern = "One", replacement = "int One() => 1;" },
					new { op = "roslyn_replace_in_file", filePath = "pairs_A.cs", pattern = "return 3;", replacement = "return 30;" },
					new { op = "roslyn_replace_in_code", filePath = "pairs_A.cs", nodeKind = "method", textPattern = "Three", replacement = "int Three() => 3;" });
				
				return Verdict(Ok(answer) is [false, false, false, false] && Read("pairs_A.cs") == CodeOf("pairs"), answer, Read("pairs_A.cs"));
			}),
			
			// A file whose last line has no line break: two insertions at its end follow each
			// other, and the text ends as it ended. With a break before and behind each, a blank
			// line stood between them.
			new("multi edit: two insertions at the end of a file without a final line break", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_insert_lines", filePath = "tail.txt", insertAfter = "alpha", text = "x" },
					new { op = "roslyn_insert_lines", filePath = "tail.txt", atLine = 99, text = "y" });
				
				// The lines written are 2 and 3; line 1 only got its line break.
				var range = answer?["files"]?[0]?["changed_line_ranges"]?.AsArray() is [var only] ? only : null;
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("tail.txt") == "alpha\nx\ny"
					&& range?["start"]?.GetValue<int>() == 2 && range?["end"]?.GetValue<int>() == 3, answer, Read("tail.txt"));
			}),
			
			// Members on adjacent lines: taking the first out removes 'int One() => 1;\n\t' as the
			// texts differ, which reaches into the indentation of the second, or '\tint One() =>
			// 1;\n', the line. Only as the line does it leave an insertion before the second alone.
			new("multi edit: a node deleted from the line above does not take the next line's indentation", async () => {
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_code", filePath = "adjacent.cs", nodeKind = "method", textPattern = "One", replacement = "" },
					new { op = "roslyn_insert_lines", filePath = "adjacent.cs", atLine = 4, text = "\t// two" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Read("adjacent.cs") == "class Adjacent\n{\n\t// two\n\tint Two() => 2;\n}\n", answer, Read("adjacent.cs"));
			}),
			
			// A file and a link to it are one file of the batch, whichever name an edit uses:
			// planned against one text and written once. As two files each was written whole,
			// and the second write took the first's edit out again.
			new("multi edit: edits through a file's name and through a link to it land in one file", async () => {
				
				if(!linked)
					
					return Skip.SetupUnavailable("this machine does not allow creating symbolic links");
				
				var answer = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "real_A.cs", pattern = "return 1;", replacement = "return 10;" },
					new { op = "roslyn_replace_in_file", filePath = "link_A.cs", pattern = "return 3;", replacement = "return 30;" });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& answer?["files"]?.AsArray() is { Count: 1 }
					&& Read("real_A.cs") == CodeOf("real").Replace("return 1;", "return 10;").Replace("return 3;", "return 30;"), answer, Read("real_A.cs"));
			}),
			
			// A text that opens with a blank line, as a new member after another does: the blank
			// line is a line the batch wrote, and is reported.
			new("multi edit: an inserted text that begins with a blank line reports that line too", async () => {
				
				var answer = await DryBatch(new { op = "roslyn_insert_lines", filePath = "dry_A.cs", atLine = 8, text = "\n\t// two" });
				var range  = answer?["files"]?[0]?["changed_line_ranges"]?.AsArray() is [var only] ? only : null;
				
				return Verdict(range?["start"]?.GetValue<int>() == 8 && range?["end"]?.GetValue<int>() == 9, answer, null);
			}),
			
			// #245: a project's XML is checked as the batch leaves it. An element opened by one
			// edit and closed by another is sound; each alone is refused by the single tool.
			new("multi edit: two edits that open and close an XML element pass together, and a lost closing tag is refused", async () => {
				
				var halves = await Batch(
					new { op = "roslyn_insert_lines", filePath = "halves.props", atLine = 2, text = "  <ItemGroup>" },
					new { op = "roslyn_insert_lines", filePath = "halves.props", atLine = 5, text = "  </ItemGroup>" });
				
				var lost = await Batch(
					new { op = "roslyn_replace_in_file", filePath = "lost.props", pattern = "<Foo>1</Foo>", replacement = "<Foo>2</Foo>" },
					new { op = "roslyn_replace_in_file", filePath = "lost.props", pattern = "  </PropertyGroup>\n", replacement = "" });
				
				return Verdict(halves?["applied"]?.GetValue<bool>() == true
					&& Read("halves.props") == "<Project>\n  <ItemGroup>\n  <PropertyGroup>\n    <Foo>1</Foo>\n  </PropertyGroup>\n  </ItemGroup>\n</Project>\n"
					&& lost?["applied"]?.GetValue<bool>() == false
					&& (lost?["files"]?[0]?["error"]?.GetValue<string>() ?? "").Contains("PropertyGroup")
					&& Read("lost.props") == Props, new JsonArray(halves?.DeepClone(), lost?.DeepClone()), Read("halves.props"));
			}),
			
			new("multi edit: an unknown op fails its edit and names the ones there are", async () => {
				
				// A name no tool has: "write_file" was the unknown op here until it became one (#658).
				var answer = await Batch(new { op = "delete_file", filePath = "op_A.cs", text = "x" });
				
				return Verdict(Ok(answer) is [false]
					&& (answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "").Contains("roslyn_replace_in_code")
					&& Read("op_A.cs") == CodeOf("op"), answer, Read("op_A.cs"));
			}),
			
			// An entry without op is told that op is required (#615). "Unknown op ''" read like a
			// misspelled name, and an agent went looking for the spelling of a field it had left out.
			new("multi edit: an edit without op is told that op is required", async () => {
				
				var answer = await Batch(new { filePath = "op_A.cs", pattern = "x", replacement = "y" });
				var detail = answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "";
				
				return Verdict(Ok(answer) is [false] && detail.Contains("op is required") && !detail.Contains("Unknown op")
					&& detail.Contains("roslyn_insert_lines") && Read("op_A.cs") == CodeOf("op"), answer, Read("op_A.cs"));
			}),
			
			// A batch's files[].file is the path from the workspace root, as every answer names a
			// file, and not the edit's own argument (#622): an edit that names a file by the end of
			// its path was answered with that end, which does not say which file was written. The
			// file sits in a folder so that the two differ; a dry run, since only the name is asked.
			// The edit changes two places, which is what makes the answer name it under edits[] as
			// well: one answer must not name one file two ways.
			new("multi edit: a file named by the end of its path is answered with its path from the root", async () => {
				
				var answer = await DryBatch(new { op = "roslyn_replace_in_file", filePath = "Deep622.cs", pattern = "Deep622", replacement = "Deeper622", replaceAll = true });
				var file   = answer?["files"]?[0]?["file"]?.GetValue<string>();
				var named  = answer?["edits"]?[0]?["file"]?.GetValue<string>();
				
				return Verdict(answer?["error"] is null && file?.Replace('\\', '/') == "nested/Deep622.cs" && named == file, answer, $"{file} / {named}");
			}),
			
			// An edit may name a workspace of its own (#605), and two workspaces can each have a
			// 'tail.txt'. Named from their roots, both files were 'tail.txt' in one answer, which
			// names no root: nothing said which backup token, or which failed write, was whose.
			// So the file of an edit with its own projectPath is named in full, and the one that
			// has the call's stays relative. A dry run: only the names are asked.
			new("multi edit: files of the same name in two workspaces are told apart", async () => {
				
				var answer = await DryBatch(
					new { op = "roslyn_replace_in_file", filePath = "tail.txt", pattern = "alpha", replacement = "beta" },
					new { op = "roslyn_replace_in_file", filePath = "tail.txt", pattern = "alpha", replacement = "gamma", projectPath = beside.ProjectPath });
				
				var files = answer?["files"]?.AsArray().Select(file => file?["file"]?.GetValue<string>() ?? "").ToArray() ?? [];
				
				return Verdict(answer?["error"] is null && files is ["tail.txt", var other]
					&& Path.IsPathRooted(other) && Path.GetFullPath(other) == Path.GetFullPath(beside.PathOf("tail.txt")), answer, string.Join(" | ", files));
			}),
			
			// A path that names no file says where it was looked for (#617). An agent that took paths
			// to be relative to another folder was told "not found" and nothing of the rule, by the
			// batch and by each tool it stands for.
			new("multi edit: a file that is not found names the directory a relative path is taken from", async () => {
				
				var root   = Path.GetFileName(Path.GetDirectoryName(fx.Csproj)!);
				var answer = await Batch(new { op = "roslyn_replace_in_file", filePath = "nowhere/Missing617.cs", pattern = "x", replacement = "y" });
				var detail = answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "";
				var single = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = "nowhere/Missing617.cs", text = "x", atLine = 1, projectPath = fx.Csproj });
				var hint   = single?["hint"]?.GetValue<string>() ?? "";
				
				return Verdict(Ok(answer) is [false] && detail.Contains("taken from the workspace root") && detail.Contains(root)
					&& hint.Contains("taken from the workspace root") && hint.Contains(root), answer, hint);
			}),
			
			// The same from the tools that build the answer another way: a write without createNew, a
			// read of a C# file, which is looked for in the compilation, and an edit whose path names
			// no file while one file has its name. A rooted path was looked for where it says, so it
			// gets no such hint.
			new("multi edit: the tools that answer 'not found' their own way name the root too, and a rooted path gets no hint", async () => {
				
				var root = Path.GetFileName(Path.GetDirectoryName(fx.Csproj)!);
				
				string Hint(JsonNode? answer) => answer?["hint"]?.GetValue<string>() ?? "";
				bool   Names(JsonNode? answer) => Hint(answer).Contains("taken from the workspace root") && Hint(answer).Contains(root);
				
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = "nowhere/Missing617.cs", content = "x", projectPath = fx.Csproj });
				var read    = await ctx.CallToolJsonAsync("roslyn_read_file", new { filePath = "nowhere/Missing617.cs", projectPath = fx.Csproj });
				var named   = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = "nowhere/op_A.cs", pattern = "x", replacement = "y", projectPath = fx.Csproj });
				var rooted  = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = Path.Combine(Path.GetDirectoryName(fx.Csproj)!, "nowhere", "Missing617.cs"), text = "x", atLine = 1, projectPath = fx.Csproj });
				
				return Verdict(Names(written) && Names(read) && Names(named) && Hint(named).Contains("The only file named")
					&& (rooted?["error"]?.GetValue<string>() ?? "").StartsWith("File not found", StringComparison.Ordinal) && !Hint(rooted).Contains("taken from"), written, $"{read?.ToJsonString()} / {named?.ToJsonString()} / {rooted?.ToJsonString()}");
			}),
			
			// A null in the list is no entry that left its op out: it is told to be empty, so that
			// nobody adds an op to something that has no fields at all.
			new("multi edit: a null entry is told that it is empty", async () => {
				
				var answer = await Batch(new object[] { null! });
				var detail = answer?["edits"]?[0]?["detail"]?.GetValue<string>() ?? "";
				
				return Verdict(Ok(answer) is [false] && detail.Contains("is null") && !detail.Contains("op is required"), answer, detail);
			}),
		};
		
		// #630. The syntax check stops at the file: a signature changed in one file while its caller
		// in another is not was written without a word. With checkCompiles the batch is compiled in
		// a copy of the solution first. The error is in a file the batch does not name, which is
		// the case the check exists for, and both files must be as they were.
		object Signature(string name) => new { op = "roslyn_replace_in_file", filePath = $"compile_{name}_lib.cs", pattern = "Twice(int value) => value * 2", replacement = "Twice(int value, int times) => value * times" };
		
		Task<JsonNode?> Checked(bool dryRun, params object[] edits) => ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits, dryRun, checkCompiles = true, projectPath = fx.Csproj });
		
		static bool NamesCaller(JsonNode? answer, string file) => answer?["added_error_count"]?.GetValue<int>() == 1
			&& answer?["added_errors"]?.AsArray() is [var group]
			&& (group?["file"]?.GetValue<string>() ?? "").EndsWith(file, StringComparison.Ordinal)
			&& group?["in"]?[0]?["findings"]?[0]?["code"]?.GetValue<string>() == "CS7036"
			&& group?["in"]?[0]?["findings"]?[0]?["places"]?[0]?["line"]?.GetValue<int>() == 3;
		
		tests.Add(new("multi edit: checkCompiles refuses a batch that breaks a caller in a file it does not name, and writes nothing", async () => {
			
			var answer = await Checked(false, Signature("refused"));
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == false
				&& NamesCaller(answer, "compile_refused_user.cs")
				&& (answer?["message"]?.GetValue<string>() ?? "").StartsWith("Nothing was written", StringComparison.Ordinal)
				&& Read("compile_refused_lib.cs") == LibOf("refused")
				&& Read("compile_refused_user.cs") == UserOf("refused"), answer, Read("compile_refused_lib.cs"));
		}));
		
		// The dry run is the question "would this compile": the write's verdict, the same list.
		tests.Add(new("multi edit: a dry run with checkCompiles lists the errors the batch would add", async () => {
			
			var answer = await Checked(true, Signature("refused"));
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == false && NamesCaller(answer, "compile_refused_user.cs")
				&& Read("compile_refused_lib.cs") == LibOf("refused"), answer, null);
		}));
		
		// The same change with its other half in the batch compiles, is written, and says what was
		// checked. Without that line a caller could not tell a check that passed from one that
		// never ran.
		tests.Add(new("multi edit: checkCompiles writes a batch that changes the signature and its caller together", async () => {
			
			var answer = await Checked(false, Signature("whole"),
				new { op = "roslyn_replace_in_file", filePath = "compile_whole_user.cs", pattern = "Twice(2)", replacement = "Twice(2, 3)" });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == true
				&& (answer?["compile_check"]?.GetValue<string>() ?? "").Contains("no new compile errors in 1 project(s)")
				&& answer?["added_errors"] is null
				&& Read("compile_whole_lib.cs").Contains("int times")
				&& Read("compile_whole_user.cs").Contains("Twice(2, 3)"), answer, Read("compile_whole_user.cs"));
		}));
		
		// The project has an error from the start (compile_broken.cs), and the edit is in that very
		// file: errors are compared with the ones the code had, so a file that does not compile
		// stays editable. A check that counted every error would refuse every batch of this group.
		tests.Add(new("multi edit: checkCompiles does not count the errors the code already had", async () => {
			
			var answer = await Checked(false, new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "Fine() => 1", replacement = "Fine() => 2" });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == true && Read("compile_broken.cs") == Broken.Replace("=> 1", "=> 2"), answer, Read("compile_broken.cs"));
		}));
		
		// A second error of the kind the file already has is one added: compared by code, message
		// and file alone, it would pass as the one that was there.
		tests.Add(new("multi edit: checkCompiles counts a second error of a kind the file already has", async () => {
			
			var before = Read("compile_broken.cs");
			var answer = await Checked(false, new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "Fine() => 2", replacement = "Fine() => NoSuchType630.Value" });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == false && answer?["added_error_count"]?.GetValue<int>() == 1 && Read("compile_broken.cs") == before, answer, before);
		}));
		
		// The error the file has names a type, and the batch renames that type: the same error
		// with another message. Compared by message alone it had no match and the batch, which
		// adds nothing, was refused; what is left over is compared again by code and file.
		tests.Add(new("multi edit: checkCompiles takes an old error that reads differently for the old error", async () => {
			
			var answer = await Checked(false, new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "NoSuchType630", replacement = "NoSuchType631" });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == true && answer?["added_errors"] is null && Read("compile_broken.cs").Contains("NoSuchType631"), answer, Read("compile_broken.cs"));
		}));
		
		// The other side of that second comparison: the batch repairs the error in Bad and adds
		// one of the same code in Fine. By code and file alone the repaired error paid for the
		// new one, and the batch was written as adding nothing; the declaration tells them apart.
		tests.Add(new("multi edit: checkCompiles does not let a repaired error pay for a new one in another member", async () => {
			
			var before = Read("compile_broken.cs");
			var answer = await Checked(false,
				new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "NoSuchType631.Value", replacement = "0" },
				new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "Fine() => 2", replacement = "Fine() => NoSuchType632.Value" });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == false && answer?["added_error_count"]?.GetValue<int>() == 1 && Read("compile_broken.cs") == before, answer, before);
		}));
		
		// A check that ran out of time has no verdict, and the batch was written all the same, with
		// a caution: whoever asked for the check got a write nobody had compiled. No time at all
		// is the one limit that falls on every machine, so the check ends before its first
		// project. The second call, with the default limit, shows that only the limit refused it.
		tests.Add(new("multi edit: checkCompiles writes nothing when its time limit left a project uncompiled", async () => {
			
			object edit = new { op = "roslyn_replace_in_file", filePath = "compile_limit.cs", pattern = "=> 1", replacement = "=> 2" };
			
			var before  = Read("compile_limit.cs");
			var stopped = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits = new[] { edit }, checkCompiles = true, maxSeconds = 0, projectPath = fx.Csproj });
			var message = stopped?["message"]?.GetValue<string>() ?? "";
			var kept    = Read("compile_limit.cs") == before;
			var whole   = await Checked(false, edit);
			
			return Verdict(stopped?["applied"]?.GetValue<bool>() == false
				&& message.StartsWith("Nothing was written: the compile check stopped at its limit of 0 s with 1 of 1 project(s) not compiled", StringComparison.Ordinal)
				&& (stopped?["hint"]?.GetValue<string>() ?? "").Contains("maxSeconds")
				&& stopped?["compile_check"] is null
				&& kept
				&& whole?["applied"]?.GetValue<bool>() == true
				&& Read("compile_limit.cs").Contains("=> 2"), stopped, whole?.ToJsonString());
		}));
		
		// A directory loaded without a project file has no packages, and its source says so: the
		// using directive is an error from the start. New code that names something unknown there
		// is as likely a use of the same missing reference as a mistake, so it is not counted,
		// and said; the answer must not claim that the batch compiles. An error of another kind
		// (a call with an argument too many) is the code's in any workspace and still refuses.
		tests.Add(new("multi edit: checkCompiles sets unknown names aside in a source-only workspace that already has some", async () => {
			
			Task<JsonNode?> In(string replacement) => ctx.CallToolJsonAsync("roslyn_multi_edit", new {
				edits = new[] { new { op = "roslyn_replace_in_file", filePath = "Plain.cs", pattern = "=> 1", replacement } }, checkCompiles = true, projectPath = lacking.Dir });
			
			var refused = await In("=> One(2)");
			var written = await In("=> Unknown630.Value");
			var caution = written?["_caution"]?.GetValue<string>() ?? "";
			
			return Verdict(refused?["applied"]?.GetValue<bool>() == false && refused?["added_error_count"]?.GetValue<int>() == 1
				&& written?["applied"]?.GetValue<bool>() == true
				&& caution.Contains("1 error(s) the batch would add") && caution.Contains("source files alone")
				&& written?["compile_check"] is null, written, refused?.ToJsonString());
		}));
		
		// The other side: where the workspace had no such error, an unknown name is the batch's.
		// Setting it aside for every source-only workspace would switch the check off there.
		tests.Add(new("multi edit: checkCompiles refuses an unknown name in a source-only workspace that had none", async () => {
			
			var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new {
				edits = new[] { new { op = "roslyn_replace_in_file", filePath = "Plain.cs", pattern = "=> 1", replacement = "=> Unknown630.Value" } }, checkCompiles = true, projectPath = sound.Dir });
			
			// Such a workspace's project has no project file to be named by: at the limit it is
			// named by the directory it was loaded from, which a reader knows, and not by an id.
			var stopped = await ctx.CallToolJsonAsync("roslyn_multi_edit", new {
				edits = new[] { new { op = "roslyn_replace_in_file", filePath = "Plain.cs", pattern = "=> 1", replacement = "=> 2" } }, checkCompiles = true, maxSeconds = 0, projectPath = sound.Dir });
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == false && answer?["added_error_count"]?.GetValue<int>() == 1
				&& (stopped?["message"]?.GetValue<string>() ?? "").Contains("1 of 1 project(s) not compiled (MultiEditSound", StringComparison.Ordinal)
				&& File.ReadAllText(sound.PathOf("Plain.cs")) == Plain, answer, stopped?.ToJsonString());
		}));
		
		// A C# file under bin is compiled by nothing. The batch is written, since the check has
		// nothing against it, but the answer must not read as if the file had been compiled.
		tests.Add(new("multi edit: checkCompiles names a C# file that no project compiles", async () => {
			
			var answer  = await Checked(false, new { op = "roslyn_replace_in_file", filePath = "bin/Loose630.cs", pattern = "=> 1", replacement = "=> NoSuchType630.Value" });
			var caution = answer?["_caution"]?.GetValue<string>() ?? "";
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == true && caution.Contains("Not compiled") && caution.Contains("Loose630.cs")
				&& answer?["compile_check"] is null, answer, caution);
		}));
		
		// What the check cannot judge is said: a project file takes effect with a reload, and "no
		// new errors" beside it would read as covering it. Last, since the write flags a reload.
		tests.Add(new("multi edit: checkCompiles says that a project file in the batch is not covered", async () => {
			
			var answer = await Checked(false,
				new { op = "roslyn_replace_in_file", filePath = "compile.props", pattern = "<Foo>1</Foo>", replacement = "<Foo>2</Foo>" },
				new { op = "roslyn_replace_in_file", filePath = "compile_broken.cs", pattern = "Fine() => 2", replacement = "Fine() => 3" });
			
			var caution = answer?["_caution"]?.GetValue<string>() ?? "";
			
			return Verdict(answer?["applied"]?.GetValue<bool>() == true && caution.Contains("does not cover the change to compile.props")
				&& (answer?["compile_check"]?.GetValue<string>() ?? "").Contains("no new compile errors"), answer, caution);
		}));
		
		return new TestGroup($"Multi Edit ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); beside.Dispose(); lacking.Dispose(); sound.Dispose(); return Task.CompletedTask; });
	}
}
