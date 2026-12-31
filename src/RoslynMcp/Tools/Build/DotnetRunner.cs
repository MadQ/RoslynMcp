using System.Text;
using System.ComponentModel;
using System.Diagnostics;

namespace RoslynMcp.Tools;

// Shared helper for running dotnet CLI commands from tools.
// All tools that shell out to dotnet use this — prevents duplicated process-management code
// and ensures consistent behaviour: concurrent stdout/stderr drain, ArgumentList population,
// and deterministic process disposal.
internal static class DotnetRunner
{
	// One dotnet CLI run at a time, process-wide (#306). Builds, cleans, and restores of projects in
	// one solution write the same obj\ output — a project referenced by two targets is built by both
	// — so concurrent runs race on its state files ("Could not write state file …", "… being used by
	// another process"), the contention that corrupted a workspace reload in #300. Agents do issue
	// these in parallel, so the server queues them rather than trusting the tool descriptions alone.
	// The gate is MSBuildGate, shared with workspace loads, whose design-time builds write the same
	// obj\ files (#379).
	
	// Runs `dotnet <args>` in workingDirectory and returns the combined stdout+stderr output,
	// elapsed time, and exit code. Throws InvalidOperationException if the process fails to start
	// or if output cannot be read — callers map these to their own error result types.
	// record is an optional sink for diagnostic annotations (e.g. scope.Record in BuildTool).
	// Waits for any other MSBuild run — a dotnet command or a workspace load — to finish first; the
	// wait is recorded, naming what it waited behind, and is not part of the
	// returned elapsed time, which stays the process's own runtime. Cancellation while queued throws
	// OperationCanceledException without ever starting the process.
	internal static async Task<(string combined, TimeSpan elapsed, int exitCode)> RunAsync(
		IEnumerable<string> args,
		string workingDirectory,
		Action<string>? record = null,
		CancellationToken ct = default,
		bool previewOutput = true,
		IReadOnlyDictionary<string, string?>? environment = null)
	{
		// Recorded before any wait, so a run cancelled while queued still says what it was.
		record?.Invoke($"dotnet {string.Join(" ", args)}");
		record?.Invoke($"cwd={workingDirectory}");
		
		// A request cancelled before it got here must not start a process — with the gate free, it
		// would otherwise launch dotnet only for RunCoreAsync to kill it straight away.
		if(ct.IsCancellationRequested) {
			
			record?.Invoke("cancelled before start — dotnet never started");
			ct.ThrowIfCancellationRequested();
		}
		
		// Named by its command, for the note of a load or another run that waits behind it.
		var what = $"another dotnet command (dotnet {args.FirstOrDefault()})";
		
		if(!MSBuildGate.TryEnter(what)) {
			
			var behind = MSBuildGate.Holder;
			var queued = Stopwatch.StartNew();
			
			try {
				await MSBuildGate.EnterAsync(what, ct);
			}
			catch(OperationCanceledException) {
				
				record?.Invoke($"cancelled after {queued.ElapsedMilliseconds} ms queued — dotnet never started");
				throw;
			}
			
			record?.Invoke($"queued {queued.ElapsedMilliseconds} ms behind {behind}");
		}
		
		try {
			
			// WaitAsync can hand over the gate in the same instant the token is cancelled — the release
			// and the cancellation race — so re-check before starting anything. The finally still
			// releases the gate just acquired.
			if(ct.IsCancellationRequested) {
				
				record?.Invoke("cancelled on acquiring the gate — dotnet never started");
				ct.ThrowIfCancellationRequested();
			}
			
			return await RunCoreAsync(args, workingDirectory, record, ct, previewOutput, environment: environment);
		}
		finally {
			MSBuildGate.Release();
		}
	}
	
	/// <summary>
	///     Runs a dotnet command that builds nothing, outside the MSBuild gate and for no longer than
	///     <paramref name="limit"/> (#662): a test run of minutes must not hold every workspace load
	///     and build behind it, and a test that hangs must not hold the call. Past the limit the
	///     process tree is ended and the answer is what it had written until then, with
	///     <c>timedOut</c> set. Only for a command that writes nothing a build or a load reads:
	///     <c>dotnet test --no-build</c>.
	/// </summary>
	internal static async Task<(string combined, TimeSpan elapsed, int exitCode, bool timedOut)> RunOutsideGateAsync(
		IEnumerable<string> args,
		string workingDirectory,
		TimeSpan limit,
		Action<string>? record = null,
		CancellationToken ct = default,
		IReadOnlyDictionary<string, string?>? environment = null)
	{
		record?.Invoke($"dotnet {string.Join(" ", args)}");
		record?.Invoke($"cwd={workingDirectory}");
		
		ct.ThrowIfCancellationRequested();
		
		using var timer = new CancellationTokenSource(limit);
		using var both  = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
		
		var written = "";
		var clock   = Stopwatch.StartNew();
		
		try {
			
			var (combined, elapsed, exitCode) = await RunCoreAsync(args, workingDirectory, record, both.Token, previewOutput: true, partial: text => written = text, drain: LeftOpen, environment: environment);
			
			return (combined, elapsed, exitCode, false);
		}
		catch(OperationCanceledException) when(!ct.IsCancellationRequested) {
			
			// The limit, not the caller: the run is answered with what it wrote.
			record?.Invoke($"ended after {clock.Elapsed.TotalSeconds:F0}s, the limit of the call");
			
			return (written, clock.Elapsed, -1, true);
		}
	}
	
