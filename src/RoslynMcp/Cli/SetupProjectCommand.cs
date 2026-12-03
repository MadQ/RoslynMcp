using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoslynMcp.Cli;

/// <summary>
///     Implements the <c>madq-roslynmcp setup-project</c> subcommand. Writes committable
///     per-project files to the nearest git repository root: a hook file under <c>.github/hooks/</c>,
///     where Copilot CLI loads hook files from, enabling tool guidance for .cs file operations, and (opt-in) a
///     <c>.madq_roslynmcp.json</c> server config holding commit-worthy server settings
///     (<c>elicit</c>, <c>workspace</c>, <c>vsVersion</c>, <c>codeActions</c>) that the server folds in where no
///     CLI arg or env var was given — see <see cref="ProjectConfig"/>. And (opt-in) the skill for
///     Claude Code, <c>.claude/skills/roslynmcp/SKILL.md</c> — see <see cref="AgentSkill"/>.
/// </summary>
internal class SetupProjectCommand : CliCommand
{
	public static int Run()
	{
		var repoRoot = FindRepoRoot(Environment.CurrentDirectory);
		
		if(repoRoot is null) {
			
			Console.WriteLine();
			Console.WriteLine("  ✗ Could not find a git repository root from the current directory.");
			Console.WriteLine("    Run '" + ToolCommand.Name + " setup-project' from inside a git repository.")
			;
			Console.WriteLine()
			;
			
			return 1;
		}
		
		var githubDir = Path.Combine(repoRoot, ".github");
		var hooksDir  = Path.Combine(githubDir, "hooks");
		
		Directory.CreateDirectory(hooksDir);
		
		// Copilot CLI loads the hook files of .github/hooks. Up to #310 the file was written one
		// directory up, where nothing reads it.
		var hookFile   = Path.Combine(hooksDir, "roslynmcp.json");
		var legacyFile = Path.Combine(githubDir, "roslynmcp.json");
		
		// The hook reads tool event JSON from stdin and writes guidance for .cs file operations.
		// See ToolCommand.HookCommand for why this is the bare command name (not `dotnet …`
		// and not an absolute path — this file is committed and shared across contributors).
		const string hookCommand = ToolCommand.HookCommand;
		
		var (hookOutcome, backupPath) = InstallHook(hookFile, hookCommand);
		
		var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, hookFile);
		
		Console.WriteLine();
		Console.WriteLine(hookOutcome switch {
			
			HookFileOutcome.Created   => $"  ✓ Wrote project hook: {relativePath}",
			HookFileOutcome.Unchanged => $"  ✓ Project hook is up to date: {relativePath}",
			_                         => $"  ✓ Updated project hook: {relativePath}",
		});
		
		if(backupPath is not null)
			Console.WriteLine($"      Backup: {Path.GetRelativePath(Environment.CurrentDirectory, backupPath)}");
		
		if(RetireLegacyHookFile(legacyFile) is { } retired)
			Console.WriteLine($"  ✓ {retired} {Path.GetRelativePath(Environment.CurrentDirectory, legacyFile)}: Copilot CLI reads hook files from .github/hooks/ only.");
		
		var wroteConfig = ConfigureServerConfig(repoRoot);
		var hasSkill    = ConfigureSkill(repoRoot);
		
		Console.WriteLine();
		Console.WriteLine(wroteConfig
			? "  Commit .github/hooks/roslynmcp.json and " + ProjectConfig.FileName + " so all project contributors benefit."
			: "  Commit .github/hooks/roslynmcp.json so all project contributors benefit.");
		Console.WriteLine("  The hook guides agents to prefer roslyn_* tools for .cs files —");
		Console.WriteLine("  no file operations are blocked.");
		
		if(hasSkill)
			Console.WriteLine("  Commit " + AgentSkill.RelativePath.Replace('\\', '/') + " too: Claude Code lists a project's skills in every session there.");
		
		if(wroteConfig) {
			
			Console.WriteLine();
			Console.WriteLine("  Note: --elicit/--workspace/--vs-version/--code-actions args in an agent's global MCP config (written by");
			Console.WriteLine("  '" + ToolCommand.Name + " setup') override the project file. Precedence:");
			Console.WriteLine("  CLI arg > env var > project file > default. Running servers read the file");
			Console.WriteLine("  again when it changes, except for workspace and vsVersion, which apply when a");
			Console.WriteLine("  workspace is next loaded (roslyn_reload). How MSBuild was set up stays for the");
			Console.WriteLine("  life of the process: once a workspace has loaded, a change that needs it set up");
			Console.WriteLine("  differently (sdk <-> vs, out of adhoc, another vsVersion) takes a restart.");
		}
		
