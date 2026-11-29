using System.Text.Json.Nodes;

/// <summary>
///     Covers the single files a build uses from outside the trusted directories of its workspace
///     (#568). The boundary was the workspace root and the directory of every outside project (#541),
///     and a build reads more: the <c>Directory.Build.props</c> above a project, which for a workspace
///     opened below the root of its repository, and for a project in a sibling repository, lies above
///     every trusted directory; and a source file a project compiles from a folder beside it. The
///     build used such a file and the file tools refused it. Each is now trusted as that one file.
///     <para>
///         One fixture directory holds two "repositories". <c>repo</c> has the workspace root in
///         <c>repo/src</c>, with a props file above it, a folder of linked sources beside it
///         (<c>repo/shared</c>) and a folder named as a package folder is (<c>repo/packages</c>).
///         <c>lib</c> has a project the solution references, in <c>lib/Lib</c>, with a props file of
///         its own above it that declares a package: nothing is restored, so that declaration is
///         the only thing that can make the project "not restored" where the SDK resolves the
///         framework's references without an assets file (#549).
///     </para>
///     <para>
///         What must stay refused is next to what is trusted in every case: a file beside a
///         trusted one, a new file in that folder, a linked source file below a package folder, and
///         a trusted file that has since become a link to somewhere else.
///     </para>
///     <para>The tests hand their state on, in order: run the group whole.</para>
/// </summary>
static class TrustedFileTests
{
	/// <param name="ctx">The harness server.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("TrustedFiles");
		
		var solution  = fx.PathOf("repo/src/TrustedApp.slnx");
		var app       = fx.PathOf("repo/src/App/TrustedApp.csproj");
		var lib       = fx.PathOf("lib/Lib/TrustedLib.csproj");
		
		fx.Write("repo/src/TrustedApp.slnx", "<Solution>\n  <Project Path=\"App/TrustedApp.csproj\" />\n  <Project Path=\"../../lib/Lib/TrustedLib.csproj\" />\n</Solution>\n");
		
		fx.Write("repo/src/App/TrustedApp.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>"
			+ $"<ProjectReference Include=\"{lib}\" />"
			+ "<Compile Include=\"../../shared/Common.cs\" Link=\"Common.cs\" />"
			+ "<Compile Include=\"../../shared/Swapped.cs\" Link=\"Swapped.cs\" />"
			+ "<Compile Include=\"../../packages/Vendored/Vendored.cs\" Link=\"Vendored.cs\" />"
			+ "</ItemGroup></Project>\n");
		
