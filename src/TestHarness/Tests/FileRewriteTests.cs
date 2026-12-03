using System.Text.Json.Nodes;

/// <summary>
///     Covers what a file keeps when the server rewrites it (#322). The tools that replace a
///     whole file do it through a temp file and a rename, so that a reader never sees a
///     half-written file. A rename, however, puts the temp file in the target's place with the
///     temp file's own attributes, and two things were lost that way:
///     <list type="bullet">
///         <item>
///             <b>Unix permissions.</b> The target came back with the default mode: an executable
///             script stopped being executable, a private file became readable by others. Backup
///             snapshots had the same problem from the start — a snapshot of a private file was
///             written with the default mode.
///         </item>
///         <item>
///             <b>Symbolic links.</b> A target that was a link was replaced by a regular file,
///             which silently cut it off from the file it pointed at.
///         </item>
///     </list>
///     <para>
///         The fixture is a throwaway directory (#274) with one file per situation: an executable
///         script (<c>0755</c>), a private file (<c>0600</c>), and a link <c>linked.txt</c> to
///         <c>shared/real.txt</c> — a link that stays inside the workspace, which the boundary
///         allows. Each test rewrites one of them through the real server with
///         <c>roslyn_write_file</c> (or restores it with <c>roslyn_local_history</c>) and then
///         looks at the file system directly. Nothing is mocked.
///     </para>
///     <para>
///         Permission bits do not exist on Windows, so those tests are reported as skipped there
///         and are covered by the Linux and macOS runs. The link test needs permission to create
///         a symbolic link; where the machine refuses, it is a skip locally and a failure on a
///         CI runner (see <see cref="Skip"/>).
///     </para>
/// </summary>
static class FileRewriteTests
{
	const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
		| UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
	
	const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
	
	const string NoModes = "Unix file modes do not exist on Windows";
	
