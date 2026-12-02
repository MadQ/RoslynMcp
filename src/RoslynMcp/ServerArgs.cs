namespace RoslynMcp;

/// <summary>
///     Process-global startup configuration parsed once from CLI args and environment variables.
///     CLI flags take precedence over env vars.
/// </summary>
/// <remarks>
///     <para>
///         This is a static singleton, not a DI service. Startup configuration is process-global
///         and immutable after init — it is not a replaceable or scoped dependency. Threading it
///         through DI constructors would add indirection with no benefit. The established precedent
///         is <see cref="MSBuildBootstrap"/>, which uses the same pattern.
///     </para>
///     <para>
///         Call <see cref="Initialize"/> before any DI setup or static field access that reads
///         <see cref="Current"/>, so that all DI-constructed services and static fields can safely
///         read it. <c>Program.cs</c> dispatches the CLI subcommands first, and the <c>hook</c>
///         subcommand calls it itself on its <c>--log</c> path.
///     </para>
/// </remarks>
internal sealed class ServerArgs
{
    static ServerArgs? current;

    /// <summary>
    ///     The parsed startup arguments. Throws <see cref="InvalidOperationException"/> if accessed
    ///     before <see cref="Initialize"/> is called.
    /// </summary>
    public static ServerArgs Current => current
        ?? throw new InvalidOperationException(
            $"{nameof(ServerArgs)}.{nameof(Initialize)}() must be called before accessing {nameof(Current)}.");

    /// <summary>
    ///     Parses all CLI args and environment variables. Must be called exactly once, before any DI
    ///     setup or static field access that reads <see cref="Current"/>.
    ///     Throws if called a second time.
    /// </summary>
    public static void Initialize(string[] rawArgs)
    {
        if(current is not null)
            throw new InvalidOperationException(
                $"{nameof(ServerArgs)}.{nameof(Initialize)}() has already been called.");

        current = new(rawArgs);
    }

    // ── CLI + env var ────────────────────────────────────────────────────────

    /// <summary>Workspace loading mode. CLI: <c>--workspace</c>. Env: <c>ROSLYNMCP_WORKSPACE</c>.</summary>
    public WorkspaceMode WorkspaceMode { get; }

    /// <summary>
    ///     Paths to preload on startup. CLI: <c>-p &lt;path&gt;</c> or <c>--preload &lt;path&gt;</c>
    ///     (may repeat). Quote paths with spaces. A bare positional arg is the default-workspace
    ///     <see cref="Root"/>, not a preload path.
    /// </summary>
    public string[] PreloadPaths { get; }

    /// <summary>
    ///     Configured log file base path. CLI: <c>--log-path</c>. Env: <c>ROSLYNMCP_LOG_PATH</c>.
    ///     <c>null</c> → default path. Empty string → logging disabled.
    ///     The actual log file uses <see cref="ResolvedLogPath"/>, which injects the PID.
    /// </summary>
    public string? LogPath { get; }

    /// <summary>
    ///     Effective log file path with PID injected before the extension — the single source of
    ///     truth for <see cref="FileLogger"/>, the unhandled-exception handler, and LogViewer
    ///     discovery. <c>null</c> if logging is disabled.
    ///     Resolved once at startup so all consumers agree on the same path.
    /// </summary>
    public string? ResolvedLogPath { get; }

    /// <summary>Maximum age for backup snapshots in days. Env: <c>ROSLYNMCP_BACKUP_MAX_AGE_DAYS</c>. Default: 90.</summary>
    public int BackupMaxAgeDays { get; }

    /// <summary>
    ///     Maximum age in days for a backup snapshot whose file, folder and project are all gone
    ///     (#474): nothing is left to restore it into. Env:
    ///     <c>ROSLYNMCP_BACKUP_ORPHAN_MAX_AGE_DAYS</c>. Default: 7, and never more than
    ///     <see cref="BackupMaxAgeDays"/>.
    /// </summary>
    public int BackupOrphanMaxAgeDays { get; }

    /// <summary>Maximum age for per-PID log files in days. Env: <c>ROSLYNMCP_LOG_MAX_AGE_DAYS</c>. Default: 30.</summary>
    public int LogMaxAgeDays { get; }

    /// <summary>
    ///     Minimum server start count before a pruning pass runs.
    ///     Env: <c>ROSLYNMCP_PRUNE_MIN_RUNS</c>. Default: 3.
    /// </summary>
    public int PruneMinRuns { get; }