	// How long the output of a run that has ended is still read, where a limit is set at all.
	static readonly TimeSpan LeftOpen = TimeSpan.FromSeconds(5);
	
	/// <summary>
	///     Reads a stream of a process a piece at a time, so that what was read is there at any
	///     moment. A pipe ends only when every process that holds it has closed it, and a test
	///     can leave one behind that outlives the run and the kill of its tree (started detached,
	///     or its parent already gone): a read to the end then never returns, and the call it
	///     belongs to neither answers nor can be cancelled.
	/// </summary>
	sealed class Pump
	{
		readonly StringBuilder text = new();
		
		// A thread of its own, and no pool thread: a redirected pipe is read synchronously
		// whatever the call looks like, and the read of a pipe an abandoned process holds
		// stays blocked until that process ends. Run after run, such reads would use the
		// pool up (#449); a background thread that waits costs its stack.
		internal Pump(StreamReader reader) => Completion = Task.Factory.StartNew(
			() => Read(reader), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		
		internal Task<string> Completion { get; }
		
		internal string Text { get { lock(text) return text.ToString(); } }
		
		/// <summary>Why the read ended before the stream did, for the run to note: this thread is not the call's.</summary>
		internal volatile string? Failure;
		
		string Read(StreamReader reader)
		{
			var buffer = new char[4096];
			
			try {
				
				for(int read; (read = reader.Read(buffer, 0, buffer.Length)) > 0; )
					lock(text) text.Append(buffer, 0, read);
			}
			catch(Exception ex) when(ex is ObjectDisposedException or InvalidOperationException) {
				// The process was disposed with the pipe still open: what was read stands.
			}
			catch(IOException ex) {
				
				// What was read stands here too, but an output cut short is said.
				Failure = ex.Message;
			}
			
			return Text;
		}
	}
	
	// MSBuild writes diagnostics to stdout; stderr is typically empty or SDK noise.
	// Ensure a line break between streams when both are non-empty — stdout may not
	// end with a newline, which would merge the last stdout line with the first stderr line.
	static string Combine(string stdout, string stderr) => string.IsNullOrWhiteSpace(stderr)
		? stdout
		: stdout + (stdout.EndsWith('\n') ? "" : Environment.NewLine) + stderr
	;
	
