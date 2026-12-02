using System.Text.Json;

namespace RoslynMcp;

/// <summary>
///     Project-local server configuration loaded from a committed <c>.madq_roslynmcp.json</c>
///     file at (or above) the directory a request resolves to. Fills in settings where neither
///     a CLI arg nor an env var was given — precedence: CLI arg &gt; env var &gt; project file
///     &gt; built-in default.
/// </summary>
/// <remarks>
///     <para>
///         Unlike <see cref="ServerArgs"/> (parsed once at startup), the project file can only
///         be found after a request supplies a project path — MCP clients rarely start the
///         server in the project directory, so startup-CWD discovery would miss most real
///         deployments. Discovery therefore runs lazily at the consuming call sites and is
///         cached per start directory. The cache is checked against the disk at most once a
///         second (#545): a file that was edited, created or removed is read again, so an
///         edit takes effect without a restart. What a consumer has already settled with a
///         value stays settled: a loaded workspace keeps its mode, and the default workspace
///         its solution, until they are loaded again.
///     </para>
///     <para>
///         Security: this is a committed, potentially untrusted repo file. Only the
///         commit-worthy keys <c>elicit</c>, <c>workspace</c>, <c>vsVersion</c>, <c>solution</c>
///         (a bare file name beside the config file), <c>ignore</c> (bare directory names, paths below the file's
///         directory and <c>!</c> exceptions, #543), <c>configuration</c> and <c>properties</c>
///         (#603; checked by <see cref="BuildSettings"/>, and no more than a project file of
///         the same repository could set itself) and
///         <c>codeActions</c> (#389; the assembly paths it may name load only behind a per-user trust
///         opt-in) are honored.
///         Machine-specific settings (log, MSBuild, and backup paths) and <c>preload</c> are never
///         read from it, so a hostile repo cannot point the server at arbitrary local paths. A
///         Visual Studio <em>version</em> is the exception that proves the rule: it selects among
///         installs vswhere already knows about and never names a path, so it is portable and safe.
///     </para>
/// </remarks>
internal sealed class ProjectConfig
{
	/// <summary>File name written by <c>setup-project</c> and discovered by the server.</summary>
	public const string FileName = ".madq_roslynmcp.json";
	
	// Committed config files should be tiny; anything bigger is suspect and skipped.
	const long maxFileSizeBytes = 64 * 1024;
	
	/// <summary>The most bytes a config file may have to be read: for a tool that writes the file (#545), which must not edit one the server makes nothing of.</summary>
	public const long MaxFileSize = maxFileSizeBytes;
	
	// Entries evicted above this to prevent unbounded growth in long-running server sessions.
	const int cacheMaxSize = 500;
	
	// Parsed configs keyed by the normalized directory the walk started from, each with the file
	// it was read from (empty: none was found), that file's stamp, and when the two were last
	// compared with the disk.
	static readonly Dictionary<string, (ProjectConfig Config, string File, long Stamp, long CheckedAt)> cache = new(SecurityBoundary.PathComparer);
	
	// How long a cached config is used without a look at the disk. A lookup runs on every
	// listing, search and file lookup, and the look is a stat per directory up to the file.
	const long recheckAfterMs = 1000;
	
	// Insertion order for approximate oldest-first eviction — avoids the full-cache
	// thrash a Clear() at the cap would cause in long-running sessions.
	static readonly Queue<string> cacheOrder = new();
	
	// Static — guards the static cache across all consumers, same pattern as
	// RoslynMcpTool.pathCacheLock.
#if NET9_0_OR_GREATER
	static readonly Lock   cacheLock = new();
#else
	static readonly object cacheLock = new();
#endif
	
	/// <summary>Sentinel for "no usable project file found" — all <c>*Specified</c> flags false.</summary>
	public static readonly ProjectConfig Empty = new(false, false, false, WorkspaceMode.Auto, null, null, [], CodeActionConfig.Empty, "");
	
	/// <summary>Whether the file supplied a valid boolean <c>elicit</c> value.</summary>
	public bool ElicitSpecified { get; }
	