    /// <summary>
    ///     Override MSBuild installation path — a dotnet SDK directory or a Visual Studio
    ///     <c>MSBuild\Current\Bin</c> directory. CLI: <c>--msbuild-path</c>.
    ///     Env: <c>ROSLYNMCP_MSBUILD_PATH</c>. Consumed by <see cref="MSBuildBootstrap.EnsureReady"/>,
    ///     which applies it in every mode except <see cref="WorkspaceMode.Adhoc"/> (that mode skips
    ///     MSBuild entirely). An empty value from either source is treated as absent — unlike
    ///     <see cref="LogPath"/>, an empty MSBuild path carries no meaning.
    /// </summary>
    public string? MsBuildPath { get; }

    /// <summary>
    ///     Visual Studio version pin, normalized to a vswhere <c>-version</c> range such as
    ///     <c>[17.0,18.0)</c>. CLI: <c>--vs-version</c> (<c>17</c>, <c>17.14</c>, or a raw range).
    ///     Env: <c>ROSLYNMCP_VS_VERSION</c>. <c>null</c> when neither source supplied a valid value —
    ///     the project file may then fill it in (see <see cref="ProjectConfig.EffectiveVsVersion"/>).
    ///     Consumed by <see cref="MSBuildBootstrap.EnsureReady"/>: in VS mode it narrows vswhere's
    ///     search; in every other mode but adhoc it pins the out-of-process .NET Framework BuildHost,
    ///     which otherwise picks the newest installed Visual Studio regardless of what this process
    ///     registered. <see cref="MsBuildPath"/>, being more specific, wins when both are set.
    /// </summary>
    public string? VsVersion { get; }

    /// <summary>Whether <see cref="VsVersion"/> came from a CLI arg or env var, blocking the project file's value.</summary>
    public bool VsVersionSpecified => VsVersion is not null;

    /// <summary>
    ///     The raw <c>--vs-version</c> / <c>ROSLYNMCP_VS_VERSION</c> value that failed to normalize,
    ///     or <c>null</c>. Logged once at startup — a silently ignored pin would reproduce the exact
    ///     failure the pin exists to prevent.
    /// </summary>
    public string? VsVersionRejected { get; }

    /// <summary>
    ///     One line per setting from the command line or a <c>ROSLYNMCP_*</c> variable whose value was
    ///     not understood, saying what was used instead (#232). The fallback is unchanged — a typo must
    ///     not keep the server from starting — but it used to be silent: <c>ROSLYNMCP_WORKSPACE=skd</c>
    ///     was auto-detection with nothing to say why. Built here, before the logger exists, and
    ///     logged by <c>Program</c> as <c>Config — WARN: …</c> once the logger does.
    /// </summary>
    public string[] Warnings { get; }

    // Filled while the constructor reads the settings; Warnings is its copy.
    readonly List<string> warnings = [];

    /// <summary>
    ///     Disables pinning the out-of-process Roslyn BuildHost to the Visual Studio MSBuild
    ///     instance the server resolved. CLI: <c>--no-buildhost-pin</c> (bare flag).
    ///     Env: <c>ROSLYNMCP_NO_BUILDHOST_PIN</c> = <c>true</c>. Default: <c>false</c> (pinning on).
    ///     When off (default), <see cref="MSBuildBootstrap"/> sets <c>VSINSTALLDIR</c>/<c>VSCMD_VER</c> so the
    ///     BuildHost selects the same VS instance the server chose, instead of the newest installed
    ///     one — which may be an incompatible preview that crashes on load.
    /// </summary>
    public bool NoBuildHostPin { get; }

    /// <summary>
    ///     Enables live MCP elicitation on ambiguous symbol matches (interactive picker) instead
    ///     of the default structured candidate-list failure that agents recover from on their own.
    ///     CLI: <c>--elicit</c> (bare flag, or explicit <c>true</c>/<c>false</c> value).
    ///     Env: <c>ROSLYNMCP_ELICIT</c> = <c>true</c>. Default: <c>false</c>.
    /// </summary>
    public bool Elicit { get; }

    /// <summary>
    ///     Whether <see cref="Elicit"/> was explicitly set by a CLI arg or env var. Exists so the
    ///     project-config layer (<see cref="ProjectConfig"/>) knows when it may fill in a value:
    ///     an explicit <c>--elicit false</c> blocks a project file's <c>elicit: true</c>. Each
    ///     source binds only when it parses to a valid bool — an unparseable <c>--elicit</c> value
    ///     falls through to <c>ROSLYNMCP_ELICIT</c>, and an absent/invalid value in both sources
    ///     lets the project file decide.
    /// </summary>
    public bool ElicitSpecified { get; }

