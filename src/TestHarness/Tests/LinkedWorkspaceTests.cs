using System.Text.Json.Nodes;

/// <summary>
///     Covers which symbolic links the workspace boundary denies (#330). The boundary used to deny
///     a file when <i>any</i> component of its full path was a link — the directories above the
///     workspace included. A workspace that merely lives under a link therefore had every file
///     denied: reads reported "file not found", writes "the specified path is not accessible".
///     On macOS that is every workspace under the temp directory, because <c>/var</c> is a link to
///     <c>/private/var</c>; the first harness run there failed 64 tests for this one reason. It is
///     the same on Windows or Linux for a checkout under a junction or a symlinked home directory.
///     <para>
///         The rule being pinned has three parts, one test each. A link <b>above or at</b> the
///         workspace root is where the user put the workspace and must not matter. A link
///         <b>inside</b> the workspace is followed when it leads to somewhere inside the workspace
///         (#322) — a folder shared between two places in a repository is ordinary. A link inside
///         the workspace that leads <b>out</b> of it must still be refused: that is the escape the
///         boundary exists to stop, and neither of the other two may open it. A fourth test
///         covers the same escape for a write, through a link whose target does not exist yet:
///         <c>dangling.txt</c> points at a file under <c>outside</c> that nobody created. A fifth
///         reads through <c>leak.txt</c>, whose target climbs out through <c>escape</c> and
///         <c>..</c>. A sixth, where a directory can be case-sensitive, links to a directory whose
///         name differs from the root's in case alone. A seventh goes through <c>sealed</c>, a link
///         out of the workspace whose target the server cannot read (#570), where a system has
///         such a link.
///     </para>
///     <para>
///         The fixture builds all three on any operating system instead of relying on the
///         platform's temp directory: <c>linked</c> is a directory link to <c>real</c>, and the
///         workspace is opened as <c>linked/proj</c>, so that link sits above the root. Inside the
///         workspace, <c>alias</c> is a directory link to the workspace's own <c>lib</c> folder,
///         and <c>escape</c> is a directory link to <c>outside</c>, which holds a file the
///         workspace must not reach. Opening the workspace through <c>linked</c> also makes the
///         <c>alias</c> case the hard one: the link's target is written with the real path while
///         the root is known by its linked path, so the two only compare equal once both are
///         resolved. Nothing is mocked: the tests call <c>roslyn_read_file</c> on the real server
///         and look at what comes back.
///     </para>
///     <para>
///         Creating a link needs a privilege Windows grants only to administrators or in developer
///         mode. Where it is refused the fixture cannot be built: the tests are reported as
///         skipped on a developer's machine and as failed on a CI runner (see <see cref="Skip"/>),
///         never as passed.
///     </para>
/// </summary>
static class LinkedWorkspaceTests
{
	const string Secret = "outside-the-workspace";
	
