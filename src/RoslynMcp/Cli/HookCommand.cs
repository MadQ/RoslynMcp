using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoslynMcp.Cli;

/// <summary>
///     Implements the <c>madq-roslynmcp hook</c> subcommand, the target of the tool-use hooks
///     of Copilot CLI (the project hook file <c>setup-project</c> writes) and Claude Code
///     (<c>~/.claude/settings.json</c>). Reads hook event JSON from stdin and, when a
///     built-in file tool targets a <c>.cs</c> file, or a shell command reads, searches, edits or
///     lists a C# or MSBuild file or runs <c>dotnet build</c>/<c>restore</c>/<c>clean</c> (#553) or <c>dotnet test</c> (#662),
///     writes guidance naming the roslyn_* tools for that kind of operation. It never blocks and never decides a permission: every other
///     case answers <c>{}</c>.
///     <para>
///         The two clients take the guidance at different moments (#310). Claude Code takes it
///         before the tool runs, as <c>additionalContext</c> of a <c>PreToolUse</c> hook.
///         Copilot CLI documents no such output for <c>preToolUse</c>, only a permission
///         decision, its reason and replaced arguments; it documents <c>additionalContext</c>
///         for <c>postToolUse</c>, where it is appended to the tool's result. So for Copilot
///         the hook is a <c>postToolUse</c> hook: the agent reads the guidance with the result
///         of the built-in tool, in time for its next call. A Copilot <c>preToolUse</c> event,
///         which a hook file from before #310 still sends, is answered <c>{}</c>.
///     </para>
/// </summary>
internal static partial class HookCommand
{
	// The shell tools of both clients: Claude Code's Bash and PowerShell, Copilot CLI's bash and
	// powershell. Their command line is read by ShellCommand (#553).
	static readonly HashSet<string> shellTools  = new(StringComparer.OrdinalIgnoreCase) { "bash", "powershell" };

	// The built-in tools worth redirecting, grouped by what the agent is trying to do so the hint
	// can name the roslyn_* tools for that job only (#310). Names cover both clients — Copilot CLI
	// (view, create, edit, grep, glob) and Claude Code (Read, Grep, Glob, Edit, MultiEdit, Write);
	// matching ignores case, so one spelling serves both.
	static readonly HashSet<string> readTools   = new(StringComparer.OrdinalIgnoreCase) { "view", "read" };
	static readonly HashSet<string> searchTools = new(StringComparer.OrdinalIgnoreCase) { "grep", "rg", "findstr" };
	static readonly HashSet<string> listTools   = new(StringComparer.OrdinalIgnoreCase) { "glob" };
	static readonly HashSet<string> editTools   = new(StringComparer.OrdinalIgnoreCase) { "edit", "multiedit", "write", "create" };

	// One short list per category. A list of every tool was tried and dropped: it buried the two or
	// three names that matter for the call at hand, on every hook hit. Only public, release-build
	// tools belong here, and not roslyn_build_project — compilation is checked with
	// roslyn_get_diagnostics (#306). "projectPath optional" is stated only for the tools where it is.
	// The edit hint also names the refactoring and code-fix workflows (#407): an agent about to
	// retype a type into a new file, or a method out of another, is at the one moment it can still
	// take Roslyn's semantic refactoring instead, and a hand edit for a diagnostic is what the fixers do.
	// The read and search hints say what the plain tool takes (#604): an agent took the roslyn
	// tools for semantic queries only, and went on reading line ranges and searching by regex
	// with the built-in tools on big C# files, hint or not. And that several places are one call
	// (#649): a chain of sed commands over ten files was the reason given most for the shell.
	const string ReadSuggestion   = "roslyn_read_file (the whole file, a line range with startLine and endLine, or several places in one call with ranges) or roslyn_get_file_outline (projectPath optional), or roslyn_get_member_body for one member or several ('A|B')";
	const string SearchSuggestion = "roslyn_search_files (a regex over the text, as grep takes one) or roslyn_semantic_search (projectPath optional), or roslyn_find_references for a symbol's usages";
	const string ListSuggestion   = "roslyn_list_files (projectPath optional)";
	const string EditSuggestion   = "roslyn_replace_in_code, roslyn_replace_in_file, roslyn_insert_lines or roslyn_write_file (projectPath optional), or roslyn_multi_edit for several edits in one call, then roslyn_get_diagnostics to verify. "
		+ "For a structural change Roslyn has a refactoring for (move a type to its own file, extract a method, introduce a local, invert an if) use "
		+ "roslyn_preview_refactoring with the refactoring's name as action and then roslyn_apply_refactoring instead of retyping code (roslyn_list_refactorings says what applies at a place); for a diagnostic, roslyn_preview_code_fix and roslyn_apply_code_fix";

