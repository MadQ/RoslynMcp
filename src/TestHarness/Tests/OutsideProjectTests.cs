using System.Text.Json.Nodes;

/// <summary>
///     Covers a project the workspace holds from outside its root (#541): a shared library in a sibling
///     directory, referenced as a project. The symbol tools read such a project's code through Roslyn, and
///     the file tools refused every path of it, since the boundary was built from the workspace root alone.
///     A file that was a document of the workspace could be found by a reference search and not edited.
///     The directory of every loaded project is now a trusted root.
///     <para>
///         Fixture O is a solution with one project of its own, and the workspace every call names.
///         Fixture R is a project the solution lists and its own project references, in a directory
///         beside the solution's. Fixture L is a project nothing references until a test
///         adds the reference: the boundary is built at a load, and a reload that brings a project in has
///         to trust it too. L declares a package and is never restored: whether a project declares one is
///         read from its project file, through the same boundary, so before #541 a project outside the
///         root was never reported as not restored (#549). Fixture X is a directory no project lies in, which must stay refused: what is
///         trusted is a loaded project's directory, not what lies near one.
///     </para>
///     <para>The tests hand their state on, in order: run the group whole.</para>
/// </summary>
static class OutsideProjectTests
{
	/// <param name="ctx">The harness server.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var r = TestFixtures.NewMsBuildProject("OutsideR");
		var l = TestFixtures.NewMsBuildProject("OutsideL", extraProjectXml:
			"""<ItemGroup><PackageReference Include="Humanizer.Core" Version="2.14.1" /></ItemGroup>""");
		var x = TestFixtures.NewAdhocDir("OutsideX");
		var o = TestFixtures.NewAdhocDir("OutsideO");
		
		var solution = o.PathOf("OutsideO.slnx");
		var consumer = o.PathOf("App/App.csproj");
		
		var listed = Path.GetRelativePath(o.Dir, r.Csproj!).Replace(Path.DirectorySeparatorChar, '/');

		o.Write("OutsideO.slnx", $"<Solution>\n  <Project Path=\"App/App.csproj\" />\n  <Project Path=\"{listed}\" />\n</Solution>\n");
		o.Write("App/App.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"{r.Csproj}\" /></ItemGroup></Project>\n");
		
		// The type is not named after its file: a rename of a type that is moves the file too, and the
		// test of the rename is about two files being written, not about one being moved.
		r.Write("Shared.cs", "public class SharedThing\n{\n\tpublic string SharedName { get; set; } = \"\";\n}\n");
		l.Write("Late.cs", "public class LateThing { }\n");
		x.Write("Stranger.cs", "public class Stranger { }\n");
		o.Write("App/Uses.cs", "public class Uses\n{\n\tpublic SharedThing Thing = new();\n}\n");
		
		var shared   = Path.Combine(r.Dir, "Shared.cs");
		var late     = Path.Combine(l.Dir, "Late.cs");
		var stranger = Path.Combine(x.Dir, "Stranger.cs");
		var uses     = o.PathOf("App/Uses.cs");
		
		await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
		
		Task<JsonNode?> Read(string filePath) => ctx.CallToolJsonAsync("roslyn_read_file", new { filePath, projectPath = solution });
		
		static string? ErrorOf(JsonNode? answer) => answer is null ? "no result" : answer["error"]?.GetValue<string>();
		
		var tests = new List<TestCase> {
			
			// By the full path and by the path relative to the solution's root, which is how the symbol tools
			// report a document of the referenced project: a path a tool answers must go into the next call.
			// A document was read before #541 too, since the workspace holds its text; the edit below is what
			// was refused for the same path.
			new("outside project: a file of a referenced project outside the root is read", async () =>
			{
				var byFullPath = await Read(shared);
				
				if(ErrorOf(byFullPath) is { } fullPathError)
					
					return (false, $"FAIL  (refused by its full path: {fullPathError})");
				
				var byRelativePath = await Read(Path.GetRelativePath(o.Dir, shared));
				
				if(ErrorOf(byRelativePath) is { } relativeError)
					
					return (false, $"FAIL  (refused by its path relative to the workspace root: {relativeError})");
				
				return byFullPath?["source"]?.GetValue<string>() == "roslyn"
					? (true, "PASS  (read by both paths, from the workspace's own document)")
					: (false, $"FAIL  (read, but not as the document the workspace holds: {byFullPath?.ToJsonString()})");
			}),
			
			new("outside project: a file of a referenced project outside the root is edited", async () =>
			{
				var edited = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new {
					filePath = shared, pattern = "public string SharedName", replacement = "public string SharedTitle", projectPath = solution
				});
				
				if(ErrorOf(edited) is { } error)
					
					return (false, $"FAIL  (the edit was refused: {error})");
				
				if(!File.ReadAllText(shared).Contains("public string SharedTitle"))
					
					return (false, "FAIL  (the edit answered without an error, and the file is unchanged)");
				
				// The workspace has the text too: the write is passed to it as one inside the root is.
				var definition = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "SharedTitle", projectPath = solution });
				
