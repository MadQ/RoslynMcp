using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RoslynMcp.Cli;

internal static partial class HookCommand
{
	/// <summary>
	///     The line that tells a Claude Code agent how to load the tools a hint names (#599). Under
	///     Claude Code a server's tools are called <c>mcp__&lt;server&gt;__roslyn_…</c> and are usually
	///     deferred: only their names are in the agent's context until a <c>ToolSearch</c> loads them.
	///     A hint that named <c>roslyn_read_file</c> left two steps to the agent, working out the full
	///     name and loading it, and each step lost some of the agents the hint had reached. With the
	///     server's key found, the line is the call that loads them; without it, it says that a load
	///     comes first.
	/// </summary>
	static string LoadLine(string hint, string? workingDirectory)
	{
		// A shell hint quotes the command's own arguments in the call it fills in, and a file named
		// roslyn_example.cs is no tool: the names are taken from the text outside the quotes.
		var names = ToolName().Matches(QuotedText().Replace(hint, "")).Select(m => m.Value).Distinct(StringComparer.Ordinal);
		
		if(ServerKeyFor(workingDirectory) is not { } key)
			
			return " If the roslyn_* tools are deferred, load them with ToolSearch first.";
		
		var prefix = "mcp__" + NotInToolName().Replace(key, "_") + "__";
		
		return $" If these tools are deferred, load them first: ToolSearch(\"select:{string.Join(",", names.Select(name => prefix + name))}\").";
	}
	
	[GeneratedRegex("roslyn_[a-z_]+")]
	private static partial Regex ToolName();
	
	// A JSON string as ShellCommand quotes a value: quotes, and backslash escapes inside.
	[GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"")]
	private static partial Regex QuotedText();
	
	// Claude Code turns a server's key into the part of a tool name between the underscores by
	// replacing every character other than these: MadQ.RoslynMcp becomes MadQ_RoslynMcp.
	[GeneratedRegex("[^a-zA-Z0-9_-]")]
	private static partial Regex NotInToolName();
	
	/// <summary>
	///     The key this server is configured under for a Claude Code session working in
	///     <paramref name="workingDirectory"/>, or <see langword="null"/>. Looked for in Claude
	///     Code's own order of scopes: the local one (<c>projects</c> of <c>~/.claude.json</c>, for
	///     the session's directory or one above it), the project's <c>.mcp.json</c> (in the
	///     session's directory or one above it, up to the root of its git repository), then the
	///     user's <c>mcpServers</c>. An entry the project's settings disable is passed over: a key
	///     for a server that is not connected names tools the agent cannot load. So is an entry whose
	///     key a scope before it already holds for another server, since Claude Code takes the first
	///     scope's entry for a key and the tools under it are that server's. A server configured
	///     anywhere else (a plugin, <c>--mcp-config</c>) is not found, and every failure is a key not
	///     found: the hint then goes without it.
	/// </summary>
	static string? ServerKeyFor(string? workingDirectory)
	{
		try {
			
			// Claude Code keeps its config in CLAUDE_CONFIG_DIR when that is set.
			var configDirectory = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
				? configured
				: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			
			var config  = ReadObject(Path.Combine(configDirectory, ".claude.json"));
			var session = workingDirectory is { Length: > 0 } ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)) : null;
			
			// The servers a project's settings switched off: a .mcp.json entry the user declined
			// (disabledMcpjsonServers), and any server disabled for the project (disabledMcpServers).
			var disabledShared = new HashSet<string>(StringComparer.Ordinal);
			var disabled       = new HashSet<string>(StringComparer.Ordinal);
			var local          = new List<JsonNode?>();
			var taken          = new HashSet<string>(StringComparer.Ordinal);
			
			if(session is not null && config?["projects"] is JsonObject projects)
				for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory))
					foreach(var (project, settings) in projects)
						if(SamePath(project, directory)) {
							
							local.Add(settings?["mcpServers"]);
							AddNames(settings?["disabledMcpjsonServers"], disabledShared);
							AddNames(settings?["disabledMcpServers"], disabled);
						}
			
			foreach(var servers in local)
				if(OurServer(servers, disabled, taken) is { } key)
					
					return key;
			
			// A .mcp.json above the repository belongs to another project, or to none.
			disabledShared.UnionWith(disabled);
			
			if(session is not null)
				for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory)) {
					
					if(OurServer(ReadObject(Path.Combine(directory, ".mcp.json"))?["mcpServers"], disabledShared, taken) is { } shared)
						
						return shared;
					
					if(Path.Exists(Path.Combine(directory, ".git")))
						break;
				}
			
			return OurServer(config?["mcpServers"], disabled, taken);
		}
		catch {
			
			return null;
		}
	}

	static void AddNames(JsonNode? names, HashSet<string> into)
	{
		if(names is JsonArray array)
			foreach(var name in array)
				if(name is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String)
					into.Add(value.GetValue<string>());
	}
	
	// A project key of ~/.claude.json is a path with forward slashes.
	static bool SamePath(string configured, string directory)
	{
		try {
			
			return SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)), directory);
		}
		catch {
			
			return false;
		}
	}
	
	static JsonObject? ReadObject(string path)
	{
		if(!File.Exists(path))
			
			return null;
		
		try {
			
			// ~/.claude.json holds every project's history and grows past the config limit. Claude
			// Code rewrites it while the session runs, and the read must never make that write
			// fail, so it shares with writers; a file caught half written does not parse, which is
			// a key not found.
			return JsonNode.Parse(FileReader.ReadAllTextOfOther(path, FileReader.DocumentLimit)) as JsonObject;
		}
		catch {
			
			return null;
		}
	}
	
	/// <summary>
	///     The key of the entry in <paramref name="servers"/> that runs this server: the key
	///     <c>setup</c> writes, or a command line that names the tool, the development host or the
	///     script that starts either. A bare <c>roslynmcp</c> is not taken for it: an unrelated
	///     package has that command (see <see cref="ToolCommand.AmbiguousServerKeys"/>).
	/// </summary>
	static string? OurServer(JsonNode? servers, IReadOnlySet<string> disabled, HashSet<string> taken)
	{
		if(servers is not JsonObject entries)
			
			return null;
		
		// taken holds every key a scope before this one has, whatever server it runs: a key seen
		// there again here is that scope's server, not this entry's.
		foreach(var (key, entry) in entries) {
			
			if(!taken.Add(key) || disabled.Contains(key))
				continue;
			
			if(key == ToolCommand.ServerKey)
				
				return key;
			
			if(entry is not JsonObject server)
				continue;
			
			var words = new List<string>();
			
			if(server["command"] is JsonValue command && command.GetValueKind() == System.Text.Json.JsonValueKind.String)
				words.Add(command.GetValue<string>());
			
			if(server["args"] is JsonArray args)
				foreach(var arg in args)
					if(arg is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String)
						words.Add(value.GetValue<string>());
			
			if(words.Any(word => word.Contains(ToolCommand.Name, StringComparison.OrdinalIgnoreCase)
				|| word.Contains("RoslynMcp.DevHost", StringComparison.OrdinalIgnoreCase)
				|| word.Contains("Start-RoslynMcp", StringComparison.OrdinalIgnoreCase)))
				
				return key;
		}
		
		return null;
	}
}
