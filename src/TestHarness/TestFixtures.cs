/// <summary>
///     A throwaway project under <see cref="TestFixtures.TempRoot"/> that one test group owns for its
///     lifetime. Fixtures live here — never in <c>src/RoslynMcp</c>: a directory target resolves to the
///     repo's .slnx, so the FileSystemWatcher of every server that has the repo open (the harness's own
///     and the developer's live one) covers the whole tree, and each scratch .cs written there forced a
///     full workspace reload in both (#274). Write every fixture file before the group's first tool
///     call so the initial load includes it and no test depends on FSW timing.
/// </summary>
sealed class FixtureProject : IDisposable
{
	/// <summary>Root directory of the fixture tree.</summary>
	public string Dir { get; }
	
	/// <summary>The .csproj for MSBuild fixtures; null for an adhoc directory.</summary>
	public string? Csproj { get; }
	
	/// <summary>What to pass as <c>projectPath</c>: the .csproj when there is one, else the directory.</summary>
	public string ProjectPath => Csproj ?? Dir;
	
	internal FixtureProject(string dir, string? csproj)
	{
		Dir    = dir;
		Csproj = csproj;
	}
	
	/// <summary>Absolute path of a fixture-relative file.</summary>
	public string PathOf(string relative) => Path.Combine(Dir, relative);
	
	/// <summary>Writes a fixture file (creating parent directories) and returns its absolute path.</summary>
	public string Write(string relative, string content)
	{
		var path = PathOf(relative);
		
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
		
		return path;
	}
	
	/// <summary>Pays the workspace load now, so the group's first test measures the tool and not the load.</summary>
	public async Task WarmAsync(TestContext ctx)
	{
		await ctx.SendAsync(new { jsonrpc = "2.0", id = ctx.NextId(), method = "tools/call",
			@params = new { name = "roslyn_get_project_info", arguments = new { projectPath = ProjectPath } } });
		
		await ctx.ReceiveAsync();
	}
	
	/// <summary>
	///     Best-effort recursive delete. A leftover tree must never fail a run;
	///     <see cref="TestFixtures.SweepStale"/> picks it up next time.
	/// </summary>
	public void Dispose() => TestFixtures.DeleteTree(Dir);
}

/// <summary>What <see cref="TestFixtures.MakeCaseSensitive"/> made of a fixture directory (#391).</summary>
enum CaseSensitivity
{
	/// <summary>Names that differ only in case are two entries.</summary>
	Sensitive,
	
	/// <summary>The file system makes them one entry, and cannot be told otherwise here.</summary>
	Insensitive,
	
	/// <summary>fsutil timed out or did not start: whether it could have worked is unknown.</summary>
	SetupFailed,
}

/// <summary>Creates and sweeps the temp fixture trees the harness groups work in.</summary>
static class TestFixtures
{
	/// <summary>Every fixture tree lives under here, so one sweep covers them all.</summary>
	public static string TempRoot { get; } = Path.Combine(Path.GetTempPath(), "RoslynMcp.TestHarness");
	
	/// <summary>
	///     An environment variable every server of the run has (set on the harness process), and its
	///     value: no path, on no machine by itself, and with a space, so that a version built from
	///     it is one MSBuild rejects and quotes (#681).
	/// </summary>
	public const string ProbeVariable = "ROSLYNMCP_HARNESS_PROBE";
	
	/// <summary>The value of <see cref="ProbeVariable"/>.</summary>
	public const string ProbeValue = "harness probe 681";
	
	/// <summary>
	///     A .csproj path that never exists — a deterministic workspace-resolution failure for tests that
	///     assert a tool returns a structured error rather than crashing. An empty projectPath no longer
	///     serves: it now resolves to the server's default workspace (#295).
	/// </summary>
	public static string MissingProjectPath { get; } = Path.Combine(TempRoot, "does-not-exist", "Missing.csproj");
	