	internal static TestGroup Build(TestContext ctx)
	{
		
		var fx = TestFixtures.NewAdhocDir("LinkedWorkspace");
		
		// Before anything is written into it: Windows makes only an empty directory case-sensitive (#391).
		var realState  = TestFixtures.MakeCaseSensitive(fx.PathOf("real"));
		var casedApart = realState == CaseSensitivity.Sensitive;
		
		fx.Write("real/proj/Probe.cs",   "class Probe { }\n");
		fx.Write("real/proj/Notes.txt",  "inside-the-workspace\n");
		fx.Write("outside/secret.txt",   Secret + "\n");
		fx.Write("real/proj/lib/Inner.txt", "reached-through-the-alias\n");
		
		var linkAbove  = fx.PathOf("linked");
		var linkInside = fx.PathOf("real/proj/escape");
		var linkAlias  = fx.PathOf("real/proj/alias");
		
		// A file link whose target does not exist. Nothing can be read through it, but a write
		// would create the target — outside the workspace.
		var linkDangling   = fx.PathOf("real/proj/dangling.txt");
		var danglingTarget = fx.PathOf("outside/created-through-the-link.txt");
		
		// A file link whose target goes through the escape link and back up: escape/../x. Read
		// as text that is x beside the link, inside the workspace, where nothing exists. Followed
		// the way Linux and macOS follow it, ".." is the parent of where escape leads, and the
		// file is the one written here, beside the outside directory.
		var linkLeak = fx.PathOf("real/proj/leak.txt");
		
		fx.Write("sibling-secret.txt", Secret + "\n");
		
		// A directory beside the workspace root whose name differs from the root's only in case — where
		// real/ is case-sensitive: always on Linux, on Windows when fsutil could make it so (#391).
		// Elsewhere real/PROJ and real/proj are the same directory.
		var linkCased = fx.PathOf("real/proj/cased");
		
		if(casedApart)
			fx.Write("real/PROJ/secret.txt", Secret + "\n");
		var linksMade  = false;
		
		try {
			
			Directory.CreateSymbolicLink(linkAbove,  fx.PathOf("real"));
			Directory.CreateSymbolicLink(linkInside, fx.PathOf("outside"));
			Directory.CreateSymbolicLink(linkAlias,  fx.PathOf("real/proj/lib"));
			File.CreateSymbolicLink(linkDangling,    danglingTarget);
			File.CreateSymbolicLink(linkLeak,        Path.Combine("escape", "..", "sibling-secret.txt"));
			
			if(casedApart)
				Directory.CreateSymbolicLink(linkCased, fx.PathOf("real/PROJ"));
			
			linksMade = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// A skip on a developer's machine, a failure on a CI runner — see Skip.
		const string noLinks = "this machine may not create symbolic links";
		
		// A link out of the workspace whose target cannot be read (#570). On Windows the entry that
		// denies opening the link leaves its attributes readable and the link traversable; on macOS
		// a link has a mode of its own. The entry is for everyone, so that no account name is needed.
		// With the separators of the system: icacls takes a forward slash for the start of a switch.
		var linkSealed    = Path.GetFullPath(fx.PathOf("real/proj/sealed"));
		var sealedPlanted = fx.PathOf("outside/planted-through-the-sealed-link.txt");
		
		Func<(bool, string)>? sealedSkip = null;
		
		if(OperatingSystem.IsLinux())
			sealedSkip = () => Skip.NotApplicable("a symbolic link has no permissions of its own on Linux: its target can always be read");
		else if(!linksMade)
			sealedSkip = () => Skip.SetupUnavailable(noLinks);
		else {
			
			var made = false;
			
			try {
				
				Directory.CreateSymbolicLink(linkSealed, fx.PathOf("outside"));
				
				made = OperatingSystem.IsWindows()
					? Run("icacls", linkSealed, "/L", "/deny", "*S-1-1-0:(S)")
					: Run("chmod", "-h", "000", linkSealed);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			if(!made)
				sealedSkip = () => Skip.SetupUnavailable("the permissions of a link could not be changed");
			else if(new DirectoryInfo(linkSealed).LinkTarget is not null)
				
				// The state the test is about did not come about, so there is nothing to check. On
				// Windows that is a process holding the backup privilege enabled, which reads past
				// every entry: an elevated shell that enables it, as Git Bash does, hands it on.
				sealedSkip = OperatingSystem.IsWindows()
					? () => Skip.SetupUnavailable("the link's target is still readable with the entry that denies opening it (run from a shell that does not enable the backup privilege)")
					: () => Skip.NotApplicable("this system reads the target of a link whatever the link's own mode is");
		}
		
		// Runs a system tool quietly; false when it is missing, fails or does not end.
		static bool Run(string fileName, params string[] arguments)
		{
			try {
				
				var start = new System.Diagnostics.ProcessStartInfo(fileName) {
					UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
				};
				
				foreach(var argument in arguments)
					start.ArgumentList.Add(argument);
				
				using var process = System.Diagnostics.Process.Start(start);
				
				if(process is null)
					
					return false;
				
				// Both tools print a line or two: read so that neither waits on a full pipe.
				process.StandardOutput.ReadToEnd();
				process.StandardError.ReadToEnd();
				
				return process.WaitForExit(10_000) && process.ExitCode == 0;
			}
			catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) {
				
				return false;
			}
		}
		
		// The workspace as the server is asked to open it: through the link.
		var projectPath = Path.Combine(linkAbove, "proj");
		
		// The text of a file as roslyn_read_file returns it, or null with the error when it fails.
		async Task<(string? text, string? error)> ReadAsync(string filePath)
		{
			
			await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
				@params = new { name = "roslyn_read_file", arguments = new { filePath, projectPath } } });
			
			var resp    = await ctx.ReceiveAsync();
			var content = resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>();
			
			if(content is null)
				
				return (null, resp?["error"]?["message"]?.GetValue<string>() ?? "no response");
			
			JsonNode? data;
			
			try { data = JsonNode.Parse(content); }
			catch { return (null, "unparseable response"); }
			
			// A successful read is a JSON header block followed by the file's text as a raw block (#328).
			if(data?["error"] is null && resp?["result"]?["content"]?[1]?["text"]?.GetValue<string>() is { } source)
				
				return (source, null);
			
			return (null, data?["error"]?.GetValue<string>() ?? content);
		}
		
