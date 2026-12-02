using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RoslynMcp;

/// <summary>
///     The files the git working tree changes (#603): modified, added, renamed or untracked, staged or
///     not, as <c>git status</c> reports them. What <c>changedOnly</c> of <c>roslyn_build_project</c>
///     and <c>roslyn_get_diagnostics</c> lists findings for: a build answered 27 warnings, none in a
///     file the agent had touched, and sent them again with every call.
///     <para>
///         Asked of <c>git</c> itself, the only place the server starts it: which files differ
///         from the index and from HEAD is git's to say, with its ignore rules and its
///         rename detection, and reading the index by hand would be a second implementation of
///         both. Read-only: <c>--no-optional-locks</c> keeps <c>status</c> from refreshing the
///         index, which would take the lock a commit of the user's is waiting for, and no
///         file-system monitor of the repository's configuration is started for the question.
///         What the repository's configuration names as a filter still runs, as it does for
///         every <c>git status</c> in that checkout; a workspace whose load already runs the
///         targets of its project files is no place to draw that line.
///     </para>
/// </summary>
internal static class GitChanges
{
	// A status of a large repository takes a second or two; past this something is wrong, and the answer is given without the filter.
	static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

	/// <summary>
	///     The changed files of the repository <paramref name="directory"/> is in, by full path, or
	///     why they could not be read: no repository there, no <c>git</c> on the machine, a failure
	///     of the command. Never throws but for cancellation.
	/// </summary>
	public static async Task<(HashSet<string>? Files, string? Problem)> ReadAsync(string directory, CancellationToken cancellationToken)
	{
		try {

			// The way up to the repository's root from the directory ("../../", or nothing), not the
			// root's own path: git names that by its real path, and a workspace reached through a
			// link (the temporary directory on macOS is one) names its files by the link. No file
			// of the listing would then be one of the workspace's.
			var (up, upError) = await RunAsync(directory, ["rev-parse", "--show-cdup"], cancellationToken);
			
			if(up is null)
				
				return (null, upError!.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
					? "the workspace is in no git repository"
					: $"git could not be asked: {upError}");
			
			var root = Path.GetFullPath(Path.Combine(directory, up.Trim('\0', '\r', '\n', ' ')));

			var (status, statusError) = await RunAsync(directory, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], cancellationToken);

			if(status is null)

				return (null, $"git status failed: {statusError}");

			return (Parse(status, root), null);
		}
		catch(Win32Exception) {

			return (null, "git was not found on the server's PATH");
		}
		catch(Exception ex) when(ex is IOException or InvalidOperationException or TimeoutException) {

			return (null, $"git could not be asked: {ex.Message}");
		}
	}

	/// <summary>
	///     The paths of a <c>status --porcelain=v1 -z</c> listing: entries of <c>XY path</c> ended by a
	///     NUL, and after a rename or a copy one more entry, the path it came from, which is not a
	///     changed file of the tree. A deleted file is no file findings can be in, and is left out.
	/// </summary>
	internal static HashSet<string> Parse(string status, string repositoryRoot)
	{
		var files   = new HashSet<string>(SecurityBoundary.PathComparer);
		var entries = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);

		for(var index = 0; index < entries.Length; index++) {

			var entry = entries[index];

			if(entry.Length < 4 || entry[2] != ' ')
				continue;

			var (staged, unstaged) = (entry[0], entry[1]);

			// The entry after a rename or copy is where the file came from.
			if(staged is 'R' or 'C' || unstaged is 'R' or 'C')
				index++;

			if(staged == 'D' || unstaged == 'D')
				continue;

			try {
				files.Add(Path.GetFullPath(Path.Combine(repositoryRoot, entry[3..])));
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
				// A name the file system cannot hold is no file of the workspace.
			}
		}

		return files;
	}

	static async Task<(string? Output, string? Error)> RunAsync(string directory, string[] arguments, CancellationToken cancellationToken)
	{
		var start = new ProcessStartInfo("git") {

			RedirectStandardOutput = true,
			RedirectStandardError  = true,
			RedirectStandardInput  = true,
			UseShellExecute        = false,
			CreateNoWindow         = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding  = Encoding.UTF8,
		};

		foreach(var argument in (string[]) ["-C", directory, "--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", ..arguments])
			start.ArgumentList.Add(argument);

		// Never a prompt: nothing reads it, and the call would wait for its timeout.
		start.Environment["GIT_TERMINAL_PROMPT"] = "0";

		using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");

		process.StandardInput.Close();

		using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		limit.CancelAfter(Timeout);

		try {

			// Both streams at once: a process that fills one pipe while the other is being read never ends.
			var output = process.StandardOutput.ReadToEndAsync(limit.Token);
			var error  = process.StandardError.ReadToEndAsync(limit.Token);

			await process.WaitForExitAsync(limit.Token);

			var (text, problem) = (await output, await error);

			return process.ExitCode == 0 ? (text, null) : (null, problem.Trim() is { Length: > 0 } said ? said : $"exit code {process.ExitCode}");
		}
		catch(OperationCanceledException) {

			try { process.Kill(entireProcessTree: true); } catch(Exception ex) when(ex is InvalidOperationException or Win32Exception or NotSupportedException) { }

			cancellationToken.ThrowIfCancellationRequested();

			throw new TimeoutException($"git did not answer within {Timeout.TotalSeconds:0} seconds");
		}
	}
}
