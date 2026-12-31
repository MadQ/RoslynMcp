using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
///     Covers the pre-tool-use hook's hint (#310). The hook used to answer every intercepted
///     built-in tool with one fixed list that was mostly read tools, recommended
///     <c>roslyn_build_project</c>, and reached Copilot only — Claude Code got nothing. It now
///     names the roslyn_* tools for the kind of operation being intercepted, and sends the hint
///     to Claude Code as well.
///     <para>
///         Each test runs the real <c>hook</c> subcommand as a child process, writes one hook
///         event to its stdin, and reads the JSON it prints — the same contract the agent
///         clients use. Nothing is mocked. The hook stays silent unless a server heartbeat is
///         fresh; the harness's own server, already running, provides one.
///     </para>
///     <para>
///         One tool per category is enough to pin the mapping: <c>Read</c>, <c>Grep</c>,
///         <c>Glob</c> and <c>Edit</c> in Claude Code's format, plus <c>create</c> in Copilot's
///         format — Copilot's name for writing a new file, which the hook did not recognise
///         before. Every hint is checked for tools that belong to it and for tools from another
///         category that must be absent; a hint that listed everything would pass the first
///         check and fail the second. The two pass-through cases guard the other direction: a
///         file tool on a non-C# file, and a tool the hook does not redirect even though its
///         argument ends in <c>.cs</c>.
///     </para>
///     <para>
///         Copilot CLI takes the hint from a <c>postToolUse</c> hook, whose event carries the
///         tool's result: its <c>preToolUse</c> output is a permission decision, and the hint
///         must not be one. So a Copilot event with a result gets the hint and nothing else,
///         and one without, which a hook file from before #310 still sends, gets <c>{}</c>.
///     </para>
///     <para>
///         The shell tests are about the command line (#553): Claude Code's <c>Bash</c> and
///         <c>PowerShell</c>, Copilot's <c>bash</c> and <c>powershell</c>. One command per
///         family, a compound one, a pipe whose files reach the next stage (xargs, PowerShell's
///         objects), and the cases that must stay silent: a log, <c>dotnet test</c>, a file
///         named in a commit message, a here-document.
///     </para>
///     <para>
///         The last four tests are about which server counts (#310). A server alive anywhere
///         on the machine used to make the hook advise in every session, also in one without
///         RoslynMcp. Each of them gives the hook a heartbeat directory of its own with one
///         made-up heartbeat in it, and a session directory in the event.
///     </para>
/// </summary>
static class HookHintTests
{
	// Never to be suggested by any hint: a build is not how compilation is checked (#306), a reload
	// is a remedy for a broken workspace and never a way to edit a file, and the debugger attach
	// exists only in DEBUG builds.
	static readonly string[] neverSuggested = ["roslyn_build_project", "roslyn_reload", "roslyn_debug_attach"];
	
	/// <summary>
	///     The name of a heartbeat the harness puts into its heartbeat directory before its first
	///     server starts, dated two days back: what a server that was killed leaves behind.
	/// </summary>
	internal const string DeadHeartbeat = "heartbeat.4194305";
	
