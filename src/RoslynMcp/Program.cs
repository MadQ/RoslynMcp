using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcp;
using RoslynMcp.Tools;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

// Set unconditionally so both the CLI subcommands and the MCP server path emit UTF-8.
// Safe for the stdio protocol: .NET strips the preamble (RemovePreamble) when building
// Console.Out, and the MCP SDK writes JSON-RPC to the raw stdout stream, not Console.Out.
Console.OutputEncoding = System.Text.Encoding.UTF8;

// Route CLI subcommands before starting the MCP server.
// No args + stdin is a terminal → human ran this directly; show help instead of silently starting the server.
if(args.Length == 0 && !Console.IsInputRedirected)

    return PrintHelp();

if(args.Length > 0)
{
    var exit = args[0].ToLowerInvariant() switch {

        "setup"       => RoslynMcp.Cli.SetupCommand.Run(),
        "setup-project" => RoslynMcp.Cli.SetupProjectCommand.Run(),
        "hook"        => RoslynMcp.Cli.HookCommand.Run(args),
        "list"        => RoslynMcp.Cli.ListCommand.Run(),
        "verify"      => RoslynMcp.Cli.VerifyCommand.Run(),
        "update"      => RoslynMcp.Cli.UpdateCommand.Run(),
        "--version"   => PrintVersion(),
        "-v"          => PrintVersion(),
        "--help"      => PrintHelp(),
        "-h"          => PrintHelp(),
        _             => -1,
    };

    if(exit >= 0)

        return exit;
}

static int PrintVersion()
{
    Console.WriteLine($"{RoslynMcp.Cli.ToolCommand.Name} v{Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown"}");

    return 0;
}

