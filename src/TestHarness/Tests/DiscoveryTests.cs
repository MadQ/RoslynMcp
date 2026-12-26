using System.Text.Json.Nodes;

static class DiscoveryTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		
		var tests = new List<TestCase> {
			
			new("roslyn_search_files: find 'WorkspaceManager' in .cs files",
				() => ctx.RunTestAsync(
					"roslyn_search_files",
					new { pattern = "WorkspaceManager", filePattern = "*.cs", take = 10, projectPath = ctx.TargetPath },
					data => SearchHits.Of(data)?.Length > 0)),
			
			// ── Regression: unified match-mode enum (#253) ──
			// Before #253 the search tools treated `pattern` as regex UNCONDITIONALLY — there was no
			// literal mode at all, so a metacharacter-laden pattern either over-matched or hard-errored.
			// "[Description(" is invalid regex (unterminated character class '['), yet it is a literal
			// substring present in every tool file. With mode:"literal" the '[' is escaped, so the search
			// SUCCEEDS with matches instead of returning an "Invalid regex pattern" error. This fails
			// against the pre-#253 server (which had no mode param and would error) — not tautological.
			new("roslyn_search_files: mode=literal matches a pattern that is invalid regex",
				() => ctx.RunTestAsync(
					"roslyn_search_files",
					new { pattern = "[Description(", mode = "literal", filePattern = "*.cs", take = 5, projectPath = ctx.TargetPath },
					data => data?["error"] is null && SearchHits.Of(data)?.Length > 0)),
			
			// mode:"glob" is anchored to the WHOLE line (^…$), so '*WorkspaceManager*' lowers to
			// ^.*WorkspaceManager.*$ and matches any line containing the token. Confirms glob is honored
			// as a distinct, anchored dialect (not passed through as a raw regex where '*' would throw).
			new("roslyn_search_files: mode=glob is anchored and honors wildcards",
				() => ctx.RunTestAsync(
					"roslyn_search_files",
					new { pattern = "*WorkspaceManager*", mode = "glob", filePattern = "*.cs", take = 5, projectPath = ctx.TargetPath },
					data => data?["error"] is null && SearchHits.Of(data)?.Length > 0)),
			
			// An unrecognized mode must be a STRUCTURED validation error listing the valid values,
			// never an unhandled exception. Asserts the TryParseMatchMode guard fires before any search.
			new("roslyn_search_files: unknown mode returns structured error",
				() => ctx.RunTestAsync(
					"roslyn_search_files",
					new { pattern = "x", mode = "fuzzy", filePattern = "*.cs", take = 1, projectPath = ctx.TargetPath },
					data => data?["error"]?.GetValue<string>()?.Contains("literal") == true)),
			
			new("roslyn_semantic_search: find TODO comments only",
				() => ctx.RunTestAsync(
					"roslyn_semantic_search",
					new { pattern = "TODO", context = "comments", take = 10, projectPath = ctx.TargetPath },
					// The context of a search for one is said once, in the answer (#487); that the
					// matches are comments is seen on their lines.
					data => SearchHits.Of(data) is { Length: > 0 } hits
						&& hits.All(hit => hit.Text.Contains("//") || hit.Text.Contains("/*"))
						&& data?["context"]?.GetValue<string>() == "comments")),
			
			new("roslyn_list_types: enumerate types in RoslynMcp.Tools namespace",
				() => ctx.RunTestAsync(
					"roslyn_list_types",
					new { namespaceFilter = "RoslynMcp.Tools", projectPath = ctx.TargetPath },
					// A token is handed out exactly when another page exists (#305).
					data => data?["types"]?.AsArray().Count > 10 && (data?["page_token"] is not null) == (data?["has_more"]?.GetValue<bool>() == true))),
			
			new("roslyn_list_files: enumerate tool files with glob pattern",
				() => ctx.RunTestAsync(
					"roslyn_list_files",
					new { pattern = "**/*Tool.cs", take = 50, projectPath = ctx.TargetPath },
					data => data?["count"]?.GetValue<int>() > 20
						&& data?["files"]?.AsArray().Any(f => f?.GetValue<string>().Contains("Tool.cs") == true) == true)),
			
			new("roslyn_get_file_outline: WorkspaceManager structure",
				() => ctx.RunTestAsync(
					"roslyn_get_file_outline",
					new { filePath = "WorkspaceManager.cs", projectPath = ctx.TargetPath },
					// A type's members are signatures by kind, not an object each (#490).
					data => data?["types"]?.AsArray() is { Count: > 0 } types
						&& types.Any(type => type?["members"]?["method"]?.AsArray() is { Count: > 0 } methods
							&& methods.All(method => method?.GetValue<string>() is { Length: > 0 })))),
			
			new("roslyn_get_project_info: verify TFM and packages",
				() => ctx.RunTestAsync(
					"roslyn_get_project_info",
					new { projectPath = ctx.TargetPath },
					data => data?["target_framework"]?.GetValue<string>()?.StartsWith("net") == true)),
			
			// A trivia filter is compared with each trivia's kind and nothing else, so a misspelled kind
			// used to filter everything out and answer an empty list, which reads as a file without
			// such trivia, while the description promised an error. 'comment' is no trivia kind, so it
			// must be refused before any work, naming the kinds to use; the second test keeps a real
			// kind (Program.cs has line comments) from being refused by the same check.
			new("roslyn_get_trivia: an unknown triviaKind is an error, not an empty answer",
				() => ctx.RunTestAsync(
					"roslyn_get_trivia",
					new { filePath = "Program.cs", triviaKind = "comment", projectPath = ctx.TargetPath },
					data => data?["error"]?.GetValue<string>() == "unknown_trivia_kind"
						&& data?["common_kinds"]?.AsArray().Any(kind => kind?.GetValue<string>() == "SingleLineCommentTrivia") == true)),
			
			new("roslyn_get_trivia: a known triviaKind is accepted",
				() => ctx.RunTestAsync(
					"roslyn_get_trivia",
					new { filePath = "Program.cs", triviaKind = "SingleLineCommentTrivia", take = 5, projectPath = ctx.TargetPath },
					data => data?["error"] is null && data?["results"]?.AsArray().Count > 0)),
			
			// An empty filter compared with each trivia's kind left nothing, the same misleading empty
			// answer; a caller passing "" means no filter.
			new("roslyn_get_trivia: an empty triviaKind is no filter",
				() => ctx.RunTestAsync(
					"roslyn_get_trivia",
					new { filePath = "Program.cs", triviaKind = "", take = 5, projectPath = ctx.TargetPath },
					data => data?["error"] is null && data?["results"]?.AsArray().Count > 0)),
			
			// The MCP spec reads a tool with no openWorldHint as one that may reach outside the
			// machine, so a tool that leaves it out tells a client it does. Every tool sets it,
			// and only two set it true: the restore, which downloads from NuGet feeds, and the
			// build, which runs with --no-restore but restores first when it is given a folder of
			// its own for its output (artifactsPath, #660). (A project SDK hosted on NuGet is still
			// fetched at evaluation, by any load, which no annotation covers.) A new tool that
			// forgets it, or a tool that starts to reach a feed without saying so, fails here.
			new("tools/list: every tool sets openWorldHint, and only the restore and the build are open-world",
				async () => {
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/list", @params = new { } });
					
					var answer = (await ctx.ReceiveAsync())?["result"];
					var tools  = answer?["tools"]?.AsArray();
					
					// A paged list would be checked in part, and pass on what it left out.
					if(answer?["nextCursor"] is not null)
						return (false, "tools/list answered one page of several; the test reads the first only");
					
					if(tools is null || tools.Count == 0)
						return (false, "tools/list answered no tools");
					
					string[] Names(Func<JsonNode?, bool> which) => [.. tools.Where(which).Select(tool => tool?["name"]?.GetValue<string>() ?? "?")];
					
					var unset = Names(tool => tool?["annotations"]?["openWorldHint"] is null);
					var open  = Names(tool => tool?["annotations"]?["openWorldHint"]?.GetValue<bool>() == true);
					
					return unset.Length == 0 && open.Order(StringComparer.Ordinal).SequenceEqual(["roslyn_build_project", "roslyn_restore_packages", "roslyn_run_tests"])
						? (true, $"{tools.Count} tools")
						: (false, $"unset: [{string.Join(", ", unset)}]; open-world: [{string.Join(", ", open)}]");
				}),
			
			// A client puts a server's instructions in the agent's context even when it has loaded
			// none of the tools (#599): they are how an agent that sees tool names alone learns which
			// one takes the place of a built-in read, search or edit. Every tool they name must be
			// one the server lists, or the text sends the agent to a tool that is not there; a tool
			// renamed or removed without the text fails here.
			new("initialize: the instructions name the tools to prefer, and only tools the server has",
				async () => {
					
					var instructions = ctx.Initialized?["result"]?["instructions"]?.GetValue<string>();
					
					if(instructions is null)
						return (false, "initialize answered no instructions");
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/list", @params = new { } });
					
					var listed = (await ctx.ReceiveAsync())?["result"]?["tools"]?.AsArray()
						.Select(tool => tool?["name"]?.GetValue<string>())
						.ToHashSet() ?? [];
					
					var named   = System.Text.RegularExpressions.Regex.Matches(instructions, "roslyn_[a-z_]+").Select(m => m.Value).Distinct().ToArray();
					var unknown = named.Where(name => !listed.Contains(name)).ToArray();
					var missing = new[] { "roslyn_get_file_outline", "roslyn_search_files", "roslyn_replace_in_file", "roslyn_get_diagnostics" }.Except(named).ToArray();
					
					return unknown.Length == 0 && missing.Length == 0
						? (true, $"{named.Length} tools named")
						: (false, $"not listed: [{string.Join(", ", unknown)}]; not named: [{string.Join(", ", missing)}]");
				}),
			

			// The skill setup-project writes for Claude Code (#619) is a second text that names
			// tools, and one that sits in other people's repositories: a tool it names that the
			// server does not list sends an agent to a tool that is not there. Read from the
			// server assembly, where the text lives, and compared with tools/list as above. The
			// parameters it names in passing are not checked; only names can be.
			new("the Claude Code skill names only tools the server has, and the ones each of its workflows needs",
				async () => {
					
					var skill = (string) ServerAssembly.Load(ctx).GetType("RoslynMcp.AgentSkill", throwOnError: true)!
						.GetProperty("Text", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/list", @params = new { } });
					
					var listed = (await ctx.ReceiveAsync())?["result"]?["tools"]?.AsArray()
						.Select(tool => tool?["name"]?.GetValue<string>())
						.ToHashSet() ?? [];
					
					// "roslyn_*" in the prose is the family, not a tool: the pattern takes names only.
					var named   = System.Text.RegularExpressions.Regex.Matches(skill, "roslyn_[a-z]+(_[a-z]+)*").Select(m => m.Value).Distinct().ToArray();
					var unknown = named.Where(name => !listed.Contains(name)).ToArray();
					var missing = new[] { "roslyn_multi_edit", "roslyn_apply_rename", "roslyn_apply_refactoring", "roslyn_get_diagnostics", "roslyn_check_drift", "roslyn_reload" }.Except(named).ToArray();
					
					return unknown.Length == 0 && missing.Length == 0
						? (true, $"{named.Length} tools named")
						: (false, $"not listed: [{string.Join(", ", unknown)}]; not named: [{string.Join(", ", missing)}]");
				}),
			
			// Claude Code loads a tool upfront when its tools/list entry says so in _meta (#631),
			// and keeps 4,096 characters of such a tool's description: past that the agent reads a
			// cut text, in every session. The hook leaves those tools out of the line that loads
			// tools, from the server's own list, so the attribute on a method and the list must
			// name the same tools; a tool marked or unmarked on one side only fails here.
			new("tools/list: the tools marked to load upfront are the server's list, each description at most 4,096 characters",
				async () => {
					
					var expected = ((IEnumerable<string>) ServerAssembly.Load(ctx).GetType("RoslynMcp.UpfrontTools", throwOnError: true)!
						.GetField("Names", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!)
						.Order(StringComparer.Ordinal)
						.ToArray();
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/list", @params = new { } });
					
					var tools  = (await ctx.ReceiveAsync())?["result"]?["tools"]?.AsArray() ?? [];
					var marked = tools.Where(tool => tool?["_meta"]?["anthropic/alwaysLoad"]?.GetValue<bool>() == true).ToArray();
					var names  = marked.Select(tool => tool?["name"]?.GetValue<string>() ?? "?").Order(StringComparer.Ordinal).ToArray();
					var tooLong  = marked.Where(tool => (tool?["description"]?.GetValue<string>().Length ?? 0) > 4096).Select(tool => tool?["name"]?.GetValue<string>()).ToArray();
					
					return names.SequenceEqual(expected) && tooLong.Length == 0
						? (true, $"{names.Length} tools")
						: (false, $"marked: [{string.Join(", ", names)}]; list: [{string.Join(", ", expected)}]; description past 4,096 characters: [{string.Join(", ", tooLong)}]");
				}),
			
			new("roslyn_get_usings: extract using directives from Program.cs",
				() => ctx.RunTestAsync(
					"roslyn_get_usings",
					new { filePath = "Program.cs", projectPath = ctx.TargetPath },
					data => data?["usings"]?.AsArray().Count > 0)),
			
			// ── Regression: guarded workspace resolution (transient mid-reload hardening, #249 part 2) ──
			// search_files and list_files resolve the workspace ONLY through the new read-guards
			// (TryResolveSolution / TryResolveRoot) — they have no TryGetCompilation funnel ahead of the
			// call. Before the guard a mid-reload throw propagated unhandled and surfaced as an opaque
			// "An error occurred invoking '<tool>'". A projectPath that never exists deterministically forces a
			// resolution failure, standing in for the transient case; the tool must now return a
			// STRUCTURED JSON error. RunTestAsync fails on non-JSON, so these fail against the pre-guard
			// server — not tautological: they assert the direct resolver call is now wrapped.
			
			new("roslyn_search_files: structured error (not crash) on resolution failure",
				() => ctx.RunTestAsync(
					"roslyn_search_files",
					new { pattern = "x", filePattern = "*.cs", take = 1, projectPath = TestFixtures.MissingProjectPath },
					data => data?["error"]?.GetValue<string>() is { Length: > 0 })),
			
			new("roslyn_list_files: structured error (not crash) on resolution failure",
				() => ctx.RunTestAsync(
					"roslyn_list_files",
					new { pattern = "**/*", take = 1, projectPath = TestFixtures.MissingProjectPath },
					data => data?["error"]?.GetValue<string>() is { Length: > 0 })),
		};
		
		return new TestGroup($"Discovery Tools ({tests.Count} tests)", tests);
	}
}
