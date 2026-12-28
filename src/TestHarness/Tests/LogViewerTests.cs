using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
///     The log viewer (#410, <c>src/RoslynMcp.LogViewer</c>), run as a developer runs it and read through
///     <c>/logs/stream</c>, the stream its page reads. It had a file watcher per log file, all on one
///     directory: with more files than Linux gives a user watchers (128 by default) the rest were never
///     shown and nothing said so, and a log whose file event was lost stayed stale. What is checked is
///     what a reader of the page relies on: every log is there, and what is written to it arrives,
///     whether or not the system reports the write. Each test has a viewer and a log directory of its
///     own, named to the viewer with <c>ROSLYNMCP_LOG_PATH</c>, so the developer's logs are never read.
///     The log lines are made up here; each carries a message no other line has, which is how an entry is
///     recognised in the stream.
/// </summary>
static class LogViewerTests
{
	// Well above the viewer's interval between two looks without an event (2 s), for a loaded machine.
	static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx        = TestFixtures.NewAdhocDir("LogViewer");
		var viewerDll = Path.Combine(ctx.RepoRoot, "src", "RoslynMcp.LogViewer", "bin", "Debug", "net10.0", "RoslynMcp.LogViewer.dll");
		
		string NewLogDir(string label) => Directory.CreateDirectory(Path.Combine(fx.Dir, label)).FullName;
		
		async Task<(bool pass, string msg)> WithViewerAsync(string? logPathVariable, string? argument, Func<Viewer, Task<string?>> body)
		{
			if(!File.Exists(viewerDll))
				
				return (false, $"FAIL  (the viewer was not built: {viewerDll})");
			
			var sw = Stopwatch.StartNew();
			
			await using var viewer = new Viewer(viewerDll, logPathVariable, argument);
			
			var failure = await viewer.OpenAsync() ? await body(viewer) : "the viewer did not say where to open it";
			
			return failure is null
				? (true,  $"PASS  [{sw.ElapsedMilliseconds}ms]")
				: (false, $"FAIL  ({failure}; stderr: {viewer.Errors}) [{sw.ElapsedMilliseconds}ms]");
		}
		
		// 140 files: more than the 128 watchers a Linux user has by default, and about what the issue
		// reported. Before the fix 66 of them were missing here. The number of watchers is asked for beside
		// it, since a machine with a raised limit shows all files with a watcher each, too; the bound of 10
		// leaves room for the ones the web host has for its own configuration.
		Task<(bool pass, string msg)> RunManyFiles()
		{
			const int count = 140;
			
			var dir = NewLogDir("many");
			
			for(var i = 1; i <= count; i++)
				File.WriteAllText(Path.Combine(dir, $"roslynmcp.{i}.log"), Line($"old-{i}", i));
			
			return WithViewerAsync(Path.Combine(dir, "roslynmcp.log"), null, async viewer =>
			{
				var numbers = Enumerable.Range(1, count);
				
				if(!await viewer.SeesAsync(numbers.Select(i => $"old-{i}")))
					
					return $"{numbers.Count(i => viewer.Count($"old-{i}") > 0)} of {count} files were shown";
				
				if(OperatingSystem.IsLinux() && viewer.WatcherCount() is var watchers and (0 or > 10))
					
					return $"the viewer has {watchers} inotify instances";
				
				for(var i = 1; i <= count; i++)
					File.AppendAllText(Path.Combine(dir, $"roslynmcp.{i}.log"), Line($"new-{i}", i));
				
				if(!await viewer.SeesAsync(numbers.Select(i => $"new-{i}")))
					
					return $"the entry written later arrived for {numbers.Count(i => viewer.Count($"new-{i}") > 0)} of {count} files";
				
				return numbers.All(i => viewer.Count($"old-{i}") == 1 && viewer.Count($"new-{i}") == 1)
					? null
					: "an entry was shown more than once";
			});
		}
		
		// A log that is a link to a file elsewhere: a write to that file changes nothing in the watched
		// directory, so the system raises no event there. That is a lost event made on purpose, where an
		// overflowing watcher buffer would be one by chance. Only the viewer's own look finds the entry.
		Task<(bool pass, string msg)> RunWithoutEvent()
		{
			var dir    = NewLogDir("linked");
			var target = Path.Combine(NewLogDir("linked-target"), "elsewhere.txt");
			
			File.WriteAllText(target, Line("linked-old", 1));
			
			if(!TryLink(Path.Combine(dir, "roslynmcp.1.log"), target, out var reason))
				
				return Task.FromResult(Skip.SetupUnavailable(reason));
			
			return WithViewerAsync(Path.Combine(dir, "roslynmcp.log"), null, async viewer =>
			{
				if(!await viewer.SeesAsync(["linked-old"]))
					
					return "the linked log was not shown";
				
				File.AppendAllText(target, Line("linked-new", 1));
				
				if(!await viewer.SeesAsync(["linked-new"]))
					
					return "an entry written without a file event never arrived";
				
				return viewer.Count("linked-old") == 1 ? null : "the linked log was read again from its start";
			});
		}
		
