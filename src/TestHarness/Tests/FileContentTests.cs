using System.Text.Json.Nodes;

static class FileContentTests
{
	// Every character JSON would escape — tabs, quotes, backslashes — plus an indented blank line
	// and a trailing newline, which gives the file an empty last line.
	const string ExactSource =
		"class Probe\n" +
		"{\n" +
		"\tstring Path() => \"C:\\\\temp\\\\a.txt\";\n" +
		"\t\n" +
		"\tint Last() => 1;\n" +
		"}\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		
		var fx = TestFixtures.NewAdhocDir("ReadExact");
		
		fx.Write("Probe.cs", ExactSource);
		
		// Not a C# file, so it is never a tracked document: roslyn_read_file reads it from disk.
		var lockedPath = fx.Write("locked.txt", "held\n");
		var activeLog  = fx.Write("active.log", "one\ntwo\nthree\n");
		var rangeLock  = fx.Write("range-locked.txt", "locked range\n");
		
		// Five line breaks of five kinds (CR LF, LF, CR, U+2028, LF), so six lines as SourceText
		// counts them; the old count, one plus a line per LF byte, said four.
		fx.Write("mixed-breaks.txt", "a\r\nb\nc\rd" + (char) 0x2028 + "e\n");
		
		var tests = new List<TestCase> {
			
			new("roslyn_read_file: read .cs file from Roslyn in-memory",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "WorkspaceManager.cs", projectPath = ctx.TargetPath },
					(data, source) => data?["source"]?.GetValue<string>() == "roslyn"
						&& data?["total_lines"]?.GetValue<int>() > 100
						&& source is [{ Length: > 0 }])),
			
			// The header's range and the text must agree: ten lines requested, ten lines returned,
			// each ended by a newline.
			new("roslyn_read_file: read with line range",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "WorkspaceManager.cs", startLine = 1, endLine = 10, projectPath = ctx.TargetPath },
					(data, source) => source is [var text]
						&& text.Count(c => c == '\n') == 10
						&& data?["start_line"]?.GetValue<int>() == 1
						&& data?["end_line"]?.GetValue<int>() == 10)),
			
			new("roslyn_read_file: read non-.cs file from disk",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "RoslynMcp.csproj", projectPath = ctx.TargetPath },
					data => data?["source"]?.GetValue<string>() == "disk"
						&& data?["total_lines"]?.GetValue<int>() > 0)),
			
			// ── #328: source is returned as raw text, not inside a JSON string ──────────────────────
			// The point of the raw block is that it can be copied verbatim into an exact-match edit.
			// The fixture holds the characters JSON escapes; the block must reproduce the file
			// character for character. The file ends in a newline, so its last line is empty: the
			// expected text is the file plus the one newline the server adds after the last line. A
			// server that treated the file's own final newline as that terminator would drop the
			// empty line and fail here.
			new("roslyn_read_file: source block reproduces the file exactly",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "Probe.cs", projectPath = fx.ProjectPath },
					(data, source) => source is [var text]
						&& text == ExactSource + "\n"
						&& data?["total_lines"]?.GetValue<int>() == 7
						&& data?["lines"] is null)),
			
			// Lines 3-4 end on the indented blank line. A whitespace-only line is the easiest thing
			// for a "tidy" serializer to trim, and an edit anchored on it would then never match.
			new("roslyn_read_file: a range keeps tabs, quotes, backslashes and an indented blank line",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "Probe.cs", startLine = 3, endLine = 4, projectPath = fx.ProjectPath },
					(data, source) => source is [var text]
						&& text == "\tstring Path() => \"C:\\\\temp\\\\a.txt\";\n\t\n"
						&& data?["start_line"]?.GetValue<int>() == 3
						&& data?["end_line"]?.GetValue<int>() == 4)),
			
			// #370: a disk read that fails — here, another process holds the file open without read
			// sharing, as a log being written does — must be a structured error, not the SDK's opaque
			// "An error occurred invoking". Released, the same file must read normally, so the error is
			// about the lock and not the file. Windows only: elsewhere file locks are advisory and the
			// read succeeds, so there is nothing to check.
			new("roslyn_read_file: a file locked by another process is a structured error",
				async () => {
					
					if(!OperatingSystem.IsWindows())
						
						return Skip.NotApplicable("file locks are advisory on this platform; the read succeeds");
					
					(bool pass, string message) locked;
					
					using(new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
						locked = await ctx.RunTestAsync(
							"roslyn_read_file",
							new { filePath = "locked.txt", projectPath = fx.ProjectPath },
							data => (data?["error"]?.GetValue<string>() ?? "").StartsWith("Failed to read file", StringComparison.Ordinal)
								&& (data?["hint"]?.GetValue<string>() ?? "").Contains("Retry", StringComparison.Ordinal));
					
					if(!locked.pass)
						
						return locked;
					
					return await ctx.RunTestAsync(
						"roslyn_read_file",
						new { filePath = "locked.txt", projectPath = fx.ProjectPath },
						(data, source) => data?["source"]?.GetValue<string>() == "disk" && source is ["held\n\n"]);
				}),
			
			// #349: the server's reads keep writers out (FileReader.ReadSharing), because several
			// of them write what they read back to disk. Counting lines writes nothing back, so
			// roslyn_get_line_count shares with writers and can count a log another program is
			// still writing. The handle here is such a writer: open for writing, sharing for
			// reading only, as a log writer usually opens its file. A count that shared the way
			// the other reads do would be refused by it. Windows only: elsewhere sharing is
			// advisory and every read succeeds.
			new("roslyn_get_line_count: counts a file another program has open for writing",
				async () => {
					
					if(!OperatingSystem.IsWindows())
						
						return Skip.NotApplicable("file sharing is advisory on this platform; the read succeeds");
					
					using(new FileStream(activeLog, FileMode.Open, FileAccess.Write, FileShare.Read))
						
						return await ctx.RunTestAsync(
							"roslyn_get_line_count",
							new { filePaths = "active.log", projectPath = fx.ProjectPath },
							data => data?["files"]?[0]?["line_count"]?.GetValue<int>() == 4
								&& data?["files"]?[0]?["error"] is null);
				}),
			
			// The other half of that rule: roslyn_read_file returns content, which is copied into
			// edits, so it keeps writers out (FileReader.ReadSharing) and refuses a file another
			// program is writing — even one that shares for reading, as the log writer here does.
			// The refusal is structured and its hint says why and to retry once the file is closed,
			// instead of Windows' bare "used by another process".
			// Windows only: elsewhere sharing is advisory and every read succeeds.
			new("roslyn_read_file: a file another program is writing is refused with a hint",
				async () => {
					
					if(!OperatingSystem.IsWindows())
						
						return Skip.NotApplicable("file sharing is advisory on this platform; the read succeeds");
					
					using(new FileStream(activeLog, FileMode.Open, FileAccess.Write, FileShare.Read))
						
						return await ctx.RunTestAsync(
							"roslyn_read_file",
							new { filePath = "active.log", projectPath = fx.ProjectPath },
							data => (data?["error"]?.GetValue<string>() ?? "").StartsWith("Failed to read file", StringComparison.Ordinal)
								&& (data?["hint"]?.GetValue<string>() ?? "").Contains("Retry", StringComparison.Ordinal));
				}),
			
			// A byte-range lock rather than a sharing conflict: the handle here only reads and
			// shares everything, so the server's open succeeds, and it is the read that fails —
			// over the locked range, with ERROR_LOCK_VIOLATION (33), not 32. Windows words that as
			// "used by another process" too, so it must get the same hint. Hint checked by its
			// stable token, not its wording. Windows only: elsewhere locks are advisory.
			new("roslyn_read_file: a file with a locked byte range is refused with a hint",
				async () => {
					
					if(!OperatingSystem.IsWindows())
						
						return Skip.NotApplicable("file locks are advisory on this platform; the read succeeds");
					
					using var holder = new FileStream(rangeLock, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
					
					holder.Lock(0, holder.Length);
					
					try {
						
						return await ctx.RunTestAsync(
							"roslyn_read_file",
							new { filePath = "range-locked.txt", projectPath = fx.ProjectPath },
							data => (data?["error"]?.GetValue<string>() ?? "").StartsWith("Failed to read file", StringComparison.Ordinal)
								&& (data?["hint"]?.GetValue<string>() ?? "").Contains("Retry", StringComparison.Ordinal));
					}
					finally {
						holder.Unlock(0, holder.Length);
					}
				}),
			
			// A file on disk that no workspace tracks was counted by its LF bytes, while
			// roslyn_read_file's total_lines counts every line break SourceText knows: an agent that
			// sized a read by the count got another number of lines than the read reported. The
			// fixture mixes CR LF, LF, CR and U+2028, so both answers must say six; the old count
			// said three.
			new("roslyn_get_line_count: a disk file with CR and Unicode line breaks counts as roslyn_read_file does",
				async () => {
					
					var read = await ctx.RunTestAsync(
						"roslyn_read_file",
						new { filePath = "mixed-breaks.txt", projectPath = fx.ProjectPath },
						data => data?["source"]?.GetValue<string>() == "disk" && data?["total_lines"]?.GetValue<int>() == 6);
					
					if(!read.pass)
						
						return read;
					
					return await ctx.RunTestAsync(
						"roslyn_get_line_count",
						new { filePaths = "mixed-breaks.txt", projectPath = fx.ProjectPath },
						data => data?["files"]?[0]?["line_count"]?.GetValue<int>() == 6);
				}),
			

			new("roslyn_get_line_count: single and multi-file",
				() => ctx.RunTestAsync(
					"roslyn_get_line_count",
					new { filePaths = "WorkspaceManager.cs,RoslynMcp.csproj", projectPath = ctx.TargetPath },
					data => data?["files"]?.AsArray().Count == 2
						&& data?["files"]?[0]?["line_count"]?.GetValue<int>() > 100)),
			
			// ── Regression: guarded workspace resolution (transient mid-reload hardening, #249 part 2) ──
			// read_file and get_line_count resolve root + security boundary through the new
			// TryResolveFileContext guard, ahead of any compilation access. Before the guard a mid-reload
			// throw during that resolution surfaced as an opaque "An error occurred invoking '<tool>'".
			// A projectPath that never exists deterministically forces the resolution failure; the tool must now
			// return a STRUCTURED JSON error. RunTestAsync fails on non-JSON, so these fail against the
			// pre-guard server — not tautological: they assert the resolver call is now wrapped.
			
			new("roslyn_read_file: structured error (not crash) on resolution failure",
				() => ctx.RunTestAsync(
					"roslyn_read_file",
					new { filePath = "WorkspaceManager.cs", projectPath = TestFixtures.MissingProjectPath },
					data => data?["error"]?.GetValue<string>() is { Length: > 0 })),
			
			new("roslyn_get_line_count: structured error (not crash) on resolution failure",
				() => ctx.RunTestAsync(
					"roslyn_get_line_count",
					new { filePaths = "WorkspaceManager.cs", projectPath = TestFixtures.MissingProjectPath },
					data => data?["error"]?.GetValue<string>() is { Length: > 0 })),
		};
		
		return new TestGroup($"File Content Tools ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
