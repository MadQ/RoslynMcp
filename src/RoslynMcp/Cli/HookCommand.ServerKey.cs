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
		var names = ToolName().Matches(hint).Select(m => m.Value).Distinct(StringComparer.Ordinal);
		
		if(ServerKeyFor(workingDirectory) is not { } key)
			
			return " If the roslyn_* tools are deferred, load them with ToolSearch first.";
		
		var prefix = "mcp__" + NotInToolName().Replace(key, "_") + "__";
		
		return $" If these tools are deferred, load them first: ToolSearch(\"select:{string.Join(",", names.Select(name => prefix + name))}\").";
	}
	
	[GeneratedRegex("roslyn_[a-z_]+")]
	private static partial Regex ToolName();
	
	// Claude Code turns a server's key into the part of a tool name between the underscores by
	// replacing every character other than these: MadQ.RoslynMcp becomes MadQ_RoslynMcp.
	[GeneratedRegex("[^a-zA-Z0-9_-]")]
	private static partial Regex NotInToolName();
	
	/// <summary>
	///     The key this server is configured under for a Claude Code session working in
	///     <paramref name="workingDirectory"/>, or <see langword="null"/>. Looked for in Claude
	///     Code's own order of scopes: the local one (<c>projects</c> of <c>~/.claude.json</c>, for
	///     the session's directory or one above it), the project's <c>.mcp.json</c> (in the
	///     session's directory or one above it), then the user's <c>mcpServers</c>. A server
	///     configured anywhere else (a plugin, <c>--mcp-config</c>) is not found, and every failure
	///     is a key not found: the hint then goes without it.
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
			
			if(session is not null) {
				
				if(config?["projects"] is JsonObject projects)
					for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory))
						foreach(var (project, settings) in projects)
							if(SamePath(project, directory) && OurServer(settings?["mcpServers"]) is { } local)
								
								return local;
				
				for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory))
					if(OurServer(ReadObject(Path.Combine(directory, ".mcp.json"))?["mcpServers"]) is { } shared)
						
						return shared;
			}
			
			return OurServer(config?["mcpServers"]);
		}
		catch {
			
			return null;
		}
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
			
			// ~/.claude.json holds every project's history and grows past the config limit.
			return JsonNode.Parse(FileReader.ReadAllText(path, FileReader.DocumentLimit)) as JsonObject;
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
	static string? OurServer(JsonNode? servers)
	{
		if(servers is not JsonObject entries)
			
			return null;
		
		foreach(var (key, entry) in entries) {
			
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