		// A log that cannot be opened, made with a link that leads nowhere yet. The first entries are held
		// back until every file has been read, 5 s at most, and a file that failed was waited for in full:
		// 4 s tells the two apart. The log must also be shown once it can be read.
		Task<(bool pass, string msg)> RunUnreadable()
		{
			var dir    = NewLogDir("unreadable");
			var target = Path.Combine(NewLogDir("unreadable-target"), "later.txt");
			
			File.WriteAllText(Path.Combine(dir, "roslynmcp.1.log"), Line("readable", 1));
			
			if(!TryLink(Path.Combine(dir, "roslynmcp.2.log"), target, out var reason))
				
				return Task.FromResult(Skip.SetupUnavailable(reason));
			
			return WithViewerAsync(Path.Combine(dir, "roslynmcp.log"), null, async viewer =>
			{
				var sw = Stopwatch.StartNew();
				
				if(!await viewer.SeesAsync(["readable"]))
					
					return "the readable log was not shown";
				
				if(sw.Elapsed > TimeSpan.FromSeconds(4))
					
					return $"the readable log was held back for {sw.ElapsedMilliseconds} ms by the one that is not";
				
				File.WriteAllText(target, Line("readable-later", 2));
				
				return await viewer.SeesAsync(["readable-later"]) ? null : "the log was not tried again once it could be read";
			});
		}
		
		// What a session does to the directory while the page is open: another server starts, and a log
		// reaches its size limit. The rotation is FileLogger's: the log is renamed to .log.1 and a new,
		// shorter file takes its name. The renamed file must not be shown as a log of its own.
		Task<(bool pass, string msg)> RunNewAndRotated()
		{
			var dir = NewLogDir("rotated");
			var log = Path.Combine(dir, "roslynmcp.1.log");
			
			File.WriteAllText(log, Line("before-1", 1) + Line("before-2", 1) + Line("before-3", 1));
			
			return WithViewerAsync(Path.Combine(dir, "roslynmcp.log"), null, async viewer =>
			{
				if(!await viewer.SeesAsync(["before-3"]))
					
					return "the first log was not shown";
				
				File.WriteAllText(Path.Combine(dir, "roslynmcp.2.log"), Line("second-server", 2));
				
				if(!await viewer.SeesAsync(["second-server"]))
					
					return "a log created later was not shown";
				
				File.Move(log, log + ".1");
				File.WriteAllText(log, Line("after", 1));
				
				if(!await viewer.SeesAsync(["after"]))
					
					return "nothing arrived after the log was rotated";
				
				return new[] { "before-1", "before-2", "before-3", "second-server", "after" }.All(m => viewer.Count(m) == 1)
					? null
					: "an entry was shown more than once";
			});
		}
		
		// ROSLYNMCP_LOG_PATH is a base path: a server given my.log writes my.<pid>.log. The viewer waited
		// for my.log itself, which never exists. The other log in the directory shows that the pattern is
		// made from the variable and is not the default one.
		Task<(bool pass, string msg)> RunLogPathVariable()
		{
			var dir = NewLogDir("variable");
			
			File.WriteAllText(Path.Combine(dir, "roslynmcp.1.log"), Line("not-asked-for", 1));
			File.WriteAllText(Path.Combine(dir, "my.2.log"),        Line("mine", 2));
			
			return WithViewerAsync(Path.Combine(dir, "my.log"), null, async viewer =>
			{
				if(!await viewer.SeesAsync(["mine"]))
					
					return "the log of a server with this ROSLYNMCP_LOG_PATH was not shown";
				
				return viewer.Count("not-asked-for") == 0 ? null : "a log of another name was shown";
			});
		}
		
		// A path given as the argument is that one file, whatever the variable says: here it does not exist
		// at first and is waited for, then it is followed, and the file beside it is left alone.
		Task<(bool pass, string msg)> RunArgument()
		{
			var dir = NewLogDir("argument");
			var log = Path.Combine(dir, "one.log");
			
			File.WriteAllText(Path.Combine(dir, "one.1.log"), Line("beside", 1));
			
			return WithViewerAsync(log, log, async viewer =>
			{
				File.WriteAllText(log, Line("one-old", 1));
				
				if(!await viewer.SeesAsync(["one-old"]))
					
					return "the file was not shown once it existed";
				
				File.AppendAllText(log, Line("one-new", 1));
				
				if(!await viewer.SeesAsync(["one-new"]))
					
					return "an entry written later did not arrive";
				
				return viewer.Count("beside") == 0 ? null : "another file was shown";
			});
		}
		
		TestCase[] tests = [
			new("log viewer: 140 logs are all shown and followed, with one directory watcher", RunManyFiles),
			new("log viewer: an entry written without a file event still arrives", RunWithoutEvent),
			new("log viewer: a log that cannot be read delays no other and is tried again", RunUnreadable),
			new("log viewer: a log created later and a rotated log are followed", RunNewAndRotated),
			new("log viewer: ROSLYNMCP_LOG_PATH shows the logs servers write for it", RunLogPathVariable),
			new("log viewer: a path given as argument is that one file", RunArgument),
		];
		
