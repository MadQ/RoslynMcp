using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RoslynMcp.LogViewer;

using RoslynMcp;

/// <summary>
///     Tails one or more RoslynMcp log files and yields parsed entries as they are appended.
///     Opens files with FileShare.ReadWrite so the MCP server can keep writing.
///     In file mode, replays the last <c>tailLines</c> lines then switches to live tail.
///     In directory-watch mode, tails ALL matching files simultaneously — including files that
///     appear after startup — merge-sorting each existing file's backlog by timestamp before
///     switching to live arrival-order streaming. Files created after startup are always live.
/// </summary>
static class LogTailerDefaults
{
	// Default per-file backlog lines replayed on connection. Matches the prior hardcoded value
	// so default behaviour is unchanged; override via the ?tail= query string on /logs/stream.
	public const int DefaultTail = 200;
}

sealed class LogTailer
{
	readonly string? logPath;
	readonly string? watchDir;
	readonly string? watchPattern;
	readonly int     tailLines;
	
	// File mode — tail a specific log file.
	public LogTailer(string logPath)
		: this(logPath, LogTailerDefaults.DefaultTail) { }

	public LogTailer(string logPath, int tailLines)
		: this(logPath, tailLines, null, null) { }

	// Directory-watch mode — tails ALL currently matching files simultaneously and picks up
	// new files as they appear (i.e. when new RoslynMcp process starts).
	public LogTailer(string watchDir, string watchPattern)
		: this(null, LogTailerDefaults.DefaultTail, watchDir, watchPattern) { }
	
	public LogTailer(string watchDir, string watchPattern, int tailLines)
		: this(null, tailLines, watchDir, watchPattern) { }
	
	LogTailer(string? logPath, int tailLines, string? watchDir, string? watchPattern)
	{
		this.logPath      = logPath;
		this.tailLines    = tailLines;
		// Full, so that a path from the watcher and one from a listing are the same text.
		this.watchDir     = watchDir is null ? null : Path.GetFullPath(watchDir);
		this.watchPattern = watchPattern;
	}
	
	public async IAsyncEnumerable<LogEntry> TailAsync([EnumeratorCancellation] CancellationToken ct)
	{
		if(watchDir is not null) {

			// The tailers of the files run by themselves, so they are told when the caller is done: a page
			// that went away in the middle of a write ends the enumeration and cancels nothing.
			using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

			try {

				await foreach(var entry in TailDirectoryAsync(stop.Token))
					yield return entry;
			}
			finally {
				stop.Cancel();
			}

			yield break;
		}

		// ── File mode ─────────────────────────────────────────────────────────

		var path = Path.GetFullPath(logPath!);
		
		await WaitForFileAsync(path, ct);
		
		var signal = new WakeSignal();
		
		// Watching before the file is read, so nothing written in between goes unnoticed.
		using var watcher = TryWatch(
			Path.GetDirectoryName(path)!,
			Path.GetFileName(path),
			_ => signal.Set(),
			signal.Set
		);
		using var poll = new Timer(_ => signal.Set(), null, PollInterval, PollInterval);
		
		await foreach(var entry in TailFileAsync(path, signal, null, ct))
			yield return entry;
	}