	// What a hint says after the first of its kind in a session (#599). The edit hint is ninety
	// words, and given on every edit it was read once and then skipped; the short form names the
	// tools and leaves the reasons to the first.
	const string ShortRead    = "roslyn_get_file_outline, roslyn_get_member_body or roslyn_read_file (takes a line range, or several places with ranges)";
	const string ShortSearch  = "roslyn_search_files (takes a regex), roslyn_semantic_search or roslyn_find_references";
	const string ShortEdit    = "roslyn_replace_in_file, roslyn_replace_in_code, roslyn_multi_edit, or roslyn_write_file for a new file, and roslyn_list_refactorings for a structural change";
	const string ShortProject = "roslyn_read_file, roslyn_replace_in_file, roslyn_get_project_info or roslyn_edit_project";

	/// <summary>
	///     A hint about to be given: its kind, which says whether one was given in the session
	///     before, and its full and short form.
	/// </summary>
	readonly record struct Hint(string Kind, string Full, string Short);

	/// <summary>
	///     The hint for an intercepted built-in tool, or <see langword="null"/> when the tool is not
	///     one the hook redirects or its target is neither a C# file nor a project or props file.
	/// </summary>
	static Hint? HintForTool(string toolName, JsonObject? toolArgs, Lazy<string[]?>? homes, ShellCommand.Trace? trace)
	{
		var (category, suggestion, shortForm) = readTools.Contains(toolName) ? ("read", ReadSuggestion, ShortRead)
			: searchTools.Contains(toolName) ? ("search", SearchSuggestion, ShortSearch)
			: listTools.Contains(toolName)   ? ("list", ListSuggestion, "roslyn_list_files")
			: editTools.Contains(toolName)   ? ("edit", EditSuggestion, ShortEdit)
			: ((string?) null, "", "");

		if(category is null)

			return null;

		// A file or a directory given in full that is scratch outside the session (#676): the tools
		// the hint names do not reach it without a projectPath.
		if(toolArgs is not null) {

			var given   = 0;
			var scratch = 0;

			foreach(var field in fileFields)
				if(toolArgs[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String) {

					given++;

					if(ShellCommand.ScratchOutside(value.GetValue<string>(), homes))
						scratch++;
				}

			if(given > 0 && scratch == given) {

				if(trace is not null)
					trace.Scratch = true;

				return null;
			}
		}

		var kinds = TargetKinds(toolName, toolArgs);

		if(kinds.HasFlag(ShellCommand.Kinds.CSharp))

			return new(category,
				$"ℹ️ RoslynMcp: for .cs files prefer {suggestion}. These use the Roslyn compiler, so results are semantically accurate.",
				$"ℹ️ RoslynMcp: for .cs files prefer {shortForm}.");

		if(kinds == ShellCommand.Kinds.None)

			return null;

		// A project or props file, which the shell's hint has covered since #553: the listing tool
		// lists them as it lists anything, every other tool gets the project hint.
		if(category == "list")

			return new("list-project", $"ℹ️ RoslynMcp: for project and props files prefer {ListSuggestion}.", "ℹ️ RoslynMcp: for project and props files prefer roslyn_list_files.");

		return new("project",
			$"ℹ️ RoslynMcp: for project and props files prefer {ShellCommand.ProjectSuggestion}.",
			$"ℹ️ RoslynMcp: for project and props files prefer {ShortProject}.");
	}

	// The arguments that name what a built-in tool works on (#599). Every string argument used to
	// count, so an edit of a Markdown file whose new text ended in ".cs" drew the C# edit hint, and
	// writing about C# drew it on every edit. Claude Code names a file file_path and Copilot CLI
	// path, and a tool has one of the two, so both are read; the content of an edit never is.
	// Copilot CLI's grep and glob are taken to name their filters as Claude Code's tools do, which
	// has not been checked against Copilot CLI itself; its hook is experimental until it has run there.
	static readonly string[] fileFields   = ["file_path", "path"];
	static readonly string[] globFields   = ["pattern", "path"];
	static readonly string[] searchFields = ["glob", "path"];

	static ShellCommand.Kinds TargetKinds(string toolName, JsonObject? toolArgs)
	{
		var kinds = ShellCommand.Kinds.None;

		if(toolArgs is null)

			return kinds;

		var search = searchTools.Contains(toolName);

		foreach(var field in search ? searchFields : listTools.Contains(toolName) ? globFields : fileFields)
			if(toolArgs[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
				kinds |= ShellCommand.KindOf(value.GetValue<string>());

		// A search's file type, as rg -t takes it: the usual way to limit Grep to C#.
		if(search && toolArgs["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String)
			kinds |= type.GetValue<string>().ToLowerInvariant() switch {

				"cs" or "csharp" => ShellCommand.Kinds.CSharp,
				"msbuild"        => ShellCommand.Kinds.Project,
				_                => ShellCommand.Kinds.None,
			};

		return kinds;
	}

	/// <summary>
	///     Whether this is the first hint of <paramref name="kind"/> in the session (#599), noting
	///     it when it is. A file per session and kind beside the heartbeats, made with
	///     <see cref="FileMode.CreateNew"/>: two hook processes of one session can run at once, and
	///     only one of them creates it. Without a session id, and on any failure, every hint is a first.
	/// </summary>
	static bool FirstInSession(string? sessionId, string kind)
	{
		if(sessionId is not { Length: > 0 and <= 128 } || !sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))

			return true;

		try {

			var directory = Path.Combine(ServerHeartbeat.HeartbeatDir, "hook-sessions");
			var marker    = Path.Combine(directory, $"{sessionId}.{kind}");

			if(File.Exists(marker))

				return false;

			Directory.CreateDirectory(directory);

			try {

				using(new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) { }
			}
			catch(IOException) when(File.Exists(marker)) {

				return false;
			}

			// A session's markers are no use after it ends; a day is longer than a session is.
			var cutoff = DateTime.UtcNow.AddDays(-1);

			foreach(var file in Directory.EnumerateFiles(directory))
				try {

					if(File.GetLastWriteTimeUtc(file) < cutoff)
						File.Delete(file);
				}
				catch { }

			return true;
		}
		catch {

			return true;
		}
	}

	// Where the session's own files are: its directory and the roots of the servers that serve it.
	// Null when the event named no directory, and then no path is taken for scratch outside it.
	static string[]? HomesOf(string? workingDirectory)
	{
		if(workingDirectory is not { Length: > 0 })

			return null;

		try {

			string[] written = [Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)), .. ServerHeartbeat.RootsFor(workingDirectory)];

			// As written and with their links resolved, as a path is compared both ways.
			return [.. written, .. written.Select(SecurityBoundary.ResolveLinks).OfType<string>()];
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) {
			return null;
		}
	}
	public static int Run(string[] args)
	{
		// Opt-in hook logging. Voluminous in normal operation (every file op in an agent
		// session fires one) so only enabled when actively debugging hook behavior.
		var shouldLog = args.Skip(1).Any(a => a.Equals("--log", StringComparison.OrdinalIgnoreCase));
		var stopwatch = Stopwatch.StartNew();

		// State captured across the hook flow so the final log entry describes what happened.
		string? toolName  = null;
		
		var  eventName = "";
		var  outcome   = "no-op"; // default — empty input, parse failure, etc.
		
		// What the log entry says beyond the outcome (#668): the kind of the hint and whether it
		// came with a call, a shell command's programs, and the session and server that tie the
		// hint to the calls that followed it. Collected only when the hook logs.
		string? sessionId        = null;
		string? workingDirectory = null;
		string? hintKind         = null;
		var     withCall         = false;
		var     trace            = shouldLog ? new ShellCommand.Trace() : null;

		try {

			var input = Console.In.ReadToEnd();

			if(string.IsNullOrWhiteSpace(input)) {

				Console.WriteLine("{}");
				outcome = "empty-input";

				return 0;
			}

			JsonNode? node;

			try {
				node = JsonNode.Parse(input);
			}
			catch(JsonException ex) {

				// Failing open is right, but not without a word: the client shows a hook's stderr
				// to whoever is looking into why the hook said nothing (#599).
				Console.Error.WriteLine($"{ToolCommand.Name} hook: the event is not JSON ({ex.Message}); answered {{}}.");
				Console.WriteLine("{}");
				outcome = "parse-error";

				return 0;
			}

			if(node is null) {

				Console.WriteLine("{}");
				outcome = "null-input";

				return 0;
			}

			// Support both Copilot CLI format (camelCase: toolName/toolArgs) and
			// Claude Code format (snake_case: tool_name/tool_input).
			toolName = node["toolName"]?.GetValue<string>()
				?? node["tool_name"]?.GetValue<string>();

			var toolArgs = ArgumentsOf(node["toolArgs"]) ?? ArgumentsOf(node["tool_input"]);

			var isCopilotFormat = node["toolName"] is not null;
			
			// Copilot's events carry no name. A postToolUse event is the one with the tool's result.
			var isCopilotPost = isCopilotFormat && node["toolResult"] is not null;
			
			// Event name for the log entry. Claude Code surfaces it directly; Copilot
			// doesn't, so we label by source.
			eventName = node["hook_event_name"]?.GetValue<string>()
				?? (isCopilotPost ? "copilot-postToolUse" : isCopilotFormat ? "copilot-preToolUse" : "claude-code-hook");
			
			// Where the session is working; both clients send it.
			workingDirectory = node["cwd"] is JsonValue cwd && cwd.GetValueKind() == JsonValueKind.String ? cwd.GetValue<string>() : null;

			// Claude Code's session; Copilot CLI's events carry none, and get every hint in full.
			sessionId = node["session_id"] is JsonValue session && session.GetValueKind() == JsonValueKind.String ? session.GetValue<string>() : null;

			// The session's directory and the roots of the servers that serve it, read only when a
			// path that looks like scratch is to be placed.
			var cwdForHomes = workingDirectory;
			var homes       = new Lazy<string[]?>(() => HomesOf(cwdForHomes));

			Hint? candidate = null;
			
			if(toolName is not null && shellTools.Contains(toolName)) {
				
				// A shell hint carries the call for the command at hand, so it has no short form; the
				// kind only decides whether the line that loads the tools comes with it.
				if(toolArgs?["command"] is JsonValue command && command.GetValueKind() == JsonValueKind.String
				   && ShellCommand.HintFor(command.GetValue<string>(), powerShell: toolName.Equals("powershell", StringComparison.OrdinalIgnoreCase), trace, homes) is { } shellHint)
					candidate = new Hint("shell", shellHint, shellHint);
			}
			else if(toolName is not null)
				candidate = HintForTool(toolName, toolArgs, homes, trace);

			if(candidate is null) {

				Console.WriteLine("{}");
				outcome = toolName is null ? "no-tool" : "pass-through";

				return 0;
			}

			hintKind = candidate.Value.Kind == "shell" && trace is { Kinds.Count: > 0 } ? string.Join("+", trace.Kinds) : candidate.Value.Kind;
			withCall = candidate.Value.Full.Contains(" For this command: ", StringComparison.Ordinal) || candidate.Value.Full.Contains(" For these commands, one call: ", StringComparison.Ordinal);
			
			// Copilot takes guidance after the tool, not before it: its preToolUse output is a
			// permission decision, and advice must not be one.
			if(isCopilotFormat && !isCopilotPost) {
				
				Console.WriteLine("{}");
				outcome = "pass-through (copilot preToolUse)";
				
				return 0;
			}
			
			// Without a live server for where the session works, the roslyn_* tools are not there
			// to prefer: a server of another project says nothing about this session.
			if(!ServerHeartbeat.IsAliveFor(workingDirectory)) {
				
				Console.WriteLine("{}");
				outcome = "allow (no server)";
				
				return 0;
			}

			// Asked only now, when the hint is given: a hint that is not given must not use up a
			// session's first. A hint without a short form needs no marker.
			var first = isCopilotFormat || candidate.Value.Full == candidate.Value.Short || FirstInSession(sessionId, candidate.Value.Kind);
			var hint  = first ? candidate.Value.Full : candidate.Value.Short;

			// Every Claude Code hint says how to load the deferred tools it names, the short form
			// too: a session keeps its id through /compact, and an agent that lost the first hint's
			// text then gets short ones only. A hint that names only tools the server's entry loads
			// from the start (#631) has no such line. Copilot CLI has no such step.
			if(!isCopilotFormat)
				hint += LoadLine(hint, workingDirectory);

			// The operation always goes ahead; the hook only adds guidance to the agent's context.
			// Claude Code takes it under hookSpecificOutput, and no permissionDecision is sent to
			// either client: "allow" would skip the user's permission prompt, and advice must not
			// grant permission. Copilot appends a postToolUse hook's additionalContext to the
			// tool's result.
			object response = isCopilotFormat
				? new { additionalContext = hint }
				: new { hookSpecificOutput = new { hookEventName = "PreToolUse", additionalContext = hint } }
			;
			
			Console.WriteLine(JsonSerializer.Serialize(response, RoslynMcpJson.Compact));
			outcome = isCopilotFormat ? "guidance" : "allow + guidance";

			return 0;
		}
		catch {
			// Hooks must never fail — always allow on error.
			Console.WriteLine("{}");
			outcome = "error";

			return 0;
		}
		finally {

			if(shouldLog)
				try {

					ServerArgs.Initialize(args);

					using var logger = new FileLogger();

					if(logger.IsEnabled) {
						
						// Names of programs and ids only: a command's text holds paths and patterns.
						// The kind and the server only for a hint that was given: a candidate that
						// no server was there for is no hint to count.
						var guided = hintKind is not null && outcome.Contains("guidance", StringComparison.Ordinal);
						var detail = outcome
							+ (guided ? $"; kind: {hintKind}{(withCall ? "; call" : "")}" : "")
							+ (trace is { Scratch: true } ? "; scratch outside the session" : "")
							+ (trace is { Programs.Count: > 0 } ? $"; programs: {string.Join(", ", trace.Programs)}" : "")
							+ (trace is { Unknown.Count: > 0 } ? $"; unknown: {string.Join(", ", trace.Unknown)}" : "")
							+ (sessionId is { Length: > 0 and <= 64 } && sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? $"; session: {sessionId}" : "")
							+ (guided && ServerHeartbeat.ServerFor(workingDirectory) is { } server ? $"; server: {server}" : "")
						;
						
						logger.LogHook(eventName, toolName, stopwatch.ElapsedMilliseconds, detail);
					}
				}
				catch {
					// Logging must never break the hook — silent.
				}
		}
	}

	// A tool's arguments as an object. Copilot CLI documents them as of no fixed type, and the one
	// example in its documentation sends them as a JSON string ("toolArgs": "{\"command\":\"ls\"}"),
	// which taken for an object alone left every Copilot hint silent. Both are read.
	static JsonObject? ArgumentsOf(JsonNode? value)
	{
		if(value is JsonObject arguments)
			
			return arguments;
		
		if(value is not JsonValue text || text.GetValueKind() != JsonValueKind.String)
			
			return null;
		
		try {
			
			return JsonNode.Parse(text.GetValue<string>()) as JsonObject;
		}
		catch(JsonException) {
			
			return null;
		}
	}

}