static int PrintHelp()
{
    var version = Assembly.GetEntryAssembly()
        ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion
        ?? "unknown"
    ;

    // The path on this system: the folder is another one on Windows, Linux and macOS.
    var userConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoslynMcp", "config.json");

    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine($"""
        {RoslynMcp.Cli.ToolCommand.Name} v{version} — Roslyn MCP server for AI coding agents

        Usage:
          {RoslynMcp.Cli.ToolCommand.Name} [root] [options]     Start MCP server (stdio transport)
          {RoslynMcp.Cli.ToolCommand.Name} <command> [options]

        Commands:
          setup         Configure AI agent clients (Copilot, Claude, Cursor, ...)
          setup-project Write per-project hook, server config and Claude Code skill files (git repo required)
          hook          Handle tool-use hook events from stdin (used by hook runners)
          list          List configured AI agent clients
          verify        Verify agent configuration paths
          update        Update agent config paths after reinstall

        Options:
              --root         <path>   Default workspace for tool calls that omit projectPath: a
                                      directory (its solution, the nearest solution above it,
                                      or its single .csproj) or a .sln/.slnx/.csproj file.
                                      A bare [root] argument is the same. Default: the server's
                                      working directory.
              --workspace    <mode>   Workspace mode: auto|sdk|vs|adhoc (default: auto)
              --ignore       <name>   Extra directory name to stay out of when listing,
                                      resolving, and watching files (repeatable). Always
                                      skipped: node_modules, .git, .vs, packages.
              --configuration <name>  The configuration every workspace is loaded, restored and
                                      built under (Debug, Release, one of the solution's own).
                                      Default: MSBuild's, which is Debug.
              --property <Name=Value> An MSBuild global property for every workspace load and
                                      dotnet command (repeatable). Not Configuration or
                                      TargetFramework. Shown in roslyn_info and the log:
                                      no place for a secret. (-p is --preload.)
          -p, --preload      <path>   Pre-warm workspace on startup (repeatable)
              --log-path     <path>   Log file base path (empty string = disable logging)
              --msbuild-path <path>   Override MSBuild installation path — a dotnet SDK
                                      directory or a VS MSBuild\Current\Bin directory.
                                      Applies to all modes except adhoc.
              --vs-version   <ver>    Pin the Visual Studio used to load legacy (.NET
                                      Framework) projects: 17, 17.14, or a vswhere range
                                      like [17.0,18.0). Steers the MSBuild BuildHost in
                                      all modes except adhoc. Default: newest installed.
              --elicit                On an ambiguous symbol match, ask the user to pick
                                      interactively (MCP elicitation) instead of returning a
                                      structured candidate list. Opt-in; needs client
                                      elicitation support. Default: off.
              --code-actions <on|off> Roslyn's code refactorings and code fixes (the
                                      roslyn_list_refactorings / preview / apply tools and the
                                      non-bundled fixers of roslyn_preview_code_fix). Default: on,
                                      unless a config file turns them off.
              --no-buildhost-pin      Let Roslyn's MSBuild BuildHost pick its own Visual Studio
                                      instead of the one the server resolved.
              --trust-project-providers
                                      Let a committed .madq_roslynmcp.json load provider assemblies
                                      by path — third-party code from a checkout, so off by default.
                                      Package entries need no trust: they resolve from the local
                                      NuGet cache only.
          -v, --version               Print version and exit
          -h, --help                  Show this help and exit

        Environment variables (the CLI flags above take precedence):
          ROSLYNMCP_ROOT                  Default workspace root (same as --root)
          ROSLYNMCP_WORKSPACE             Workspace mode (same as --workspace)
          ROSLYNMCP_IGNORE                Extra directory names to skip, comma-separated (same as --ignore)
          ROSLYNMCP_CONFIGURATION         Configuration of every workspace (same as --configuration)
          ROSLYNMCP_PROPERTIES            MSBuild global properties, Name=Value separated by semicolons
                                          (same as --property)
          ROSLYNMCP_LOG_PATH              Log file base path (same as --log-path)
          ROSLYNMCP_MSBUILD_PATH          MSBuild installation path (same as --msbuild-path)
          ROSLYNMCP_VS_VERSION            Visual Studio version pin (same as --vs-version)
          ROSLYNMCP_ELICIT                Set to true to enable --elicit (see Options)
          ROSLYNMCP_BACKUP_PATH           Backup storage path (empty string = disable backups)
          ROSLYNMCP_HEARTBEAT_PATH        Directory of the server heartbeats the tool-use hook reads
          ROSLYNMCP_LOG_MAX_AGE_DAYS      Log retention in days (default: 30)
          ROSLYNMCP_BACKUP_MAX_AGE_DAYS   Backup retention in days (default: 90)
          ROSLYNMCP_BACKUP_ORPHAN_MAX_AGE_DAYS
                                          Retention in days for a backup whose file and folder are gone (default: 7)
          ROSLYNMCP_PRUNE_MIN_RUNS        Server starts before pruning runs (default: 3)
          ROSLYNMCP_MAX_CACHED_WORKSPACES LRU workspace cache size (default: 5)
          ROSLYNMCP_LOAD_TIMEOUT_SECONDS  MSBuild load timeout (default: 300; 0 = no timeout)
          ROSLYNMCP_DISABLE_PATH_CACHE    Set to true to disable the path resolution cache
          ROSLYNMCP_NO_BUILDHOST_PIN      Set to true to enable --no-buildhost-pin
          ROSLYNMCP_CODE_ACTIONS          on|off (same as --code-actions)
          ROSLYNMCP_TRUST_PROJECT_PROVIDERS  Set to true to enable --trust-project-providers
          ROSLYNMCP_USER_CONFIG           The user config file (default: {userConfig})

        Project config:
          A committed .madq_roslynmcp.json at the repo root (written by 'setup-project')
          can set elicit, workspace, vsVersion, solution (which of several solutions
          beside it is the default workspace), ignore (directory names and paths
          to skip, with '!' exceptions), configuration and properties (what the
          workspace is loaded, restored and built under), and codeActions per project. Explicit
          settings always win: CLI arg > env var > project file > user file >
          built-in default.

        User config:
          {userConfig}
          (or the file ROSLYNMCP_USER_CONFIG names) holds settings for every workspace.
          Today: a codeActions section like the project file's, with
          enabled, builtIn, projectProviders, providers (entries naming a "path", or a
          "package" with an optional "version", resolved from the local NuGet cache),
          deny (provider names) and trustProjectProviders. The provider and deny lists of
          the two files are merged; the switches follow the precedence above. A path in
          the committed project file loads only once trusted.

        Documentation: https://github.com/MadQ/RoslynMcp
        """);

    return 0;
}