	// Exact scratch names older harness binaries wrote into the dogfood project. Swept so a run of an
	// old build, or a killed run, cannot leave a broken .cs that fails the next server build.
	static readonly HashSet<string> LegacyDogfoodScratchFiles = new(StringComparer.OrdinalIgnoreCase) {
		"_BuildDiagnosticsTest_.cs",
		"_CodeFixCreated_.cs",
		"_CodeFixFixture_.cs",
		"_CodeFixFixture_.g.cs",
		"_CodeFixRemoved_.cs",
		"_CodeFixSecond_.cs",
		"_FileRenameFixture_.cs",
		"_FileRenameRenamed_.cs",
		"_Other_.cs",
		"_ReloadProbe_.cs",
		"_RenameFixture_.cs",
		"_TypeDependenciesOperatorFixture_.cs",
		".test_code_debug.cs",
		".test_code_temp.cs",
		".test_crlf_temp.cs",
		".test_ctor_temp.cs",
		".test_escaped_ctor_temp.cs",
		".test_lf_temp.cs",
		".test_mostly_lf_mixed_temp.cs",
		".test_multi_ctor_temp.cs",
		".test_replace_temp.cs",
		".test_verbatim_temp.cs",
		".test_write_temp.cs",
		"0_FindUnusedDesignerFixture.designer.cs",
		"0_FindUnusedFixture_.cs",
		"0_FindUnusedFixture_.generated.cs",
		"0_FindUnusedSuffixFixture.g.cs",
	};
	
