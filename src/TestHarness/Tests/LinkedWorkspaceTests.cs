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
///         such a link, and an eighth opens a workspace below one. Inside the workspace lies a decoy of
///         the escaped file's name: a refused path used to fall back to a lookup by name, which
///         served the decoy and let the tests of a link pass whatever the boundary decided (#574).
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
	const string Decoy  = "the-decoy-inside-the-workspace";
	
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
		
		// A file of the refused file's name inside the workspace. A refused path used to fall back to
		// a lookup by name, which answered escape/secret.txt with this file (#574): the read of the
		// escape served it, and the tests of a link passed whatever the boundary decided.
		fx.Write("real/proj/decoy/secret.txt", Decoy + "\n");
		
		// A file whose path ends as the refused escape/secret.txt does. Its backups are matched by
		// the end of a path that names no file, for a history list (#574).
		fx.Write("real/proj/nested/escape/secret.txt", Decoy + "\n");
		
		// The same for a C# file, which a read also looks for in the compilation, by the end of its
		// path (#575).
		fx.Write("outside/Shadow.cs",                "class OutsideShadow { }\n");
		fx.Write("real/proj/nested/escape/Shadow.cs", "class NestedShadow { }\n");
		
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
		
		// The same kind of link above a workspace: gate leads to behind, and the workspace is opened
		// as gate/proj. That link is where the user put the workspace (#330), and what it leads to
		// is nobody's question, so the workspace must work as any other does.
		var linkGate = Path.GetFullPath(fx.PathOf("gate"));
		
		fx.Write("behind/proj/Probe.cs",      "class BehindProbe { }\n");
		fx.Write("behind/proj/lib/Inner.txt", "reached-below-the-gate\n");
		
		// A link inside that workspace, to its own lib folder, with a target relative to itself: one
		// written with the real path could not be told to lie inside a root that is known by a
		// path nobody can resolve, which is the same with and without this rule.
		var linkNear = fx.PathOf("behind/proj/near");
		
		// And one whose target names the workspace as it was opened, through the gate: the parts of
		// that target up to the root are the path the workspace is trusted by.
		var linkFar = fx.PathOf("behind/proj/far");
		
		try {
			
			if(linksMade) {
				
				Directory.CreateSymbolicLink(linkNear, "lib");
				Directory.CreateSymbolicLink(linkFar,  Path.Combine(linkGate, "proj", "lib"));
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// The same once more with a link that can be read above the one that cannot (#586): lane
		// leads to yard, and yard/gate to hidden. The workspace is opened as lane/gate/proj. On
		// macOS every fixture is in this state by itself, since /var is a link to /private/var,
		// which is how this was found; built here, the state is the same on Windows.
		var linkLane     = Path.GetFullPath(fx.PathOf("lane"));
		var linkYardGate = Path.GetFullPath(fx.PathOf("yard/gate"));
		var linkLaneFar  = fx.PathOf("hidden/proj/far");
		
		// A second link, whose target names the workspace as the walk has it once lane is followed,
		// yard/gate/proj: the form a tool writes that resolved the links it could. On macOS the
		// walk has also followed /var, so yard is spelled the way the system resolves it.
		var linkLaneWalked = fx.PathOf("hidden/proj/farwalked");
		var yardWalked     = Path.GetFullPath(fx.PathOf("yard"));
		
		// And one that leads out of that workspace, which stays refused in this state as in every
		// other. It does not pin how far the rule for the two above reaches: a target outside is
		// refused whatever parts of it are trusted.
		var linkLaneOut = fx.PathOf("hidden/proj/out");
		
		fx.Write("outside/lane-secret.txt", "outside-the-lane\n");
		
		fx.Write("hidden/proj/Probe.cs",      "class HiddenProbe { }\n");
		fx.Write("hidden/proj/lib/Inner.txt", "reached-below-the-lane\n");
		Directory.CreateDirectory(fx.PathOf("yard"));
		
		try {
			
			if(linksMade) {
				
				if(!OperatingSystem.IsWindows() && TestFixtures.RunTool("realpath", yardWalked) is (true, var resolvedYard) && resolvedYard.Trim() is { Length: > 0 } real)
					yardWalked = real;
				
				Directory.CreateSymbolicLink(linkLane,       yardWalked);
				Directory.CreateSymbolicLink(linkLaneFar,    Path.Combine(linkLane, "gate", "proj", "lib"));
				Directory.CreateSymbolicLink(linkLaneWalked, Path.Combine(yardWalked, "gate", "proj", "lib"));
				Directory.CreateSymbolicLink(linkLaneOut,    Path.GetFullPath(fx.PathOf("outside")));
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		var sealedSkip = Seal(linkSealed,   fx.PathOf("outside"));
		var gateSkip   = Seal(linkGate,     fx.PathOf("behind"));
		var laneSkip   = Seal(linkYardGate, fx.PathOf("hidden"));
		
		// Makes a directory link nobody may open, or says why the tests that need it are skipped.
		Func<(bool, string)>? Seal(string link, string target)
		{
			if(OperatingSystem.IsLinux())
				
				return () => Skip.NotApplicable("a symbolic link has no permissions of its own on Linux: its target can always be read");
			
			if(!linksMade)
				
				return () => Skip.SetupUnavailable(noLinks);
			
			var made = false;
			
			try {
				
				Directory.CreateSymbolicLink(link, target);
				
				made = OperatingSystem.IsWindows()
					? TestFixtures.RunTool("icacls", link, "/L", "/deny", "*S-1-1-0:(S)").Ok
					: TestFixtures.RunTool("chmod", "-h", "000", link).Ok;
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			if(!made)
				
				return () => Skip.SetupUnavailable("the permissions of a link could not be changed");
			
			if(new DirectoryInfo(link).LinkTarget is null)
				
				return null;
			
				// The state the test is about did not come about, so there is nothing to check. On
				// Windows a process that holds the backup privilege enabled reads past every entry,
				// and an elevated shell that enables it hands it on: Git Bash does, which is also
				// what a run by hand of the workflow starts the harness from. The server always
				// refused the link in such a process. Anything else is a fixture that no longer
				// does what it did, and must be seen.
			return !OperatingSystem.IsWindows()
				? () => Skip.NotApplicable("this system reads the target of a link whatever the link's own mode is")
				: HoldsBackupPrivilege()
					? () => Skip.NotApplicable("this process holds the backup privilege enabled, which reads a link past the entry that denies opening it")
					: () => Skip.SetupUnavailable("the link's target is still readable with the entry that denies opening it");
		}
		
		// Read off the tool's listing, a line per privilege with its state last. The names of the
		// privileges are the same in every language, the states are not: a listing in another
		// language answers false, and the test is then a setup that could not be made.
		static bool HoldsBackupPrivilege()
			=> TestFixtures.RunTool("whoami", "/priv") is (true, var listing)
			&& listing.Split('\n').Any(line => line.StartsWith("SeBackupPrivilege", StringComparison.Ordinal) && line.TrimEnd().EndsWith("Enabled", StringComparison.Ordinal))
		;
		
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
						: (false, $"FAIL  (a file was served for the refused path: {text ?? error})");
				}),
			
			// The same refused path for a history list (#574). Its path as written has no backups,
			// and those of nested/escape/secret.txt end the same way: matched without asking the
			// boundary first, the list named that file's history, whose tokens restore it.
			new("linked workspace: a history list through a link that leads out lists no other file's",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = "nested/escape/secret.txt", content = Decoy + " rewritten\n", projectPath });
					
					if(written?["error"] is { } error)
						
						return (false, $"FAIL  (the backup the test needs was not made: {error})");
					
					var listed = await ctx.CallToolJsonAsync("roslyn_local_history", new { action = "list", filePath = "escape/secret.txt", projectPath });
					
					// Refused as every file tool refuses the path (#575), and so no list at all.
					return listed?["error"]?.GetValue<string>() == "path_outside_workspace" && listed["items"] is null
						? (true,  "PASS")
						: (false, $"FAIL  (the refused path listed: {listed?.ToJsonString() ?? "no result"})");
				}),
			
			// What a refused path is told (#575): that it is outside the workspace, not that the file is
			// not there, which it is. A read, a C# read, which also looks in the compilation, and the
			// creation of a file all say it, and nothing is read or created.
			new("linked workspace: a refused path is said to be outside the workspace",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var (_, readError)   = await ReadAsync("escape/secret.txt");
					var (shadow, csError) = await ReadAsync("escape/Shadow.cs");
					
					var created = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = "escape/created.txt", content = "x\n", createNew = true, projectPath });
					
					// A tool that takes a C# file by its path from the compilation: the outline of the
					// nested file was the answer for the refused one.
					var outline = await ctx.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = "escape/Shadow.cs", projectPath });
					
					return readError == "path_outside_workspace" && shadow is null && csError == "path_outside_workspace"
						&& created?["error"]?.GetValue<string>() == "path_outside_workspace" && !File.Exists(fx.PathOf("outside/created.txt"))
						&& outline?["error"] is not null && outline.ToJsonString().Contains("NestedShadow") == false
						? (true,  "PASS")
						: (false, $"FAIL  (read: {readError}; C# read: {shadow ?? csError}; create: {created?.ToJsonString() ?? "no result"}; outline: {outline?.ToJsonString() ?? "no result"})");
				}),
			
			// The same refused path for an edit (#574). The lookup by name that answered it is shared
			// by every file tool, and for an edit it wrote a file nobody named.
			new("linked workspace: an edit through a link that leads out edits no other file",
				async () => {
					
					if(!linksMade)
						
						return Skip.SetupUnavailable(noLinks);
					
					var edited = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new {
						filePath = "escape/secret.txt", pattern = "workspace", replacement = "edited", projectPath
					});
					
					var decoy   = File.ReadAllText(fx.PathOf("real/proj/decoy/secret.txt"));
					var outside = File.ReadAllText(fx.PathOf("outside/secret.txt"));
					
					return edited?["error"] is not null && decoy.Contains(Decoy) && outside.Contains(Secret)
						? (true,  "PASS")
						: (false, $"FAIL  (answer: {edited?.ToJsonString() ?? "no result"}; decoy now: {decoy.Trim()}; outside now: {outside.Trim()})");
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
					
					// Where the system itself does not read through the link there is no way out to
					// close: every check below would pass against a server without the fix.
					if(!traversed)
						
						return OperatingSystem.IsWindows()
							? Skip.SetupUnavailable("the link nobody may open is not traversed either")
							: Skip.NotApplicable("this system does not read through a link whose target cannot be read");
					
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
						@params = new { name = "roslyn_list_files", arguments = new { pattern = "**/*.txt", projectPath } } });
					
					var listed = (await ctx.ReceiveAsync())?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "";
					
					// A file of the workspace has to be in the answer: a listing that failed, or came
					// back empty, names nothing below the link either.
					if(!listed.Contains("Notes.txt"))
						
						return (false, $"FAIL  (the listing does not name the workspace's own Notes.txt, so it shows nothing: {listed})");
					
					return !listed.Contains("sealed")
						? (true,  "PASS  (read and write refused, and nothing below the link listed, where the system itself reads through it)")
						: (false, $"FAIL  (the walk went through the link: {listed})");
				}),
			
			// The other side of the same rule. A link whose target cannot be read leads out only
			// from the root down: above it the link is where the workspace was put. Were it judged
			// there too, no path of this workspace that has a link in it could be worked out, and
			// a link that stays inside the workspace was refused with the ones that lead out.
			new("linked workspace: a link inside a workspace below a link whose target cannot be read is followed",
				async () => {
					
					if(gateSkip is not null)
						
						return gateSkip();
					
					var behind = Path.Combine(linkGate, "proj");
					
					if(!File.Exists(Path.Combine(behind, "near", "Inner.txt")))
						
						return OperatingSystem.IsWindows()
							? Skip.SetupUnavailable("the link nobody may open is not traversed either")
							: Skip.NotApplicable("this system does not read through a link whose target cannot be read");
					
					// By its full path: a path relative to the root that the boundary refuses is
					// looked up by its name next, and found in lib without any link.
					foreach(var link in new[] { "near", "far" }) {
						
						await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
							@params = new { name = "roslyn_read_file", arguments = new { filePath = Path.Combine(behind, link, "Inner.txt"), projectPath = behind } } });
						
						var resp = await ctx.ReceiveAsync();
						var head = resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "no response";
						
						// A read that worked is a header and the text; one that was refused is the error alone.
						var text = resp?["result"]?["content"] is JsonArray { Count: > 1 } blocks ? blocks[1]?["text"]?.GetValue<string>() : null;
						
						if(text?.Contains("reached-below-the-gate") != true)
							
							return (false, $"FAIL  ({link}/Inner.txt was not read: {head})");
					}
					
					return (true, "PASS  (through a link with a relative target, and through one whose target names the workspace as opened)");
				}),
			
			// The link names the workspace as it was opened, lane/gate/proj, and lane can be read.
			// By the time the walk stands at the link, lane has been followed, so the path so far
			// is yard/gate/proj/far and is not below the workspace as written. The link was taken
			// for one outside the workspace, sent back the strict way, and refused at the gate.
			new("linked workspace: the same below a link that can be read above the one that cannot",
				async () => {
					
					if(laneSkip is not null)
						
						return laneSkip();
					
					// The readable link is made apart from the sealed one, and without it nothing
					// below could be told from a system that does not read through a sealed link.
					if(new DirectoryInfo(linkLane).LinkTarget is null || new DirectoryInfo(linkLaneOut).LinkTarget is null)
						
						return Skip.SetupUnavailable(noLinks);
					
					var behind = Path.Combine(linkLane, "gate", "proj");
					
					if(!File.Exists(Path.Combine(behind, "lib", "Inner.txt")))
						
						return OperatingSystem.IsWindows()
							? Skip.SetupUnavailable("the link nobody may open is not traversed either")
							: Skip.NotApplicable("this system does not read through a link whose target cannot be read");
					
					// The header of the answer, and the text of the file when the read worked.
					async Task<(string Head, string? Text)> Read(string relative)
					{
						await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
							@params = new { name = "roslyn_read_file", arguments = new { filePath = Path.Combine(behind, relative), projectPath = behind } } });
						
						var resp = await ctx.ReceiveAsync();
						
						return (resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "no response",
							resp?["result"]?["content"] is JsonArray { Count: > 1 } blocks ? blocks[1]?["text"]?.GetValue<string>() : null);
					}
					
					foreach(var link in new[] { "far", "farwalked" })
						if(await Read(Path.Combine(link, "Inner.txt")) is var (head, text) && text?.Contains("reached-below-the-lane") != true)
							
							return (false, $"FAIL  ({link}/Inner.txt was not read: {head})");
					
					var (refusal, leaked) = await Read(Path.Combine("out", "lane-secret.txt"));
					
					return leaked is null && refusal.Contains("path_outside_workspace")
						? (true,  "PASS  (a target that names the workspace as opened, one that names it as the links resolve, and a link out refused)")
						: (false, $"FAIL  (the link out of the workspace was not refused: {refusal}; text: {leaked ?? "none"})");
				}),
		};
		
		return new TestGroup($"Linked Workspace ({tests.Count} tests)", tests, Teardown: () => {
			
			// A sealed link cannot be deleted while everyone is denied opening it.
			if(OperatingSystem.IsWindows()) {
				
				TestFixtures.RunTool("icacls", linkSealed, "/L", "/reset");
				TestFixtures.RunTool("icacls", linkGate,   "/L", "/reset");
				TestFixtures.RunTool("icacls", linkYardGate, "/L", "/reset");
			}
			
			// The links first, and only the links: deleting the tree through them would reach
			// into their targets.
			foreach(var link in new[] { linkLaneFar, linkLaneWalked, linkLaneOut, linkYardGate, linkLane, linkNear, linkFar, linkGate, linkSealed, linkCased, linkAlias, linkInside, linkAbove })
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
