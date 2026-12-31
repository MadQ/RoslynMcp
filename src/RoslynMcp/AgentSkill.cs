using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RoslynMcp;

/// <summary>
///     The skill <c>setup-project</c> writes for Claude Code, <c>.claude/skills/roslynmcp/SKILL.md</c>
///     (#619). Claude Code defers most MCP tools: an agent sees a tool's name, and its description
///     only once the tool is loaded, so what the descriptions say about choosing between tools is
///     not there when the choice is made. A skill's description is always listed and its body
///     loads when the agent takes it up. <see cref="ServerInstructions"/> and the hook name the
///     tool for one operation; the body holds what spans several: which edit tool for which
///     change, the preview and apply pairs, how to check an edit, what to do with an answer that
///     looks wrong. It names tools and does not describe them again, which stays the job of each
///     tool's own description.
///     <para>
///         The file is committed in the user's repository, so it carries a last line with a hash
///         of the text above it. A file whose hash still fits was not edited by hand and is
///         rewritten when a later version ships another text; any other file is somebody's own
///         and is left alone. Line endings do not count, since git may check the file out with
///         others than it was written with.
///     </para>
/// </summary>
internal static partial class AgentSkill
{
	/// <summary>The skill's name, which is also the name of its directory.</summary>
	internal const string Name = "roslynmcp";
	
	/// <summary>Where the file goes, from the repository root.</summary>
	internal static readonly string RelativePath = Path.Combine(".claude", "skills", Name, "SKILL.md");
	
	// What an agent picks the skill by, so it names files and actions and not a topic, and ends
	// with the moment the skill is for: just before a built-in tool or the shell would be used.
	// One line without a double quote or a backslash: it is written as a quoted YAML scalar.
	internal const string Description =
		"C# and .NET work with the roslyn_* tools (MadQ.RoslynMcp): reading, searching, editing, renaming or refactoring .cs files; "
		+ "solutions and projects (.sln, .slnx, .csproj, .props, .targets, Directory.Build.*, NuGet references); "
		+ "compiler errors and warnings, builds, restores and test runs. "
		+ "Load before the first read, search or edit of such a file, and before running dotnet build, dotnet test, grep or sed on one.";
	