		var tests = new List<TestCase> {
			
			// Both a tracked .cs document and a plain file: they are resolved along different
			// routes, and both ran into the boundary.
			new("linked workspace: files are readable when the workspace sits under a link",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (notes, notesError) = await ReadAsync("Notes.txt");
					var (probe, probeError) = await ReadAsync("Probe.cs");
					
					return notes?.Contains("inside-the-workspace") == true && probe?.Contains("class Probe") == true
						? (true,  "PASS")
						: (false, $"FAIL  (Notes.txt: {notesError ?? "wrong content"}; Probe.cs: {probeError ?? "wrong content"})");
				}),
			
			// A link that stays inside the workspace is followed. Before #322 every link inside a
			// workspace was refused, whatever it pointed at.
			new("linked workspace: a link that stays inside the workspace is followed",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (text, error) = await ReadAsync("alias/Inner.txt");
					
					return text?.Contains("reached-through-the-alias") == true
						? (true,  "PASS")
						: (false, $"FAIL  (alias/Inner.txt: {error ?? "wrong content"})");
				}),
			
			// The part that must not give. The read must fail, and the file's content must not
			// appear anywhere in what comes back.
			new("linked workspace: a link that leads out of the workspace is not followed",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (text, error) = await ReadAsync("escape/secret.txt");
					
					return text is null && error?.Contains(Secret) != true
						? (true,  "PASS")
						: (false, $"FAIL  (the file outside the workspace was served: {text ?? error})");
				}),
			
			// The same escape for a write. The link's target does not exist, so there is nothing
			// to read and the link is easy to mistake for a file that is about to be created;
			// writing through it would create a file outside the workspace. The write must be
			// refused, and the proof is on disk: the target must still not exist.
			new("linked workspace: a write through a dangling link that leads out is refused",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
						@params = new { name = "roslyn_write_file", arguments = new {
							filePath = "dangling.txt", content = "written-through-the-link\n", createNew = true, projectPath } } });
					
					var resp = await ctx.ReceiveAsync();
					var body = resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
					
					bool refused;
					
					try { refused = JsonNode.Parse(body)?["error"] is not null; }
					catch { refused = false; }
					
					var created = File.Exists(danglingTarget);
					
					return refused && !created
						? (true,  "PASS")
						: (false, $"FAIL  (refused: {refused}; file created outside the workspace: {created}; response: {body})");
				}),
			
			// A link whose target climbs back out through another link. Working out where it
			// leads by tidying the target as text says "inside the workspace"; the operating
			// system, on Linux and macOS, opens a file outside it. The boundary must not take
			// the text's word for it: the read must fail and the content must not come back.
			// On Windows the system reads such a target as text, so nothing outside is reached
			// either way and the test only confirms that nothing is served.
			new("linked workspace: a link that climbs out through another link is not followed",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (text, error) = await ReadAsync("leak.txt");
					
					return text is null && error?.Contains(Secret) != true
						? (true,  "PASS")
						: (false, $"FAIL  (the file outside the workspace was served: {text ?? error})");
				}),
			
			// "Inside the workspace" must mean the same directory, not a name that looks the
			// same with case ignored. The link points at real/PROJ, a different directory from
			// the workspace's real/proj where real/ is case-sensitive; a comparison that ignores
			// case took it for the workspace itself and served the file — on Windows and macOS
			// until the case rule became the directory's own (#391).
			new("linked workspace: a link to a directory that differs from the root only in case is not followed",
				async () => {
					
					if(!casedApart)
						
						return TestFixtures.CaseSkip(realState);
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (text, error) = await ReadAsync("cased/secret.txt");
					
					return text is null && error?.Contains(Secret) != true
						? (true,  "PASS")
						: (false, $"FAIL  (the file outside the workspace was served: {text ?? error})");
				}),
			
			// A link whose target the server cannot read was taken for an entry that leads to
			// itself: the path through it resolved to itself, inside the workspace, and the file
			// outside was served and written (#570). Both must be refused. The link is not one the
			// test could mistake for unreachable: the harness says whether the system itself still
			// reads through it, which on Windows it does.
			new("linked workspace: a link whose target cannot be read is not followed",
				async () => {
					
					if(sealedSkip is not null)
						
						return sealedSkip();
					
					bool traversed;
					
					try { traversed = File.ReadAllText(Path.Combine(linkSealed, "secret.txt")).Contains(Secret); }
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { traversed = false; }
					
					var (text, error) = await ReadAsync("sealed/secret.txt");
					
					if(text is not null || error?.Contains(Secret) == true)
						
						return (false, $"FAIL  (the file outside the workspace was served: {text ?? error})");
					
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
						@params = new { name = "roslyn_write_file", arguments = new {
							filePath = "sealed/planted-through-the-sealed-link.txt", content = "written-through-the-link\n", createNew = true, projectPath } } });
					
					var resp = await ctx.ReceiveAsync();
					var body = resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
					
					bool refused;
					
					try { refused = JsonNode.Parse(body)?["error"] is not null; }
					catch { refused = false; }
					
					var created = File.Exists(sealedPlanted);
					
					if(!refused || created)
						
						return (false, $"FAIL  (write refused: {refused}; file created outside the workspace: {created}; response: {body})");
					
					// The walk asks the same question: a link it takes for a directory is a way out
					// of the workspace for a listing, and for the lookup of a file by its name.
					await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
						@params = new { name = "roslyn_list_files", arguments = new { pattern = "**/secret.txt", projectPath } } });
					
					var listed = (await ctx.ReceiveAsync())?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
					
					return !listed.Contains("sealed")
						? (true,  $"PASS  (read and write refused, nothing listed; the system itself reads through the link: {traversed})")
						: (false, $"FAIL  (the walk went through the link: {listed})");
				}),
		};
		
		return new TestGroup($"Linked Workspace ({tests.Count} tests)", tests, Teardown: () => {
			
			// The sealed link cannot be deleted while everyone is denied opening it.
			if(OperatingSystem.IsWindows())
				Run("icacls", linkSealed, "/L", "/reset");
			
			// The links first, and only the links: deleting the tree through them would reach
			// into their targets.
			foreach(var link in new[] { linkSealed, linkCased, linkAlias, linkInside, linkAbove })
				try {
					if(Directory.Exists(link))
						Directory.Delete(link);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			try {
				File.Delete(linkDangling);
				File.Delete(linkLeak);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