		return new TestGroup($"Log Viewer ({tests.Length} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
	
	static string Line(string message, int pid)
		=> $$"""{"timestamp":"2026-01-01T00:00:00.000Z","pid":{{pid}},"level":"INFO","message":"{{message}}"}""" + "\n";
	
	static bool TryLink(string link, string target, out string reason)
	{
		reason = "";
		
		try {
			File.CreateSymbolicLink(link, target);
			
			return true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			reason = $"no symbolic link could be made: {ex.Message}";
			
			return false;
		}
	}
	
	/// <summary>
	///     A viewer process and one page's stream from it. The stream is read in the background from the
	///     start, since the viewer sends no response headers before its first entry; the messages seen are
	///     counted, so a test can tell an entry that is missing from one that came twice.
	/// </summary>
	sealed class Viewer : IAsyncDisposable
	{
		readonly ConcurrentDictionary<string, int> seen   = new();
		readonly ConcurrentQueue<string>           errors = new();
		readonly TaskCompletionSource<string>      url    = new(TaskCreationOptions.RunContinuationsAsynchronously);
		readonly CancellationTokenSource           stop   = new();
		readonly HttpClient                        http   = new() { Timeout = Timeout.InfiniteTimeSpan };
		readonly Process                           process;
		Task                                       reading = Task.CompletedTask;
		
		public Viewer(string dll, string? logPathVariable, string? argument)
		{
			var psi = new ProcessStartInfo("dotnet")
			{
				WorkingDirectory       = TestFixtures.TempRoot,
				RedirectStandardOutput = true,
				RedirectStandardError  = true,
				UseShellExecute        = false,
			};
			
			psi.ArgumentList.Add(dll);
			
			if(argument is not null)
				psi.ArgumentList.Add(argument);
			
			psi.Environment["ROSLYNMCP_LOG_PATH"] = logPathVariable;
			
			process = new Process { StartInfo = psi };
			
			process.OutputDataReceived += (_, _) => { };
			process.ErrorDataReceived  += (_, e) =>
			{
				if(e.Data is null)
					
					return;
				
				errors.Enqueue(e.Data);
				
				if(e.Data.StartsWith("Open", StringComparison.Ordinal))
					url.TrySetResult(e.Data[e.Data.IndexOf("http", StringComparison.Ordinal)..].Trim());
			};
			
			process.Start();
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
		}
		
		public string Errors => string.Join(" | ", errors);
		
		public int Count(string message) => seen.GetValueOrDefault(message);
		
		/// <summary>Opens the stream; false when the viewer never said its address.</summary>
		public async Task<bool> OpenAsync()
		{
			if(await Task.WhenAny(url.Task, Task.Delay(Patience)) != url.Task)
				
				return false;
			
			var address = await url.Task + "/logs/stream";
			
			reading = Task.Run(async () =>
			{
				// The address is printed just before the port is opened, so the first tries may be refused.
				while(!stop.IsCancellationRequested)
					try {
						
						using var stream = new StreamReader(await http.GetStreamAsync(address, stop.Token));
						
						while(await stream.ReadLineAsync(stop.Token) is { } line)
							if(line.StartsWith("data: ", StringComparison.Ordinal)
								&& (string?) JsonNode.Parse(line[6..])?["message"] is { } message)
								seen.AddOrUpdate(message, 1, (_, n) => n + 1);
						
						return;
					}
					catch(HttpRequestException) {
						await Task.Delay(100, stop.Token);
					}
			});
			
			return true;
		}
		
		/// <summary>Waits until every one of the messages has arrived; false when one has not in time.</summary>
		public async Task<bool> SeesAsync(IEnumerable<string> messages)
		{
			var missing = messages.ToHashSet();
			var sw      = Stopwatch.StartNew();
			
			while(missing.RemoveWhere(m => Count(m) > 0) >= 0 && missing.Count > 0) {
				
				if(sw.Elapsed > Patience)
					
					return false;
				
				await Task.Delay(50);
			}
			
			return true;
		}
		
		/// <summary>The inotify instances the viewer holds, from its open files (Linux only).</summary>
		public int WatcherCount()
			=> new DirectoryInfo($"/proc/{process.Id}/fd").EnumerateFileSystemInfos().Count(f => f.LinkTarget?.Contains("inotify") == true);
		
		public async ValueTask DisposeAsync()
		{
			stop.Cancel();
			
			try {
				await reading;
			}
			catch(Exception ex) when(ex is OperationCanceledException or IOException) { }
			
			if(!process.HasExited)
				process.Kill(entireProcessTree: true);
			
			await process.WaitForExitAsync();
			process.Dispose();
			http.Dispose();
			stop.Dispose();
		}
	}
}
