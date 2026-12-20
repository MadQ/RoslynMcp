using System.Text.Json.Nodes;

/// <summary>
///     Covers edits that separate a doc comment or attribute from the declaration it belongs to
///     (#578). Such an edit compiles and the edit tools said nothing: a member inserted between a
///     method's <c>///</c> lines and the method took them over, and a member deleted with its doc
///     comment left behind handed that comment to the next one.
///     <para>
///         An insertion by <c>roslyn_insert_lines</c>, alone or in a batch, that would separate them
///         is moved above the doc comment and attributes, and the answer says so. Every other
///         separation is said in the answer's caution and made as given: a replacement may have
///         meant it. What must stay quiet: an attribute added between a doc comment and its member,
///         which belongs there, and a rename, which keeps its declaration.
///     </para>
///     <para>
///         Each test edits a file of its own, written before the group's first call, from one
///         template: Alpha with a doc comment and an attribute, Beta and Gamma with a doc comment,
///         and Delta without one. The verdicts read the file back and look at what follows each doc
///         comment, so that an answer cannot pass a test the file does not.
///     </para>
/// </summary>
static class DocAttachmentTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("DocSplits");
		
		string[] names = ["InsertMoved", "InsertAttributed", "AttributeAdded", "Deleted", "Renamed", "Batched", "Wedged", "HandedOther"];
		
		// A member with an attribute and no doc comment, for text that brings the attribute of the
		// member below it (#613).
		fx.Write("Handed.cs", "namespace DocSplits;\n\nclass Handed\n{\n\t[System.Obsolete(\"t\")]\n\tpublic void One() { }\n}\n");
		fx.Write("HandedDiffers.cs", "namespace DocSplits;\n\nclass HandedDiffers\n{\n\t[System.Obsolete(\"t\")]\n\tpublic void One() { }\n}\n");
		fx.Write("HandedTwice.cs", "namespace DocSplits;\n\nclass HandedTwice\n{\n\t[System.Diagnostics.Conditional(\"A\")]\n\t[System.Diagnostics.Conditional(\"A\")]\n\tpublic void One() { }\n}\n");
		
		// The same with a doc comment in place of the attribute, and one with a field in front whose
		// edit changes the length of what stands before the insertion.
		fx.Write("DocSame.cs", "namespace DocSplits;\n\nclass DocSame\n{\n\t/// <summary>Says a b.</summary>\n\tpublic void One() { }\n}\n");
		fx.Write("DocChanged.cs", "namespace DocSplits;\n\nclass DocChanged\n{\n\t/// <summary>Says a b.</summary>\n\tpublic void One() { }\n}\n");
		fx.Write("HandedShifted.cs", "namespace DocSplits;\n\nclass HandedShifted\n{\n\tpublic int First = 1;\n\t\n\t[System.Obsolete(\"t\")]\n\tpublic void One() { }\n}\n");
		fx.Write("HandedWide.cs", "namespace DocSplits;\n\nclass HandedWide\n{\n\t[System.Obsolete(\"t\")]\n\tpublic void One() { }\n}\n");
		
		foreach(var name in names)
			fx.Write($"{name}.cs", Source(name));
		
		// Lines added on top of a doc comment make one comment of the two, which still documents Beta.
		fx.Write("Remarked.cs", Source("Remarked"));
		
		// Two members that open with the same attribute, with no blank line between them: a diff of
		// deleting the first can be placed as the deletion of its head and the second one's
		// attribute, which looks like the first attribute left behind on the second member.
		fx.Write("Twins.cs", "namespace DocSplits;\n\nclass Twins\n{\n\t[System.Obsolete(\"t\")]\n\tpublic void One() { }\n\t[System.Obsolete(\"t\")]\n\tpublic void Two() { }\n}\n");
		
		// An overload that differs from the documented member by a ref modifier only.
		fx.Write("Overloaded.cs", "namespace DocSplits;\n\nclass Overloaded\n{\n\t/// <summary>Documents M.</summary>\n\tpublic void M(int value) { }\n}\n");
		
		// A generic member of the same name and parameters as the documented one.
		fx.Write("Generic.cs", "namespace DocSplits;\n\nclass Generic\n{\n\t/// <summary>Documents M.</summary>\n\tpublic void M(int value) { }\n}\n");
		
		// The template with Windows line endings.
		fx.Write("Crlf.cs", Source("Crlf").ReplaceLineEndings("\r\n"));
		
		// Two members that open with the same attribute, for anchors that one line cannot tell
		// apart (#641): one file per test, since each test reads the lines of the file as written.
		foreach(var name in (string[]) ["AnchorBefore", "AnchorAfter", "AnchorMissing", "AnchorTwice", "AnchorBatch", "AnchorBlank", "AnchorLoose", "AnchorCrlf"])
			fx.Write($"{name}.cs", $"namespace DocSplits;\n\nclass {name}\n{{\n\t[System.Obsolete(\"a\")]\n\tpublic void One() {{ }}\n\t\n\t[System.Obsolete(\"a\")]\n\tpublic void Two() {{ }}\n}}\n");
		
		File.WriteAllText(fx.PathOf("AnchorCrlf.cs"), File.ReadAllText(fx.PathOf("AnchorCrlf.cs")).ReplaceLineEndings("\r\n"));
		
		// A doc comment of three lines, whose second line is the anchor.
		foreach(var name in (string[]) ["DocInside", "DocInsideKept", "DocAtLine", "DocSplitKept"])
			fx.Write($"{name}.cs", $"namespace DocSplits;\n\nclass {name}\n{{\n\t/// <summary>\n\t/// Documents Beta.\n\t/// </summary>\n\tpublic void Beta() {{ }}\n}}\n");
		
		// A class whose last lines are the lines a class appended below it ends in (#645).
		fx.Write("Tally.cs", "using System.Collections;\nusing System.Collections.Generic;\n\nnamespace DocSplits;\n\nclass Tally : IEnumerable<int>\n{\n\treadonly List<int> items = [];\n\n\t/// <inheritdoc/>\n\tpublic IEnumerator<int> GetEnumerator() => items.GetEnumerator();\n\n\t/// <inheritdoc/>\n\tIEnumerator IEnumerable.GetEnumerator() => GetEnumerator();\n}\n");
		
		static string Source(string type) => $$"""
			namespace DocSplits;
			
			class {{type}}
			{
				/// <summary>Documents Alpha.</summary>
				[System.Obsolete("x")]
				public void Alpha() { }
				
				/// <summary>Documents Beta.</summary>
				public void Beta() { }
				
				/// <summary>Documents Gamma.</summary>
				public void Gamma() { }
				
				public void Delta() { }
			}
			""".ReplaceLineEndings("\n").Replace("    ", "\t") + "\n";
		
		string Text(string name) => File.ReadAllText(fx.PathOf($"{name}.cs")).ReplaceLineEndings("\n");
		
		// Whether a doc comment is directly followed by the member it documents.
		bool Attached(string name, string documented, string member, string? attribute = null)
			=> Text(name).Contains($"/// <summary>Documents {documented}.</summary>\n{(attribute is null ? "" : $"\t{attribute}\n")}\tpublic void {member}()");
		
		static string? CautionOf(JsonNode? answer) => answer?["_caution"]?.GetValue<string>();
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string file) => pass
			? (true, "PASS")
			: (false, $"FAIL  (answer: {answer?.ToJsonString() ?? "null"}; file: {file})");
		
		var tests = new List<TestCase> {
			
			// The case the issue is about: a new method anchored on the member's first line, between
			// it and its doc comment. Moved above the comment, and said.
			new("doc comments: an insertion between a doc comment and its member is moved above the comment", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("InsertMoved.cs"), text = "\tpublic void Inserted() { }\n", insertBefore = "public void Beta", projectPath = fx.Csproj });
				var text   = Text("InsertMoved");
				
				return Verdict(CautionOf(answer)?.Contains("moved up") == true
					&& Attached("InsertMoved", "Beta", "Beta")
					&& text.IndexOf("Inserted", StringComparison.Ordinal) < text.IndexOf("Documents Beta", StringComparison.Ordinal), answer, text);
			}),
			
			// Between an attribute and its member: above the doc comment and the attribute, which
			// both stay with Alpha.
			new("doc comments: an insertion between an attribute and its member is moved above both", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("InsertAttributed.cs"), text = "\tpublic void Inserted() { }\n", insertBefore = "public void Alpha", projectPath = fx.Csproj });
				var text   = Text("InsertAttributed");
				
				return Verdict(CautionOf(answer)?.Contains("moved up") == true
					&& Attached("InsertAttributed", "Alpha", "Alpha", "[System.Obsolete(\"x\")]")
					&& text.IndexOf("Inserted", StringComparison.Ordinal) < text.IndexOf("Documents Alpha", StringComparison.Ordinal), answer, text);
			}),
			
			// Text that ends with an attribute of its own, put between an attribute and its member
			// (#613): the attribute that was there is the new member's and the text's last line is
			// One's, so each has one. Moved above One's attribute, as any insertion there was, the
			// new member had none and One had two. Written where it was asked for, and nothing said,
			// since nothing lost what it had. The text writes the same attribute with other spacing:
			// it is the same attribute to the compiler, which is what counts, and as text it is another
			// line, so that no other placing of the insertion gives the same file.
			new("doc comments: an insertion that ends with the attribute for the member below is left where it was asked for", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("Handed.cs"), text = "\tpublic void Zero() { }\n\t\n\t[System.Obsolete( \"t\" )]\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("Handed");
				
				return Verdict(answer?["error"] is null && CautionOf(answer) is null
					&& text.Contains("{\n\t[System.Obsolete(\"t\")]\n\tpublic void Zero() { }\n\t\n\t[System.Obsolete( \"t\" )]\n\tpublic void One() { }"), answer, text);
			}),
			
			// The same with another attribute than the one in the file. Still written where it was
			// asked for, since the text names the member below. But One was obsolete for "t" and is
			// now obsolete for "u", and Zero has what One had: that is a change of One the text does
			// not show, so it is said.
			new("doc comments: an insertion that ends with a different attribute is left in place and the attribute it takes is named", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("HandedDiffers.cs"), text = "\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\"u\")]\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("HandedDiffers");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("an attribute of 'One'") && caution.Contains("'Zero'")
					&& text.Contains("{\n\t[System.Obsolete(\"t\")]\n\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\"u\")]\n\tpublic void One() { }"), answer, text);
			}),
			
			// A member with the same attribute twice, and text that writes it back once: Zero takes
			// both and One is left with one. One written attribute makes one taken attribute good,
			// not both, so the one that is lost is named.
			new("doc comments: an insertion that writes back one of two equal attributes it takes is told about the other", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("HandedTwice.cs"), text = "\tpublic void Zero() { }\n\t\n\t[System.Diagnostics.Conditional( \"A\" )]\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("HandedTwice");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("an attribute of 'One'")
					&& text.Contains("public void Zero() { }\n\t\n\t[System.Diagnostics.Conditional( \"A\" )]\n\tpublic void One() { }"), answer, text);
			}),
			
			// Text that ends with the doc comment of the member below, as the file has it but at
			// another indentation: the old comment documents the new member, the member below has
			// the same words again, and nothing is moved or said.
			new("doc comments: an insertion that ends with the same doc comment for the member below is left in place, with no caution", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocSame.cs"), text = "\tpublic void Zero() { }\n\t\n\t\t/// <summary>Says a b.</summary>\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("DocSame");
				
				return Verdict(answer?["error"] is null && CautionOf(answer) is null
					&& text.Contains("{\n\t/// <summary>Says a b.</summary>\n\tpublic void Zero() { }\n\t\n\t\t/// <summary>Says a b.</summary>\n\tpublic void One() { }"), answer, text);
			}),
			
			// The same with one space less inside the comment. A space inside a line is what the
			// comment says, so One's documentation changed without the text showing it: left in
			// place, and named.
			new("doc comments: an insertion that ends with a doc comment of other words is left in place and named", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocChanged.cs"), text = "\tpublic void Zero() { }\n\t\n\t/// <summary>Says ab.</summary>\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("DocChanged");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("the doc comment of 'One'")
					&& text.Contains("{\n\t/// <summary>Says a b.</summary>\n\tpublic void Zero() { }\n\t\n\t/// <summary>Says ab.</summary>\n\tpublic void One() { }"), answer, text);
			}),
			
			// In a batch, behind an edit that makes the text before the insertion longer: where the
			// insertion's text lies in the result is its place plus what the earlier edit added. Taken
			// at its place in the original, the attribute it brings is not found in it, and it is moved.
			new("doc comments: in a batch, an insertion behind an edit that changes the length is still read at its place", async () => {
				
				var file   = fx.PathOf("HandedShifted.cs");
				var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { projectPath = fx.Csproj, edits = new object[] {
					new { op = "roslyn_replace_in_file", filePath = file, pattern = "First = 1", replacement = "FirstWithALongerName = 12345" },
					new { op = "roslyn_insert_lines", filePath = file, text = "\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\"u\")]\n", insertBefore = "public void One" },
				} });
				var text   = Text("HandedShifted");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("an attribute of 'One'")
					&& text.Contains("FirstWithALongerName = 12345;\n\t\n\t[System.Obsolete(\"t\")]\n\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\"u\")]\n\tpublic void One() { }"), answer, text);
			}),
			
			// An attribute over several lines with a comment behind it, which the last line of the
			// text does not show to be one: read off that line, the insertion was moved above One's
			// attribute and One had two. The tree says what the text ends with. The attribute is
			// another than the file's on purpose: with the same one nothing is separated, and the
			// question of moving is never asked. So it is left in place, and named.
			new("doc comments: an insertion that ends with an attribute over several lines is not moved", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("HandedWide.cs"), text = "\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\n\t\t\"u\")] // another\n", insertBefore = "public void One", projectPath = fx.Csproj });
				var text   = Text("HandedWide");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("an attribute of 'One'")
					&& text.Contains("{\n\t[System.Obsolete(\"t\")]\n\tpublic void Zero() { }\n\t\n\t[System.Obsolete(\n\t\t\"u\")] // another\n\tpublic void One() { }"), answer, text);
			}),
			
			// The same where the member below also has a doc comment. Still written where it was
			// asked for, with each member under one attribute. The doc comment is another matter: it
			// documented Alpha and now stands above Inserted, and the text gave Alpha none, so that
			// is said.
			new("doc comments: an insertion that ends with another attribute is not moved, and the doc comment it takes is named", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("HandedOther.cs"), text = "\tpublic void Inserted() { }\n\t\n\t[System.Obsolete(\"other\")]\n", insertBefore = "public void Alpha", projectPath = fx.Csproj });
				var text   = Text("HandedOther");
				
				return Verdict(CautionOf(answer) is { } caution && !caution.Contains("moved up") && caution.Contains("doc comment") && caution.Contains("'Inserted'")
					&& text.Contains("\t[System.Obsolete(\"x\")]\n\tpublic void Inserted() { }\n\t\n\t[System.Obsolete(\"other\")]\n\tpublic void Alpha() { }"), answer, text);
			}),
			
			// An attribute added between a doc comment and its member belongs there: nothing is
			// separated, nothing moved, nothing said.
			new("doc comments: an attribute inserted between a doc comment and its member is not moved", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AttributeAdded.cs"), text = "\t[System.Obsolete(\"y\")]", insertBefore = "public void Beta", projectPath = fx.Csproj });
				
				return Verdict(answer?["error"] is null && CautionOf(answer) is null
					&& Attached("AttributeAdded", "Beta", "Beta", "[System.Obsolete(\"y\")]"), answer, Text("AttributeAdded"));
			}),
			
			// A member deleted with its doc comment left behind: the comment now documents Delta,
			// which had none. Said, and made as given: the deletion may have meant to keep it.
			new("doc comments: a member deleted without its doc comment is said to have left it behind", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = fx.PathOf("Deleted.cs"), pattern = @"\tpublic void Gamma\(\) \{ \}\n[ \t]*\n", mode = "regex", replacement = "", projectPath = fx.Csproj });
				
				return Verdict(CautionOf(answer) is { } caution && caution.Contains("'Gamma'") && caution.Contains("left behind") && caution.Contains("'Delta'")
					&& Attached("Deleted", "Gamma", "Delta"), answer, Text("Deleted"));
			}),
			
			// A rename keeps its declaration: the doc comment documents the same member.
			new("doc comments: a rename is no separation", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = fx.PathOf("Renamed.cs"), pattern = "void Beta", replacement = "void Bravo", projectPath = fx.Csproj });
				
				return Verdict(answer?["error"] is null && CautionOf(answer) is null && Attached("Renamed", "Beta", "Bravo"), answer, Text("Renamed"));
			}),
			
			// The same insertion in a batch: moved, and said for its file.
			new("doc comments: an insertion in a batch is moved above the comment too", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new {
					edits = new object[] { new { op = "insert_lines", filePath = fx.PathOf("Batched.cs"), text = "\tpublic void Inserted() { }\n", insertBefore = "public void Beta" } },
					projectPath = fx.Csproj,
				});
				var text = Text("Batched");
				
				return Verdict(CautionOf(answer)?.Contains("moved up") == true
					&& Attached("Batched", "Beta", "Beta")
					&& text.IndexOf("Inserted", StringComparison.Ordinal) < text.IndexOf("Documents Beta", StringComparison.Ordinal), answer, text);
			}),
			
			// A replacement that puts a member between a doc comment and its member is said, and
			// not moved: it may have meant to.
			new("doc comments: a replacement that separates a doc comment is said, not moved", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = fx.PathOf("Wedged.cs"), pattern = "\tpublic void Beta() { }", replacement = "\tpublic void Wedge() { }\n\t\n\tpublic void Beta() { }", projectPath = fx.Csproj });
				
				return Verdict(CautionOf(answer) is { } caution && caution.Contains("'Beta'") && caution.Contains("'Wedge'")
					&& Attached("Wedged", "Beta", "Wedge"), answer, Text("Wedged"));
			}),
		};
		
		tests.AddRange([
			
			new("doc comments: lines added on top of a doc comment separate nothing", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("Remarked.cs"), text = "\t/// <remarks>More.</remarks>", insertBefore = "/// <summary>Documents Beta", projectPath = fx.Csproj });
				
				return Verdict(answer?["error"] is null && CautionOf(answer) is null
					&& Text("Remarked").Contains("/// <remarks>More.</remarks>\n\t/// <summary>Documents Beta.</summary>\n\tpublic void Beta()"), answer, Text("Remarked"));
			}),
			
			new("doc comments: deleting one of two members that open alike leaves nothing behind", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_replace_in_code", new { filePath = fx.PathOf("Twins.cs"), nodeKind = "method", textPattern = "One", replacement = "", projectPath = fx.Csproj });
				var text   = Text("Twins");
				
				return Verdict(answer?["error"] is null && CautionOf(answer)?.Contains("left behind") != true
					&& !text.Contains("One") && text.Contains("[System.Obsolete(\"t\")]\n\tpublic void Two()"), answer, text);
			}),
			
			// M(ref int) is another member than M(int): put between M(int) and its doc comment, it
			// takes the comment over, and is moved.
			new("doc comments: an overload that differs by a ref modifier is another member", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("Overloaded.cs"), text = "\tpublic void M(ref int value) { }\n", insertBefore = "public void M(int", projectPath = fx.Csproj });
				
				return Verdict(CautionOf(answer)?.Contains("moved up") == true
					&& Text("Overloaded").Contains("/// <summary>Documents M.</summary>\n\tpublic void M(int value)"), answer, Text("Overloaded"));
			}),
			
			// Two members of one name and parameters, told apart in the caution by the type
			// parameters: "of 'M(int)' now belongs to 'M(int)'" would say nothing.
			new("doc comments: a caution tells two members of one name and parameters apart", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = fx.PathOf("Generic.cs"), pattern = "\tpublic void M(int value) { }", replacement = "\tpublic void M<T>(int value) { }\n\tpublic void M(int value) { }", projectPath = fx.Csproj });
				
				return Verdict(CautionOf(answer) is { } caution && caution.Contains("'Generic.M(int)'") && caution.Contains("'Generic.M<T>(int)'"), answer, Text("Generic"));
			}),
			
			// The line positions of a moved insertion in a file with Windows line endings, which stay so.
			new("doc comments: an insertion is moved in a file with Windows line endings", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("Crlf.cs"), text = "\tpublic void Inserted() { }\n", insertBefore = "public void Beta", projectPath = fx.Csproj });
				var raw    = File.ReadAllText(fx.PathOf("Crlf.cs"));
				
				return Verdict(CautionOf(answer)?.Contains("moved up") == true
					&& Attached("Crlf", "Beta", "Beta")
					&& raw.Replace("\r\n", "").IndexOf('\n') < 0, answer, raw);
			}),
		]);
		
		tests.AddRange([
			
			// An anchor of two lines (#641): '[System.Obsolete("a")]' is on lines 5 and 8, and only
			// with the signature below it does it name the second. Matched within one line, such an
			// anchor was 'pattern not found' though both lines are there in that order. insertBefore
			// goes before the anchor's first line, so the attribute stays with Two.
			new("anchors: insertBefore with an anchor of two lines inserts before its first line", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorBefore.cs"), text = "\tpublic void Mid() { }\n\t\n", insertBefore = "\t[System.Obsolete(\"a\")]\n\tpublic void Two", projectPath = fx.Csproj });
				var text   = Text("AnchorBefore");
				
				return Verdict(CautionOf(answer) is null && text.Contains("\tpublic void One() { }\n\t\n\tpublic void Mid() { }\n\t\n\t[System.Obsolete(\"a\")]\n\tpublic void Two() { }\n"), answer, text);
			}),
			
			// insertAfter goes after the anchor's last line: behind Two, not behind the attribute the
			// anchor begins with.
			new("anchors: insertAfter with an anchor of two lines inserts after its last line", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorAfter.cs"), text = "\t\n\tpublic void Last() { }", insertAfter = "\t[System.Obsolete(\"a\")]\n\tpublic void Two() { }", projectPath = fx.Csproj });
				var text   = Text("AnchorAfter");
				
				return Verdict(text.EndsWith("\tpublic void Two() { }\n\t\n\tpublic void Last() { }\n}\n", StringComparison.Ordinal), answer, text);
			}),
			
			// An anchor that is not found says where it nearly is: at line 5 its first line matches
			// and its second does not, with the line that is there, which is what to correct. And one line typed with spaces for the file's tab is
			// named as the line that differs in whitespace alone. Neither writes.
			new("anchors: an anchor that is not found says where its lines are, and which line differs in whitespace", async () => {
				
				var before = Text("AnchorMissing");
				var lines  = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorMissing.cs"), text = "\t// x", insertBefore = "\t[System.Obsolete(\"a\")]\n\tpublic void Three", projectPath = fx.Csproj });
				var spaces = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorMissing.cs"), text = "\t// x", insertBefore = "    public void Two", projectPath = fx.Csproj });
				
				static string HintOf(JsonNode? answer) => answer?["hint"]?.GetValue<string>() ?? "";
				
				return Verdict(lines?["error"]?.GetValue<string>().Contains("insertBefore pattern not found") == true
					&& HintOf(lines).Contains("The nearest place is line 5") && HintOf(lines).Contains("its line 2 does not match line 6, which is 'public void One() { }'")
					&& HintOf(spaces).Contains("is on line 9 with other whitespace")
					&& Text("AnchorMissing") == before, lines, $"{spaces?.ToJsonString()}");
			}),
			
			// An anchor on two lines still inserts at the first, as documented, and says that there
			// is a second: taken without a word, the first was a line the agent had not meant.
			new("anchors: an anchor on several lines takes the first and names the others", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorTwice.cs"), text = "\t// note", insertBefore = "[System.Obsolete(\"a\")]", projectPath = fx.Csproj });
				var text   = Text("AnchorTwice");
				
				return Verdict(CautionOf(answer) is { } caution && caution.Contains("also on line 8") && caution.Contains("line 5, was taken")
					&& text.Contains("{\n\t// note\n\t[System.Obsolete(\"a\")]\n\tpublic void One"), answer, text);
			}),
			
			// The same anchor as an edit of a batch, where 'pattern not found' refused every edit.
			new("anchors: a batch takes an anchor of two lines", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_multi_edit", new {
					edits = new object[] { new { op = "roslyn_insert_lines", filePath = fx.PathOf("AnchorBatch.cs"), text = "\tpublic void Mid() { }\n\t\n", insertBefore = "\t[System.Obsolete(\"a\")]\n\tpublic void Two" } },
					projectPath = fx.Csproj });
				var text   = Text("AnchorBatch");
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true && text.Contains("\tpublic void Mid() { }\n\t\n\t[System.Obsolete(\"a\")]\n\tpublic void Two() { }\n"), answer, text);
			}),
			
			// The anchor is the second line of a doc comment, and the text a member: inserted there it
			// stood between '/// <summary>' and the summary's text. It goes above the whole comment.
			new("anchors: a member anchored on a line inside a doc comment goes above the comment", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocInside.cs"), text = "\tpublic void Inserted() { }\n\t\n", insertBefore = "/// Documents Beta.", projectPath = fx.Csproj });
				var text   = Text("DocInside");
				
				return Verdict(CautionOf(answer)?.Contains("inside a doc comment") == true
					&& text.Contains("{\n\tpublic void Inserted() { }\n\t\n\t/// <summary>\n\t/// Documents Beta.\n\t/// </summary>\n\tpublic void Beta"), answer, text);
			}),
			
			// An empty line of an anchor is a blank line of the file and nothing else: matched as a
			// suffix it was every line, and the attribute followed by 'public void One' took the anchor
			// 'attribute, blank line', with the text written between the attribute and its member.
			// The blank line of the fixture is a tab, which counts. A line break at the anchor's very
			// end ends its last line, so two are needed to name a blank line.
			new("anchors: an empty line of an anchor matches a blank line only", async () => {
				
				var before = Text("AnchorBlank");
				var none   = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorBlank.cs"), text = "\t// x", insertAfter = "[System.Obsolete(\"a\")]\n\n", projectPath = fx.Csproj });
				var kept   = Text("AnchorBlank") == before;
				var blank  = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorBlank.cs"), text = "\t// after", insertAfter = "public void One() { }\n\n", projectPath = fx.Csproj });
				var text   = Text("AnchorBlank");
				
				// An anchor that is a line break alone is the first blank line, line 2, below the
				// namespace: cut to one empty line it was contained in every line, and the text went
				// after line 1, above that blank line. And an anchor that runs past
				// the file's end is still told where it nearly is: its first line is the last line.
				var alone  = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorBlank.cs"), text = "\t// blank", insertAfter = "\n", projectPath = fx.Csproj });
				var past   = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorBlank.cs"), text = "\t// x", insertAfter = "public void Two() { }\n}\nclass Next", projectPath = fx.Csproj });
				var last   = Text("AnchorBlank");
				
				if(!last.StartsWith("namespace DocSplits;\n\n\t// blank\nclass AnchorBlank", StringComparison.Ordinal) || past?["hint"]?.GetValue<string>().Contains("would be past the end of the file") != true)
					
					return Verdict(false, alone, $"{past?.ToJsonString()} {last}");
				
				return Verdict(none?["error"]?.GetValue<string>().Contains("pattern not found") == true && kept
					&& text.Contains("\tpublic void One() { }\n\t\n\t// after\n\t[System.Obsolete(\"a\")]\n\tpublic void Two"), none, $"{blank?.ToJsonString()} {text}");
			}),
			
			// An anchor of one line never needed its indentation, and agents leave it out of the
			// second line of two as well: where the lines of an anchor meet, whitespace is not compared.
			new("anchors: an anchor of two lines matches without the indentation of its second line", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorLoose.cs"), text = "\tpublic void Mid() { }\n\t\n", insertBefore = "[System.Obsolete(\"a\")]\npublic void Two", projectPath = fx.Csproj });
				var text   = Text("AnchorLoose");
				
				return Verdict(text.Contains("\tpublic void Mid() { }\n\t\n\t[System.Obsolete(\"a\")]\n\tpublic void Two() { }\n"), answer, text);
			}),
			
			// Windows line endings in the file and in the anchor: the same place, and the file keeps them.
			new("anchors: an anchor of two lines in a file with Windows line endings", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("AnchorCrlf.cs"), text = "\tpublic void Mid() { }\r\n\t\r\n", insertBefore = "\t[System.Obsolete(\"a\")]\r\n\tpublic void Two", projectPath = fx.Csproj });
				var raw    = File.ReadAllText(fx.PathOf("AnchorCrlf.cs"));
				
				return Verdict(raw.Contains("\tpublic void Mid() { }\r\n\t\r\n\t[System.Obsolete(\"a\")]\r\n\tpublic void Two() { }\r\n") && raw.Replace("\r\n", "").IndexOf('\n') < 0, answer, raw);
			}),
			
			// A line number is a place like an anchor's: line 6 is the comment's second line.
			new("anchors: a member inserted at a line number inside a doc comment goes above the comment", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocAtLine.cs"), text = "\tpublic void Inserted() { }\n\t\n", atLine = 6, projectPath = fx.Csproj });
				var text   = Text("DocAtLine");
				
				return Verdict(CautionOf(answer)?.Contains("inside a doc comment") == true
					&& text.Contains("{\n\tpublic void Inserted() { }\n\t\n\t/// <summary>\n\t/// Documents Beta.\n"), answer, text);
			}),
			
			// Text that ends the comment, adds a member and begins the next comment makes two documented
			// members of one: it begins and ends with a doc comment line, is meant for the place, and stays.
			new("anchors: text that splits a doc comment on purpose stays inside it", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocSplitKept.cs"), text = "\t/// </summary>\n\tpublic void A() { }\n\t\n\t/// <summary>", insertBefore = "/// Documents Beta.", projectPath = fx.Csproj });
				var text   = Text("DocSplitKept");
				
				return Verdict(CautionOf(answer)?.Contains("inside a doc comment") != true
					&& text.Contains("\t/// <summary>\n\t/// </summary>\n\tpublic void A() { }\n\t\n\t/// <summary>\n\t/// Documents Beta.\n"), answer, text);
			}),
			
			// The control: a doc comment line anchored there is meant for the comment and stays.
			new("anchors: a doc comment line anchored inside a doc comment stays there", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("DocInsideKept.cs"), text = "\t/// More.", insertBefore = "/// Documents Beta.", projectPath = fx.Csproj });
				var text   = Text("DocInsideKept");
				
				return Verdict(CautionOf(answer)?.Contains("inside a doc comment") != true
					&& text.Contains("\t/// <summary>\n\t/// More.\n\t/// Documents Beta.\n\t/// </summary>\n\tpublic void Beta"), answer, text);
			}),
			
			// A class appended below one that ends in the same lines: the check moves an insertion up
			// while the line above it is the insertion's own last line, which carried this one into
			// Tally, whose two documented members then read as Bag's, and the answer said that their
			// doc comments now belonged to Bag's (#645). Placed as it was given, nothing is separated,
			// and both placements make the same text: no caution.
			new("doc splits: a class appended below one that ends in the same lines separates nothing", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_insert_lines", new { filePath = fx.PathOf("Tally.cs"), atLine = 16, text = "\nclass Bag : IEnumerable<int>\n{\n\treadonly List<int> items = [];\n\n\t/// <inheritdoc/>\n\tpublic IEnumerator<int> GetEnumerator() => items.GetEnumerator();\n\n\t/// <inheritdoc/>\n\tIEnumerator IEnumerable.GetEnumerator() => GetEnumerator();\n}", projectPath = fx.Csproj });
				var text   = Text("Tally");
				
				return Verdict(CautionOf(answer) is null && answer?["applied"]?.GetValue<bool>() == true
					&& text.EndsWith("}\n\nclass Bag : IEnumerable<int>\n{\n\treadonly List<int> items = [];\n\n\t/// <inheritdoc/>\n\tpublic IEnumerator<int> GetEnumerator() => items.GetEnumerator();\n\n\t/// <inheritdoc/>\n\tIEnumerator IEnumerable.GetEnumerator() => GetEnumerator();\n}\n", StringComparison.Ordinal), answer, text);
			}),
		]);
		
		return new TestGroup($"Doc Comment Splits ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