				return ErrorOf(definition) is { } notFound
					? (false, $"FAIL  (written, but the workspace does not know the new member: {notFound})")
					: (true, "PASS  (written, and the workspace has the new member)");
			}),
			
			new("outside project: a file is created in a referenced project outside the root", async () =>
			{
				var created = Path.Combine(r.Dir, "Added.cs");
				
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new {
					filePath = created, content = "public class AddedThing { }\n", createNew = true, projectPath = solution
				});
				
				if(ErrorOf(written) is { } error)
					
					return (false, $"FAIL  (the write was refused: {error})");
				
				if(!File.Exists(created))
					
					return (false, "FAIL  (the write answered without an error, and there is no file)");
				
				// A new source file flags a reload, which the lookup runs.
				var definition = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "AddedThing", projectPath = solution });
				
				return ErrorOf(definition) is { } notFound
					? (false, $"FAIL  (created, but the workspace does not know the new type after its reload: {notFound})")
					: (true, "PASS  (created, and the workspace has the new type)");
			}),
			
			// Not refused before #541 either: an apply writes a document where it sits. Here so that the two
			// ways a file of the project is written, by an edit and by an apply, stay one answer.
			new("outside project: a rename writes the files of both projects", async () =>
			{
				var preview = await ctx.CallToolJsonAsync("roslyn_preview_rename", new { symbolName = "SharedThing", newName = "SharedItem", projectPath = solution });
				
				if(preview?["token"]?.GetValue<string>() is not { } token)
					
					return (false, $"FAIL  (no preview token: {preview?.ToJsonString() ?? "no result"})");
				
				var applied = await ctx.CallToolJsonAsync("roslyn_apply_rename", new { token, approval = "y", projectPath = solution });
				
				if(ErrorOf(applied) is { } error)
					
					return (false, $"FAIL  (the apply failed: {error})");
				
				var declared = File.ReadAllText(shared).Contains("class SharedItem");
				var used     = File.ReadAllText(uses).Contains("SharedItem Thing");
				
				return declared && used
					? (true, "PASS  (the declaration outside the root and the use inside it are both renamed)")
					: (false, $"FAIL  (declaration renamed: {declared}, use renamed: {used}; {applied?.ToJsonString()})");
			}),
			
			new("outside project: a directory no loaded project lies in stays refused", async () =>
			{
				var read = await Read(stranger);
				
				if(ErrorOf(read) is null)
					
					return (false, $"FAIL  (a file outside the root and outside every loaded project was read: {read?.ToJsonString()})");
				
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new {
					filePath = Path.Combine(x.Dir, "Planted.cs"), content = "class Planted { }\n", createNew = true, projectPath = solution
				});
				
				return ErrorOf(written) is null || File.Exists(Path.Combine(x.Dir, "Planted.cs"))
					? (false, $"FAIL  (a file was written outside the root and outside every loaded project: {written?.ToJsonString()})")
					: (true, "PASS  (read and write both refused)");
			}),
			
			// The boundary follows the workspace. L is refused while nothing references it, and trusted once a
			// reload has brought it in. The reference is added through the server, which flags the reload at
			// once; the lookup of L's type runs it. Asked with an edit: a read answers from the workspace's
			// document whatever the boundary says.
			new("outside project: a project a reload brings in is trusted from then on", async () =>
			{
				Task<JsonNode?> EditLate() => ctx.CallToolJsonAsync("roslyn_replace_in_file", new {
					filePath = late, pattern = "class LateThing", replacement = "class LateThing /* edited */", projectPath = solution
				});
				
				if(ErrorOf(await EditLate()) is null)
					
					return (false, "FAIL  (a file of a project the workspace has not loaded was edited)");
				
				var referenced = await ctx.CallToolJsonAsync("roslyn_replace_in_file", new {
					filePath    = consumer,
					pattern     = "</ItemGroup>",
					replacement = $"<ProjectReference Include=\"{l.Csproj}\" /></ItemGroup>",
					projectPath = solution
				});
				
				if(ErrorOf(referenced) is { } editError)
					
					return (false, $"FAIL  (the reference could not be added: {editError})");
				
				var definition = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "LateThing", projectPath = solution });
				
				if(ErrorOf(definition) is { } notFound)
					
					return (false, $"FAIL  (the reload did not bring the new project in, so the test shows nothing: {notFound})");
				
				if(ErrorOf(await EditLate()) is { } stillRefused)
					
					return (false, $"FAIL  (the project is loaded and its file is still refused: {stillRefused})");
				
				return File.ReadAllText(late).Contains("/* edited */")
					? (true, "PASS  (refused before the reload, edited after it)")
					: (false, "FAIL  (the edit answered without an error, and the file is unchanged)");
			}),
		};
		
		// After the test above: L is loaded, has the framework's references, declares a package and has no
		// assets file. The check that reads the declaration is given the boundary the solution will have.
		tests.Add(new("outside project: a project outside the root that was never restored is reported", async () =>
		{
			var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution });
			
			return drift?["projects_not_restored"] is JsonArray names && names.Any(name => name?.GetValue<string>().Contains("OutsideLFixture") == true)
				? (true, "PASS  (projects_not_restored names it)")
				: (false, $"FAIL  (projects_not_restored does not name OutsideLFixture: {drift?.ToJsonString() ?? "no result"})");
		}));
		
		return new TestGroup($"Outside Projects ({tests.Count} tests)", tests, Teardown: () =>
		{
			o.Dispose();
			r.Dispose();
			l.Dispose();
			x.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