    /// <summary>
    ///     Whether <see cref="WorkspaceMode"/> was explicitly set to a concrete mode by a CLI arg
    ///     or env var. Exists so the project-config layer (<see cref="ProjectConfig"/>) knows when
    ///     it may fill in a value. An explicit <c>--workspace auto</c> is non-binding: it falls
    ///     through to <c>ROSLYNMCP_WORKSPACE</c>, and when neither source names a concrete mode
    ///     the value counts as unspecified — auto is "let the server decide", so a project file's
    ///     mode may still apply.
    /// </summary>
    public bool WorkspaceModeSpecified { get; }

    /// <summary>
    ///     Directory (or .sln/.slnx/.csproj file) that seeds the session's default workspace — the one
    ///     tools use when an agent omits <c>projectPath</c>. CLI: <c>--root &lt;path&gt;</c>, or the first
    ///     bare positional argument (so the long-documented <c>"args": ["."]</c> finally means something).
    ///     Env: <c>ROSLYNMCP_ROOT</c>. <c>null</c> when neither is given — the process CWD is used instead.
    ///     Kept raw: resolution against the CWD, and the search for a solution, happen lazily in
    ///     <see cref="WorkspaceManager"/> on the first call that needs a default.
    /// </summary>
    public string? Root { get; }

    /// <summary>
    ///     Where <see cref="Root"/> came from: <c>--root</c>, <c>positional argument</c> or
    ///     <c>ROSLYNMCP_ROOT</c>; <c>null</c> when it is unset and the process CWD stands in.
    ///     Reported by <c>roslyn_info</c>, so that a default workspace nobody expected can be traced
    ///     to the setting that chose it (#298).
    /// </summary>
    public string? RootSource { get; }

    /// <summary>
    ///     Extra directory names the server stays out of when walking and watching a workspace, on
    ///     top of the built-in list (see <see cref="IgnoreRules"/>). CLI: <c>--ignore &lt;name&gt;</c>
    ///     (may repeat). Env: <c>ROSLYNMCP_IGNORE</c>, comma- or semicolon-separated. Bare directory
    ///     names only — entries with a path separator or wildcard are dropped. Empty when neither
    ///     source supplied a valid name; the project file may then fill it in
    ///     (see <see cref="ProjectConfig.EffectiveIgnore"/>).
    /// </summary>
    public string[] IgnoreNames { get; }

    /// <summary>Whether <see cref="IgnoreNames"/> came from a CLI arg or env var, blocking the project file's list.</summary>
    public bool IgnoreSpecified => IgnoreNames.Length > 0;

    /// <summary>
    ///     The configuration every workspace is loaded and built under (#603). CLI:
    ///     <c>--configuration &lt;name&gt;</c>. Env: <c>ROSLYNMCP_CONFIGURATION</c>. <c>null</c> when
    ///     neither gave a valid name; the project file may then fill it in
    ///     (see <see cref="BuildSettings.For"/>).
    /// </summary>
    public string? Configuration { get; }

    /// <summary>Which of the two set <see cref="Configuration"/>; null when neither did.</summary>
    public string? ConfigurationSource { get; }

    /// <summary>
    ///     MSBuild global properties for every workspace load and <c>dotnet</c> command (#603). CLI:
    ///     <c>--property Name=Value</c> (may repeat). Env: <c>ROSLYNMCP_PROPERTIES</c>,
    ///     <c>Name=Value</c> pairs separated by semicolons. The command line's list wins as a whole.
    ///     Empty when neither gave a valid property; the project file may then fill it in.
    /// </summary>
    public System.Collections.Immutable.ImmutableArray<KeyValuePair<string, string>> Properties { get; }

    /// <summary>Which of the two set <see cref="Properties"/>; null when neither did.</summary>
    public string? PropertiesSource { get; }

    // ── Env var only ─────────────────────────────────────────────────────────

    /// <summary>
    ///     Backup storage path. Env: <c>ROSLYNMCP_BACKUP_PATH</c>.
    ///     <c>null</c> → default path. Empty string → backups disabled.
    /// </summary>
    public string? BackupPath { get; }

    /// <summary>Maximum number of simultaneously cached workspaces. Env: <c>ROSLYNMCP_MAX_CACHED_WORKSPACES</c>. Minimum 1.</summary>
    public int MaxCachedWorkspaces { get; }