	internal static TestGroup Build(TestContext ctx)
	{
		
		var tests = new List<TestCase> {
			
			Hint(ctx, "Claude Code Read suggests the read tools",
				new { hook_event_name = "PreToolUse", tool_name = "Read", tool_input = new { file_path = "src/Foo.cs" } },
				claudeFormat: true,
				// The line range is named (#604): the read tool was taken for a semantic one.
				expected: ["roslyn_read_file", "roslyn_get_file_outline", "roslyn_get_member_body", "line range"],
				absent:   ["roslyn_replace_in_code", "roslyn_search_files", "roslyn_list_files"]),
			
			Hint(ctx, "Claude Code Grep suggests the search tools",
				new { hook_event_name = "PreToolUse", tool_name = "Grep", tool_input = new { pattern = "TODO", glob = "*.cs" } },
				claudeFormat: true,
				// And so is the regex the search takes.
				expected: ["roslyn_search_files", "roslyn_semantic_search", "roslyn_find_references", "regex"],
				absent:   ["roslyn_read_file", "roslyn_replace_in_code", "roslyn_list_files"]),
			
			Hint(ctx, "Claude Code Glob suggests only the listing tool",
				new { hook_event_name = "PreToolUse", tool_name = "Glob", tool_input = new { pattern = "**/*.cs" } },
				claudeFormat: true,
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_read_file", "roslyn_search_files", "roslyn_replace_in_code"]),
			
			// An edit is also the moment to offer Roslyn's refactorings and fixers (#407): the hint
			// names the three-step refactoring workflow and the code-fix preview beside the editing tools.
			Hint(ctx, "Claude Code Edit suggests the editing tools, the diagnostics check, the refactorings and the code fixes",
				new { hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = "src/Foo.cs", old_string = "a", new_string = "b" } },
				claudeFormat: true,
				expected: ["roslyn_replace_in_code", "roslyn_replace_in_file", "roslyn_insert_lines", "roslyn_write_file", "roslyn_multi_edit", "roslyn_get_diagnostics", "roslyn_list_refactorings", "roslyn_preview_refactoring", "roslyn_apply_refactoring", "roslyn_preview_code_fix"],
				absent:   ["roslyn_read_file", "roslyn_search_files", "roslyn_list_files"]),
			
			Hint(ctx, "Copilot create is recognised as an edit, after the tool ran",
				new { toolName = "create", toolArgs = new { path = "src/New.cs", file_text = "class New { }" }, toolResult = new { resultType = "success", textResultForLlm = "Created." } },
				claudeFormat: false,
				expected: ["roslyn_write_file", "roslyn_replace_in_code", "roslyn_list_refactorings"],
				// ToolSearch is Claude Code's: Copilot CLI gets no line that loads the tools (#599).
				absent:   ["roslyn_read_file", "roslyn_search_files", "ToolSearch"]),
			
			// The same event without a result is Copilot's preToolUse, where the only thing a hook
			// can say is a permission decision. Answered with the hint and "allow", as it was, the
			// hook granted a permission nobody asked it for, in a field the client does not document.
			PassThrough(ctx, "a Copilot event before the tool ran passes through",
				new { toolName = "create", toolArgs = new { path = "src/New.cs", file_text = "class New { }" } }),
			
			// Copilot CLI's grep and glob, by the target fields the hook reads for them (#599): the
			// file filter, not the pattern searched for.
			Hint(ctx, "Copilot grep limited to C# suggests the search tools, after the tool ran",
				new { toolName = "grep", toolArgs = new { pattern = "TODO", glob = "*.cs" }, toolResult = new { resultType = "success", textResultForLlm = "" } },
				claudeFormat: false,
				expected: ["roslyn_search_files", "roslyn_semantic_search"],
				absent:   ["roslyn_read_file", "ToolSearch"]),
			
			Hint(ctx, "Copilot glob of C# files suggests the listing tool, after the tool ran",
				new { toolName = "glob", toolArgs = new { pattern = "src/**/*.cs" }, toolResult = new { resultType = "success", textResultForLlm = "" } },
				claudeFormat: false,
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_search_files", "ToolSearch"]),
			
			PassThrough(ctx, "a file tool on a non-C# file passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Read", tool_input = new { file_path = "README.md" } }),
			
			PassThrough(ctx, "a tool the hook does not redirect passes through",
				new { hook_event_name = "PreToolUse", tool_name = "WebFetch", tool_input = new { url = "https://example.com/src/Foo.cs" } }),
			
			// The shell (#553). Each command is one an agent typed where a roslyn_* tool does the job;
			// where the command is plain, the hint carries the call, which is checked to the character:
			// a call that is almost right sends the agent to search for the wrong thing.
			
			// grep is case-sensitive and the search tool is not, so the call says so. --include names
			// the C# files, and the call leaves out the filePattern that is its default. The search
			// starts at the current directory, which is the workspace root.
			Shell(ctx, "a grep over C# files gets the search call", "Bash",
				"grep -rn \"SetupProject\" --include=*.cs .",
				expected: ["roslyn_search_files(pattern: \"SetupProject\", caseSensitive: true)", "roslyn_semantic_search"],
				absent:   ["roslyn_read_file", "roslyn_list_files", "filePattern"]),
			
			// The grep is found past the && and before the |, its clustered -rni is read as three
			// switches, and -i drops caseSensitive.
			Shell(ctx, "a grep inside a compound command is found", "Bash",
				"git status && grep -rni Foo --include=*.cs . | head -5",
				expected: ["roslyn_search_files(pattern: \"Foo\")"],
				absent:   ["caseSensitive", "roslyn_read_file"]),
			
			// Without -r, grep reads the files the shell expanded *.cs to in the current directory,
			// and a call would search the whole workspace.
			Shell(ctx, "a grep of the files in the current directory goes without a call", "Bash",
				"grep -n Foo *.cs",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files("]),
			
			// After a cd the shell takes *.cs in src and the call would take it at the root: the hint
			// names the tool and leaves the call out.
			Shell(ctx, "after a cd the hint goes without a call", "Bash",
				"cd src && grep -n Foo *.cs",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files("]),
			
			// A directory argument limits the search; a filePattern of file names cannot.
			Shell(ctx, "a search limited to a directory goes without a call", "Bash",
				"grep -rn Foo --include=*.cs src/Tools",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files("]),
			
			// Writing the hits to a text file is still a search of C# files, not an edit of one.
			// Select-String -Path *.cs reads the current directory only, so the hint has no call.
			Shell(ctx, "a search written to a text file is a search, not an edit", "PowerShell",
				"Select-String -Path *.cs -Pattern Foo | Out-File hits.txt",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files(", "roslyn_replace_in_code", "roslyn_write_file"]),
			
			// What tail read is the end of the file; a call would search all of it.
			Shell(ctx, "a search of part of a file goes without a call", "Bash",
				"tail -n 20 src/App/Probe.cs | grep Foo",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files("]),
			
			// Two places to start from are not one pattern, the current directory included.
			Shell(ctx, "find from two directories goes without a call", "Bash",
				"find . src -name '*.cs'",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files("]),
			
			// -path narrows the listing to a directory; only the predicates a call says keep one.
			Shell(ctx, "find narrowed by -path goes without a call", "Bash",
				"find . -path './src/*' -name '*.cs'",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files("]),
			
			// An excluding glob is a selection no filePattern says.
			Shell(ctx, "rg --files with an excluding glob goes without a call", "Bash",
				"rg --files -g '*.cs' -g '!**/Tests/**'",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files("]),
			
			// The last lines of a file are not the file: a call that read it whole would fill the
			// context with what the command left out.
			Shell(ctx, "tail gets the read hint without a call", "Bash",
				"tail -n 20 src/App/Probe.cs",
				expected: ["roslyn_read_file"],
				absent:   ["roslyn_read_file("]),
			
			// rg --files lists the files it would search; its first argument is a directory, not a
			// pattern.
			Shell(ctx, "rg --files is a listing", "Bash",
				"rg --files src -g '*.cs'",
				expected: ["roslyn_list_files(pattern: \"src/**/*.cs\")"],
				absent:   ["roslyn_search_files"]),
			
			// ! -name lists every file but the C# ones: a call listing the C# files would be the
			// opposite.
			Shell(ctx, "find with a negated name goes without a call", "Bash",
				"find . ! -name '*.cs' -type f",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files("]),
			
			// PowerShell hands the files of Get-ChildItem to Select-String as objects, so the search
			// is over them and the listing is not what the hint is about. A search handed its files
			// down a pipe gets no call: what the stages before it left has no pattern of its own.
			Shell(ctx, "a PowerShell listing piped into Select-String is a search", "PowerShell",
				"Get-ChildItem -Recurse -Filter *.cs | Select-String 'Load\\('",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files(", "roslyn_list_files"]),
			
			// A native program after Get-ChildItem gets the listing's text, not its files: findstr
			// searches names and dates there, and the hint is the listing's. The listing is filtered,
			// so no listing call stands in for it either.
			Shell(ctx, "a native search after a PowerShell listing searches its text", "PowerShell",
				"Get-ChildItem -Recurse -Filter *.cs | findstr Foo",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files(", "roslyn_search_files"]),
			
			// ls -R lists what the shell expanded *.cs to in the current directory, not the tree.
			Shell(ctx, "ls -R of a glob goes without a call", "Bash",
				"ls -R *.cs",
				expected: ["roslyn_list_files"],
				absent:   ["roslyn_list_files("]),
			
			// head -n -5 shows all but the last five lines, which no range of the call says.
			Shell(ctx, "head of all but the last lines goes without a call", "Bash",
				"head -n -5 src/App/Probe.cs",
				expected: ["roslyn_read_file"],
				absent:   ["roslyn_read_file("]),
			
			// In a basic regular expression \| is alternation and | is a bar, the other way round from
			// .NET: the hint names the tool and leaves the call out rather than get it wrong.
			Shell(ctx, "a basic grep pattern that .NET reads differently gets no call", "Bash",
				"grep 'Load\\|Save' src/App/Probe.cs",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files("]),
			
			// sed -n with a line range is a read of those lines.
			Shell(ctx, "sed -n of a line range is a read of those lines", "Bash",
				"sed -n '10,40p' src/App/Probe.cs",
				expected: ["roslyn_read_file(filePath: \"src/App/Probe.cs\", startLine: 10, endLine: 40)", "roslyn_get_file_outline"],
				absent:   ["roslyn_replace_in_code", "roslyn_search_files"]),
			
			// A chain of reads is the command agents gave as the reason for the shell: one command,
			// where the tools took a call per place (#649). The hint answers with the one call that
			// reads them all, and no longer with a call per command, which said the opposite.
			Shell(ctx, "a chain of reads is answered with one call for all of them", "Bash",
				"sed -n '10,40p' src/App/Probe.cs; head -n 20 src/App/Other.cs && cat src/App/Third.cs",
				expected: ["one call: roslyn_read_file(ranges: [{filePath: \"src/App/Probe.cs\", lines: \"10-40\"}, {filePath: \"src/App/Other.cs\", lines: \"1-20\"}, {filePath: \"src/App/Third.cs\"}])"],
				absent:   ["roslyn_read_file(filePath:", "For this command"]),
			
			// A chain that starts with a project file and goes on to C#: the one hint is worded for
			// C#, which names the tools for members, and its call still reads both files.
			Shell(ctx, "a chain of reads that starts with a project file is worded for C#", "Bash",
				"cat src/App/App.csproj; cat src/App/Probe.cs",
				expected: ["on .cs files", "roslyn_get_member_body", "one call: roslyn_read_file(ranges: [{filePath: \"src/App/App.csproj\"}, {filePath: \"src/App/Probe.cs\"}])"],
				absent:   ["on project and props files"]),
			
			// The version bump of the issue: sed -i on project files gets the project-file hint, which
			// names the XML check of the edit tool and the evaluated view of a property.
			Shell(ctx, "sed -i on project files gets the project-file hint", "Bash",
				"sed -i 's/<Version>1.0.0</<Version>1.1.0</' src/*/App.csproj",
				expected: ["project and props files", "roslyn_replace_in_file", "roslyn_get_project_info", "roslyn_edit_project"],
				absent:   ["roslyn_get_file_outline", "roslyn_replace_in_code", "semantically accurate"]),
			
			// xargs hands the listed files to grep, so the hint is the search's. Without xargs, a grep
			// after find filters the names, and the hint would be the listing's. No call, as for any
			// search handed its files down a pipe.
			Shell(ctx, "find piped into xargs grep is a search of the files found", "Bash",
				"find . -name '*.cs' -print0 | xargs -0 grep -l TODO",
				expected: ["roslyn_search_files"],
				absent:   ["roslyn_search_files(", "roslyn_list_files"]),
			
			Shell(ctx, "find by name is a listing", "Bash",
				"find src -name '*.cs' -type f",
				expected: ["roslyn_list_files(pattern: \"src/**/*.cs\")"],
				absent:   ["roslyn_search_files", "roslyn_read_file"]),
			
			// A build needs no file named; this is the one hint that names roslyn_build_project, beside
			// the diagnostics as the quicker check.
			Shell(ctx, "dotnet build gets the build hint", "Bash",
				"dotnet build -c Release 2>&1 | tail -20",
				expected: ["roslyn_build_project", "roslyn_get_diagnostics"],
				absent:   ["roslyn_search_files", "semantically accurate"]),
			
			// The most frequent command agents left the toolset for (#662), usually with its output
			// sent to a file: the redirection and the pipe change nothing about what is run.
			Shell(ctx, "dotnet test gets the test hint", "Bash",
				"dotnet test tests/Unit --filter FullyQualifiedName~Orders 2>&1 | tail -40",
				expected: ["roslyn_run_tests"],
				absent:   ["roslyn_build_project", "roslyn_search_files"]),
			
			// The output is searched for the package's path, which dotnet pack does not print for one
			// that is up to date (#699).
			Shell(ctx, "dotnet pack gets the pack hint", "Bash",
				"dotnet pack src/Lib/Lib.csproj -c Release -o artifacts | grep nupkg",
				expected: ["roslyn_pack_project"],
				absent:   ["roslyn_build_project", "roslyn_search_files"]),
			
			// Programs the parser did not know (#668): cut was seen on a C# file and got no hint at
			// all. It shows a part of each line, which no call says, so it gets the hint without one.
			Shell(ctx, "cut of a C# file gets the read hint, without a call", "Bash",
				"cut -c1-120 src/Foo.cs",
				expected: ["roslyn_read_file"],
				absent:   ["roslyn_read_file(filePath", "roslyn_search_files"]),
			
			// As the last stage, cut -c from the first character only bounds the length of a line, which
			// the tools do themselves: the read before it keeps its call.
			Shell(ctx, "a read piped into cut -c1-N keeps its call", "Bash",
				"cat src/Foo.cs | cut -c1-200",
				expected: ["roslyn_read_file(filePath: \"src/Foo.cs\")"],
				absent:   ["roslyn_search_files"]),
			
			// cut -f selects fields: what comes out is not the file's lines, and no call says it.
			Shell(ctx, "a read piped into cut -f gets no call", "Bash",
				"cat src/Foo.cs | cut -d, -f2",
				expected: ["roslyn_read_file"],
				absent:   ["roslyn_read_file(filePath"]),
			
			Shell(ctx, "wc -l of C# files gets the line count call", "Bash",
				"wc -l src/Foo.cs src/Bar.cs",
				expected: ["roslyn_get_line_count(filePaths: \"src/Foo.cs,src/Bar.cs\")"],
				absent:   ["roslyn_search_files"]),
			
			// The other in-place editor beside sed -i.
			Shell(ctx, "perl -pi -e on a C# file gets the edit hint", "Bash",
				"perl -pi -e 's/Foo/Bar/g' src/Foo.cs",
				expected: ["roslyn_replace_in_file", "roslyn_multi_edit"],
				absent:   ["roslyn_get_file_outline"]),
			
			Shell(ctx, "perl without -i on a C# file is a read", "Bash",
				"perl -ne 'print if /class/' src/Foo.cs",
				expected: ["roslyn_read_file"],
				absent:   ["roslyn_replace_in_code"]),
			
			// How a file is made from the shell: no program names the file, the redirection does.
			Shell(ctx, "a here-document redirected into a C# file gets the edit hint", "Bash",
				"cat > src/New.cs <<'EOF'\nclass New { }\nEOF",
				expected: ["writing with >", "roslyn_write_file"],
				absent:   ["roslyn_get_file_outline"]),
			
			Shell(ctx, "an append to a project file by redirection gets the project hint", "Bash",
				"echo '<Project />' >> Directory.Build.props",
				expected: ["writing with >", "roslyn_edit_project"],
				absent:   ["roslyn_get_file_outline"]),
			
			// A redirection that writes no C# or project file, and one of a file descriptor, change
			// nothing: the search keeps its call.
			Shell(ctx, "a search redirected into a text file keeps its call", "Bash",
				"grep -rn Foo --include=*.cs . > hits.txt 2>&1",
				expected: ["roslyn_search_files(pattern: \"Foo\", caseSensitive: true)"],
				absent:   ["writing with >"]),
			
			Shell(ctx, "dotnet add package gets the project edit hint", "Bash",
				"dotnet add src/App package Serilog --version 4.0.0",
				expected: ["roslyn_edit_project", "roslyn_restore_packages"],
				absent:   ["roslyn_search_files"]),
			
			Shell(ctx, "dotnet list package gets the project info hint", "Bash",
				"dotnet list package",
				expected: ["roslyn_get_project_info"],
				absent:   ["roslyn_edit_project"]),
			
			Shell(ctx, "dotnet msbuild -getProperty gets the project info hint", "Bash",
				"dotnet msbuild src/App/App.csproj -getProperty:TargetFramework",
				expected: ["roslyn_get_project_info with properties"],
				absent:   ["roslyn_edit_project"]),
			
			Shell(ctx, "dotnet msbuild -getItem gets the project info hint", "Bash",
				"dotnet msbuild src/App/App.csproj -getItem:PackageReference",
				expected: ["roslyn_get_project_info with properties", "evaluatedItems"],
				absent:   ["roslyn_edit_project"]),
			
			// What is outdated is asked of the feeds, which no tool here does.
			PassThrough(ctx, "dotnet list package --outdated passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "dotnet list package --outdated" } }),
			
			PassThrough(ctx, "a redirection into a Markdown file passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "echo done > notes.md" } }),
			
			// A copy written outside the workspace is no edit the write tools are for: the redirection
			// changes nothing, and the read keeps the call it had.
			Shell(ctx, "a read redirected into a scratch C# file outside the workspace keeps its call", "Bash",
				"sed -n '10,40p' src/Foo.cs > /tmp/part.cs",
				expected: ["roslyn_read_file(filePath: \"src/Foo.cs\", startLine: 10, endLine: 40)"],
				absent:   ["writing with >"]),
			
			// An absolute path is how agents name a file of the workspace too: only a temporary
			// directory makes a redirection's target a scratch copy.
			Shell(ctx, "a here-document redirected into a C# file by an absolute path gets the edit hint", "Bash",
				"cat > /home/dev/proj/src/New.cs <<'EOF'\nclass New { }\nEOF",
				expected: ["writing with >", "roslyn_write_file"],
				absent:   ["roslyn_get_file_outline"]),
			
			Shell(ctx, "wc -l over a glob names the line count tool, without a call", "Bash",
				"wc -l src/*.cs",
				expected: ["roslyn_get_line_count"],
				absent:   ["roslyn_get_line_count(filePaths", "roslyn_read_file"]),
			
			// A script may do anything with the files it is given: only a one-liner is a read of them.
			PassThrough(ctx, "perl with a script file passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "perl tools/gen.pl src/Foo.cs" } }),
			
			// add and remove count only as the word behind package, not as what is searched for.
			PassThrough(ctx, "dotnet package search remove passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "dotnet package search remove" } }),
			
			// With --log the hook's entry says what the hint was and what the command ran (#668): the
			// kind, whether a call came with it, the programs, the ones the parser does not know that
			// were given a C# file (the gaps), and the session. Never an argument: the pattern and
			// the path of this command must not be in the entry.
			new("hook: --log says the hint's kind, the programs and the session, and no argument", async () => {
				
				var directory = Path.Combine(TestFixtures.TempRoot, "hook-log." + Guid.NewGuid().ToString("N"));
				
				Directory.CreateDirectory(directory);
				
				try {
					
					var session = Guid.NewGuid().ToString();
					
					async Task<string?> EntryOf(string id, string command)
					{
						await RunHookAsync(ctx,
							new { hook_event_name = "PreToolUse", session_id = id, tool_name = "Bash", tool_input = new { command } },
							heartbeatDirectory: null, logPath: Path.Combine(directory, "hook.log"));
						
						return Directory.GetFiles(directory).SelectMany(File.ReadAllLines).FirstOrDefault(line => line.Contains("\"HOOK\"", StringComparison.Ordinal) && line.Contains(id, StringComparison.Ordinal));
					}
					
					// "case" as an argument begins no case statement, in which nothing would be named.
					var entry = await EntryOf(session, "echo case; grep -rn SecretPattern --include=*.cs . | cut -c1-200; frobnicate private/Thing.cs");
					
					if(entry is null)
						return (false, $"FAIL  (no HOOK entry in {directory}: [{string.Join(", ", Directory.GetFiles(directory).Select(Path.GetFileName))}])");
					
					// The places where a word that is no program stood at the start of what the parser
					// takes for a command: an array's elements, the value of an option of sudo or env
					// the parser does not know, the file dotnet is given, a quoted argument inside
					// parentheses, a hash key, the bare words of an array on one line and on several, the
					// word behind sudo -n, a pattern of a case statement. None may be named. Two
					// reads are one hint, and so one kind.
					var other  = Guid.NewGuid().ToString();
					var tricky = await EntryOf(other, "files=(private/Thing.cs other.cs); sudo --user deploy cat src/Foo.cs; dotnet Acme.Tool.dll; x.IndexOf(\"SecretPattern\"); env -C src/AcmePayroll dotnet build; hashkey = 1; names=(AlphaWord BetaWord)\nmore=(\n  DeltaWord\n  EpsilonWord\n)\nsudo -n grep GammaWord src/Foo.cs\ncase $x in\n hidden) echo hi;;\nesac; cat src/A.cs; cat src/B.cs");
					
					if(tricky is null || new[] { "thing", "deploy", "acme", "secretpattern", "hidden", "hashkey", "alphaword", "betaword", "gammaword", "deltaword", "epsilonword", "read+read" }.FirstOrDefault(word => tricky.Contains(word, StringComparison.OrdinalIgnoreCase)) is not null
						|| !tricky.Contains("kind: read; call", StringComparison.Ordinal) || !tricky.Contains("cat", StringComparison.Ordinal))
						
						return (false, $"FAIL  (an argument in the entry, or no entry: {tricky})");
					
					var detail = JsonNode.Parse(entry)?["detail"]?.GetValue<string>() ?? "";
					var pass   = detail.StartsWith("allow + guidance", StringComparison.Ordinal)
						&& detail.Contains("kind: search; call", StringComparison.Ordinal)
						&& detail.Contains("programs: echo, grep, cut, frobnicate", StringComparison.Ordinal)
						&& detail.Contains("unknown: frobnicate", StringComparison.Ordinal)
						&& detail.Contains($"session: {session}", StringComparison.Ordinal)
						&& detail.Contains("server: ", StringComparison.Ordinal)
						&& !entry.Contains("SecretPattern", StringComparison.Ordinal)
						&& !entry.Contains("Thing.cs", StringComparison.Ordinal);
					
					return pass ? (true, "PASS") : (false, $"FAIL  (entry: {entry})");
				}
				finally {
					TestFixtures.DeleteTree(directory);
				}
			}),
			
			Hint(ctx, "Copilot powershell dotnet restore gets the restore hint, after the tool ran",
				new { toolName = "powershell", toolArgs = new { command = "dotnet restore" }, toolResult = new { resultType = "success", textResultForLlm = "Restored." } },
				claudeFormat: false,
				expected: ["roslyn_restore_packages"],
				absent:   ["roslyn_search_files"]),
			
			// Copilot CLI documents its tool arguments as of no fixed type, and its one example sends
			// them as a JSON string. Read only as an object, every Copilot hint was silent.
			Hint(ctx, "Copilot arguments sent as a JSON string are read",
				new { toolName = "bash", toolArgs = "{\"command\":\"grep -rn Foo --include=*.cs .\"}", toolResult = new { resultType = "success", textResultForLlm = "" } },
				claudeFormat: false,
				expected: ["roslyn_search_files(pattern: \"Foo\", caseSensitive: true)"],
				absent:   ["roslyn_read_file"]),
			
			Hint(ctx, "Copilot bash cat of a C# file gets the read call, after the tool ran",
				new { toolName = "bash", toolArgs = new { command = "cat src/Foo.cs" }, toolResult = new { resultType = "success", textResultForLlm = "class Foo { }" } },
				claudeFormat: false,
				expected: ["roslyn_read_file(filePath: \"src/Foo.cs\")"],
				absent:   ["roslyn_search_files"]),
			
			// Silence when in doubt: no C# or MSBuild file named, no tool to name, a file named only
			// as text of another program, a write by redirection, and a here-document whose lines
			// look like a command.
			PassThrough(ctx, "a grep over a log passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "grep ERROR logs/server.log | tail -5" } }),
			
			PassThrough(ctx, "dotnet publish passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "dotnet publish -c Release" } }),
			
			PassThrough(ctx, "a C# file in a commit message passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "git commit -m \"Rename Foo.cs\"" } }),
			
			PassThrough(ctx, "a here-document that holds a grep passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = "cat <<'EOF' > notes.md\ngrep Foo src/A.cs\nEOF" } }),
			
			// A killed server never removes its heartbeat, and they were kept for ninety days: forty
			// dead ones stood beside one live one. A server that starts now removes those older
			// than an hour. The harness's server has started by the time any test runs; its own
			// heartbeat must be there, and the dead one gone.
			new("hook: a heartbeat left by a dead server is removed when a server starts", () => {
				
				var directory = Environment.GetEnvironmentVariable("ROSLYNMCP_HEARTBEAT_PATH") ?? "";
				var left      = Directory.Exists(directory) ? Directory.GetFiles(directory, "heartbeat.*").Select(Path.GetFileName).ToArray() : [];
				
				return Task.FromResult(left.Length > 0 && !left.Contains(DeadHeartbeat)
					? (true, "PASS")
					: (false, $"FAIL  (heartbeats in {directory}: [{string.Join(", ", left)}])"));
			}),
			
			// The server's directory holds the session's: the usual case, a session somewhere in
			// the repository the server was started on.
			Served(ctx, "a server whose root holds the session's directory counts",
				serverRoot: Path.Combine(TestFixtures.TempRoot, "hook-repo"), sessionDirectory: Path.Combine(TestFixtures.TempRoot, "hook-repo", "src", "App"), hinted: true),
			
			// The other way round: the session is at the repository's root, the server was started
			// on one of its folders.
			Served(ctx, "a server whose root is inside the session's directory counts",
				serverRoot: Path.Combine(TestFixtures.TempRoot, "hook-repo", "src"), sessionDirectory: Path.Combine(TestFixtures.TempRoot, "hook-repo"), hinted: true),
			
			// What the issue is about: a server of another project. Its name starts like the
			// session's directory, so a comparison of the text alone would take it for a parent.
			Served(ctx, "a server of another project does not count",
				serverRoot: Path.Combine(TestFixtures.TempRoot, "hook-repo"), sessionDirectory: Path.Combine(TestFixtures.TempRoot, "hook-repo-other"), hinted: false),
			
			// A heartbeat without a directory is a server from before #310. It says nothing about
			// where it serves, so it counts, as every heartbeat did.
			Served(ctx, "a heartbeat without a directory counts for every session",
				serverRoot: null, sessionDirectory: Path.Combine(TestFixtures.TempRoot, "hook-repo-other"), hinted: true),
			
			// Only the field that names a tool's target counts (#599). Every string argument used to,
			// so an edit of a Markdown file whose new text ended in ".cs", or held "**/*.cs", drew
			// the C# edit hint: the two shapes an agent's own notes about C# drew it with.
			PassThrough(ctx, "an edit of a Markdown file whose new text ends in .cs passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = "notes.md", old_string = "see", new_string = "see src/Foo.cs" } }),
			
			PassThrough(ctx, "a write of a Markdown file that mentions **/*.cs passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Write", tool_input = new { file_path = "notes.md", content = "Glob `**/*.cs` lists them." } }),
			
			// A search's pattern is not its target either: a regex that ends in ".cs" searches the
			// files the glob names, here Markdown.
			PassThrough(ctx, "a Grep of Markdown files for a .cs name passes through",
				new { hook_event_name = "PreToolUse", tool_name = "Grep", tool_input = new { pattern = "Foo.cs", glob = "*.md" } }),
			
			// The usual way to limit Grep to C#, and the one its own description names.
			Hint(ctx, "Claude Code Grep with type cs suggests the search tools",
				new { hook_event_name = "PreToolUse", tool_name = "Grep", tool_input = new { pattern = "TODO", type = "cs" } },
				claudeFormat: true,
				expected: ["roslyn_search_files", "roslyn_semantic_search"],
				absent:   ["roslyn_read_file", "roslyn_replace_in_code"]),
			
			// A project file read with the built-in tool gets the hint the shell's read of it has had
			// since #553, not the C# read tools, which do not read a project's properties.
			Hint(ctx, "Claude Code Read of a project file suggests the project tools",
				new { hook_event_name = "PreToolUse", tool_name = "Read", tool_input = new { file_path = "src/App/App.csproj" } },
				claudeFormat: true,
				expected: ["roslyn_get_project_info", "roslyn_replace_in_file"],
				absent:   ["roslyn_get_file_outline", "roslyn_get_member_body"]),
			
			// The hint once in full, then short (#599): the edit hint is ninety words, and given on
			// every edit it went unread. Both say how to load the tools, since a session keeps its
			// id through /compact and the agent then sees short ones only; a second session starts over.
			new("hook: the first hint of a session is full, the next of its kind short", async () => {
				
				var session = Guid.NewGuid().ToString();
				var edit    = new { hook_event_name = "PreToolUse", session_id = session, tool_name = "Edit", tool_input = new { file_path = "src/Foo.cs", old_string = "a", new_string = "b" } };
				var other   = new { hook_event_name = "PreToolUse", session_id = Guid.NewGuid().ToString(), tool_name = "Edit", tool_input = new { file_path = "src/Foo.cs", old_string = "a", new_string = "b" } };
				
				string? HintOf(JsonNode? output) => output?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>();
				
				var first  = HintOf(await RunHookAsync(ctx, edit));
				var second = HintOf(await RunHookAsync(ctx, edit));
				var fresh  = HintOf(await RunHookAsync(ctx, other));
				
				bool Full(string? hint)  => hint is not null && hint.Contains("roslyn_preview_code_fix") && hint.Contains("ToolSearch");
				// The short form keeps roslyn_write_file: a Write that creates a file comes after an
				// edit in most sessions, and none of the other edit tools creates one.
				bool Short(string? hint) => hint is not null && hint.Contains("roslyn_replace_in_file") && hint.Contains("roslyn_write_file") && !hint.Contains("roslyn_preview_code_fix") && hint.Contains("ToolSearch");
				
				return Full(first) && Short(second) && Full(fresh)
					? (true, "PASS")
					: (false, $"FAIL  (first: {first}; second: {second}; another session: {fresh})");
			}),
			
			// The hint names the tools as Claude Code calls them (#599): mcp__<key>__roslyn_…, with the
			// key the server is configured under. The user's config, a local one for the project
			// directory, which comes first, and a project's .mcp.json; an entry is known by its key
			// or by a command that runs the tool, and another server's entry beside it is not taken.
			Keyed(ctx, "the user's config names the server", (config, _) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"),
					"""{"mcpServers":{"other":{"command":"node","args":["server.js"]},"My.Roslyn":{"command":"C:\\tools\\madq-roslynmcp.exe","args":[]}}}"""),
				expected: "mcp__My_Roslyn__"),
			
			Keyed(ctx, "a local entry for the project comes before the user's", (config, session) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"), new JsonObject {
					["mcpServers"] = new JsonObject { ["MadQ.RoslynMcp"] = new JsonObject { ["command"] = "madq-roslynmcp" } },
					["projects"]   = new JsonObject { [session.Replace('\\', '/')] = new JsonObject { ["mcpServers"] = new JsonObject { ["local roslyn"] = new JsonObject { ["command"] = "pwsh", ["args"] = new JsonArray("-File", "scripts/Start-RoslynMcp.ps1") } } } },
				}.ToJsonString()),
				expected: "mcp__local_roslyn__"),
			
			Keyed(ctx, "a project's .mcp.json names the server", (_, session) =>
				File.WriteAllText(Path.Combine(session, ".mcp.json"),
					"""{"mcpServers":{"roslyn-dev":{"command":"C:\\Users\\me\\AppData\\Local\\RoslynMcp\\dev\\host\\RoslynMcp.DevHost.exe"}}}"""),
				expected: "mcp__roslyn-dev__"),
			
			// A server the project's settings disable is not connected, and a key for it names tools
			// the agent cannot load: the .mcp.json entry the user declined is passed over for the
			// user's own entry.
			Keyed(ctx, "a .mcp.json entry the project disabled is passed over", (config, session) => {
				
				File.WriteAllText(Path.Combine(session, ".mcp.json"), """{"mcpServers":{"declined":{"command":"madq-roslynmcp"}}}""");
				File.WriteAllText(Path.Combine(config, ".claude.json"), new JsonObject {
					["mcpServers"] = new JsonObject { ["MadQ.RoslynMcp"] = new JsonObject { ["command"] = "madq-roslynmcp" } },
					["projects"]   = new JsonObject { [session.Replace('\\', '/')] = new JsonObject { ["disabledMcpjsonServers"] = new JsonArray("declined") } },
				}.ToJsonString());
			},
				expected: "mcp__MadQ_RoslynMcp__"),
			
			// A declined .mcp.json entry is kept in the project's settings files as well, here the
			// local one, which is not committed: the entry is passed over as one ~/.claude.json declines.
			Keyed(ctx, "a .mcp.json entry the project's local settings decline is passed over", (config, session) => {
				
				File.WriteAllText(Path.Combine(session, ".mcp.json"), """{"mcpServers":{"declined":{"command":"madq-roslynmcp"}}}""");
				Directory.CreateDirectory(Path.Combine(session, ".claude"));
				File.WriteAllText(Path.Combine(session, ".claude", "settings.local.json"), """{"disabledMcpjsonServers":["declined"]}""");
				File.WriteAllText(Path.Combine(config, ".claude.json"), """{"mcpServers":{"MadQ.RoslynMcp":{"command":"madq-roslynmcp"}}}""");
			},
				expected: "mcp__MadQ_RoslynMcp__"),
			
			// An entry is this server by the program it starts, never by text in an argument: a
			// filesystem server listed first and given a directory named after the tool is not it.
			Keyed(ctx, "a server given a directory named after the tool is not taken for it", (config, _) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"),
					"""{"mcpServers":{"filesystem":{"command":"npx","args":["-y","@modelcontextprotocol/server-filesystem","/work/madq-roslynmcp"]},"roslyn":{"command":"dotnet","args":["tool","run","madq-roslynmcp"]}}}"""),
				expected: "mcp__roslyn__"),
			
			// The development host on Linux and macOS is a file without an extension: a reading of the
			// name that takes ".DevHost" for one missed it, and a Windows path is read the same on
			// every system.
			Keyed(ctx, "the development host without an extension names its server", (config, _) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"),
					"""{"mcpServers":{"dev":{"command":"/home/me/.local/share/RoslynMcp/dev/host/RoslynMcp.DevHost"}}}"""),
				expected: "mcp__dev__"),
			
			// A local entry for a directory above the session's repository belongs to the project that
			// contains it, a session of which this is not: the search for one ends at the repository's
			// root, and the user's own entry is the one found.
			Keyed(ctx, "a local entry above the session's repository is not taken", (config, session) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"), new JsonObject {
					["mcpServers"] = new JsonObject { ["MadQ.RoslynMcp"] = new JsonObject { ["command"] = "madq-roslynmcp" } },
					["projects"]   = new JsonObject { [Path.GetDirectoryName(session)!.Replace('\\', '/')] = new JsonObject { ["mcpServers"] = new JsonObject { ["outer"] = new JsonObject { ["command"] = "madq-roslynmcp" } } } },
				}.ToJsonString()),
				expected: "mcp__MadQ_RoslynMcp__"),
			
			// Claude Code takes the first scope's entry for a key: a local server under the key the
			// user's RoslynMcp entry has is what that key's tools are, so the key is not RoslynMcp's.
			Keyed(ctx, "a key a scope before holds for another server is not taken", (config, session) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"), new JsonObject {
					["mcpServers"] = new JsonObject { ["shared"] = new JsonObject { ["command"] = "madq-roslynmcp" } },
					["projects"]   = new JsonObject { [session.Replace('\\', '/')] = new JsonObject { ["mcpServers"] = new JsonObject { ["shared"] = new JsonObject { ["command"] = "node", ["args"] = new JsonArray("other.js") } } } },
				}.ToJsonString()),
				expected: null),
			
			// A shell hint fills in a call with the command's own arguments, and the file it searches
			// has a name that looks like a tool's: the load line names the tools the hint suggests.
			Keyed(ctx, "a tool-like file name in a shell command is not loaded as a tool", (config, _) =>
				File.WriteAllText(Path.Combine(config, ".claude.json"), """{"mcpServers":{"MadQ.RoslynMcp":{"command":"madq-roslynmcp"}}}"""),
				expected: "mcp__MadQ_RoslynMcp__",
				command: "grep -n Foo roslyn_example.cs"),
			
			// No entry found: the hint says that a load comes first, and names no key it made up.
			Keyed(ctx, "without an entry the hint says to load the tools", (_, _) => { }, expected: null),
			
			// Every tool the read hint names loads upfront (#631), so under the server's entry the
			// hint has no line that loads them. An entry with "alwaysLoad": false defers them all, and
			// without an entry the hook cannot know: both keep the line.
			new("hook: a read hint has no load line where the server's entry loads its tools upfront", async () => {
				
				var hint = await ReadHintAsync(ctx, """{"mcpServers":{"MadQ.RoslynMcp":{"command":"madq-roslynmcp"}}}""");
				
				return hint.Contains("roslyn_read_file") && !hint.Contains("ToolSearch") ? (true, "PASS") : (false, $"FAIL  (hint: {hint})");
			}),
			
			new("hook: an entry with alwaysLoad false keeps the load line for the upfront tools", async () => {
				
				var hint = await ReadHintAsync(ctx, """{"mcpServers":{"MadQ.RoslynMcp":{"command":"madq-roslynmcp","alwaysLoad":false}}}""");
				
				return hint.Contains("ToolSearch(\"select:mcp__MadQ_RoslynMcp__roslyn_") && hint.Contains("mcp__MadQ_RoslynMcp__roslyn_read_file")
					? (true, "PASS")
					: (false, $"FAIL  (hint: {hint})");
			}),
			
			new("hook: without an entry a read hint keeps the line that says to load the tools", async () => {
				
				var hint = await ReadHintAsync(ctx, null);
				
				return hint.Contains("load them with ToolSearch first") ? (true, "PASS") : (false, $"FAIL  (hint: {hint})");
			}),
			
			// Failing open stays right; the reason goes to stderr, where whoever looks into a silent
			// hook finds it.
			new("hook: input that is not JSON is answered {} with the reason on stderr", async () => {
				
				var stderr = new StringBuilder();
				var output = await RunHookAsync(ctx, "{ not json", null, stderr: stderr);
				
				return output is JsonObject { Count: 0 } && stderr.ToString().Contains("not JSON")
					? (true, "PASS")
					: (false, $"FAIL  (output: {output?.ToJsonString() ?? "unparseable"}; stderr: {stderr})");
			}),
		};
		
		// A scratch file outside the session (#676): decompiled source in a temporary directory got
		// the read hint, and the call it named was refused, since the file is outside the workspace.
		// The directory is named tmp by the test itself: the system's temporary directory has no
		// such part on macOS. What must keep its hint is the other half: a session that itself
		// works in a temporary directory, as every fixture of this harness does, and a command
		// that names a file of the session beside the scratch one.
		tests.Add(new("hook: a scratch file outside the session gets no hint, a session in a temporary directory keeps its hints", async () => {
			
			var root       = Path.Combine(TestFixtures.TempRoot, $"hook-scratch.{Guid.NewGuid():N}");
			var heartbeats = Path.Combine(root, "heartbeats");
			var session    = Path.Combine(root, "repo");
			var inTemp     = Path.Combine(root, "tmp", "repo");
			var scratch    = Path.Combine(root, "tmp", "Decompiled.cs").Replace('\\', '/');
			var own        = Path.Combine(inTemp, "src", "Foo.cs").Replace('\\', '/');
			
			Directory.CreateDirectory(heartbeats);
			
			try {
				
				async Task<bool> Hinted(string cwd, string toolName, object input)
				{
					File.WriteAllText(Path.Combine(heartbeats, "heartbeat.4194304"), $"4194304\n{cwd}");
					
					var output = await RunHookAsync(ctx,
						new { hook_event_name = "PreToolUse", cwd, session_id = Guid.NewGuid().ToString(), tool_name = toolName, tool_input = input },
						heartbeats);
					
					return output?["hookSpecificOutput"]?["additionalContext"] is not null;
				}
				
				var read    = await Hinted(session, "Read", new { file_path = scratch });
				var shell   = await Hinted(session, "Bash", new { command = $"cat {scratch} | head -40" });
				var search  = await Hinted(session, "Bash", new { command = $"grep -n Foo {scratch}" });
				var mixed   = await Hinted(session, "Bash", new { command = $"cat {scratch} src/Foo.cs" });
				var ownRead = await Hinted(inTemp, "Read", new { file_path = own });
				var ownCat  = await Hinted(inTemp, "Bash", new { command = $"cat {own}" });
				
				if(read || shell || search || !mixed || !ownRead || !ownCat)
					
					return (false, $"FAIL  (hinted: scratch Read {read}, cat {shell}, grep {search} (all expected false); scratch beside a session file {mixed}, Read in a session under tmp {ownRead}, cat there {ownCat} (all expected true))");
				
				// The other ways a command names a scratch place: a directory that is searched or
				// listed, with the kind of file said by a pattern beside it, and the temporary
				// directory's variable.
				var scratchDirectory = Path.Combine(root, "tmp", "decompiled").Replace('\\', '/');
				var quiet            = new List<string>();
				
				foreach(var command in new[] {
					$"sed -n '1,40p' {scratch}",
					$"grep -rn Foo --include='*.cs' {scratchDirectory}",
					$"rg Foo -t cs {scratchDirectory}",
					$"find {scratchDirectory} -name '*.cs'",
					"cat $TMPDIR/hook-scratch-elsewhere/Foo.cs",
				})
					if(await Hinted(session, "Bash", new { command }))
						quiet.Add(command);
				
				// What is the session's own, or cannot be placed, keeps its hint: a directory of the
				// session searched beside the scratch file, a variable that is no temporary
				// directory's, and the temporary directory's variable where the session works there.
				var kept     = new List<string>();
				var fromTemp = Path.GetRelativePath(Path.GetTempPath(), own).Replace('\\', '/');
				
				foreach(var (cwd, command) in new[] {
					(session, $"grep -n Foo {scratch} src/"),
					(session, "cat $PWD/src/temp/Foo.cs"),
					// A file of the session named without a directory, beside a scratch file of
					// another kind, and the session's directory searched beside a scratch one.
					(session, $"cat {Path.ChangeExtension(scratch, ".txt")} Foo.cs"),
					(session, $"grep -rn Foo --include='*.cs' . {scratchDirectory}"),
					// A script's own variable is no temporary directory.
					(session, "cat $tmp/Foo.cs"),
					(inTemp,  fromTemp.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(fromTemp) ? $"cat {own}" : $"cat $TMPDIR/{fromTemp}"),
				})
					if(!await Hinted(cwd, "Bash", new { command }))
						kept.Add(command);
				
				return quiet.Count == 0 && kept.Count == 0
					? (true, "PASS")
					: (false, $"FAIL  (hinted for scratch: [{string.Join("; ", quiet)}]; no hint for the session's own: [{string.Join("; ", kept)}])");
			}
			finally {
				Directory.Delete(root, recursive: true);
			}
		}));
		
		return new TestGroup($"Hook Hint ({tests.Count} tests)", tests);
	}
	
	/// <summary>
	///     One hook run against a heartbeat directory that holds a single fresh heartbeat, of a
	///     server on <paramref name="serverRoot"/> (none: the heartbeat of a server from before
	///     #310, a PID alone), for a Claude Code <c>Read</c> of a C# file in a session working in
	///     <paramref name="sessionDirectory"/>. The directories need not exist: the hook compares
	///     paths. The PID is no process's; the hook reads the file's time, not the process.
	/// </summary>
	static TestCase Served(TestContext ctx, string name, string? serverRoot, string sessionDirectory, bool hinted)
		=> new($"hook: {name}", async () => {
			
			var heartbeats = Path.Combine(TestFixtures.TempRoot, $"hook-heartbeat.{Guid.NewGuid():N}");
			
			Directory.CreateDirectory(heartbeats);
			
			try {
				
				File.WriteAllText(Path.Combine(heartbeats, "heartbeat.4194304"), serverRoot is null ? "4194304" : $"4194304\n{serverRoot}");
				
				var output = await RunHookAsync(ctx,
					new { hook_event_name = "PreToolUse", cwd = sessionDirectory, tool_name = "Read", tool_input = new { file_path = "src/Foo.cs" } },
					heartbeats);
				
				var gotHint = output?["hookSpecificOutput"]?["additionalContext"] is not null;
				
				return gotHint == hinted && (hinted || output is JsonObject { Count: 0 })
					? (true, "PASS")
					: (false, $"FAIL  (expected {(hinted ? "a hint" : "{}")}, got: {output?.ToJsonString() ?? "unparseable output"})");
			}
			finally {
				Directory.Delete(heartbeats, recursive: true);
			}
		})
	;
	
	/// <summary>
	///     A Claude Code <c>Grep</c> over C# files in a session of its own directory, with a heartbeat
	///     of a server on that directory and a Claude Code config directory, both of the test's own,
	///     which <paramref name="arrange"/> fills (it gets the config directory and the session's).
	///     The hint must carry the line that loads the search tools under <paramref name="expected"/>,
	///     the prefix of the server's tools, or, when that is null, the line without a key. A search
	///     and not a read: every read tool the hint names loads upfront (#631), and a hint that names
	///     only such tools has no load line. roslyn_search_files loads upfront too and is not in it.
	/// </summary>
	static TestCase Keyed(TestContext ctx, string name, Action<string, string> arrange, string? expected, string? command = null)
		=> new($"hook: {name}", async () => {
			
			var root       = Path.Combine(TestFixtures.TempRoot, $"hook-key.{Guid.NewGuid():N}");
			var heartbeats = Path.Combine(root, "heartbeats");
			var config     = Path.Combine(root, "claude");
			var session    = Path.Combine(root, "repo");
			
			Directory.CreateDirectory(heartbeats);
			Directory.CreateDirectory(config);
			
			// The session is a repository's root, where the search for a .mcp.json ends: one above
			// the temporary directory is no business of the test's.
			Directory.CreateDirectory(Path.Combine(session, ".git"));
			
			try {
				
				File.WriteAllText(Path.Combine(heartbeats, "heartbeat.4194304"), $"4194304\n{session}");
				arrange(config, session);
				
				object hookEvent = command is null
					? new { hook_event_name = "PreToolUse", cwd = session, session_id = Guid.NewGuid().ToString(), tool_name = "Grep", tool_input = (object) new { pattern = "Foo", glob = "*.cs" } }
					: new { hook_event_name = "PreToolUse", cwd = session, session_id = Guid.NewGuid().ToString(), tool_name = "Bash", tool_input = (object) new { command } };
				
				var output = await RunHookAsync(ctx, hookEvent, heartbeats, config);
				
				var hint = output?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? "";
				
				var ok = expected is null
					? hint.Contains("load them with ToolSearch first") && !hint.Contains("mcp__")
					: hint.Contains($"ToolSearch(\"select:{expected}roslyn_semantic_search,") && hint.Contains($"{expected}roslyn_find_references")
						&& !hint.Contains($"{expected}roslyn_search_files")
						// A name in the command's own arguments is no tool.
						&& !hint.Contains($"{expected}roslyn_example");
				
				return ok ? (true, "PASS") : (false, $"FAIL  (hint: {hint})");
			}
			finally {
				Directory.Delete(root, recursive: true);
			}
		})
	;
	
	/// <summary>
	///     The hint for a Claude Code <c>Read</c> of a C# file in a session of its own directory, with
	///     a heartbeat of a server on that directory and <paramref name="claudeJson"/> as the user's
	///     <c>.claude.json</c> (none when null). The setup of <see cref="Keyed"/>, for the read hint,
	///     whose tools all load upfront (#631).
	/// </summary>
	static async Task<string> ReadHintAsync(TestContext ctx, string? claudeJson)
	{
		var root       = Path.Combine(TestFixtures.TempRoot, $"hook-upfront.{Guid.NewGuid():N}");
		var heartbeats = Path.Combine(root, "heartbeats");
		var config     = Path.Combine(root, "claude");
		var session    = Path.Combine(root, "repo");
		
		Directory.CreateDirectory(heartbeats);
		Directory.CreateDirectory(config);
		Directory.CreateDirectory(Path.Combine(session, ".git"));
		
		try {
			
			File.WriteAllText(Path.Combine(heartbeats, "heartbeat.4194304"), $"4194304\n{session}");
			
			if(claudeJson is not null)
				File.WriteAllText(Path.Combine(config, ".claude.json"), claudeJson);
			
			var output = await RunHookAsync(ctx,
				new { hook_event_name = "PreToolUse", cwd = session, session_id = Guid.NewGuid().ToString(), tool_name = "Read", tool_input = new { file_path = "src/Foo.cs" } },
				heartbeats, config);
			
			return output?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? "(no hint)";
		}
		finally {
			Directory.Delete(root, recursive: true);
		}
	}
	

	static TestCase Hint(TestContext ctx, string name, object hookEvent, bool claudeFormat, string[] expected, string[] absent)
		=> new($"hook: {name}", async () => {
			
			var output = await RunHookAsync(ctx, hookEvent);
			
			// Claude Code reads the hint under hookSpecificOutput and must not be handed a
			// permission decision — "allow" there would skip the user's permission prompt.
			var hint = claudeFormat
				? output?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>()
				: output?["additionalContext"]?.GetValue<string>()
			;
			
			if(hint is null)
				
				return (false, $"FAIL  (no hint in: {output?.ToJsonString() ?? "unparseable output"})");
			
			if(claudeFormat && (output?["hookSpecificOutput"]?["hookEventName"]?.GetValue<string>() != "PreToolUse"
				|| output["permissionDecision"] is not null
				|| output["hookSpecificOutput"]?["permissionDecision"] is not null))
				
				return (false, $"FAIL  (wrong Claude Code envelope: {output?.ToJsonString()})");
			
			// Copilot is handed the hint and nothing beside it: no permission decision either.
			if(!claudeFormat && output is JsonObject { Count: not 1 })
				
				return (false, $"FAIL  (more than the hint in Copilot's answer: {output.ToJsonString()})");
			
			var missing  = expected.Where(tool => !hint.Contains(tool)).ToArray();
			// A tool a test expects is not unwanted: the build hint is the one that names a build.
			var unwanted = absent.Concat(neverSuggested.Except(expected)).Where(hint.Contains).ToArray();
			
			if(missing.Any() || unwanted.Any() || hint.Contains('\n'))
				
				return (false, $"FAIL  (missing: [{string.Join(", ", missing)}], unwanted: [{string.Join(", ", unwanted)}], multi-line: {hint.Contains('\n')})");
			
			return (true, "PASS");
		})
	;
	
	static TestCase PassThrough(TestContext ctx, string name, object hookEvent)
		=> new($"hook: {name}", async () => {
			
			var output = await RunHookAsync(ctx, hookEvent);
			
			return output is JsonObject { Count: 0 }
				? (true,  "PASS")
				: (false, $"FAIL  (expected {{}}, got: {output?.ToJsonString() ?? "unparseable output"})");
		})
	;

	/// <summary>A Claude Code shell command: <see cref="Hint"/> for a <c>Bash</c> or <c>PowerShell</c> event.</summary>
	static TestCase Shell(TestContext ctx, string name, string tool, string command, string[] expected, string[] absent)
		=> Hint(ctx, $"{tool}: {name}", new { hook_event_name = "PreToolUse", tool_name = tool, tool_input = new { command } }, claudeFormat: true, expected, absent)
	;
	
	/// <summary>
	///     Runs <c>hook</c> on the already-built server (<c>--no-build</c>), feeds it one event on
	///     stdin, and parses the last non-empty line of stdout — <c>dotnet run</c> may print above
	///     it. Returns null when the process prints nothing parseable or does not exit in time.
	/// </summary>
	static Task<JsonNode?> RunHookAsync(TestContext ctx, object hookEvent) => RunHookAsync(ctx, hookEvent, null);
	
	/// <inheritdoc cref="RunHookAsync(TestContext, object)"/>
	/// <param name="hookEvent">The event, serialized; a string is written as it is, for input that is no event.</param>
	/// <param name="heartbeatDirectory">The heartbeat directory the hook reads, or null for the harness's own, where its server's heartbeat is.</param>
	/// <param name="claudeConfigDirectory">
	///     Where the hook looks for Claude Code's config (<c>CLAUDE_CONFIG_DIR</c>), to find the key the
	///     server is configured under. By default a directory that does not exist: the developer's own
	///     config would put the key of their server into the hints, and a test would pass or fail on it.
	/// </param>
	/// <param name="stderr">Collects what the hook writes to stderr, when given.</param>
	/// <param name="logPath">When given, the hook is run with <c>--log</c> and writes its entry to a log of this path (the process id goes into the name).</param>
	static async Task<JsonNode?> RunHookAsync(TestContext ctx, object hookEvent, string? heartbeatDirectory, string? claudeConfigDirectory = null, StringBuilder? stderr = null, string? logPath = null)
	{
		var psi = new ProcessStartInfo("dotnet")
		{
			
			Arguments              = $"run --no-build --no-launch-profile --project \"{ctx.ServerProj}\" -f net10.0 -- hook{(logPath is null ? "" : " --log")}",
			WorkingDirectory       = TestFixtures.TempRoot,
			RedirectStandardInput  = true,
			RedirectStandardOutput = true,
			RedirectStandardError  = true,
			UseShellExecute        = false,
			StandardOutputEncoding = Encoding.UTF8,
		};
		
		if(heartbeatDirectory is not null)
			psi.Environment["ROSLYNMCP_HEARTBEAT_PATH"] = heartbeatDirectory;
		
		// Where the hook's own log entry goes when it is asked for one (--log).
		if(logPath is not null)
			psi.Environment["ROSLYNMCP_LOG_PATH"] = logPath;
		
		psi.Environment["CLAUDE_CONFIG_DIR"] = claudeConfigDirectory ?? Path.Combine(TestFixtures.TempRoot, "hook-no-claude-config");
		
		using var process = Process.Start(psi)!;
		
		// Drained so a chatty stderr can never fill the pipe and stall the hook.
		process.ErrorDataReceived += (_, line) => { if(line.Data is not null) lock(process) stderr?.AppendLine(line.Data); };
		process.BeginErrorReadLine();
		
		await process.StandardInput.WriteAsync(hookEvent as string ?? JsonSerializer.Serialize(hookEvent));
		process.StandardInput.Close();
		
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		
		try {
			
			var stdout = await process.StandardOutput.ReadToEndAsync(timeout.Token);
			
			await process.WaitForExitAsync(timeout.Token);
			
			var lastLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
			
			return lastLine is null ? null : JsonNode.Parse(lastLine);
		}
		catch(Exception ex) when(ex is OperationCanceledException or JsonException) {
			
			if(!process.HasExited)
				process.Kill(entireProcessTree: true);
			
			return null;
		}
	}
}