		fx.Write("lib/Lib/TrustedLib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
		
		var repoProps = fx.Write("repo/Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <Company>FromRepoProps</Company>\n  </PropertyGroup>\n</Project>\n");
		var libProps  = fx.Write("lib/Directory.Build.props",
			"<Project>\n  <PropertyGroup>\n    <Product>FromLibProps</Product>\n  </PropertyGroup>\n"
			+ "  <ItemGroup>\n    <PackageReference Include=\"Humanizer.Core\" Version=\"2.14.1\" />\n  </ItemGroup>\n</Project>\n");
		
		var common   = fx.Write("repo/shared/Common.cs", "public class CommonThing\n{\n\tpublic string CommonName { get; set; } = \"\";\n}\n");
		var swapped  = fx.Write("repo/shared/Swapped.cs", "public class SwappedThing { }\n");
		var beside   = fx.Write("repo/shared/Beside.txt", "beside a trusted file\n");
		var vendored = fx.Write("repo/packages/Vendored/Vendored.cs", "public class VendoredThing { }\n");
		var target   = fx.Write("elsewhere/Target.cs", "public class ElsewhereThing { }\n");
		
		fx.Write("repo/src/App/Uses.cs", "public class Uses\n{\n\tpublic CommonThing Thing = new();\n}\n");
		fx.Write("lib/Lib/LibThing.cs", "public class LibThing { }\n");
		
		await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
		
		Task<JsonNode?> Read(string filePath) => ctx.CallToolJsonAsync("roslyn_read_file", new { filePath, projectPath = solution });
		
		Task<JsonNode?> Replace(string filePath, string pattern, string replacement)
			=> ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath, pattern, replacement, projectPath = solution });
		
		static string? ErrorOf(JsonNode? answer) => answer is null ? "no result" : answer["error"]?.GetValue<string>();
		
		// One property of one project, and where the answer says it is set.
		async Task<(string? Value, string Files, string Raw)> Evaluate(string projectFile, string property)
		{
			var info  = await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = projectFile, properties = new[] { property } });
			var asked = info?["properties"]?.AsArray().FirstOrDefault();
			
			var files = string.Join(", ", asked?["set_in"]?.AsArray().Select(source => source?["file"]?.GetValue<string>()) ?? []);
			
			return (asked?["value"]?.GetValue<string>(), files, info?.ToJsonString() ?? "no result");
		}
		
		var tests = new List<TestCase> {
			
			// A document of the workspace was read before #568 too, from the workspace's own text. The
			// edit of the same path is what was refused.
			new("trusted files: a source file linked in from beside the workspace root is edited", async () =>
			{
				if(ErrorOf(await Read(common)) is { } readError)
					
					return (false, $"FAIL  (the linked file could not be read: {readError})");
				
				if(ErrorOf(await Replace(common, "public string CommonName", "public string CommonTitle")) is { } error)
					
					return (false, $"FAIL  (the edit was refused: {error})");
				
				if(!File.ReadAllText(common).Contains("public string CommonTitle"))
					
					return (false, "FAIL  (the edit answered without an error, and the file is unchanged)");
				
				var definition = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "CommonTitle", projectPath = solution });
				
				return ErrorOf(definition) is { } notFound
					? (false, $"FAIL  (written, but the workspace does not know the new member: {notFound})")
					: (true, "PASS  (written, and the workspace has the new member)");
			}),
			
			// The folder of a trusted file is not trusted: what is trusted is the path the build names.
			new("trusted files: a file beside a trusted one, and a new file there, stay refused", async () =>
			{
				if(ErrorOf(await Read(beside)) is null)
					
					return (false, "FAIL  (a file beside a linked source file was read)");
				
				if(ErrorOf(await Replace(beside, "beside", "changed")) is null || File.ReadAllText(beside).Contains("changed"))
					
					return (false, "FAIL  (a file beside a linked source file was edited)");
				
				var planted = fx.PathOf("repo/shared/Planted.cs");
				var written = await ctx.CallToolJsonAsync("roslyn_write_file", new { filePath = planted, content = "class Planted { }\n", createNew = true, projectPath = solution });
				
				return ErrorOf(written) is null || File.Exists(planted)
					? (false, $"FAIL  (a file was created beside a linked source file: {written?.ToJsonString()})")
					: (true, "PASS  (read, edit and create all refused)");
			}),
			
			// A package's source files are documents of the project that takes them. The user's cache is
			// far from the workspace; a package folder kept in the repository is not, and is told by its name.
			new("trusted files: a linked source file below a package folder is not edited", async () =>
			{
				var edited = await Replace(vendored, "VendoredThing", "VendoredChanged");
				
				return ErrorOf(edited) is null || File.ReadAllText(vendored).Contains("VendoredChanged")
					? (false, $"FAIL  (a file below a directory named packages was edited: {edited?.ToJsonString()})")
					: (true, "PASS  (refused)");
			}),
			
			new("trusted files: the props file above the workspace root is read", async () =>
			{
				return ErrorOf(await Read(repoProps)) is { } error
					? (false, $"FAIL  (refused: {error})")
					: (true, "PASS  (read by its path)");
			}),
			
			new("trusted files: the props file above a project outside the root is read", async () =>
			{
				return ErrorOf(await Read(libProps)) is { } error
					? (false, $"FAIL  (refused: {error})")
					: (true, "PASS  (read by its path)");
			}),
			
			// MSBuild evaluates the value from wherever the file is. Where it is set was read from the
			// files inside the boundary only, so the property had a value and no origin.
			new("trusted files: a property set above the workspace root names the props file in set_in", async () =>
			{
				var (value, files, raw) = await Evaluate(app, "Company");
				
				if(value != "FromRepoProps")
					
					return (false, $"FAIL  (the property was not evaluated to the props file's value, so the test shows nothing: {raw})");
				
				return files.Contains("Directory.Build.props")
					? (true, $"PASS  (set_in: {files})")
					: (false, $"FAIL  (set_in does not name the props file: {raw})");
			}),
			
			new("trusted files: a property set above a project outside the root names the props file in set_in", async () =>
			{
				var (value, files, raw) = await Evaluate(lib, "Product");
				
				if(value != "FromLibProps")
					
					return (false, $"FAIL  (the property was not evaluated to the props file's value, so the test shows nothing: {raw})");
				
				return files.Contains("Directory.Build.props")
					? (true, $"PASS  (set_in: {files})")
					: (false, $"FAIL  (set_in does not name the props file: {raw})");
			}),
			
			// The project file declares no package: the props file above its directory does.
			new("trusted files: a package declared only in the props file above an outside project makes it not restored", async () =>
			{
				var drift = await ctx.CallToolJsonAsync("roslyn_check_drift", new { projectPath = solution });
				
				return drift?["projects_not_restored"] is JsonArray names && names.Any(name => name?.GetValue<string>().Contains("TrustedLib") == true)
					? (true, "PASS  (projects_not_restored names it)")
					: (false, $"FAIL  (projects_not_restored does not name TrustedLib: {drift?.ToJsonString() ?? "no result"})");
			}),
			
			new("trusted files: both props files are edited", async () =>
			{
				if(ErrorOf(await Replace(repoProps, "FromRepoProps", "EditedRepoProps")) is { } repoError)
					
					return (false, $"FAIL  (the props file above the workspace root was refused: {repoError})");
				
				if(ErrorOf(await Replace(libProps, "FromLibProps", "EditedLibProps")) is { } libError)
					
					return (false, $"FAIL  (the props file above the outside project was refused: {libError})");
				
				return File.ReadAllText(repoProps).Contains("EditedRepoProps") && File.ReadAllText(libProps).Contains("EditedLibProps")
					? (true, "PASS  (both written)")
					: (false, "FAIL  (an edit answered without an error, and the file is unchanged)");
			}),
			
			// Last: the linked file is put out of order for the workspace. A trusted file is the path
			// and where it led. A link put at that path afterwards leads somewhere nobody trusted, now
			// and after any reload, since a link on the way to a trusted file is followed only into a
			// trusted directory.
			new("trusted files: a trusted file replaced by a link to somewhere else is refused", async () =>
			{
				try {
					File.Delete(swapped);
					File.CreateSymbolicLink(swapped, target);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					return Skip.SetupUnavailable("this machine may not create symbolic links");
				}
				
				var edited = await Replace(swapped, "ElsewhereThing", "ReachedThing");
				
				if(ErrorOf(edited) is null || File.ReadAllText(target).Contains("ReachedThing"))
					
					return (false, $"FAIL  (the edit went through the link: {edited?.ToJsonString()})");
				
				// A reload plans the trusted files again, from a workspace that still names the path.
				await ctx.CallToolJsonAsync("roslyn_reload", new { });
				await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
				
				edited = await Replace(swapped, "ElsewhereThing", "ReachedThing");
				
				return ErrorOf(edited) is null || File.ReadAllText(target).Contains("ReachedThing")
					? (false, $"FAIL  (after a new load the edit went through the link: {edited?.ToJsonString()})")
					: (true, "PASS  (refused before and after a new load)");
			}),
		};
		
		return new TestGroup($"Trusted Files ({tests.Count} tests)", tests, Teardown: () =>
		{
			fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
