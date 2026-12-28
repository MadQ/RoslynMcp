using System.Text.Json.Nodes;

/// <summary>
///     Covers the git repository above a workspace root as a trusted root of the boundary (#605).
///     With a solution one directory below the root of its repository, the file tools refused the
///     repository's own files beside the solution's directory (a README, an agent's instructions),
///     which git and every other tool of the session take as part of what the user opened.
///     <para>
///         One fixture directory holds the cases side by side, each with a file one level above
///         its workspace root, so that the only thing that differs between them is the
///         <c>.git</c> entry:
///         <list type="bullet">
///             <item><c>repo</c>: a <c>.git</c> directory with a <c>HEAD</c>, the solution in <c>repo/src</c>. Trusted.</item>
///             <item><c>plain</c>: no <c>.git</c> at all. The control: without it the rule would pass by trusting everything.</item>
///             <item><c>stray</c>: a <c>.git</c> directory without a <c>HEAD</c>, which git does not take as a repository either.</item>
///             <item><c>wt</c>: a <c>.git</c> file, the form of a linked worktree. Its root is its own checkout, so a file of <c>repo</c> stays refused from it.</item>
///             <item><c>dangling</c>: a <c>.git</c> file that names a directory that is not there. Not trusted.</item>
///             <item><c>other</c>: a project of its own, in no repository of the first workspace: what a refusal's hint names, and what an edit of a batch names as its own <c>projectPath</c>.</item>
///         </list>
///     </para>
///     <para>
///         <c>plain</c>, <c>stray</c> and <c>wt</c> are directories of source files without a
///         project, so each is an AdhocWorkspace: the rule is the boundary's and holds for every
///         kind of workspace, and three more project loads would be seconds each for nothing.
///     </para>
/// </summary>
static class RepositoryRootTests
{
	/// <param name="ctx">The harness server.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("RepositoryRoot");
		
		var solution = fx.PathOf("repo/src/RepoApp.slnx");
		
		fx.Write("repo/.git/HEAD", "ref: refs/heads/main\n");
		fx.Write("repo/src/RepoApp.slnx", "<Solution>\n  <Project Path=\"App/RepoApp.csproj\" />\n</Solution>\n");
		// The project compiles one file from a folder beside the solution's directory.
		fx.Write("repo/src/App/RepoApp.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
			+ "<ItemGroup><Compile Include=\"../../shared/code/Shared.cs\" Link=\"Shared.cs\" /></ItemGroup></Project>\n");
		fx.Write("repo/shared/code/Shared.cs", "public class SharedThing { }\n");
		fx.Write("repo/src/App/Thing.cs", "public class RepoThing { }\n");
		
		var instructions = fx.Write("repo/CLAUDE.md", "# Instructions\n\nfirst line\n");
		var docs         = fx.Write("repo/docs/Guide.md", "guide text\n");
		
		// Above the repository: the rule ends at the checkout's root.
		var above = fx.Write("above.txt", "above the repository\n");
		
		var plainRoot  = fx.PathOf("plain/src");
		var plainNotes = fx.Write("plain/NOTES.md", "plain notes\n");
		
		fx.Write("plain/src/Plain.cs", "public class PlainThing { }\n");
		
		var strayRoot  = fx.PathOf("stray/src");
		var strayNotes = fx.Write("stray/NOTES.md", "stray notes\n");
		
		fx.Write("stray/.git/config", "[core]\n");
		fx.Write("stray/src/Stray.cs", "public class StrayThing { }\n");
		
		var worktreeRoot  = fx.PathOf("wt/src");
		var worktreeNotes = fx.Write("wt/README.md", "worktree readme\n");
		
		// As git makes a worktree: its .git file names a directory of the repository's own, which
		// has a HEAD of its own.
		fx.Write("wt/.git", "gitdir: ../repo/.git/worktrees/wt\n");
		fx.Write("repo/.git/worktrees/wt/HEAD", "ref: refs/heads/wt\n");
		fx.Write("wt/src/Worktree.cs", "public class WorktreeThing { }\n");
		
		// A .git file that names a directory that is not there: what a removed worktree, or a
		// tree unpacked from an archive, leaves behind.
		var danglingRoot  = fx.PathOf("dangling/src");
		var danglingNotes = fx.Write("dangling/NOTES.md", "dangling notes\n");
		
