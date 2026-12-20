using System.Text.Json.Nodes;

/// <summary>
///     Covers a project that was never restored (#399). Design-time builds run in Roslyn's BuildHost on the
///     MSBuild of whatever SDK the project's directory resolves, and a newer SDK's (11.0.100-rc.3 was seen)
///     resolves no references at all for a project with no <c>project.assets.json</c> — and reports no
///     failure. The server called that contention and recommended a restart of the server, which repeats the same load;
///     and <c>roslyn_restore_packages</c>, the actual fix, left the broken load in place, because the assets
///     file it writes is under obj\, which the watcher ignores.
///     <para>
///         An SDK that shows the symptom cannot be installed on a CI runner, so the fixture produces the
///         state the server detects directly: a project with <c>DisableImplicitFrameworkReferences</c> and no
///         references of its own loads with zero metadata references on any SDK, and has no assets file until
///         it is restored. Restoring it needs no package and no network. After the restore it still has no
///         references, but it has an assets file, so it is no longer "not restored": that is how the test sees
///         that the restore flagged a reload and the reload ran.
///     </para>
///     <para>
///         The SDK this repository pins resolves the framework's references without an assets file, and none
///         of a package's (#549): such a project has references, so the check above missed it, and the first
///         sign was an error for every type of its packages. Fixture P declares a package and is never restored
///         (so no feed is needed); it must be reported as not restored, with the remedy, from the first answer.
///     </para>
///     <para>The tests hand their state on, in order: run the group whole.</para>
/// </summary>
static class UnrestoredProjectTests
{
	/// <param name="ctx">The harness server.</param>
	/// <param name="serverLogDir">Directory the harness pointed ROSLYNMCP_LOG_PATH at.</param>
	/// <param name="serverLogGlob">File pattern of the server's log in that directory.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx, string serverLogDir, string serverLogGlob)
	{
		var fx = TestFixtures.NewMsBuildProject("Unrestored", extraProjectXml:
			"<PropertyGroup><DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences></PropertyGroup>");
		
		fx.Write("Probe.cs", "class Probe { }\n");
		
		const string name = "UnrestoredFixture";
		
		// A second fixture that loads healthy: on the pinned SDK a plain project has its framework references
		// without a restore. An edit that leaves it with no references and still no assets file makes the
		// reload "not restored", and that reload must not replace the working workspace (#399 review).
		var healthy         = TestFixtures.NewMsBuildProject("UnrestoredHealthy");
		var healthyOriginal = File.ReadAllText(healthy.Csproj!);
		
		healthy.Write("Probe.cs", "class Probe { System.Text.StringBuilder s = new(); }\n");
		
		// Fixture P: the framework's references and a package that was never restored. A version the server
		// itself depends on, as in Partial References, though nothing here restores it. Not warmed: its first
		// load is what the first test of it watches, notice included.
		var packages = TestFixtures.NewMsBuildProject("UnrestoredPackages", extraProjectXml:
			"""<ItemGroup><PackageReference Include="Humanizer.Core" Version="2.14.1" /></ItemGroup>""");
		
		packages.Write("Probe.cs", "class Probe { Humanizer.LetterCasing casing; }\n");
		
		const string packagesName = "UnrestoredPackagesFixture";
		
		// Fixture B: as the first, for a restore followed at once by a build, with no call between
		// them that asks for a compilation and so runs the reload the restore flagged (#645).
		var built = TestFixtures.NewMsBuildProject("UnrestoredBuilt", extraProjectXml:
			"<PropertyGroup><DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences></PropertyGroup>");
		
		built.Write("Probe.cs", "class Probe { }\n");
		
		// Fixture N: a solution of one plain project that a later edit gives a second, unrestored one with a
		// package, as a pull does (#549 review). The new project cannot have lost a restore it never had, so
		// the reload that brings it in must be promoted, not discarded as worse than the live workspace.
		var grows = TestFixtures.NewAdhocDir("UnrestoredSln");
		
		const string plainProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n";
		
		grows.Write("UnrestoredSln.slnx", "<Solution>\n  <Project Path=\"Old/Old.csproj\" />\n</Solution>\n");
		grows.Write("Old/Old.csproj", plainProject);
		grows.Write("Old/Probe.cs", "class OldProbe { }\n");
		
		var growsSln = grows.PathOf("UnrestoredSln.slnx");
		
		await fx.WarmAsync(ctx);
		await healthy.WarmAsync(ctx);
		await built.WarmAsync(ctx);
		
		Task<JsonNode?> Drift() => ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = fx.Csproj });
		
		static string[] Names(JsonNode? array) =>
			array is JsonArray items ? [..items.Select(n => n?.GetValue<string>() ?? "")] : [];
		
		var tests = new List<TestCase> {
			
			// Detection, and the advice that follows from it: no references and no assets file is "not
			// restored", and the remedy named is a restore — not a reload, which repeats the same load.
			new("unrestored project: a project with no references and no assets file is reported as not restored", async () =>
			{
				if(File.Exists(fx.PathOf("obj/project.assets.json")))
					
					return Skip.SetupUnavailable("the fixture has an assets file before any restore");
				
				var drift = await Drift();
				
				if(!Names(drift?["projects_without_references"]).Contains(name))
					
					return Skip.SetupUnavailable($"the fixture loaded with metadata references, so there is nothing to classify: {drift?.ToJsonString()}");
				
				if(!Names(drift?["projects_not_restored"]).Contains(name))
					
					return (false, $"FAIL  (projects_not_restored does not name {name}: {drift?.ToJsonString()})");
				
				var hint = drift?["hint"]?.GetValue<string>() ?? "";
				
				return hint.Contains("roslyn_restore_packages") && !hint.Contains("roslyn_reload")
					? (true, "PASS  (not restored; the hint names roslyn_restore_packages, not roslyn_reload)")
					: (false, $"FAIL  (the hint does not send the caller to a restore: '{hint}')");
			}),
			
			// #549: references, but none of its package's, and no assets file. Not restored, said up front: the
			// answers of the load carry a notice (one of the first two, since a notice an earlier group left may
			// be ahead of it), roslyn_info names it, the log line counts it among those without an assets file,
			// and no second load is made for it, since a reload does not restore.
			new("unrestored project: one with framework references and an unrestored package is not restored", async () =>
			{
				if(File.Exists(packages.PathOf("obj/project.assets.json")))
					
					return Skip.SetupUnavailable("fixture P has an assets file before any restore");
				
				// Fixture fx logs the same suffix: only a line more than before P's load is P's.
				static bool CountsUnassessed(string line) => line.Contains("Package references of") && line.Contains("not compared, no assets file");
				
				if(!ServerLog.TryRead(serverLogDir, serverLogGlob, 1, out var before, out var beforeFailure))
					
					return (false, beforeFailure);
				
				var info  = await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = packages.Csproj });
				var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = packages.Csproj });
				
				if(Names(drift?["projects_without_references"]).Contains(packagesName))
					
					return Skip.SetupUnavailable($"this SDK resolves no references without an assets file, the case the first test covers: {drift?.ToJsonString()}");
				
				if(drift?["workspace_healthy"]?.GetValue<bool>() != false || !Names(drift["projects_not_restored"]).Contains(packagesName))
					
					return (false, $"FAIL  (not reported as not restored: {drift?.ToJsonString()})");
				
				var told = new[] { info, drift }.Any(answer => answer?["_caution"]?.GetValue<string>() is { } caution
					&& caution.Contains(packagesName, StringComparison.Ordinal) && caution.Contains("roslyn_restore_packages", StringComparison.Ordinal));
				
				if(!told)
					
					return (false, $"FAIL  (no notice in the first answers: {info?.ToJsonString()} {drift?.ToJsonString()})");
				
				var listed = (await ctx.CallToolJsonAsync("roslyn_info", new { }))?["workspaces"] as JsonArray;
				
				if(listed?.Any(held => Names(held?["projects_not_restored"]).Contains(packagesName)) != true)
					
					return (false, $"FAIL  (roslyn_info does not name it under workspaces[].projects_not_restored: {listed?.ToJsonString()})");
				
				if(!ServerLog.TryRead(serverLogDir, serverLogGlob, 1, out var log, out var logFailure))
					
					return (false, logFailure);
				
				if(log.FirstOrDefault(line => line.Contains("Unhealthy load") && line.Contains(packagesName)) is { } reloaded)
					
					return (false, $"FAIL  (a second load was made for it: {reloaded})");
				
				return log.Count(CountsUnassessed) > before.Count(CountsUnassessed)
					? (true, "PASS  (not restored, unhealthy, told in the first answers and by roslyn_info, one load, counted in the log)")
					: (false, "FAIL  (P's load wrote no line counting the projects without an assets file)");
			}),
			
			// A reload that adds a project nobody restored yet is promoted: the live workspace never had that
			// project, restored or not, so nothing was lost. Discarded, it kept the solution's old text for four
			// rounds of backoff. The new project is then reported as not restored, as at a first load.
			new("unrestored project: a reload that adds an unrestored project is promoted", async () =>
			{
				var first = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = growsSln });
				
				if(first?["workspace_healthy"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"the one-project solution did not load healthy: {first?.ToJsonString()}");
				
				foreach(var (file, content) in new[] {
					("New/New.csproj", plainProject.Replace("</Project>", "<ItemGroup><PackageReference Include=\"Humanizer.Core\" Version=\"2.14.1\" /></ItemGroup></Project>")),
					("New/Probe.cs", "class NewProbe { }\n"),
					("UnrestoredSln.slnx", "<Solution>\n  <Project Path=\"Old/Old.csproj\" />\n  <Project Path=\"New/New.csproj\" />\n</Solution>\n"),
				}) {
					
					var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = file, content, projectPath = growsSln, createNew = true });
					
					if(written is null || written["error"] is not null)
						
						return (false, $"FAIL  (roslyn_write_file failed for {file}: {written?.ToJsonString()})");
				}
				
				// A compilation call runs the reload.
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = growsSln, take = 0 });
				
				var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = growsSln });
				var last  = drift?["last_unhealthy_load"]?.GetValue<string>() ?? "";
				
				if(last.Contains("Reload discarded"))
					
					return (false, $"FAIL  (the reload that added the project was discarded: {drift?.ToJsonString()})");
				
				return drift?["reload_pending"] is null && Names(drift?["projects_not_restored"]).Contains("New")
					? (true, "PASS  (promoted; the new project is reported as not restored)")
					: (false, $"FAIL  (expected the reload promoted and New not restored: {drift?.ToJsonString()})");
			}),
			
			// Its diagnostics are the package's missing types, and say so: a restore, not contention.
			new("unrestored project: the diagnostics of one with framework references send the caller to a restore", async () =>
			{
				var hint = (await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = packages.Csproj }))?["hint"]?.GetValue<string>() ?? "";
				
				return hint.Contains("roslyn_restore_packages") && !hint.Contains("contended")
					? (true, "PASS  (restore named, no contention)")
					: (false, $"FAIL  (the hint does not name the missing restore: '{hint}')");
			}),
			
			// The diagnostics say the same, instead of blaming contention.
			new("unrestored project: get_diagnostics sends the caller to a restore", async () =>
			{
				var hint = (await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = fx.Csproj }))?["hint"]?.GetValue<string>() ?? "";
				
				return hint.Contains("roslyn_restore_packages") && !hint.Contains("contended")
					? (true, "PASS  (restore named, no contention)")
					: (false, $"FAIL  (the hint does not name the missing restore: '{hint}')");
			}),
			
			// The build tool answers with the advice rather than running a dotnet build --no-restore that can
			// only fail — holding the MSBuild gate for its whole length (#399 review).
			new("unrestored project: build_project skips a build that could only fail", async () =>
			{
				var build = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = fx.Csproj });
				var why   = build?["skip_reason"]?.GetValue<string>() ?? "";
				
				return build?["build_skipped"]?.GetValue<bool>() == true && why.Contains("roslyn_restore_packages")
					? (true, "PASS  (no build ran; the skip reason names roslyn_restore_packages)")
					: (false, $"FAIL  (expected a skipped build with the restore advice: {build?.ToJsonString()})");
			}),
			
			// The fix: a restore flags a reload of the workspace, and the reload sees the assets file. Before,
			// nothing reloaded — the file is written under obj\ — and the project stayed "not restored".
			new("unrestored project: roslyn_restore_packages reloads the workspace", async () =>
			{
				var restore = await ctx.CallToolJsonAsync("roslyn_restore_packages", new { projectPath = fx.Csproj });
				
				if(restore?["success"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"dotnet restore failed here: {restore?["message"]?.GetValue<string>()}");
				
				if(await Drift() is not { } pending || pending["reload_pending"]?.GetValue<bool>() != true)
					
					return (false, "FAIL  (no reload pending after the restore)");
				
				// A compilation call runs the reload.
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = fx.Csproj, take = 0 });
				
				var drift = await Drift();
				
				if(drift?["reload_pending"] is not null)
					
					return (false, $"FAIL  (the reload did not run: {drift?.ToJsonString()})");
				
				return Names(drift?["projects_not_restored"]).Contains(name)
					? (false, $"FAIL  (still reported as not restored after the restore and reload: {drift?.ToJsonString()})")
					: (true, "PASS  (reload flagged by the restore, and the reloaded project is no longer 'not restored')");
			}),
			
			// The build read the workspace's health as it stood, and the reload a restore flags runs
			// only for a call that asks for a compilation, which a skipped build never does (#645): a
			// build after a restore was skipped as "never restored" again, and so was every build
			// after it. The test before this one calls roslyn_get_diagnostics between the two, which is
			// why it never saw that. Whether this build then succeeds is beside the point: the project
			// has no framework references.
			new("unrestored project: a build right after the restore is not skipped as never restored", async () =>
			{
				var before = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = built.Csproj });
				
				if(before?["build_skipped"]?.GetValue<bool>() != true)
					
					return (false, $"FAIL  (the fixture was not skipped as never restored to begin with: {before?.ToJsonString()})");
				
				var restore = await ctx.CallToolJsonAsync("roslyn_restore_packages", new { projectPath = built.Csproj });
				
				if(restore?["success"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"dotnet restore failed here: {restore?["message"]?.GetValue<string>()}");
				
				var build = await ctx.CallToolJsonAsync("roslyn_build_project", new { projectPath = built.Csproj });
				var why   = build?["skip_reason"]?.GetValue<string>() ?? "";
				
				// An answer that is an error, or none, has no skip reason either, and proves nothing.
				if(build is null || build["error"] is not null || build["succeeded"] is null && build["build_skipped"] is null)
					
					return (false, $"FAIL  (the build after the restore was not answered as a build: {build?.ToJsonString() ?? "no result"})");
				
				return why.Contains("never restored")
					? (false, $"FAIL  (still skipped as never restored after the restore: {why})")
					: (true, "PASS  (the pending reload ran, and the build was judged by it)");
			}),
			
			// A project that was never restored is not retried or healed, but it still counts when a reload is
			// weighed against the live workspace: one that leaves a working project without references and
			// without an assets file is discarded, like one that dropped them. Before, it was promoted.
			new("unrestored project: a reload that leaves a working project unrestored-looking is discarded", async () =>
			{
				var before = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = healthy.Csproj });
				
				if(before?["workspace_healthy"]?.GetValue<bool>() != true)
					
					return Skip.SetupUnavailable($"the healthy fixture did not load with references: {before?.ToJsonString()}");
				
				var edited  = healthyOriginal.Replace("</PropertyGroup>", "<DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences></PropertyGroup>");
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = Path.GetFileName(healthy.Csproj), content = edited, projectPath = healthy.Csproj });
				
				if(written is null || written["error"] is not null)
					
					return (false, $"FAIL  (roslyn_write_file failed: {written?.ToJsonString()})");
				
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = healthy.Csproj, take = 0 });
				
				var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = healthy.Csproj });
				var last  = drift?["last_unhealthy_load"]?.GetValue<string>() ?? "";
				
				return drift?["workspace_healthy"]?.GetValue<bool>() == true && last.Contains("Reload discarded")
					? (true, "PASS  (reload discarded; the working workspace was kept)")
					: (false, $"FAIL  (the unrestored-looking reload replaced the working workspace: {drift?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Unrestored Projects ({tests.Count} tests)", tests, Teardown: async () => {
			
			// Undo the edit and let the deferred retry it scheduled promote a healthy reload, so no retry
			// runs against a deleted tree.
			await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = Path.GetFileName(healthy.Csproj), content = healthyOriginal, projectPath = healthy.Csproj });
			
			var deadline = DateTime.UtcNow.AddSeconds(60);
			
			while(DateTime.UtcNow < deadline) {
				
				await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = healthy.Csproj, take = 0 });
				
				if((await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = healthy.Csproj }))?["reload_pending"] is null)
					break;
				
				await Task.Delay(500);
			}
			
			fx.Dispose();
			built.Dispose();
			healthy.Dispose();
			packages.Dispose();
			grows.Dispose();
		});
	}
}