	/// <summary>The file's <c>elicit</c> value; meaningful only when <see cref="ElicitSpecified"/> is true.</summary>
	public bool Elicit { get; }
	
	/// <summary>Whether the file supplied a valid <c>workspace</c> value (<c>sdk</c>/<c>vs</c>/<c>adhoc</c>).</summary>
	public bool WorkspaceSpecified { get; }
	
	/// <summary>The file's <c>workspace</c> mode; meaningful only when <see cref="WorkspaceSpecified"/> is true.</summary>
	public WorkspaceMode Workspace { get; }
	
	/// <summary>
	///     The file's <c>vsVersion</c> pin, normalized to a vswhere <c>-version</c> range (see
	///     <see cref="VsVersionPin"/>); <c>null</c> when absent or invalid.
	/// </summary>
	public string? VsVersion { get; }
	
	/// <summary>
	///     Full path of the solution pinned by the file's <c>solution</c> key — the default workspace when
	///     an agent omits <c>projectPath</c> and the root holds more than one solution. <c>null</c> when
	///     absent or invalid. Only a bare <c>.sln</c>/<c>.slnx</c> file name beside the config file is
	///     accepted, so a committed file can never name a path outside its own directory.
	/// </summary>
	public string? Solution { get; }
	
	/// <summary>
	///     The file's <c>ignore</c> list: extra directory names the server stays out of (see
	///     <see cref="IgnoreRules"/>). Bare names only, so a committed file cannot name a path. Empty
	///     when absent.
	/// </summary>
	public string[] Ignore { get; }
	
	/// <summary>
	///     The entries of the file's <c>ignore</c> list that are paths and not names (#543), as
	///     <see cref="IgnoreRules.TryNormalizePathEntry"/> leaves them: relative to the file's own
	///     directory, with forward slashes; <c>a/b</c> is that one directory, <c>a/*</c> every
	///     directory directly inside <c>a</c>, and <c>!a/b</c> takes one directory back out of
	///     whatever hides it, a built-in name included. A path below the file's directory only:
	///     no <c>..</c>, nothing rooted, so a committed file still cannot name a place outside
	///     its own tree. Empty when absent.
	/// </summary>
	public string[] IgnorePaths { get; private init; } = [];
	
	/// <summary>
	///     The file's <c>codeActions</c> section (#389): which providers the code refactoring and code
	///     fix tools run, merged with the user's own file by <see cref="CodeActionSettings.Resolve"/>.
	///     A committed file may name assembly paths, but they load only once the user trusts them.
	///     <see cref="CodeActionConfig.Empty"/> when absent.
	/// </summary>
	public CodeActionConfig CodeActions { get; }
	
	/// <summary>
	///     The file's <c>configuration</c> (#603): the configuration a workspace below the file is
	///     loaded and built under, where neither the command line nor the environment names one.
	///     A name, never a path, so a committed file can carry it. <c>null</c> when absent or invalid.
	/// </summary>
	public string? Configuration { get; private init; }
	
	/// <summary>
	///     The file's <c>properties</c> (#603): MSBuild global properties for the loads and
	///     <c>dotnet</c> commands of a workspace below the file, each checked by
	///     <see cref="BuildSettings.InvalidProperty"/>. Empty when absent.
	/// </summary>
	public System.Collections.Immutable.ImmutableArray<KeyValuePair<string, string>> Properties { get; private init; } = [];
	
	/// <summary>Full path of the file this config was loaded from; empty for <see cref="Empty"/>.</summary>
	public string SourcePath { get; }
	
	ProjectConfig(bool elicitSpecified, bool elicit, bool workspaceSpecified, WorkspaceMode workspace, string? vsVersion, string? solution, string[] ignore, CodeActionConfig codeActions, string sourcePath)
	{
		Ignore             = ignore;
		ElicitSpecified    = elicitSpecified;
		Elicit             = elicit;
		WorkspaceSpecified = workspaceSpecified;
		Workspace          = workspace;
		VsVersion          = vsVersion;
		Solution           = solution;
		CodeActions        = codeActions;
		SourcePath         = sourcePath;
	}
	
