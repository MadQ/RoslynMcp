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
		
		string[] names = ["InsertMoved", "InsertAttributed", "AttributeAdded", "Deleted", "Renamed", "Batched", "Wedged"];
		
		foreach(var name in names)
			fx.Write($"{name}.cs", Source(name));
		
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
		
		return new TestGroup($"Doc Comment Splits ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