		fx.Write("dangling/.git", "gitdir: ../nowhere/.git/worktrees/gone\n");
		fx.Write("dangling/src/Dangling.cs", "public class DanglingThing { }\n");
		
		// A source file and a project of a part of the repository the solution does not load.
		var looseSource  = fx.Write("repo/samples/Loose.cs", "public class LooseSample { }\n");
		var looseProject = fx.Write("repo/samples/Sample.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		
		// A props file in a directory beside the solution's: the kind a Directory.Build.props
		// imports, by a path only MSBuild knows.
		var imported = fx.Write("repo/eng/Versions.props", "<Project>\n  <PropertyGroup>\n    <SharedVersion>1.0.0</SharedVersion>\n  </PropertyGroup>\n</Project>\n");
		
		// A source file of the worktree's checkout that the AdhocWorkspace in wt/src never loaded.
		var foreign = fx.Write("wt/samples/Foreign.cs", "public class ForeignThing { }\n");
		
		// What a link inside the repository must not reach.
		var secret = fx.Write("outside/secret.txt", "outside the repository\n");
		
		// A C# file outside every root with no project above it in the fixture (#676).
		var outsideSource = fx.Write("outside/Loose.cs", "public class OutsideLoose { }\n");
		
		// And one directly in a directory named as a temporary one, which is not offered to be opened.
		var scratchSource = fx.Write("tmp/Scratch.cs", "public class ScratchThing { }\n");
		
		var otherProject = fx.PathOf("other/Other.csproj");
		var otherNotes   = fx.Write("other/notes.txt", "other notes\n");
		
		fx.Write("other/Other.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		fx.Write("other/Other.cs", "public class OtherThing { }\n");
		
		// Two projects of one solution that compile the same file, each with a symbol of its own:
		// what is code in the file depends on the project it is read for.
		var variants      = fx.PathOf("variants/Variants.slnx");
		var alphaProject  = fx.PathOf("variants/Alpha/Alpha.csproj");
		var betaProject   = fx.PathOf("variants/Beta/Beta.csproj");
		var variantSource = fx.Write("variants/common/Common.cs",
			"public class Common\n{\n#if ALPHA\n\tpublic int Alpha() => 1;\n#endif\n#if BETA\n\tpublic int Beta() => 2;\n#endif\n}\n");
		
		fx.Write("variants/Variants.slnx", "<Solution>\n  <Project Path=\"Alpha/Alpha.csproj\" />\n  <Project Path=\"Beta/Beta.csproj\" />\n</Solution>\n");
		
		foreach(var (name, symbol) in new[] { ("Alpha", "ALPHA"), ("Beta", "BETA") })
			fx.Write($"variants/{name}/{name}.csproj",
				$"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><DefineConstants>{symbol}</DefineConstants></PropertyGroup>"
				+ "<ItemGroup><Compile Include=\"../common/Common.cs\" Link=\"Common.cs\" /></ItemGroup></Project>\n");
		
		await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
		
		Task<JsonNode?> Read(string filePath, string projectPath) => ctx.CallToolJsonAsync("roslyn_read_file", new { filePath, projectPath });
		
		Task<JsonNode?> Replace(string filePath, string pattern, string replacement, string projectPath)
			=> ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath, pattern, replacement, projectPath });
		
		static string? ErrorOf(JsonNode? answer) => answer is null ? "no result" : answer["error"]?.GetValue<string>();
		
		// The boundary's answer, and not whatever else can go wrong with a call.
		static bool Refused(JsonNode? answer) => ErrorOf(answer) == "path_outside_workspace";
		
		// Whether a drift answer says that no reload is pending. The answer leaves reload_pending
		// out when none is, so the absence counts only in an answer that is there and is no error:
		// a call that failed says nothing about a reload.
		static bool NonePending(JsonNode? drift) => ErrorOf(drift) is null && drift?["reload_pending"]?.GetValue<bool>() != true;
		