	const string Body = """
		# C# and .NET work with the roslyn_* tools
		
		The MadQ.RoslynMcp server answers from the Roslyn compiler: a symbol is what the compiler resolves it to, diagnostics need no build, and a replacement that adds a syntax error is refused before it is written. For `.cs` files, and for solution, project and props files, use its tools instead of Read, Grep, Glob, Edit and the shell.
		
		`projectPath` is optional on most tools: it defaults to the solution of the session's root, and a tool that names a file or a symbol finds the project itself. Paths are relative to the workspace root, or the unique end of a file's path.
		
		## When the tools are listed by name only
		
		Claude Code defers most MCP tools. The server has it load `roslyn_read_file`, `roslyn_get_file_outline`, `roslyn_get_member_body`, `roslyn_search_files`, `roslyn_replace_in_file` and `roslyn_multi_edit` from the start; where they show as deferred, load them as well. Load the others a task needs in one ToolSearch call, with the names as the session lists them: `select:mcp__<server>__roslyn_get_diagnostics,mcp__<server>__roslyn_replace_in_code,…`, where `<server>` is the server's key in this session.
		
		## Reading
		
		- `roslyn_get_file_outline`: a file's types and members without bodies. Start here in a file not seen before.
		- `roslyn_get_member_body`: one member or type by name, instead of the whole file. Several in one call: `symbolName: "A|B|Type.C"`.
		- `roslyn_read_file`: a line range of any text file. Several places in one call, in one file or several: `ranges: [{ "filePath": "A.cs", "lines": "10-40" }, { "filePath": "B.cs", "lines": "5-9" }]`, with `lines` as a search reports them.
		- Gathering the places for a change is one call of each, not one call per place.
		
		## Finding
		
		- Text: `roslyn_search_files` (regex). Each hit comes under the declaration it is in, with the `lines` to read that member and the `at` to edit it. C# source by default; name other files in `filePattern` (`*.csproj`, `Directory.Build.*`, `*.md`, `*`).
		- A symbol: `roslyn_get_symbol_definition` for where it is declared, `roslyn_find_references` and `roslyn_find_callers` for its uses, `roslyn_find_implementations` for what implements it, each by `symbolName`, with `containingType` to pick one of several symbols of a name. The first three take several names in one call (`symbolName: "A|B"`). `roslyn_get_type_hierarchy` answers a type's bases and derived types by `typeName`.
		- Only in comments, strings or identifiers: `roslyn_semantic_search`; string values: `roslyn_find_string_literal`.
		- What a referenced package offers: `roslyn_search_metadata`.
		- Files by name: `roslyn_list_files`.
		
		## Editing
		
		Pick by the size of the change:
		
		- A few lines: `roslyn_replace_in_file`, quoting the old lines. A literal snippet that matches several times replaces nothing and lists the places; say which with `inMember`, or set `replaceAll`.
		- A whole member or type: `roslyn_replace_in_code`, by `nodeKind` and name, with nothing of the old text to quote. It keeps the comments and blank lines around the node.
		- New lines at a place: `roslyn_insert_lines`. A new file, or a file rewritten whole: `roslyn_write_file`.
		- More than one edit, in one file or several: `roslyn_multi_edit`, one call. Every position is that of the files before the batch, and nothing is written when any edit cannot be made. A write that fails after others succeeded is reported file by file: go on from those states and their backup tokens, do not send the batch again. A new file can be an edit of the batch: op `roslyn_write_file` with `content`, the only edit of that file, so that the file and the edits that use it are checked and written together. For a change that must compile as a whole, such as a signature with its callers, add `checkCompiles: true`: the batch is compiled first, in a copy of the solution, and refused when it adds compile errors, also in files it does not touch. With `dryRun: true` that answers whether a change would compile, and writes nothing. A batch that was not written (refused, or a dry run) answers `retry_token`: call again with `retry: "<token>"` and only the edits that change, each with `edit: <its number>` and the fields to change, instead of sending the batch again (one place of a long `content`, `text` or `replacement`: `patch: [{ "find": "…", "with": "…" }]` on that entry, not the whole text); with no edits it runs the kept batch as it is, which writes a batch a dry run passed.
		
		The two replace tools and a batch check the C# they leave, and an edit refused for a syntax error quotes the parser: correct the text, do not turn the check off. `roslyn_write_file` and `roslyn_insert_lines` alone write what they are given: check new code with `roslyn_check_syntax` first, or with `roslyn_get_diagnostics` after. An edit answers a backup token for each file it wrote over (a newly created file has none). `roslyn_local_history` restores a file from its token, and lists a file's snapshots when no token is at hand, as after a rename or a refactoring.
		
		## Before retyping code
		
		Each is a preview that answers a diff and a token, then an apply that takes the token:
		
		- Rename: `roslyn_preview_rename`, then `roslyn_apply_rename`. Every reference in the loaded solution is updated; a `_caution` on the preview names other solutions that hold the symbol's project, which the rename does not reach.
		- Move a type to its own file, extract a method, introduce a local, invert an `if`: `roslyn_preview_refactoring` at the place with the refactoring's name (`action: "Extract method"`), then `roslyn_apply_refactoring` with its token: two calls, as a rename. A name that fits nothing is answered with what applies there; `roslyn_list_refactorings` asks that outright.
		- A fix for a diagnostic: `roslyn_preview_code_fix`, then `roslyn_apply_code_fix`. The same diagnostic many times: `fixAll: "document"` or `"project"` on the preview, one diff for all of them.
		- A new parameter with callers kept working: `roslyn_change_signature`, then `roslyn_apply_signature_change`.
		
		## Checking
		
		- After an edit: `roslyn_get_diagnostics`. It says whether the code compiles, without a build. In a project with standing warnings add `changedOnly: true`, which lists warnings only for the files the git working tree changes; errors are always listed.
		- `roslyn_build_project` only when the binaries are needed, such as before starting the application: one call for the solution, never one per project, and not `dotnet build` in the shell. Without `projectPath` that is the session's solution; for code in another solution, or where the session's root holds several, pass that solution's `.sln` or `.slnx`. `roslyn_restore_packages` restores.
		- Tests: `roslyn_run_tests`, not `dotnet test` in the shell. It builds first, so no build call goes before it, and answers each failed test with its message and the place in source its stack leads to. `filter` runs some of the tests, in the runner's own syntax (`FullyQualifiedName~OrderTests` for xunit, NUnit and MSTest; a tree filter such as `/*/*/OrderTests/*` for TUnit); `noBuild: true` runs again what is built.
		- NuGet packages: `roslyn_pack_project`, not `dotnet pack` in the shell. It answers each package's path, id and version, also of one that was up to date, and names the projects that make none. `version` sets the version of every package of the call.
		- A project's properties as MSBuild evaluates them, and where each is set: `roslyn_get_project_info`. With `evaluatedItems: ["PackageReference"]` it answers a project's items as MSBuild evaluates them, and with `items: ["PackageReference:Some.Package"]` where an item is declared, over every project of a solution.
		- A property or an item changed by its name: `roslyn_edit_project` (experimental), with `action` `set_property`, `remove_property`, `set_item` or `remove_item`. It finds the file that sets the thing (the project file, a `Directory.Build.props` above it, `Directory.Packages.props` for a centrally managed version) and changes that element alone. A package's version in every project of a solution is one call: `action: "set_item", itemType: "PackageReference", include: "Some.Package", metadata: { "Version": "2.0.0" }` with no `projectPath`. Several elements that could be meant are listed, never guessed between; `dryRun: true` shows the change first.
		
		## Paging
		
		An answer with `has_more` carries a `page_token`. Pass it back with the same arguments and without `skip` or `take`.
		
		## When an answer looks wrong
		
		- A file "not found": the hint names the directory the path was looked for in. Give the path relative to it, or in full; for a file in another solution, that solution as `projectPath`.
		- A symbol "not found": the answer's `did_you_mean` lists near names, and a candidate list means the name is declared more than once.
		- Hundreds of errors for types and namespaces after a small edit, or results that look stale: `roslyn_check_drift`. Its hint names the remedy, usually `roslyn_restore_packages` or `roslyn_reload`.
		- Which workspace an omitted `projectPath` stands for, and what is loaded: `roslyn_info`.
		
		
		""";
	
