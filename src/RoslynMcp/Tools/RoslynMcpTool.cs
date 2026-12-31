using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     Base class for RoslynMcp tools. Provides common functionality for project path resolution,
///     workspace access, structured error handling, and file logging.
/// </summary>
internal abstract partial class RoslynMcpTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache)
{
	protected readonly WorkspaceResolver	workspace		= workspace;
	protected readonly FileLogger			logger			= logger;
	protected readonly PaginationCache		paginationCache	= paginationCache;
	
	// Tracks the in-flight scope so TryGetCompilation/TryGetProject can set workspace mode without
	// requiring callers to thread the scope through as a parameter.
	// AsyncLocal flows across await continuations, unlike [ThreadStatic] which is bound to a
	// single thread and would be null if TryGetCompilation ran after an await on a different thread.
	private static readonly AsyncLocal<ToolScope?> activeScope = new()
	;
	
	// The tools/call request in flight, set by UnhandledExceptionFilter before the tool runs. A
	// reference object: what the tool's scope stores in it is still visible to the filter after the
	// call, which an AsyncLocal value set inside the tool would not be (#371).
	private static readonly AsyncLocal<CallFrame?> callFrame = new()
	;
	
	sealed class CallFrame
	{
		// The tool method began (BeginTool ran): an exception the filter sees with no unfinished scope
		// came after the tool returned, not before it ran.
		internal bool Started;
		
		// A scope already wrote a failure entry for this call — e.g. build, clean and restore log
		// "cancelled" and rethrow the cancellation. The exception is the one the tool reported: no
		// second entry.
		internal bool FailureLogged;
		
		// A scope disposed by an exception, whose entry waits for the filter to name the exception.
		internal ToolScope? Unfinished;
		
		// When the filter was entered, for the wait before the tool method ran (#449): the time
		// the SDK took to bind the arguments, resolve the tool and get it a thread. A tool's own
		// clock starts in BeginTool and cannot see it.
		internal readonly long Arrived = Stopwatch.GetTimestamp();
		
		// What a call to a tool that only reads passed without the tool having a parameter for it
		// (#634): the tool runs, and its scope says so in the answer and the log.
		internal UnknownArguments? Unknown;
		
		// The scope put them into the answer. It can only where the answer is a ToolResult; for
		// any other the filter adds a block of its own, so that no answer leaves them out.
		internal bool UnknownSaid;
	}
	
	/// <summary>
	///     The <c>tools/call</c> filter that gets an exception escaping a tool into the log (#371). A tool's
	///     <see cref="ToolScope"/> is disposed while the exception unwinds and cannot see it, so it defers its
	///     entry to the call frame set here; this filter's catch writes it with the exception's type and
	///     message. An exception before the tool method runs — the SDK failing to bind an argument — has no
	///     scope at all, and used to leave no entry; the filter writes one. The exception is rethrown
	///     unchanged, so the client sees exactly what it saw before. Registered in <c>Program</c>.
	/// </summary>
	internal static McpRequestHandler<CallToolRequestParams, CallToolResult> UnhandledExceptionFilter(McpRequestHandler<CallToolRequestParams, CallToolResult> next)
		=> async (request, cancellationToken) => {
			
			var frame = new CallFrame();
			var clock = Stopwatch.StartNew();
			
			callFrame.Value = frame;
			
			// An argument the tool has no parameter for (#634). A tool that writes is not run with
			// one: the argument may have been the one that made the call safe (dryRun).
			if(UnknownArgumentsOf(request) is { } unknown) {
				
				if(!unknown.ReadOnly)
					
					return RefuseUnknownArguments(request, unknown, clock.ElapsedMilliseconds);
				
				frame.Unknown = unknown;
			}
			
			try {
				
				var result = await next(request, cancellationToken);
				
				// A tool that returned without a terminal call: its entry, as it was always written.
				frame.Unfinished?.WriteDeferred(null);
				
				if(frame is { Unknown: { } ignored, UnknownSaid: false })
					result.Content = [..result.Content, new TextContentBlock { Text = JsonSerializer.Serialize(new ErrorResult { Caution = ignored.Text }, RoslynMcpJson.Header) + "\n" }];
				
				return result;
			}
			catch(Exception ex) {
				
				if(frame.Unfinished is { } scope)
					scope.WriteDeferred(ex);
				
				// No scope waiting. A name that matched no tool is the SDK's to answer and names nothing to
				// log under, and a failure the tool logged itself needs no second entry; otherwise the
				// call failed around its tool, which wrote no entry for it.
				else if(request.MatchedPrimitive is not null && !frame.FailureLogged && request.Services?.GetService(typeof(FileLogger)) is FileLogger log) {
					
					var when = frame.Started ? "failed after the tool returned"
						: ex is OperationCanceledException && cancellationToken.IsCancellationRequested ? "cancelled before the tool ran"
						: "failed before the tool ran"
					;
					
					log.LogTool(request.Params?.Name ?? "unknown", clock.ElapsedMilliseconds, false, true, 0, null,
						$"{when}: {DescribeException(ex)}", null, null, DescribeArguments(request.Params));
				}
				
				throw;
			}
		};
	
	// "IOException: The process cannot access the file …" on one line, capped: an exception message can
	// span lines and quote whole files, and a log entry is one line. A wrapper (AggregateException,
	// TypeInitializationException, …) is followed by its root cause, which is the part worth reading.
	static string DescribeException(Exception ex)
	{
		static string Describe(Exception e)
			=> $"{e.GetType().Name}: {string.Join(' ', e.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))}";
		
		var root = ex.GetBaseException();
		
		// Capped apart, so a long wrapper message cannot push the root cause out of the entry.
		return ReferenceEquals(root, ex)
			? Cap(Describe(ex), 300)
			: $"{Cap(Describe(ex), 140)} ← {Cap(Describe(root), 160)}"
		;
	}
	
	// Cuts text to at most max characters plus an ellipsis, never between the two halves of a surrogate
	// pair: a lone surrogate would turn into a replacement character or an escape in the log entry.
	static string Cap(string text, int max)
	{
		if(text.Length <= max)
			
			return text;
		
		var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
		
		return text[..cut] + "…";
	}
	
	// The raw arguments of a call that failed before its tool ran, which no scope recorded.
	static string? DescribeArguments(CallToolRequestParams? request)
	{
		if(request?.Arguments is not { Count: > 0 } arguments)
			
			return null;
		
		return Cap(JsonSerializer.Serialize(arguments, RoslynMcpJson.Compact), 600);
	}
	
	// 0 = not shown, 1 = shown. Interlocked.CompareExchange ensures exactly one thread injects the note.
	internal static int sessionNoteShown
	;
	
	// Cached once per process — hooks don't change while the server is running.
	static bool? hooksInstalled
	;
	
	internal static bool HooksInstalled()
	{
		if(hooksInstalled.HasValue)
			
			return hooksInstalled.Value;
		
		// Check global Claude Code settings for any reference to roslynmcp.
		var claudeSettings = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			".claude.json"
		);
		
		if(File.Exists(claudeSettings)) {
			
			try {
				
				using var doc = System.Text.Json.JsonDocument.Parse(FileReader.ReadAllText(claudeSettings, FileReader.DocumentLimit));
				
				if(ContainsRoslynMcpValue(doc.RootElement))
					
					return (hooksInstalled = true).Value;
			}
			catch { }
		}
		
		// Walk up from CWD looking for a Copilot CLI hook file written by setup-project.
		var dir = Environment.CurrentDirectory
		;
		
		while(true) {
			
			if(File.Exists(Path.Combine(dir, ".github", "roslynmcp.json")))
				
				return (hooksInstalled = true).Value;
			
			var parent = Directory.GetParent(dir);
			
			if(parent is null || parent.FullName == dir)
				break;
			
			dir = parent.FullName;
		}
		
		return (hooksInstalled = false).Value;
	}
	
	// Recursively check whether any JSON string value in the element contains "roslynmcp".
	// Scanning values (not keys) avoids false positives from structural JSON content
	// while still detecting both mcpServers entries and hooks entries.
	static bool ContainsRoslynMcpValue(System.Text.Json.JsonElement element)
	{
		return element.ValueKind switch {
			
			System.Text.Json.JsonValueKind.String  => element.GetString()?.Contains("roslynmcp", StringComparison.OrdinalIgnoreCase) == true,
			System.Text.Json.JsonValueKind.Object  => element.EnumerateObject().Any(p => ContainsRoslynMcpValue(p.Value)),
			System.Text.Json.JsonValueKind.Array   => element.EnumerateArray().Any(ContainsRoslynMcpValue),
			_                                      => false
		};
	}
	
	// A wait before the tool method ran that is worth a note in its log entry.
	const int WaitWorthLoggingMs = 250;
	
	/// <summary>
	///     Starts a timed tool scope. Dispose the returned handle to log the outcome.
	///     Usage: <c>using var scope = BeginTool("roslyn_foo", subject);</c>
	///     Call <c>scope.Failed("reason")</c> on error paths, <c>scope.Outcome("detail")</c> on notable
	///     success, or <c>scope.Record("note")</c> for neutral mid-scope annotations.
	/// </summary>
	protected ToolScope BeginTool(string name, string? subject = null)
	{
		ServerHeartbeat.Touch();
		
		var scope  = new ToolScope(name, subject, logger, () => activeScope.Value = null, paginationCache);
		activeScope.Value = scope;
		
		CallLanding.Begin();
		
		if(callFrame.Value is { } frame) {
			
			frame.Started = true;
			
			// Said only when it is long enough to matter: an entry otherwise shows a call that
			// took 267 ms where the client waited seventy seconds for it (#445).
			var waited = (long) Stopwatch.GetElapsedTime(frame.Arrived).TotalMilliseconds;
			
			if(waited >= WaitWorthLoggingMs)
				scope.Record($"waited {waited} ms before the tool ran ({ThreadPoolProbe.Describe()})");
			
			if(frame.Unknown is { } unknown)
				scope.NoteUnknownArguments(unknown);
		}
		
		return scope;
	}
	
	/// <summary>Convenience overload that starts a timed tool scope and immediately records the tool's input arguments.
	/// Args are serialized to compact JSON and stored on the scope for log emission on dispose.</summary>
	protected ToolScope BeginTool<T>(string name, string? subject, T args)
	{
		var scope = BeginTool(name, subject);
		
		scope.SetArgs(args);
		
		return scope;
	}
	
	// Static cache for project path inference: maps relative/bare paths to resolved full paths.
	// Enabled by default; disable via ROSLYNMCP_DISABLE_PATH_CACHE=true env var.
	// Entries evicted above 500 to prevent unbounded growth in long-running server sessions.
	const int pathCacheMaxSize = 500
	;
	
	// Keyed by the input exactly as given: a relative path has no directory the shared comparer could ask
	// about its case, so another spelling is another key and simply misses (#392 review).
	static readonly Dictionary<string, string> pathCache = new(StringComparer.Ordinal);

	// Static — must guard the static pathCache across ALL tool instances. A per-instance lock
	// would let different tool types write the shared Dictionary concurrently and corrupt it.
#if NET9_0_OR_GREATER
	static readonly Lock              pathCacheLock   = new();
#else
	static readonly object            pathCacheLock   = new();