	/// <summary>
	///     Replays the last <c>tailLines</c> lines of a file, then yields what is appended to it. At the
	///     end of the file it waits for <paramref name="signal"/>; whoever owns the signal sets it when the
	///     file may have changed, too often rather than too seldom: a wake with nothing to read is cheap.
	/// </summary>
	/// <param name="onBacklogDone">Called once, between the replayed lines and the live ones.</param>
	async IAsyncEnumerable<LogEntry> TailFileAsync(
		string path,
		WakeSignal signal,
		Action? onBacklogDone,
		[EnumeratorCancellation] CancellationToken ct)
	{
		FileStream?   stream = null;
		StreamReader? reader = null;
		
		void OpenStreamAndReader()
		{
			var newStream = new FileStream(
				path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete
			);
			
			var newReader = new StreamReader(
				newStream,
				Encoding.UTF8,
				detectEncodingFromByteOrderMarks: false,
				leaveOpen: true
			);
			
			reader?.Dispose();
			stream?.Dispose();
			
			stream = newStream;
			reader = newReader;
		}
		
		// Under RoslynMcp's rotation strategy the open stream points at the renamed old file, and the path
		// leads to a new, shorter one. The length is read from an opened file and not from FileInfo, which
		// on Windows gives a symbolic link's own length, 0: a linked log would count as rotated forever.
		bool ReopenIfRotated()
		{
			try {
				
				using(var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
					if(RandomAccess.GetLength(handle) >= stream!.Position)
						
						return false;
				
				OpenStreamAndReader();
				
				return true;
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				
				// Gone or inaccessible for a moment, as during a rotation: the next wake looks again.
				return false;
			}
		}
		
		try {
			
			OpenStreamAndReader();
			
			// Replay last N lines from history, then tail live from EOF.
			foreach(var entry in ReadLastLines(stream!, reader!, tailLines, ct))
				yield return entry;

			onBacklogDone?.Invoke();

			while(!ct.IsCancellationRequested) {
				
				string? line = null;
				
				try {
					line = await reader!.ReadLineAsync(ct).ConfigureAwait(false);
				}
				catch(IOException) {
					// The next wake tries again.
				}
				
				if(line is not null) {
					
					yield return Parse(line);
					continue;
				}
				
				if(ReopenIfRotated())
					continue;
				
				// No new data — wait until the file may have changed, then loop to read.
				try {
					await signal.WaitAsync(ct).ConfigureAwait(false);
				}
				catch(OperationCanceledException) {
					yield break;
				}
			}
		}
		finally {
			
			reader?.Dispose();
			stream?.Dispose();
		}
	}
	
	// ── Private ──────────────────────────────────────────────────────────────
	
	// Soft deadline for the initial-load timestamp merge. If an existing file's backlog read
	// hasn't completed by this cutoff, its remaining entries fall through to live streaming
	// rather than blocking the viewer. In practice local log-file reads complete in well
	// under 1s; 5s is a generous ceiling for pathological cases (slow disk, many files).
	static readonly TimeSpan BacklogMergeDeadline = TimeSpan.FromSeconds(5);

	// How often every tailed file is looked at without a file event. Events are only the fast path: a
	// watcher loses some when its buffer overflows and may not start at all, and a log whose last event
	// was lost would otherwise stay stale until its server writes again (#410).
	static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

	// Starts one TailFileAsync per matching file. One watcher on the directory serves them all: a
	// watcher per file is an inotify instance each on Linux, of which a user has 128 by default, and on
	// Windows every one of them is sent the events of every file (#410).
	//
	// Each EXISTING file's backlog entries are buffered and merge-sorted by timestamp before
	// yielding, so initial load is chronological across files rather than whichever tailer's
	// scheduler slot landed first. After the merge, all tailers switch to arrival-order
	// streaming via a shared live channel. Files CREATED post-startup (via the dir watcher)
	// are treated as live from the start — they post-date the merged backlog.
	async IAsyncEnumerable<LogEntry> TailDirectoryAsync(
		[EnumeratorCancellation] CancellationToken ct)
	{
		if(!Directory.Exists(watchDir))
			Directory.CreateDirectory(watchDir!);

		var liveChannel = Channel.CreateUnbounded<LogEntry>(
			new UnboundedChannelOptions { SingleReader = true }
		);

		// The signal of every file that is tailed. Also the guard against tailing a file twice: the
		// watcher, the timer and the first listing can all come upon the same one.
		var signals     = new Dictionary<string, WakeSignal>(StringComparer.OrdinalIgnoreCase);
		var signalsLock = new object();

		// Per-existing-file backlog buffers. Each file tailer is the sole writer to its own
		// buffer; the lock protects the narrow race between a late writer and the main-thread
		// snapshot at merge time (relevant only when the BacklogMergeDeadline fires).
		var backlogBuffers      = new Dictionary<string, List<LogEntry>>(StringComparer.OrdinalIgnoreCase);
		var pendingBacklogCount = 0;
		var backlogCompleteTcs  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var mergingStarted      = false;

		// Wakes the tailer of a file, or starts one for a file that has none.
		void WakeOrStart(string path, bool isExistingAtStartup)
		{
			WakeSignal? signal;

			lock(signalsLock) {

				if(signals.TryGetValue(path, out signal)) {

					signal.Set();

					return;
				}

				signals[path] = signal = new WakeSignal();
			}

			List<LogEntry>? buffer = null;

			if(isExistingAtStartup) {

				buffer = [];
				backlogBuffers[path] = buffer;
			}

			// Start with backlog-done=true for new files — they have no historical phase
			// relative to the viewer's startup, so every entry is live.
			var backlogDoneLocal = !isExistingAtStartup;
			var deliveredAny     = false;

			void FinishBacklog()
			{
				if(backlogDoneLocal)

					return;

				backlogDoneLocal = true;

				if(Interlocked.Decrement(ref pendingBacklogCount) == 0)
					backlogCompleteTcs.TrySetResult();
			}

			// Fire-and-forget per-file task. CancellationToken.None for the Task itself —
			// the CT is threaded into TailFileAsync so tailers stop when it fires.
			_ = Task.Run(async () => {

				try {

					await foreach(var entry in TailFileAsync(path, signal, FinishBacklog, ct)) {

						deliveredAny = true;

						var buffered = false;

						if(!backlogDoneLocal && buffer is not null) {

							lock(buffer) {

								if(!Volatile.Read(ref mergingStarted)) {

									buffer.Add(entry);
									buffered = true;
								}
							}
						}

						if(!buffered)
							await liveChannel.Writer.WriteAsync(entry, ct).ConfigureAwait(false);
					}
				}
				catch(OperationCanceledException) { }
				catch(Exception) {

					// Non-fatal: the file may be deleted or locked. Forgotten, so the next look at the
					// directory tries it again; not once it has shown entries, which would come twice.
					if(!deliveredAny)
						lock(signalsLock)
							signals.Remove(path);
				}
				finally {

					// Also for a file that could not be read: the merge below waits for every file.
					FinishBacklog();
				}
			}, CancellationToken.None);
		}

		// Set once the files of the first listing are started. An event before that is passed over: it
		// would start one of them as a new file, outside the merge.
		var listed = false;

		void OnFileEvent(string path)
		{
			if(Volatile.Read(ref listed) && !ct.IsCancellationRequested)
				WakeOrStart(path, isExistingAtStartup: false);
		}

		void LookAtAll()
		{
			foreach(var file in DiscoverAll())
				OnFileEvent(file);
		}

		using var dirWatcher = TryWatch(watchDir!, watchPattern!, OnFileEvent, LookAtAll);

		// Snapshot the existing-file set and seed the backlog counter before starting any
		// tailers, so the TCS completion decrement can't fire before we know the target.
		var existing = DiscoverAll();
		pendingBacklogCount = existing.Length;

		if(pendingBacklogCount == 0) {

			backlogCompleteTcs.TrySetResult();
			Console.Error.WriteLine($"No matching log found in {watchDir} — waiting for a server to start...");
		}

		foreach(var file in existing)
			WakeOrStart(file, isExistingAtStartup: true);

		Volatile.Write(ref listed, true);

		// The first look is at once, for what happened while the events were passed over.
		using var poll = new Timer(_ => LookAtAll(), null, TimeSpan.Zero, PollInterval);

		// Wait for all existing files' backlogs to drain, with a soft deadline.
		await Task.WhenAny(backlogCompleteTcs.Task, Task.Delay(BacklogMergeDeadline, ct)).ConfigureAwait(false);

		// Flip the flag BEFORE snapshotting — any entry a tailer tries to buffer after this
		// point will hit the lock, observe mergingStarted=true, and route to the live channel.
		Volatile.Write(ref mergingStarted, true);

		var snapshots = new List<List<LogEntry>>(backlogBuffers.Count);

		foreach(var buf in backlogBuffers.Values) {

			lock(buf)
				snapshots.Add([..buf]);
		}

		// Timestamp-ordered merge. Empty-timestamp entries (parse failures) sort to the top
		// but preserve within-file order via the (fileIdx, lineIdx) tiebreaker.
		var merged = snapshots
			.SelectMany((buf, fileIdx) => buf.Select((entry, lineIdx) => (entry, fileIdx, lineIdx)))
			.OrderBy(t => t.entry.Timestamp, StringComparer.Ordinal)
			.ThenBy(t => t.fileIdx)
			.ThenBy(t => t.lineIdx)
			.Select(t => t.entry);

		foreach(var entry in merged)
			yield return entry;

		// After the merge, everything flows through the live channel in arrival order.
		await foreach(var entry in liveChannel.Reader.ReadAllAsync(ct))
			yield return entry;
	}
	
	/// <summary>Returns all files matching the watch pattern, ordered oldest-modified first.</summary>
	string[] DiscoverAll()
	{
		if(watchDir is null || watchPattern is null || !Directory.Exists(watchDir))
			
			return [];
		
		try {
			
			// Listed here and not when the caller enumerates, where a failure would pass this catch.
			return Directory
				.EnumerateFiles(watchDir, watchPattern)
				.OrderBy(File.GetLastWriteTimeUtc)
				.ToArray()
			;
		}
		catch {
			return [];
		}
	}
	
	/// <summary>
	///     Returns the last <paramref name="count"/> lines from the file using a ring buffer,
	///     keeping memory bounded to <paramref name="count"/> strings regardless of file size.
	///     Leaves the stream positioned at EOF for live tailing.
	/// </summary>
	static IEnumerable<LogEntry> ReadLastLines(FileStream stream, StreamReader reader, int count, CancellationToken ct)
	{
		stream.Seek(0, SeekOrigin.Begin);
		reader.DiscardBufferedData();
		
		if(count <= 0)
			yield break;
		
		// Ring buffer — evicts the oldest entry once full, so memory is bounded by `count`.
		var ring     = new string[count]
		;
		var ringHead = 0;
		var ringSize = 0;
		
		string? line;
		
		while((line = reader.ReadLine()) is not null) {
			
			ct.ThrowIfCancellationRequested();
			ring[ringHead] = line;
			ringHead       = (ringHead + 1) % count;
			
			if(ringSize < count)
				ringSize++;
		}
		
		// stream/reader are now at EOF — ready for live tail without a seek.
		var start = ringSize < count
			? 0
			: ringHead
		;
		
		for(var i = 0; i < ringSize; i++)
			yield return Parse(ring[(start + i) % count]);
	}
	
	/// <summary>
	///     Watches the files of a directory that match <paramref name="filter"/>. Null when the watcher does
	///     not start (on Linux, the user's inotify instances are used up), which is said on stderr: the
	///     caller's timer then finds every change, only later.
	/// </summary>
	/// <param name="onChange">Given the full path of a file that was created or written.</param>
	/// <param name="onLost">Called when events were lost, so any file may have changed.</param>
	static FileSystemWatcher? TryWatch(string dir, string filter, Action<string> onChange, Action onLost)
	{
		FileSystemWatcher? watcher = null;
		
		try {
			
			watcher = new FileSystemWatcher(dir, filter) {
				
				NotifyFilter          = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
				IncludeSubdirectories = false,
				// The largest there is: on Windows the filter is applied after the buffer, so every
				// file of the directory takes up room in it.
				InternalBufferSize    = 64 * 1024
			};
			
			watcher.Changed += (_, e) => onChange(e.FullPath);
			watcher.Created += (_, e) => onChange(e.FullPath);
			watcher.Error   += (_, _) => onLost();
			
			watcher.EnableRaisingEvents = true;
			
			return watcher;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException) {
			
			watcher?.Dispose();
			Console.Error.WriteLine($"File events are not available for {dir} ({ex.Message}) — looking every {PollInterval.TotalSeconds:0} s instead.");
			
			return null;
		}
	}

	/// <summary>
	///     Wakes the one tailer that waits on it. Set from watcher callbacks and timers, on several threads
	///     at once: sets that come before the tailer looks count as one, and none is lost. Not disposable,
	///     since a callback that is still running when the tailer ends would meet a disposed semaphore, and
	///     an exception on a watcher's thread ends the process.
	/// </summary>
	sealed class WakeSignal
	{
		readonly SemaphoreSlim semaphore = new(0, 1);
		
		public void Set()
		{
			try {
				semaphore.Release();
			}
			catch(SemaphoreFullException) {
				// Already set, and not seen yet.
			}
		}
		
		public Task WaitAsync(CancellationToken ct) => semaphore.WaitAsync(ct);
	}
	
	/// <summary>Waits until the log file exists.</summary>
	static async Task WaitForFileAsync(string logPath, CancellationToken ct)
	{
		if(File.Exists(logPath))
			
			return;
		
		Console.Error.WriteLine($"Log file not found — waiting: {logPath}");
		
		while(!File.Exists(logPath))
			await Task.Delay(500, ct).ConfigureAwait(false);
	}
	
	static readonly JsonSerializerOptions JsonOptions = new() {
		PropertyNameCaseInsensitive = true
	};
	
	static LogEntry Parse(string raw)
	{
		try {
			
			var entry = JsonSerializer.Deserialize<LogEntry>(raw, JsonOptions);
			
			if(entry is not null)
				
				return entry with { Raw = raw };
		}
		catch { }
		
		// Unrecognized line (e.g. truncated write, non-JSON content).
		
		return new LogEntry {
			
			Timestamp = "",
			Pid       = 0,
			Level     = "OTHER",
			Message   = raw,
			Raw       = raw
		};
	}
}
