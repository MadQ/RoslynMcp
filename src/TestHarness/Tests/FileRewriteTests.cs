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
		
		// Line endings of a new file (#637). `eol` says them in an .editorconfig that is a root,
		// so that nothing above the fixture is asked, and says another for one extension; the
		// two directories beside it say them only through the files they hold.
		fx.Write("eol/.editorconfig", "root = true\n\n[*]\nend_of_line = lf\n\n[*.txt]\nend_of_line = crlf\n");
		fx.Write("eol/Beside.cs",     "class Beside\r\n{\r\n}\r\n");
		fx.Write("unix/Old.cs",       "class Old\n{\n}\n");
		fx.Write("dos/Old.cs",        "class Old\r\n{\r\n}\r\n");
		
		// One file in the other style, first by name, among files that agree; and a directory
		// whose .editorconfig is no .editorconfig.
		fx.Write("mixed/A.cs",        "class A\r\n{\r\n}\r\n");
		fx.Write("mixed/B.cs",        "class B\n{\n}\n");
		fx.Write("mixed/C.cs",        "class C\n{\n}\n");
		fx.Write("broken/.editorconfig", "[[[*\nend_of_line\n= = =\n\u0001]\nroot\n[*.{cs\nend_of_line = \n");
		fx.Write("broken/Old.cs",     "class Old\n{\n}\n");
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
			
			// A new file got CRLF on every system, whatever the repository used (#637): the
			// commonest entry of the agents' feedback log, each one followed by a conversion by
			// hand. The .editorconfig that applies to the path decides, per section: LF for the
			// C# file though the content was sent with CRLF and the file beside it has CRLF, and
			// CRLF for the text file though its content was sent with LF. The answer says which
			// was written and where it was taken from, so that nobody counts bytes to find out: the config by its path, since
			// the one that decides may be a forgotten one above the repository.
			new("file rewrite: a new file takes its line endings from the .editorconfig that applies to it",
				async () => {
					
					var code = await Call("roslyn_write_file", new { filePath = "eol/New.cs",  content = "class New\r\n{\r\n}\r\n", createNew = true, projectPath = fx.Dir });
					var text = await Call("roslyn_write_file", new { filePath = "eol/New.txt", content = "one\ntwo\n",            createNew = true, projectPath = fx.Dir });
					
					var codeOnDisk = File.ReadAllText(fx.PathOf("eol/New.cs"));
					var textOnDisk = File.ReadAllText(fx.PathOf("eol/New.txt"));
					
					return codeOnDisk == "class New\n{\n}\n" && textOnDisk == "one\r\ntwo\r\n"
						&& code?["line_endings"]?.GetValue<string>() == "lf"   && code["line_endings_from"]?.GetValue<string>().Replace('\\', '/') == "eol/.editorconfig"
						&& text?["line_endings"]?.GetValue<string>() == "crlf" && text["line_endings_from"]?.GetValue<string>().Replace('\\', '/') == "eol/.editorconfig"
						? (true,  "PASS")
						: (false, $"FAIL  (code: {code?.ToJsonString() ?? "none"}; text: {text?.ToJsonString() ?? "none"})");
				}),
			
			// Without an .editorconfig the files of the same extension say it: the one beside the
			// new file, or, for a file in a directory made by the write, the one in the nearest
			// directory above. That is also what covers a repository whose line endings are only
			// in .gitattributes. Both directions, so that neither is the default showing through.
			new("file rewrite: a new file takes its line endings from the files of its kind beside or above it",
				async () => {
					
					var unix = await Call("roslyn_write_file", new { filePath = "unix/deeper/New.cs", content = "class New\r\n{\r\n}\r\n", createNew = true, projectPath = fx.Dir });
					var dos  = await Call("roslyn_write_file", new { filePath = "dos/New.cs",         content = "class New\n{\n}\n",       createNew = true, projectPath = fx.Dir });
					
					return File.ReadAllText(fx.PathOf("unix/deeper/New.cs")) == "class New\n{\n}\n" && File.ReadAllText(fx.PathOf("dos/New.cs")) == "class New\r\n{\r\n}\r\n"
						&& unix?["line_endings"]?.GetValue<string>() == "lf"   && unix["line_endings_from"]?.GetValue<string>().Replace('\\', '/') == "unix/Old.cs"
						&& dos?["line_endings"]?.GetValue<string>()  == "crlf" && dos["line_endings_from"]?.GetValue<string>().Replace('\\', '/')  == "dos/Old.cs"
						? (true,  "PASS")
						: (false, $"FAIL  (unix: {unix?.ToJsonString() ?? "none"}; dos: {dos?.ToJsonString() ?? "none"})");
				}),
			
			// One file in the other style must not decide for a directory: the first few files in
			// name order are asked and the majority is taken, which is also what makes two systems
			// answer the same where a directory is listed in another order. And the lookup reads
			// files nobody wrote for it: an .editorconfig that is no .editorconfig decides nothing
			// and fails nothing, and the files beside the new one are asked as if it were not there.
			new("file rewrite: the majority of the files beside a new file decides, and a broken .editorconfig decides nothing",
				async () => {
					
					var mixed  = await Call("roslyn_write_file", new { filePath = "mixed/New.cs",  content = "class New\r\n{\r\n}\r\n", createNew = true, projectPath = fx.Dir });
					var broken = await Call("roslyn_write_file", new { filePath = "broken/New.cs", content = "class New\r\n{\r\n}\r\n", createNew = true, projectPath = fx.Dir });
					
					return File.ReadAllText(fx.PathOf("mixed/New.cs")) == "class New\n{\n}\n" && File.ReadAllText(fx.PathOf("broken/New.cs")) == "class New\n{\n}\n"
						&& mixed?["line_endings_from"]?.GetValue<string>().Replace('\\', '/')  == "mixed/B.cs"
						&& broken?["line_endings_from"]?.GetValue<string>().Replace('\\', '/') == "broken/Old.cs"
						? (true,  "PASS")
						: (false, $"FAIL  (mixed: {mixed?.ToJsonString() ?? "none"}; broken: {broken?.ToJsonString() ?? "none"})");
				}),
			
			// A file that is written over keeps what it has, whatever the .editorconfig says: the
			// rule above is for a file with nothing to keep, and must not convert one on the way.
			new("file rewrite: a file written over keeps its line endings where the .editorconfig says others",
				async () => {
					
					var result = await Call("roslyn_write_file", new { filePath = "eol/Beside.cs", content = "class Beside\n{\n\tint field;\n}\n", projectPath = fx.Dir });
					
					return File.ReadAllText(fx.PathOf("eol/Beside.cs")) == "class Beside\r\n{\r\n\tint field;\r\n}\r\n"
						&& result?["line_endings"]?.GetValue<string>() == "crlf" && result["line_endings_from"] is null && result["_caution"] is null
						? (true,  "PASS")
						: (false, $"FAIL  (result: {result?.ToJsonString() ?? "none"})");
				}),
			
			// A path that names no file was refused unless createNew was set, after the whole
			// content had been sent, and the content was sent again (#637). In a directory that
			// exists the file is now created, and the answer says that it was, since the path may
			// have been meant for a file that exists. A dry run says the same and writes nothing.
			// A directory that is missing is still refused, and so is a name alone: that is what
			// createNew is left for.
			new("file rewrite: a path that names no file is created in a directory that exists, and says so",
				async () => {
					
					var dry     = await Call("roslyn_write_file", new { filePath = "unix/Fresh.cs", content = "class Fresh { }\n", dryRun = true, projectPath = fx.Dir });
					var dryLeft = File.Exists(fx.PathOf("unix/Fresh.cs"));
					var made    = await Call("roslyn_write_file", new { filePath = "unix/Fresh.cs", content = "class Fresh { }\n", projectPath = fx.Dir });
					var refused = await Call("roslyn_write_file", new { filePath = "nowhere637/Lone637.cs", content = "class Lone { }\n", projectPath = fx.Dir });
					
					// One file of the name is elsewhere and may be the one meant: not created, in a
					// directory that exists either, and the refusal names createNew for a new file.
					var namesake = await Call("roslyn_write_file", new { filePath = "dos/Fresh.cs", content = "class Fresh { }\n", projectPath = fx.Dir });
					
					// A name alone is how a file that exists is named by the end of its path: one that
					// matches nothing is more likely mistyped than new, and is not made in the root.
					var bare     = await Call("roslyn_write_file", new { filePath = "Bare637.cs", content = "class Bare { }\n", projectPath = fx.Dir });
					
					return !dryLeft && dry?["created"]?.GetValue<bool>() == true && dry["written"]?.GetValue<bool>() == false
						&& dry["_caution"]?.GetValue<string>().Contains("would be created", StringComparison.Ordinal) == true
						&& made?["created"]?.GetValue<bool>() == true && made["written"]?.GetValue<bool>() == true
						&& made["_caution"]?.GetValue<string>().Contains("did not exist and was created", StringComparison.Ordinal) == true
						&& File.ReadAllText(fx.PathOf("unix/Fresh.cs")) == "class Fresh { }\n"
						&& refused?["error"]?.GetValue<string>().Contains("createNew: true", StringComparison.Ordinal) == true
						&& !Directory.Exists(fx.PathOf("nowhere637"))
						&& namesake?["hint"]?.GetValue<string>().Contains("createNew: true", StringComparison.Ordinal) == true && !File.Exists(fx.PathOf("dos/Fresh.cs"))
						&& bare?["error"]?.GetValue<string>().Contains("A name alone is not created", StringComparison.Ordinal) == true && !File.Exists(fx.PathOf("Bare637.cs"))
						? (true,  "PASS")
						: (false, $"FAIL  (dry run left a file: {dryLeft}; dry: {dry?.ToJsonString() ?? "none"}; made: {made?.ToJsonString() ?? "none"}; refused: {refused?.ToJsonString() ?? "none"}; namesake: {namesake?.ToJsonString() ?? "none"}; bare: {bare?.ToJsonString() ?? "none"})");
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