    /// <summary>
    ///     Timeout for MSBuild workspace loads, in seconds. Env: <c>ROSLYNMCP_LOAD_TIMEOUT_SECONDS</c>.
    ///     Default: 300. Values 1–9 clamp to 10; 0 or negative disables the timeout.
    /// </summary>
    public int LoadTimeoutSeconds { get; }

    /// <summary>Disables the project-path inference cache. Env: <c>ROSLYNMCP_DISABLE_PATH_CACHE</c> = <c>true</c>.</summary>
    public bool DisablePathCache { get; }

    /// <summary>
    ///     Whether the code refactoring tools run and the code fix tools see more than the bundled
    ///     fixers (#389). CLI: <c>--code-actions on|off</c>. Env: <c>ROSLYNMCP_CODE_ACTIONS</c>.
    ///     Default: on. Meaningful only when <see cref="CodeActionsSpecified"/>; otherwise the project
    ///     and user config files decide (see <see cref="CodeActionSettings.Resolve"/>).
    /// </summary>
    public bool CodeActions { get; }

    /// <summary>Whether <see cref="CodeActions"/> came from a CLI arg or env var, blocking the config files' value.</summary>
    public bool CodeActionsSpecified { get; }

    /// <summary>
    ///     Lets a committed <c>.madq_roslynmcp.json</c> load provider assemblies by path — third-party
    ///     code from a checkout, so off unless this machine's user says otherwise. CLI:
    ///     <c>--trust-project-providers</c>. Env: <c>ROSLYNMCP_TRUST_PROJECT_PROVIDERS</c> = <c>true</c>.
    ///     The user's own config file can grant it too (<see cref="UserConfig"/>).
    /// </summary>
    public bool TrustProjectProviders { get; }

    /// <summary>
    ///     The user's config file instead of the default under the per-user data directory. Env:
    ///     <c>ROSLYNMCP_USER_CONFIG</c>. The harness points its servers at a file of its own so a
    ///     developer's settings never reach a test. <c>null</c> → default path.
    /// </summary>
    public string? UserConfigPath { get; }