	/// <summary>
	///     The effective elicitation setting for a request touching <paramref name="pathInProject"/>:
	///     an explicit CLI arg or env var (<see cref="ServerArgs.ElicitSpecified"/>) always wins;
	///     otherwise the project file's <c>elicit</c> value; otherwise false.
	/// </summary>
	public static bool EffectiveElicit(string pathInProject, FileLogger logger)
	{
		if(ServerArgs.Current.ElicitSpecified)
			
			return ServerArgs.Current.Elicit;
		
		var config = ForPath(pathInProject, logger);
		
		return config.ElicitSpecified && config.Elicit;
	}
	
	/// <summary>
	///     The effective workspace mode for a load of <paramref name="pathInProject"/>:
	///     an explicit CLI arg or env var (<see cref="ServerArgs.WorkspaceModeSpecified"/>) always
	///     wins; otherwise the project file's <c>workspace</c> value; otherwise
	///     <see cref="WorkspaceMode.Auto"/>. Note an explicit <c>--workspace auto</c> parses to
	///     Auto and therefore does not pin auto-detection over a project file's mode.
	/// </summary>
	public static WorkspaceMode EffectiveWorkspaceMode(string pathInProject, FileLogger logger)
	{
		if(ServerArgs.Current.WorkspaceModeSpecified)
			
			return ServerArgs.Current.WorkspaceMode;
		
		var config = ForPath(pathInProject, logger);
		
		return config.WorkspaceSpecified ? config.Workspace : WorkspaceMode.Auto;
	}
	
	/// <summary>
	///     The effective Visual Studio version pin for a load of <paramref name="pathInProject"/>,
	///     as a vswhere <c>-version</c> range: an explicit CLI arg or env var
	///     (<see cref="ServerArgs.VsVersionSpecified"/>) always wins; otherwise the project file's
	///     <c>vsVersion</c>; otherwise <c>null</c> (newest installed Visual Studio). Honored from
	///     the committed file because a version — unlike an MSBuild path — is portable across
	///     machines and cannot point the server at an arbitrary local directory.
	/// </summary>
	public static string? EffectiveVsVersion(string pathInProject, FileLogger logger)
	{
		if(ServerArgs.Current.VsVersionSpecified)
			
			return ServerArgs.Current.VsVersion;
		
		return ForPath(pathInProject, logger).VsVersion;
	}
	
	/// <summary>
	///     The effective ignore list for the workspace containing <paramref name="pathInProject"/>:
	///     <c>--ignore</c> / <c>ROSLYNMCP_IGNORE</c> (<see cref="ServerArgs.IgnoreSpecified"/>) wins as
	///     a whole; otherwise the project file's <c>ignore</c>; otherwise empty. Returns the same
	///     array instance for the same source, which <see cref="IgnoreRules.ForRoot"/> relies on to
	///     detect an unchanged list.
	/// </summary>
	public static string[] EffectiveIgnore(string pathInProject, FileLogger logger)
	{
		if(ServerArgs.Current.IgnoreSpecified)
			
			return ServerArgs.Current.IgnoreNames;
		
		return ForPath(pathInProject, logger).Ignore;
	}
	
	/// <summary>
	///     The path entries of the effective ignore list for <paramref name="pathInProject"/>, and
	///     the directory they are relative to: the project file's, and none when <c>--ignore</c> or
	///     <c>ROSLYNMCP_IGNORE</c> is set, which replace the file's list as a whole and take names
	///     only. The same array instance for the same file, as for <see cref="EffectiveIgnore"/>.
	/// </summary>
	public static (string[] Entries, string Directory) EffectiveIgnorePaths(string pathInProject, FileLogger logger)
	{
		if(ServerArgs.Current.IgnoreSpecified)
			
			return ([], "");
		
		var config = ForPath(pathInProject, logger);
		
		return config.IgnorePaths.Length == 0 || Path.GetDirectoryName(config.SourcePath) is not { Length: > 0 } directory
			? ([], "")
			: (config.IgnorePaths, directory);
	}
	
