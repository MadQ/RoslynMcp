using System.Text.Json.Nodes;

/// <summary>
///     What a workspace has to say unasked is said on answers about that workspace, and on no
///     other (#654). A load that finds projects never restored, and a file watcher that cannot
///     start, post a notice that a later answer carries as its caution. There was one queue of
///     them for the server, and the next answer of any tool took one: in a session over several
///     solutions, roslyn_info twice carried the notice of a solution that a search had loaded and
///     unloaded again, and the search's own answer named one solution of the four that had the
///     problem. A caution reads as being about its answer, so a notice on the wrong one sends an
///     agent after a problem its call does not have.
///     <para>
///         The notice used here is the one for a project that was never restored, because the
///         load itself posts it, before the loading call answers: no waiting for a background
///         thread. A fixture declares a package and is never restored. The call that loads it
///         asks for a symbol that does not exist: an error is not an answer a notice is put on,
///         so the notice is still waiting when the calls about something else come. The fixtures
///         are not warmed, since a warm-up would take the notice.
///     </para>
/// </summary>
static class WorkspaceNewsTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		const string package = """<ItemGroup><PackageReference Include="Humanizer.Core" Version="2.14.1" /></ItemGroup>""";
		const string notice  = "Never restored";
		
		var short1 = TestFixtures.NewMsBuildProject("NewsShort", extraProjectXml: package);
		var other  = TestFixtures.NewMsBuildProject("NewsOther");
		var short2 = TestFixtures.NewMsBuildProject("NewsJoined", extraProjectXml: package);
		
		short1.Write("Probe.cs", "class Probe { }\n");
		other.Write("Probe.cs", "class Probe { }\n");
		short2.Write("Probe.cs", "class Probe { }\n");
		short2.Write("Sub/Keep.cs", "class Keep { }\n");
		
		static string Caution(JsonNode? answer) => answer?["_caution"]?.GetValue<string>() ?? "";
		
		var tests = new List<TestCase> {
			
			// The whole course in one test, each step being the precondition of the next. The
			// load of the short fixture posts its notice; the calls about the other fixture and
			// roslyn_info, which is about no workspace, must not carry it; the first answer about
			// the short fixture must, naming the fixture's project; and the one after that must
			// not, since a notice is said once. With one queue for the server the answer about
			// the other fixture took it, which is the failure this guards.
			new("workspace news: a notice is on the answer about its workspace, once, and on no other", async () =>
			{
				if(File.Exists(short1.PathOf("obj/project.assets.json")))
					
					return Skip.SetupUnavailable("the fixture has an assets file before any restore");
				
				var loading   = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "NoSuchSymbol654", projectPath = short1.Csproj });
				var elsewhere = await ctx.CallToolJsonAsync("roslyn_list_types", new { projectPath = other.Csproj });
				var info      = await ctx.CallToolJsonAsync("roslyn_info", new { });
				var first     = await ctx.CallToolJsonAsync("roslyn_list_types", new { projectPath = short1.Csproj });
				var second    = await ctx.CallToolJsonAsync("roslyn_list_types", new { projectPath = short1.Csproj });
				
				// By the fixture's name, for the answer about the other one: on an SDK that resolves
				// no references without a restore that fixture has a notice of its own, rightly.
				var ok = loading?["error"] is not null
					&& !Caution(elsewhere).Contains(Path.GetFileName(short1.Dir))
					&& !Caution(info).Contains(notice)
					&& Caution(first).Contains(notice) && Caution(first).Contains(Path.GetFileName(short1.Dir))
					&& !Caution(second).Contains(notice);
				
				return ok
					? (true, "PASS")
					: (false, $"FAIL  (loading: {loading?.ToJsonString()} | elsewhere: {Caution(elsewhere)} | info: {Caution(info)} | first: {Caution(first)} | second: {Caution(second)})");
			}),
			
			// An answer with a caution of its own still carries the notice, joined to it. The
			// first call about this fixture writes a new file without createNew, which is
			// answered with a caution that the file was created. A notice used to wait for an
			// answer without a caution: here it would have been left out, and with it the one
			// thing that explains the errors the next call lists.
			new("workspace news: a notice is joined to the caution an answer already has", async () =>
			{
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = "Sub/New.cs", content = "class New { }\n", projectPath = short2.Csproj });
				var caution = Caution(written);
				
				return written?["created"]?.GetValue<bool>() == true && caution.Contains("created") && caution.Contains(notice)
					? (true, "PASS")
					: (false, $"FAIL  ({written?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Workspace News ({tests.Count} tests)", tests, Teardown: () => {
			
			short1.Dispose();
			other.Dispose();
			short2.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