	internal static TestGroup Build(TestContext ctx)
	{
		
		var fx = TestFixtures.NewAdhocDir("FileRewrite");
		
		// A name no other run uses, so the snapshots of this file can be found in the shared
		// backup store without mistaking another run's for them.
		var privateName = $"private-{Guid.NewGuid():N}.txt";
		
		var script  = fx.Write("run.sh",          "#!/bin/sh\necho one\n");
		var secret  = fx.Write(privateName,       "first\n");
		var real    = fx.Write("shared/real.txt", "behind the link\n");
		var link    = fx.PathOf("linked.txt");
		var linked  = false;
		
		// A file that is swapped for a link to outside the workspace after its backup is taken,
		// and the file outside that the restore must not reach.
		var outside = TestFixtures.NewAdhocDir("FileRewriteOutside");
		var swapped = fx.Write("swapped.txt",       "original\n");
		var victim  = outside.Write("victim.txt",   "untouched\n");
		
		// The same for a directory: nested is swapped for a link to a directory outside that
		// holds a file of the same name.
		var nested       = fx.PathOf("nested");
		var nestedFile   = fx.Write("nested/inner.txt",        "original\n");
		var nestedVictim = outside.Write("elsewhere/inner.txt", "untouched\n");
		
		if(!OperatingSystem.IsWindows()) {
			
			File.SetUnixFileMode(script, Executable);
			File.SetUnixFileMode(secret, Private);
		}
		
		try {
			
			File.CreateSymbolicLink(link, real);
			
			linked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// Set by the first test, used by the restore test.
		string? scriptBackupToken = null;
		
		// Calls a tool and returns its parsed result, or null when the call failed outright.
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		Task<JsonNode?> Write(string filePath, string content)
			=> Call("roslyn_write_file", new { filePath, content, projectPath = fx.Dir });
		
		var tests = new List<TestCase> {
			
			// The visible form of the bug: after an edit the script could no longer be run.
			new("file rewrite: roslyn_write_file keeps an executable file executable",
				async () => {
					
					if(OperatingSystem.IsWindows())
						
						return Skip.NotApplicable(NoModes);
					
					var result = await Write("run.sh", "#!/bin/sh\necho two\n");
					
					scriptBackupToken = result?["backup_token"]?.GetValue<string>();
					
					var mode = File.GetUnixFileMode(script);
					
					return result?["written"]?.GetValue<bool>() == true && mode == Executable && File.ReadAllText(script).Contains("echo two")
						? (true,  "PASS")
						: (false, $"FAIL  (mode after the write: {mode}; result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// The answer's names (#622). The record was serialized by the naming policy alone and
			// was the one answer with backupToken, lineCount and filePath; an agent that undoes a
			// write looks for the backup_token every other edit tool answers. The file is written
			// twice, since a newly created one has nothing to back up and so no token; the old
			// names must be gone, or an answer with both would pass. And `file` is what it is in
			// the other tools' answers, the path from the workspace root: the second write names
			// the file by the end of its path alone, and the answer must still say where it is.
			new("file rewrite: roslyn_write_file names its answer as the other edit tools do",
				async () => {
					
					await Call("roslyn_write_file", new { filePath = "answers/names.txt", content = "one\n", createNew = true, projectPath = fx.Dir });
					
					var result = await Write("names.txt", "one\ntwo\n");
					
					return result?["backup_token"]?.GetValue<string>() is { Length: > 0 }
						&& result["line_count"]?.GetValue<int>() == 2
						&& result["file"]?.GetValue<string>().Replace('\\', '/') == "answers/names.txt"
						&& result["backupToken"] is null && result["lineCount"] is null && result["filePath"] is null
						? (true,  "PASS")
						: (false, $"FAIL  (result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// Restoring content must not also reset who may read or run the file.
			new("file rewrite: a local-history restore keeps the file's permissions",
				async () => {
					
					if(OperatingSystem.IsWindows())
						
						return Skip.NotApplicable(NoModes);
					
					if(scriptBackupToken is null)
						
						return (false, "FAIL  (no backup token from the write test)");
					
					var result = await Call("roslyn_local_history", new { action = "apply", token = scriptBackupToken, projectPath = fx.Dir });
					var mode   = File.GetUnixFileMode(script);
					
					return result?["restored"]?.GetValue<bool>() == true && mode == Executable && File.ReadAllText(script).Contains("echo one")
						? (true,  "PASS")
						: (false, $"FAIL  (mode after the restore: {mode}; result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// A write takes two snapshots, before and after. Both hold the private file's content
			// and both must be as private as the file. The file itself is checked too.
			new("file rewrite: snapshots of a private file are not readable by others",
				async () => {
					
					if(OperatingSystem.IsWindows())
						
						return Skip.NotApplicable(NoModes);
					
					var result = await Write(privateName, "second\n");
					
					if(result?["written"]?.GetValue<bool>() != true)
						
						return (false, $"FAIL  (the write failed: {result?.ToJsonString() ?? "no result"})");
					
					// Plain loops, not LINQ: the platform analyzer does not carry the Windows check
					// above into a lambda and would flag the calls.
					var snapshots = 0;
					var exposed   = new List<string>();
					
					foreach(var path in Directory.EnumerateFiles(BackupRoot(), $"{privateName}_*.bak", SearchOption.AllDirectories)) {
						
						snapshots++;
						
						var snapshotMode = File.GetUnixFileMode(path);
						
						if(snapshotMode != Private)
							exposed.Add(snapshotMode.ToString());
					}
					
					var fileMode = File.GetUnixFileMode(secret);
					
					return snapshots >= 2 && !exposed.Any() && fileMode == Private
						? (true,  "PASS")
						: (false, $"FAIL  ({snapshots} snapshot(s), {exposed.Count} not private: {string.Join(", ", exposed)}; file: {fileMode})");
				}),
			
			// The link stays inside the workspace, so the boundary lets the write through. It
			// must then go to the file behind the link, and the link must still be a link.
			new("file rewrite: a write through a link changes the file behind it and keeps the link",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable("this machine may not create symbolic links");
					
					var result = await Write("linked.txt", "written through the link\n");
					
					var stillLink = new FileInfo(link).LinkTarget is not null;
					var content   = File.ReadAllText(real);
					
					return result?["written"]?.GetValue<bool>() == true && stillLink && content.Contains("written through the link")
						? (true,  "PASS")
						: (false, $"FAIL  (link kept: {stillLink}; file behind it: '{content.Trim()}'; result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// A backup names a path, not a file. Between the backup and the restore the file is
			// replaced by a link that leads out of the workspace — a checkout or a script can do
			// that. A restore that writes through whatever link it finds would put the old
			// content into the file outside. The restore is forced, as a caller would after the
			// conflict warning; whatever it reports, the file outside must be unchanged.
			new("file rewrite: a restore does not write through a link that leads out of the workspace",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable("this machine may not create symbolic links");
					
					var written = await Write("swapped.txt", "edited\n");
					var token   = written?["backup_token"]?.GetValue<string>();
					
					if(token is null)
						
						return (false, $"FAIL  (no backup token: {written?.ToJsonString() ?? "no result"})");
					
					File.Delete(swapped);
					File.CreateSymbolicLink(swapped, victim);
					
					var result  = await Call("roslyn_local_history", new { action = "apply", token, force = true, projectPath = fx.Dir });
					var outcome = File.ReadAllText(victim);
					
					return outcome == "untouched\n"
						? (true,  "PASS")
						: (false, $"FAIL  (the file outside the workspace now holds '{outcome.Trim()}'; result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// The link need not be the file itself. Here the directory above it is replaced by a
			// link that leads out; a restore that only refuses to follow a link in the last
			// component still walks through the directory link and overwrites the file of the
			// same name outside. That file must be unchanged, and the restore must say it did
			// nothing rather than report success.
			new("file rewrite: a restore does not write through a linked directory that leads out of the workspace",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable("this machine may not create symbolic links");
					
					var written = await Write("nested/inner.txt", "edited\n");
					var token   = written?["backup_token"]?.GetValue<string>();
					
					if(token is null)
						
						return (false, $"FAIL  (no backup token: {written?.ToJsonString() ?? "no result"})");
					
					File.Delete(nestedFile);
					Directory.Delete(nested);
					Directory.CreateSymbolicLink(nested, Path.GetDirectoryName(nestedVictim)!);
					
					var result  = await Call("roslyn_local_history", new { action = "apply", token, force = true, projectPath = fx.Dir });
					var outcome = File.ReadAllText(nestedVictim);
					var refused = result?["error"] is not null;
					
					return outcome == "untouched\n" && refused
						? (true,  "PASS")
						: (false, $"FAIL  (file outside: '{outcome.Trim()}'; refused: {refused}; result: {result?.ToJsonString() ?? "none"})");
				}),
		};
		
		return new TestGroup($"File Rewrite ({tests.Count} tests)", tests, Teardown: () => {
			
			// The link first: deleting the tree must not reach through it.
			try {
				if(linked)
					File.Delete(link);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			try {
				if(new FileInfo(swapped).LinkTarget is not null)
					File.Delete(swapped);
				
				if(new DirectoryInfo(nested).LinkTarget is not null)
					Directory.Delete(nested);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			fx.Dispose();
			outside.Dispose();
			
			return Task.CompletedTask;
		});
	}
	
	// Where the server under test keeps its snapshots: the override the server reads, else its
	// default under the local application data folder. The harness starts the server with its
	// own environment, so both see the same value.
	static string BackupRoot()
		=> Environment.GetEnvironmentVariable("ROSLYNMCP_BACKUP_PATH") is { Length: > 0 } configured
			? configured
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoslynMcp", "backups")
	;
}