	/// <summary>
	///     Loads (or returns the cached) config for the directory containing
	///     <paramref name="pathInProject"/> — the path itself when it is a directory. Walks up
	///     the directory tree until a <see cref="FileName"/> file or the filesystem root is hit.
	///     Never throws: any IO or parse failure degrades to <see cref="Empty"/>, or, for a file
	///     that was read before, to what it said then.
	/// </summary>
	public static ProjectConfig ForPath(string pathInProject, FileLogger logger)
	{
		try {
			
			var fullPath = Path.GetFullPath(pathInProject);
			
			var startDir = Directory.Exists(fullPath)
				? fullPath
				: Path.GetDirectoryName(fullPath);
			
			if(startDir is null)
			
				return Empty;
			
			// Normalize to avoid cache misses from trailing-separator variants.
			startDir = Path.TrimEndingDirectorySeparator(startDir);
			
			var now   = Environment.TickCount64;
			var known = false;
			
			(ProjectConfig Config, string File, long Stamp, long CheckedAt) cached;
			long asOf;
			
			lock(cacheLock) {
				
				known = cache.TryGetValue(startDir, out cached);
				asOf  = forgotten;
			}
			
			if(known && now - cached.CheckedAt < recheckAfterMs)
				
				return cached.Config;
			
			var file  = FindByWalkingUp(startDir);
			var stamp = file.Length == 0 ? 0 : StampOf(file);
			
			ProjectConfig config;
			var           unreadable = false;
			
			if(known && stamp == cached.Stamp && SecurityBoundary.PathComparer.Equals(file, cached.File))
				
				// Nothing changed: the same instance, whose arrays IgnoreRules.ForRoot knows its
				// rules by.
				config = cached.Config;
			
			else if(file.Length == 0)
				config = Empty;
			
			else
				// A file that cannot be read or parsed at this moment may be one an editor is half
				// way through saving. What it said before stays in effect.
				config = Parse(file, logger, out unreadable)
					?? (known && SecurityBoundary.PathComparer.Equals(file, cached.File) ? cached.Config : Empty);
			
			// A file that did not parse is read again when it changes, so its stamp is kept. One
			// that could not be read at all, held by another process without sharing, may be
			// complete on disk already: its stamp will not move again, and keeping it would pin
			// what the file said before for good. It gets a stamp nothing matches, and is tried
			// again at the next look.
			if(unreadable)
				stamp = long.MinValue;
			
			lock(cacheLock) {
				
				// Forgotten since this lookup began: what was read may be the file from before the
				// write that asked for it. It answers this call and is not kept, so the next one
				// reads the file as it is now.
				if(asOf != forgotten)
					
					return config;
				
				// Another thread may have loaded the same dir while we walked; don't double-track
				// it in cacheOrder, which would desync the queue from the dictionary.
				if(!cache.ContainsKey(startDir)) {
					
					// Approximate oldest-first eviction: drop the oldest 20% when the cap is hit,
					// avoiding the periodic full-cache thrash a Clear() would cause.
					if(cache.Count >= cacheMaxSize) {
						
						var evictCount = Math.Max(1, cacheMaxSize / 5);
						
						for(int i = 0; i < evictCount && cacheOrder.Count > 0; i++)
							cache.Remove(cacheOrder.Dequeue());
					}
					
					cacheOrder.Enqueue(startDir);
				}
				
				cache[startDir] = (config, file, stamp, now);
			}
			
			return config;
		}
		catch(Exception ex) {
			
			logger.LogInfo("ProjectConfig", $"WARN: lookup failed for '{pathInProject}': {ex.Message}");
			
			return Empty;
		}
	}

	/// <summary>
	///     Forgets every cached config, so that the next lookup reads its file: for a write by
	///     the server itself (<c>roslyn_ignore</c>, #545), whose answer must not rest on the
	///     second a cached config is used unchecked.
	/// </summary>
	public static void Forget()
	{
		lock(cacheLock) {
			
			cache.Clear();
			cacheOrder.Clear();
			
			forgotten++;
		}
	}
	
	// Counts the calls of Forget, under cacheLock: a lookup that began before one must not put
	// what it read into the cache after it.
	static long forgotten;