		if(ExecutablePath is null) {
			
			Console.WriteLine();
			Console.WriteLine("  ⚠ '" + ToolCommand.HookCommand + "' must be available in PATH for the hook to work.");
			Console.WriteLine("    Install globally: dotnet tool install -g " + ToolCommand.PackageId);
		}
		
		Console.WriteLine();
		Console.WriteLine($"  RoslynMcp v{CurrentVersion} — feedback & issues: https://github.com/MadQ/RoslynMcp");
		Console.WriteLine();
		
		return 0;
	}
	
	// Prompts for the commit-worthy server settings and writes them to .madq_roslynmcp.json at
	// the repo root — the file ProjectConfig discovers by walking up from each request's project
	// path. Reruns preserve earlier choices (prompt defaults reflect the existing file) and any
	// unknown keys in it, and a rerun whose answers change nothing leaves the file as it is.
	// Returns whether the repository has the config file after the run.
	static bool ConfigureServerConfig(string repoRoot)
	{
		var configPath = Path.Combine(repoRoot, ProjectConfig.FileName);
		var exists     = File.Exists(configPath);
		
		var root        = new JsonObject();
		var parseFailed = false;
		
		if(exists) {
			
			try {
				
				var parsed = JsonNode.Parse(FileReader.ReadAllText(configPath, FileReader.ConfigLimit), documentOptions: new JsonDocumentOptions {
					
					AllowTrailingCommas = true,
					CommentHandling     = JsonCommentHandling.Skip,
				});
				
				if(parsed is JsonObject obj)
					root = obj;
				else {
					
					parseFailed = true;
					Console.WriteLine($"  ⚠ Existing {ProjectConfig.FileName} is not a JSON object — starting fresh (backup kept).");
				}
			}
			catch(Exception ex) {
				
				parseFailed = true;
				Console.WriteLine($"  ⚠ Could not parse existing {ProjectConfig.FileName} ({ex.Message}) — starting fresh (backup kept).");
			}
			
			// Immediately backup a corrupted/unparseable file before prompting — if the user
			// presses Enter through defaults, we won't silently overwrite their broken-but-maybe-
			// recoverable config with a minimal stub.
			if(parseFailed) {
				
				var errorBackupPath = configPath + ".error.bak";
				
				try {
					
					File.Copy(configPath, errorBackupPath, overwrite: true);
					Console.WriteLine($"      Saved unreadable file to: {Path.GetRelativePath(Environment.CurrentDirectory, errorBackupPath)}");
				}
				catch(Exception ex) {
					
					Console.WriteLine($"      ⚠ Could not backup unreadable file ({ex.Message})");
				}
			}
		}
		
		// The file as it was read, to tell at the end whether the answers changed anything.
		var before = exists && !parseFailed ? root.DeepClone() : null;
		
		// Current values drive the prompt defaults so a rerun preserves earlier choices.
		var currentElicit = root["elicit"] is JsonValue elicitNode
			&& elicitNode.TryGetValue<bool>(out var existingElicit)
			&& existingElicit;
		
		var currentWorkspace = root["workspace"] is JsonValue workspaceNode
			&& workspaceNode.TryGetValue<string>(out var existingWorkspace)
			? existingWorkspace.ToLowerInvariant()
			: "auto";
		
		if(currentWorkspace is not ("sdk" or "vs" or "adhoc"))
			currentWorkspace = "auto";
		
		// A bare number (17) is valid JSON for a major version too — accept both spellings
		// from an existing file, and drop anything the server would refuse to load.
		var currentVsVersion = root["vsVersion"] is JsonValue vsVersionNode
			? vsVersionNode.TryGetValue<string>(out var existingVsVersion)
				? existingVsVersion.Trim()
				: vsVersionNode.ToJsonString()
			: "";
		
		if(!VsVersionPin.TryNormalize(currentVsVersion, out _))
			currentVsVersion = "";
		
		// Same explanation as the global setup wizard's --elicit prompt, scoped per-project.
		Console.WriteLine();
		Console.WriteLine("  On an ambiguous symbol match, roslyn_preview_rename / roslyn_change_signature");
		Console.WriteLine("  return a structured candidate list the agent resolves on its own (default).");
		Console.WriteLine("  With elicitation they instead ask you to pick — but only in MCP clients that");
		Console.WriteLine("  support elicitation (Claude Code/Desktop do; many others don't and silently");
		Console.WriteLine("  fall back to the candidate list).");
		Console.Write($"  Enable interactive elicitation for this project? [{(currentElicit ? "Y/n" : "y/N")}]: ");
		
		var elicitAnswer = Console.ReadLine()?.Trim() ?? "";
		
		bool elicit;
		
		if(elicitAnswer.Equals("y", StringComparison.OrdinalIgnoreCase) ||
		   elicitAnswer.Equals("yes", StringComparison.OrdinalIgnoreCase))
			
			elicit = true;
		
		else if(elicitAnswer.Equals("n", StringComparison.OrdinalIgnoreCase) ||
		        elicitAnswer.Equals("no", StringComparison.OrdinalIgnoreCase))
			
			elicit = false;
		
		else
			// Enter (or anything unrecognized) keeps the current value.
			elicit = currentElicit;
		
		Console.WriteLine();
		Console.WriteLine("  Pin the MSBuild workspace mode for this repo: sdk (modern SDK-style projects),");
		Console.WriteLine("  vs (.NET Framework via Visual Studio MSBuild), adhoc (no MSBuild, reduced");
		Console.WriteLine("  semantics); auto detects per project.");
		Console.Write($"  Workspace mode for this project (auto/sdk/vs/adhoc) [{currentWorkspace}]: ");
		
		var workspaceAnswer = Console.ReadLine()?.Trim().ToLowerInvariant() ?? "";
		
		string workspace;
		
		switch(workspaceAnswer) {
			
			case "auto":
			case "sdk":
			case "vs":
			case "adhoc":
				workspace = workspaceAnswer;
				break;
			
			case "":
				workspace = currentWorkspace;
				break;
			
			default:
				Console.WriteLine($"    Unrecognized mode '{workspaceAnswer}' — keeping '{currentWorkspace}'.");
				workspace = currentWorkspace;
				break;
		}
		
		// The configuration the workspace is loaded, restored and built under (#603). A value the
		// server would refuse counts as none, and is taken out of the file below.
		var hadConfiguration     = root.ContainsKey("configuration");
		var currentConfiguration = root["configuration"] is JsonValue configurationNode
			&& configurationNode.TryGetValue<string>(out var existingConfiguration)
			&& BuildSettings.InvalidConfiguration(existingConfiguration) is null
			? existingConfiguration
			: "";
		
		var configuration = currentConfiguration;
		
		// An AdhocWorkspace evaluates no project, so there is nothing a configuration would apply to.
		if(workspace != "adhoc") {
			
			var currentConfigurationLabel = currentConfiguration.Length > 0 ? currentConfiguration : "none";
			
			Console.WriteLine();
			Console.WriteLine("  The configuration the server loads, restores and builds this repo under. Set it when");
			Console.WriteLine("  the solution is worked on in another configuration than Debug (one whose package or");
			Console.WriteLine("  project references differ). Enter keeps the current value; 'none' clears it.");
			Console.Write($"  Configuration [{currentConfigurationLabel}]: ");
			
			var configurationAnswer = Console.ReadLine()?.Trim() ?? "";
			
			if(configurationAnswer.Equals("none", StringComparison.OrdinalIgnoreCase))
				configuration = "";
			
			else if(configurationAnswer.Length > 0) {
				
				if(BuildSettings.InvalidConfiguration(configurationAnswer) is { } notAName)
					Console.WriteLine($"    '{configurationAnswer}' is not used ({notAName}) — keeping '{currentConfigurationLabel}'.");
				else
					configuration = configurationAnswer;
			}
		}
		
		// Only offer the Visual Studio version pin where it can matter: VS-mode loads, or a pin
		// already committed that the user may want to change or clear.
		var vsVersion = currentVsVersion;
		
		if(workspace == "vs" || currentVsVersion.Length > 0) {
			
			var currentVsVersionLabel = currentVsVersion.Length > 0 ? currentVsVersion : "none";
			
			Console.WriteLine();
			Console.WriteLine("  Pin the Visual Studio version used to load legacy (.NET Framework) projects:");
			Console.WriteLine("  a major like 17 (VS 2022), a major.minor like 17.14, or a vswhere range like");
			Console.WriteLine("  [17.0,18.0). Use this when the newest installed Visual Studio breaks the load.");
			Console.WriteLine("  Enter keeps the current value; 'none' clears the pin (newest VS wins).");
			Console.Write($"  Visual Studio version pin [{currentVsVersionLabel}]: ");
			
			var vsVersionAnswer = Console.ReadLine()?.Trim() ?? "";
			
			if(vsVersionAnswer.Equals("none", StringComparison.OrdinalIgnoreCase))
				vsVersion = "";
			
			else if(vsVersionAnswer.Length > 0) {
				
				// Stored as typed — "17" reads better in a committed file than "[17.0,18.0)";
				// the server normalizes on load.
				if(VsVersionPin.TryNormalize(vsVersionAnswer, out _))
					vsVersion = vsVersionAnswer;
				else
					Console.WriteLine($"    Unrecognized version '{vsVersionAnswer}' — keeping '{currentVsVersionLabel}'.");
			}
		}
		
		// Roslyn's code refactorings and fixes (#389): on by default, with the project's own analyzer
		// packages as a source; a team can turn either off here, or add provider packages. Packages
		// resolve from each contributor's local NuGet cache and need no trust. Assembly paths are not
		// offered: a committed path runs only once each user trusts it, so it is theirs to type by hand.
		var codeActionsSection = root[CodeActionConfig.SectionName] as JsonObject;
		var section            = codeActionsSection ?? new JsonObject();
		
		var currentCodeActions = section["enabled"] is not JsonValue enabledNode
			|| !enabledNode.TryGetValue<bool>(out var existingEnabled)
			|| existingEnabled;
		
		var currentProjectProviders = section["projectProviders"] is not JsonValue projectProvidersNode
			|| !projectProvidersNode.TryGetValue<bool>(out var existingProjectProviders)
			|| existingProjectProviders;
		
		var currentPackages = section["providers"] is JsonArray existingProviders
			? existingProviders.OfType<JsonObject>()
				.Select(entry => entry["package"] is JsonValue packageNode && packageNode.TryGetValue<string>(out var id) ? id.Trim() : null)
				.Where(id => !string.IsNullOrEmpty(id))
				.Select(id => id!)
				.ToArray()
			: [];
		
		Console.WriteLine();
		Console.WriteLine("  roslyn_list_refactorings, roslyn_preview_refactoring and roslyn_preview_code_fix run");
		Console.WriteLine("  Roslyn's own refactorings and fixers (Move type to file, Extract method, …) and the");
		Console.WriteLine("  ones shipped in this project's analyzer packages.");
		Console.Write($"  Enable Roslyn's code actions for this project? [{(currentCodeActions ? "Y/n" : "y/N")}]: ");
		
		var codeActions      = YesNo(Console.ReadLine(), currentCodeActions);
		var projectProviders = currentProjectProviders;
		var packages         = currentPackages;
		
		if(codeActions) {
			
			Console.WriteLine();
			Console.Write($"  Also load refactoring and fix providers from the project's analyzer packages? [{(currentProjectProviders ? "Y/n" : "y/N")}]: ");
			
			projectProviders = YesNo(Console.ReadLine(), currentProjectProviders);
			
			Console.WriteLine();
			Console.WriteLine("  Extra provider packages by NuGet id, comma-separated (resolved from the local package");
			Console.WriteLine("  cache, so each contributor needs them restored). Enter keeps the current list; 'none'");
			Console.WriteLine("  clears it.");
			Console.Write($"  Provider packages [{(currentPackages.Length == 0 ? "none" : string.Join(", ", currentPackages))}]: ");
			
			var packagesAnswer = Console.ReadLine()?.Trim() ?? "";
			
			if(packagesAnswer.Equals("none", StringComparison.OrdinalIgnoreCase))
				packages = [];
			
			else if(packagesAnswer.Length > 0)
				packages = [..packagesAnswer.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
		}
		
		var codeActionsDefault = codeActions && projectProviders && packages.Length == 0;
		var nothingChosen      = !elicit && workspace == "auto" && vsVersion.Length == 0 && configuration.Length == 0 && codeActionsDefault;
		
		// Nothing meaningful chosen and nothing to preserve — don't create the file at all.
		if(!exists && nothingChosen) {
			
			Console.WriteLine();
			Console.WriteLine($"  No project server settings selected — {ProjectConfig.FileName} not written.");
			
			return false;
		}
		
		// If parsing failed and the user kept defaults (Enter through every prompt), abort rather
		// than silently overwriting their broken-but-maybe-recoverable config with a stub. Require
		// explicit non-default choices to proceed.
		if(parseFailed && nothingChosen) {
			
			Console.WriteLine();
			Console.WriteLine($"  ⚠ Existing {ProjectConfig.FileName} is unreadable and no explicit settings were chosen.");
			Console.WriteLine("    Not overwriting to avoid data loss. To proceed, rerun and select elicit=yes,");
			Console.WriteLine("    a specific workspace mode, a Visual Studio version pin, or a code-action setting — or");
			Console.WriteLine("    manually fix/delete the file.");
			
			return false;
		}
		
		// Compose: unknown keys in the existing file are preserved via the JsonObject round-trip.
		// elicit is always written explicitly — a committed team decision is self-documenting.
		root["version"] = 1;
		root["elicit"]  = elicit;
		
		if(workspace == "auto")
			root.Remove("workspace");
		else
			root["workspace"] = workspace;
		
		if(vsVersion.Length == 0)
			root.Remove("vsVersion");
		else
			root["vsVersion"] = vsVersion;
		
		// Left as it is where it was not asked about (an adhoc workspace) and not changed. A
		// key the server refuses (currentConfiguration is then empty) goes too: it only draws a
		// warning at every start.
		if(configuration.Length == 0 && hadConfiguration)
			root.Remove("configuration");
		else if(configuration.Length > 0)
			root["configuration"] = configuration;
		
		// codeActions: only what differs from the defaults, so a file with none stays small. Path
		// entries and keys this wizard does not ask about (deny, builtIn) are preserved.
		if(codeActions)
			section.Remove("enabled");
		else
			section["enabled"] = false;
		
		if(projectProviders)
			section.Remove("projectProviders");
		else
			section["projectProviders"] = false;
		
		var providerEntries = new JsonArray();
		
		if(section["providers"] is JsonArray oldProviders)
			foreach(var entry in oldProviders.OfType<JsonObject>())
				if(entry["package"] is null)
					providerEntries.Add(entry.DeepClone());
		
		foreach(var package in packages)
			providerEntries.Add(new JsonObject { ["package"] = package });
		
		if(providerEntries.Count == 0)
			section.Remove("providers");
		else
			section["providers"] = providerEntries;
		
		// A node already in the document cannot be assigned to it again.
		if(section.Count == 0)
			root.Remove(CodeActionConfig.SectionName);
		else if(codeActionsSection is null)
			root[CodeActionConfig.SectionName] = section;
		
		var relativeConfig = Path.GetRelativePath(Environment.CurrentDirectory, configPath);
		
		// Ends with a line break, as a text file does and as an editor or a formatter leaves it.
		var text = root.ToJsonString(new JsonSerializerOptions {
			
			WriteIndented = true,
			Encoder       = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		}) + Environment.NewLine;
		
		// The file already says what the answers come to: it is left byte for byte, its comments
		// and formatting with it, and gets no backup (#505). It is committed, and a rerun that
		// wrote it again showed as a change wherever its formatting was not the serializer's.
		// Compared as parsed text on both sides, as in MergeHookEntry.
		if(before is not null && JsonNode.DeepEquals(before, JsonNode.Parse(text))) {
			
			Console.WriteLine();
			Console.WriteLine($"  ✓ Project server config is up to date: {relativeConfig}");
			
			return true;
		}
		
		string? backupPath = null;
		
		if(exists) {
			
			backupPath = configPath + ".roslynmcp.bak";
			File.Copy(configPath, backupPath, overwrite: true);
		}
		
		// Atomic write: temp → final so a crash mid-write can't corrupt the config. An existing
		// file keeps its permissions, and a config that is a symbolic link is written through.
		// No PrivateWhenNew: this file is committed and shared, so it takes the usual mode.
		FileWriter.ReplaceAtomic(configPath, FileWriter.Utf8NoBom.GetBytes(text), AtomicReplace.FollowLink);
		
		Console.WriteLine();
		Console.WriteLine(exists
			? $"  ✓ Updated project server config: {relativeConfig}"
			: $"  ✓ Wrote project server config: {relativeConfig}");
		
		if(backupPath is not null)
			Console.WriteLine($"      Backup: {Path.GetRelativePath(Environment.CurrentDirectory, backupPath)}");
		
		return true;
	}
	
	// What a run did to the skill file.
	enum SkillFileOutcome { Created, Updated, Unchanged, LeftEdited, LeftNewer }
	
	// The skill for Claude Code (#619). A repository that has the file is kept current without a
	// question; one that has none is asked, and Enter is no, so a rerun with every answer left as
	// it is still changes nothing. Returns whether the repository has the file after the run.
	static bool ConfigureSkill(string repoRoot)
	{
		var skillFile = Path.Combine(repoRoot, AgentSkill.RelativePath);
		var relative  = Path.GetRelativePath(Environment.CurrentDirectory, skillFile);
		
		if(!File.Exists(skillFile)) {
			
			Console.WriteLine();
			Console.WriteLine("  Claude Code loads most MCP tools by name only, so an agent does not see when one");
			Console.WriteLine("  roslyn_* tool is the better choice than another. A skill tells it: one line that");
			Console.WriteLine("  is always listed, and a page on how the tools work together that loads on demand.");
			Console.Write($"  Write the skill to {AgentSkill.RelativePath.Replace('\\', '/')}? [y/N]: ");
			
			if(!YesNo(Console.ReadLine(), current: false))
				return false;
		}
		
		SkillFileOutcome outcome;
		
		try {
			
			outcome = InstallSkill(skillFile);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			Console.WriteLine();
			Console.WriteLine($"  ⚠ Could not read or write the skill at {relative} ({ex.Message})");
			
			// Not counted as there: the closing lines would ask for a commit of a file this run
			// could not vouch for.
			return false;
		}
		
		Console.WriteLine();
		Console.WriteLine(outcome switch {
			
			SkillFileOutcome.Created    => $"  ✓ Wrote Claude Code skill: {relative}",
			SkillFileOutcome.Updated    => $"  ✓ Updated Claude Code skill to this version's text: {relative}",
			SkillFileOutcome.LeftEdited => $"  ✓ Claude Code skill was edited by hand and is left as it is: {relative}",
			SkillFileOutcome.LeftNewer  => $"  ✓ Claude Code skill was written by a later version of {ToolCommand.Name} and is left as it is: {relative}",
			_                           => $"  ✓ Claude Code skill is up to date: {relative}",
		});
		
		if(outcome == SkillFileOutcome.LeftEdited)
			Console.WriteLine("      Delete the file and rerun to get this version's text.");
		
		return true;
	}
	
	/// <summary>
	///     Writes the skill file, or leaves it, and says which. The file is committed, so the rule
	///     of the hook file holds (#505): one that already says what the run would write is not
	///     written again, whatever its line endings. One that somebody edited is theirs and is
	///     never overwritten; one an earlier version wrote and nobody touched is replaced without
	///     a backup, since the text it held is that version's own (<see cref="AgentSkill.StateOf"/>);
	///     and one a later version wrote is left to that version, or contributors with different
	///     versions installed would each put their own text back.
	/// </summary>
	static SkillFileOutcome InstallSkill(string skillFile)
	{
		var exists = File.Exists(skillFile);
		
		if(exists) {
			
			switch(AgentSkill.StateOf(FileReader.ReadAllText(skillFile, FileReader.ConfigLimit))) {
				
				case AgentSkill.FileState.Current: return SkillFileOutcome.Unchanged;
				case AgentSkill.FileState.Edited:  return SkillFileOutcome.LeftEdited;
				case AgentSkill.FileState.Newer:   return SkillFileOutcome.LeftNewer;
			}
		}
		else
			Directory.CreateDirectory(Path.GetDirectoryName(skillFile)!);
		
		FileWriter.ReplaceAtomic(skillFile, FileWriter.Utf8NoBom.GetBytes(AgentSkill.Text), AtomicReplace.FollowLink);
		
		return exists ? SkillFileOutcome.Updated : SkillFileOutcome.Created;
	}
	
	// A yes/no answer: Enter (or anything unrecognized) keeps the current value.
	static bool YesNo(string? answer, bool current)
	{
		var trimmed = answer?.Trim() ?? "";
		
		if(trimmed.Equals("y", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
			return true;
		
		if(trimmed.Equals("n", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("no", StringComparison.OrdinalIgnoreCase))
			return false;
		
		return current;
	}
	
	// What a run did to the hook file.
	enum HookFileOutcome { Created, Updated, Unchanged }
	
	/// <summary>
	///     Puts RoslynMcp's entry into the hook file and says what that took. A file that already
	///     says what the run would write is left as it is, byte for byte, and gets no backup
	///     (#505): the file is committed, and a rerun that wrote it again in the serializer's own
	///     form, without the line break at its end, showed as a change in every checkout it ran in.
	/// </summary>
	static (HookFileOutcome Outcome, string? BackupPath) InstallHook(string hookFile, string hookCommand)
	{
		if(!File.Exists(hookFile)) {
			
			WriteHookFile(hookFile, BuildFreshJson(hookCommand));
			
			return (HookFileOutcome.Created, null);
		}
		
		var merged = MergeHookEntry(hookFile, hookCommand, out var unchanged);
		
		if(unchanged)
			return (HookFileOutcome.Unchanged, null);
		
		// Backup first, then write: the merged file, or a fresh one when the existing file could
		// not be read as a hook file.
		var backupPath = hookFile + ".roslynmcp.bak";
		
		File.Copy(hookFile, backupPath, overwrite: true);
		WriteHookFile(hookFile, merged ?? BuildFreshJson(hookCommand));
		
		return (HookFileOutcome.Updated, backupPath);
	}
	
	// Builds a fresh hook config JSON string.
	static string BuildFreshJson(string hookCommand)
	{
		var root = new JsonObject {
			
			["version"] = 1,
			["hooks"]   = new JsonObject { [HookEvent] = new JsonArray { HookEntry(hookCommand) } },
		};
		
		return HookFileText(root);
	}
	
	// The hook file as it is written: indented, and ending with a line break, as a text file does
	// and as an editor or a formatter would leave it.
	static string HookFileText(JsonObject root) => root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
	
	// Written whole or not at all (temp file, then rename), so a crash mid-write cannot leave half
	// of a committed file. An existing file keeps its permissions, and one that is a symbolic
	// link is written through.
	static void WriteHookFile(string path, string text) => FileWriter.ReplaceAtomic(path, FileWriter.Utf8NoBom.GetBytes(text), AtomicReplace.FollowLink);
	
	// The event the hook is registered for (#310). Copilot CLI takes guidance from a postToolUse
	// hook, as additionalContext appended to the tool's result; a preToolUse hook can only decide
	// a permission there. Up to #310 the entry was written under preToolUse.
	const string HookEvent       = "postToolUse";
	const string LegacyHookEvent = "preToolUse";
	
	static JsonObject HookEntry(string hookCommand) => new() {
		
		["type"]       = "command",
		["powershell"] = hookCommand,
		["bash"]       = hookCommand,
		["timeoutSec"] = 5,
	};
	
	// Reads the existing hook file, upserts our hook entry under postToolUse, removes one a
	// version before #310 left under preToolUse, and returns the merged JSON. Returns null on
	// parse failure — caller falls back to BuildFreshJson. unchanged: the file already holds
	// what the merge comes to, whatever its formatting, so there is nothing to write.
	static string? MergeHookEntry(string hookFile, string hookCommand, out bool unchanged)
	{
		unchanged = false;
		
		try {
			
			var root = JsonNode.Parse(FileReader.ReadAllText(hookFile, FileReader.ConfigLimit)) as JsonObject;
			
			if(root is null)
				return null;
			
			var before = root.DeepClone();
			
			if(root["hooks"] is not JsonObject hooksObj) {
				
				hooksObj      = new JsonObject();
				root["hooks"] = hooksObj;
			}
			
			// An entry a version before #310 left under preToolUse goes; under postToolUse there is
			// one fresh entry afterwards, whatever was there (current or legacy command forms).
			RemoveOurEntries(hooksObj, LegacyHookEvent);
			UpsertOurEntry(hooksObj, hookCommand);
			
			var merged = HookFileText(root);
			
			// Compared as parsed text on both sides: a value built here and one read from a file
			// are held differently, and only two that were read are sure to compare by content.
			unchanged = JsonNode.DeepEquals(before, JsonNode.Parse(merged));
			
			return merged;
		}
		catch {
			
			return null;
		}
	}
	
	// Removes RoslynMcp's entries from one event's list, and the list when that leaves it empty.
	// True when an entry was removed. A value of another shape is someone else's and is left alone.
	static bool RemoveOurEntries(JsonObject hooksObj, string eventName)
	{
		if(hooksObj[eventName] is not JsonArray entries)
			return false;
		
		var removed = false;
		
		for(var i = entries.Count - 1; i >= 0; i--) {
			
			if(!IsOurEntry(entries[i]))
				continue;
			
			entries.RemoveAt(i);
			removed = true;
		}
		
		if(entries.Count == 0)
			hooksObj.Remove(eventName);
		
		return removed;
	}
	
	// Matching by the whole invocation — not exact string equality — so a renamed command doesn't
	// leave a stale duplicate behind.
	static bool IsOurEntry(JsonNode? node)
		=> node is JsonObject entry
		&& (ToolCommand.IsOurCommandInvocation(entry["powershell"]?.GetValue<string>()) ||
		    ToolCommand.IsOurCommandInvocation(entry["bash"]?.GetValue<string>()));
	
	// Leaves exactly one entry of RoslynMcp's under the current event: a fresh one where its first
	// was, or at the end when there was none. In place, so that a file with somebody else's hook
	// after RoslynMcp's keeps its order, and a rerun on it has nothing to write (#505).
	static void UpsertOurEntry(JsonObject hooksObj, string hookCommand)
	{
		if(hooksObj[HookEvent] is not JsonArray entries) {
			
			entries             = new JsonArray();
			hooksObj[HookEvent] = entries;
		}
		
		// From the end, so that the index left over is that of the first entry removed: the
		// entries before it are still where they were.
		var first = -1;
		
		for(var i = entries.Count - 1; i >= 0; i--) {
			
			if(!IsOurEntry(entries[i]))
				continue;
			
			entries.RemoveAt(i);
			first = i;
		}
		
		if(first < 0)
			entries.Add(HookEntry(hookCommand));
		else
			entries.Insert(first, HookEntry(hookCommand));
	}
	
	/// <summary>
	///     Takes RoslynMcp's hook out of the file a version before #310 wrote,
	///     <c>.github/roslynmcp.json</c>: Copilot CLI loads hook files from <c>.github/hooks/</c>,
	///     so the hook there was never run, and left in place it would read as if it were. The
	///     file is deleted when the hook was all it held, and rewritten without it otherwise.
	///     Returns what was done, for the report, or null when there was nothing to do: no file,
	///     a file that is not understood, or one without a hook of RoslynMcp's.
	/// </summary>
	static string? RetireLegacyHookFile(string legacyFile)
	{
		try {
			
			if(!File.Exists(legacyFile) || JsonNode.Parse(FileReader.ReadAllText(legacyFile, FileReader.ConfigLimit)) is not JsonObject root || root["hooks"] is not JsonObject hooksObj)
				return null;
			
			// Both events: one call, so that neither is skipped once the other has removed something.
			var removedLegacy  = RemoveOurEntries(hooksObj, LegacyHookEvent);
			var removedCurrent = RemoveOurEntries(hooksObj, HookEvent);
			
			if(!removedLegacy && !removedCurrent)
				return null;
			
			var onlyOurs = hooksObj.Count == 0 && root.All(property => property.Key is "version" or "hooks");
			
			if(onlyOurs) {
				
				File.Delete(legacyFile);
				
				return "Removed";
			}
			
			WriteHookFile(legacyFile, HookFileText(root));
			
			return "Removed the RoslynMcp hook from";
		}
		catch {
			
			return null;
		}
	}
	
	// Walks up from startDir to find the nearest directory containing a .git entry.
	// .git is a directory in a normal checkout but a file in git worktrees and submodules —
	// accept both so setup-project works from a worktree.
	static string? FindRepoRoot(string startDir)
	{
		var dir = startDir;
		
		while(true) {
			
			var gitPath = Path.Combine(dir, ".git");
			
			if(Directory.Exists(gitPath) || File.Exists(gitPath))
				
				return dir;
			
			var parent = Directory.GetParent(dir);
			
			if(parent is null || parent.FullName == dir)
				
				return null;
			
			dir = parent.FullName;
		}
	}
}