		var tests = new List<TestCase> {
			
			// The reported case: the file one directory above the solution, in no project. By its
			// full path and by a path relative to the workspace root, since an agent uses both.
			new("repository root: a file of the repository above the solution's directory is read and edited", async () =>
			{
				if(ErrorOf(await Read(instructions, solution)) is { } readError)
					
					return (false, $"FAIL  (the read by full path was refused: {readError})");
				
				if(ErrorOf(await Read("../CLAUDE.md", solution)) is { } relativeError)
					
					return (false, $"FAIL  (the read by a path relative to the workspace root was refused: {relativeError})");
				
				if(ErrorOf(await Replace(instructions, "first line", "edited line", solution)) is { } editError)
					
					return (false, $"FAIL  (the edit was refused: {editError})");
				
				return File.ReadAllText(instructions).Contains("edited line")
					? (true, "PASS  (read by both paths, and edited)")
					: (false, "FAIL  (the edit answered without an error, and the file is unchanged)");
			}),
			
			// A root, not a list of files: a directory of the repository that holds no project, and
			// a file that does not exist yet.
			new("repository root: a file elsewhere in the repository is read, and a new one is created", async () =>
			{
				if(ErrorOf(await Read(docs, solution)) is { } readError)
					
					return (false, $"FAIL  (a file in another directory of the repository was refused: {readError})");
				
				var created = fx.PathOf("repo/docs/New.md");
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = created, content = "new\n", createNew = true, projectPath = solution });
				
				return ErrorOf(written) is { } writeError || !File.Exists(created)
					? (false, $"FAIL  (the new file was not created: {written?.ToJsonString()})")
					: (true, "PASS  (read, and created)");
			}),
			
			// A C# file outside the workspace, asked of the solution (#676). The compilation was asked
			// for a document at the path before the boundary's refusal was returned, a solution has
			// none, and "not found in any project of the solution" was the answer for a file that is
			// there. The hint must name what reaches it: the project above the one file, the directory
			// of the other, which is then read through it. (A project file left in the machine's own
			// temporary directory would be named for the loose file instead; either is a projectPath.)
			new("repository root: a C# file outside the workspace is said to be outside, with the projectPath that reaches it", async () =>
			{
				var read    = await Read(outsideSource, solution);
				var outline = await ctx.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = outsideSource, projectPath = solution });
				var beside  = await Read(fx.PathOf("other/Other.cs"), solution);
				
				var hint       = read?["hint"]?.GetValue<string>() ?? "";
				var besideHint = beside?["hint"]?.GetValue<string>() ?? "";
				
				if(!Refused(read) || !Refused(outline) || !Refused(beside))
					
					return (false, $"FAIL  (read: {read?.ToJsonString()}; outline: {outline?.ToJsonString()}; beside a project: {beside?.ToJsonString()})");
				
				if(!besideHint.Contains("Other.csproj") || !(hint.Contains(fx.PathOf("outside")) && hint.Contains("loose source files") || hint.Contains("another workspace")))
					
					return (false, $"FAIL  (hints: '{hint}'; beside a project: '{besideHint}')");
				
				// A project named outright has a compilation to ask, which held no such file: "not
				// found in the compilation" was its answer.
				var ofProject = await ctx.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = outsideSource, projectPath = fx.PathOf("repo/src/App/RepoApp.csproj") });
				
				if(!Refused(ofProject))
					
					return (false, $"FAIL  (the outline for a project named outright: {ofProject?.ToJsonString()})");
				
				// A file directly in a temporary directory: that directory holds everybody's scratch
				// files, and is not named as something to open.
				var scratch = await Read(scratchSource, solution);
				
				if(!Refused(scratch) || (scratch?["hint"]?.GetValue<string>() ?? "") is var scratchHint && (scratchHint.Contains("loose source files") || scratchHint.Contains("A link inside the workspace")))
					
					return (false, $"FAIL  (a file directly in a directory named tmp: {scratch?.ToJsonString()})");
				
				var followed = await Read(outsideSource, fx.PathOf("outside"));
				
				return ErrorOf(followed) is { } followedError
					? (false, $"FAIL  (the read with the directory as projectPath failed: {followedError})")
					: (true, "PASS  (refused as outside by the read and the outline, and read through its directory)");
			}),
			
			// Where the trust ends. Without this the tests above pass for a boundary that trusts
			// every directory above the workspace root.
			new("repository root: a file above the repository stays refused", async () =>
			{
				var read = await Read(above, solution);
				var edit = await Replace(above, "above", "changed", solution);
				
				return Refused(read) && Refused(edit) && !File.ReadAllText(above).Contains("changed")
					? (true, "PASS  (read and edit refused)")
					: (false, $"FAIL  (read: {read?.ToJsonString()}; edit: {edit?.ToJsonString()})");
			}),
			
			// The control: the same layout with no .git entry. What makes the directory above the
			// root trusted is the repository, never its position.
			new("repository root: without a .git entry the directory above the root is not trusted", async () =>
			{
				if(ErrorOf(await Read("Plain.cs", plainRoot)) is { } ownError)
					
					return (false, $"FAIL  (the workspace's own file could not be read, so the refusal below would show nothing: {ownError})");
				
				var read = await Read(plainNotes, plainRoot);
				
				return Refused(read)
					? (true, "PASS  (refused)")
					: (false, $"FAIL  (not refused: {read?.ToJsonString()})");
			}),
			
			// An empty directory named .git is in many trees that are no checkout (a template, a
			// test fixture). Git passes it over, and so does the rule.
			new("repository root: a .git directory without a HEAD makes no repository", async () =>
			{
				var read = await Read(strayNotes, strayRoot);
				
				return Refused(read)
					? (true, "PASS  (refused)")
					: (false, $"FAIL  (not refused: {read?.ToJsonString()})");
			}),
			
			// A linked worktree is a checkout of its own: its files are trusted from a workspace in
			// it, and the main checkout's are not, though its .git file leads there.
			new("repository root: a linked worktree's root is its own checkout, not the main one", async () =>
			{
				if(ErrorOf(await Read(worktreeNotes, worktreeRoot)) is { } ownError)
					
					return (false, $"FAIL  (a file at the worktree's root was refused: {ownError})");
				
				var read = await Read(docs, worktreeRoot);
				
				return Refused(read)
					? (true, "PASS  (the worktree's file read, the main checkout's refused)")
					: (false, $"FAIL  (a file of the main checkout was not refused from the worktree: {read?.ToJsonString()})");
			}),
			
			// The file form is held to what the directory form is: it must lead to a git directory.
			new("repository root: a .git file that names no git directory makes no repository", async () =>
			{
				var read = await Read(danglingNotes, danglingRoot);
				
				return Refused(read)
					? (true, "PASS  (refused)")
					: (false, $"FAIL  (not refused: {read?.ToJsonString()})");
			}),
			
			// The repository is a root as the workspace root is one: a link below it is followed only
			// where it stays inside. Without this the new root would be a way out for any link in a
			// part of the repository the workspace root never covered.
			new("repository root: a link in the repository that leads out of it is not followed", async () =>
			{
				try {
					Directory.CreateSymbolicLink(fx.PathOf("repo/linked"), Path.GetDirectoryName(Path.GetFullPath(secret))!);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					return Skip.SetupUnavailable("this machine may not create symbolic links");
				}
				
				var read = await Read(fx.PathOf("repo/linked/secret.txt"), solution);
				var edit = await Replace(fx.PathOf("repo/linked/secret.txt"), "outside", "reached", solution);
				
				return Refused(read) && Refused(edit) && !File.ReadAllText(secret).Contains("reached")
					? (true, "PASS  (read and edit through the link refused)")
					: (false, $"FAIL  (read: {read?.ToJsonString()}; edit: {edit?.ToJsonString()})");
			}),
			
			// An edit can now reach every source and project file of the repository, and each was
			// taken for an input of this solution: a full reload for a file no project of it compiles.
			new("repository root: an edit of a source or project file the solution does not load flags no reload", async () =>
			{
				if(ErrorOf(await Replace(looseSource, "LooseSample", "LooseEdited", solution)) is { } sourceError)
					
					return (false, $"FAIL  (the source file was not edited: {sourceError})");
				
				if(ErrorOf(await Replace(looseProject, "net10.0", "net9.0", solution)) is { } projectError)
					
					return (false, $"FAIL  (the project file was not edited: {projectError})");
				
				var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution });
				
				return NonePending(drift)
					? (true, "PASS  (both edited, no reload pending)")
					: (false, $"FAIL  (the answer does not say that no reload is pending after the two edits: {drift?.ToJsonString() ?? "no result"})");
			}),
			
			// A refusal says how the file is reached, where a project is above it. The answer is the
			// project file itself, which the next call can pass as it is.
			new("repository root: a refused file below another project is told that project as projectPath", async () =>
			{
				var read = await Read(otherNotes, solution);
				var hint = read?["hint"]?.GetValue<string>() ?? "";
				
				// The hint has the path as the file system spells it, the fixture as it was joined.
				return Refused(read) && hint.Contains(Path.GetFullPath(otherProject))
					? (true, "PASS  (refused, and the hint names the project)")
					: (false, $"FAIL  (refused: {Refused(read)}; hint: {hint})");
			}),
			
			// The batch of the report: one file the call's workspace reaches and one it does not. As
			// one workspace it is refused whole, with nothing written; with the second edit naming
			// its own projectPath both are written.
			new("repository root: an edit of a batch names its own projectPath", async () =>
			{
				object First()  => new { op = "roslyn_replace_in_file", filePath = docs, pattern = "guide text", replacement = "guide edited" };
				object Second(string? projectPath) => projectPath is null
					? new { op = "roslyn_replace_in_file", filePath = otherNotes, pattern = "other notes", replacement = "other edited" }
					: new { op = "roslyn_replace_in_file", filePath = otherNotes, pattern = "other notes", replacement = "other edited", projectPath };
				
				var whole = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits = new[] { First(), Second(null) }, projectPath = solution });
				
				if(whole?["applied"]?.GetValue<bool>() != false || File.ReadAllText(docs).Contains("guide edited"))
					
					return (false, $"FAIL  (the batch with a file outside the workspace was not refused whole: {whole?.ToJsonString()})");
				
				var batch = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits = new[] { First(), Second(otherProject) }, projectPath = solution });
				
				return batch?["applied"]?.GetValue<bool>() == true && File.ReadAllText(docs).Contains("guide edited") && File.ReadAllText(otherNotes).Contains("other edited")
					? (true, "PASS  (refused whole without it, both files written with it)")
					: (false, $"FAIL  (the batch was not written: {batch?.ToJsonString()})");
			}),
			
			// A file two projects of one solution compile is parsed with the options of the project
			// the edit names. Beta is the solution's second project, so the first document found for
			// the file is Alpha's, in which the member the edit names is text the compiler skips.
			// And one batch does not take the file through both: its tree is one project's.
			new("repository root: a file of two projects is parsed for the project an edit names", async () =>
			{
				object In(string member, string pattern, string replacement, string projectPath)
					=> new { op = "roslyn_replace_in_file", filePath = variantSource, pattern, replacement, inMember = member, projectPath };
				
				var both = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { edits = new[] { In("Alpha", "1", "3", alphaProject), In("Beta", "2", "4", betaProject) }, projectPath = variants });
				
				if(both?["applied"]?.GetValue<bool>() != false || File.ReadAllText(variantSource).Contains("=> 3"))
					
					return (false, $"FAIL  (a batch that names the file through two projects was not refused: {both?.ToJsonString()})");
				
				var beta = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = variantSource, pattern = "2", replacement = "4", inMember = "Beta", projectPath = betaProject });
				
				if(ErrorOf(beta) is { } betaError)
					
					return (false, $"FAIL  (the member of the second project was not found: {betaError})");
				
				var alpha = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = variantSource, pattern = "1", replacement = "3", inMember = "Alpha", projectPath = alphaProject });
				
				if(ErrorOf(alpha) is not null)
					
					return (false, $"FAIL  (the member of the first project was not edited: {alpha?.ToJsonString()})");
				
				// The second project named by its directory, as an agent may.
				alpha = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath = variantSource, pattern = "4", replacement = "5", inMember = "Beta", projectPath = Path.GetDirectoryName(betaProject) });
				
				return ErrorOf(alpha) is null && File.ReadAllText(variantSource) is var text && text.Contains("=> 3") && text.Contains("=> 5")
					? (true, "PASS  (each member edited through its own project, one batch through both refused)")
					: (false, $"FAIL  (the member was not edited through its project's directory: {alpha?.ToJsonString()})");
			}),
		};
		
		// Creates a config file through the solution and says whether that flagged a reload. The
		// reload is then let run, so that the test after it starts with none pending.
		async Task<(bool pass, string message)> CreatedConfigFlagsReload(string relative, string content)
		{
			var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = fx.PathOf(relative), content, createNew = true, projectPath = solution });
			
			if(ErrorOf(written) is { } writeError)
				
				return (false, $"FAIL  (the config was not created: {writeError})");
			
			var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution });
			
			if(drift?["reload_pending"]?.GetValue<bool>() != true)
				
				return (false, $"FAIL  (no reload is pending after the config was created: {drift?.ToJsonString()})");
			
			// One reload is not the end of it: a config that is a document after it was written
			// in the two seconds before it, and the scan that follows a reload takes such a
			// document for a change it missed, which flags a second one. So the reloads are let
			// run until none is pending on two looks in a row, each later than the watcher's debounce.
			var settled = 0;
			
			for(var attempt = 0; attempt < 30 && settled < 2; attempt++) {
				
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = solution, take = 0 });
				await Task.Delay(600);
				
				settled = NonePending(await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution })) ? settled + 1 : 0;
			}
			
			return settled < 2
				? (false, "FAIL  (a reload is still pending after thirty calls that need the compilation, so the next test would show nothing)")
				: (true, "PASS  (a reload was pending, and has run)");
		}
		
		// An analyzer config applies to the source files below it, so a new one above a folder the
		// project compiles from changes that project's options, though the folder is no project's
		// directory.
		tests.Add(new("repository root: a new analyzer config above a source folder outside the root flags a reload",
			() => CreatedConfigFlagsReload("repo/shared/.editorconfig", "root = true\n")));
		
		// A global config has no directory it applies from: a project names it, often by a pattern
		// (EditorConfigFiles Include="../../eng/*.globalconfig"), which only MSBuild evaluates. So
		// a new one is an input wherever it lies, as a props file is.
		tests.Add(new("repository root: a new global config anywhere in the repository flags a reload",
			() => CreatedConfigFlagsReload("repo/eng/Options.globalconfig", "is_global = true\n")));
		
		// The same for a workspace without a project: an edited file outside its root was added to
		// its one compilation as a document, with its types, until the server started again.
		tests.Add(new("repository root: an AdhocWorkspace does not take in a source file edited outside its root", async () =>
		{
			if(ErrorOf(await Replace(foreign, "ForeignThing", "ForeignEdited", worktreeRoot)) is { } editError)
				
				return (false, $"FAIL  (the file was not edited: {editError})");
			
			var types = (await ctx.CallToolJsonAsync("roslyn_list_types", new { projectPath = worktreeRoot }))?.ToJsonString() ?? "";
			
			// The workspace's own type must be there, or the absence of the other shows nothing.
			return !types.Contains("WorktreeThing") ? (false, $"FAIL  (the workspace's own type is not listed: {types})")
				: types.Contains("ForeignEdited")   ? (false, "FAIL  (the edited file's type is in the workspace's compilation)")
				: (true, "PASS  (edited, and not a document of the workspace)");
		}));
		
		// What it does take in: an analyzer config created above its root. The load reads the
		// configs of every directory above the root, so one created there by a write of the
		// server's own, which the boundary now allows, must be a document at once and not only
		// after the next start. A tracked document is read from the workspace, which is how it shows.
		tests.Add(new("repository root: an AdhocWorkspace takes in an analyzer config created above its root", async () =>
		{
			var config  = fx.PathOf("wt/.editorconfig");
			var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = config, content = "root = true\n", createNew = true, projectPath = worktreeRoot });
			
			if(ErrorOf(written) is { } writeError)
				
				return (false, $"FAIL  (the config was not created: {writeError})");
			
			var read = await Read(config, worktreeRoot);
			
			return read?["source"]?.GetValue<string>() == "roslyn"
				? (true, "PASS  (created, and a document of the workspace)")
				: (false, $"FAIL  (the config is not read from the workspace: {read?.ToJsonString() ?? "no result"})");
		}));
		
		// The other side of the reload rule, and last, since it leaves a reload pending: a props
		// file is an input wherever it lies in the repository. Which file imports it is MSBuild's
		// knowledge, and a workspace that missed the change would be wrong without a sign.
		tests.Add(new("repository root: an edit of a props file beside the solution's directory flags a reload", async () =>
		{
			if(ErrorOf(await Replace(imported, "1.0.0", "2.0.0", solution)) is { } editError)
				
				return (false, $"FAIL  (the props file was not edited: {editError})");
			
			var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution });
			
			return drift?["reload_pending"]?.GetValue<bool>() == true
				? (true, "PASS  (a reload is pending)")
				: (false, $"FAIL  (no reload is pending after the edit: {drift?.ToJsonString()})");
		}));
		
		return new TestGroup($"Repository Root ({tests.Count} tests)", tests, Teardown: () =>
		{
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
