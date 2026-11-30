using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
///     <c>roslyn_ignore</c> (#545): the rules for the directories the server stays out of, listed
///     with their sources, asked about one directory, and changed while a session runs. Before,
///     "ignore that directory" was an edit of <c>.madq_roslynmcp.json</c> by hand and a restart
///     of the server, because the config file was read once per process.
///     <para>
///         Four servers of their own, each started on a fixture of plain directories with a text
///         file in each, so that what a listing sees can be told by path and nothing has to load:
///     </para>
///     <list type="bullet">
///         <item>
///             The <b>main</b> one, on a root whose config file has three keys with
///             <c>ignore</c> in the middle, so a rewrite that loses a key or moves one shows.
///             Its tests run in order and each leaves the file as the next expects it; the group
///             is run whole.
///         </item>
///         <item>
///             One with <c>ROSLYNMCP_IGNORE</c> set, which replaces the file's list: a change
///             there must be refused, since it would change nothing the server does.
///         </item>
///         <item>
///             One whose root lies <b>below</b> the config file's directory: the file in effect
///             is outside the workspace and must not be written, and no new file may appear in
///             the root, where it would replace the one above with all its other keys.
///         </item>
///         <item>
///             One on a root of three solutions (#501), which is no workspace: the write goes
///             through the root itself, and the solutions of the set are found again afterwards.
///         </item>
///     </list>
///     <para>
///         Every other server has <c>ROSLYNMCP_IGNORE</c> set to nothing, since a server inherits
///         the harness's environment and a developer's shell may hold one. Nothing is mocked; the
///         checks read the listing the server answers and the config file on disk.
///     </para>
/// </summary>
static class IgnoreToolTests
{
	const string ConfigName = ".madq_roslynmcp.json";
	const string Project    = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
	
	static readonly Dictionary<string, string> NoOverride = new() { ["ROSLYNMCP_IGNORE"] = "" };
	
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		// ── The main fixture ────────────────────────────────────────────────
		var fx = TestFixtures.NewAdhocDir("IgnoreTool");
		
		foreach(var file in (string[]) ["keep/k.txt", "gen/g.txt", "sub/gen/s.txt", "docs/api/a.txt", "docs/guide/g.txt", "packages/Wanted/w.txt", "packages/Other/o.txt", "dist/d.txt", "old/o.txt", "late/1.txt", "late/2.txt", "late/3.txt"])
			fx.Write(file, "text\n");
		
		fx.Write(".gitignore", "dist/\n");
		
		// A source file in a directory that is hidden later: the workspace of this root holds
		// it as a document, and the rules steer walks of the directories, not what a workspace
		// compiles.
		fx.Write("docs/api/Api.cs", "class ApiTypeOfIgnoreTool { }\n");
		
		var configPath = fx.Write(ConfigName, "{\n  \"elicit\": true,\n  \"ignore\": [\"old\"],\n  \"workspace\": \"adhoc\"\n}\n");
		
		// ── The override fixture ────────────────────────────────────────────
		var over = TestFixtures.NewAdhocDir("IgnoreToolOverride");
		
		over.Write("a/a.txt", "text\n");
		
		var overConfig = over.Write(ConfigName, "{ \"ignore\": [\"a\"] }\n");
		
		// ── The config file above the root ──────────────────────────────────
		var above = TestFixtures.NewAdhocDir("IgnoreToolAbove");
		
		above.Write("inner/hid/h.txt", "text\n");
		above.Write("inner/vis/v.txt", "text\n");
		
		var aboveConfig = above.Write(ConfigName, "{ \"ignore\": [\"inner/hid\"] }\n");
		var innerRoot   = above.PathOf("inner");
		
		// ── A root of three solutions ─────────────────────────────────────────
		var set = TestFixtures.NewAdhocDir("IgnoreToolSet");
		