#endif
	
	// Computed on every access so the read is guaranteed to happen after ServerArgs.Initialize().
	static bool PathCacheEnabled => !ServerArgs.Current.DisablePathCache
	;
	
	/// <summary>
	///     Takes in what changed on disk before the call compiles (#647): a build, a diagnostics
	///     call or a compile check right after an edit made outside the server answered from the
	///     text before it. Never throws: a workspace that cannot be read is the next guard's to
	///     report, and a catch-up that failed leaves the call where it was without one.
	/// </summary>
	protected void CatchUpWithDisk(string projectPath)
	{
		try {
			workspace.CatchUpWithDisk(projectPath);
		}
		catch(Exception ex) {
			
			// In the log, since nothing else tells a call that compiled without it from one with.
			logger.LogInfo("Sync", $"No catch-up with the disk before a compile ({projectPath}): {ex.GetType().Name}: {ex.Message}");
		}
	}
	
	/// <summary>
	///     Load-health snapshot for the workspace serving <paramref name="projectPath"/>, or
	///     <see langword="null"/> if it cannot be determined. Never throws: health is diagnostic
	///     colour on a result the caller already has, so a failure here must not turn a successful
	///     tool call into an error.
	/// </summary>
	protected WorkspaceHealth? TryGetHealth(string projectPath)
	{
		try {
			return workspace.GetHealth(projectPath);
		}
		catch {
			return null;
		}
	}
	
	/// <summary>
	///     The configuration and properties the workspace serving <paramref name="projectPath"/> is
	///     evaluated under (#603), for a <c>dotnet</c> command that is to see the project as the load
	///     did. Never throws, as <see cref="TryGetHealth"/> does not: where the workspace cannot be
	///     had, the command runs as it did before there were settings, and the log says so, since a
	///     restore under the default configuration reports success like any other.
	/// </summary>
	protected BuildSettings BuildSettingsOf(string projectPath)
	{
		try {
			return workspace.GetBuildSettings(projectPath);
		}
		catch(Exception ex) {
			
			logger.LogInfo("BuildSettings", $"WARN: the settings of the workspace for '{projectPath}' could not be had ({ex.GetType().Name}: {ex.Message}) — the command runs without a configuration or properties");
			
			return BuildSettings.None;
		}
	}

	/// <summary>
	///     Tries to resolve a project path and get the compilation. Returns structured errors on failure.
	/// </summary>
	/// <param name="projectPath">Project path (directory, .csproj, or source file). REQUIRED.</param>
	/// <param name="compilation">The resolved compilation if successful.</param>
	/// <param name="error">Structured error response if resolution failed.</param>
	/// <returns>True if compilation was successfully resolved; false otherwise.</returns>
	protected bool TryGetCompilation(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Compilation? compilation,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		error		= null;
		compilation	= null;
		
		// An empty projectPath is rejected by resolution below — nothing to cache or rewrite.
		var cacheable = PathCacheEnabled && !string.IsNullOrWhiteSpace(projectPath) && !Path.IsPathRooted(projectPath)
		;
		
		if(cacheable)
			lock(pathCacheLock)
				if(pathCache.TryGetValue(projectPath, out var cached)) {
					
					logger.LogInfo("TryGetCompilation", $"Path cache hit: '{projectPath}' → '{cached}'");
					projectPath = cached;
				}
		
		try {
			
			var originalPath = projectPath;
			
			var view = ViewOf("TryGetCompilation", projectPath, readsCode: true);
			
			compilation = ResolveWithRetry("TryGetCompilation", () => workspace.GetCompilation(projectPath));
			
			activeScope.Value?.SetWorkspaceMode(workspace.IsAdhoc(projectPath) is false);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			NoteResolution(projectPath);
			
			// Re-checked on originalPath: after a cache hit it is already the absolute path — nothing new to cache.
			if(cacheable && !Path.IsPathRooted(originalPath)) {
				
				// Cache the absolute .csproj path, not the workspace root directory.
				// GetWorkspaceInfo().RootPath is the solution root (e.g. J:\Projects\RoslynMcp),
				// which when passed back on the next call would load an AdhocWorkspace with no
				// BCL references. Made absolute by the rule WorkspaceManager.ResolveProjectPath
				// itself resolves by (default workspace root first, then the CWD), or the cached
				// entry would name another path than the uncached call found (#298).
				var resolvedFull = workspace.RootedPath(originalPath)
				;
				
				lock(pathCacheLock) {
					
					if(pathCache.Count >= pathCacheMaxSize)
						pathCache.Clear();
					
					if(!pathCache.ContainsKey(originalPath)) {
						
						pathCache[originalPath] = resolvedFull;
						logger.LogInfo("TryGetCompilation", $"Cached path: '{originalPath}' → '{resolvedFull}'");
					}
				}
			}
			
			return true;
		}
		catch(ProjectNotFoundException ex) {
			
			error = ProjectNotFoundError(ex);
			
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(MultipleProjectsFoundException ex) {
			
			error = MultipleProjectsError(ex);
			
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(ProjectNotInWorkspaceException ex) {
			
			error = ProjectNotInWorkspaceError(ex);
			
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(InvalidProjectPathException ex) {
			
			error = InvalidPathError(ex);
			
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(AmbiguousFileException ex) {
			
			error = AmbiguousFileError(ex);
			
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(ArgumentException ex) {
			
			error = new PathErrorResult(ex.Message)
			{
				Error = "missing_project_path",
				Hint  = MissingProjectPathHint
			};
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(SolutionSetNeedsSolutionException ex) {
			
			error = SolutionSetError(ex);
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(WorkspaceUnavailableException ex) {
			
			error = new ErrorResult(ex.Message, ex.Remedy);
			logger.LogError("TryGetCompilation", ex.Message);
			
			return false;
		}
		catch(Exception ex) {
			
			error = UnexpectedError(ex);
			logger.LogError("TryGetCompilation", $"{ex.GetType().Name}: {ex.Message}");
			
			return false;
		}
	}
	/// <summary>
	///     Annotates the log entry when the path was resolved in a way the argument does not show: a
	///     relative path taken against the default workspace root and not the working directory
	///     (#298), a directory or a file standing for its project, a name found in a loaded
	///     workspace, or no project at all.
	/// </summary>
	void NoteResolution(string projectPath)
	{
		if(workspace.IsRootRelative(projectPath))
			activeScope.Value?.Record("root-relative");
		
		activeScope.Value?.Record(workspace.GetResolutionKind(projectPath) switch {
			
			ResolutionKind.Directory          => "dir→.csproj",
			ResolutionKind.Solution when !WorkspaceManager.IsSolutionPath(projectPath) => "dir→solution",
			ResolutionKind.FileWalkUp         => "file→.csproj",
			ResolutionKind.InferredFromCache  => $"inferred from '{Path.GetFileName(projectPath)}'",
			ResolutionKind.Adhoc              => "adhoc (no .csproj)",
			ResolutionKind.SolutionSet        => "solution set root",
			_                                 => null!
		});
	}
	
	/// <summary>
	///     Tries to resolve a project path and get the project instance. Returns structured errors on failure.
	///     Use this for tools that need Project-level metadata (ProjectInfoTool, etc.).
	/// </summary>
	protected bool TryGetProject(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Project? project,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		error = null;
		project = null;
		
		try {
			
			var view = ViewOf("TryGetProject", projectPath, readsCode: true);
			
			project = ResolveWithRetry("TryGetProject", () => workspace.GetProject(projectPath));
			
			activeScope.Value?.SetWorkspaceMode(workspace.IsAdhoc(projectPath) is false);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			NoteResolution(projectPath);
			
			return true;
		}
		catch(ProjectNotFoundException ex) {
			
			error = ProjectNotFoundError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(MultipleProjectsFoundException ex) {
			
			error = MultipleProjectsError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(ProjectNotInWorkspaceException ex) {
			
			error = ProjectNotInWorkspaceError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(InvalidProjectPathException ex) {
			
			error = InvalidPathError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(AmbiguousFileException ex) {
			
			error = AmbiguousFileError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(ArgumentException ex) {
			
			error = new PathErrorResult(ex.Message)
			{
				Error = "missing_project_path",
				Hint  = MissingProjectPathHint
			};
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(SolutionSetNeedsSolutionException ex) {
			
			error = SolutionSetError(ex);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(WorkspaceUnavailableException ex) {
			
			error = new ErrorResult(ex.Message, ex.Remedy);
			logger.LogError("TryGetProject", ex.Message);
			
			return false;
		}
		catch(Exception ex) {
			
			error = UnexpectedError(ex);
			logger.LogError("TryGetProject", $"{ex.GetType().Name}: {ex.Message}");
			
			return false;
		}
	}
	
	// Bounded auto-retry for transient mid-reload workspace faults. A prior edit can trigger an MSBuild
	// reload whose contended design-time build briefly fails resolution; a short backoff is usually enough
	// for the next attempt to land on the settled workspace. Deterministic path failures are excluded — a
	// retry cannot change their outcome — so the budget is never spent on a certain failure. Writes are
	// never routed through here: retrying a partially-applied write could double-apply or corrupt, so
	// TryApplyEdit deliberately does not use it.
	private const int WorkspaceResolveAttempts = 3;
	private const int MaxResolveRetryDelayMs   = 1_000;
	
	/// <summary>
	///     The change counter of the workspace a guard is about to read, and its count at this
	///     moment, taken before the guard fetches anything (#435). In that order a change that lands
	///     while the guard is at work, or just after it, is one the count does not have yet, so a
	///     result computed from the guard's view and kept for later pages is found out as stale.
	///     Read after the fetch, such a change would be counted in, and the result would pass for
	///     current.
	///     <para>
	///         <paramref name="readsCode"/> is for a guard that hands out a compilation, a project
	///         or a solution. Such a guard brings a pending reload in anyway, and here it is
	///         brought in before the count is read, so that the guard's own fetch does not move
	///         it. A guard that only resolves a root or a boundary reads no code and must not wait
	///         for a reload: its count is a first word, which a later guard that reads code
	///         replaces.
	///     </para>
	/// </summary>
	private (WorkspaceChangeCounter Changes, long At, bool ReadsCode) ViewOf(string op, string projectPath, bool readsCode)
	{
		// Every guard passes here with the path it resolves, the one the server picked included.
		activeScope.Value?.NoteProject(projectPath);
		
		var changes = ResolveWithRetry(op, () => workspace.GetChangeCounter(projectPath, readsCode));
		
		return (changes, changes.Value, readsCode);
	}
	
	/// <summary>
	///     Invokes a workspace resolution/read operation, transparently waiting out a transient mid-reload
	///     fault: on a retryable exception it backs off and retries up to <see cref="WorkspaceResolveAttempts"/>
	///     times, then rethrows the last fault so the caller's existing catch/mapping produces the structured
	///     error. Deterministic path-resolution failures rethrow immediately. Read-only — never wrap a write.
	/// </summary>
	private T ResolveWithRetry<T>(string op, Func<T> resolve)
	{
		for(var attempt = 0; ; attempt++) {
			
			try {
				
				return resolve();
			}
			catch(Exception ex) when(attempt < WorkspaceResolveAttempts - 1 && IsRetryableWorkspaceFault(ex)) {
				
				var delayMs = Backoff.DelayMs(attempt, Backoff.DefaultSeedMs, MaxResolveRetryDelayMs);
				
				logger.LogInfo(op, $"Transient workspace fault ({ex.GetType().Name}) — waiting {delayMs} ms, retry {attempt + 2}/{WorkspaceResolveAttempts}.");
				
				Thread.Sleep(delayMs);
			}
		}
	}
	
	// OutOfMemoryException and OperationCanceledException are never caught anywhere in this codebase:
	// swallowing OOM makes failure unpredictable and retrying past a cancellation delays it. Kept as its
	// own predicate so the retry classifier reads as one intent, not a grab-bag of unrelated exclusions.
	private static bool IsFatal(Exception ex)
		=> ex is OutOfMemoryException or OperationCanceledException;
	
	/// <summary>
	///     True when a fault is one a bounded retry can plausibly clear — not fatal (see <see cref="IsFatal"/>)
	///     and not a deterministic path-resolution failure. Path errors are configuration problems a retry
	///     cannot fix, so they are excluded to keep the budget for genuinely transient faults.
	/// </summary>
	private static bool IsRetryableWorkspaceFault(Exception ex)
		=> !IsFatal(ex)
			&& ex is not (ProjectNotFoundException
				or MultipleProjectsFoundException
				or ProjectNotInWorkspaceException
				or InvalidProjectPathException
				or AmbiguousFileException
				or WorkspaceLoadTimeoutException
				or WorkspaceUnavailableException
				or SolutionSetNeedsSolutionException
				or ArgumentException);
	

	/// <summary>
	///     Resolves the workspace root path and security boundary for a tool, guarding against transient
	///     mid-reload failures and deterministic path-resolution errors. Tools that call the resolver
	///     directly (rather than funnelling through <see cref="TryGetCompilation"/> / <see cref="TryGetProject"/>)
	///     would otherwise throw unhandled when a call lands while the workspace reloads, surfacing as an
	///     opaque MCP invocation error. On failure returns a structured <see cref="ToolResult"/>: deterministic
	///     path problems map to their usual errors; any other exception becomes a retryable
	///     <see cref="TransientWorkspaceError"/>. The exception type and message are always logged.
	/// </summary>
	protected bool TryResolveFileContext(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out string?           rootPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out SecurityBoundary? boundary,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult?       error)
	{
		rootPath = null;
		boundary = null;
		error    = null;
		
		try {
			
			// The root of a solution set (#501): files and a boundary, and no workspace to load.
			if(workspace.SolutionSetContext(projectPath) is { } set) {
				
				activeScope.Value?.NoteProject(projectPath);
				activeScope.Value?.Record("solution set root");
				activeScope.Value?.NoteUnwatched();
				
				(rootPath, boundary) = set;
				
				// The root is walked whole: no workspace's own root from an earlier lookup of the call (#626).
				if(CallLanding.Current is { } landing)
					landing.WorkspaceRoot = null;
				
				return true;
			}
			
			var view = ViewOf("TryResolveFileContext", projectPath, readsCode: false);
			
			var (rPath, isMSBuild, _) = ResolveWithRetry("TryResolveFileContext", () => workspace.GetWorkspaceInfo(projectPath));
			rootPath = rPath;
			boundary = ResolveWithRetry("TryResolveFileContext", () => workspace.GetSecurityBoundary(projectPath));
			
			activeScope.Value?.SetWorkspaceMode(isMSBuild);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			return true;
		}
		catch(Exception ex) {
			
			error = MapWorkspaceFault("TryResolveFileContext", ex);
			
			return false;
		}
	}
	
	/// <summary>
	///     Reads the current <see cref="Solution"/> for a tool, guarding the same transient mid-reload and
	///     path-resolution failures as <see cref="TryResolveFileContext"/>. Records the workspace mode
	///     (MSBuild vs. Adhoc) on the active scope, like every other resolution guard.
	/// </summary>
	protected bool TryResolveSolution(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out Solution?   solution,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		solution = null;
		error    = null;
		
		try {
			
			var view = ViewOf("TryResolveSolution", projectPath, readsCode: true);
			
			solution = ResolveWithRetry("TryResolveSolution", () => workspace.GetSolution(projectPath));
			
			// Recorded here, not left to the scope's MSBuild default: a tool that only reads the solution
			// (search, list) would otherwise log an AdhocWorkspace call with an MSBuild label (#303).
			// The instance is already loaded by GetSolution, so the lookup is a cache hit.
			activeScope.Value?.SetWorkspaceMode(workspace.IsAdhoc(projectPath) is false);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			return true;
		}
		catch(Exception ex) {
			
			error = MapWorkspaceFault("TryResolveSolution", ex);
			
			return false;
		}
	}
	
	/// <summary>
	///     The compilations <paramref name="projectPath"/> stands for, each with its project: every
	///     project of a solution, every target framework of a .csproj — a multi-targeted project is
	///     one Roslyn project per framework, all with the same file. Falls back to the one compilation
	///     the path resolves to for a workspace without project files (an AdhocWorkspace), a path that
	///     names no project of the workspace (whose resolution error is the answer), projects none of
	///     which has a compilation, and a solution given with a file — which reaches here only when no
	///     project contains that file, and is answered as such by the fallback.
	/// </summary>
	protected Task<((Compilation Compilation, Project? Project)[] Targets, ToolResult? Error)> GetTargetsAsync(string projectPath, bool forFile, CancellationToken cancellationToken)
		=> GetTargetsAsync(projectPath, forFile, static _ => true, cancellationToken)
	;
	
	/// <summary>
	///     <see cref="GetTargetsAsync(string, bool, CancellationToken)"/>, keeping only the projects
	///     <paramref name="include"/> accepts — decided before anything is compiled, so a project left out
	///     costs nothing. When the path stands for projects but none of them is accepted, there are no
	///     targets and no error: nothing was asked for.
	/// </summary>
	protected async Task<((Compilation Compilation, Project? Project)[] Targets, ToolResult? Error)> GetTargetsAsync(string projectPath, bool forFile, Func<Project, bool> include, CancellationToken cancellationToken)
	{
		// A workspace that cannot be read has that for its answer, whatever the path. The fallback below
		// resolves the same path: for a solution it would only say that a solution path needs a project
		// (solution_needs_project), and for a project it would run the failed load or reload again — after
		// a load timeout (#379), another whole timeout.
		if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
			
			return ([], solutionError);
		
		var (path, kind) = workspace.Resolve(projectPath);
		
		// Another name of a project — a link to its directory (#384) — is not the path the workspace
		// holds it under. The project it resolves to carries that path.
		var projectFile = kind != ResolutionKind.Solution && TryGetProject(projectPath, out var resolved, out _) && resolved.FilePath is { } own
			? own
			: path
		;
		
		Project[] named = kind == ResolutionKind.Solution && forFile
			? []
			: [..solution.Projects.Where(candidate => candidate.FilePath is not null
				&& (kind == ResolutionKind.Solution || SecurityBoundary.PathComparer.Equals(Path.GetFullPath(candidate.FilePath), Path.GetFullPath(projectFile))))];
		
		Project[] included = [..named.Where(include)];
		
		if(named.Length > 0 && included.Length == 0)
			
			return ([], null);
		
		var compiled = new List<(Compilation, Project?)>(included.Length);
		
		foreach(var project in included)
			if(await project.GetCompilationAsync(cancellationToken) is { } compilation)
				compiled.Add((compilation, project));
		
		// None at all would be "0 errors" for code nobody checked.
		if(compiled.Count > 0)
			
			return ([..compiled], null);
		
		if(!TryGetCompilation(projectPath, out var single, out var error))
			
			return ([], error);
		
		var only = TryGetProject(projectPath, out var found, out _) ? found : null;
		
		if(only is not null && !include(only))
			
			return ([], null);
		
		return ([(single, only)], null);
	}
	
	/// <summary>
	///     Resolves only the workspace root path for a tool, guarding the same transient mid-reload and
	///     path-resolution failures as <see cref="TryResolveFileContext"/>. Use in tools that call
	///     <c>workspace.GetRootPath</c> directly and do not also need the security boundary. Records the
	///     workspace mode (MSBuild vs. Adhoc) on the active scope, like every other resolution guard.
	/// </summary>
	protected bool TryResolveRoot(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out string?     rootPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		rootPath = null;
		error    = null;
		
		try {
			
			// GetWorkspaceInfo rather than GetRootPath: the same lookup also says whether the workspace is
			// MSBuild or Adhoc, which the scope must record — list_files resolves only its root, and
			// without this logged an AdhocWorkspace call with an MSBuild label (#303).
			if(workspace.SolutionSetContext(projectPath) is { } set) {
				
				activeScope.Value?.NoteProject(projectPath);
				activeScope.Value?.Record("solution set root");
				activeScope.Value?.NoteUnwatched();
				
				rootPath = set.Root;
				
				// The root is walked whole: no workspace's own root from an earlier lookup of the call (#626).
				if(CallLanding.Current is { } landing)
					landing.WorkspaceRoot = null;
				
				return true;
			}
			
			var view = ViewOf("TryResolveRoot", projectPath, readsCode: false);
			
			var (rPath, isMSBuild, _) = ResolveWithRetry("TryResolveRoot", () => workspace.GetWorkspaceInfo(projectPath));
			rootPath = rPath;
			
			activeScope.Value?.SetWorkspaceMode(isMSBuild);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			return true;
		}
		catch(Exception ex) {
			
			error = MapWorkspaceFault("TryResolveRoot", ex);
			
			return false;
		}
	}
	
	/// <summary>
	///     Resolves the workspace root path, the workspace mode (MSBuild vs. Adhoc), and the resolved
	///     project (.csproj) path together, guarding the same transient mid-reload and path-resolution
	///     failures as <see cref="TryResolveFileContext"/>. Use in tools that need any combination of the
	///     three values from <c>workspace.GetWorkspaceInfo</c>; pass <c>out _</c> for the parts not needed.
	/// </summary>
	protected bool TryResolveWorkspaceInfo(
		string projectPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out string?     rootPath,
		out bool isMSBuild,
		out string? csprojPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		rootPath   = null;
		isMSBuild  = false;
		csprojPath = null;
		error      = null;
		
		try {
			
			var view = ViewOf("TryResolveWorkspaceInfo", projectPath, readsCode: false);
			
			var (rPath, msb, csproj) = ResolveWithRetry("TryResolveWorkspaceInfo", () => workspace.GetWorkspaceInfo(projectPath));
			rootPath   = rPath;
			isMSBuild  = msb;
			csprojPath = csproj;
			
			activeScope.Value?.SetWorkspaceMode(msb);
			activeScope.Value?.NoteWorkspace(view.Changes, view.At, view.ReadsCode);
			
			return true;
		}
		catch(Exception ex) {
			
			error = MapWorkspaceFault("TryResolveWorkspaceInfo", ex);
			
			return false;
		}
	}
	
	/// <summary>
	///     Decomposes a workspace-resolution guard error (from <see cref="TryResolveRoot"/> and friends) into a
	///     stable programmatic <c>Kind</c> and a single user-facing <c>Message</c> (retry hint folded in), so
	///     tools whose concrete result type cannot carry a <see cref="ToolResult"/> directly can still populate
	///     their own message/error fields consistently.
	///     <para>
	///         <see cref="PathErrorResult"/> already separates the two: its <see cref="ToolResult.Error"/> is a
	///         stable code (<c>project_not_found</c>, <c>missing_project_path</c>, …) and the human text lives in
	///         <see cref="PathErrorResult.Message"/>. <see cref="TransientWorkspaceError"/> instead carries its
	///         human text in <see cref="ToolResult.Error"/>, so it maps to the stable kind
	///         <c>transient_workspace_error</c> — keeping the <c>Error</c> field a kind, not a full message.
	///     </para>
	/// </summary>
	protected static (string Message, string Kind) DescribeResolveFailure(ToolResult error)
	{
		var (text, kind) = error switch {
			
			PathErrorResult path    => (path.Message, error.Error ?? "path_error"),
			TransientWorkspaceError => (error.Error,  "transient_workspace_error"),
			_                       => (error.Error,  error.Error)
		};
		
		text ??= "Workspace was unavailable — likely reloading. Retry shortly.";
		kind ??= "workspace_unavailable";
		
		var message = error.Hint is { Length: > 0 } hint
			? $"{text} {hint}"
			: text
		;
		
		return (message, kind);
	}
	
	/// <summary>
	///     Why an apply tool refuses to commit a token through the workspace its caller named:
	///     <see cref="Detail"/> for the log, <see cref="Message"/> and <see cref="Kind"/> for the result.
	/// </summary>
	protected readonly record struct ApplyWorkspaceRefusal(string Detail, string Message, string Kind);
	
	/// <summary>
	///     Checks that <paramref name="projectPath"/>, as given to an apply tool, names the workspace a preview
	///     token is bound to — <c>null</c> when it does, the refusal otherwise. Shared by every apply tool
	///     (#384), so the three cannot disagree on what names the same workspace.
	///     <para>
	///         A solution names no one project: a preview bound its token to a .csproj (given a solution with
	///         a file, the project that contains the file, #376), so the solution matches when that project is
	///         one of its own. Asking the solution for "its" .csproj has no answer. Any other path is compared
	///         binding to binding. An adhoc workspace has no project files to be a member of; its binding is its
	///         root, so a solution without project files falls through to that comparison.
	///     </para>
	///     <para>
	///         An omitted <paramref name="projectPath"/> is the caller's decision, not this check's:
	///         <c>roslyn_apply_code_fix</c> skips the call and lets the token name its own workspace, while the
	///         tools whose <c>projectPath</c> is still required pass it through and get its resolution error.
	///     </para>
	/// </summary>
	/// <param name="binding">The workspace the token was minted in.</param>
	/// <param name="projectPath">The path the apply tool was given.</param>
	/// <param name="previewTool">The tool that mints this workflow's tokens, named in the hint.</param>
	protected ApplyWorkspaceRefusal? CheckApplyWorkspace(WorkspaceBinding binding, string projectPath, string previewTool)
	{
		string? solutionPath;
		
		try {
			solutionPath = ResolvedSolutionPath(projectPath);
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			// The guarded resolution below reports a bad path through its structured mapping.
			solutionPath = null;
		}
		
		if(solutionPath is not null) {
			
			if(!TryResolveSolution(projectPath, out var solution, out var solutionError)) {
				
				var (message, kind) = DescribeResolveFailure(solutionError);
				
				return new("workspace unavailable", message, kind);
			}
			
			if(solution.Projects.Any(project => project.FilePath is not null)) {
				
				var bound = binding.CanonicalPath;
				
				// By text first; then as a project, for a solution that lists it under another name — through
				// a directory link, say — than the workspace the preview loaded. A link to its file in another
				// directory, or beside it under another name, is not it: MSBuild evaluates that one from there,
				// or names it after the link (FileIdentity.ProjectIdentity).
				return solution.Projects.Any(project => project.FilePath is { } file && SecurityBoundary.PathComparer.Equals(Path.GetFullPath(file), bound))
					|| FileIdentity.OfProject(bound) is { } boundIdentity
						&& solution.Projects.Any(project => project.FilePath is { } file
							&& SecurityBoundary.PathComparer.Equals(FileIdentity.EntryName(Path.GetFullPath(file)), boundIdentity.Name)
							&& FileIdentity.OfProject(file) is { } identity
							&& identity.Matches(boundIdentity))
					? null
					: new ApplyWorkspaceRefusal("workspace mismatch",
						$"Apply aborted — this token belongs to '{bound}', which is not a project of '{solutionPath}'. Re-run {previewTool} for the intended workspace.",
						"workspace mismatch")
				;
			}
		}
		
		if(!TryResolveWorkspaceInfo(projectPath, out var requestedRoot, out var requestedIsMSBuild, out var requestedCsproj, out var wsInfoError)) {
			
			var (message, kind) = DescribeResolveFailure(wsInfoError);
			
			return new("workspace unavailable", message, kind);
		}
		
		// A binding names the workspace by its own root, never by the root of a set above it that
		// its paths are reported from (#626): every solution of the set would be one workspace.
		var requested = WorkspaceBinding.Create(WalkRootOf(requestedRoot), requestedIsMSBuild, requestedCsproj);
		
		return binding.Matches(requested)
			? null
			: new ApplyWorkspaceRefusal("workspace mismatch",
				$"Apply aborted — this token belongs to '{binding.CanonicalPath}', but projectPath resolved to '{requested.CanonicalPath}'. Re-run {previewTool} for the intended workspace.",
				"workspace mismatch")
		;
	}
	
	/// <summary>
	///     Applies a changed <see cref="Solution"/> to the workspace, guarding the same transient
	///     mid-reload and path-resolution failures as <see cref="TryResolveFileContext"/>. On success the
	///     workspace has accepted (or scheduled a reload for) the change; on failure <paramref name="error"/>
	///     carries a structured, retryable result.
	/// </summary>
	protected bool TryApplyEdit(
		string projectPath,
		Solution newSolution,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		error = null;
		
		try {
			
			if(!workspace.ApplyChanges(projectPath, newSolution)) {
				
				logger.LogError("TryApplyEdit", "ApplyChanges returned false — workspace rejected the solution change.");
				
				error = new TransientWorkspaceError("ApplyChanges returned false")
				{
					Error = "Workspace rejected the solution change — likely reloading after a prior edit.",
					Hint  = "Transient: retry the call in a moment. If it persists, the workspace may need roslyn_reload."
				};
				
				return false;
			}
			
			return true;
		}
		catch(Exception ex) {
			
			error = MapWorkspaceFault("TryApplyEdit", ex);
			
			return false;
		}
	}
	
	/// <summary>
	///     Maps an exception thrown by a <see cref="WorkspaceResolver"/> call during an editing operation
	///     into a structured <see cref="ToolResult"/>, logging the exception type and message. Deterministic
	///     path-resolution failures map to their specific errors (mirroring <see cref="TryGetProject"/>);
	///     any other exception is treated as a transient fault — typically a workspace mid-reload — and
	///     returned as a retryable <see cref="TransientWorkspaceError"/>.
	/// </summary>
	private ToolResult MapWorkspaceFault(string op, Exception ex)
	{
		switch(ex) {
			
			case ProjectNotFoundException e:
				logger.LogError(op, e.Message);
				
				return ProjectNotFoundError(e);
			
			case MultipleProjectsFoundException e:
				logger.LogError(op, e.Message);
				
				return MultipleProjectsError(e);
			
			case ProjectNotInWorkspaceException e:
				logger.LogError(op, e.Message);
				
				return ProjectNotInWorkspaceError(e);
			
			case InvalidProjectPathException e:
				logger.LogError(op, e.Message);
				
				return InvalidPathError(e);
			
			case AmbiguousFileException e:
				logger.LogError(op, e.Message);
				
				return AmbiguousFileError(e);
			
			// Not logged as an error: a tool that reads a file tries for its solution and reads
			// the disk without one, and a call this is the answer of says so in its own entry.
			case SolutionSetNeedsSolutionException e:
				
				return SolutionSetError(e);
			
			// What no retry mends is not answered as transient (#645).
			case WorkspaceUnavailableException e:
				logger.LogError(op, e.Message);
				
				return new ErrorResult(e.Message, e.Remedy);
			
			case ArgumentException e:
				logger.LogError(op, e.Message);
				
				return new PathErrorResult(e.Message)
				{
					Error = "missing_project_path",
					Hint  = MissingProjectPathHint
				};
			
			default:
				// Any other exception is almost always the workspace resolving a project mid-reload: a prior
				// edit triggered an MSBuild reload and this call landed before it settled. Surface it as a
				// clearly retryable error instead of letting it propagate unhandled — an unhandled throw here
				// is what the MCP transport reports as an opaque "An error occurred invoking …".
				logger.LogError(op, $"{ex.GetType().Name}: {ex.Message}");
				
				return new TransientWorkspaceError($"{ex.GetType().Name}: {ex.Message}")
				{
					Error = $"Workspace temporarily unavailable ({ex.GetType().Name}) — likely reloading after a prior edit.",
					Hint  = "Transient: retry the call in a moment. If it persists, the workspace may need roslyn_reload."
				};
		}
	}
	

	private static PathErrorResult ProjectNotFoundError(ProjectNotFoundException ex)
		=> new(ex.Message, SearchPath: ex.SearchPath)
		{
			Error = "project_not_found",
			Hint  = "Provide a valid projectPath pointing to a directory containing a .csproj file, or the .csproj file itself."
		};
	
	private static PathErrorResult MultipleProjectsError(MultipleProjectsFoundException ex)
	{
		string[] foundProjects = [.. ex.ProjectFiles.Select(Path.GetFileName).Where(f => f is not null)!];
		
		return new PathErrorResult(ex.Message, Directory: ex.Directory, FoundProjects: foundProjects)
		{
			Error = "multiple_projects_found",
			Hint  = "Specify the exact .csproj file path instead of the directory."
		};
	}
	
	// found_projects carries full paths, not bare file names: the agent is to pass one of them back
	// as it is, and two projects may share a file name.
	// A solution that a file-anchored call kept because no project has its file: that missing file is
	// the answer, not the solution (see ToolScope.FileInNoProject).
	private static ToolResult ProjectNotInWorkspaceError(ProjectNotInWorkspaceException ex)
		=> ex.IsSolution && activeScope.Value?.FileOutside is { } outside ? outside
			: ex.IsSolution && activeScope.Value?.FileInNoProject is { } file
			? new ErrorResult(
				$"File '{file}' not found in any project of the solution.",
				// With the root (#617), which for a solution is its directory: "the workspace root"
				// alone left an agent to guess whether that was the project's folder.
				// A call that landed from the root of several solutions gave its path from that root.
				((CallLanding.Current?.ReportRoot ?? (Path.IsPathRooted(ex.RequestedPath) ? Path.GetDirectoryName(ex.RequestedPath) : null)) is { Length: > 0 } root && TakenFrom(file, root) is { } from
					? from + " " : "Check the path: relative to the workspace root, or a unique trailing part of it. ")
				+ "A file created since the workspace loaded becomes a document once the watcher has seen it.")
			: ProjectChoiceError(ex)
	;
	
	// How many project files the answer for a project the workspace does not hold names.
	const int MaxProjectsNamed = 8;

	private static PathErrorResult ProjectChoiceError(ProjectNotInWorkspaceException ex)
	{
		// A solution's projects are what to choose from, so all of them. For a path that is none
		// of them the list is a help against a typo (#693: 36 projects in each of seven calls):
		// the ones whose path has most in common with the one given, and the count of the rest.
		static int Shared(string a, string b)
		{
			var at = 0;
			
			while(at < a.Length && at < b.Length && char.ToUpperInvariant(a[at]) == char.ToUpperInvariant(b[at]))
				at++;
			
			return at;
		}
		
		string[] named = ex.IsSolution || ex.ProjectFiles.Length <= MaxProjectsNamed
			? ex.ProjectFiles
			: [..ex.ProjectFiles
				// The same file name in another directory first: a wrong folder early in the
				// path shares no more of it with the right project than with any other.
				.OrderByDescending(file => string.Equals(Path.GetFileName(file), Path.GetFileName(ex.RequestedPath), StringComparison.OrdinalIgnoreCase))
				.ThenByDescending(file => Shared(file, ex.RequestedPath))
				.Take(MaxProjectsNamed)];
		
		return new(ex.Message, ProvidedPath: ex.RequestedPath, FoundProjects: named)
		{
			Error = ex.IsSolution ? "solution_needs_project" : "project_not_in_workspace",
			Hint  = ex.IsSolution
				? "Pass the .csproj of the project to work on, from found_projects — or omit projectPath where the tool allows it, to use the project that contains filePath."
				: "Pass a .csproj from found_projects. Check the path for a typo, and that the project is part of the solution."
					+ (named.Length < ex.ProjectFiles.Length ? $" found_projects has the {named.Length} of {ex.ProjectFiles.Length} whose path is nearest to the one given." : "")
		};
	}
	
	private static PathErrorResult AmbiguousFileError(AmbiguousFileException ex)
		=> new(ex.Message, FileName: ex.FileName, FoundIn: ex.CsprojPaths)
		{
			Error = "ambiguous_file",
			Hint  = "This file exists in multiple loaded projects. Specify which .csproj to use as projectPath."
		};
	
	// How many of the files a path ends are named in the answer that says it is ambiguous.
	const int MaxAmbiguousFiles = 5;
	
	/// <summary>
	///     The answer for a file path that ends the paths of several files under the workspace
	///     root (#511), with the files: the counterpart of <see cref="AmbiguousSourceFileError"/>
	///     for a lookup on disk. At most <see cref="MaxAmbiguousFiles"/> are named.
	/// </summary>
	protected static PathErrorResult AmbiguousFileError(string filePath, string[] candidates)
		=> new($"'{filePath}' matches {(candidates.Length == MaxAmbiguousFiles ? "at least " : "")}{candidates.Length} files under the workspace root.", FileName: filePath, FoundIn: candidates)
		{
			Error = "ambiguous_file",
			Hint  = "Pass filePath relative to the workspace root, or enough of its directories to name one file (e.g. 'src/App/App.csproj')."
		};
	
	/// <summary>The error code of <see cref="OutsideWorkspaceError"/>, which a caller tells a refusal by.</summary>
	protected const string OutsideWorkspace = "path_outside_workspace";
	
	/// <summary>The error code of <see cref="NamedElsewhereError"/>: the path names no file.</summary>
	protected const string NamedElsewhere = "file_not_found";
	
	/// <summary>
	///     The answer for a file path the security boundary refuses (#575): one outside the workspace
	///     root, or one through a link inside it that leads out. "File not found" was the answer, which
	///     is not true where the file exists, and gave an agent nothing to try next.
	///     <para>
	///         Where the path lies under no trusted root and a solution or project file is above it,
	///         the hint names that file as the <c>projectPath</c> that reaches it (#605): the call
	///         then works, and an agent told only "outside" did not think of it.
	///     </para>
	/// </summary>
	protected static PathErrorResult OutsideWorkspaceError(string filePath, string fullPath, SecurityBoundary boundary)
		=> new($"'{filePath}' is outside the workspace.", ProvidedPath: filePath)
		{
			Error = OutsideWorkspace,
			Hint  = boundary.IsUnderARoot(fullPath) ? LinkLeadsOut
				: WorkspaceAbove(fullPath) is { } reachedBy
				? $"It is reached through another workspace: pass projectPath: '{reachedBy}', and filePath as an absolute path or relative to that file's directory."
				: LooseDirectoryOf(fullPath) is { } directory
				? $"No solution or project file was found above it. Its directory can be opened as loose source files: pass projectPath: '{directory}', and filePath as an absolute path or relative to that directory. Every C# file below the directory is then loaded, without a project's references."
				: NothingToOpen
		};

	// For a path under no root with nothing to name: the advice about the workspace root and links
	// is for a path under one, and here named nothing to try.
	const string NothingToOpen = "No solution or project file was found above it, and its directory is not one to open as a workspace (a temporary directory, a drive's root, a home directory, or one that is not there). For a file that is there: move it into a directory of its own and pass that directory as projectPath.";

	const string LinkLeadsOut = "Name the file by its path from the workspace root. A link inside the workspace that leads out of it is not followed.";

	// The directory of a refused path that no solution or project is above, where a workspace may be
	// opened on it (#676): named as the projectPath that reaches the file, since "by its path from
	// the workspace root" names nothing to try for a file that is not under that root. Null for a
	// directory that is not there or that no workspace is opened on (a drive root, a home directory),
	// and for a temporary directory itself (the system's, or one named tmp or temp): a file directly
	// in one would have every other program's scratch files loaded with it.
	static string? LooseDirectoryOf(string fullPath)
	{
		try {
			
			if(Path.GetDirectoryName(fullPath) is not { Length: > 0 } directory || !Directory.Exists(directory) || !SecurityBoundary.MayBeTrusted(directory))
				
				return null;
			
			var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
			var own  = Path.TrimEndingDirectorySeparator(directory);
			var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
			
			// The system's by either spelling: on macOS it is reached through a link, and a path
			// is given by its real form as often as not.
			return name.Equals("tmp", StringComparison.OrdinalIgnoreCase) || name.Equals("temp", StringComparison.OrdinalIgnoreCase)
				|| SecurityBoundary.PathComparer.Equals(own, temp)
				|| SecurityBoundary.ResolveLinks(own) is { } real && SecurityBoundary.ResolveLinks(temp) is { } realTemp && SecurityBoundary.PathComparer.Equals(Path.TrimEndingDirectorySeparator(real), Path.TrimEndingDirectorySeparator(realTemp))
				? null
				: directory;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) {
			return null;
		}
	}

	// How far above a refused path a solution or project is looked for.
	const int MaxWorkspaceAncestors = 8;

	// The solution or project file in the nearest directory above the path that has one: what a
	// call would name as projectPath to reach it. In a directory with both, the solution, and of
	// several the first by name. The nearest and not the widest: a solution far above an unrelated
	// project is a load of everything for one file. Null where there is none within a few levels,
	// or where the way up meets a directory no workspace is opened on.
	static string? WorkspaceAbove(string fullPath)
	{
		try {
			
			var directory = Path.GetDirectoryName(fullPath);
			
			for(var depth = 0; !string.IsNullOrEmpty(directory) && depth < MaxWorkspaceAncestors; directory = Path.GetDirectoryName(directory), depth++) {
				
				if(!Directory.Exists(directory))
					continue;
				
				if(!SecurityBoundary.MayBeTrusted(directory))
					break;
				
				string? solution = null, project = null;
				
				foreach(var file in Directory.EnumerateFiles(directory, "*.*")) {
					
					var extension = Path.GetExtension(file.AsSpan());
					
					if(extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) {
						
						if(solution is null || string.CompareOrdinal(file, solution) < 0)
							solution = file;
					}
					else if(extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) && (project is null || string.CompareOrdinal(file, project) < 0))
						project = file;
				}
				
				if((solution ?? project) is { } found)
					
					return found;
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) {
			// No answer from here: the refusal goes without a projectPath.
		}
		
		return null;
	}
	
	/// <summary>
	///     The answer for an edit whose path names no file, where one file has the path's name
	///     (#575). A read is answered with that file; an edit is not, since it would write a file
	///     the path does not name (<c>nosuchdir/appsettings.json</c> for the one <c>appsettings.json</c>).
	/// </summary>
	static PathErrorResult NamedElsewhereError(string filePath, string found, string rootPath)
		=> new($"File not found: {filePath}", ProvidedPath: filePath, FileName: Path.GetFileName(found), FoundIn: [found])
		{
			Error = NamedElsewhere,
			Hint  = $"The only file named '{Path.GetFileName(found)}' is '{found}'. An edit takes a file by its path, or by its name alone; give that path if it is the file meant."
				+ (TakenFrom(filePath, rootPath) is { } from ? " " + from : "")
		};
	
	/// <summary>
	///     The answer for a path that names no file, with the directory it was looked for in (#617).
	///     An agent that took paths to be relative to the project's folder, or carried one over from a
	///     call with another root, was told "not found" and nothing of the rule; where the hint named
	///     the one file of that name, it fixed that call and taught nothing for the next.
	/// </summary>
	protected static ErrorResult FileNotFoundError(string filePath, string rootPath)
		=> new($"File not found: {filePath}") { Hint = TakenFrom(filePath, rootPath) };
	
	/// <summary>Where a relative path was looked for, as a hint says it; null for a rooted path, which was looked for where it says.</summary>
	protected static string? TakenFrom(string? filePath, string rootPath)
		=> filePath is null || Path.IsPathRooted(filePath) ? null : $"A relative filePath is taken from the workspace root, '{rootPath}', or is the end of one file's path below it.";
	
	/// <summary>
	///     The answer of a tool that reads a C# file from the compilation, for a path no document has;
	///     with the root a relative path was looked for in, as <see cref="FileNotFoundError"/> says it
	///     (#617). The root is the caller's own, the one its lookup of the file used. A rooted path
	///     the boundary refuses is no document because it is outside, and is answered as that (#676):
	///     a solution with one project has a compilation to ask, which then held no such file.
	/// </summary>
	protected static ToolResult NotInCompilationError(string? filePath, string rootPath)
		=> activeScope.Value?.FileOutside is { } outside ? outside
			: new ErrorResult($"File '{filePath}' not found in the compilation.") { Hint = TakenFrom(filePath, rootPath) };
	
	/// <summary>
	///     What a file path is resolved for (#575). A read takes a file that only shares the path's
	///     name, since a wrong file shows in what it answers; an edit does not, since it would write
	///     a file nobody named and say nothing.
	/// </summary>
	protected enum PathUse { Read, Edit }
	
	/// <summary>
	///     The <c>ambiguous_file</c> error for a <paramref name="filePath"/> that names several files of one
	///     compilation (see <see cref="FindSyntaxTree"/>). <c>found_in</c> lists the files, not projects: a
	///     different projectPath would not help, a longer filePath does.
	/// </summary>
	protected static PathErrorResult AmbiguousSourceFileError(string filePath, string[] candidates)
		=> new($"'{filePath}' matches {candidates.Length} files in the project.", FileName: filePath, FoundIn: candidates)
		{
			Error = "ambiguous_file",
			Hint  = "Pass filePath relative to the workspace root, or enough of its directories to name one file (e.g. 'Tools/Program.cs')."
		};
	
	/// <summary>
	///     The <c>root_needs_solution</c> error (#501): the call needs code, and the session's root
	///     holds several solutions of which the call names none. The shape of
	///     <c>solution_needs_project</c>, one level up; the solutions are relative to the root, which
	///     is how a projectPath is taken.
	/// </summary>
	private static PathErrorResult SolutionSetError(SolutionSetNeedsSolutionException ex)
		=> new(ex.Message, ProvidedPath: ex.Root, FoundSolutions: [..ex.Solutions.Select(solution => Path.GetRelativePath(ex.Root, solution))])
		{
			Error = "root_needs_solution",
			Hint  = "Pass one of found_solutions as projectPath. A call that names a file needs none: it lands in the solution above the file. " +
				"roslyn_list_files, roslyn_search_files and roslyn_read_file work on the whole root without one."
		};
	
	private static PathErrorResult InvalidPathError(InvalidProjectPathException ex)
		=> new(ex.Message, ProvidedPath: ex.Path)
		{
			Error = "invalid_project_path",
			Hint  = "Ensure the path exists and contains a valid .csproj file."
		};
	
	private static UnexpectedErrorResult UnexpectedError(Exception ex)
		=> new(ex.Message, ex.GetType().Name)
		{
			Error = "unexpected_error"
		};
	
	/// <summary>
	///     Returns a caution string when the resolved workspace is AdhocWorkspace (no .csproj).
	///     Include in success responses so agents know what to pass instead for full functionality.
	///     Returns null for MSBuildWorkspace — callers can use null-conditional to omit cleanly.
	/// </summary>
	/// <remarks>
	///     The caution names the next step (#604). A <c>projectPath</c> that named a folder inside a
	///     project was answered "pass the .csproj path", and which one was left to the agent: the
	///     project or solution above the directory is named, as <see cref="OutsideWorkspaceError"/>
	///     names it. Where the workspace mode is adhoc no path changes anything, and the caution
	///     says that instead of sending the agent to a project file that loads the same way.
	/// </remarks>
	protected string? AdhocCaution(string projectPath)
	{
		if(workspace.IsSolutionSet(projectPath))
			
			return null;
		
		// The workspace's own root, not the one a call that landed in a solution of a set reports
		// paths against: the caution is about the directory this workspace was made over, and a
		// solution of a set can be pinned to adhoc by a config file of its own.
		var (root, isMSBuild, _) = workspace.GetOwnWorkspaceInfo(projectPath);
		
		if(isMSBuild)
			
			return null;
		
		const string Lacks = "source only, without the references, complete type info and diagnostics of a project";
		
		// The caution is part of every answer from such a workspace, and the walk lists up to
		// eight directories: what it found is kept for a few seconds per root, which is also how
		// soon a project file made in the meantime is seen.
		var kept = adhocAbove;
		
		if(kept is null || !SecurityBoundary.PathComparer.Equals(kept.Root, root) || Environment.TickCount64 - kept.At > 5_000) {
			
			// The walk starts at the directory of the path it is given, so a name inside the root
			// makes it start at the root itself: a directory with several solutions, none of them
			// pinned, and no project file is an AdhocWorkspace too (#656: with one it is that solution).
			kept       = new(root, WorkspaceAbove(Path.Combine(root, "_")), Environment.TickCount64);
			adhocAbove = kept;
		}
		
		// The mode is asked of the file that would be passed, by the rule a load routes by
		// (PlanLoad): a config file in the folder alone can pin the folder to adhoc, and the
		// project above it then still loads through MSBuild and is the next step.
		if(MSBuildBootstrap.ResolvedMode == WorkspaceMode.Adhoc || ProjectConfig.EffectiveWorkspaceMode(kept.Above ?? root, logger) == WorkspaceMode.Adhoc)
			
			return $"AdhocWorkspace in use ({Lacks}): the workspace mode is adhoc (--workspace, ROSLYNMCP_WORKSPACE or .madq_roslynmcp.json), so a project file as projectPath loads the same way.";
		
		if(kept.Above is not { } above)
			
			return $"AdhocWorkspace in use ({Lacks}): no project or solution file was found in '{root}' or above it. Pass a .csproj or solution path as projectPath where there is one.";
		
		// The nearest file is named, not vouched for: loose files beside a repository's projects
		// are compiled by none of them.
		var place = SecurityBoundary.PathComparer.Equals(Path.GetDirectoryName(above), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
			? $"'{root}' holds no project file and more than one solution, of which '{above}' is the first by name"
			: $"'{root}' holds no project file and lies below '{above}'";
		
		return $"AdhocWorkspace in use ({Lacks}): {place}. If these files belong to it, pass that as projectPath instead.";
	}
	
	/// <summary>What <see cref="WorkspaceAbove"/> last found for an AdhocWorkspace's root, and when.</summary>
	sealed record AdhocAbove(string Root, string? Above, long At);
	
	static volatile AdhocAbove? adhocAbove;
	
	/// <summary>
	///     Parameter description for <c>string? projectPath = null</c>, the one shape a projectPath has
	///     since #296; RMCP009 pins the parameter to it.
	/// </summary>
	protected const string OptionalProjectPathDescription =
		"Optional — omit to use the session's default workspace (a solution or project set by the server's --root). Otherwise a .csproj, .sln/.slnx, " +
		"project directory, or source file path (a relative path resolves against the default workspace root when it exists there, else against the server's working directory). For a solution — the default " +
		"one or one given — the tool finds the project itself: the one that contains a filePath argument, the one that declares a symbol named " +
		"by the call (declared in several, the call fails with the candidates and their projects), or every project where the tool covers a whole solution."
	;
	
	/// <summary>
	///     Hint on the <c>missing_project_path</c> error — raised when <c>projectPath</c> is omitted and no
	///     default workspace could be derived
	///     (<see cref="NoDefaultWorkspaceException"/>).
	/// </summary>
	protected const string MissingProjectPathHint =
		"Pass projectPath (a .csproj, a .sln/.slnx, or a directory containing a .csproj). Tools whose projectPath is optional " +
		"can omit it once the server has a default workspace — start it with --root <dir> (or ROSLYNMCP_ROOT)."
	;
	
	/// <summary>
	///     Hint on a "symbol not found" error from a tool that looks a symbol up by name (see
	///     <see cref="SymbolNotFoundError"/>). One constant because copies of it drifted and lost the tools'
	///     <c>roslyn_</c> prefix (#326, now caught by RMCP010).
	/// </summary>
	protected const string SymbolNotFoundHint =
		"Check the name: roslyn_search_files finds a declaration in source by its name, roslyn_search_metadata a type or member of a " +
		"referenced assembly. A member of a referenced assembly is found with its type: 'Type.Member', or containingType."
	;
	
	/// <summary>What goes before the hint of a "not found" answer that has names to offer.</summary>
	const string DidYouMeanHint = "did_you_mean lists the names closest to it. ";
	

	/// <summary>
	///     Normalizes an optional <c>projectPath</c> argument for a tool with no file anchor: an omitted value
	///     resolves to the session default workspace (a .sln/.slnx or .csproj path). This is the only way a
	///     tool opts in to the default — <see cref="WorkspaceManager.ResolveProjectPath"/> rejects an empty
	///     path, so a tool that requires <c>projectPath</c> can never land on the default by receiving
	///     <c>""</c>. Fails with the structured <c>missing_project_path</c> error when there is no default.
	/// </summary>
	protected bool TryResolveProjectArg(
		string? projectPath,
		out string resolved,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		error = null;
		
		if(!string.IsNullOrWhiteSpace(projectPath)) {
			
			resolved = projectPath;
			
			return true;
		}
		
		try {
			resolved = workspace.GetDefaultWorkspacePath();
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			resolved = "";
			error    = MapWorkspaceFault("TryResolveProjectArg", ex);
			
			return false;
		}
		
		activeScope.Value?.Record("default workspace");
		
		return true;
	}
	
	/// <summary>
	///     Normalizes an optional <c>projectPath</c> argument for a tool that operates on
	///     <paramref name="filePath"/>. An omitted value resolves to the .csproj of the project in the default
	///     solution that contains the file, so a file in any project of the solution works — the default
	///     solution's own default project would not see it. Falls back to the default workspace itself when
	///     the file is not a tracked document (a new file, a .json, an unknown path), and to the default path
	///     on a workspace fault so the tool's own guard reports the structured error. Fails when there is no
	///     default workspace, or when a suffix-only <paramref name="filePath"/> names different files in
	///     different projects — picking one silently would hand the tool the wrong file's compilation.
	/// </summary>
	protected bool TryResolveProjectArg(
		string? projectPath,
		string? filePath,
		out string resolved,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error,
		bool reads = false)
	{
		var wasOmitted = string.IsNullOrWhiteSpace(projectPath);
		
		// The path as the call gave it, for the answer when no project has the file: a landing in
		// a set goes on by the file's full path, and an answer that quoted that path could not say
		// what the path given was relative to (#617).
		var asGiven = filePath;
		
		// Per file: a tool that resolves several files in one call must not carry one file's answer
		// over to the next.
		if(activeScope.Value is { } current)
			(current.FileInNoProject, current.FileOutside) = (null, null);
		
		CallLanding.Current?.Clear();
		
		if(!TryResolveProjectArg(projectPath, out resolved, out error))
			
			return false;
		
		if(string.IsNullOrWhiteSpace(filePath))
			
			return true;
		
		// A path given in full that the boundary of the workspace refuses is no document of it
		// because it is outside, and is answered as that by whichever lookup then fails (#676): for
		// a solution, where no project has the file, and for a project named outright or a session
		// on one project, whose compilation holds no such file. Fully qualified, not merely rooted:
		// '/src/Foo.cs' on Windows is a path from the root typed with a slash. A file the workspace
		// compiles from outside its roots is one the boundary allows, and is not noted.
		void NoteOutside(string workspacePath)
		{
			if(activeScope.Value is not { } scope || asGiven is null || !Path.IsPathFullyQualified(asGiven))
				
				return;
			
			try {
				
				var full     = Path.GetFullPath(asGiven);
				var boundary = workspace.GetSecurityBoundary(workspacePath);
				
				if(!boundary.IsPathAllowed(full))
					scope.FileOutside = OutsideWorkspaceError(asGiven, full, boundary);
			}
			catch(Exception ex) when(!IsFatal(ex)) {
				
				// A workspace that does not load is reported by the tool's own guard; the note is
				// only a better answer for a lookup that failed.
				logger.LogInfo("TryResolveProjectArg", $"{ex.GetType().Name}: {ex.Message}");
			}
		}
		
		// An explicit solution is narrowed to the file's project just like the default one: the tool
		// works on one project, and a solution names none of them (#376). An explicit .csproj or
		// directory is taken as given.
		bool isSolution;
		
		try {
			isSolution = ResolvedSolutionPath(resolved) is not null;
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			// The tool's own resolution guard reports a bad path through its structured mapping.
			isSolution = false;
		}
		
		// The root of a solution set (#501): the file says which solution, and the call goes on
		// there as if that solution had been named.
		if(workspace.SolutionSetContext(resolved) is { } set) {
			
			if(!TryFindOwnerInSet(set.Root, set.Boundary, filePath, out var owner, out error))
				
				return false;
			
			// No solution and no project above the file (a README beside the repositories): the
			// root stays, for the tools that need files only. A read does not load a solution
			// either: the file on disk is what a workspace would answer with.
			if(owner is not { } found || (reads && !workspace.IsLoaded(found.Target)))
				
				return true;
			
			if(CallLanding.Current is { } landing)
				(landing.ReportRoot, landing.Solution) = (set.Root, found.IsSolution ? found.Target : null);
			
			activeScope.Value?.Record($"lands in {Path.GetFileName(found.Target)}");
			
			resolved = found.Target;
			
			if(!found.IsSolution)
				
				return true;
			
			// Narrowed to its project below, by the file's full path.
			filePath = found.FullPath;
		}
		else if(!wasOmitted && !isSolution) {
			
			// A project named outright: answered from its own solution where a set has several
			// that hold it (#501).
			LandProjectInOwnSolution(resolved);
			NoteOutside(resolved);
			
			return true;
		}
		
		var defaultPath = resolved;
		
		try {
			
			var solution = ResolveWithRetry("TryResolveProjectArg", () => workspace.GetSolution(defaultPath));
			var rootPath = workspace.GetRootPath(defaultPath);
			
			// The path as answers give it first, from the root of a set above the solution where paths
			// are reported from there (#626), and then relative to the solution's own directory.
			// Both exact readings before the lookup by the path's ending, which would call a path
			// ambiguous that one reading names exactly.
			var ownRoot  = WalkRootOf(rootPath);
			var owner    = ReferenceEquals(ownRoot, rootPath) ? null : ExactOwner(solution, filePath, rootPath) ?? ExactOwner(solution, filePath, ownRoot);
			var candidates = Array.Empty<string>();
			
			owner ??= FindOwningProject(solution, filePath, rootPath, out candidates);
			
			if(candidates.Length > 0) {
				
				error = AmbiguousFileError(new AmbiguousFileException(filePath, candidates)) with {
					Hint = "Pass filePath relative to the solution root (e.g. 'src/App/Program.cs'), or the owning .csproj as projectPath."
				};
				
				return false;
			}
			
			if(owner is not null) {
				
				// The project is answered from the solution it was found in, also where another
				// loaded solution holds the same project file (#501).
				if(CallLanding.Current is { } narrowed && ResolvedSolutionPath(defaultPath) is { } within)
					narrowed.Solution = Path.GetFullPath(within);
				
				activeScope.Value?.Record($"→ {Path.GetFileName(owner)}");
				resolved = owner;
			}
			
			// No project has the file: a new file, a non-source file, or a wrong name. The solution
			// stays (see ToolScope.FileInNoProject).
			else {
				
				if(activeScope.Value is { } scope && ResolvedSolutionPath(defaultPath) is not null)
					scope.FileInNoProject = asGiven;
				
				NoteOutside(defaultPath);
			}
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			// Not a failure in its own right: the tool's resolution guard re-raises the same fault
			// through its structured mapping when it resolves the default path.
			logger.LogInfo("TryResolveProjectArg", $"{ex.GetType().Name}: {ex.Message}");
		}
		
		return true;
	}
	
	/// <summary>
	///     Where a file named in a call belongs in the session's solution set (#501): the solution
	///     above it, else the project above it, each the nearest and within the root
	///     (<see cref="SolutionSet.Above"/>); nothing when neither is there. The file is looked up as
	///     every tool looks one up, relative to the root or by the end of its path, and a path that
	///     ends several files is the <c>ambiguous_file</c> error. A file that does not exist yet
	///     belongs where its path puts it.
	/// </summary>
	bool TryFindOwnerInSet(
		string root,
		SecurityBoundary boundary,
		string filePath,
		out (string Target, bool IsSolution, string FullPath)? owner,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		owner = null;
		error = null;
		
		var fullPath = ResolveFilePath(filePath, root, boundary, PathUse.Read, out var ambiguous);
		
		if(ambiguous is not null) {
			
			error = ambiguous;
			
			return false;
		}
		
		// Not there: a file about to be written, or a wrong name, which the tool itself reports.
		if(fullPath is null && !TryResolveTargetPath(filePath, root, boundary, out fullPath, out _))
			
			return true;
		
		var rules = IgnoreRules.ForRoot(root, logger);
		
		if(SolutionSet.Above(fullPath, root, rules, out var severalIn) is { } solution)
			owner = (Path.GetFullPath(solution), true, fullPath);
		
		// Said in the log, since the call goes on by the project or the root and the answer
		// would not show why no solution was loaded.
		else if(severalIn is not null)
			activeScope.Value?.Record($"several solutions in {Path.GetRelativePath(root, severalIn)}, none picked");
		
		if(owner is null && SolutionSet.ProjectAbove(fullPath, root, rules) is { } project)
			owner = (Path.GetFullPath(project), false, fullPath);
		
		return true;
	}
	
	/// <summary>
	///     The solution file <paramref name="projectPath"/> resolves to — an omitted projectPath whose
	///     default is a solution, an explicit .sln/.slnx, or a directory that stands for its solution (#656) — or <c>null</c> when it resolves to a single
	///     project. Build-family tools target the whole solution in that case rather than whichever
	///     project the workspace happens to list first. Call after a guarded resolution has succeeded.
	/// </summary>
	protected string? ResolvedSolutionPath(string projectPath)
		=> workspace.Resolve(projectPath) is (var path, ResolutionKind.Solution) ? path : null;
	
	/// <summary>
	///     The target of a <c>dotnet</c> command in an MSBuild workspace: the solution
	///     <paramref name="projectPath"/> names; else <paramref name="csprojPath"/>, the workspace's own path
	///     of the project it names (from <see cref="TryResolveWorkspaceInfo"/>), so dotnet builds the project
	///     under the name the workspace loaded it by; else the .csproj the path names or leads to, for a
	///     project the loaded solution does not list — still the project the caller asked for, not the
	///     solution's first one (#384). A link to a .csproj is such a project when it sits in another
	///     directory, which MSBuild evaluates it from, or beside the file under another name, which MSBuild
	///     names the project after (#386, <see cref="FileIdentity.ProjectIdentity"/>).
	///     Call after a guarded resolution has succeeded and the workspace is known to be MSBuild.
	/// </summary>
	protected string ResolvedTargetPath(string projectPath, string? csprojPath)
	{
		var (path, kind) = workspace.Resolve(projectPath);
		
		return kind == ResolutionKind.Solution ? path : csprojPath ?? path;
	}
	
	/// <summary>
	///     The .csproj path of the first project holding <paramref name="filePath"/> as a document or
	///     additional document, or <c>null</c>. An exact full-path match against <paramref name="rootPath"/>
	///     wins; otherwise a path-suffix match anchored at a segment boundary, so <c>Foo.cs</c> never selects
	///     the project holding <c>BigFoo.cs</c> — an unanchored match would hand the tool a compilation that
	///     does not contain the requested file. One file seen by several projects (a linked file, a
	///     multi-targeted duplicate) resolves to the first project in solution order. Different files in
	///     different projects — <c>Program.cs</c> matching every project's own — return <c>null</c> with
	///     those projects in <paramref name="candidates"/>.
	/// </summary>
	static string? FindOwningProject(Solution solution, string filePath, string rootPath, out string[] candidates)
	{
		candidates = [];
		
		if(ExactOwner(solution, filePath, rootPath) is { } exact)
			
			return exact;
		
		var suffix = Path.DirectorySeparatorChar + NormalizePath(filePath).TrimStart(Path.DirectorySeparatorChar);
		
		// Matched document path → first project holding it, in solution order.
		var matches = new Dictionary<string, string>(SecurityBoundary.PathComparer);
		
		foreach(var project in solution.Projects) {
			
			if(project.FilePath is null)
				continue;
			
			foreach(var document in project.Documents.Concat<TextDocument>(project.AdditionalDocuments))
				if(document.FilePath is { } path && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
					matches.TryAdd(path, project.FilePath);
		}
		
		string[] owners = [..matches.Values.Distinct(SecurityBoundary.PathComparer)];
		
		if(matches.Count > 1 && owners.Length > 1) {
			
			candidates = owners;
			
			return null;
		}
		
		return owners.FirstOrDefault();
	}
	
	// The project of the document at the path read from rootPath, exactly; null when none is there.
	static string? ExactOwner(Solution solution, string filePath, string rootPath)
	{
		var fullPath = Path.GetFullPath(Path.IsPathRooted(filePath) ? filePath : Path.Combine(rootPath, filePath))
		;
		
		foreach(var id in solution.GetDocumentIdsWithFilePath(fullPath))
			if(solution.GetProject(id.ProjectId)?.FilePath is { } exact)
				
				return exact;
		
		return null;
	}
	
	/// <summary>
	///     How a content/value <c>pattern</c> is interpreted. The <em>target</em> (a source line, a decoded
	///     string-literal value, etc.) is fixed per tool — the mode only changes interpretation, never the
	///     target. Filename/path matching is a separate axis and is not governed by this enum.
	/// </summary>
	internal enum MatchMode { Literal, Regex, Glob }
	
	/// <summary>
	///     Canonical description of the <c>mode</c> parameter — single source of truth so the wording cannot
	///     drift between tools. Each tool appends its own default (e.g. <c>MatchModeDescription + "Default: 'regex'."</c>),
	///     which is a compile-time constant concatenation and therefore valid in a <c>[Description]</c> attribute.
	/// </summary>
	protected const string MatchModeDescription =
		"How the content pattern is interpreted: " +
		"'literal' = exact substring (regex/glob metacharacters have no special meaning); " +
		"'regex' = .NET regular expression, matched anywhere within the target line/value; " +
		"'glob' = wildcards only ('*' = any characters, '?' = one character), anchored to the WHOLE target line/value. " +
		"Glob has no capture groups (so replacements cannot backreference). This selects how the content is matched — " +
		"it never turns a content search into a filename search. "
	;
	
	/// <summary>
	///     Parses a <c>mode</c> string into a <see cref="MatchMode"/>. Case-insensitive. Returns <see langword="false"/>
	///     with a structured, user-facing <paramref name="error"/> listing the valid values when the input is unrecognized.
	/// </summary>
	protected static bool TryParseMatchMode(string mode, out MatchMode parsed, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
	{
		switch(mode.Trim().ToLowerInvariant()) {
			
			case "literal": parsed = MatchMode.Literal; error = null; return true;
			case "regex":   parsed = MatchMode.Regex;   error = null; return true;
			case "glob":    parsed = MatchMode.Glob;    error = null; return true;
			
			default:
				parsed = MatchMode.Literal;
				error  = $"Invalid mode '{mode}'. Must be one of: literal, regex, glob.";
				
				return false;
		}
	}
	
	/// <summary>
	///     Resolves the effective <see cref="MatchMode"/> for a tool, folding in a deprecated boolean alias
	///     (<c>useRegex</c> / <c>useGlob</c>). Precedence: an explicit <paramref name="mode"/> string wins; otherwise
	///     a set <paramref name="legacyFlag"/> selects <paramref name="legacyMode"/>; otherwise <paramref name="defaultMode"/>.
	///     <paramref name="caution"/> is set (for the result's <c>_caution</c>) whenever the deprecated flag was supplied,
	///     including the case where it was overridden by an explicit mode. Returns <see langword="false"/> with
	///     <paramref name="error"/> when <paramref name="mode"/> is non-null but invalid.
	/// </summary>
	protected static bool TryResolveMatchMode(
		string? mode,
		bool legacyFlag,
		string legacyName,
		MatchMode legacyMode,
		MatchMode defaultMode,
		out MatchMode resolved,
		out string? caution,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
	{
		caution = null;
		
		if(mode is not null) {
			
			if(!TryParseMatchMode(mode, out resolved, out error))
				
				return false;
			
			if(legacyFlag)
				caution = $"The '{legacyName}' parameter is deprecated and was ignored because 'mode' was supplied. Use mode instead.";
			
			return true;
		}
		
		error = null;
		
		if(legacyFlag) {
			
			resolved = legacyMode;
			caution  = $"The '{legacyName}' parameter is deprecated. Use mode:\"{legacyMode.ToString().ToLowerInvariant()}\" instead.";
			
			return true;
		}
		
		resolved = defaultMode;
		
		return true;
	}
	
	/// <summary>
	///     Returns a safe page slice from an array. Clamps <paramref name="skip"/> to
	///     <c>[0, items.Length]</c> so callers never hit <see cref="ArgumentOutOfRangeException"/>.
	/// </summary>
	protected static T[] Paginate<T>(T[] items, ref int skip, int take)
	{
		skip = Math.Clamp(skip, 0, items.Length);
		
		return items.AsSpan(skip, Math.Min(take, items.Length - skip)).ToArray();
	}
	
	/// <summary>ReadOnlyMemory overload — zero-copy slice from cache.</summary>
	protected static T[] Paginate<T>(ReadOnlyMemory<T> items, ref int skip, int take)
	{
		skip = Math.Clamp(skip, 0, items.Length);
		
		return items.Slice(skip, Math.Min(take, items.Length - skip)).ToArray();
	}
	
	
	/// <summary>
	///     Canonical description of the <c>page_token</c> parameter on every tool that pages through
	///     <see cref="PaginateAndStore"/> — one string, so the wording cannot drift between tools and
	///     always states what the token actually does.
	/// </summary>
	protected const string PageTokenDescription =
		"The page_token from the previous response. Pass it alone to get the next page — it carries the position and page size, " +
		"so skip and take are not needed (a non-zero skip or a non-default take overrides it). " +
		"Repeat the original query arguments; a different tool or query re-runs from the cursor position. " +
		"An explicit take equal to the tool's default is treated as omitted and keeps the token's page size. " +
		"A response whose has_more is false returns no page_token: that was the last page."
	;
	
	/// <summary>
	///     Cache-miss path: returns the page of <paramref name="allResults"/> at <paramref name="skip"/>
	///     and, when more pages remain, stores the full set with <paramref name="shape"/> and issues the
	///     token for the next page. The tool builds its response with the same <paramref name="shape"/>,
	///     which <see cref="ToolScope.TryServeCachedPage"/> reuses for every later page — so all pages of
	///     one query have the same shape. A result that ends on this page is not stored: nothing can
	///     ask for it again.
	/// </summary>
	protected PaginatedResult<T> PaginateAndStore<T>(T[] allResults, ref int skip, int take, Func<PaginatedResult<T>, object> shape)
	{
		var page    = Paginate(allResults, ref skip, take);
		var hasMore = skip + page.Length < allResults.Length;
		
		// A result read through the root of a solution set is not kept (#501): no watcher says
		// when its files change, so a kept one could never be served. The token carries the
		// position alone, and the next page runs the query again from there.
		if(hasMore && activeScope.Value is { Unwatched: true })
			
			return new PaginatedResult<T>(page, allResults.Length, skip, take, new PageCursor("unkept", skip + page.Length, take).ToString(), hasMore);
		
		if(hasMore)
			activeScope.Value?.NoteStored();
		
		var token = hasMore
			? new PageCursor(paginationCache.Store(allResults, shape, activeScope.Value?.PaginationKey, activeScope.Value?.WorkspaceUnchanged), skip + page.Length, take).ToString()
			: null
		;
		
		return new PaginatedResult<T>(page, allResults.Length, skip, take, token, hasMore);
	}
	
	/// <summary>
	///     The directories a relative path or glob spells out literally, which a walk enters even
	///     when they are ignored. A name is tied to a place when the place is known:
	///     <c>frontend/node_modules/**</c> names that one directory, not every <c>node_modules</c> in
	///     the tree — entering them all is the walk #309 exists to avoid. A name after a wildcard
	///     (<c>**/obj/project.assets.json</c>) has no fixed place and matches at any depth.
	/// </summary>
	protected readonly struct NamedDirectorySet(HashSet<string>.AlternateLookup<ReadOnlySpan<char>> anywhere, List<(string Parent, string Name)> anchored)
	{
		/// <summary>
		///     Whether the directory called <paramref name="name"/>, whose parent is
		///     <paramref name="relativeParent"/> under the walk root, was asked for by name.
		/// </summary>
		public bool Contains(ReadOnlySpan<char> relativeParent, ReadOnlySpan<char> name)
		{
			if(anywhere.Contains(name))
				
				return true;
			
			foreach(var (parent, anchoredName) in anchored)
				if(name.Equals(anchoredName, StringComparison.OrdinalIgnoreCase)
				   && relativeParent.Equals(parent, StringComparison.OrdinalIgnoreCase))
					
					return true;
			
			return false;
		}
		
		/// <summary>
		///     Whether <paramref name="relativeDirectory"/> is a directory that was asked for by
		///     name, or lies inside one. What is asked for by name is walked as if nothing above
		///     it were ignored (#543): a configured path hides a directory and all below it, so
		///     without this a named directory would be entered and found empty.
		/// </summary>
		public bool Covers(ReadOnlySpan<char> relativeDirectory)
		{
			for(var rest = relativeDirectory; !rest.IsEmpty; rest = Path.GetDirectoryName(rest))
				if(Contains(Path.GetDirectoryName(rest), Path.GetFileName(rest)))
					
					return true;
			
			return false;
		}
	}
	
	/// <summary>
	///     Whether a walk that lists or looks up files leaves out the directory called
	///     <paramref name="name"/> in <paramref name="parent"/>: by the rules of a solution set
	///     where there is one, else by the root's own.
	///     <para>
	///         One case is walked by names alone, the configured paths left aside (#543): a
	///         directory inside one that was asked for by name (<paramref name="parentCovered"/>)
	///         and that the rules had hidden. A configured path hides a directory and all below
	///         it, so one that is named and entered would otherwise list nothing. Only there.
	///         Below a named directory that was visible anyway (<c>src</c> in <c>src/**/*.cs</c>)
	///         every rule holds as it does without the name, or naming a directory would switch
	///         off the entries below it. And a directory that is only walked through, on the way
	///         to an exception, opens nothing by being named: it is named by every path to that
	///         exception, and its hidden children are each to be named themselves. Its own
	///         files are the caller's to show (<see cref="IgnoreRules.HidesFilesOf(string?)"/>).
	///     </para>
	/// </summary>
	protected static bool PrunedFromWalk(IgnoreRules rules, SolutionSet.Listing? set, ReadOnlySpan<char> parent, ReadOnlySpan<char> name, bool parentCovered)
	{
		// A hidden directory is reached only through a name, so a parent that is hidden and
		// inside what was named is the named directory or lies below it.
		var overridden = parentCovered && !parent.IsEmpty && ByRules(rules, set, Path.GetDirectoryName(parent), Path.GetFileName(parent));
		
		return overridden
			? set?.IsPrunedByName(parent, name) ?? rules.IsPrunedByName(parent, name)
			: ByRules(rules, set, parent, name);
		
		static bool ByRules(IgnoreRules rules, SolutionSet.Listing? set, ReadOnlySpan<char> parent, ReadOnlySpan<char> name)
			=> set?.IsPruned(parent, name) ?? rules.IsPrunedFromListing(parent, name);
	}
	
	/// <summary>
	///     Reads the literally named directories out of <paramref name="pathOrPattern"/> — every
	///     segment before the last that holds no wildcard. With
	///     <paramref name="anchorLeadingSegments"/>, the segments before the first wildcard are tied
	///     to their place under the root (a glob, matched from the root); without it every name
	///     matches at any depth (a path matched as a suffix, which can sit anywhere).
	/// </summary>
	protected static NamedDirectorySet NamedDirectories(string pathOrPattern, bool anchorLeadingSegments)
	{
		var anywhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var anchored = new List<(string Parent, string Name)>();
		var segments = pathOrPattern.Split('/', '\\');
		var parent   = "";
		var leading  = anchorLeadingSegments;
		
		// The last segment is the file name or file pattern, never a directory.
		foreach(var segment in segments.AsSpan(0, segments.Length - 1)) {
			
			if(segment.Length == 0 || segment == ".")
				continue;
			
			// From the first wildcard on, a segment's position in the tree is unknown. A brace is not one:
			// a glob's {a,b} groups are expanded before this is asked (GlobBraces, #294), so a brace
			// still here is a literal character of a directory name, as in a path.
			if(segment == ".." || segment.AsSpan().IndexOfAny("*?[]") >= 0) {
				
				leading = false;
				
				continue;
			}
			
			if(!leading) {
				
				anywhere.Add(segment);
				
				continue;
			}
			
			anchored.Add((parent, segment));
			parent = parent.Length == 0 ? segment : parent + Path.DirectorySeparatorChar + segment;
		}
		
		return new(anywhere.GetAlternateLookup<ReadOnlySpan<char>>(), anchored);
	}
	
	/// <summary>
	///     The directory a walk below <paramref name="rootPath"/> covers: the workspace's own root
	///     where the call reports its paths from the root of a solution set above it (#626), since
	///     a listing, a search or a lookup by a path's ending that named a solution covers that
	///     solution and not every repository beside it; else <paramref name="rootPath"/> itself.
	/// </summary>
	protected static string WalkRootOf(string rootPath)
		=> CallLanding.Current?.WorkspaceRoot is { } own
			&& !SecurityBoundary.PathComparer.Equals(own, rootPath)
			&& SecurityBoundary.StartsWithPath(own, Path.TrimEndingDirectorySeparator(rootPath))
			? own
			: rootPath
	;
	
	/// <summary>
	///     Resolves a relative file path to a full path. Tries the workspace's own root where the
	///     call reports from a solution set's (<see cref="WalkRootOf"/>), then <paramref name="rootPath"/>;
	///     if the file isn't found there, walks subdirectories looking for a suffix match — skipping
	///     ignored directories (see <see cref="IgnoreRules.IsPrunedFromListing"/>) unless the path
	///     names one. Returns null if the file can't be found, and then says in
	///     <paramref name="failure"/> why, where the caller must stop rather than look further: the
	///     path ends several files' paths (#511), since "not found" for a path that is there twice
	///     sent an agent looking for a typo; the boundary refuses the path (#575); or, for an edit,
	///     the one file the lookup found only shares the path's name (#575). Several files that share
	///     only the name are not ambiguous: the path names none of them.
	/// </summary>
	protected string? ResolveFilePath(string filePath, string rootPath, SecurityBoundary boundary, PathUse use, out PathErrorResult? failure)
	{
		failure = null;
		
		try {
			
			if(Path.IsPathRooted(filePath)) {
				
				// Normalize first — prevents traversal via ".." in rooted paths.
				var full = Path.GetFullPath(filePath)
				;
				
				if(!boundary.IsPathAllowed(full)) {
					
					failure = OutsideWorkspaceError(filePath, full, boundary);
					
					return null;
				}
				
				return File.Exists(full) ? full : null;
			}
			
			var normalized = NormalizePath(filePath);
			var direct     = Path.GetFullPath(Path.Combine(rootPath, normalized));
			
			// A workspace below the root of a solution set reports its paths from that root (#626),
			// and a path given relative to the workspace's own directory still names its file: both
			// readings are tried, and the walk below stays inside the workspace, where the set's root
			// would find the same relative path in every repository under it.
			var walkRoot   = WalkRootOf(rootPath);
			var own        = SecurityBoundary.PathComparer.Equals(walkRoot, rootPath) ? null : walkRoot;
			var ownDirect  = own is null ? null : Path.GetFullPath(Path.Combine(own, normalized));
			
			// A path the boundary refuses is refused, whether a file is there or not (behind a link
			// whose target cannot be read, none is seen). The lookup below is for a path that names
			// no file under the root, and would answer a refused one with another file of the same
			// name: a read through a link that leads out served whatever file of that name lay
			// inside, and an edit wrote it (#574). Against the root of a set, a reading that lies
			// outside the workspace is only the other reading of a path relative to the workspace,
			// and refuses nothing; either reading inside the workspace refuses as it always did.
			foreach(var reading in (ReadOnlySpan<string?>) [direct, ownDirect])
				if(reading is not null && (own is null || SecurityBoundary.IsUnderDirectory(reading, own)) && !boundary.IsPathAllowed(reading)) {
					
					failure = OutsideWorkspaceError(filePath, reading, boundary);
					
					return null;
				}
			
			var atRoot = boundary.IsPathAllowed(direct) && File.Exists(direct);
			var atOwn  = ownDirect is not null && !SecurityBoundary.PathComparer.Equals(ownDirect, direct) && boundary.IsPathAllowed(ownDirect) && File.Exists(ownDirect);
			
			// A path that names a file from the root and another from the workspace's own directory
			// ('App/README.md' where the solution 'App' has a project 'App') names neither for sure:
			// answers give the first, an agent may well have meant the second.
			if(atRoot && atOwn) {
				
				failure = AmbiguousFileError(filePath, [Path.GetRelativePath(rootPath, direct), Path.GetRelativePath(rootPath, ownDirect!)]);
				
				return null;
			}
			
			if(atRoot)
				
				return direct;
			
			if(atOwn)
				
				return ownDirect;
			
			// The root's reading names a file outside the workspace, and the workspace's reading none:
			// the path is that file, and the lookup by its ending would answer it with another of the
			// same name (#574). Not a bare name: 'README.md' or 'global.json' at the root of a set of
			// repositories is no file an agent names for a workspace that has its own.
			if(own is not null && Path.GetDirectoryName(normalized) is { Length: > 0 } && File.Exists(direct)) {
				
				failure = OutsideWorkspaceError(filePath, direct, boundary);
				
				return null;
			}
			
			// The path as the lookup takes it, with '.' and '..' collapsed: './Foo.cs' and 'a/../Foo.cs'
			// end what 'Foo.cs' ends, and kept as written they ended nothing and matched by the name
			// alone, which an edit no longer takes (#575). One that climbs above the root is kept.
			var collapsed = Path.GetRelativePath(rootPath, direct);
			
			if(collapsed != ".." && !collapsed.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(collapsed))
				normalized = collapsed;
			
			// Fallback: suffix match — handles agents passing project-relative paths
			// when rootPath is the solution directory. Prefer strict suffix matches
			// over bare filename matches, and return null on ambiguity rather than
			// silently picking an arbitrary file.
			var suffix        = Path.DirectorySeparatorChar + normalized
			;
			var fileName      = Path.GetFileName(normalized);
			string? nameHit   = null;
			var     nameHits  = 0;
			
			// The files the path ends. Two make it ambiguous; a few more are kept to name them.
			var suffixHits = new List<string>();
			
			var     rules     = IgnoreRules.ForRoot(walkRoot, logger);
			var     named     = NamedDirectories(normalized, anchorLeadingSegments: false);
			
			// Over the root of a solution set, as a listing of it prunes (#501).
			var     set       = workspace.IsSolutionSet(walkRoot) ? new SolutionSet.Listing(walkRoot, logger) : null;
			
			var candidates = WorkspaceWalker.EnumerateFiles(
				walkRoot,
				fileName,
				recursive: true,
				(ref FileSystemEntry directory) =>
					!named.Contains(WorkspaceWalker.RelativeParent(ref directory), directory.FileName)
					&& PrunedFromWalk(rules, set, WorkspaceWalker.RelativeParent(ref directory), directory.FileName, named.Covers(WorkspaceWalker.RelativeParent(ref directory)))
			);
			
			// Not stopped at the first match: that would report a match as unique without
			// having seen the rest, and uniqueness is the whole point of the checks below. The
			// pruned walk is what bounds the cost. It stops once it has enough files to name in
			// the ambiguity it has already found.
			foreach(var candidate in candidates) {
				
				try {
					if(!boundary.IsPathAllowed(candidate))
						continue;
					
					// The files of a directory that is ignored and only walked through (#543),
					// unless the path names that directory.
					if(Path.GetDirectoryName(Path.GetRelativePath(walkRoot, candidate)) is { Length: > 0 } parent
						&& !named.Contains(Path.GetDirectoryName(parent.AsSpan()), Path.GetFileName(parent.AsSpan()))
						&& (set?.HidesFilesOf(parent) ?? rules.HidesFilesOf(parent)))
						continue;
					
					if(candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
						
						suffixHits.Add(candidate);
						
						if(suffixHits.Count == MaxAmbiguousFiles)
							break;
					}
					// Only one file of the name counts. Counted, not toggled: a third one set the match
					// again, and an edit was told it was the only file of its name (#575).
					else if(string.Equals(Path.GetFileName(candidate), fileName, StringComparison.OrdinalIgnoreCase))
						nameHit = ++nameHits == 1 ? candidate : null;
				}
				catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException) {
					// Skip this candidate and keep enumerating.
				}
			}
			
			if(suffixHits is [var only])
				
				return only;
			
			if(suffixHits.Count > 1) {
				
				failure = AmbiguousFileError(filePath, [..suffixHits.Select(hit => Path.GetRelativePath(rootPath, hit)).Order(StringComparer.Ordinal)]);
				
				return null;
			}
			
			// A match on the name alone happens only for a path with directories, since a bare name
			// is the end of every path that has it (and dot segments are collapsed above): the
			// directories named are not this file's.
			if(nameHit is not null && use == PathUse.Edit) {
				
				failure = NamedElsewhereError(filePath, Path.GetRelativePath(rootPath, nameHit), rootPath);
				
				return null;
			}
			
			if(nameHit is not null)
				
				return nameHit;
		}
		catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException) { }
		
		return null;
	}
	
	/// <summary>
	///     Returns a truncation <see cref="ErrorResult"/> if <paramref name="fullPath"/> is empty
	///     on disk after a write that was expected to produce <paramref name="expectedLength"/> bytes.
	///     Returns null if no truncation is detected or if <paramref name="expectedLength"/> is zero
	///     (empty-to-empty writes are non-events).
	/// </summary>
	protected static ErrorResult? CheckForTruncation(string filePath, string fullPath, int expectedLength) =>
		expectedLength > 0 && FileWriter.ContentLength(fullPath) <= 4
			? new ErrorResult(
				$"Write appeared to succeed but '{filePath}' is empty on disk — filesystem or antivirus interference is suspected.",
				BackupRecoveryHint(filePath))
			: null;
	
	/// <summary>
	///     Checks whether a workspace-tracked write truncated <paramref name="fullPath"/> to 0 bytes
	///     and, if so, attempts transparent self-healing recovery: flushes the stale workspace state
	///     via <see cref="WorkspaceResolver.WriteAndInvalidate"/>, then atomically re-writes the
	///     intended content via temp-file rename. Returns null if no truncation occurred or recovery
	///     succeeded. Returns an <see cref="ErrorResult"/> only if the file is still empty after the
	///     recovery attempt.
	/// </summary>
	protected async Task<ErrorResult?> TryRecoverTruncation(
		string filePath, string fullPath, string projectPath, byte[] contentBytes)
	{
		// Skip if there's nothing to write, or if the file exists with content
		// (no truncation). Use FileInfo to check both existence and length in one
		// stat call — FileInfo.Length throws FileNotFoundException if the file is
		// absent, so existence must be checked first. Through a symbolic link: on Windows the
		// link itself reports a length of zero, which would read as a truncation every time.
		var fi = new FileInfo(FileWriter.FollowLink(fullPath))
		;
		
		if(contentBytes.Length == 0 || (fi.Exists && fi.Length > 0))
			
			return null;
		
		try {
			// WriteAndInvalidate handles FSW suppression and workspace resync atomically. The
			// truncated file is still there, so ReplaceAtomicAsync keeps its Unix permissions.
			await workspace.WriteAndInvalidate(projectPath, fullPath,
				() => FileWriter.ReplaceAtomicAsync(fullPath, contentBytes, AtomicReplace.FollowLink));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return new ErrorResult(
				$"Workspace write truncated '{filePath}' to 0 bytes and recovery also failed: {ex.Message}",
				BackupRecoveryHint(filePath));
		}
		
		return FileWriter.ContentLength(fullPath) == 0
			? new ErrorResult(
				$"Workspace write truncated '{filePath}' to 0 bytes; self-healing also produced an empty file — filesystem or antivirus interference is suspected.",
				BackupRecoveryHint(filePath))
			: null;
	}
	
	/// <summary>
	///     The refusal of an edit that writes a character the file's encoding cannot hold (#601): a
	///     file of a legacy code page keeps its code page, and nothing is written in its place.
	/// </summary>
	protected static ErrorResult Unencodable(string filePath, string character, System.Text.Encoding encoding) => new(
		// A lone surrogate, which no encoding holds, is one char; a pair is one code point.
		$"'{filePath}' is in {encoding.EncodingName}, which has no '{character}' (U+{(character.Length == 2 && char.IsSurrogatePair(character[0], character[1]) ? char.ConvertToUtf32(character[0], character[1]) : character[0]):X4}). Nothing was written.",
		"Write the character another way (an escape in a string literal, an entity in markup), or save the file as UTF-8 first; the edit tools keep a file in the code page it is in.")
	;
	
	/// <summary>
	///     The result of a file read that threw: <see cref="FileTooLargeResult"/> for a file past
	///     the <see cref="FileReader"/> limit, otherwise the read's own message. A file held by
	///     another handle (<see cref="FileReader.IsHeldByAnotherHandle"/>: a sharing violation on
	///     the open or a locked byte range on the read) gets <see cref="HeldFileHint"/>: Windows
	///     blames "another process" whoever the holder is, and a read refused by a writer is
	///     refused on purpose (<see cref="FileReader.ReadSharing"/>) so that what it returns is
	///     never a half-saved file (#349).
	/// </summary>
	protected static ErrorResult ReadFailure(Exception ex) => ex switch {
		
		FileTooLargeException tooLarge              => new FileTooLargeResult(tooLarge),
		LineTooLongException tooLong                => new LineTooLongResult(tooLong),
		MixedEncodingException mixed                => new ErrorResult(mixed.Message, "Save the file in one encoding (UTF-8, or the code page of the rest of it), with its invalid bytes corrected, and edit it again."),
		_ when FileReader.IsHeldByAnotherHandle(ex) => new ErrorResult($"Failed to read file: {ex.Message}", HeldFileHint),
		_                                           => new ErrorResult($"Failed to read file: {ex.Message}"),
	};
	
	// Facts only, for every caller of ReadFailure, the read tool and the edit tools alike: who
	// holds the file (another program, or one of RoslynMcp's own handles) and how long a lock
	// lasts are not known here, so the hint names neither and promises no particular way out.
	internal const string HeldFileHint =
		"Another handle holds the file — open without sharing what this read needs, or with part of it locked — " +
		"and Windows reports that as \"used by another process\" whoever the holder is. The file is not read while " +
		"it is held, so nothing is built from half-saved content. Retry the call later."
	;
	
	/// <summary>
	///     The error of a write that failed after the file's backup was saved, with that backup's
	///     token in its hint (#513). A failed write is when the way back is needed most, and the
	///     hint sent the agent to list the snapshots first; the token was at hand. Unchanged when
	///     no backup was saved.
	/// </summary>
	protected static T NamingBackup<T>(T error, string? backupToken) where T : ToolResult
		=> backupToken is null
			? error
			: error with { Hint = $"{error.Hint} The snapshot of the file as it was before this write has the token '{backupToken}': roslyn_local_history (action: \"apply\") with it rolls the file back.".TrimStart() }
	;
	
	// Returns recovery guidance that agents can act on when a write produces bad results. A file
	// the write was creating has no pre snapshot (SaveBackupsAsync skips it), so the guidance
	// for one must not send an agent looking for it.
	protected static string BackupRecoveryHint(string relPath, bool newFile = false) => newFile
		? "A post-write snapshot was saved before the write; the file did not exist before it, so there is no pre-write snapshot. " +
		  $"Use roslyn_local_history (action: \"list\", filePath: \"{relPath}\") to find its token and apply it to restore the intended content, " +
		  "or delete the file to roll back."
		: $"Both pre- and post-write snapshots were saved before the write. " +
		  $"Use roslyn_local_history (action: \"list\", filePath: \"{relPath}\") to find tokens — " +
		  "apply the \"post\" snapshot to restore the intended content, or the \"pre\" snapshot to roll back. " +
		  $"As a last resort: git checkout -- {relPath}";
		
		
		/// <summary>
	///     Resolves where a file <em>would</em> be created — does not require the file to exist.
	///     Returns false with an error message if the path escapes the root or is otherwise invalid.
	/// </summary>
	protected static bool TryResolveTargetPath(
		string filePath,
		string rootPath,
		SecurityBoundary boundary,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)]  out string? fullPath,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out PathErrorResult? error)
	{
		fullPath = null;
		error    = null;
		
		try {
			
			if(Path.IsPathRooted(filePath)) {
				
				// Normalize first — prevents traversal via ".." embedded in rooted paths.
				var rootedFull = Path.GetFullPath(filePath)
				;
				
				// Said as the other file tools say it (#575): "not accessible" named no way on.
				if(!boundary.IsPathAllowed(rootedFull)) {
					
					error = OutsideWorkspaceError(filePath, rootedFull, boundary);
					
					return false;
				}
				
				fullPath = rootedFull;
				
				return true;
			}
			
			var normalized = NormalizePath(filePath);
			var candidate  = Path.GetFullPath(Path.Combine(rootPath, normalized));
			
			// Where paths are reported from the root of a set above the workspace (#626), the path is
			// read from that root first, as answers give it: where that reading is allowed and has
			// the file's folder. Otherwise it is a path relative to the workspace's own directory.
			if(WalkRootOf(rootPath) is var own && !ReferenceEquals(own, rootPath)) {
				
				var inOwn = Path.GetFullPath(Path.Combine(own, normalized));
				
				// A file at both places is the ambiguity the other file tools refuse: an overwrite
				// would pick one without saying which.
				if(!SecurityBoundary.PathComparer.Equals(inOwn, candidate) && boundary.IsPathAllowed(candidate) && File.Exists(candidate) && boundary.IsPathAllowed(inOwn) && File.Exists(inOwn)) {
					
					error = AmbiguousFileError(filePath, [Path.GetRelativePath(rootPath, candidate), Path.GetRelativePath(rootPath, inOwn)]);
					
					return false;
				}
				
				// The root's reading is a file outside the workspace: a path with directories names
				// that file, as a read of it is told (#574), and is not written in the workspace's
				// own directory in its place, unless that directory has the file too, which a read
				// serves. A bare name is the workspace's own file.
				if(Path.GetDirectoryName(normalized) is { Length: > 0 } && !boundary.IsPathAllowed(candidate) && File.Exists(candidate) && !(boundary.IsPathAllowed(inOwn) && File.Exists(inOwn))) {
					
					error = OutsideWorkspaceError(filePath, candidate, boundary);
					
					return false;
				}
				
				if(!(boundary.IsPathAllowed(candidate) && Directory.Exists(Path.GetDirectoryName(candidate))))
					candidate = inOwn;
			}
			
			// Under-root guard — prevent path traversal (e.g. ../../etc/passwd).
			if(!boundary.IsPathAllowed(candidate)) {
				
				error = OutsideWorkspaceError(filePath, candidate, boundary);
				
				return false;
			}
			
			fullPath = candidate;
			
			return true;
		}
		catch(Exception ex) when(ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) {
			
			error = new PathErrorResult($"'{filePath}' is not a valid path: {ex.Message}", ProvidedPath: filePath) { Error = "invalid_path" };
			
			return false;
		}
	}
	
	/// <summary>
	///     Finds the SyntaxTree <paramref name="filePath"/> names in the compilation. An absolute path, or a
	///     relative one that resolves under <paramref name="rootPath"/>, matches that exact file first; otherwise
	///     the path is matched as a suffix anchored at a segment boundary. Of several suffix matches, the one
	///     the path names relative to the directory of <paramref name="projectPath"/>'s project wins; with none,
	///     the result is <c>null</c> with the matches' root-relative paths in <paramref name="ambiguous"/>:
	///     taking the first would hand the tool <c>Tools/Program.cs</c> when the caller meant the project's
	///     own <c>Program.cs</c> (#362).
	///     Forward slashes are accepted on every platform.
	/// </summary>
	protected SyntaxTree? FindSyntaxTree(Compilation compilation, string filePath, string projectPath, string rootPath, out string[] ambiguous)
	{
		ambiguous = [];
		
		var normalized = NormalizePath(filePath);
		
		if(normalized.Length == 0)
			
			return null;
		
		var fromRoot = ExactPath(rootPath, normalized);
		
		// Where paths are reported from the root of a set above the workspace (#626), a path given
		// relative to the workspace's own directory names its file exactly too.
		var own     = WalkRootOf(rootPath);
		var hasOwn  = !ReferenceEquals(own, rootPath);
		var fromOwn = hasOwn ? ExactPath(own, normalized) : null;
		
		// A path the boundary refuses names the document at that very path and no other (#575):
		// one the workspace holds there (a link out of the root that it loaded) is what the path
		// names, and one whose path only ends the same way is another file, which every tool that
		// takes a C# file by its path answered with. Against the root of a set, a reading outside
		// the workspace is only the other reading of a path relative to it, and is no such path.
		foreach(var reading in (ReadOnlySpan<string?>) [fromRoot, fromOwn])
			if(reading is not null && (!hasOwn || SecurityBoundary.IsUnderDirectory(reading, own)) && RefusedBy(projectPath, reading))
				
				return TreeAt(compilation, reading);
		
		// Both readings name a document ('App/Program.cs' where the solution 'App' has a project
		// 'App'): the path names neither for sure, and taking the first in compilation order
		// would be a guess the answer does not show.
		if(fromOwn is not null && fromRoot is not null && !SecurityBoundary.PathComparer.Equals(fromOwn, fromRoot)
			&& TreeAt(compilation, fromRoot) is { } atRoot && TreeAt(compilation, fromOwn) is { } atOwn) {
			
			ambiguous = [TryMakeRelative(atRoot.FilePath, rootPath) ?? atRoot.FilePath, TryMakeRelative(atOwn.FilePath, rootPath) ?? atOwn.FilePath];
			
			return null;
		}
		
		SyntaxTree?       first = null;
		List<SyntaxTree>? more  = null;
		
		foreach(var tree in compilation.SyntaxTrees) {
			
			// An exact name follows the platform's case rules: on Linux, program.cs and Program.cs are two
			// files. Suffix matching below stays lenient, so a case clash there is reported as ambiguous.
			if(fromRoot is not null && SecurityBoundary.PathComparer.Equals(tree.FilePath, fromRoot)
			   || fromOwn is not null && SecurityBoundary.PathComparer.Equals(tree.FilePath, fromOwn))
				
				return tree;
			
			if(!HasPathSuffix(tree.FilePath, normalized))
				continue;
			
			if(first is null)
				first = tree;
			else
				(more ??= [first]).Add(tree);
		}
		
		if(first is not null && more is null)
			
			return IsOtherCaseOfMissingFile(first.FilePath, normalized) ? null : first;
		
		// The workspace root of a project inside a solution is the solution's directory, so a file at the
		// project's own root is also named exactly by its project-relative path. That decides between
		// several suffix matches, and finds a spelling that is no raw suffix at all ('./Program.cs',
		// 'Tools/../Program.cs'). Looked up only here: one suffix match needs no anchor.
		if(!Path.IsPathRooted(normalized) && ProjectDirectory(projectPath) is { } projectDir
		   && ExactPath(projectDir, normalized) is { } fromProject
		   && (more ?? compilation.SyntaxTrees).FirstOrDefault(t => SecurityBoundary.PathComparer.Equals(t.FilePath, fromProject)) is { } projectRelative)
			
			return projectRelative;
		
		if(more is null)
			
			return null;
		
		ambiguous = [.. more.Select(t => TryMakeRelative(t.FilePath, rootPath) ?? t.FilePath)];
		
		return null;
	}
	
	// True when treePath matches suffix only by ignoring case, on a file system where that makes them two
	// files, and the spelling asked for exists: then the requested file is not in the compilation —
	// MSBuildWorkspace on Linux loads only one of two Compile items whose paths differ only in case — and
	// answering about treePath would answer about a different file. Only an existence check: the path is
	// treePath itself, respelled in the case of the request.
	static bool IsOtherCaseOfMissingFile(string treePath, string suffix)
	{
		if(treePath.EndsWith(suffix, StringComparison.Ordinal))
			
			return false;
		
		var requested = string.Concat(treePath.AsSpan(0, treePath.Length - suffix.Length), suffix);
		
		return !SecurityBoundary.PathComparer.Equals(requested, treePath) && File.Exists(requested);
	}
	
	// Whether the boundary of the workspace projectPath names refuses a path. A boundary that cannot
	// be had (the cache was emptied between the caller's lookup and this one, and loading the
	// workspace again failed) refuses: that costs only the lookup by the end of the path, which for
	// a refused path answers with another file (#575).
	bool RefusedBy(string projectPath, string path)
	{
		try {
			return !workspace.GetSecurityBoundary(projectPath).IsPathAllowed(path);
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			
			return true;
		}
	}
	
	/// <summary>
	///     The syntax tree of the document a compilation holds at exactly the path named, taken
	///     against <paramref name="rootPath"/>, or null (#575). For a caller that already knows the
	///     boundary refuses the path, and must not have that decided a second time.
	/// </summary>
	protected static SyntaxTree? ExactTree(Compilation compilation, string filePath, string rootPath)
		=> ExactPath(rootPath, NormalizePath(filePath)) is { } named ? TreeAt(compilation, named) : null
	;
	
	static SyntaxTree? TreeAt(Compilation compilation, string fullPath)
	{
		foreach(var tree in compilation.SyntaxTrees)
			if(SecurityBoundary.PathComparer.Equals(tree.FilePath, fullPath))
				
				return tree;
		
		return null;
	}
	
	// The full path relativePath names under directory, or null when it is not a valid path. A rooted
	// path is returned as is.
	static string? ExactPath(string directory, string relativePath)
	{
		try {
			return Path.GetFullPath(Path.IsPathRooted(relativePath) ? relativePath : Path.Combine(directory, relativePath));
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
			return null;
		}
	}
	
	// The directory of the .csproj projectPath resolves to, or null for an Adhoc project (no file) or a
	// resolution failure. The caller has already resolved the compilation, so this is the cached project.
	string? ProjectDirectory(string projectPath)
	{
		try {
			return workspace.GetProject(projectPath).FilePath is { } csproj ? Path.GetDirectoryName(csproj) : null;
		}
		catch(Exception ex) when(!IsFatal(ex)) {
			return null;
		}
	}
	
	// A suffix must end on a path segment boundary: without one, 'Tool.cs' would silently name
	// 'RoslynMcpTool.cs'.
	static bool HasPathSuffix(string path, string suffix)
	{
		if(suffix.Length == 0 || !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
			
			return false;
		
		return path.Length == suffix.Length
			|| suffix[0] is '/' or '\\'
			|| path[path.Length - suffix.Length - 1] is '/' or '\\'
		;
	}
	
	/// <summary>
	///     True when <paramref name="path"/> is a C# source file. The shared spelling of the
	///     C#-only requirement for tools backed by <see cref="SyntaxTree"/>/<c>SemanticModel</c>,
	///     which is a genuinely different question from "is this tracked by Roslyn" — see
	///     <see cref="WorkspaceTextDocumentInfo"/> for that one (#288).
	/// </summary>
	protected static bool IsCSharpSourcePath(string path) =>
		string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase);
	
	/// <summary>
	///     The options a C# file is parsed with for a syntax check of an edit (#476): its project's,
	///     where the file is a document of one, since a language version or a symbol the project
	///     defines decides what is an error; otherwise as permissively as the parser can. Never a
	///     failure: a workspace that does not resolve leaves the permissive options.
	///     <para>
	///         The document is looked for under the name the call gave, and only then under the
	///         file that name leads to. The name comes first because it is the spelling the
	///         workspace has: a project that compiles a link lists the link, and under a root that
	///         is itself reached through a link (a macOS temporary directory) a resolved path
	///         matches no document at all. The file is the fallback for a link of another name to
	///         a document, which no document is listed under. Under a linked root that fallback
	///         misses too, and the edit is checked with the permissive options.
	///     </para>
	///     <para>
	///         A file can be a document of several projects of the solution, each with symbols of
	///         its own (#605). The document of the project the call settled on is the one asked,
	///         and only where that project has none (a path that names a solution) the first. The
	///         project is known by its path as written: one named through a link is not, and gets
	///         the first document's options.
	///     </para>
	/// </summary>
	protected CSharpParseOptions ParseOptionsOf(string projectPath, string fullPath, string physical)
	{
		if(TryResolveSolution(projectPath, out var solution, out _)) {

			// The project file as the workspace spells it: the argument may be relative to the
			// default workspace's root, or written with the other separator.
			string? named = null;

			try {
				named = Path.GetFullPath(workspace.RootedPath(projectPath));
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) { }

			foreach(var path in (string[]) [fullPath, physical]) {
				CSharpParseOptions? first = null;

				foreach(var documentId in solution.GetDocumentIdsWithFilePath(path)) {
					if(solution.GetDocument(documentId)?.Project is not { ParseOptions: CSharpParseOptions tracked } project)
						continue;

					// Named by its file, or by the directory the file is in.
					if(named is not null && project.FilePath is { } projectFile
						&& (SecurityBoundary.PathComparer.Equals(projectFile, named) || SecurityBoundary.PathComparer.Equals(Path.GetDirectoryName(projectFile), Path.TrimEndingDirectorySeparator(named))))
						return tracked;

					first ??= tracked;
				}

				if(first is not null)
					return first;
			}
		}

		return CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
	}
	
	/// <summary>
	///     Builds a regex for literal pattern matching, with CRLF-agnostic newline handling.
	///     Literal newlines in the pattern match both <c>\n</c> and <c>\r\n</c> in the file content,
	///     preventing silent match failures on Windows files.
	/// </summary>
	/// <param name="matchTimeout">How long one match may run; <see cref="Regex.InfiniteMatchTimeout"/> for no limit.</param>
	/// <param name="engine"><see cref="RegexOptions.NonBacktracking"/>, or <see cref="RegexOptions.None"/> for the backtracking engine.</param>
	protected static Regex BuildLiteralRegex(string pattern, bool caseSensitive, TimeSpan matchTimeout, RegexOptions engine)
	{
		// Split on real newlines before escaping: Regex.Escape renders a newline as \n but a literal
		// backslash-n as \\n, and a post-escape Replace cannot tell the two apart (#292).
		var escaped = string.Join(@"\r?\n", pattern.Split('\n').Select(Regex.Escape));
		var options = engine;
		
		if(!caseSensitive)
			options |= RegexOptions.IgnoreCase;
		
		return new Regex(escaped, options, matchTimeout);
	}
	
	/// <summary>
	///     Compiles a content/value <c>pattern</c> into a <see cref="Regex"/> according to <paramref name="mode"/>:
	///     <see cref="MatchMode.Literal"/> escapes the whole pattern (CRLF-agnostic via <see cref="BuildLiteralRegex"/>),
	///     <see cref="MatchMode.Regex"/> compiles it as-is, and <see cref="MatchMode.Glob"/> lowers <c>*</c>/<c>?</c> to an
	///     anchored simple-glob regex (see <see cref="BuildSimpleGlobRegex"/>). Regex and glob modes may throw
	///     <see cref="ArgumentException"/> on a malformed pattern — callers wrap this call and surface a structured error.
	/// </summary>
	protected static Regex BuildContentRegex(string pattern, MatchMode mode, bool caseSensitive)
		=> BuildContentRegex(pattern, mode, caseSensitive, Regex.InfiniteMatchTimeout, RegexOptions.None)
	;
	
	/// <inheritdoc cref="BuildContentRegex(string, MatchMode, bool)"/>
	/// <param name="matchTimeout">
	///     How long one match may run before it ends in <see cref="RegexMatchTimeoutException"/>, for a
	///     caller whose lines are not source: a backtracking pattern on a line of a megabyte.
	/// </param>
	/// <param name="engine">
	///     <see cref="RegexOptions.NonBacktracking"/> for the engine that matches in linear time and
	///     refuses, with <see cref="NotSupportedException"/>, a pattern that needs backtracking (a
	///     lookaround, a backreference, an atomic group, a conditional); <see cref="RegexOptions.None"/>
	///     for the backtracking engine.
	/// </param>
	/// <remarks>
	///     Never <see cref="RegexOptions.Compiled"/> (#472): the regex is the pattern of one call and
	///     is thrown away with it, and generating a matcher costs 15 to 35 ms that a pass over a whole
	///     repository earns back only for a long alternation, and a pass over one file never.
	/// </remarks>
	protected static Regex BuildContentRegex(string pattern, MatchMode mode, bool caseSensitive, TimeSpan matchTimeout, RegexOptions engine)
	{
		if(mode is MatchMode.Literal)
			
			return BuildLiteralRegex(pattern, caseSensitive, matchTimeout, engine);
		
		var options = engine;
		
		if(!caseSensitive)
			options |= RegexOptions.IgnoreCase;
		
		var effective = mode is MatchMode.Glob ? BuildSimpleGlobRegex(pattern) : pattern;
		
		return new Regex(effective, options, matchTimeout);
	}
	
	/// <summary>
	///     The regex of an edit, which is matched against a whole file and not line by line: as
	///     <see cref="BuildContentRegex(string, MatchMode, bool)"/>, with <c>^</c> and <c>$</c> at the lines
	///     (#645). Without that a pattern tried in a search, where each line is a subject of its own,
	///     matched nothing in an edit, and a glob, which is anchored at both ends, matched only a file of
	///     one line.
	/// </summary>
	protected static Regex BuildEditRegex(string pattern, MatchMode mode, bool caseSensitive)
		=> BuildContentRegex(pattern, mode, caseSensitive, Regex.InfiniteMatchTimeout, RegexOptions.Multiline)
	;
	
	/// <summary>
	///     Lowers a simple content/value glob (<c>*</c> = any characters, <c>?</c> = one character) to an anchored
	///     regex pattern (<c>^…$</c>) — a whole-target match. This is the <em>simple</em> glob dialect: it has no path
	///     segments and <c>**</c> is not special (that is the path dialect, handled by <see cref="GlobMatcher"/> and
	///     the filename-glob tools). All other characters are regex-escaped.
	/// </summary>
	protected static string BuildSimpleGlobRegex(string glob)
		=> "^" + Regex.Escape(glob).Replace(@"\*", ".*").Replace(@"\?", ".") + "$"
	;
	
	/// <summary>
	///     Detects the dominant line ending in <paramref name="fileContent"/> and rewrites every line
	///     ending in <paramref name="replacement"/> to match — CRLF when CRLF endings outnumber bare
	///     LF endings, LF otherwise. Shared by the editing tools so a spliced-in edit never leaves a
	///     file mixed.
	/// </summary>
	protected static string NormalizeLineEndings(string replacement, string fileContent)
	{
		// Symmetric on purpose: MCP clients send LF, but a replacement pasted from a Windows editor
		// carries CRLF, and an LF file must not pick up stray carriage returns either (#268).
		// Collapse to LF first so an already-mixed replacement comes out uniform.
		var crlfCount = 0;
		var lfCount   = 0;
		var lf        = replacement.Replace("\r\n", "\n");
		
		for(var i = 0; i < fileContent.Length; i++) {
			
			if(fileContent[i] != '\n')
				continue;
			
			if(i > 0 && fileContent[i - 1] == '\r')
				crlfCount++;
			else
				lfCount++;
		}
		
		return crlfCount > lfCount
			? lf.Replace("\n", "\r\n")
			: lf
		;
	}
	
	/// <summary>
	///     Normalizes a file path for cross-platform compatibility by converting forward slashes
	///     to the platform directory separator. Agents commonly supply Unix-style paths; this
	///     ensures suffix matching against Roslyn's <see cref="SyntaxTree.FilePath"/> works on Windows.
	/// </summary>
	protected static string NormalizePath(string filePath)
		=> filePath.Replace('/', Path.DirectorySeparatorChar);
	
	/// <summary>
	///     Returns a project-relative path. Falls back to the original absolute path when
	///     relativization fails (e.g. paths on different drives on Windows).
	/// </summary>
	protected static string? TryMakeRelative(string? path, string rootPath)
	{
		if(string.IsNullOrEmpty(path))
			
			return null;
		
		try {
			return Path.GetRelativePath(rootPath, path);
		}
		catch(ArgumentException) {
			
			return path;
		}
	}
	
	// Filters out diagnostics from files outside the project root — prevents external files
	// open in the IDE (e.g. HTML, CSS from unrelated directories) from polluting results.
	// Diagnostics with no file path (global/assembly-level) always pass through. "Under" is the
	// boundary's own test, with the file system's case rule (#391).
	//
	// Known gap (tracked in issue #114): non-C# files physically inside the root (e.g.
	// wwwroot\index.html) pass through.
	protected static bool IsUnderRoot(Diagnostic diagnostic, string rootPath)
	{
		var location = diagnostic.Location;
		
		if(location.Kind == LocationKind.None)
			
			return true;
		
		// ExternalFile / MetadataFile / XmlFile — not project source; exclude them.
		if(location.Kind != LocationKind.SourceFile)
			
			return false;
		
		var filePath = location.SourceTree?.FilePath;
		
		if(string.IsNullOrEmpty(filePath))
			
			return true;
		
		if(SecurityBoundary.IsUnderDirectory(filePath, rootPath))
			
			return true;
		
		// Linux keeps ignoring case here, as before #391: this decides what is reported, not what may be
		// accessed, and on a case-folding mount the root as the user spelled it can differ in case from
		// the paths MSBuild reports. Elsewhere the boundary's own rule already covers that.
		if(!OperatingSystem.IsLinux() || !filePath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
			
			return false;
		
		return filePath.Length == rootPath.Length || filePath[rootPath.Length] is '\\' or '/';
	}
	
	/// <summary>
	///     Resolves a type by CLR metadata name, tolerating cross-assembly ambiguity.
	///     <see cref="Compilation.GetTypeByMetadataName"/> returns null when several referenced
	///     assemblies define the same metadata name — even if all but one are inaccessible — so
	///     this falls back to <see cref="Compilation.GetTypesByMetadataName"/>, preferring the
	///     source assembly, then public metadata types.
	/// </summary>
	protected static INamedTypeSymbol? GetTypeByMetadataNameOrBest(Compilation compilation, string metadataName)
	{
		var direct = compilation.GetTypeByMetadataName(metadataName);
		
		if(direct is not null)
			
			return direct;
		
		var candidates = compilation.GetTypesByMetadataName(metadataName);
		
		if(candidates.IsEmpty)
			
			return null;
		
		return candidates.FirstOrDefault(t => SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, compilation.Assembly))
			?? candidates.FirstOrDefault(t => t.DeclaredAccessibility == Accessibility.Public)
			?? candidates[0];
	}
	
	/// <summary>
	///     The type a <c>containingType</c> argument names: by its metadata name, by a qualified name in
	///     source, or the first type of that simple name, in source or a referenced assembly.
	/// </summary>
	protected static INamedTypeSymbol? FindContainingType(Compilation compilation, string containingType) =>
	GetTypeByMetadataNameOrBest(compilation, containingType)
		?? FindQualifiedType(compilation, containingType)
		?? compilation.GlobalNamespace.Accept(new SimpleNameFinder<INamedTypeSymbol>(containingType))
		// A generic type of a referenced assembly by its qualified name without an arity, or as an
		// answer prints it (System.Collections.Generic.List, List<T>): nothing above reads those.
		?? MetadataTypesNamed(compilation, containingType).FirstOrDefault();
	
	/// <summary>
	///     Resolves a symbol by name from a compilation. When <paramref name="containingType"/> is
	///     provided, searches that type's members. Otherwise tries type-first lookup (metadata name →
	///     SimpleNameFinder) before falling back to AnySymbolFinder for members.
	/// </summary>
	protected static ISymbol? FindSymbol(Compilation compilation, string name, string? containingType)
	{
		(name, containingType) = WithoutRepeatedType(name, containingType);
		
		// The source lookup of a qualified name before SimpleNameFinder, which takes the first type whose
		// display ends with the name: Contoso.Lib.Options for Lib.Options, where Lib.Options exists too.
		if(containingType is not null) {
			
			var type = FindContainingType(compilation, containingType);
			
			// In a type of a referenced assembly also a member it inherits, and its constructors by
			// its own name (#602); a type in source is asked for what it declares, as before.
			// The type found is the first of its name: where it lacks the member, another type of
			// referenced assemblies by that name may have it (Timer.Elapsed).
			return type?.GetMembers(name).FirstOrDefault()
				?? (type is not null && !IsInSource(type)
					? MetadataMembersNamed(type, name).FirstOrDefault() ?? MetadataTypesNamed(compilation, containingType).SelectMany(other => MetadataMembersNamed(other, name)).FirstOrDefault()
					: null);
		}
		
		// The source is walked once for both uses of the qualified name, and only when it is needed.
		ISymbol[]? named = null;
		
		ISymbol[] Named() => named ??= QualifiedMatches(compilation, name);
		
		var typeSymbol = GetTypeByMetadataNameOrBest(compilation, name)
			?? QualifiedType(Named(), name)
			?? compilation.GlobalNamespace.Accept(new SimpleNameFinder<INamedTypeSymbol>(name));
		
		return typeSymbol is not null
			? typeSymbol
			: compilation.GlobalNamespace.Accept(new AnySymbolFinder(name)) ?? ExactFirst(Named(), name, symbol => symbol).FirstOrDefault()
				// A type of a referenced assembly by part of its qualified name, or a member of one
				// named with its type (#602): nothing above reads those.
				?? MetadataNamed(compilation, name).FirstOrDefault()
		;
	}
	
	/// <summary>
	///     The source symbols that answer to a qualified name (<c>Ns.Type.Member</c>, <c>Outer.Inner</c>, a
	///     generic type without its arity), by the rule the project lookup uses (<c>IsNamed</c>). The lookups
	///     above take a type's metadata name, or a simple name: a member named with its type, a nested type and
	///     a generic type were found by the project lookup and then "not found" by the tool (#552), and those are
	///     the names an ambiguity answer hands out to keep a call in the solution it named. Empty for a name
	///     without a qualifier, which the lookups above have already answered. An exact match wins over the
	///     symbols the name is only the end of (<see cref="ExactFirst"/>).
	/// </summary>
	protected static ISymbol[] FindQualified(Compilation compilation, string name) =>
		ExactFirst(QualifiedMatches(compilation, name), name, symbol => symbol);
	
	/// <summary>
	///     The type <see cref="FindQualified"/> finds for a qualified type name, for the lookups that want a
	///     type. Types only before the exact match is preferred: an exact member of the name (a property
	///     <c>Lib.Options</c>) must not push out the type it is not (#552 review).
	/// </summary>
	protected static INamedTypeSymbol? FindQualifiedType(Compilation compilation, string name) =>
		QualifiedType(QualifiedMatches(compilation, name), name);
	
	/// <summary>The type among <paramref name="matches"/> a qualified type name means: types only, then the exact one first.</summary>
	static INamedTypeSymbol? QualifiedType(ISymbol[] matches, string name) =>
		ExactFirst([..matches.OfType<INamedTypeSymbol>()], name, symbol => symbol).FirstOrDefault();
	
	/// <summary>The source symbols <see cref="IsNamed"/> accepts for a qualified name, exact or not; empty for a name without a qualifier.</summary>
	static ISymbol[] QualifiedMatches(Compilation compilation, string name)
	{
		if(WithoutArity(name).LastIndexOf('.') <= 0)
			
			return [];
		
		var finder = new AllSymbolsFinder(SimpleNameOf(name));
		finder.Visit(compilation.Assembly.GlobalNamespace);
		
		return [..finder.Results.Where(symbol => IsNamed(symbol, name))];
	}
	
	/// <summary>
	///     Finds all symbols with <paramref name="symbolName"/> in the compilation. When
	///     <paramref name="containingType"/> is provided, returns the single matching member (or empty
	///     if not found). Otherwise uses <see cref="AllSymbolsFinder"/> to collect every symbol that
	///     matches — prevents silently incomplete results when multiple types share a member name.
	/// </summary>
	protected static ISymbol[] FindSymbols(Compilation compilation, string symbolName, string? containingType)
	{
		(symbolName, containingType) = WithoutRepeatedType(symbolName, containingType);
		
		if(containingType is not null) {
			
			var symbol = FindSymbol(compilation, symbolName, containingType);
			
			return symbol is not null ? [symbol] : [];
		}
		
		var finder = new AllSymbolsFinder(symbolName);
		finder.Visit(compilation.Assembly.GlobalNamespace);
		
		return finder.Results.Count > 0 ? [.. finder.Results] : FindQualified(compilation, symbolName);
	}
	
	/// <summary>
	///     Resolves the symbol at a 1-based line/column in <paramref name="tree"/> — the declared symbol
	///     at the position, or the referenced one. Position resolution pinpoints overloads, locals, and
	///     parameters that name-based lookup cannot distinguish. Works from the compilation (not a
	///     Document), so the result belongs to the same snapshot — required by Renamer — and Adhoc
	///     workspaces are covered. The caller finds the tree with <see cref="FindSyntaxTree"/>, so an
	///     ambiguous filePath is its error to report. Returns null when the tree is null, or the position
	///     or symbol cannot be resolved.
	/// </summary>
	protected static async Task<ISymbol?> FindSymbolAtPosition(Compilation compilation, SyntaxTree? tree, int line, int column, CancellationToken cancellationToken)
	{
		if(tree is null)
			
			return null;
		
		var text     = await tree.GetTextAsync(cancellationToken);
		var position = GetPosition(text, line, column);
		
		if(position < 0)
			
			return null;
		
		var model = compilation.GetSemanticModel(tree);
		var token = (await tree.GetRootAsync(cancellationToken)).FindToken(position);
		
		for(var node = token.Parent; node is not null; node = node.Parent) {
			
			if(model.GetDeclaredSymbol(node, cancellationToken) is { } declared)
				
				return declared;
			
			var info = model.GetSymbolInfo(node, cancellationToken);
			
			if((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is { } referenced)
				
				return referenced;
		}
		
		return null;
	}
	
	/// <summary>
	///     The identifier a symbol name as a caller gives it ends in: <c>made</c> for <c>Type.made</c>,
	///     <c>Evict</c> for <c>Cache&lt;T&gt;.Evict</c> and for <c>void Evict(int key)</c>, <c>Cache</c>
	///     for <c>Cache`1</c>. What an identifier in source is compared with.
	/// </summary>
	protected static string SoughtName(string given)
	{
		var name = given.Trim();
		
		// A leading dot is a name of its own (.ctor), not a qualifier.
		if(name.StartsWith('.'))
			
			return name;
		
		var segments = EnclosingDeclaration.NameSegments(name);
		
		return WithoutArity(segments.Length > 0 ? segments[^1] : SimpleNameOf(name)).TrimStart('@');
	}
	
	/// <summary>
	///     Whether the symbol a position resolved to is the one the call names (#639). A position
	///     resolves to the declaration around it where it is on no name, and the name given is then
	///     all that says whether that declaration was meant. Compared by <paramref name="comparison"/>
	///     with every name the symbol goes by in source: an explicit interface implementation by its
	///     member's name, an accessor by its property's or event's, a constructor or finalizer by its
	///     type's, an indexer by <c>this</c>.
	/// </summary>
	protected static bool AnswersTo(ISymbol symbol, string given, StringComparison comparison)
	{
		// An operator or a conversion has no identifier of its own, and every spelling of one
		// (operator +, op_Addition, implicit operator int) would have to be read: not judged.
		if(symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion })
			
			return true;
		
		var sought = SoughtName(given);
		
		return Names(symbol).Any(name => string.Equals(name, sought, comparison));
		
		static IEnumerable<string> Names(ISymbol symbol)
		{
			yield return symbol.Name;
			
			if(symbol.Name.LastIndexOf('.') is > 0 and var dot)
				yield return symbol.Name[(dot + 1)..];
			
			if(symbol is IPropertySymbol { IsIndexer: true })
				yield return "this";
			
			if(symbol is not IMethodSymbol method)
				yield break;
			
			if(method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor)
				yield return method.ContainingType.Name;
			
			if(method.AssociatedSymbol is { } owner)
				foreach(var name in Names(owner))
					yield return name;
		}
	}
	
	/// <summary>
	///     What to say when a position resolved to another symbol than the one the call names, or null
	///     when it is that symbol (<see cref="AnswersTo"/>): what the position resolved to, and the
	///     three lines of the file nearest to it that hold the name, since a line number from before
	///     an edit is the usual cause. Ends with a space, for the caller's own last sentence.
	/// </summary>
	protected static async Task<string?> PositionMismatchAsync(ISymbol symbol, string given, SyntaxTree tree, int line, int column, CancellationToken cancellationToken)
	{
		if(AnswersTo(symbol, given, StringComparison.Ordinal))
			
			return null;
		
		var sought = SoughtName(given);
		var root   = await tree.GetRootAsync(cancellationToken);
		var text   = await tree.GetTextAsync(cancellationToken);
		var exact  = new SortedSet<int>();
		var loose  = new SortedSet<int>();
		
		foreach(var token in root.DescendantTokens()) {
			
			if(!token.IsKind(SyntaxKind.IdentifierToken) || !string.Equals(token.ValueText, sought, StringComparison.OrdinalIgnoreCase))
				continue;
			
			(token.ValueText == sought ? exact : loose).Add(text.Lines.GetLineFromPosition(token.SpanStart).LineNumber + 1);
		}
		
		// A name in another case is the symbol's own name mistyped only where the file holds no
		// identifier of the spelling given: a field 'count' beside its property 'Count' is another
		// symbol, and a stale line inside the property must not rename it for the field.
		if(exact.Count == 0 && AnswersTo(symbol, given, StringComparison.OrdinalIgnoreCase))
			
			return null;
		
		var held = exact.Count > 0 ? exact : loose;
		
		var nearest = held.OrderBy(holding => Math.Abs(holding - line)).Take(3).Order();
		
		return $"The position {line}:{column} resolves to '{symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}', not to '{sought}'. " +
			(held.Count > 0
				? $"In that file '{sought}' is on line {string.Join(", ", nearest)}; a line number from before an edit may have moved. "
				: $"That file holds no identifier '{sought}'. ");
	}
	
	/// <summary>Formats one ambiguous-symbol candidate as "kind Display — file:line".</summary>
	protected static string FormatSymbolCandidate(ISymbol symbol, string rootPath)
	{
		var span = symbol.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan();
		var file = span?.Path is { Length: > 0 } p ? TryMakeRelative(p, rootPath) ?? p : "?";
		var line = span is { } s ? s.StartLinePosition.Line + 1 : 0;
		
		return $"{symbol.Kind.ToString().ToLowerInvariant()} {symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} — {file}:{line}";
	}
	
	/// <summary>
	///     Builds the structured ambiguous-name failure: candidate list with the exact
	///     containingType / filePath+line values the agent needs for a self-recovering retry.
	///     This is the default ambiguity response — elicitation only runs when enabled via
	///     --elicit / ROSLYNMCP_ELICIT (see <see cref="ServerArgs.Elicit"/>) or a project-local
	///     config file (see <see cref="ProjectConfig.EffectiveElicit"/>).
	/// </summary>
	protected static AmbiguousSymbolResult AmbiguousSymbolError(ISymbol[] candidates, string symbolName, string rootPath)
	{
		var items = candidates.Select(s => {
			
			var span = s.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan();
			var file = span?.Path is { Length: > 0 } p ? TryMakeRelative(p, rootPath) ?? p : null;
			
			// Qualified, so that a candidate can be told from one of the same name in another namespace
			// without leaving the solution the call named (#552): a project path would.
			return new SymbolCandidate(
				s.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
				s.Kind.ToString().ToLowerInvariant(),
				s.ContainingType?.ToDisplayString(QualifiedName),
				file,
				span is { } sp ? sp.StartLinePosition.Line + 1 : 0) {
				
				// A constructor is looked up by its type (containingType), not by Ns.Type.Type, which no
				// lookup reads as a constructor: the name would lead to "not found".
				QualifiedName = s is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ? null : s.ToDisplayString(QualifiedName),
			};
		}).ToArray();
		
		return new AmbiguousSymbolResult(
			$"{candidates.Length} symbols match '{symbolName}'.",
			items,
			"Pick the intended symbol and re-call with its containingType (or filePath + line to pinpoint an overload, local, or parameter). " +
			"If the user's intent is not clear from the conversation, ask them which candidate they meant.");
	}
	
	/// <summary>
	///     Resolves an ambiguous name to one symbol by asking the user through MCP elicitation
	///     (single-select form). Returns null when the client lacks elicitation support, the user
	///     declined, or the answer did not resolve — callers then fail with the candidate list so
	///     the agent can retry with containingType or filePath+line. Elicitation-based
	///     disambiguation follows darylmcd/Roslyn-Backed-MCP's UX (no code reused).
	/// </summary>
	protected static async Task<ISymbol?> TryElicitSymbolChoice(McpServer server, ISymbol[] candidates, string symbolName, string rootPath, CancellationToken cancellationToken)
	{
		if(server.ClientCapabilities?.Elicitation is null)
			
			return null;
		
		// Const values must be unique — display strings can collide (e.g. partial types), so the
		// 1-based index is the round-tripped value and the display string is only the title.
		var options = candidates
			.Select((s, i) => new ElicitRequestParams.EnumSchemaOption {
				Const = $"{i + 1}",
				Title = FormatSymbolCandidate(s, rootPath),
			})
			.ToList();
		
		ElicitResult result;
		
		try {
			result = await server.ElicitAsync(
				new ElicitRequestParams {
					Message         = $"Multiple symbols match '{symbolName}'. Which one should be used?",
					RequestedSchema = new ElicitRequestParams.RequestSchema {
						Properties = { ["symbol"] = new ElicitRequestParams.TitledSingleSelectEnumSchema { OneOf = options } },
						Required   = ["symbol"],
					},
				},
				cancellationToken);
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			// A client that advertises elicitation but fails the request must not break the tool —
			// fall through to the candidate-list failure path.
			return null;
		}
		
		if(!result.IsAccepted || result.Content is not { } content || !content.TryGetValue("symbol", out var chosen))
			
			return null;
		
		return int.TryParse(chosen.GetString(), out var index) && index >= 1 && index <= candidates.Length
			? candidates[index - 1]
			: null;
	}
	
	/// <summary>
	///     Returns a canonical "symbol not found" <see cref="ErrorResult"/> with standardized hint text.
	///     Callers must pass this to <c>scope.Failed("symbol not found", ...)</c> — the analyzer
	///     requires the scope terminal to appear directly at the return site.
	/// </summary>
	protected ErrorResult SymbolNotFoundError(string symbolName, string projectPath) => SymbolNotFoundError(symbolName, projectPath, typesOnly: false);

	/// <summary>
	///     Whether an answer is <see cref="SymbolNotFoundError(string, string)"/>: the one
	///     failure after which a tool may look for the name by other means (#672), unlike a name that
	///     several projects declare.
	/// </summary>
	protected static bool IsSymbolNotFound(ToolResult answer) => answer is ErrorResult { NoSuchSymbol: true };
	
	/// <summary>
	///     <see cref="SymbolNotFoundError(string, string)"/> for a lookup that may be after a type alone
	///     (<paramref name="typesOnly"/>): the names it offers are then types, since a member's name
	///     sends a tool that takes a type nowhere.
	/// </summary>
	protected ErrorResult SymbolNotFoundError(string symbolName, string projectPath, bool typesOnly)
	{
		var near = NearMatchesIn(projectPath, symbolName, typesOnly);
		
		return new(
			$"Symbol '{symbolName}' not found.",
			WithLoadProblem((near is null ? "" : DidYouMeanHint) + SymbolNotFoundHint, projectPath)) {
			
			DidYouMean   = near,
			NoSuchSymbol = true,
		};
	}
	
	/// <summary>
	///     The "type not found" <see cref="ErrorResult"/> of the tools that take a type by name. Like
	///     <see cref="SymbolNotFoundError"/>, it says when the workspace loaded badly (#447).
	/// </summary>
	protected ErrorResult TypeNotFoundError(string typeName, string projectPath)
	{
		var near = NearMatchesIn(projectPath, typeName, typesOnly: true);
		
		return new(
			$"Type '{typeName}' not found in the project.",
			near is null ? LoadProblemHint(projectPath) : WithLoadProblem(DidYouMeanHint.TrimEnd(), projectPath)) {
			
			DidYouMean = near,
		};
	}
	
	/// <summary>
	///     Says on an answer that found something that it may not have found everything (#550): the
	///     references, callers and implementations of a symbol, a type's derived types, the unused symbols,
	///     and a rename or signature change. A project that failed its design-time build is held without
	///     the references it lost, so its uses of a symbol are not found, and nothing said so: a reference
	///     search answered nine of eleven uses with no caution, while <c>roslyn_check_drift</c> called the
	///     same workspace unhealthy. <see cref="LoadProblemHint"/> covers only the "not found" answers.
	///     <para>
	///         Not narrowed to the projects the searched one is built from, as that hint is: a project that
	///         lost its reference to the symbol's project is not seen to depend on it at all, which is the
	///         case to warn about. Every unhealthy project of the workspace counts; in a solution set that is
	///         the solution the call landed in, not the others. A preview says what it means for the change:
	///         those projects' uses are not in the diff and stay as they are. Never throws.
	///     </para>
	///     <para>
	///         A paged answer takes the text into its page shape (#550 review), so that a later page cut from
	///         the kept result says it too: a kept result stands only while the workspace has not changed, and
	///         with it its health. <see cref="NoteIncompleteLoad"/> is for the answers that are not paged.
	///     </para>
	/// </summary>
	protected string? IncompleteLoadCaution(string projectPath, bool changes = false) =>
		// Not for a missing import alone (#707): such a project has its references, so its uses
		// of a symbol are found.
		TryGetHealth(projectPath) is not { IsHealthy: false, OnlyMissingImports: false } health
			? null
			: changes
				? $"This change is computed from a workspace that {health.Problem}. Uses of the symbol in those projects are not in the diff and stay unchanged; fix the load first (roslyn_check_drift shows it), then preview again."
				: $"Results may be incomplete: the workspace {health.Problem}. Results from those projects may be missing or wrong, also where a project lost its reference to the symbol's own."
	;
	
	/// <summary><see cref="IncompleteLoadCaution"/> as a caution of the call, for an answer that is not paged.</summary>
	protected void NoteIncompleteLoad(string projectPath, bool changes = false)
	{
		if(IncompleteLoadCaution(projectPath, changes) is { } caution)
			activeScope.Value?.AddCaution(caution);
	}
	
	/// <summary>Two cautions as one, either of them absent.</summary>
	protected static string? JoinCautions(string? first, string? second) =>
		first is null ? second : second is null ? first : $"{first} {second}";
	
	/// <summary><paramref name="hint"/>, followed by <see cref="LoadProblemHint"/> when there is one.</summary>
	protected string WithLoadProblem(string hint, string projectPath) =>
		LoadProblemHint(projectPath) is { } problem ? $"{hint} {problem}" : hint
	;
	
	/// <summary>
	///     What to tell an agent whose name was not found while the workspace is unhealthy for the
	///     project asked about, or <see langword="null"/> when it is healthy (#447). A project that
	///     loaded without its references has none of their types, and "not found" alone cannot be told
	///     from a misspelled name: an agent got seven such answers in a row and gave up on the tool.
	///     <para>
	///         Narrowed like the diagnostics hint (<see cref="WorkspaceHealth.Covering"/>): a project
	///         path counts what that project is built from, a solution path every project, since the
	///         name may have been any project's to declare. The solution is peeked, so the hint never
	///         runs a reload. Never throws: it is colour on an answer the caller already has.
	///     </para>
	/// </summary>
	protected string? LoadProblemHint(string projectPath)
	{
		if(TryGetHealth(projectPath) is not { IsHealthy: false } health)
			
			return null;
		
		try {
			
			var (path, kind) = workspace.Resolve(projectPath);
			var solution     = workspace.PeekSolution(projectPath);
			
			// A path that is no project of the solution keeps the whole of it: narrowing to nothing
			// would call an unhealthy workspace healthy.
			if(kind != ResolutionKind.Solution && solution.Projects.Any(project => project.FilePath is { } file && SecurityBoundary.PathComparer.Equals(file, path)))
				health = health.Covering(solution, [path]);
		}
		catch {
			
			return null;
		}
		
		if(health.IsHealthy)
			
			return null;
		
		return health.OnlyNeedsRestore
			? $"The workspace {health.Problem}. A name from a package or a framework assembly is not found for that "
				+ "reason, whether or not it is spelled right: restore, then ask again."
			: health.OnlyMissingImports
			? $"The workspace {health.Problem}. A name that the missing file would bring in (a package it references, a symbol it defines) "
				+ "may be missing for that reason, and not because it is wrong."
			: $"The workspace {health.Problem}. A name from a referenced assembly or project may be missing for that "
				+ "reason, and not because it is wrong. roslyn_check_drift shows the state of the load; "
				+ "roslyn_reload loads the workspace afresh when it does not recover by itself, and a failure of the "
				+ "project file itself has to be fixed there: no reload repairs it.";
	}
	
	/// <summary>
	///     Detects a VS Code Copilot chat symbol-reference prefix ("sym:" or "#sym:") that chat
	///     serialization prepends to backtick-quoted terms. Returns true when the prefix is
	///     present; <paramref name="stripped"/> is the trimmed remainder — possibly empty when
	///     the chat pipeline truncated the reference to the bare prefix.
	/// </summary>
	protected static bool HasChatSymbolRefPrefix(string value, out string stripped)
	{
		var trimmed = value.TrimStart();
		
		var rest =
			  trimmed.StartsWith("#sym:", StringComparison.Ordinal) ? trimmed["#sym:".Length..]
			: trimmed.StartsWith("sym:",  StringComparison.Ordinal) ? trimmed["sym:".Length..]
			: null
		;
		
		if(rest is null) {
			
			stripped = value;
			return false;
		}
		
		stripped = rest.Trim();
		return true;
	}
	
	/// <summary>
	///     Guard for symbol/type/method name arguments: strips a chat symbol-reference prefix in
	///     place — identifiers can never contain ':', so the prefix is unambiguous chat noise.
	///     Returns false with a populated <paramref name="error"/> when only the bare prefix
	///     arrived (the name was truncated upstream), so the agent re-sends the plain name.
	///     Call after BeginTool so the log keeps the original value.
	/// </summary>
	protected static bool TryStripChatSymbolRef(ref string value, out ErrorResult? error)
	{
		error = null;
		
		if(!HasChatSymbolRefPrefix(value, out var stripped))
			
			return true;
		
		if(stripped.Length == 0) {
			
			error = new ErrorResult(
				"The argument was a VS Code chat symbol reference whose name was lost ('sym:').",
				"Re-send the plain symbol name without the 'sym:' prefix.");
			
			return false;
		}
		
		value = stripped;
		return true;
	}
	
	/// <summary>
	///     Null-tolerant companion for optional name arguments (e.g. containingType). A separate
	///     name, not an overload — nullable annotations are erased from CLR signatures, so
	///     'ref string' and 'ref string?' overloads would collide (CS0111).
	/// </summary>
	protected static bool TryStripChatSymbolRefOptional(ref string? value, out ErrorResult? error)
	{
		error = null;
		
		if(value is null)
			
			return true;
		
		var name = value;
		var ok   = TryStripChatSymbolRef(ref name, out error);
		
		value = name;
		return ok;
	}
	
	/// <summary>Caution for a search that only matched after stripping a chat symbol-reference prefix.</summary>
	protected static string ChatRefFallbackCaution(string original, string stripped) =>
		$"No matches for '{original}'; interpreted it as a VS Code chat symbol reference and searched '{stripped}' instead.";
	
	/// <summary>Hint for a zero-match search whose pattern was a bare chat-reference prefix (name truncated upstream).</summary>
	protected const string ChatRefTruncatedHint =
		"0 matches. If this was a VS Code chat symbol reference whose name was truncated to 'sym:', re-send the plain symbol name.";
	
	/// <summary>Hint for a zero-match search where the verbatim pattern and its chat-reference-stripped form both found nothing.</summary>
	protected static string ChatRefBothTriedHint(string original, string stripped) =>
		$"0 matches for '{original}' (also tried '{stripped}' in case the pattern was a VS Code chat symbol reference).";
	
	/// <summary>Joins two optional caution strings with a space, skipping null/empty; null when both are absent.</summary>
	protected static string? ComposeCautions(string? first, string? second)
	{
		if(string.IsNullOrEmpty(first))
			
			return string.IsNullOrEmpty(second) ? null : second;
		
		return string.IsNullOrEmpty(second) ? first : $"{first} {second}";
	}
	
	/// <summary>Joins three optional caution strings with a space, skipping null/empty; null when all are absent.</summary>
	protected static string? ComposeCautions(string? first, string? second, string? third) =>
		ComposeCautions(ComposeCautions(first, second), third);
	
	/// <summary>
	///     Saves pre- and post-change backup snapshots, returning the pre-change token on success
	///     or a populated <see cref="ErrorResult"/> on failure. Pass <paramref name="skipPre"/>=true
	///     for new files (no existing content to snapshot). Pass <paramref name="fileState"/> to
	///     customize the "file was not {state}" phrase in the error message.
	/// </summary>
	protected static async Task<(string? PreToken, ErrorResult? Error)> SaveBackupsAsync(
		BackupStore backups, string fullPath, string projectPath, string toolName,
		byte[] postBytes, bool skipPre = false, string fileState = "modified")
	{
		string? preToken = null;
		var    preSaved = false;
		// Whether the pre phase is behind the call, saved or skipped: a failure after it is the
		// post snapshot's, also for a new file, which has no pre snapshot to save.
		var    preDone  = skipPre;
		
		try {
			
			if(!skipPre) {
				
				preToken = await backups.SavePreAsync(fullPath, projectPath, toolName);
				preSaved = preToken is not null;
				preDone  = true;
			}
			
			await backups.SavePostAsync(fullPath, projectPath, toolName, postBytes);
			
			return (preToken, null);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			var phase = preDone ? "post" : "pre";
			var hint  = preSaved
				? "Resolve the issue and retry. The pre-change snapshot that was saved is not needed since the file was not touched."
				: "Resolve the issue (disk space or permissions) and retry.";
			
			return (null, new ErrorResult(
				$"Write aborted — could not save {phase}-change backup: {ex.Message}. The file was not {fileState}.",
				hint));
		}
	}
	
	/// <summary>
	///     Formats a symbol's display name: fully qualified for types, ContainingType.Name for members.
	/// </summary>
	protected static string FormatSymbolName(ISymbol symbol)
	{
		if(symbol is INamedTypeSymbol)
			
			return symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
		
		var ct = symbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
		
		return ct is not null ? $"{ct}.{symbol.Name}" : symbol.Name;
	}
	
	protected static int GetPosition(SourceText text, int line, int column)
	{
		if(line < 1 || line > text.Lines.Count || column < 1)
			
			return -1;
		
		var lineSpan = text.Lines[line - 1];
		
		return lineSpan.Start + Math.Min(column - 1, lineSpan.Span.Length);
	}
}

internal sealed record PaginatedResult<T>(
	T[]    Items,
	int    Total,
	int    Skip,
	int    Take,
	string? PageToken,
	bool    HasMore
);
