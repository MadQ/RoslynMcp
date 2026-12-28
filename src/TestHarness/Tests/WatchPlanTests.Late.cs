using System.Text.Json.Nodes;

/// <summary>
///     A directory that is never watched and appears after the load (#312): an <c>npm install</c> while
///     the server runs. The watch plan was made without it, so on Linux the recursive watcher above it
///     took a watch for every directory in it, of a number each user has only so many of, for events
///     that are all dropped. The server now splits its watchers around it.
///     <para>
///         The fixtures are directories of loose source files, each an AdhocWorkspace. In a project a
///         reload reads every file from disk again, and one change that is noticed would cover for
///         another that was not; an AdhocWorkspace has a new file only when that file was reported or
///         found. They are loaded in a server of the group's own, since the watches are counted for the
///         whole process.
///     </para>
/// </summary>
static partial class WatchPlanTests
{
	// Directories in each node_modules made here: far above the few watches a split may add.
	const int Installed = 300;
	
	static async Task<(TestCase[] Tests, Func<Task> TeardownAsync)> BuildLateAsync(TestContext ctx)
	{
		var made   = TestFixtures.NewAdhocDir("LateMade");
		var moved  = TestFixtures.NewAdhocDir("LateMoved");
		var tight  = TestFixtures.NewAdhocDir("LateTight");
		var staged = TestFixtures.NewAdhocDir("LateStaged");
		var held   = new List<FileSystemWatcher>();
		
		// A project, unlike the others: only there does an edit go through MSBuildWorkspace.
		var edited = TestFixtures.NewMsBuildProject("LateEdited", targetFrameworks: "net10.0");
		
		FixtureProject[] loaded = [made, moved, tight, edited];
		
		foreach(var fx in loaded) {
			
			fx.Write("src/app/Probe.cs", "class Probe { }\n");
			fx.Write("src/lib/Other.cs", "class Other { }\n");
		}
		
		// Makes the swap of the watchers last: the one on src/lib is started before the one on src/app,
		// and on Linux takes a watch for each of these directories first.
		for(var i = 0; i < 3000; i++)
			Directory.CreateDirectory(made.PathOf($"src/lib/wide/d{i}"));
		
		var logDir  = Path.Combine(TestFixtures.TempRoot, "logs");
		var logStem = $"watchplans-{Guid.NewGuid():N}";
		
		var (process, server) = await DefaultWorkspaceTests.StartServerLoggingToAsync(ctx, made.Dir, Path.Combine(logDir, $"{logStem}.log"));
		
		var pid = server is null ? 0 : (await server.CallToolJsonAsync("roslyn_info", new { }))?["pid"]?.GetValue<int>() ?? 0;
		
		string[] Lines(FixtureProject fx) => WatchLinesOf(logDir, $"{logStem}*", fx);
		
		async Task<bool> SaysAsync(FixtureProject fx, string text)
		{
			var deadline = DateTime.UtcNow.AddSeconds(20);
			
			while(!Lines(fx).Any(line => line.Contains(text, StringComparison.Ordinal))) {
				
				if(DateTime.UtcNow > deadline)
					
					return false;
				
				await Task.Delay(100);
			}
			
			return true;
		}
		
		async Task<HashSet<string>> TypesAsync(FixtureProject fx)
		{
			var known = new HashSet<string>();
			
			for(var skip = 0; ; skip += 200) {
				
				var answer = await server!.CallToolJsonAsync("roslyn_list_types", new { projectPath = fx.Dir, skip, take = 200 });
				
				// Each type is its signature: "internal class Probe".
				if(answer?["types"]?.AsArray() is { } types)
					known.UnionWith(types.Select(type => type?.GetValue<string>().Split(' ', '.')[^1] ?? ""));
				
				if(answer?["has_more"]?.GetValue<bool>() != true)
					
					return known;
			}
		}
		
		// The types not known after a minute. An AdhocWorkspace takes new files in one by one, and a list
		// asked for meanwhile has only the first of them: some hundreds take seconds, far more than the
		// debounce. A test that passes does not wait longer than it takes.
		async Task<string[]> MissingAsync(FixtureProject fx, params string[] names)
		{
			var deadline = DateTime.UtcNow.AddSeconds(60);
			
			while(true) {
				
				var known   = await TypesAsync(fx);
				var missing = names.Where(name => !known.Contains(name)).ToArray();
				
				if(missing.Length == 0 || DateTime.UtcNow > deadline)
					
					return missing;
				
				await Task.Delay(250);
			}
		}
		
		// The inotify watches the server holds: one line per watch in the information of each open file.
		int Watches()
		{
			var count = 0;
			
			foreach(var file in Directory.EnumerateFiles($"/proc/{pid}/fdinfo"))
				try {
					count += File.ReadLines(file).Count(line => line.StartsWith("inotify wd", StringComparison.Ordinal));
				}
				catch(IOException) {
					// Closed since it was listed.
				}
			
			return count;
		}
		
		// Loads a fixture and waits for its watchers. Null when that went well.
		async Task<string?> LoadAsync(FixtureProject fx)
		{
			if(server is null || pid == 0)
				
				return "the group's own server did not answer";
			
			if(await MissingAsync(fx, "Probe", "Other") is { Length: > 0 })
				
				return "the fixture did not load";
			
			return await SaysAsync(fx, "1/1 watch root(s) live (root)") ? null : $"the fixture is not watched by one watcher: {string.Join(" | ", Lines(fx))}";
		}
		
		static void Install(string directory)
		{
			for(var i = 1; i <= Installed; i++)
				Directory.CreateDirectory(Path.Combine(directory, "node_modules", $"p{i % 20}", $"d{i}"));
		}
		
		// The watches a split may add are those on the few directories beside the new one.
		string? TooManyWatches(int before)
		{
			if(!OperatingSystem.IsLinux())
				
				return null;
			
			var after = Watches();
			
			return after <= before + 20 ? null : $"{before} watches before the install and {after} after it";
		}
		
		async Task<(bool pass, string msg)> Checked(Func<Task<string?>> body, FixtureProject fx)
			=> await body() is { } failure
				? (false, $"FAIL  ({failure}; watch lines: {string.Join(" | ", Lines(fx))})")
				: (true, "PASS")
		;
		
		// Files are written every few milliseconds from before the install until after the split, which is
		// what makes the swap of the watchers visible: it takes a moment (see src/lib/wide), and a file
		// that falls between the old ones and the new ones is known only if the scan after the swap finds
		// it. Then one file in a directory the plan knew and one in a new directory, for the new watchers
		// alone. The source file inside node_modules must not become known, before or after.
		Task<(bool pass, string msg)> RunMade() => Checked(async () =>
		{
			if(await LoadAsync(made) is { } notLoaded)
				
				return notLoaded;
			
			var before  = OperatingSystem.IsLinux() ? Watches() : 0;
			var written = new List<string>();
			var done    = false;
			
			var writing = Task.Run(async () =>
			{
				while(!Volatile.Read(ref done)) {
					
					var name = $"During{written.Count}";
					
					made.Write($"src/app/{name}.cs", $"class {name} {{ }}\n");
					written.Add(name);
					
					await Task.Delay(5);
				}
			});
			
			Install(made.PathOf("src/app"));
			made.Write("src/app/node_modules/Stray.cs", "class Stray { }\n");
			
			var split = await SaysAsync(made, "split around a directory that appeared");
			
			await Task.Delay(500);
			Volatile.Write(ref done, true);
			await writing;
			
			if(!split)
				
				return "the watchers were not split";
			
			if(TooManyWatches(before) is { } tooMany)
				
				return tooMany;
			
			made.Write("src/lib/After.cs", "class After { }\n");
			made.Write("src/fresh/Fresh.cs", "class Fresh { }\n");
			made.Write("src/app/node_modules/Stray2.cs", "class Stray2 { }\n");
			
			if(await MissingAsync(made, [..written, "After", "Fresh"]) is { Length: > 0 } missing)
				
				return $"{missing.Length} not noticed: {string.Join(", ", missing.Take(10))} (of {written.Count} written during the split and 2 after it)";
			
			return (await TypesAsync(made)).Overlaps(["Stray", "Stray2"]) ? "a source file in node_modules became known" : null;
		}, made);
		
		// A package moved in with its node_modules already in it raises one event, for the package: nothing
		// names the directory in it. Its own source file is there to show that the package was taken in.
		Task<(bool pass, string msg)> RunMoved() => Checked(async () =>
		{
			if(await LoadAsync(moved) is { } notLoaded)
				
				return notLoaded;
			
			var before = OperatingSystem.IsLinux() ? Watches() : 0;
			
			staged.Write("package/Packed.cs", "class Packed { }\n");
			Install(staged.PathOf("package"));
			Directory.Move(staged.PathOf("package"), moved.PathOf("src/package"));
			
			if(!await SaysAsync(moved, "split around a directory that appeared"))
				
				return "the watchers were not split";
			
			if(TooManyWatches(before) is { } tooMany)
				
				return tooMany;
			
			moved.Write("src/package/Later.cs", "class Later { }\n");
			
			return await MissingAsync(moved, "Packed", "Later") is { Length: > 0 } missing ? $"not noticed: {string.Join(", ", missing)}" : null;
		}, moved);
		
		// A split takes several watchers where there was one, and on Linux each is an inotify instance, of
		// which a user has 128 by default. The harness takes all that are left, so the split is refused
		// after its first: the one watcher from before must be back, and a file written then be noticed.
		async Task<(bool pass, string msg)> RunTight()
		{
			if(!OperatingSystem.IsLinux())
				
				return Skip.NotApplicable("the inotify instance limit exists on Linux only");
			
			if(await LoadAsync(tight) is { } notLoaded)
				
				return (false, $"FAIL  ({notLoaded})");
			
			try {
				
				var most    = int.Parse(File.ReadAllText("/proc/sys/fs/inotify/max_user_instances").Trim()) + 64;
				var refused = false;
				
				while(!refused && held.Count < most) {
					
					var watcher = new FileSystemWatcher(staged.Dir);
					
					try {
						watcher.EnableRaisingEvents = true;
						held.Add(watcher);
					}
					catch(IOException) {
						
						watcher.Dispose();
						refused = true;
					}
				}
				
				if(!refused)
					
					return Skip.NotApplicable($"the system gave {held.Count} inotify instances and refused none");
				
				Install(tight.PathOf("src/app"));
				
				return await Checked(async () =>
				{
					if(!await SaysAsync(tight, "so the ones before it are back"))
						
						return "the split was not taken back";
					
					tight.Write("src/lib/Still.cs", "class Still { }\n");
					
					if(await MissingAsync(tight, "Still") is { Length: > 0 })
						
						return "a new file was not noticed after the split was taken back";
					
					var drift = await server!.CallToolJsonAsync("roslyn_check_drift", new { projectPath = tight.Dir });
					
					return drift?["unwatched_roots"]?.AsArray() is { Count: > 0 } ? $"directories are listed as unwatched: {drift}" : null;
				}, tight);
			}
			finally {
				Release();
			}
		}
		
		// An edit used to stop the watchers and start them again (#311), which on Linux adds every watch of
		// the workspace anew. The directories give the project a number of watches worth losing; the count
		// is taken while the edits run, and after them, and must be the one from before each time.
		async Task<(bool pass, string msg)> RunEdited()
		{
			if(!OperatingSystem.IsLinux())
				
				return Skip.NotApplicable("watches are counted per directory on Linux only");
			
			for(var i = 0; i < 100; i++)
				Directory.CreateDirectory(edited.PathOf($"src/lib/wide/d{i}"));
			
			return await Checked(async () =>
			{
				if(await LoadAsync(edited) is { } notLoaded)
					
					return notLoaded;
				
				var before = Watches();
				var counts = new List<int>();
				var done   = false;
				
				var counting = Task.Run(async () =>
				{
					while(!Volatile.Read(ref done)) {
						
						counts.Add(Watches());
						await Task.Delay(5);
					}
				});
				
				var applied = 0;
				
				for(var i = 0; i < 5; i++) {
					
					var answer = await server!.CallToolJsonAsync("roslyn_replace_in_file", new { projectPath = edited.Csproj, filePath = "src/app/Probe.cs", pattern = "class Probe {", replacement = $"class Probe {{ int f{i};" });
					
					if(answer?["applied"]?.GetValue<bool>() == true)
						applied++;
				}
				
				await Task.Delay(1000);
				Volatile.Write(ref done, true);
				await counting;
				
				if(applied != 5 || before < 100)
					
					return $"precondition: {applied} of 5 edits applied, {before} watches before them";
				
				return counts.All(count => count == before) ? null : $"{before} watches before the edits, between {counts.Min()} and {counts.Max()} during and after them";
			}, edited);
		}
		
		void Release()
		{
			foreach(var watcher in held)
				watcher.Dispose();
			
			held.Clear();
		}
		
		TestCase[] tests = [
			new("watch plans: a node_modules made after the load is not watched, and no change beside it is missed", RunMade),
			new("watch plans: a package moved in with its node_modules is watched without it", RunMoved),
			new("watch plans: a split that cannot get its watchers leaves the ones there were", RunTight),
			new("watch plans: an edit in a project adds and removes no watch", RunEdited),
		];
		
		return (tests, async () =>
		{
			Release();
			await DefaultWorkspaceTests.StopServerAsync(process, server);
			
			foreach(var fx in loaded)
				fx.Dispose();
			
			staged.Dispose();
		});
	}
	
	/// <summary>The messages of a server log's watch lines for one fixture, found by its directory's name.</summary>
	static string[] WatchLinesOf(string logDir, string logGlob, FixtureProject fx)
	{
		if(!ServerLog.TryRead(logDir, logGlob, 1, out var lines, out _))
			
			return [];
		
		var name = Path.GetFileName(fx.Dir);
		
		return [..
			lines.Where(line => line.Contains(name, StringComparison.Ordinal) && line.Contains("\"message\":\"Watch — ", StringComparison.Ordinal))
				.Select(line => {
					
					try {
						
						return JsonNode.Parse(line)?["message"]?.GetValue<string>() ?? line;
					}
					catch(System.Text.Json.JsonException) {
						
						return line;
					}
				})
		];
	}
}