		// Three, so that the root is still a set with one of them ignored: with two, hiding one
		// leaves a single solution, the root is then an ordinary workspace, and a search of it
		// is answered from documents and not by the walk a set makes.
		foreach(var name in (string[]) ["Alpha", "Beta", "Gamma"]) {
			
			set.Write($"{name}/{name}.slnx", "<Solution>\n  <Project Path=\"P/P.csproj\" />\n</Solution>\n");
			set.Write($"{name}/P/P.csproj", Project);
			set.Write($"{name}/P/{name}.cs", $"namespace {name};\n\npublic class {name}Type {{ }}\n");
		}
		
		// The root is a repository that ignores a repository in it by name, as such roots do. That
		// has no say over what a set lists, and the tool must not report it as a rule in effect.
		set.Write(".gitignore", "Alpha/\n");
		
		static string Log(string label) => Path.Combine(TestFixtures.TempRoot, "logs", $"ignoretool-{label}-{Guid.NewGuid():N}.log");
		
		var (mainProcess,  main)        = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, fx.Dir,    Log("main"),  NoOverride, $"--root \"{fx.Dir}\"");
		var (overProcess,  overServer)  = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, over.Dir,  Log("over"),  new Dictionary<string, string> { ["ROSLYNMCP_IGNORE"] = "elsewhere" }, $"--root \"{over.Dir}\"");
		var (aboveProcess, aboveServer) = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, innerRoot, Log("above"), NoOverride, $"--root \"{innerRoot}\"");
		var (setProcess,   setServer)   = await DefaultWorkspaceTests.StartServerWithArgsAsync(ctx, set.Dir,   Log("set"),   NoOverride, $"--root \"{set.Dir}\"");
		
		static (bool pass, string msg) Verdict(bool pass, string detail, Stopwatch sw)
			=> (pass, pass ? $"PASS  [{sw.ElapsedMilliseconds}ms]" : $"FAIL  ({detail}) [{sw.ElapsedMilliseconds}ms]");
		
		static string Show(JsonNode? node) => node?.ToJsonString() ?? "null";
		
		// Every call names its server's root: a root of plain directories has no default workspace,
		// and the tool answers for the root a call names, as the listings below do.
		Task<JsonNode?> Ignore(TestContext server, object args)
		{
			var arguments = JsonSerializer.SerializeToNode(args)!.AsObject();
			
			arguments["projectPath"] = ReferenceEquals(server, main) ? fx.Dir
				: ReferenceEquals(server, overServer)                 ? over.Dir
				: ReferenceEquals(server, aboveServer)                ? innerRoot
				: set.Dir;
			
			return server.CallToolJsonAsync("roslyn_ignore", arguments);
		}
		
		// Every .txt file a listing of the root answers, with forward slashes.
		static async Task<string[]> ListedAsync(TestContext server, string root)
		{
			var listing = await server.CallToolJsonAsync("roslyn_list_files", new { projectPath = root, pattern = "**/*.txt", take = 500 });
			
			return [..(listing?["files"]?.AsArray() ?? []).Select(file => file!.GetValue<string>().Replace('\\', '/'))];
		}
		
		// The config file's ignore list and the order of its keys, as it stands on disk.
		(string[] Ignore, string[] Keys) OnDisk(string path)
		{
			var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
			
			return ([..(root["ignore"]?.AsArray() ?? []).Select(item => item!.GetValue<string>())], [..root.Select(pair => pair.Key)]);
		}
		
		List<TestCase> tests = [
			
			// Each rule with where it comes from: without the source an agent cannot tell a rule
			// it may change (the config file's) from one it may not (built-in, .gitignore). One
			// entry per source is asked for, each of which only that source has.
			new("ignore tool: list names every rule with its source", async () => {
				
				var sw     = Stopwatch.StartNew();
				var result = await Ignore(main!, new { action = "list" });
				var groups = result?["rules"]?.AsArray() ?? [];
				
				bool Has(string sourcePart, string entry)
					=> groups.Any(group => group?["source"]?.GetValue<string>().Contains(sourcePart) == true
						&& group["entries"]?.AsArray().Any(item => item?.GetValue<string>() == entry) == true);
				
				return Verdict(Has("built-in", "node_modules") && Has("build output", "obj") && Has($"config file {ConfigName}", "old") && Has(".gitignore", "dist")
					&& result?["config_file"]?.GetValue<string>() == ConfigName,
					$"expected node_modules as built-in, obj as build output, old from the config file and dist from .gitignore; got {Show(result)}", sw);
			}),
			
			// "Why can't I see this directory": dist is hidden by the .gitignore, which counts for
			// listing only, and packages/Wanted by the built-in name of its parent, which an
			// exception can lift. The answer names the rule at the directory it applies to, says
			// how far the hiding goes, and what to add to bring the directory back.
			new("ignore tool: list with a path says what hides a directory and how to bring it back", async () => {
				
				var sw     = Stopwatch.StartNew();
				var dist   = await Ignore(main!, new { action = "list", path = "dist" });
				var wanted = await Ignore(main!, new { action = "list", path = "packages/Wanted" });
				var keep   = await Ignore(main!, new { action = "list", path = "keep" });
				
				var distRule   = dist?["rules_on_path"]?.AsArray().FirstOrDefault();
				var wantedRule = wanted?["rules_on_path"]?.AsArray().FirstOrDefault();
				
				return Verdict(
					dist?["state"]?.GetValue<string>() == "hidden" && distRule?["source"]?.GetValue<string>() == ".gitignore"
					&& dist["hidden_from"]?.GetValue<string>().Contains("only") == true
					&& wanted?["state"]?.GetValue<string>() == "hidden" && wantedRule?["source"]?.GetValue<string>() == "built-in" && wantedRule["directory"]?.GetValue<string>() == "packages"
					&& wanted["hint"]?.GetValue<string>().Contains("'!packages/Wanted'") == true
					&& keep?["state"]?.GetValue<string>() == "visible" && keep["rules_on_path"]?.AsArray().Count == 0,
					$"dist: {Show(dist)}; packages/Wanted: {Show(wanted)}; keep: {Show(keep)}", sw);
			}),
			
			// The headline: a path is added and the very next listing leaves the directory out,
			// in the same server process. The file must still have its three keys in their order,
			// with the new entry behind the old one, and the answer must carry the token that
			// undoes the write. It must not promise more than the rules do: the source file in
			// the directory is a document of the loaded workspace, a search of C# source still
			// finds it, and the answer has to say that such files are still searched.
			new("ignore tool: an added path hides its directory at once and keeps the rest of the file", async () => {
				
				var sw     = Stopwatch.StartNew();
				var before = await ListedAsync(main!, fx.Dir);
				var result = await Ignore(main!, new { action = "add", entry = "docs/api" });
				var after  = await ListedAsync(main!, fx.Dir);
				var disk   = OnDisk(configPath);
				var source = await main!.CallToolJsonAsync("roslyn_search_files", new { projectPath = fx.Dir, pattern = "ApiTypeOfIgnoreTool" });
				
				return Verdict(
					before.Contains("docs/api/a.txt") && !after.Contains("docs/api/a.txt") && after.Contains("docs/guide/g.txt")
					&& source?["files"]?.AsArray().Count == 1 && result?["_caution"]?.GetValue<string>().Contains("still searched") == true
					&& result?["applied"]?.GetValue<bool>() == true && result["backup_token"] is not null
					&& disk.Ignore.SequenceEqual(["old", "docs/api"]) && disk.Keys.SequenceEqual(["elicit", "ignore", "workspace"]),
					$"listed before: {before.Contains("docs/api/a.txt")}, after: {after.Contains("docs/api/a.txt")}; ignore on disk: {string.Join(", ", disk.Ignore)}; keys: {string.Join(", ", disk.Keys)}; answer: {Show(result)}", sw);
			}),
			
			// A name is every directory of that name, which is more than "ignore ./gen" sounds
			// like: the entry is taken as said, written as the name it is, and the answer has to
			// say "at any depth", since the agent reports the effect to the user.
			new("ignore tool: an added name hides every directory of that name and says so", async () => {
				
				var sw     = Stopwatch.StartNew();
				var result = await Ignore(main!, new { action = "add", entry = "./gen/" });
				var after  = await ListedAsync(main!, fx.Dir);
				
				return Verdict(
					!after.Contains("gen/g.txt") && !after.Contains("sub/gen/s.txt") && after.Contains("keep/k.txt")
					&& result?["entry"]?.GetValue<string>() == "gen" && result["effect"]?.GetValue<string>().Contains("at any depth") == true
					&& OnDisk(configPath).Ignore.SequenceEqual(["old", "docs/api", "gen"]),
					$"listed: {string.Join(", ", after)}; answer: {Show(result)}", sw);
			}),
			
			// An exception brings one directory of a tree back that a built-in name hides whole:
			// the directory named is listed, its sibling is not.
			new("ignore tool: an added exception brings one directory back", async () => {
				
				var sw     = Stopwatch.StartNew();
				var result = await Ignore(main!, new { action = "add", entry = "!packages/Wanted" });
				var after  = await ListedAsync(main!, fx.Dir);
				
				return Verdict(
					after.Contains("packages/Wanted/w.txt") && !after.Contains("packages/Other/o.txt") && result?["applied"]?.GetValue<bool>() == true,
					$"listed: {string.Join(", ", after)}; answer: {Show(result)}", sw);
			}),
			
			// The same entry in another spelling is the entry: nothing is written, the file is
			// byte for byte what it was, and the answer is no error.
			new("ignore tool: an entry that is already there writes nothing", async () => {
				
				var sw     = Stopwatch.StartNew();
				var bytes  = File.ReadAllBytes(configPath);
				var result = await Ignore(main!, new { action = "add", entry = "docs\\api\\" });
				
				return Verdict(
					result?["applied"]?.GetValue<bool>() == false && result["error"] is null && File.ReadAllBytes(configPath).SequenceEqual(bytes),
					$"answer: {Show(result)}", sw);
			}),
			
			// The way back: the entry leaves the file and the directory is listed again at once.
			new("ignore tool: a removed entry shows its directory again at once", async () => {
				
				var sw     = Stopwatch.StartNew();
				var result = await Ignore(main!, new { action = "remove", entry = "docs/api" });
				var after  = await ListedAsync(main!, fx.Dir);
				
				return Verdict(
					after.Contains("docs/api/a.txt") && result?["applied"]?.GetValue<bool>() == true && !OnDisk(configPath).Ignore.Contains("docs/api"),
					$"listed docs/api/a.txt: {after.Contains("docs/api/a.txt")}; ignore on disk: {string.Join(", ", OnDisk(configPath).Ignore)}; answer: {Show(result)}", sw);
			}),
			
			// What cannot be written is refused with the reason, and the file stays as it was.
			// A path out of the root and an exception for build output are entries the parser
			// would drop; a rule from the built-in list or the .gitignore is not in the file to
			// be removed, and the refusal has to say where it comes from, since the agent was
			// asked to bring a directory back and needs the other way to do it.
			new("ignore tool: an entry that cannot be written is refused with the reason", async () => {
				
				var sw    = Stopwatch.StartNew();
				var bytes = File.ReadAllBytes(configPath);
				
				var outside   = await Ignore(main!, new { action = "add",    entry = "../elsewhere" });
				var output    = await Ignore(main!, new { action = "add",    entry = "!src/bin" });
				var builtIn   = await Ignore(main!, new { action = "remove", entry = "node_modules" });
				var gitIgnore = await Ignore(main!, new { action = "remove", entry = "dist" });
				
				static string Text(JsonNode? node, string key) => node?[key]?.GetValue<string>() ?? "";
				
				return Verdict(
					Text(outside, "error") == "invalid_entry" && Text(outside, "message").Contains("'..'")
					&& Text(output, "error") == "invalid_entry" && Text(output, "message").Contains("'bin'")
					&& Text(builtIn, "error") == "not_in_config" && Text(builtIn, "message").Contains("built-in")
					&& Text(gitIgnore, "error") == "not_in_config" && Text(gitIgnore, "message").Contains(".gitignore")
					&& File.ReadAllBytes(configPath).SequenceEqual(bytes),
					$"outside: {Show(outside)}; output: {Show(output)}; built-in: {Show(builtIn)}; .gitignore: {Show(gitIgnore)}", sw);
			}),
			
			// A page kept from before a change was listed under the old rules. Its token must not
			// serve the rest of that listing: every text file is asked for one at a time, late/
			// is hidden after the first page, and no later page may name a file of it. The pattern
			// does not name the directory, which would list it whatever the rules say.
			new("ignore tool: a page kept from before the change is not served after it", async () => {
				
				var sw    = Stopwatch.StartNew();
				var first = await main!.CallToolJsonAsync("roslyn_list_files", new { projectPath = fx.Dir, pattern = "**/*.txt", take = 1 });
				var token = first?["page_token"]?.GetValue<string>();
				
				if(token is null)
					
					return Verdict(false, $"expected a first page of one file with a token; got {Show(first)}", sw);
				
				var added = await Ignore(main!, new { action = "add", entry = "late" });
				var later = new List<string>();
				
				for(var page = 0; page < 40 && token is not null; page++) {
					
					var next = await main!.CallToolJsonAsync("roslyn_list_files", new { projectPath = fx.Dir, pattern = "**/*.txt", page_token = token });
					
					later.AddRange((next?["files"]?.AsArray() ?? []).Select(file => file!.GetValue<string>()));
					
					token = next?["page_token"]?.GetValue<string>();
				}
				
				string[] stale = [..later.Where(file => file.Replace('\\', '/').StartsWith("late/", StringComparison.Ordinal))];
				
				return Verdict(added?["applied"]?.GetValue<bool>() == true && later.Count > 0 && stale.Length == 0,
					$"pages after the change named {later.Count} file(s), of late/: {string.Join(", ", stale)}; add: {Show(added)}", sw);
			}),
			
			// The config file is read again when it changes on disk, also when the server did not
			// write it: an edit by hand takes effect without a restart. The file is rewritten
			// here with another list, and the listing is asked until it follows, for five seconds
			// at most; the cached config is compared with the disk once a second.
			new("ignore tool: an edit of the config file by hand takes effect without a restart", async () => {
				
				var sw = Stopwatch.StartNew();
				
				if(!(await ListedAsync(main!, fx.Dir)).Contains("keep/k.txt"))
					
					return Verdict(false, "precondition: keep/k.txt is not listed before the edit", sw);
				
				File.WriteAllText(configPath, "{\n  // edited by hand\n  \"ignore\": [\"keep\"],\n}\n");
				
				var hidden = false;
				
				while(!hidden && sw.ElapsedMilliseconds < 5000) {
					
					await Task.Delay(250);
					
					hidden = !(await ListedAsync(main!, fx.Dir)).Contains("keep/k.txt");
				}
				
				return Verdict(hidden, "keep/k.txt was still listed five seconds after the config file ignored it", sw);
			}),
			
			// The file now has a comment and a trailing comma, which the server's parser takes and
			// a rewrite cannot keep. The entry is still written, the answer says what was lost,
			// and the file is plain JSON afterwards with both entries.
			new("ignore tool: a rewrite that drops comments says so", async () => {
				
				var sw     = Stopwatch.StartNew();
				var result = await Ignore(main!, new { action = "add", entry = "docs/guide" });
				var text   = File.ReadAllText(configPath);
				
				return Verdict(
					result?["applied"]?.GetValue<bool>() == true && result["_caution"]?.GetValue<string>().Contains("comments") == true
					&& !text.Contains("//") && OnDisk(configPath).Ignore.SequenceEqual(["keep", "docs/guide"]),
					$"answer: {Show(result)}; file: {text}", sw);
			}),
			
			// The file as people leave it. An entry written './docs/api' is dropped by the server's
			// parser, so it is not there: adding 'docs/api' must write the entry and hide the
			// directory, where it once answered "already in the list". Taking the last entry out
			// takes the key out with it. And a file that is no JSON, or has its 'ignore' twice, is
			// refused as it is, byte for byte, with the code for a file to be corrected by hand.
			new("ignore tool: a hand-written file is read as the server reads it, and a broken one is left alone", async () => {
				
				var sw = Stopwatch.StartNew();
				
				File.WriteAllText(configPath, "{ \"ignore\": [\"./docs/api\"] }\n");
				
				var added   = await Ignore(main!, new { action = "add", entry = "docs/api" });
				var hidden  = !(await ListedAsync(main!, fx.Dir)).Contains("docs/api/a.txt");
				
				File.WriteAllText(configPath, "{ \"elicit\": true, \"ignore\": [\"only\"] }\n");
				
				var removed = await Ignore(main!, new { action = "remove", entry = "only" });
				var keys    = OnDisk(configPath).Keys;
				
				const string broken = "{ \"ignore\": [\"a\" \n", twice = "{ \"ignore\": [\"a\"], \"ignore\": [\"b\"] }\n";
				
				File.WriteAllText(configPath, broken);
				
				var onBroken   = await Ignore(main!, new { action = "add", entry = "docs/guide" });
				var brokenKept = File.ReadAllText(configPath) == broken;
				
				File.WriteAllText(configPath, twice);
				
				var onTwice   = await Ignore(main!, new { action = "add", entry = "docs/guide" });
				var twiceKept = File.ReadAllText(configPath) == twice;
				
				return Verdict(
					added?["applied"]?.GetValue<bool>() == true && hidden
					&& removed?["applied"]?.GetValue<bool>() == true && keys.SequenceEqual(["elicit"])
					&& onBroken?["error"]?.GetValue<string>() == "config_unreadable" && brokenKept
					&& onTwice?["error"]?.GetValue<string>() == "config_unreadable" && twiceKept,
					$"add beside './docs/api': {Show(added)}, hidden: {hidden}; remove of the last entry: {Show(removed)}, keys left: {string.Join(", ", keys)}; broken: {Show(onBroken)}; twice: {Show(onTwice)}", sw);
			}),
			
			// With ROSLYNMCP_IGNORE set the file's list is not in effect. An entry saved there
			// would be reported as added and change nothing, so the change is refused, the file
			// is untouched, and the list says that the file's entries do not count.
			new("ignore tool: a change is refused while the environment replaces the file's list", async () => {
				
				var sw     = Stopwatch.StartNew();
				var bytes  = File.ReadAllBytes(overConfig);
				var result = await Ignore(overServer!, new { action = "add", entry = "docs/api" });
				var list   = await Ignore(overServer!, new { action = "list" });
				
				return Verdict(
					result?["error"]?.GetValue<string>() == "ignore_overridden" && File.ReadAllBytes(overConfig).SequenceEqual(bytes)
					&& list?["hint"]?.GetValue<string>().Contains("not in effect") == true,
					$"add: {Show(result)}; list: {Show(list)}", sw);
			}),
			
			// The config file in effect lies above the root. It is outside the workspace and is
			// not written, and no file is made in the root, which would be nearer and replace
			// the one above as a whole. Its entries still apply below: inner/hid is hidden when
			// asked about as hid, and the rule is named as the file has it.
			new("ignore tool: a config file above the root is not written, and its paths are explained from the root", async () => {
				
				var sw     = Stopwatch.StartNew();
				var bytes  = File.ReadAllBytes(aboveConfig);
				var result = await Ignore(aboveServer!, new { action = "add", entry = "vis" });
				var hid    = await Ignore(aboveServer!, new { action = "list", path = "hid" });
				var rule   = hid?["rules_on_path"]?.AsArray().FirstOrDefault();
				
				return Verdict(
					result?["error"]?.GetValue<string>() == "config_above_root" && File.ReadAllBytes(aboveConfig).SequenceEqual(bytes)
					&& !File.Exists(Path.Combine(innerRoot, ConfigName))
					&& hid?["state"]?.GetValue<string>() == "hidden" && rule?["entry"]?.GetValue<string>() == "inner/hid",
					$"add: {Show(result)}; hid: {Show(hid)}", sw);
			}),
			
			// A root of several solutions is no workspace, so the write goes through the root
			// itself, and the solutions the server found below it were found before the change.
			// After Beta is ignored the server must not name its solution any more, and must
			// still know the other two, which keep the root a set. Before that, the root's .gitignore, which names Alpha: a set
			// lists Alpha all the same, so the tool must call it visible and list no rule from
			// that file.
			new("ignore tool: a name added at a root of several solutions takes its solution out of the set", async () => {
				
				var sw     = Stopwatch.StartNew();
				var before = Show((await setServer!.CallToolJsonAsync("roslyn_info", new { }))?["default_workspace"]);
				var alpha  = await Ignore(setServer!, new { action = "list", path = "Alpha" });
				var rules  = Show(await Ignore(setServer!, new { action = "list" }));
				
				if(alpha?["state"]?.GetValue<string>() != "visible" || rules.Contains(".gitignore ("))
					
					return Verdict(false, $"expected Alpha visible and no .gitignore group at a root of several solutions; Alpha: {Show(alpha)}; list: {rules}", sw);
				
				// A search over the whole root reads every file from disk, by a walk the rules
				// steer: Beta's source is found before the change and must not be after it. This
				// is where "a hidden directory's source is still searched" would be untrue.
				Task<JsonNode?> SearchBeta() => setServer!.CallToolJsonAsync("roslyn_search_files", new { projectPath = set.Dir, pattern = "BetaType" });
				
				var foundBefore = (await SearchBeta())?["files"]?.AsArray().Count;
				var result      = await Ignore(setServer!, new { action = "add", entry = "Beta" });
				var foundAfter  = (await SearchBeta())?["files"]?.AsArray().Count;
				
				if(foundBefore != 1 || foundAfter != 0)
					
					return Verdict(false, $"expected a search over the root to find Beta's source before the change and not after; files before: {foundBefore}, after: {foundAfter}; add: {Show(result)}", sw);
				
				var after  = Show((await setServer!.CallToolJsonAsync("roslyn_info", new { }))?["default_workspace"]);
				
				return Verdict(
					before.Contains("Beta.slnx") && result?["applied"]?.GetValue<bool>() == true
					&& !after.Contains("Beta.slnx") && after.Contains("Alpha.slnx") && after.Contains("Gamma.slnx") && File.Exists(set.PathOf(ConfigName)),
					$"before: {before}; add: {Show(result)}; after: {after}", sw);
			}),
		];
		
		if(main is null || overServer is null || aboveServer is null || setServer is null)
			tests = [new("ignore tool: the servers start", () => Task.FromResult((false, "FAIL  (a server did not answer initialize)")))];
		
		return new TestGroup($"Ignore Tool ({tests.Count} tests)", tests, Teardown: async () => {
			
			await DefaultWorkspaceTests.StopServerAsync(mainProcess, main);
			await DefaultWorkspaceTests.StopServerAsync(overProcess, overServer);
			await DefaultWorkspaceTests.StopServerAsync(aboveProcess, aboveServer);
			await DefaultWorkspaceTests.StopServerAsync(setProcess, setServer);
			
			fx.Dispose();
			over.Dispose();
			above.Dispose();
			set.Dispose();
		});
	}
}
