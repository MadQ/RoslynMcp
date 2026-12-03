using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     The directories the server stays out of, as a tool (#545): which rules are in effect and
///     where each comes from, what they make of one directory, and an entry added to or taken out
///     of the <c>ignore</c> list of the root's <c>.madq_roslynmcp.json</c> while the session runs.
///     <para>
///         A user says "ignore that directory" in the middle of a session. Before, that was an edit
///         of the config file by hand, in a syntax the agent had to know (#543), and a restart of
///         the server. And an agent that could not see a directory had no way to ask why.
///     </para>
///     <para>
///         The write is narrow on purpose: one entry, in one key, of the config file that lies in
///         the root itself. A file above the root is outside the workspace and is not written; a
///         list that <c>--ignore</c> or <c>ROSLYNMCP_IGNORE</c> replaces is not written either,
///         since the answer could not show what the entry did. The rest of the file keeps its keys
///         and their order; comments do not survive, as with <c>setup-project</c>, and the answer
///         says so.
///     </para>
/// </summary>
[McpServerToolType]
internal sealed class IgnoreTool : RoslynMcpTool
{
	readonly BackupStore backups;
	
	public IgnoreTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups)
		: base(workspace, logger, paginationCache)
	{
		this.backups = backups;
	}
	
	// Destructive, though two of its three actions only read: the flag is per tool, add and
	// remove rewrite a committed file, and a client that asks its user before a destructive call
	// is the one guard the user sees against an agent that hides a directory by itself.
	[McpServerTool(Name = "roslyn_ignore", Title = "Ignore Rules", OpenWorld = false, Idempotent = true, Destructive = true)]
	[Description(
		"Lists, adds and removes the rules for the directories the server stays out of: the ones roslyn_list_files, roslyn_search_files and the lookup of a file by its name do not enter. " +
		"action 'list' returns every rule in effect for the workspace root, grouped by where it comes from (built-in, build output, the config file, the command line or environment, the root .gitignore, a linked git worktree) and what it applies to. " +
		"action 'list' with path says what the rules make of that one directory — visible, hidden, or only walked through — and names each rule on the way to it: use it when a directory or a file in it cannot be seen. " +
		"action 'add' with entry hides directories: a bare name ('generated') is every directory of that name at any depth, 'a/b' is that one directory, 'a/*' every directory directly inside a. " +
		"An entry with a leading '!' ('!Packages/Wanted') is an exception: it brings one directory back, whatever rule hides it. " +
		"action 'remove' with entry takes an entry out again. " +
		"add and remove are saved to the 'ignore' list of .madq_roslynmcp.json in the workspace root, take effect at once for listing and the search of files on disk (a loaded workspace's file watching, and an AdhocWorkspace's sources, follow after roslyn_reload, as the answer says), and hold for the next session and for everyone who shares the file. " +
		"The rules decide what a walk of the directories finds: a source file that a loaded project compiles is still analysed, and still found by a search of its project or solution. " +
		"Only add or remove when the user asks for it: an ignored directory makes every later search cover less without saying so, and the file is committed. A noisy search result is a reason to narrow the search (filePattern), not to ignore a directory. " +
		"Refused, with the reason: an entry outside the root ('..', a rooted path), an exception for .git, .vs, node_modules, bin or obj, a config file that lies above the root, and any change while --ignore or ROSLYNMCP_IGNORE replaces the file's list.")]
	public async Task<object> Ignore(
		[Description("'list' (the rules in effect, or with path: what they make of one directory), 'add' (save an entry) or 'remove' (take an entry out).")]
		string action,
		[Description(OptionalProjectPathDescription)]
		string? projectPath = null,
		[Description("For add and remove: a directory name ('generated'), a path relative to the workspace root ('docs/api', 'samples/*'), or an exception ('!Packages/Wanted'). Forward or back slashes.")]
		string? entry = null,
		[Description("For list: a directory relative to the workspace root, to be told whether it is hidden and by which rule. Omit for the whole list.")]
		string? path = null)
	{
		using var scope = BeginTool("roslyn_ignore", entry ?? path ?? action, new { action, entry, path });
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		
		var isSet = workspace.SolutionSetContext(projectPath) is not null;
		
		// The rules and the config file are the workspace's own, and so are the paths the answer
		// names: an entry is relative to the file it is written in, not to the root of a set above
		// the workspace that other answers report from (#626). A path or entry given as those
		// answers give it, from the set's root, is taken back to the workspace's directory.
		var reportRoot = rootPath;
		
		rootPath = WalkRootOf(rootPath);
		
		if(!ReferenceEquals(rootPath, reportRoot)) {
			
			path  = FromReportRoot(path,  reportRoot, rootPath, isEntry: false, out var pathRefusal);
			entry = FromReportRoot(entry, reportRoot, rootPath, isEntry: true,  out var entryRefusal);
			
			if(entryRefusal is not null)
				
				return scope.Error(new IgnoreRefusal("invalid_entry", $"{entryRefusal} Nothing was written.",
					"An entry is a directory name ('generated': every directory of that name), a path below the directory of the config file ('docs/api', 'samples/*'), or an exception for one directory ('!Packages/Wanted')."));
			
			if(pathRefusal is not null)
				
				return scope.Error(new IgnoreRefusal("ambiguous_path", $"{pathRefusal} Nothing was written.",
					"A path is a directory relative to the root of the solution set, as other answers name it, or relative to the solution's directory, where the config file is."));
		}
		
		object result = action?.Trim().ToLowerInvariant() switch {
			
			"list" when string.IsNullOrWhiteSpace(path) => ListRules(rootPath, isSet),
			"list"                                      => Explain(rootPath, path, isSet),
			"add"                                       => await ChangeAsync(add: true,  entry, projectPath, rootPath, boundary),
			"remove"                                    => await ChangeAsync(add: false, entry, projectPath, rootPath, boundary),
			_                                           => new ErrorResult($"Unknown action '{action}'. Valid values: list, add, remove."),
		};
		
		return result is IToolError
			? scope.Error((ToolResult) result)
			: scope.Outcome(result is IgnoreChangeResult changed ? changed.Detail() : "list", result);
	}
	
	// ── list ────────────────────────────────────────────────────────────────
	
	// "The search of files on disk", not "search": a search of C# source goes through the
	// documents a loaded workspace holds and asks no rule, so a file a project compiles is found
	// wherever it lies. Saying "search" told an agent that a directory was out of reach of one.
	const string Walks             = "listing, the search of files on disk, file lookup";
	const string AppliesEverywhere = $"everything a walk of the directories does: {Walks}, the solutions below a root, file watching and an AdhocWorkspace's sources";
	const string AppliesToOutput   = $"{Walks}, the solutions below a root and an AdhocWorkspace's sources; still watched";
	const string AppliesToPaths    = $"{Walks} and the solutions below a root; never file watching or source discovery";
	const string AppliesToListing  = "listing, the search of files on disk and file lookup only";
	
	IgnoreListResult ListRules(string rootPath, bool isSet)
	{
		var sources    = IgnoreRules.ForRoot(rootPath, logger).Sources;
		var overridden = ServerArgs.Current.IgnoreSpecified;
		var configFile = ProjectConfig.FindFile(rootPath);
		var config     = ProjectConfig.ForPath(rootPath, logger);
		var fileLabel  = configFile.Length == 0 ? ProjectConfig.FileName : Relative(rootPath, configFile);
		
		var groups = new List<IgnoreRuleGroup> {
			
			new("built-in", AppliesEverywhere, sources.BuiltIn),
			new("built-in (build output)", AppliesToOutput, sources.BuildOutput),
		};
		
		if(sources.Configured.Length > 0)
			groups.Add(new(overridden ? "--ignore / ROSLYNMCP_IGNORE" : $"config file {fileLabel}", AppliesEverywhere, sources.Configured));
		
		if(sources.PathEntries.Length > 0)
			groups.Add(new(
				SecurityBoundary.PathComparer.Equals(sources.PathDirectory, rootPath)
					? $"config file {fileLabel} (paths)"
					: $"config file {fileLabel} (paths, relative to that file's directory)",
				AppliesToPaths,
				sources.PathEntries));
		
		// Not at a root of several solutions (#501), where the root's own .gitignore has no say:
		// such a root often ignores the very repositories it is made of.
		if(sources.GitIgnoreNames.Length > 0 && !isSet)
			groups.Add(new(".gitignore (a name, at any depth)", AppliesToListing, sources.GitIgnoreNames));
		
		if(sources.GitIgnorePaths.Length > 0 && !isSet)
			groups.Add(new(".gitignore (a path from the root)", AppliesToListing, sources.GitIgnorePaths));
		
		if(sources.Worktrees.Length > 0)
			groups.Add(new("linked git worktree", "listing, search, file lookup and an AdhocWorkspace's sources", sources.Worktrees));
		
		var notes = new List<string>();
		
		if(overridden && config.Ignore.Length + config.IgnorePaths.Length > 0)
			notes.Add($"The 'ignore' list of {fileLabel} is not in effect: --ignore or ROSLYNMCP_IGNORE replaces it as a whole.");
		
		if(isSet)
			notes.Add("This root holds several solutions: its own .gitignore has no say here, and each directory directly below it goes by a .gitignore and a config file of its own, which are not shown. Pass path for what applies to one directory.");
		
		notes.Add("Pass path to be told what the rules make of one directory.");
		
		return new IgnoreListResult([..groups], configFile.Length == 0 ? null : fileLabel) { Hint = string.Join(" ", notes) };
	}
	
	// What the rules make of one directory, and every rule that names a directory on the way to
	// it. Not "the rule that decides": an exception below a hidden directory, a name inside a
	// path entry and a .gitignore line can all be on one path, and the agent is better served by
	// all of them and the outcome than by one of them picked here.
	ToolResult Explain(string rootPath, string path, bool isSet)
	{
		if(RelativeDirectory(rootPath, path) is not { } relative)
			
			return new ErrorResult($"'{path}' is not a directory below the workspace root.", "Give the directory relative to the root, as roslyn_list_files reports paths.");
		
		if(relative.Length == 0)
			
			return new IgnoreExplainResult(".", "visible", "everything", [], true) { Hint = "The workspace root itself is never hidden." };
		
		var rules   = IgnoreRules.ForRoot(rootPath, logger);
		var sources = rules.Sources;
		var listing = isSet ? StateInSet(rootPath, relative) : rules.StateOf(IgnoreRules.Tier.Listing, relative);
		var working = rules.StateOf(IgnoreRules.Tier.Excluded, relative);
		
		// At a root of several solutions the .gitignore that counts for a directory is the one of
		// the directory directly below the root that it lies in, with paths from there.
		var first    = relative.IndexOf('/') is var cut and >= 0 ? relative[..cut] : relative;
		var member   = System.IO.Path.Combine(rootPath, first);
		var ownGit   = isSet ? IgnoreRules.ForRoot(member, logger).Sources : sources;
		var gitStart = isSet ? first.Length + 1 : 0;
		
		// And where that directory has a config file of its own, the names that count inside it
		// are that file's, not the root's: its rules are made from the nearest config file.
		var ownConfig = isSet && SecurityBoundary.PathComparer.Equals(System.IO.Path.GetDirectoryName(ProjectConfig.FindFile(member)), member);
		var names   = StringComparer.OrdinalIgnoreCase;
		var paths   = IgnoreRules.PathNameComparer;
		
		// The root as the config file's entries see it: they are relative to the file's directory,
		// which may lie above the root.
		var prefix = sources.PathEntries.Length == 0 ? "" : Path.GetRelativePath(sources.PathDirectory, rootPath).Replace('\\', '/').Trim('/');
		
		if(prefix == ".")
			prefix = "";
		
		var matches = new List<IgnoreRuleMatch>();
		
		for(var from = 0; from < relative.Length; ) {
			
			var to = relative.IndexOf('/', from);
			
			if(to < 0)
				to = relative.Length;
			
			var here   = relative[..to];
			var parent = from == 0 ? "" : relative[..(from - 1)];
			var name   = relative[from..to];
			
			if(sources.BuiltIn.Contains(name, names))
				matches.Add(new(here, "built-in", name));
			
			if(sources.BuildOutput.Contains(name, names))
				matches.Add(new(here, "built-in (build output)", name));
			
			if(ownConfig && from >= gitStart && !ServerArgs.Current.IgnoreSpecified) {
				
				if(ownGit.Configured.Contains(name, names))
					matches.Add(new(here, $"{first}/{ProjectConfig.FileName}", name));
			}
			else if(sources.Configured.Contains(name, names))
				matches.Add(new(here, ServerArgs.Current.IgnoreSpecified ? "--ignore / ROSLYNMCP_IGNORE" : "config file", name));
			
			if(from >= gitStart) {
				
				var gitSource = isSet ? $"{first}/.gitignore" : ".gitignore";
				var gitHere   = here[gitStart..];
				
				if(ownGit.GitIgnoreNames.Contains(name, paths))
					matches.Add(new(here, gitSource, name));
				
				if(ownGit.GitIgnorePaths.Contains(gitHere, paths))
					matches.Add(new(here, gitSource, "/" + gitHere));
			}
			
			if(sources.Worktrees.Contains(here, paths))
				matches.Add(new(here, "linked git worktree", here));
			
			var inConfig       = prefix.Length == 0 ? here : $"{prefix}/{here}";
			var parentInConfig = parent.Length == 0 ? prefix : prefix.Length == 0 ? parent : $"{prefix}/{parent}";
			
			foreach(var configured in sources.PathEntries) {
				
				var matched = configured.StartsWith('!')                           ? paths.Equals(configured[1..], inConfig)
					: configured == "*"                                            ? parentInConfig.Length == 0
					: configured.EndsWith("/*", StringComparison.Ordinal)          ? paths.Equals(configured[..^2], parentInConfig)
					: paths.Equals(configured, inConfig);
				
				if(matched)
					matches.Add(new(here, configured.StartsWith('!') ? "config file (exception)" : "config file (path)", configured));
			}
			
			from = to + 1;
		}
		
		var exists = Directory.Exists(Path.Combine(rootPath, relative));
		
		// A directory the .gitignore alone hides is still searched for solutions and watched; the
		// answer says how far the hiding goes.
		var hiddenFrom = listing == IgnoreRules.PathState.Visible ? "nothing"
			: working == IgnoreRules.PathState.Visible           ? AppliesToListing
			: $"everything a walk from the root finds: {Walks} and the solutions below a root";
		
		var notes = new List<string>();
		
		if(!exists)
			notes.Add("No such directory exists at present; the answer is what the rules would make of it.");
		
		// Where the tool cannot change the list, it must not send the agent to itself.
		var found = ProjectConfig.FindFile(rootPath);
		
		if(ServerArgs.Current.IgnoreSpecified)
			notes.Add("The list in effect comes from --ignore or ROSLYNMCP_IGNORE and is changed where that is set, not with this tool.");
		else if(found.Length > 0 && !SecurityBoundary.PathComparer.Equals(System.IO.Path.GetDirectoryName(found), rootPath))
			notes.Add($"The config file in effect is '{found}', above the workspace root: its 'ignore' list is edited by hand, with entries relative to its own directory.");
		else if(listing != IgnoreRules.PathState.Visible
			&& matches.Where(match => match.Source != "config file (exception)").ToArray() is [{ Source: "config file" or "config file (path)" } own]
			&& !own.Entry.EndsWith('*'))
			
			// The config file's own entry hides it, and nothing else does: the entry is taken out,
			// not excepted from. Not where another rule hides the directory as well, which a
			// remove would leave hidden, nor for a wildcard, whose removal shows every sibling
			// where an exception shows the one directory asked about.
			notes.Add($"To bring it back, when the user asks: roslyn_ignore with action 'remove' and entry '{own.Entry}'.");
		else if(listing == IgnoreRules.PathState.Visible)
			notes.Add($"To hide it, when the user asks: roslyn_ignore with action 'add' and entry '{relative}'{(relative.Contains('/') ? "" : $" hides every directory named '{relative}', at any depth")}.");
		else if(IgnoreRules.TryNormalizePathEntry("!" + relative, out var exception, out var whyNot))
			notes.Add($"To bring it back, when the user asks: roslyn_ignore with action 'add' and entry '{exception}'. A file in it can also be read by its path as it is.");
		else
			notes.Add($"It cannot be brought back by an exception: {whyNot}.");
		
		if(isSet)
			notes.Add($"This root holds several solutions: its own .gitignore has no say, and a directory is judged by the .gitignore of the directory directly below the root that it lies in, and by that directory's own {ProjectConfig.FileName} when it has one (whose path entries are not shown here).");
		
		return new IgnoreExplainResult(relative, StateText(listing), hiddenFrom, [..matches], exists) { Hint = string.Join(" ", notes) };
	}
	
	// What a listing over a root of several solutions makes of a directory: the walk that
	// SolutionSet.Listing steers, one directory after another from the root, with the root's
	// own .gitignore left out at the top and each tree's own rules below it.
	IgnoreRules.PathState StateInSet(string rootPath, string relative)
	{
		var set = new SolutionSet.Listing(rootPath, logger);
		
		for(var from = 0; from < relative.Length; ) {
			
			var to = relative.IndexOf('/', from);
			
			if(to < 0)
				to = relative.Length;
			
			if(set.IsPruned(from == 0 ? [] : relative.AsSpan(0, from - 1), relative.AsSpan(from, to - from)))
				
				return IgnoreRules.PathState.Hidden;
			
			from = to + 1;
		}
		
		return set.HidesFilesOf(relative) ? IgnoreRules.PathState.Passage : IgnoreRules.PathState.Visible;
	}
	
	static string StateText(IgnoreRules.PathState state) => state switch {
		
		IgnoreRules.PathState.Visible => "visible",
		IgnoreRules.PathState.Passage => "walked through: nothing of its own is listed, a directory below it is an exception",
		_                             => "hidden",
	};
	
	// ── add, remove ────────────────────────────────────────────────────────
	
	async Task<ToolResult> ChangeAsync(bool add, string? entry, string projectPath, string rootPath, SecurityBoundary boundary)
	{
		var verb = add ? "add" : "remove";
		
		if(string.IsNullOrWhiteSpace(entry))
			
			return new ErrorResult($"action '{verb}' needs entry: a directory name, a path relative to the workspace root, or an exception ('!a/b').");
		
		// The file's list is not what is in effect. An entry saved now would change nothing in this
		// session, and the answer could not show what it does.
		if(ServerArgs.Current.IgnoreSpecified)
			
			return new IgnoreRefusal("ignore_overridden",
				$"The ignore list of this server comes from --ignore or ROSLYNMCP_IGNORE ({string.Join(", ", ServerArgs.Current.IgnoreNames)}), which replaces the 'ignore' list of {ProjectConfig.FileName} as a whole. Nothing was written.",
				$"Change the list where it is set, in the client's server configuration, or take it out there and restart the server; then the file's list is in effect and roslyn_ignore can change it.");
		
		if(!TryNormalizeEntry(entry, asWritten: false, out var normalized, out var isPath, out var reason))
			
			return new IgnoreRefusal("invalid_entry",
				$"'{entry}' cannot be an ignore entry: {reason}. Nothing was written.",
				"An entry is a directory name ('generated': every directory of that name), a path below the workspace root ('docs/api', 'samples/*'), or an exception for one directory ('!Packages/Wanted').");
		
		var found      = ProjectConfig.FindFile(rootPath);
		var configPath = Path.Combine(rootPath, ProjectConfig.FileName);
		
		// A config file above the root is the one in effect, and it is outside the workspace. A
		// new file in the root would be nearer and so replace it as a whole, its other keys too.
		if(found.Length > 0 && !SecurityBoundary.PathComparer.Equals(Path.GetDirectoryName(found), rootPath))
			
			return new IgnoreRefusal("config_above_root",
				$"The config file in effect is '{found}', above the workspace root, and a file outside the workspace is not written. Nothing was written.",
				$"Edit the 'ignore' list of that file by hand; it is read again within a second. Its entries are relative to its own directory.");
		
		if(!boundary.IsPathAllowed(configPath))
			
			return new IgnoreRefusal("config_outside_workspace", $"'{configPath}' is not a path the workspace allows. Nothing was written.", null);
		
		string?  original = null;
		System.Text.Encoding encoding = FileWriter.Utf8NoBom;
		
		try {
			
			var info = new FileInfo(configPath);
			
			// The parser makes nothing of a config file that is a link, since a committed link can
			// lead anywhere; a write through one would land there.
			if(info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
				
				return new IgnoreRefusal("config_is_link", $"{ProjectConfig.FileName} in the workspace root is a symbolic link or another reparse point. The server does not read such a file, and does not write through it. Nothing was written.", null);
			
			if(info.Exists) {
				
				// The file is written back in its own encoding, byte order mark included (#601).
				(original, encoding) = await FileReader.ReadForEditAsync(configPath, ProjectConfig.MaxFileSize);
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return ReadFailure(ex);
		}
		
		JsonObject root;
		JsonArray  list;
		
		try {
			
			// An empty file is no config to the server, and an object without keys to this write.
			var parsed = string.IsNullOrWhiteSpace(original) ? new JsonObject() : JsonNode.Parse(original, documentOptions: Lenient);
			
			if(parsed is not JsonObject asObject)
				
				return Unreadable("its root is not a JSON object");
			
			root = asObject;
			
			// The first look at a key is where a JsonObject finds out that the text has one
			// twice, and throws: inside the try, or the call ends as an error of the server.
			if(root["ignore"] is not null and not JsonArray)
				
				return Unreadable("its 'ignore' is not an array");
			
			list = root["ignore"] as JsonArray ?? [];
		}
		catch(Exception ex) when(ex is JsonException or ArgumentException) {
			
			return Unreadable(ex is JsonException ? ex.Message : "it has a key twice");
		}
		
		// Paths as the rules match them, by the file system's rule for case; names without
		// regard to case, as the rules take them everywhere.
		var same    = isPath ? IgnoreRules.PathNameComparer : StringComparer.OrdinalIgnoreCase;
		var present = false;
		
		// Counted as the parser counts: distinct entries, of which it reads a fixed number. Its
		// rule for distinct, not the one entries are matched by: paths that differ in case are
		// two to the parser on every system, and counting them as one let an entry past the
		// limit be reported as added and then be dropped.
		var counted = new HashSet<string>(isPath ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
		
		// Compared as the parser reads them: an entry written 'docs\api\' in the file is 'docs/api',
		// and one written './docs/api' is none, since the parser drops it. Counting that one as
		// present answered "already there" for a directory that stayed listed.
		for(var index = list.Count - 1; index >= 0; index--) {
			
			var text = list[index] is JsonValue value && value.TryGetValue<string>(out var written) ? written : null;
			
			if(!TryNormalizeEntry(text, asWritten: true, out var existing, out var existingIsPath, out _) || existingIsPath != isPath)
				continue;
			
			counted.Add(existing);
			
			if(!same.Equals(existing, normalized))
				continue;
			
			present = true;
			
			if(!add)
				list.RemoveAt(index);
		}
		
		var fileLabel = ProjectConfig.FileName;
		
		if(add && present)
			
			return new IgnoreChangeResult(false, verb, normalized, fileLabel, $"'{normalized}' is already in the 'ignore' list of {fileLabel}. Nothing was written.", null);
		
		if(!add && !present)
			
			return NotInFile(normalized, isPath, rootPath);
		
		if(add) {
			
			if(counted.Count >= IgnoreRules.MaxConfiguredNames)
				
				return new IgnoreRefusal("too_many_entries", $"The 'ignore' list of {fileLabel} already has {counted.Count} {(isPath ? "paths" : "names")}, and the server reads {IgnoreRules.MaxConfiguredNames} of each at most. Nothing was written.", "Take an entry out first (action 'remove').");
			
			list.Add(JsonValue.Create(normalized));
			
			if(root["ignore"] is null)
				root["ignore"] = list;
		}
		else if(list.Count == 0)
			root.Remove("ignore");
		
		// The formatting of setup-project, which writes this file too, so that the two do not
		// rewrite each other's output; the line endings of the file as it was.
		var output = root.ToJsonString(WriteOptions).Replace("\r\n", "\n") + "\n";
		
		if(original?.Contains("\r\n") ?? OperatingSystem.IsWindows())
			output = output.Replace("\n", "\r\n");
		
		// A config in a legacy code page keeps it (#601): an entry it cannot hold refuses the change,
		// where the encoder wrote '?' into the committed file.
		if(!FileWriter.TryEncode(output, encoding, out var bytes, out var unencodable))
			
			return Unencodable(fileLabel, unencodable!, encoding);
		
		var (backupToken, backupError) = await SaveBackupsAsync(
			backups, configPath, projectPath, "roslyn_ignore", bytes,
			skipPre: original is null, fileState: original is null ? "created" : "modified");
		
		if(backupError is not null)
			
			return backupError;
		
		try {
			
			await workspace.WriteAndInvalidate(projectPath, configPath, () => FileWriter.ReplaceAtomicAsync(configPath, bytes));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return new ErrorResult($"Write failed — '{fileLabel}' may be in an inconsistent state: {ex.Message}.", BackupRecoveryHint(fileLabel, newFile: original is null));
		}
		
		// Before the rules are asked for below: the config in the cache is the one from before
		// the write, the default workspace may have been found in a directory that is now hidden,
		// and a kept page was listed under the old rules.
		workspace.ConfigChanged();
		
		logger.LogInfo("Ignore", $"{(add ? "Added" : "Removed")} '{normalized}' {(add ? "to" : "from")} the ignore list of {configPath}");
		
		var cautions = new List<string>();
		var effect   = Effect(add, normalized, isPath, rootPath, workspace.SolutionSetContext(projectPath) is not null, cautions);
		
		if(original is not null && HasCommentsOrTrailingCommas(original))
			cautions.Add($"{fileLabel} had comments or trailing commas, which a rewrite of the file does not keep; the backup token restores the file as it was.");
		
		return new IgnoreChangeResult(true, verb, normalized, fileLabel, effect, backupToken) {
			
			Caution = cautions.Count == 0 ? null : string.Join(" ", cautions),
			Hint    = $"Saved to {fileLabel} in the workspace root: it holds for the next session and for everyone who shares the file. Tell the user what changed.",
		};
		
		IgnoreRefusal Unreadable(string why)
			=> new("config_unreadable",
				$"{ProjectConfig.FileName} in the workspace root cannot be changed: {why}. Nothing was written.",
				"Correct the file by hand: a JSON object whose 'ignore', when present, is an array of strings.");
	}
	
	static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
	
	static readonly JsonSerializerOptions WriteOptions = new() {
		
		WriteIndented = true,
		Encoder       = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};
	
	// Whether a file the lenient parser took is one the strict parser refuses: then it holds
	// something a rewrite drops.
	static bool HasCommentsOrTrailingCommas(string text)
	{
		try {
			
			using var strict = JsonDocument.Parse(text);
			
			return false;
		}
		catch(JsonException) {
			
			return true;
		}
	}
	
	/// <summary>
	///     An entry as the config parser reads it: a path (<see cref="IgnoreRules.TryNormalizePathEntry(string?, out string, out string)"/>)
	///     or a bare name. A leading <c>./</c> is taken off first, since "ignore ./docs/api" is how
	///     a directory is named in conversation, and a <c>.</c> part is otherwise refused. Not
	///     with <paramref name="asWritten"/>, for an entry already in the file, which counts as
	///     the parser takes it and not as the tool would have written it.
	/// </summary>
	static bool TryNormalizeEntry(string? entry, bool asWritten, out string normalized, out bool isPath, out string reason)
	{
		normalized = "";
		isPath     = false;
		reason     = "it is empty";
		
		if(string.IsNullOrWhiteSpace(entry))
			
			return false;
		
		var text    = entry.Trim();
		var negated = text.StartsWith('!');
		
		if(negated)
			text = text[1..];
		
		while(!asWritten && (text.StartsWith("./", StringComparison.Ordinal) || text.StartsWith(".\\", StringComparison.Ordinal)))
			text = text[2..];
		
		if(negated)
			text = "!" + text;
		
		isPath = IgnoreRules.LooksLikePathEntry(text);
		
		if(isPath)
			
			return IgnoreRules.TryNormalizePathEntry(text, out normalized, out reason);
		
		var name = text.TrimEnd('/', '\\');
		
		if(!IgnoreRules.IsValidConfiguredName(name)) {
			
			reason = "a name is one directory name, without a separator or a wildcard, and not '.' or '..'";
			
			return false;
		}
		
		normalized = name;
		reason     = "";
		
		return true;
	}
	
	// A remove of an entry the file does not hold. The rule may still be in effect from another
	// source, which is what the agent has to be told: it was asked to bring a directory back.
	ToolResult NotInFile(string normalized, bool isPath, string rootPath)
	{
		var sources = IgnoreRules.ForRoot(rootPath, logger).Sources;
		var names   = StringComparer.OrdinalIgnoreCase;
		var paths   = IgnoreRules.PathNameComparer;
		
		var from = isPath ? (sources.GitIgnorePaths.Contains(normalized, paths) ? "the root .gitignore" : null)
			: sources.BuiltIn.Contains(normalized, names) || sources.BuildOutput.Contains(normalized, names) ? "the server's built-in list"
			: sources.GitIgnoreNames.Contains(normalized, paths)                                             ? "the root .gitignore"
			: null;
		
		return from is null
			? new IgnoreRefusal("not_in_config",
				$"'{normalized}' is not in the 'ignore' list of {ProjectConfig.FileName}. Nothing was written.",
				"roslyn_ignore with action 'list' shows the entries in effect and where each comes from.")
			: new IgnoreRefusal("not_in_config",
				$"'{normalized}' is not in the 'ignore' list of {ProjectConfig.FileName}: the rule comes from {from}, which this tool does not change. Nothing was written.",
				"To bring one directory back, add an exception for it: action 'add' with entry '!path/to/directory' (not for .git, .vs, node_modules, bin or obj).");
	}
	
	// What the change did, said from the rules as they are after it, not from the entry alone:
	// an entry can be saved and still change nothing a walk sees.
	string Effect(bool add, string normalized, bool isPath, string rootPath, bool isSet, List<string> cautions)
	{
		var rules  = IgnoreRules.ForRoot(rootPath, logger);
		var loaded = workspace.DescribeWatching();
		var hides  = add && !normalized.StartsWith('!');
		
		// The workspaces this root's rules have to do with: loaded from the root or from below it.
		// The server holds others, of which nothing is to be said here.
		var here = loaded.Any(held => SecurityBoundary.IsUnderDirectory(held.Root, rootPath));
		
		// A walk of the directories is what the rules steer. The documents of a loaded workspace
		// are not found by one: every symbol tool, and a search of the workspace's C# source, go on
		// answering from a file a project compiles, wherever it lies. A search over a root of
		// several solutions is the exception: it reads every file from disk, by a walk.
		if(hides && here)
			cautions.Add(isSet
				? "Source files that a loaded project compiles are still analysed, and found by a search that names their solution or a file in it; a search over this whole root reads from disk and leaves them out."
				: "Source files that a loaded project compiles are still searched and analysed: the entry decides what a walk of the directories finds, not what a project compiles.");
		
		if(!isPath) {
			
			if(here)
				cautions.Add($"A workspace that is already loaded keeps its rules for names: it {(add ? "still watches such directories, and an AdhocWorkspace still holds their sources" : "does not watch such directories yet")}, until roslyn_reload.");
			
			if(isSet)
				cautions.Add($"A directory directly below this root that has a {ProjectConfig.FileName} of its own goes by that file's list inside it, not by this one.");
			
			return add
				? $"Every directory named '{normalized}' below the root, at any depth, is now left out of {Walks}, and of a workspace loaded from now on."
				: $"Directories named '{normalized}' are no longer ignored by this entry; another rule may still hide one (action 'list' with path).";
		}
		
		if(normalized == "*" || normalized.EndsWith("/*", StringComparison.Ordinal)) {
			
			var inside = normalized == "*" ? "the root" : $"'{normalized[..^2]}'";
			
			return add
				? $"Every directory directly inside {inside} is now hidden from {Walks} and the solutions below the root, except one an exception names."
				: $"The directories directly inside {inside} are no longer hidden by this entry; another rule may still hide one (action 'list' with path).";
		}
		
		var directory = normalized.TrimStart('!');
		var full      = Path.Combine(rootPath, directory);
		var state     = StateText(isSet ? StateInSet(rootPath, directory) : rules.StateOf(IgnoreRules.Tier.Listing, directory));
		
		if(!Directory.Exists(full))
			cautions.Add($"'{directory}' names no directory at present.");
		
		// A solution loaded from inside a directory that is now hidden stays loaded: nothing
		// unloads a workspace for a rule, and its files can still be named by their paths.
		if(hides && loaded.Any(held => SecurityBoundary.IsUnderDirectory(held.Root, full)))
			cautions.Add($"A workspace loaded from inside '{directory}' stays loaded until it is pushed out of the cache or roslyn_reload is called.");
		
		return $"'{directory}' is now {state} for {Walks} and the solutions below the root.";
	}
	
	// ── paths ───────────────────────────────────────────────────────────────
	
	// A path or entry as the other tools give it, from the root of a set above the workspace
	// (#626), taken back to the workspace's own directory, which the config file's entries are
	// relative to. Left as given where that reading is not inside the workspace (a bare name, a
	// path relative to the workspace already), and where the path names a directory from the
	// workspace that the root's reading does not. Refused, with the reason in refusal, where both
	// readings name a directory, and for an entry that would lose its path: 'Alpha/Docs' taken back
	// is 'Docs', which as an entry is a name and hides every directory called that.
	static string? FromReportRoot(string? value, string reportRoot, string ownRoot, bool isEntry, out string? refusal)
	{
		refusal = null;
		
		if(string.IsNullOrWhiteSpace(value))
			
			return value;
		
		var trimmed = value.Trim();
		var negated = trimmed.StartsWith('!');
		var body    = negated ? trimmed[1..] : trimmed;
		
		if(body.Length == 0 || Path.IsPathRooted(body))
			
			return value;
		
		try {
			
			var fromReport = Path.GetFullPath(Path.Combine(reportRoot, body));
			var fromOwn    = Path.GetFullPath(Path.Combine(ownRoot, body));
			
			if(!SecurityBoundary.IsUnderDirectory(fromReport, ownRoot) || SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(fromReport), Path.TrimEndingDirectorySeparator(ownRoot))
				|| Directory.Exists(fromOwn) && !Directory.Exists(fromReport))
				
				return value;
			
			var relative = Path.GetRelativePath(ownRoot, fromReport).Replace('\\', '/');
			
			if(Directory.Exists(fromOwn) && Directory.Exists(fromReport)) {
				
				// What picks each: the first as the config file has it, which read from the root lies
				// outside the workspace and is kept; the second as the root has it, which the workspace's
				// directory does not have, and which is taken back to it.
				// An entry keeps its '!', and an entry of one part is a name, every directory so called,
				// so the first of the two is not offered as one.
				var mark     = isEntry && negated ? "!" : "";
				var fromRoot = mark + Path.GetRelativePath(reportRoot, fromOwn).Replace('\\', '/');
				var both     = $"'{value}' names two directories: '{relative}' in the solution's directory, read from the root of the solution set as other answers name paths, and '{Path.GetRelativePath(ownRoot, fromOwn).Replace('\\', '/')}' in it, read from the solution's directory.";
				
				refusal = isEntry && !relative.Contains('/')
					? $"{both} Pass '{fromRoot}' for the second; the first, directly in the solution's directory, cannot be named apart from every other directory called '{relative}'."
					: $"{both} Pass '{mark}{relative}' for the first or '{fromRoot}' for the second.";
				
				return null;
			}
			
			if(isEntry && !relative.Contains('/')) {
				
				refusal = relative == "*"
					? $"'{value}' is every directory directly in the solution's directory, which no entry says: '*' alone is not an entry."
					: $"'{value}' is '{relative}' directly in the solution's directory, and an entry of one part is a name, every directory called '{relative}' at any depth; one directory directly in the solution's directory cannot be named apart from the others. Pass the name '{relative}' if every such directory is meant.";
				
				return null;
			}
			
			return negated ? "!" + relative : relative;
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
			
			return value;
		}
	}
	
	static string Relative(string rootPath, string fullPath)
	{
		var relative = Path.GetRelativePath(rootPath, fullPath).Replace('\\', '/');
		
		return relative.StartsWith("../", StringComparison.Ordinal) ? fullPath : relative;
	}
	
	// A directory given by the agent as a path below the root, with forward slashes; empty for
	// the root itself, null for a path that is not below it.
	static string? RelativeDirectory(string rootPath, string path)
	{
		try {
			
			var full     = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(rootPath, path.Trim()));
			var relative = Path.GetRelativePath(rootPath, full).Replace('\\', '/').Trim('/');
			
			return relative == "."                                                   ? ""
				: relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null
				: relative;
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException) {
			
			return null;
		}
	}
}

/// <summary>One source of ignore rules, with what it applies to and its entries as the source has them.</summary>
internal sealed record IgnoreRuleGroup(string Source, [property: JsonPropertyName("applies_to")] string AppliesTo, string[] Entries);

/// <summary>The rules in effect for a root (<c>roslyn_ignore</c>, action <c>list</c>).</summary>
internal sealed record IgnoreListResult(IgnoreRuleGroup[] Rules, [property: JsonPropertyName("config_file")] string? ConfigFile) : ToolResult;

/// <summary>A rule that names a directory on the way to the one asked about.</summary>
internal sealed record IgnoreRuleMatch(string Directory, string Source, string Entry);

/// <summary>What the rules make of one directory (<c>roslyn_ignore</c>, action <c>list</c> with a path).</summary>
internal sealed record IgnoreExplainResult(
	string Path,
	string State,
	[property: JsonPropertyName("hidden_from")]   string            HiddenFrom,
	[property: JsonPropertyName("rules_on_path")] IgnoreRuleMatch[] RulesOnPath,
	bool Exists) : ToolResult;

/// <summary>An entry added to or taken out of the config file's list, or found to be there already.</summary>
internal sealed record IgnoreChangeResult(bool Applied, string Action, string Entry, string File, string Effect, [property: JsonPropertyName("backup_token")] string? BackupToken) : ToolResult
{
	/// <summary>The log's short form of the outcome.</summary>
	internal string Detail() => Applied ? $"{Action} '{Entry}'" : $"{Action} '{Entry}': nothing to do";
}

/// <summary>
///     A change that was refused. <c>error</c> is a code an agent can tell the reasons apart by,
///     as the other structured refusals have it (<c>ignore_overridden</c>, <c>invalid_entry</c>,
///     <c>config_above_root</c>, <c>config_outside_workspace</c>, <c>config_is_link</c>,
///     <c>config_unreadable</c>, <c>not_in_config</c>, <c>too_many_entries</c>, and for a path of
///     <c>list</c> that names two directories, <c>ambiguous_path</c>), and
///     <c>message</c> says what happened.
/// </summary>
internal sealed record IgnoreRefusal : ErrorResult
{
	public IgnoreRefusal(string code, string message, string? hint)
		: base(code, hint)
	{
		Message = message;
	}
	
	/// <summary>What was refused and why; always ends by saying that nothing was written.</summary>
	public string Message { get; }
}