	static async Task<(string combined, TimeSpan elapsed, int exitCode)> RunCoreAsync(
		IEnumerable<string> args,
		string workingDirectory,
		Action<string>? record,
		CancellationToken ct,
		bool previewOutput,
		Action<string>? partial = null,
		TimeSpan? drain = null,
		IReadOnlyDictionary<string, string?>? environment = null)
	{
		var psi = new ProcessStartInfo("dotnet") {
			
			RedirectStandardOutput = true,
			RedirectStandardError  = true,
			UseShellExecute        = false,
			CreateNoWindow         = true,
			WorkingDirectory       = workingDirectory
		};
		
		// MSBuildLocator.RegisterDefaults() (called by MSBuildBootstrap) sets MSBUILD_EXE_PATH
		// as a process-wide env var so Roslyn can load the right MSBuild assemblies. When a
		// child `dotnet build` inherits it, the child skips its own SDK discovery and uses the
		// parent's MSBuild DLL path — which causes a pre-compilation MSBuild failure with
		// "Build FAILED. 0 Warning(s) 0 Error(s)". Unset it so the child does clean discovery.
		psi.Environment.Remove("MSBUILD_EXE_PATH")
		;
		psi.Environment.Remove("MSBuildExtensionsPath");
		psi.Environment.Remove("MSBuildSDKsPath");
		
		// Disable the MSBuild build server — when the server runs `dotnet build` as a child,
		// a shared build server node may have stale state from the parent's dotnet run context.
		psi.Environment["MSBUILDUSESERVER"] = "0"
		;
		
		// The caller's own come last, so that they win; null takes an inherited one away.
		foreach(var (name, value) in environment ?? new Dictionary<string, string?>()) {
			
			if(value is null)
				psi.Environment.Remove(name);
			else
				psi.Environment[name] = value;
		}
		
		// ArgumentList avoids shell quoting/injection issues with paths containing spaces or
		// special characters — do not use the Arguments string property instead.
		foreach(var arg in args)
			psi.ArgumentList.Add(arg);
		
		Process? process = null;
		
		try {
			
			process = new Process { StartInfo = psi };
			
			if(!process.Start())
				throw new InvalidOperationException("Process.Start() returned false — process did not start.");
			
			record?.Invoke($"pid={process.Id}");
		}
		catch(Exception ex) when(ex is Win32Exception or InvalidOperationException) {
			
			process?.Dispose();
			throw new InvalidOperationException("Failed to start dotnet process. Is dotnet installed and in PATH?", ex);
		}
		
		var sw = Stopwatch.StartNew();
		
		Task<string>? stdoutTask = null, stderrTask = null;
		Pump?         stdoutPump = null, stderrPump = null;
		
		// The output of a run with a bound on its drain: what the pumps have read once both
		// ended, or after the bound, with a note that something still holds the pipes.
		async Task<(string Stdout, string Stderr)> DrainedAsync(TimeSpan bound)
		{
			var both = Task.WhenAll(stdoutPump!.Completion, stderrPump!.Completion);
			
			if(await Task.WhenAny(both, Task.Delay(bound, CancellationToken.None)) != both) {
				
				record?.Invoke($"the output was still open {bound.TotalSeconds:F0}s after the process ended, held by a process it left behind: answered with what was read");
			}
			
			if((stdoutPump.Failure ?? stderrPump.Failure) is { } failure)
				record?.Invoke($"reading the output failed, so it may be cut short: {failure}");
			
			return (stdoutPump.Text, stderrPump.Text);
		}
		
		try {
			
			// Start both reads before WaitForExitAsync — prevents deadlock when the process
			// writes enough to fill the pipe buffer before we start draining.
			// Use CancellationToken.None for the drains: ct controls process lifetime (WaitForExitAsync
			// + Kill below), but once the process has exited the pipes will close naturally. Passing
			// ct here would abandon already-produced output if ct fires after WaitForExitAsync returns.
			if(drain is null) {
				
				stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
				stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
			}
			else {
				
				stdoutPump = new(process.StandardOutput);
				stderrPump = new(process.StandardError);
			}
			
			await process.WaitForExitAsync(ct);
			sw.Stop();
			
			// Capture exit code before disposing.
			var exitCode = process.ExitCode
			;
			record?.Invoke($"exit={exitCode} elapsed={sw.Elapsed.TotalSeconds:F1}s");
			
			string stdout, stderr;
			
			try {
				
				(stdout, stderr) = drain is { } bound ? await DrainedAsync(bound) : (await stdoutTask!, await stderrTask!);
				record?.Invoke($"stdout={stdout.Length} stderr={stderr.Length} chars");
				
				// Preview first 300 chars so log entries reveal suppressed diagnostics. Not for a
				// run whose output is values the caller has yet to look at: an evaluation prints
				// what a property holds, which can be an environment variable of this process (#244).
				var preview = previewOutput ? (stdout + stderr).Replace('\r', ' ').Replace('\n', '↵') : ""
				;
				if(preview.Length > 0)
					record?.Invoke($"output_preview={preview[..Math.Min(300, preview.Length)]}");
			}
			catch(IOException ex) {
				throw new InvalidOperationException("Failed to read process output.", ex);
			}
			
			return (Combine(stdout, stderr), sw.Elapsed, exitCode);
		}
		catch(OperationCanceledException) {
			
			try {
				// Kill the entire process tree so the child dotnet process doesn't keep running
				// and holding file locks after the caller's token is cancelled.
				if(!process.HasExited)
					process.Kill(entireProcessTree: true);
			}
			catch(Exception) {
				// Best-effort kill — process may have exited between HasExited check and Kill.
				// Swallow so the original OperationCanceledException propagates cleanly.
			}
			
			// Wait for the OS to confirm exit before returning — otherwise the caller may see
			// stale file locks even though we returned.
			await process.WaitForExitAsync(CancellationToken.None)
			;
			
			// What the process had written, for a caller that answers a run it ended itself. The
			// pipes are closed with the last process that holds them, which the kill may have
			// missed: read for the bound and no longer.
			if(partial is not null && drain is { } bound && stdoutPump is not null && stderrPump is not null) {
				
				var (stdout, stderr) = await DrainedAsync(bound);
				
				partial(Combine(stdout, stderr));
			}
			
			throw;
		}
		finally {
			process.Dispose();
		}
	}
}