	// Last-write ticks mixed with the length, as IgnoreRules stamps a .gitignore; 0 for a file that
	// cannot be looked at, which is then compared as changed against any stamp it had.
	static long StampOf(string file)
	{
		try {
			
			var info = new FileInfo(file);
			
			return info.Exists ? info.LastWriteTimeUtc.Ticks ^ info.Length : 0;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return 0;
		}
	}
	
	/// <summary>
	///     The config file a lookup from <paramref name="directory"/> finds, the nearest at or above
	///     it, or empty when there is none: for a tool that writes the file (#545), which must
	///     know the file also where the parser makes nothing of it.
	/// </summary>
	public static string FindFile(string directory)
		=> FindByWalkingUp(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))
	;
	

	// Walks up from startDir looking for FileName; same loop shape as RoslynMcpTool.HooksInstalled.
	// The nearest file, or empty when there is none.
	static string FindByWalkingUp(string startDir)
	{
		var dir = startDir;
		
		while(true) {
			
			var candidate = Path.Combine(dir, FileName);
			
			if(File.Exists(candidate))
				
				return candidate;
			
			var parent = Directory.GetParent(dir);
			
			if(parent is null || parent.FullName == dir)
				
				return "";
			
			dir = parent.FullName;
		}
	}
	
	// Parses one config file with strict per-key validation. Unknown keys are ignored;
	// machine-specific key names get a logged warning to aid debugging. A file that is not to
	// be used (a link, a root that is no object, a file past the size limit) is Empty; one that
	// could not be read or parsed is null, which the caller tells apart for a file it has read
	// before, and 'unreadable' says which of the two it was.
	static ProjectConfig? Parse(string filePath, FileLogger logger, out bool unreadable)
	{
		unreadable = false;
		
		try {
			
			var info = new FileInfo(filePath);
			
			// Reject symlinks and other reparse points — a hostile repo can commit a symlink
			// named .madq_roslynmcp.json pointing outside the repo, which would contradict
			// the security goal of never reading arbitrary local paths.
			if(info.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
				
				logger.LogInfo("ProjectConfig", $"WARN: '{filePath}' is a symlink or reparse point — ignored");
				
				return Empty;
			}
			
			// A file past the limit throws FileTooLargeException, caught below on its own: logged and
			// taken as Empty, a file not to be used, not as a failed read to be tried again.
			using var doc = JsonDocument.Parse(FileReader.ReadAllText(filePath, maxFileSizeBytes), new JsonDocumentOptions {
				
				AllowTrailingCommas = true,
				CommentHandling     = JsonCommentHandling.Skip,
			});
			
			if(doc.RootElement.ValueKind != JsonValueKind.Object) {
				
				logger.LogInfo("ProjectConfig", $"WARN: '{filePath}' root is not a JSON object — ignored");
				
				return Empty;
			}
			
			var elicitSpecified    = false;
			var elicit             = false;
			var workspaceSpecified = false;
			var workspace          = WorkspaceMode.Auto;
			var vsVersion          = (string?) null;
			var solution           = (string?) null;
			var ignore             = (string[]) [];
			var ignorePaths        = (string[]) [];
			var codeActions        = CodeActionConfig.Empty;
			var configuration      = (string?) null;
			var properties         = System.Collections.Immutable.ImmutableArray<KeyValuePair<string, string>>.Empty;
			
			foreach(var property in doc.RootElement.EnumerateObject()) {
				
				switch(property.Name) {
					
					case "elicit":
						
						if(property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) {
							
							elicitSpecified = true;
							elicit          = property.Value.GetBoolean();
						}
						else
							logger.LogInfo("ProjectConfig", $"WARN: 'elicit' in '{filePath}' must be true or false — ignored");
						
						break;
					
					case "workspace":
						
						var value = property.Value.ValueKind == JsonValueKind.String
							? property.Value.GetString()
							: null;
						
						switch(value?.ToLowerInvariant()) {
							
							case "sdk":   workspaceSpecified = true; workspace = WorkspaceMode.Sdk;   break;
							case "vs":    workspaceSpecified = true; workspace = WorkspaceMode.Vs;    break;
							case "adhoc": workspaceSpecified = true; workspace = WorkspaceMode.Adhoc; break;
							
							default:
								logger.LogInfo("ProjectConfig", $"WARN: 'workspace' in '{filePath}' must be sdk, vs, or adhoc — ignored");
								break;
						}
						
						break;
					
					case "vsVersion":
						
						// A bare number (17) is the natural JSON spelling of a major version — accept
						// it alongside the string forms. Normalized here so no consumer ever sees raw
						// user input; the range is passed to vswhere verbatim.
						var vsVersionText = property.Value.ValueKind switch {
							
							JsonValueKind.String => property.Value.GetString(),
							JsonValueKind.Number => property.Value.GetRawText(),
							_                    => null,
						};
						
						if(VsVersionPin.TryNormalize(vsVersionText, out var vsVersionRange))
							vsVersion = vsVersionRange;
						else
							logger.LogInfo("ProjectConfig", $"WARN: 'vsVersion' in '{filePath}' must be a major (17), major.minor (17.14), or vswhere range ([17.0,18.0)) — ignored");
						
						break;
					
					case "solution":
						
						// A bare file name only: anything with a directory part (including "..") or a
						// rooted path is rejected, keeping the committed file unable to name a path
						// outside its own directory — the same guarantee the class remarks give.
						var solutionName = property.Value.ValueKind == JsonValueKind.String
							? property.Value.GetString()
							: null;
						
						var solutionPath = solutionName is { Length: > 0 }
							&& Path.GetFileName(solutionName) == solutionName
							&& (solutionName.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
								|| solutionName.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
							? Path.Combine(Path.GetDirectoryName(filePath)!, solutionName)
							: null;
						
						// A bare name still reaches outside the directory if the file itself is a
						// symlink — rejected for the same reason as a symlinked config file above.
						if(solutionPath is not null && File.Exists(solutionPath)
							&& !File.GetAttributes(solutionPath).HasFlag(FileAttributes.ReparsePoint))
							solution = solutionPath;
						else
							logger.LogInfo("ProjectConfig", $"WARN: 'solution' in '{filePath}' must be the file name of an existing, non-symlink .sln/.slnx beside it — ignored");
						
						break;
					
					case "ignore":
						
						// Directory names, and paths below this file's own directory (#543): a
						// committed file can widen or narrow what the server skips inside its tree,
						// never point it at a place outside it.
						if(property.Value.ValueKind == JsonValueKind.Array) {
							
							var entries = property.Value.EnumerateArray()
								.Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
								.ToArray()
							;
							
							// An entry with a separator, a leading '!' or a lone '*' is a path; the rest
							// are names, as they always were.
							var asPaths = entries.Where(IgnoreRules.LooksLikePathEntry).ToArray();
							var asNames = entries.Where(entry => !IgnoreRules.LooksLikePathEntry(entry)).Select(entry => entry?.Trim().TrimEnd('/', '\\')).ToArray();
							
							ignore      = ServerArgs.NormalizeIgnoreNames(asNames);
							ignorePaths = [..asPaths
								.Select(entry => IgnoreRules.TryNormalizePathEntry(entry, out var normalized) ? normalized : null)
								.OfType<string>()
								.Distinct(StringComparer.Ordinal)
								.Take(IgnoreRules.MaxConfiguredNames)];
							
							var dropped = entries.Length - ignore.Length - ignorePaths.Length;
							
							if(dropped > 0)
								logger.LogInfo("ProjectConfig", $"WARN: 'ignore' in '{filePath}' takes up to {IgnoreRules.MaxConfiguredNames} distinct directory names and as many paths ('a/b', 'a/*', '!a/b'; no '..', no rooted path, '*' only as a whole last part, no exception for .git, .vs, node_modules, bin or obj, at most {IgnoreRules.MaxPathParts} parts) — {dropped} entr{(dropped == 1 ? "y" : "ies")} dropped");
						}
						else
							logger.LogInfo("ProjectConfig", $"WARN: 'ignore' in '{filePath}' must be an array of directory names — ignored");
						
						break;
					
					case "configuration":
						
						var configurationText = property.Value.ValueKind == JsonValueKind.String
							? property.Value.GetString()
							: null;
						
						if(BuildSettings.InvalidConfiguration(configurationText) is { } badConfiguration)
							logger.LogInfo("ProjectConfig", $"WARN: 'configuration' in '{filePath}' is not used: {badConfiguration} — ignored");
						else
							configuration = configurationText;
						
						break;
					
					case "properties":
						
						// An object of names and values. A number or a boolean is taken as it is
						// written, which is how a version or a switch is naturally spelled in JSON.
						if(property.Value.ValueKind == JsonValueKind.Object) {
							
							var problems = new List<string>();
							
							properties = BuildSettings.Accept(
								property.Value.EnumerateObject().Select(entry => ((string?) entry.Name, entry.Value.ValueKind switch {
									
									JsonValueKind.String                      => entry.Value.GetString(),
									JsonValueKind.Number                      => entry.Value.GetRawText(),
									JsonValueKind.True or JsonValueKind.False => entry.Value.GetRawText(),
									_                                         => null,
								})),
								$"'properties' in '{filePath}'", problems);
							
							foreach(var problem in problems)
								logger.LogInfo("ProjectConfig", $"WARN: {problem} — ignored");
						}
						else
							logger.LogInfo("ProjectConfig", $"WARN: 'properties' in '{filePath}' must be an object of property names and values — ignored");
						
						break;
					
					case CodeActionConfig.SectionName:
						
						// Providers, by package id or path, and switches. A path from a committed file is
						// third-party code from a checkout: it loads only with a per-user trust opt-in,
						// which this file cannot grant itself (CodeActionConfig.Parse ignores it here).
						codeActions = CodeActionConfig.Parse(property.Value, filePath, committed: true, logger);
						
						break;
					
					case "version":
						// Schema version — tolerated but not interpreted in v1.
						break;
					
					case "logPath":
					case "msbuildPath":
					case "backupPath":
					case "preload":
						// Machine-specific or startup-only settings are deliberately not honored
						// from a committed repo file — see the class remarks.
						logger.LogInfo("ProjectConfig", $"WARN: '{property.Name}' is not supported in {FileName} — ignored");
						break;
					
					// Unknown keys: forward-tolerant, silently ignored.
				}
			}
			
			var config = new ProjectConfig(elicitSpecified, elicit, workspaceSpecified, workspace, vsVersion, solution, ignore, codeActions, filePath) { IgnorePaths = ignorePaths, Configuration = configuration, Properties = properties };
			
			logger.LogInfo("ProjectConfig",
				$"loaded '{filePath}': elicit={(elicitSpecified ? elicit.ToString() : "unset")}, " +
				$"workspace={(workspaceSpecified ? workspace.ToString() : "unset")}, " +
				$"vsVersion={vsVersion ?? "unset"}, " +
				$"solution={(solution is null ? "unset" : Path.GetFileName(solution))}, " +
				$"configuration={configuration ?? "unset"}, " +
				$"properties={(properties.IsEmpty ? "unset" : string.Join(",", properties.Select(set => $"{set.Key}={set.Value}")))}, " +
				$"ignore={(ignore.Length + ignorePaths.Length == 0 ? "unset" : string.Join(",", [..ignore, ..ignorePaths]))}, " +
				$"codeActions={(ReferenceEquals(codeActions, CodeActionConfig.Empty) ? "unset" : $"enabled={codeActions.Enabled?.ToString() ?? "unset"}, {codeActions.Providers.Length} provider(s), {codeActions.Deny.Length} denied")}");
			
			return config;
		}
		catch(FileTooLargeException ex) {
			
			logger.LogInfo("ProjectConfig", $"WARN: '{filePath}' is not used: {ex.Message}");
			
			return Empty;
		}
		catch(Exception ex) {
			
			unreadable = ex is IOException or UnauthorizedAccessException;
			
			
			
			logger.LogInfo("ProjectConfig", $"WARN: failed to read '{filePath}': {ex.Message} — ignored");
			
			return null;
		}
	}
}
