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
	static byte[] Latin(string text) => LegacyEncoding.GetBytes(Local(text));
	
	// The code page the server reads a legacy file in on this machine (FileReader.LegacyCodePage):
	// the system's ANSI code page on Windows, else Windows-1252. A fixture written in 1252 alone
	// failed on a machine of another code page, where the server, rightly, read it in that one.
	static readonly Encoding LegacyEncoding = CodePagesEncodingProvider.Instance.GetEncoding(0) is { CodePage: not 65001 } ansi
		? ansi
		: CodePagesEncodingProvider.Instance.GetEncoding(1252)!
	;
	
	// The texts are written with 'é' and 'è', and stand for the characters bytes E9 and E8 are in
	// that code page: 'é' and 'è' in Windows-1252, 'й' and 'и' in Windows-1251.
	static string Local(string text) => text.Replace("é", LegacyEncoding.GetString([0xE9])).Replace("è", LegacyEncoding.GetString([0xE8]));
	
	// A double-byte code page has no character for E9 alone; the legacy tests do not apply there.
	static (bool, string)? DoubleByte() => LegacyEncoding.IsSingleByte ? null : Skip.NotApplicable($"the system's code page ({LegacyEncoding.CodePage}) is double-byte");
	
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
		
		// The legacy code page without a mark: 'café' (E9) is not valid UTF-8 as these bytes.
		foreach(var tool in new[] { "replace", "insert", "batch", "arrow", "read" })
			File.WriteAllBytes(fx.PathOf($"latin_{tool}.txt"), Latin("café\nbeta\n"));
		
		// UTF-8 with one byte of Windows-1252 in it: of no one encoding.
		File.WriteAllBytes(fx.PathOf("mixed.txt"), [.. Encoding.UTF8.GetBytes("naïve über façade caf"), 0xE9, .. Encoding.UTF8.GetBytes("\nbeta\n")]);
		
		// A legacy file with a byte pair that is valid UTF-8 by chance: 'Рёбра' in Windows-1251.
		File.WriteAllBytes(fx.PathOf("incidental.txt"), [0xD0, 0xB8, 0xE1, 0xF0, 0xE0, .. Encoding.ASCII.GetBytes("\nbeta\n")]);
		
		// 'left Â£ café' in Windows-1252: C2 A3 is valid UTF-8 ('£'), E9 is not, and the file is legacy.
		File.WriteAllBytes(fx.PathOf("pair.txt"), [.. Encoding.ASCII.GetBytes("left "), 0xC2, 0xA3, .. Encoding.ASCII.GetBytes(" caf"), 0xE9, .. Encoding.ASCII.GetBytes("\n")]);
		
		// A UTF-16 mark over a lone surrogate (00 D8), which decodes as U+FFFD: an edit wrote FD FF
		// back into a part of the file it did not touch.
		File.WriteAllBytes(fx.PathOf("utf16_lone.txt"), [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("ab"), 0x00, 0xD8, .. Encoding.Unicode.GetBytes("\nbeta\n")]);
		
		// A UTF-8 mark, then a text that begins with U+FEFF: the second is a character, not a mark.
		File.WriteAllBytes(fx.PathOf("feff.txt"), [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes("alpha\n")]);
		
		// The same with a UTF-8 mark in front, which made it look like a UTF-8 file.
		File.WriteAllBytes(fx.PathOf("mixed_bom.txt"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("naïve über façade caf"), 0xE9, .. Encoding.UTF8.GetBytes("\nbeta\n")]);

		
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
			// the edit wrote that back. Such files are everywhere in older repositories, so they are
			// read in their code page, which is what lets a pattern with 'é' match, and written back
			// in it, without a mark: every byte the edit did not change stays as it was.
			new("edit encodings: a legacy code page file is edited in its code page, without a mark", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
				var answers = new[] {
					await Call("roslyn_replace_in_file", new { filePath = "latin_replace.txt", pattern = Local("café"), replacement = Local("thé"), projectPath = fx.Csproj }),
					await Call("roslyn_insert_lines", new { filePath = "latin_insert.txt", insertAfter = Local("café"), text = Local("crème"), projectPath = fx.Csproj }),
					await Call("roslyn_multi_edit", new { edits = new[] { new { op = "roslyn_replace_in_file", filePath = "latin_batch.txt", pattern = "beta", replacement = "gamma" } }, projectPath = fx.Csproj }),
				};
				
				var wrong = new[] {
					(File: "latin_replace.txt", Expected: "thé\nbeta\n"),
					(File: "latin_insert.txt",  Expected: "café\ncrème\nbeta\n"),
					(File: "latin_batch.txt",   Expected: "café\ngamma\n"),
				}.Where(each => !File.ReadAllBytes(fx.PathOf(each.File)).AsSpan().SequenceEqual(Latin(each.Expected))).Select(each => $"{each.File}: {Convert.ToHexString(File.ReadAllBytes(fx.PathOf(each.File)))}");
				
				return !wrong.Any()
					? (true, "PASS")
					: (false, $"FAIL  ({string.Join("; ", wrong)}; answers: {string.Join(" | ", answers.Select(answer => answer?.ToJsonString()))})");
			}),
			
			// A character the code page has no byte for refuses the edit: its encoder wrote '?' in its
			// place, and the tool reported success.
			new("edit encodings: a character the file's code page cannot hold refuses the edit", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
				var answer = await Call("roslyn_replace_in_file", new { filePath = "latin_arrow.txt", pattern = "beta", replacement = "a → b", projectPath = fx.Csproj });
				
				return File.ReadAllBytes(fx.PathOf("latin_arrow.txt")).AsSpan().SequenceEqual(Latin("café\nbeta\n")) && answer?["error"]?.GetValue<string>().Contains("U+2192") == true
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// A file that is UTF-8 in part and another code page in part cannot be written back as it
			// was in any one encoding: the edit is refused, saying why, and the file keeps its bytes.
			new("edit encodings: an edit of a file of mixed encodings is refused, with a mark or without", async () => {
				
				var wrong = new List<string>();
				
				foreach(var file in new[] { "mixed.txt", "mixed_bom.txt", "utf16_lone.txt" }) {
					
					byte[] before = File.ReadAllBytes(fx.PathOf(file));
					
					var answer = await Call("roslyn_replace_in_file", new { filePath = file, pattern = "beta", replacement = "gamma", projectPath = fx.Csproj });
					
					if(!File.ReadAllBytes(fx.PathOf(file)).AsSpan().SequenceEqual(before) || answer?["error"]?.GetValue<string>().Contains("of no one encoding") != true)
						wrong.Add($"{file}: {answer?.ToJsonString()}");
				}
				
				return wrong.Count == 0 ? (true, "PASS") : (false, $"FAIL  ({string.Join("; ", wrong)})");
			}),
			
			// A byte pair that is valid UTF-8 by chance does not make a legacy file mixed: one such
			// pair among more bytes that are no UTF-8 made every edit of a Cyrillic file refused.
			new("edit encodings: a legacy file with a byte pair that is valid UTF-8 by chance is edited", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
				var answer = await Call("roslyn_replace_in_file", new { filePath = "incidental.txt", pattern = "beta", replacement = "gamma", projectPath = fx.Csproj });
				var bytes  = File.ReadAllBytes(fx.PathOf("incidental.txt"));
				
				byte[] expected = [0xD0, 0xB8, 0xE1, 0xF0, 0xE0, .. Encoding.ASCII.GetBytes("\ngamma\n")];
				
				return bytes.AsSpan().SequenceEqual(expected)
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()}; file: {Convert.ToHexString(bytes)})");
			}),
			
			// The search of files on disk reads a file a line at a time, and read the byte pair of a
			// legacy file that is valid UTF-8 as UTF-8, where roslyn_read_file reads the whole file in
			// its code page: a line copied from the read was not found. The line is found as it reads.
			new("edit encodings: the search finds a legacy file's line as roslyn_read_file reads it", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
				await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call", @params = new { name = "roslyn_read_file", arguments = new { filePath = "pair.txt", projectPath = fx.Csproj } } });
				
				var blocks = (await ctx.ReceiveAsync())?["result"]?["content"]?.AsArray() ?? [];
				var line   = blocks.Count > 1 ? blocks[1]?["text"]?.GetValue<string>().TrimEnd('\n') : null;
				
				if(line is null)
					
					return (false, $"FAIL  (no text from roslyn_read_file: {blocks.ToJsonString()})");
				
				var search = await Call("roslyn_search_files", new { pattern = line, mode = "literal", filePattern = "pair.txt", projectPath = fx.Csproj });
				
				return search?["total_matches"]?.GetValue<int>() == 1
					? (true, "PASS")
					: (false, $"FAIL  (read '{line}'; search: {search?.ToJsonString()})");
			}),
			
			// The search reads a file a line at a time and its reader takes the mark off itself: taken
			// off a second time, a U+FEFF that begins the text was lost there and kept by
			// roslyn_read_file. Both read it.
			new("edit encodings: a U+FEFF that begins the text after the mark is read alike by read and search", async () => {
				
				await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call", @params = new { name = "roslyn_read_file", arguments = new { filePath = "feff.txt", projectPath = fx.Csproj } } });
				
				var blocks = (await ctx.ReceiveAsync())?["result"]?["content"]?.AsArray() ?? [];
				var read   = blocks.Count > 1 ? blocks[1]?["text"]?.GetValue<string>() : null;
				var search = await Call("roslyn_search_files", new { pattern = "﻿alpha", mode = "literal", filePattern = "feff.txt", projectPath = fx.Csproj });
				
				return read?.StartsWith("﻿alpha\n", StringComparison.Ordinal) == true && search?["total_matches"]?.GetValue<int>() == 1
					? (true, "PASS")
					: (false, $"FAIL  (read: {read?.Replace("﻿", "<FEFF>")}; search: {search?.ToJsonString()})");
			}),
			
			// What an agent reads is what it can match: roslyn_read_file and the search of files on
			// disk read the file in its code page too, not with U+FFFD for its 'é'.
			new("edit encodings: a legacy code page file reads and searches in its code page", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
				// roslyn_read_file answers a header and then the lines as raw text, in blocks of their own.
				await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call", @params = new { name = "roslyn_read_file", arguments = new { filePath = "latin_read.txt", projectPath = fx.Csproj } } });
				
				var blocks = (await ctx.ReceiveAsync())?["result"]?["content"]?.AsArray() ?? [];
				var read   = string.Concat(blocks.Select(block => block?["text"]?.GetValue<string>()));
				var search = await Call("roslyn_search_files", new { pattern = Local("café"), filePattern = "latin_read.txt", projectPath = fx.Csproj });
				
				return read?.Contains(Local("café\n")) == true && search?["total_matches"]?.GetValue<int>() == 1
					? (true, "PASS")
					: (false, $"FAIL  (read: {read}; search: {search?.ToJsonString()})");
			}),
			
			// A C# document of a project in a legacy code page: the workspace read it in that code
			// page, and roslyn_replace_in_code writes it back in it, its other characters unchanged.
			new("edit encodings: replace_in_code keeps a project document's legacy code page", async () => {
				
				if(DoubleByte() is { } skip)
					return skip;
				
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
