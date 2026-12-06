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
		var named = ToolName().Matches(QuotedText().Replace(hint, "")).Select(m => m.Value).Distinct(StringComparer.Ordinal);
		var entry = ServerKeyFor(workingDirectory);
		
		// A tool the server marks to load upfront (#631) is there already and needs no load, but
		// only where its entry is known: an entry with "alwaysLoad": false defers every tool, and
		// a server configured where the hook does not look may be under such an entry.
		var names = (entry is { Deferred: false } ? named.Where(name => !UpfrontTools.Names.Contains(name)) : named).ToArray();
		
		if(names.Length == 0)
			return "";
		
		if(entry is not { } server)
			
			return " If the roslyn_* tools are deferred, load them with ToolSearch first.";
		
		var prefix = "mcp__" + NotInToolName().Replace(server.Key, "_") + "__";
		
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
	///     The entry this server is configured under for a Claude Code session working in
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
	static ServerEntry? ServerKeyFor(string? workingDirectory)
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
			
			// A declined .mcp.json entry is also kept in the settings files: the user's, and each
			// project's shared and local one, from the session's directory up to its repository's root.
			var userSettings = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 }
				? Path.Combine(configDirectory, "settings.json")
				: Path.Combine(configDirectory, ".claude", "settings.json");
			
			AddNames(ReadObject(userSettings)?["disabledMcpjsonServers"], disabledShared);
			
			if(session is not null)
				for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory)) {
					
					AddNames(ReadObject(Path.Combine(directory, ".claude", "settings.json"))?["disabledMcpjsonServers"], disabledShared);
					AddNames(ReadObject(Path.Combine(directory, ".claude", "settings.local.json"))?["disabledMcpjsonServers"], disabledShared);
					
					if(Path.Exists(Path.Combine(directory, ".git")))
						break;
				}
			
			// Claude Code applies the entry of the directory a session started in, which the working
			// directory may lie below; an entry above the repository is another project's, and in a
			// repository nested in another it names a server this session does not have.
			if(session is not null && config?["projects"] is JsonObject projects)
				for(var directory = session; directory is not null; directory = Path.GetDirectoryName(directory)) {
					
					foreach(var (project, settings) in projects)
						if(SamePath(project, directory)) {
							
							local.Add(settings?["mcpServers"]);
							AddNames(settings?["disabledMcpjsonServers"], disabledShared);
							AddNames(settings?["disabledMcpServers"], disabled);
						}
					
					if(Path.Exists(Path.Combine(directory, ".git")))
						break;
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
	///     The key this server is configured under, and whether its entry defers every tool,
	///     the upfront ones included (<c>"alwaysLoad": false</c>, #631).
	/// </summary>
	readonly record struct ServerEntry(string Key, bool Deferred);
	
	/// <summary>
	///     The entry in <paramref name="servers"/> that runs this server: the key
	///     <c>setup</c> writes, or a command line that starts the tool, the development host or the
	///     script that starts either (<see cref="LaunchesThisServer"/>). A bare <c>roslynmcp</c> is not taken for it: an unrelated
	///     package has that command (see <see cref="ToolCommand.AmbiguousServerKeys"/>).
	/// </summary>
	static ServerEntry? OurServer(JsonNode? servers, IReadOnlySet<string> disabled, HashSet<string> taken)
	{
		if(servers is not JsonObject entries)
			
			return null;
		
		// taken holds every key a scope before this one has, whatever server it runs: a key seen
		// there again here is that scope's server, not this entry's.
		foreach(var (key, entry) in entries) {
			
			if(!taken.Add(key) || disabled.Contains(key))
				continue;
			
			if(key == ToolCommand.ServerKey || entry is JsonObject server && LaunchesThisServer(server))
				
				return new(key, entry is JsonObject fields && fields["alwaysLoad"] is JsonValue load && load.GetValueKind() == System.Text.Json.JsonValueKind.False);
		}
		
		return null;
	}
	
	/// <summary>
	///     Whether an entry starts this server: its program is the tool or the development host, or
	///     a launcher is handed one of them as a file (the script that starts either, the host's
	///     assembly) or the tool by its command name (<c>dotnet tool run madq-roslynmcp</c>). Judged
	///     by file names, never by text anywhere in an argument: another server given a directory
	///     named <c>madq-roslynmcp</c> to serve is not this one.
	/// </summary>
	static bool LaunchesThisServer(JsonObject server)
	{
		var command = server["command"] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : "";
		// ShellCommand's reading of a program name: either separator, whatever the system (a config
		// can name a Windows path anywhere), and only .exe taken off, so RoslynMcp.DevHost stays whole.
		var program = ShellCommand.ProgramName(command);
		
		if(program.Equals(ToolCommand.Name, StringComparison.OrdinalIgnoreCase) || program.Equals("RoslynMcp.DevHost", StringComparison.OrdinalIgnoreCase))
			
			return true;
		
		// The launchers that take a tool by its command name.
		var byName = program.ToLowerInvariant() is "dotnet" or "dnx" or "cmd";
		
		if(server["args"] is JsonArray args)
			foreach(var arg in args) {
				
				if(arg is not JsonValue text || text.GetValueKind() != System.Text.Json.JsonValueKind.String)
					continue;
				
				var word = text.GetValue<string>();
				var file = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
				
				if(file.Equals("Start-RoslynMcp.ps1", StringComparison.OrdinalIgnoreCase)
				   || file.Equals("RoslynMcp.DevHost.dll", StringComparison.OrdinalIgnoreCase)
				   || file.Equals("RoslynMcp.DevHost.exe", StringComparison.OrdinalIgnoreCase)
				   || byName && word.Equals(ToolCommand.Name, StringComparison.OrdinalIgnoreCase))
					
					return true;
			}
		
		return false;
	}
}