    ServerArgs(string[] args)
    {
        // Single forward pass: collect all flag–value pairs.
        // A token is treated as a flag value only if it does not itself start with '-'.
        // Paths starting with '-' are not supported — use './' prefix or absolute paths.
        string? workspaceFlag = null
;
        string? logPathFlag   = null;
        string? msBuildFlag   = null;
        string? vsVersionFlag = null;
        string? elicitFlag    = null; // "true"/"false" from CLI; null = flag absent
        string? rootFlag      = null;
        string? rootPositional = null;
        var     noBuildHostPin = false;
        string? codeActionsFlag = null; // "on"/"off" from CLI; null = flag absent
        var     trustProjectProviders = false;
        var     preload       = new List<string>();
        var     ignore        = new List<string>();
        string? configurationFlag = null;
        var     propertyFlags = new List<string>();
		
		var length = args.Length;
		
		for(var i = 0; i < length; i++) {

            var arg = args[i];

            // A bare token that is not a flag's value: the first one is the default-workspace root.
            if(!arg.StartsWith('-')) {

                rootPositional ??= arg;
                continue;
            }

            // dotnet's own spelling of a property, one token (-p:Name=Value, /p: starts with no
            // '-' and is a root above): copied from a build's command line it matched no flag, set
            // nothing in silence, and took the next token, often the root, for its value.
            if(arg.IndexOf(':') is > 0 and var colon && arg[..colon].ToLowerInvariant() is "-p" or "-property" or "--property" && arg.IndexOf('=', colon) > 0) {

                // The flag to use instead is named only where it would be taken: for the likeliest
                // token to be copied, -p:Configuration=Release, --property is refused in its turn.
                var (name, text) = BuildSettings.Split(arg[(colon + 1)..]);

                var instead = "Configuration".Equals(name, StringComparison.OrdinalIgnoreCase) ? $"the configuration is --configuration {text}"
                    : BuildSettings.InvalidProperty(name, text) is { } refused               ? $"and --property would not take it either: {refused}"
                    : $"a property is two arguments — --property {name}={text}";

                warnings.Add($"'{arg}' is not used: -p is --preload here; {instead}");
                continue;
            }

            var flag = arg.ToLowerInvariant();
            var next = i + 1 < length && !args[i + 1].StartsWith('-')
                ? args[i + 1]
                : null;

            // What follows a flag is its value only when the flag takes one. After an on/off flag
            // that is a token that reads as on/off, and nothing else: `--elicit .` must leave the
            // `.` to be the positional root, which it used to swallow (#298), while
            // `--no-buildhost-pin true` must not make `true` the root. A flag this build does not
            // know keeps the token, as it always has: it may be a newer build's flag with a value.
            var value = flag switch {

                "--no-buildhost-pin" or "--trust-project-providers" or "--elicit" or "--code-actions"
                    => ParseOnOff(next) is not null ? next : null,
                _   => next,
            };

            if(value is not null)
                i++;

            switch(flag) {

                case "--workspace":
                    workspaceFlag = value;
                    break;

                case "-p":
                case "--preload":
                    if(value is not null)
                        preload.Add(value);

                    break;

                case "--ignore":
                    if(value is not null)
                        ignore.Add(value);

                    break;

                case "--configuration":
                    configurationFlag = value;
                    break;

                case "--property":
                    if(value is not null)
                        propertyFlags.Add(value);

                    break;

                case "--log-path":
                    logPathFlag = value;
                    break;

                case "--msbuild-path":
                    msBuildFlag = value;
                    break;

                case "--vs-version":
                    vsVersionFlag = value;
                    break;

                case "--root":
                    rootFlag = value;
                    break;

                case "--elicit":
                    // Bare flag means enabled; an explicit true/false value is also accepted.
                    elicitFlag = value ?? "true";
                    break;

                case "--no-buildhost-pin":
                    // Bare flag means the pin is disabled; an on/off token after it says otherwise.
                    noBuildHostPin = ParseOnOff(value) ?? true;
                    break;

                case "--code-actions":
                    // Bare flag means on; an explicit on/off (or true/false) value is also accepted.
                    codeActionsFlag = value ?? "on";
                    break;

                case "--trust-project-providers":
                    // Bare flag grants the trust; an on/off token after it says otherwise, so that
                    // `--trust-project-providers false` is not a grant.
                    trustProjectProviders = ParseOnOff(value) ?? true;
                    break;
            }
        }

        // Per-value precedence: a source binds only when it parses to a concrete mode. A merge
        // on mere presence (?? on the raw strings) would let a non-binding CLI value mask a
        // valid env var — e.g. `--workspace auto` silently ignoring ROSLYNMCP_WORKSPACE=sdk.
        var workspaceFromCli = ParseWorkspaceMode(workspaceFlag);

        WorkspaceMode = workspaceFromCli != WorkspaceMode.Auto
            ? workspaceFromCli
            : ParseWorkspaceMode(Env("ROSLYNMCP_WORKSPACE"));

        // Specified iff CLI or env parsed to a concrete mode — "auto" from either source stays
        // unspecified so a project file's mode may still apply (see the property doc).
        WorkspaceModeSpecified = WorkspaceMode != WorkspaceMode.Auto;

        WarnUnlessWorkspaceMode("--workspace", workspaceFlag);
        WarnUnlessWorkspaceMode("ROSLYNMCP_WORKSPACE", Env("ROSLYNMCP_WORKSPACE"));

        PreloadPaths = [..preload];

        // The CLI list beats the env var as a whole, like every other setting — but only when it
        // holds at least one valid name, so a mistyped --ignore cannot mask ROSLYNMCP_IGNORE.
        IgnoreNames = NormalizeIgnoreNames(ignore) is { Length: > 0 } cliIgnore
            ? cliIgnore
            : NormalizeIgnoreNames((Env("ROSLYNMCP_IGNORE") ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // Per-value precedence, as for the workspace mode: a source binds only when its value is a
        // configuration name, so a mistyped --configuration cannot mask the env var.
        var envConfiguration = Env("ROSLYNMCP_CONFIGURATION");

        if(!string.IsNullOrWhiteSpace(configurationFlag) && BuildSettings.InvalidConfiguration(configurationFlag) is { } badFlag)
            warnings.Add($"--configuration '{configurationFlag}' is not used: {badFlag} — ignored");

        if(!string.IsNullOrWhiteSpace(envConfiguration) && BuildSettings.InvalidConfiguration(envConfiguration) is { } badEnv)
            warnings.Add($"ROSLYNMCP_CONFIGURATION='{envConfiguration}' is not used: {badEnv} — ignored");

        (Configuration, ConfigurationSource) =
            BuildSettings.InvalidConfiguration(configurationFlag) is null ? (configurationFlag, "--configuration")
            : BuildSettings.InvalidConfiguration(envConfiguration) is null ? (envConfiguration, "ROSLYNMCP_CONFIGURATION")
            : ((string?) null, (string?) null);

        // The command line's properties beat the env var's as a whole, like the ignore list, and
        // only when one of them is valid.
        var cliProperties = BuildSettings.Accept(propertyFlags.Select(BuildSettings.Split), "--property", warnings);
        var envProperties = BuildSettings.Accept(
            (Env("ROSLYNMCP_PROPERTIES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(BuildSettings.Split),
            "ROSLYNMCP_PROPERTIES", warnings);

        (Properties, PropertiesSource) =
            !cliProperties.IsEmpty ? (cliProperties, "--property")
            : !envProperties.IsEmpty ? (envProperties, "ROSLYNMCP_PROPERTIES")
            : (cliProperties, (string?) null);

        // -p is --preload here and a property for dotnet: "-p Flavor=blue" preloaded a path of that
        // name and set nothing, in silence. Said for what names no file or directory. The
        // configuration reads like one too, is refused as one, and is the likeliest to be typed
        // this way: it is named with the flag that takes it.
        foreach(var path in preload) {

            if(BuildSettings.Split(path) is not (var name, { } text) || File.Exists(path) || Directory.Exists(path))
                continue;

            if("Configuration".Equals(name, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"--preload '{path}' names no file or directory and reads like a configuration — -p is --preload; the configuration is --configuration {text}");

            else if(BuildSettings.InvalidProperty(name, "x") is null)
                warnings.Add($"--preload '{path}' names no file or directory and reads like a property — -p is --preload; an MSBuild property is --property {path}");
        }

        // Explicit flag beats the positional alias; either beats the env var. Empty means absent —
        // an empty root carries no meaning, same reasoning as MsBuildPath below.
        Root = NullIfEmpty(rootFlag) ?? NullIfEmpty(rootPositional) ?? NullIfEmpty(Env("ROSLYNMCP_ROOT"));

        RootSource = NullIfEmpty(rootFlag) is not null ? "--root"
            : NullIfEmpty(rootPositional) is not null ? "positional argument"
            : Root is not null ? "ROSLYNMCP_ROOT"
            : null;

        // LogPath keeps a presence-based merge: its empty string is load-bearing (logging disabled),
        // so an explicit --log-path "" must mask ROSLYNMCP_LOG_PATH. MsBuildPath has no such
        // meaning for empty, so each source binds only when non-empty — otherwise --msbuild-path ""
        // would silently suppress a valid ROSLYNMCP_MSBUILD_PATH and then fall through to
        // auto-discovery, the same inverted precedence this property was fixed for (issue #231).
        LogPath     = logPathFlag ?? Env("ROSLYNMCP_LOG_PATH");
        MsBuildPath = NullIfEmpty(msBuildFlag) ?? NullIfEmpty(Env("ROSLYNMCP_MSBUILD_PATH"));

        // Per-value precedence, as for --elicit: a source binds only when it normalizes to a valid
        // vswhere range, so a typo'd --vs-version cannot mask a valid ROSLYNMCP_VS_VERSION. The
        // first rejected raw value is kept for a startup warning — a silently dropped pin would
        // reproduce the exact failure the pin exists to prevent.
        var envVsVersion = Env("ROSLYNMCP_VS_VERSION");

        var cliVsVersionValid = VsVersionPin.TryNormalize(vsVersionFlag, out var cliVsVersion);
        var envVsVersionValid = VsVersionPin.TryNormalize(envVsVersion,  out var envVsVersionRange);

        VsVersion = cliVsVersionValid ? cliVsVersion
            : envVsVersionValid ? envVsVersionRange
            : null;

        VsVersionRejected = !cliVsVersionValid && !string.IsNullOrWhiteSpace(vsVersionFlag) ? vsVersionFlag
            : !envVsVersionValid && !string.IsNullOrWhiteSpace(envVsVersion) ? envVsVersion
            : null;

        // Per-value precedence: the CLI flag binds only when it reads as on/off;
        // otherwise the env var is consulted. An unparseable --elicit value must not
        // suppress a valid ROSLYNMCP_ELICIT. A valid value from either source counts as
        // "specified" and blocks the project-config layer; otherwise the decision stays open.
        // That tri-state is why the env var uses bool.TryParse rather than the EnvTrue helper
        // below — it needs to distinguish "parsed" from "false". Plain on/off flags use EnvTrue.
        // The CLI value is read as the argument loop took it (ParseOnOff): `--elicit off` must
        // not come out as on.
        // The env var is checked whichever source wins, as every setting's is: a typo is worth
        // saying also while the command line happens to cover it.
        var envElicitRaw    = Env("ROSLYNMCP_ELICIT");
        var envElicitParsed = bool.TryParse(envElicitRaw, out var envElicit);

        if(!envElicitParsed && !string.IsNullOrWhiteSpace(envElicitRaw))
            warnings.Add($"ROSLYNMCP_ELICIT='{envElicitRaw}' is not true or false — ignored");

        if(ParseOnOff(elicitFlag) is { } cliElicit) {

            ElicitSpecified = true;
            Elicit          = cliElicit;
        }
        else {

            ElicitSpecified = envElicitParsed;
            Elicit          = ElicitSpecified && envElicit;
        }

        BackupPath = Env("ROSLYNMCP_BACKUP_PATH");

        BackupMaxAgeDays = EnvInt("ROSLYNMCP_BACKUP_MAX_AGE_DAYS", 1, FilePruner.DefaultBackupAgeDays);

        BackupOrphanMaxAgeDays = Math.Min(BackupMaxAgeDays, EnvInt("ROSLYNMCP_BACKUP_ORPHAN_MAX_AGE_DAYS", 1, FilePruner.DefaultBackupOrphanAgeDays));
        LogMaxAgeDays    = EnvInt("ROSLYNMCP_LOG_MAX_AGE_DAYS",    1, FilePruner.DefaultLogAgeDays);
        PruneMinRuns     = EnvInt("ROSLYNMCP_PRUNE_MIN_RUNS",      1, FilePruner.DefaultMinRuns);

        // Resolve the effective log path once — PID injected before the extension.
        // FileLogger, the crash handler, and LogViewer all read this instead of
        // independently computing a path.
        var logBase = LogPath?.Length == 0
            ? null  // explicitly disabled
            : LogPath
              ?? Path.Combine(
                  Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                  "RoslynMcp", "logs", "roslynmcp.log"
              );

        if(logBase is null) {
            ResolvedLogPath = null;
        }
        else {

            var dir  = Path.GetDirectoryName(logBase) ?? ".";
            var stem = Path.GetFileNameWithoutExtension(logBase);
            var ext  = Path.GetExtension(logBase);

            ResolvedLogPath = Path.Combine(dir, $"{stem}.{Environment.ProcessId}{ext}");
        }

        DisablePathCache = EnvTrue("ROSLYNMCP_DISABLE_PATH_CACHE");

        // CLI flag OR env var disables the pin. A plain on/off flag — no tri-state needed. The env
        // var is read first so that a value it does not understand is said also when the flag is set.
        NoBuildHostPin = EnvTrue("ROSLYNMCP_NO_BUILDHOST_PIN") || noBuildHostPin;

        // Tri-state like --elicit: a source binds only when it parses, so a typo cannot mask the env
        // var, and a value from neither leaves the decision to the project and user config files.
        var envCodeActionsRaw = Env("ROSLYNMCP_CODE_ACTIONS");
        var envCodeActions    = ParseOnOff(envCodeActionsRaw);

        if(envCodeActions is null && !string.IsNullOrWhiteSpace(envCodeActionsRaw))
            warnings.Add($"ROSLYNMCP_CODE_ACTIONS='{envCodeActionsRaw}' is not on or off — ignored");

        if(ParseOnOff(codeActionsFlag) is { } cliCodeActions) {

            CodeActionsSpecified = true;
            CodeActions          = cliCodeActions;
        }
        else {

            CodeActionsSpecified = envCodeActions is not null;
            CodeActions          = envCodeActions ?? true;
        }

        // A grant from either source, as for the pin above: `--trust-project-providers false` is
        // no grant of its own, and does not take back one the env var or the user's file gives.
        TrustProjectProviders = EnvTrue("ROSLYNMCP_TRUST_PROJECT_PROVIDERS") || trustProjectProviders;
        UserConfigPath        = NullIfEmpty(Env("ROSLYNMCP_USER_CONFIG"));

        MaxCachedWorkspaces = EnvInt("ROSLYNMCP_MAX_CACHED_WORKSPACES", 1, 5);

        // Not EnvInt: the clamp is two-sided — 0 or negative disables the timeout outright,
        // while 1–9 raise to a 10s floor. A single minimum cannot express both.
        var loadTimeoutRaw = Env("ROSLYNMCP_LOAD_TIMEOUT_SECONDS");

        var loadTimeoutParsed = int.TryParse(loadTimeoutRaw, out var loadTimeout);

        LoadTimeoutSeconds = loadTimeoutParsed
            ? (loadTimeout <= 0 ? 0 : Math.Max(10, loadTimeout))
            : 300;

        if(loadTimeoutParsed) {

            if(loadTimeout is > 0 and < 10)
                warnings.Add($"ROSLYNMCP_LOAD_TIMEOUT_SECONDS='{loadTimeoutRaw}' is below 10 — using 10");
        }
        else if(!string.IsNullOrWhiteSpace(loadTimeoutRaw))
            warnings.Add($"ROSLYNMCP_LOAD_TIMEOUT_SECONDS='{loadTimeoutRaw}' is not a whole number — using 300");

        Warnings = [..warnings];
    }

    // A --workspace or ROSLYNMCP_WORKSPACE value that names no mode. The value is ignored either
    // way; the other source, the project file or auto-detection decides.
    void WarnUnlessWorkspaceMode(string source, string? value)
    {
        if(string.IsNullOrWhiteSpace(value) || value.ToLowerInvariant() is "sdk" or "vs" or "adhoc" or "auto")

            return;

        warnings.Add(source.StartsWith('-')
            ? $"{source} '{value}' is not sdk, vs, adhoc or auto — ignored"
            : $"{source}='{value}' is not sdk, vs, adhoc or auto — ignored");
    }

    static WorkspaceMode ParseWorkspaceMode(string? value) => value?.ToLowerInvariant() switch {

        "sdk"   => WorkspaceMode.Sdk,
        "vs"    => WorkspaceMode.Vs,
        "adhoc" => WorkspaceMode.Adhoc,
        _       => WorkspaceMode.Auto,
    };

    /// <summary>An on/off switch value; null when the value is absent or neither — the caller then asks the next source.</summary>
    static bool? ParseOnOff(string? value) => value?.ToLowerInvariant() switch {

        "on" or "true" or "yes" or "1"  => true,
        "off" or "false" or "no" or "0" => false,
        _                               => null,
    };

    /// <summary>
    ///     Keeps the valid, distinct directory names of an ignore list, capped at
    ///     <see cref="IgnoreRules.MaxConfiguredNames"/>. Shared with <see cref="ProjectConfig"/> so
    ///     every source applies one rule.
    /// </summary>
    internal static string[] NormalizeIgnoreNames(IEnumerable<string?> names) =>
    [
        ..names
            .Where(IgnoreRules.IsValidConfiguredName)
            .Select(name => name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(IgnoreRules.MaxConfiguredNames)
    ];

    // ── Env var readers ──────────────────────────────────────────────────────
    // Private on purpose. ServerArgs is already the process-wide sanitizing layer for every
    // ROSLYNMCP_* setting; these just remove the repetition inside it. Env vars read elsewhere
    // (DOTNET_ROOT, PATH, XDG_CONFIG_HOME) are discovery probes, not configuration, and are
    // validated at their point of use — they deliberately do not route through here.

    static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    ///     Parses an int env var, clamping to <paramref name="min"/>; unset or unparseable →
    ///     <paramref name="fallback"/>. A value that is not a number, or is below the minimum, is
    ///     said in <see cref="Warnings"/>.
    /// </summary>
    int EnvInt(string name, int min, int fallback)
    {
        var raw = Env(name);

        if(int.TryParse(raw, out var value)) {

            if(value < min)
                warnings.Add($"{name}='{raw}' is below {min} — using {min}");

            return Math.Max(min, value);
        }

        if(!string.IsNullOrWhiteSpace(raw))
            warnings.Add($"{name}='{raw}' is not a whole number — using {fallback}");

        return fallback;
    }

    /// <summary>
    ///     True only when the env var is set to the literal "true" (case-insensitive). Any other value
    ///     but "false" is said in <see cref="Warnings"/>: <c>1</c> and <c>yes</c> look like on but are
    ///     ignored. The warning does not say what the setting ends up as: a flag on the command line
    ///     may still turn it on.
    /// </summary>
    bool EnvTrue(string name)
    {
        var raw = Env(name);

        if(string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))

            return true;

        if(!string.IsNullOrWhiteSpace(raw) && !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            warnings.Add($"{name}='{raw}' is not true or false — ignored, only true turns it on");

        return false;
    }
}