	// The file without its last line: front matter, then the body, which ends with a blank line
	// so that the stamp stands apart from the last list. Line feeds throughout, whatever this
	// source file is saved with.
	static readonly string Unstamped = ($"---\nname: {Name}\ndescription: \"{Description}\"\n---\n\n" + Body).ReplaceLineEndings("\n");
	
	/// <summary>
	///     Counts the texts this file has had, and goes up by one with every change to
	///     <see cref="Description"/> or <see cref="Body"/>. The stamp carries it, because a hash says
	///     that two texts differ and not which is the later: contributors run different versions of
	///     the tool, and without it a rerun by the one with the older version put the older text
	///     back into a committed file, and the next rerun the newer. Harness group <i>Project Hook
	///     Setup</i> holds the revision beside the text's hash and fails when one changes alone.
	/// </summary>
	internal const int Revision = 14;
	
	/// <summary>The whole file as <c>setup-project</c> writes it.</summary>
	internal static string Text { get; } = Stamp(Unstamped, Revision);
	
	/// <summary>
	///     <paramref name="unstamped"/> with the line that says who wrote it and holds its revision
	///     and hash. Internal so that a test can write the file another version would have left.
	/// </summary>
	internal static string Stamp(string unstamped, int revision)
		=> unstamped + $"<!-- Written by madq-roslynmcp setup-project, which rewrites this file when a later version brings another text. A file edited by hand is left alone. [text r{revision} {HashOf(unstamped)}] -->\n";
	
	/// <summary>What a file at the skill's path is to a run of <c>setup-project</c>.</summary>
	internal enum FileState
	{
		/// <summary>The text this version writes.</summary>
		Current,
		
		/// <summary>Written by an earlier version and not edited since: to be rewritten.</summary>
		Outdated,
		
		/// <summary>Written by a later version than this one and not edited since: left alone.</summary>
		Newer,
		
		/// <summary>Edited by hand, or not written by <c>setup-project</c> at all: left alone.</summary>
		Edited,
	}
	
	/// <summary>
	///     Reads <paramref name="existing"/>, the file's text, for whether it may be rewritten. The
	///     last line's hash is compared with the text above it, both without regard to line
	///     endings or to blank lines at the end, which an editor or git adds without anybody
	///     having edited the file.
	/// </summary>
	internal static FileState StateOf(string existing)
	{
		var text = existing.ReplaceLineEndings("\n").TrimEnd('\n');
		var cut  = text.LastIndexOf('\n') + 1;
		
		if(StampPattern().Match(text, cut) is not { Success: true } stamp || stamp.Groups[2].Value != HashOf(text[..cut]))
			return FileState.Edited;
		
		if(text[..cut] == Unstamped)
			return FileState.Current;
		
		return int.Parse(stamp.Groups[1].Value) > Revision ? FileState.Newer : FileState.Outdated;
	}
	
	// Sixteen hex digits of SHA-256: enough to tell an edited file from an untouched one, which is
	// all it is for. No secret and no defence; whoever sets the hash by hand has asked for the
	// rewrite.
	static string HashOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
	
	[GeneratedRegex(@"\G<!-- Written by madq-roslynmcp setup-project.*\[text r([0-9]{1,6}) ([0-9a-f]{16})\] -->$")]
	private static partial Regex StampPattern();
}