ServerArgs.Initialize(args);

// Increment the server start counter for pruning throttle — must run before DI construction
// so FileLogger and BackupStore constructors see the updated count. It also starts the counter
// over when this process is a pruning run (#445).
FilePruner.IncrementAndGetRunCount()
;

// Log unhandled exceptions before the host/DI is available.
// This is the last line of defence — catches crashes that occur before tool handlers run.
// Uses ResolvedLogPath (same path FileLogger writes to) so crash traces land in the same file.
// For pre-DI crashes, File.AppendAllText is the only option; once FileLogger is up, it is
// promoted into the handler (below) so the write is serialised through the logger's write lock.
FileLogger? crashLogger = null
;
AppDomain.CurrentDomain.UnhandledException += (_, e) => {

    // Post-DI path: FileLogger is up, use it — serialised through writeLock.
    var logger = Volatile.Read(ref crashLogger)
;

    if(logger is not null) {

        logger.LogFatal($"Unhandled exception: {e.ExceptionObject}");

        return;
    }

    // Pre-DI path: logger not yet created; write directly (rare, acceptable race).
    var path = ServerArgs.Current.ResolvedLogPath
;

    if(path is not null) {

        try {

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fffZ}] [FATAL ] Unhandled exception: {e.ExceptionObject}\n");
        }
        catch { /* nowhere left to report */ }
    }
};

// The empty builder on purpose (#309). Host.CreateApplicationBuilder roots the content at the
// working directory and loads appsettings.json with reloadOnChange, which puts a recursive file
// watcher on the whole tree. On Linux that is one inotify watch per directory, registered before
// the host starts: seconds on a large repo, longer than an MCP client's startup timeout on a
// network share. Nothing here reads host configuration, so no default is missed; the content root
// is pinned to the install directory so nothing else can pick the working directory up either.
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });

builder.Logging
	.ClearProviders()
	// Only log errors — MCP uses stdio; any stray output breaks the protocol.
	.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Error)
	.SetMinimumLevel(LogLevel.Error)
;

builder.Services
	.AddSingleton<WorkspaceManager>()
	.AddSingleton<WorkspaceResolver>()
	.AddSingleton<ApprovalStore>()
	.AddSingleton<BackupStore>()
	.AddSingleton<PaginationCache>()
	.AddSingleton<CodeActionHost>()
	.AddSingleton<FileLogger>()
	.AddMcpServer(options => options.ServerInstructions = ServerInstructions.Text)
	.WithStdioServerTransport()
	// UnsafeRelaxedJsonEscaping: emit printable ASCII as-is instead of \uXXXX sequences —
	// reduces response size significantly for symbol signatures and doc comments (issue #3).
	// JsonSerializerDefaults.Web: camelCase property names on all tool responses.
	.WithToolsFromAssembly(serializerOptions: new JsonSerializerOptions(JsonSerializerDefaults.Web) {
		
		  Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
		// A property without a value is left out (#490): "message": null told an agent nothing and
		// was up to a fifth of a small answer. RoslynMcpJson.Header does the same.
		, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
		, TypeInfoResolver = JsonSerializerOptions.Default.TypeInfoResolver
		, WriteIndented = false
	})
	// An exception escaping a tool reaches the log with its type and message (#371).
	.WithRequestFilters(filters => filters.AddCallToolFilter(RoslynMcp.Tools.RoslynMcpTool.UnhandledExceptionFilter))
;

var host = builder.Build();

