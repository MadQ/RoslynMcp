using System.Text;
using System.Text.Json.Nodes;

/// <summary>
///     #601: an edit keeps the bytes of a file that it does not mean to change. Every edit tool
///     wrote the file back as UTF-8 without a byte order mark, whatever it had been: a file with a
///     mark lost it, so each file an agent touched showed a changed first line in the diff, and a
///     UTF-16 file came back as UTF-8. And a line break at the end of the text that
///     <c>roslyn_insert_lines</c> inserts added a blank line, where every line-oriented tool reads it
///     as the end of the last line.
/// </summary>
/// <remarks>
///     <para>
///         The checks compare a file's bytes, not its text: a mark is no text, and a comparison of
///         what a reader decodes passes whether the mark is there or not. Each tool edits one file
///         per encoding: UTF-8 with a mark (the reported case), UTF-8 without one (which must stay
///         without), and UTF-16 little-endian with a mark (which must stay UTF-16).
///     </para>
///     <para>
///         A file is written by one of two paths, so each is taken: a C# document of the fixture
///         project, which the workspace writes with the encoding of the text it is handed, and a
///         text file of no project, which the server writes itself. Every file has a name of its
///         own, and every test files of its own, so no edit sees another's result.
///     </para>
/// </remarks>
static class EditEncodingTests
{
	static readonly (string Name, Encoding Encoding)[] Encodings = [
		("utf8bom", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)),
		("utf8",    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)),
		("utf16",   new UnicodeEncoding(bigEndian: false, byteOrderMark: true)),
	];
	
	// What a file holds in an encoding: its preamble, then the text, as the fixture writes it and
	// as an edit that keeps the encoding leaves it.
	static byte[] Bytes(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
	
	static string Code(string name, int value) => $"class Enc_{name}\n{{\n\tint One() => {value};\n}}\n";
	
	static string Notes(string extra = "") => $"alpha\n{extra}beta\n";
	
	// Windows-1252, as a file of a legacy code page holds its text: one byte per character, no mark.
	static byte[] Latin(string text) => Encoding.Latin1.GetBytes(text);
	
	internal static TestGroup Build(TestContext ctx)
	{
		// loose/ is no part of the project: a C# file there is written by the server itself.
		var fx = TestFixtures.NewMsBuildProject("EditEncodings", targetFrameworks: null, extraProjectXml: "<ItemGroup><Compile Remove=\"loose/**\" /></ItemGroup>");
		
		string[] tools = ["replace", "code", "insert", "batch", "write"];
		
		foreach(var tool in tools)
			foreach(var (name, encoding) in Encodings) {
				
				File.WriteAllBytes(fx.PathOf($"{tool}_{name}.cs"), Bytes(Code($"{tool}_{name}", 1), encoding));
				File.WriteAllBytes(fx.PathOf($"{tool}_{name}.txt"), Bytes(Notes(), encoding));
			}
		
		// A C# file the workspace does not hold, for roslyn_replace_in_code's own write.
		Directory.CreateDirectory(fx.PathOf("loose"));
		
		foreach(var (name, encoding) in Encodings)
			File.WriteAllBytes(fx.PathOf($"loose/code_{name}.cs"), Bytes(Code($"loose_{name}", 1), encoding));
		
		// Windows-1252 without a mark: 'café' is not valid UTF-8 as these bytes.
		foreach(var tool in new[] { "replace", "insert", "batch" })
			File.WriteAllBytes(fx.PathOf($"latin_{tool}.txt"), Latin("café\nbeta\n"));
		
		File.WriteAllBytes(fx.PathOf("latin_code.cs"), Latin("class Latin\n{\n\tstring Name() => \"café\";\n\tint One() => 1;\n}\n"));
		
		// A config file saved with a mark, which roslyn_ignore rewrites.
		File.WriteAllBytes(fx.PathOf(".madq_roslynmcp.json"), Bytes("{\n  \"ignore\": [\"generated\"]\n}\n", Encodings[0].Encoding));
		
		fx.Write("newline.txt", Notes());
		fx.Write("blank.txt", Notes());
		fx.Write("newline_batch.txt", Notes());
		
		// One edit of each file of a kind, and the bytes of every one of them afterwards against
		// what the edit was to make, in the file's own encoding.
		TestCase Each(string tool, string extension, Func<string, Task<JsonNode?>> edit, Func<string, string> expected)
			=> new($"edit encodings: {tool} keeps each file's encoding ({extension})", async () => {
				
				var wrong = new List<string>();
				
				foreach(var (name, encoding) in Encodings) {
					
					var file   = $"{tool}_{name}.{extension}";
					var answer = await edit(file);
					var bytes  = File.ReadAllBytes(fx.PathOf(file));
					
					if(!bytes.AsSpan().SequenceEqual(Bytes(expected(name), encoding)))
						wrong.Add($"{file}: starts {Convert.ToHexString(bytes.AsSpan(0, Math.Min(6, bytes.Length)))}, answer {answer?.ToJsonString()}");
				}
				
				return wrong.Count == 0 ? (true, "PASS") : (false, $"FAIL  ({string.Join("; ", wrong)})");
			})
		;
		
		Task<JsonNode?> Call(string tool, object arguments) => ctx.CallToolJsonAsync(tool, arguments);
		
		var tests = new List<TestCase> {
			
			// The workspace's own write, of a C# document of the project.
			Each("replace", "cs",
				file => Call("roslyn_replace_in_file", new { filePath = file, pattern = "=> 1;", replacement = "=> 2;", projectPath = fx.Csproj }),
				name => Code($"replace_{name}", 2)),
			
			Each("code", "cs",
				file => Call("roslyn_replace_in_code", new { filePath = file, nodeKind = "method", textPattern = "One", replacement = "int One() => 2;", projectPath = fx.Csproj }),
				name => Code($"code_{name}", 2)),
			
			Each("insert", "cs",
				file => Call("roslyn_insert_lines", new { filePath = file, atLine = 3, text = "\t// note", projectPath = fx.Csproj }),
				name => Code($"insert_{name}", 1).Replace("\tint One()", "\t// note\n\tint One()")),
			
			Each("batch", "cs",
				file => Call("roslyn_multi_edit", new { edits = new[] { new { op = "roslyn_replace_in_file", filePath = file, pattern = "=> 1;", replacement = "=> 2;" } }, projectPath = fx.Csproj }),
				name => Code($"batch_{name}", 2)),
			
			Each("write", "cs",
				file => Call("roslyn_write_file", new { filePath = file, content = Code(Path.GetFileNameWithoutExtension(file), 2), projectPath = fx.Csproj }),
				name => Code($"write_{name}", 2)),
			
			// The server's own write, of a file no project has.
			Each("replace", "txt",
				file => Call("roslyn_replace_in_file", new { filePath = file, pattern = "beta", replacement = "gamma", projectPath = fx.Csproj }),
				_ => Notes().Replace("beta", "gamma")),
			
			Each("insert", "txt",
				file => Call("roslyn_insert_lines", new { filePath = file, insertAfter = "alpha", text = "inserted", projectPath = fx.Csproj }),
				_ => Notes("inserted\n")),
			
			Each("batch", "txt",
				file => Call("roslyn_multi_edit", new { edits = new[] { new { op = "roslyn_replace_in_file", filePath = file, pattern = "beta", replacement = "gamma" } }, projectPath = fx.Csproj }),
				_ => Notes().Replace("beta", "gamma")),
			
			Each("write", "txt",
				file => Call("roslyn_write_file", new { filePath = file, content = "written\n", projectPath = fx.Csproj }),
				_ => "written\n"),
			
			// A C# file of no project is read and written by roslyn_replace_in_code itself, not by
			// the workspace, and keeps its encoding the same way.
			Each("loose/code", "cs",
				file => Call("roslyn_replace_in_code", new { filePath = file, nodeKind = "method", textPattern = "One", replacement = "int One() => 2;", projectPath = fx.Csproj }),
				name => Code($"loose_{name}", 2)),
			
			// A file of a legacy code page without a mark: read as UTF-8, its 'é' became U+FFFD and
			// the edit wrote that back. The edit is refused, saying why, and the file keeps its bytes.
			new("edit encodings: an edit of a file that is not UTF-8 and has no mark is refused", async () => {
				
				var answers = new[] {
					await Call("roslyn_replace_in_file", new { filePath = "latin_replace.txt", pattern = "beta", replacement = "gamma", projectPath = fx.Csproj }),
					await Call("roslyn_insert_lines", new { filePath = "latin_insert.txt", insertAfter = "beta", text = "gamma", projectPath = fx.Csproj }),
					await Call("roslyn_multi_edit", new { edits = new[] { new { op = "roslyn_replace_in_file", filePath = "latin_batch.txt", pattern = "beta", replacement = "gamma" } }, projectPath = fx.Csproj }),
				};
				
				var kept    = new[] { "replace", "insert", "batch" }.All(tool => File.ReadAllBytes(fx.PathOf($"latin_{tool}.txt")).AsSpan().SequenceEqual(Latin("café\nbeta\n")));
				var refused = answers.All(answer => answer?.ToJsonString().Contains("not valid UTF-8") == true);
				
				return kept && refused
					? (true, "PASS")
					: (false, $"FAIL  (kept: {kept}; answers: {string.Join(" | ", answers.Select(answer => answer?.ToJsonString()))})");
			}),
			
			// A C# document of a project in a legacy code page: the workspace read it in that code
			// page, and roslyn_replace_in_code writes it back in it, its other characters unchanged.
			new("edit encodings: replace_in_code keeps a project document's legacy code page", async () => {
				
				var answer   = await Call("roslyn_replace_in_code", new { filePath = "latin_code.cs", nodeKind = "method", textPattern = "One", replacement = "int One() => 2;", projectPath = fx.Csproj });
				var bytes    = File.ReadAllBytes(fx.PathOf("latin_code.cs"));
				var expected = Latin("class Latin\n{\n\tstring Name() => \"café\";\n\tint One() => 2;\n}\n");
				
				return bytes.AsSpan().SequenceEqual(expected)
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; file: {Convert.ToHexString(bytes)})");
			}),
			
			// roslyn_ignore rewrites the config file in the root: one saved with a mark keeps it.
			new("edit encodings: roslyn_ignore keeps the config file's byte order mark", async () => {
				
				var answer = await Call("roslyn_ignore", new { action = "add", entry = "scratch", projectPath = fx.Csproj });
				var bytes  = File.ReadAllBytes(fx.PathOf(".madq_roslynmcp.json"));
				var text   = Encoding.UTF8.GetString(bytes);
				
				return bytes is [0xEF, 0xBB, 0xBF, ..] && text.Contains("scratch")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; starts {Convert.ToHexString(bytes.AsSpan(0, Math.Min(6, bytes.Length)))})");
			}),
			
			// A line break at the end of the text ends its last line: two rows are two lines, as
			// every line-oriented tool reads them, and a table they are inserted into stays whole.
			new("edit encodings: a line break at the end of inserted text adds no blank line", async () => {
				
				var answer = await Call("roslyn_insert_lines", new { filePath = "newline.txt", insertAfter = "alpha", text = "one\ntwo\n", projectPath = fx.Csproj });
				var text   = File.ReadAllText(fx.PathOf("newline.txt"));
				
				return answer?["line_count"]?.GetValue<int>() == 2 && text == Notes("one\ntwo\n")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; file: '{text}')");
			}),
			
			// One break only: a text that is a line break alone is one blank line, as it was.
			new("edit encodings: a line break alone still inserts one blank line", async () => {
				
				var answer = await Call("roslyn_insert_lines", new { filePath = "blank.txt", insertAfter = "alpha", text = "\n", projectPath = fx.Csproj });
				var text   = File.ReadAllText(fx.PathOf("blank.txt"));
				
				return answer?["line_count"]?.GetValue<int>() == 1 && text == Notes("\n")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; file: '{text}')");
			}),
			
			// A batch runs the same core, and writes the plan's change into the text as it is.
			new("edit encodings: a batch's insertion ends its last line the same way", async () => {
				
				var answer = await Call("roslyn_multi_edit", new { edits = new[] { new { op = "roslyn_insert_lines", filePath = "newline_batch.txt", insertAfter = "alpha", text = "one\r\ntwo\r\n" } }, projectPath = fx.Csproj });
				var text   = File.ReadAllText(fx.PathOf("newline_batch.txt"));
				
				return text == Notes("one\ntwo\n")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; file: '{text}')");
			}),
		};
		
		return new TestGroup($"Edit Encodings ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