	/// <summary>
	///     A minimal SDK-style project. <paramref name="targetFrameworks"/> null gives a singular
	///     <c>&lt;TargetFramework&gt;</c>; a value gives the plural element, which makes <c>dotnet build</c>
	///     emit <c>[proj::TargetFramework=…]</c> contexts even for a single framework (BuildTool parses
	///     those into <c>target_frameworks</c>). <paramref name="extraProjectXml"/> is inserted verbatim
	///     between the <c>PropertyGroup</c> and the closing <c>Project</c> tag — e.g. an
	///     <c>&lt;ItemGroup&gt;&lt;AdditionalFiles Include="Notes.txt" /&gt;&lt;/ItemGroup&gt;</c> for a
	///     fixture that needs a tracked additional document.
	/// </summary>
	public static FixtureProject NewMsBuildProject(string label, string? targetFrameworks = null, string? extraProjectXml = null)
	{
		var dir    = NewDir(label);
		var csproj = Path.Combine(dir, $"{label}Fixture.csproj");
		var tfm    = targetFrameworks is null
			? "<TargetFramework>net10.0</TargetFramework>"
			: $"<TargetFrameworks>{targetFrameworks}</TargetFrameworks>";
		
		File.WriteAllText(csproj, $"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    {tfm}
			  </PropertyGroup>
			  {extraProjectXml}
			</Project>
			""");
		
		return new FixtureProject(dir, csproj);
	}
	
	/// <summary>A bare directory: resolves to an AdhocWorkspace, no MSBuild.</summary>
	public static FixtureProject NewAdhocDir(string label) => new(NewDir(label), null);
	
	/// <summary>
	///     Makes names in <paramref name="directory"/> case-sensitive where the platform allows it, and says
	///     whether they are (#391). On Windows fsutil sets the directory's flag — on an empty directory only,
	///     with no admin rights but the optional WSL feature — and directories created in it inherit it.
	///     Linux directories are case-sensitive already; a default macOS volume cannot be made so. A probe
	///     decides, not the platform or fsutil's exit code, so a case-sensitive macOS volume counts too.
	///     An fsutil that times out or cannot be started is <see cref="CaseSensitivity.SetupFailed"/>, not a
	///     platform without the feature: the tests then fail on a CI runner instead of passing unrun (#392 review).
	/// </summary>
	public static CaseSensitivity MakeCaseSensitive(string directory)
	{
		Directory.CreateDirectory(directory);
		
		if(OperatingSystem.IsWindows()) {
			
			try {
				
				using var fsutil = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", directory, "enable"]) {
					RedirectStandardOutput = true,
					RedirectStandardError  = true,
					UseShellExecute        = false,
				});
				
				if(fsutil is not null) {
					
					// Both pipes drained concurrently, so a full one cannot stall fsutil. A run that does
					// not finish is killed and the setup counted as failed: probing while fsutil may still
					// set the flag could decide either way.
					var output = fsutil.StandardOutput.ReadToEndAsync();
					var errors = fsutil.StandardError.ReadToEndAsync();
					
					if(!fsutil.WaitForExit(10_000)) {
						
						fsutil.Kill();
						fsutil.WaitForExit();
						
						return CaseSensitivity.SetupFailed;
					}
					
					Task.WaitAll(output, errors);
				}
			}
			catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
				
				return CaseSensitivity.SetupFailed;
			}
		}
		
		var probe = Path.Combine(directory, "CaseProbe");
		
		File.WriteAllText(probe, "probe\n");
		
		var sensitive = !File.Exists(Path.Combine(directory, "caseprobe"));
		
		File.Delete(probe);
		
		return sensitive ? CaseSensitivity.Sensitive : CaseSensitivity.Insensitive;
	}
	
	/// <summary>
	///     The skip for a test that needs a case-sensitive directory and has none: not applicable where the
	///     file system cannot have one (a default macOS volume, Windows without the WSL feature fsutil
	///     needs), a setup failure — which fails on a CI runner — where fsutil itself did not run.
	/// </summary>
	public static (bool pass, string message) CaseSkip(CaseSensitivity state)
		=> state == CaseSensitivity.SetupFailed
			? Skip.SetupUnavailable("fsutil could not make the fixture directory case-sensitive (timed out or did not start)")
			: Skip.NotApplicable("no case-sensitive directory here: a default macOS volume, or Windows without the WSL feature fsutil needs")
	;
	
	// Says nothing but where the search for configs ends.
	const string RootConfig = "root = true\n";
	
	/// <summary>
	///     Copies the repo's <c>global.json</c> to <see cref="TempRoot"/>, so every fixture project resolves the
	///     SDK the repo pins. Fixtures live outside the repo, so without it each one resolves the newest SDK on
	///     the machine — and a newer one than the server's MSBuild can load gives every unrestored fixture a
	///     design-time build with no references at all (it happened with a .NET 11 release candidate beside the
	///     pinned 10.0.302: every fixture group failed while the code was fine). The SDK resolver looks for
	///     <c>global.json</c> in the project's directory and each one above it, so one file covers every fixture.
	///     Written only when it differs, before any server starts: a fixture workspace counts a change to it as a
	///     reload input. Best-effort like <see cref="SweepStale"/>: another harness run may be writing the same
	///     file, and a pin that could not be written leaves the fixtures on the newest SDK, as before it existed —
	///     never a run that does not start. It also writes the <c>.editorconfig</c> that keeps a developer's
	///     own, further up, away from the fixtures (#413), on the same terms.
	/// </summary>
	public static void PinSdk(string repoRoot)
	{
		var source = Path.Combine(repoRoot, "global.json");
		var target = Path.Combine(TempRoot, "global.json");
		var config = Path.Combine(TempRoot, ".editorconfig");
		
		try {
			
			Directory.CreateDirectory(TempRoot);
			
			// Fixtures are styled by the .editorconfig files above them, an AdhocWorkspace's
			// as much as a project's (#413). One at the root of them all ends that at the
			// harness's own directory, so a config in the developer's home directory cannot
			// change what a test sees. A fixture that wants a style writes its own.
			if(!File.Exists(config) || File.ReadAllText(config) != RootConfig)
				File.WriteAllText(config, RootConfig);
			
			if(!File.Exists(source))
				
				return;
			
			var pinned = File.ReadAllText(source);
			
			if(!File.Exists(target) || File.ReadAllText(target) != pinned)
				File.WriteAllText(target, pinned);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
	}
	
	/// <summary>
	///     Removes what a killed run leaves behind: fixture trees under <see cref="TempRoot"/> (and the
	///     legacy <c>%TEMP%\RoslynMcp_CodeFix_*</c> directories) older than <paramref name="olderThan"/>,
	///     plus scratch files older harness binaries wrote into <c>src/RoslynMcp</c>. Every delete is
	///     best-effort — another harness may be mid-run in a sibling tree.
	/// </summary>
	public static void SweepStale(string repoRoot, TimeSpan olderThan)
	{
		var cutoff = DateTime.UtcNow - olderThan;
		
		// Before the trees go: a drive is judged by the age of the tree it names.
		ReleaseStaleDrives(cutoff);
		
		foreach(var dir in EnumerateStaleTrees(cutoff)) {
			
			try {
				Directory.Delete(dir, recursive: true);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				
				// A run that was killed can leave a link nobody may open (Linked Workspace, #570),
				// which only its own teardown reset. Without this the tree stayed at every start.
				if(OperatingSystem.IsWindows()) {
					
					ResetLinkEntries(dir);
					
					try {
						Directory.Delete(dir, recursive: true);
					}
					catch(Exception again) when(again is IOException or UnauthorizedAccessException) { }
				}
			}
		}
		
		var dogfood = Path.Combine(repoRoot, "src", "RoslynMcp");
		
		foreach(var file in Directory.EnumerateFiles(dogfood, "*.cs", SearchOption.TopDirectoryOnly)) {
			
			try {
				
				if(IsLegacyDogfoodScratch(file, cutoff))
					File.Delete(file);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		}
	}
	
	// Gives back the drive letters a killed run left substituted (Substituted Drive, #335): a
	// substitution lasts until logoff, and each killed run would take one more letter. Only one
	// that names a fixture tree of this harness, and only when that tree is gone or stale, so a
	// run going on beside this one keeps its drive.
	static void ReleaseStaleDrives(DateTime cutoff)
	{
		if(!OperatingSystem.IsWindows() || RunTool("subst") is not (true, var listed))
			
			return;
		
		// A line reads "Z:\: => D:\Temp\RoslynMcp.TestHarness\SubstDrive.1234".
		foreach(var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			
			if(line.Split(" => ", 2) is not [{ Length: >= 2 } drive, var target] || !target.StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase))
				continue;
			
			try {
				
				if(!Directory.Exists(target) || Directory.GetCreationTimeUtc(target) < cutoff)
					RunTool("subst", drive[..2], "/D");
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		}
	}
	
	// Puts the inherited access-control entries back on every link in a tree, one link at a time.
	// Not the tool's own walk of the tree, and not a plain recursive listing: both go through a
	// directory link, and a fixture's link can lead out of its tree. This walk lists the links and
	// enters none, and passes what it may not open.
	static void ResetLinkEntries(string tree)
	{
		var links = new System.IO.Enumeration.FileSystemEnumerable<string>(
			tree,
			(ref System.IO.Enumeration.FileSystemEntry entry) => entry.ToFullPath(),
			new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }) {
			
			ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0,
			ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0,
		};
		
		try {
			
			foreach(var link in links)
				RunTool("icacls", link, "/L", "/reset");
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
	}
	
	/// <summary>
	///     Runs a system tool (<c>icacls</c>, <c>chmod</c>, <c>whoami</c>) without a window and
	///     returns whether it ended with exit code 0, and what it printed. False when the tool is
	///     missing, fails, or has not ended after ten seconds, in which case it is stopped: a
	///     fixture that cannot be prepared is a skip, and must not hold the run.
	/// </summary>
	internal static (bool Ok, string Output) RunTool(string fileName, params string[] arguments)
	{
		try {
			
			var start = new System.Diagnostics.ProcessStartInfo(fileName) {
				UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
			};
			
			foreach(var argument in arguments)
				start.ArgumentList.Add(argument);
			
			using var process = System.Diagnostics.Process.Start(start);
			
			if(process is null)
				
				return (false, "");
			
			// Both streams at once: a tool that fills the one nobody reads never ends.
			var output = process.StandardOutput.ReadToEndAsync();
			var errors = process.StandardError.ReadToEndAsync();
			
			if(!process.WaitForExit(10_000)) {
				
				process.Kill(entireProcessTree: true);
				
				return (false, "");
			}
			
			return Task.WaitAll([output, errors], 2_000)
				? (process.ExitCode == 0, output.Result)
				: (false, "");
		}
		catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException) {
			
			return (false, "");
		}
	}
	
	/// <summary>
	///     Best-effort recursive delete of one fixture tree. A leftover must never fail a run;
	///     <see cref="SweepStale"/> picks it up next time.
	/// </summary>
	public static void DeleteTree(string dir)
	{
		try {
			
			if(Directory.Exists(dir))
				Directory.Delete(dir, recursive: true);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
	}
	

	static IEnumerable<string> EnumerateStaleTrees(DateTime cutoff)
	{
		var candidates = new List<string>();
		
		try {
			
			if(Directory.Exists(TempRoot))
				candidates.AddRange(Directory.EnumerateDirectories(TempRoot)
					.Where(static dir => !Path.GetFileName(dir).Equals("logs", StringComparison.OrdinalIgnoreCase)));
			
			candidates.AddRange(Directory.EnumerateDirectories(Path.GetTempPath(), "RoslynMcp_CodeFix_*"));
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		foreach(var dir in candidates) {
			
			DateTime created;
			
			try {
				created = Directory.GetCreationTimeUtc(dir);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				continue;
			}
			
			if(created < cutoff)
				yield return dir;
		}
	}

	static bool IsLegacyDogfoodScratch(string path, DateTime cutoff)
	{
		var fileName = Path.GetFileName(path);
		
		if(!LegacyDogfoodScratchFiles.Contains(fileName))
			return false;
		
		DateTime written;
		
		try {
			written = File.GetLastWriteTimeUtc(path);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			return false;
		}
		
		return written < cutoff;
	}
	
	static string NewDir(string label)
	{
		var dir = Path.Combine(TempRoot, $"{label}.{Guid.NewGuid():N}");
		
		Directory.CreateDirectory(dir);
		
		return dir;
	}
}