var logger      = host.Services.GetRequiredService<FileLogger>();

// Promote the crash handler to the locked path now that FileLogger is available.
Volatile.Write(ref crashLogger, logger)
;

FileWriter.Initialize(logger);

var lifetime    = host.Services.GetRequiredService<IHostApplicationLifetime>();

lifetime.ApplicationStarted.Register(() => {
	
	logger.LogStart();
	logger.LogInfo("Workspace", $"mode={ServerArgs.Current.WorkspaceMode}");
	
	if(ServerArgs.Current.VsVersion is not null)
		logger.LogInfo("Workspace", $"vsVersion={ServerArgs.Current.VsVersion}");
	
	// A malformed pin is the one misconfiguration that recreates the failure the pin exists to
	// prevent, so it is called out here rather than silently ignored.
	if(ServerArgs.Current.VsVersionRejected is not null)
		logger.LogInfo("Workspace", $"WARN: --vs-version / ROSLYNMCP_VS_VERSION value '{ServerArgs.Current.VsVersionRejected}' is not a major (17), major.minor (17.14), or vswhere range ([17.0,18.0)) — ignored");
	
	// The settings that were not understood and what was used instead (#232).
	foreach(var warning in ServerArgs.Current.Warnings)
		logger.LogInfo("Config", $"WARN: {warning}");
	
	ServerHeartbeat.Initialize();
	ThreadPoolProbe.Start(logger);
	
	// The backup store is otherwise built by the first call of a tool that writes, and its prune
	// starts when it is built. A pruning run has already started the counter over, so a server
	// that never writes would spend the round without pruning a backup (#445). Building it is
	// cheap: the pass itself runs on a thread of its own. A store that cannot be built is the
	// writing tools' to report when they are called, never a server that does not start.
	if(FilePruner.IsPruningRun) {
		
		try {
			host.Services.GetRequiredService<BackupStore>();
		}
		catch(Exception ex) {
			logger.LogInfo("Backups", $"the backup store could not be built at startup, so nothing was pruned: {ex.GetType().Name}: {ex.Message}");
		}
	}
	
	// Warn if any agent config points to a stale path (e.g. after dotnet tool update).
	var currentExe = Environment.ProcessPath
	;
	if(currentExe is not null)
	{
		foreach(var r in RoslynMcp.Cli.AgentDetector.ProbeAll()
			.Where(r => r.Entry is { Ambiguous: false, CommandPath: not null }
				&& !string.Equals(r.Entry.CommandPath, currentExe, StringComparison.OrdinalIgnoreCase)))
			logger.LogInfo("AgentConfig", $"WARN: {r.Client.Name} config points to '{r.Entry!.CommandPath}' — run '{RoslynMcp.Cli.ToolCommand.Name} update'");
	}

});
lifetime.ApplicationStopping.Register(() => {

	ServerHeartbeat.Delete();
	logger.LogStop();
});


// Pre-warm cache if projects specified.
if(ServerArgs.Current.PreloadPaths.Length > 0) {

    var resolver = host.Services.GetRequiredService<WorkspaceResolver>();

    Console.Error.WriteLine($"Pre-loading {ServerArgs.Current.PreloadPaths.Length} project(s)...");

    foreach(var path in ServerArgs.Current.PreloadPaths) {

        if(!Directory.Exists(path) && !File.Exists(path)) {

            logger.LogInfo("Preload", $"path not found, skipping: {path}");
            continue;
        }

        try {

            // A solution is loaded as one; its compilations are one per project, and none of them
            // is the solution's (#376).
            if(WorkspaceManager.IsSolutionPath(Path.GetFullPath(path)))
                resolver.GetSolution(path);

            else
                resolver.GetCompilation(path);

            Console.Error.WriteLine($"✓ Loaded: {path}");
        }
        catch(Exception ex) {
            Console.Error.WriteLine($"✗ Failed to load {path}: {ex.Message}");
        }
    }
}

await host.RunAsync();

return 0;
