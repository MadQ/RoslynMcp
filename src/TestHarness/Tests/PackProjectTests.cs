using System.Text.Json.Nodes;

/// <summary>
///     <c>roslyn_pack_project</c> (#699): a pack answered with its packages. Agents ran
///     <c>dotnet pack</c> in a shell and searched its output for the file, and that output does not
///     say what was made: a package that is up to date is not named, and a project that makes none
///     ends with exit code 0 and no word.
///     <para>
///         Pinned: every package of a solution with its id, version and path; the same answer for a
///         second pack that changes nothing; a project that is not packable, which must not read as a
///         success; an error in one project beside the package of another; a project that sets the
///         MSBuild property the tool hooks into, whose own targets must still run; and the refusals
///         of what would reach dotnet's command line or leave the workspace.
///     </para>
///     <para>
///         Throwaway projects in three directories. <c>Set</c> is a solution of a library for two
///         target frameworks with a symbols package, a .NET tool built on it, and a project with
///         <c>IsPackable=false</c>; <c>Broken</c> a solution of a library and a project that does not
///         compile; <c>Own</c> the project with targets of its own. Restoring them may need the NuGet
///         feed, and where that fails the tests skip. Nothing is mocked: the server runs <c>dotnet</c>.
///     </para>
/// </summary>
static class PackProjectTests
{
	static string Project(string properties, string items = "") => $"""
		<Project Sdk="Microsoft.NET.Sdk">
		  <PropertyGroup>{properties}</PropertyGroup>
		  <ItemGroup>{items}</ItemGroup>
		</Project>
		""";
	
	internal static TestGroup Build(TestContext ctx)
	{
		const string one = "<TargetFramework>net10.0</TargetFramework>";
		
		var set    = TestFixtures.NewAdhocDir("PackSet");
		var broken = TestFixtures.NewAdhocDir("PackBroken");
		var own    = TestFixtures.NewAdhocDir("PackOwn");
		
		set.Write("Lib/Lib.csproj", Project("<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks><PackageId>Fixture699.Lib</PackageId><PackageVersion>7.7.7</PackageVersion><IncludeSymbols>true</IncludeSymbols><SymbolPackageFormat>snupkg</SymbolPackageFormat>"));
		set.Write("Lib/Lib.cs", "public class Lib699 { }\n");
		set.Write("App/App.csproj", Project(one + "<OutputType>Exe</OutputType><PackAsTool>true</PackAsTool><PackageId>Fixture699.App</PackageId>", "<ProjectReference Include=\"../Lib/Lib.csproj\" />"));
		set.Write("App/App.cs", "static class App699 { static void Main() { } }\n");
		set.Write("No/No.csproj", Project(one + "<IsPackable>false</IsPackable>"));
		set.Write("No/No.cs", "class No699 { }\n");
		
		var setSolution = set.Write("Set.slnx", "<Solution><Project Path=\"Lib/Lib.csproj\" /><Project Path=\"App/App.csproj\" /><Project Path=\"No/No.csproj\" /></Solution>");
		
		// Its package id comes from a file it names by its solution's directory.
		broken.Write("Good/Good.csproj", Project(one).Replace("</Project>", "<Import Project=\"$(SolutionDir)Good.props\" /></Project>"));
		broken.Write("Good.props", "<Project><PropertyGroup><PackageId>Fixture699.Good</PackageId></PropertyGroup></Project>");
		broken.Write("Good/Good.cs", "public class Good699 { }\n");
		broken.Write("Bad/Bad.csproj", Project(one));
		
		// Seen only by a Release compilation, which is what dotnet pack makes and the workspace is not.
		broken.Write("Bad/Bad.cs", "public class Bad699\n{\n#if RELEASE\n\tpublic int Value() => \"text\";\n#endif\n}\n");
		
		var brokenSolution = broken.Write("Broken.slnx", "<Solution><Project Path=\"Good/Good.csproj\" /><Project Path=\"Bad/Bad.csproj\" /></Solution>");
		
		var ownProject = own.Write("Own.csproj", Project(one + "<CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)Own.targets</CustomAfterMicrosoftCommonTargets>"));
		
		own.Write("Own.cs", "public class Own699 { }\n");
		own.Write("Own.targets", "<Project><Target Name=\"Own\" AfterTargets=\"Pack\"><WriteLinesToFile File=\"$(MSBuildProjectDirectory)/ran.txt\" Lines=\"ran\" /></Target></Project>");
		
		static (bool, string) Verdict(bool pass, JsonNode? answer) => pass ? (true, "PASS") : (false, $"FAIL  ({answer?.ToJsonString() ?? "null"})");
		
		static string  Text(JsonNode? node, string name) => node?[name]?.ToString().Replace('\\', '/') ?? "";
		static bool    Is(JsonNode? node, string name) => node?[name]?.GetValue<bool>() == true;
		static int     Count(JsonNode? node, string name) => node?[name]?.AsArray().Count ?? 0;
		
		static JsonNode? Package(JsonNode? answer, string id) => (answer?["packages"]?.AsArray() ?? []).FirstOrDefault(package => Text(package, "id") == id);
		
		var restored = new Dictionary<string, JsonNode?>();
		
		// Restored once per solution, by the test that needs it first.
		async Task<string?> RestoreAsync(string path)
		{
			if(!restored.TryGetValue(path, out var restore))
				restored[path] = restore = await ctx.CallToolJsonAsync("roslyn_restore_packages", new { projectPath = path });
			
			return Is(restore, "success") ? null : $"dotnet restore failed here, which can need the NuGet feed: {restore?["message"]}";
		}
		
		Task<JsonNode?> PackSetAsync() => ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = setSolution, version = "1.2.3-dev.4", outputPath = "out" });
		
		// The version is the call's, also for the library, which sets PackageVersion itself: Version
		// alone would leave that at 7.7.7.
		bool AllOf(JsonNode? answer, bool upToDate) => Is(answer, "succeeded") && Count(answer, "packages") == 2
			&& Package(answer, "Fixture699.Lib") is { } lib && Text(lib, "version") == "1.2.3-dev.4" && Text(lib, "project") == "Lib/Lib.csproj"
			&& Text(lib, "path") == "out/Fixture699.Lib.1.2.3-dev.4.nupkg" && File.Exists(set.PathOf(Text(lib, "path")))
			&& Text(lib, "symbols") == "out/Fixture699.Lib.1.2.3-dev.4.snupkg" && Is(lib, "up_to_date") == upToDate
			&& Package(answer, "Fixture699.App") is { } app && Text(app, "version") == "1.2.3-dev.4" && Text(app, "configuration") == "Release"
			&& Count(answer, "not_packable") == 1 && answer!["not_packable"]![0]!.ToString().Replace('\\', '/') == "No/No.csproj"
		;
		
		var tests = new List<TestCase> {
			
			new("pack: a solution answers every package with id, version, path and symbols, and the project that makes none", async () => {
				
				if(await RestoreAsync(setSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await PackSetAsync();
				
				return Verdict(AllOf(answer, upToDate: false), answer);
			}),
			
			// dotnet pack names no package here, so an answer read off its output would be empty. That
			// the library's is up to date also says that the tool's own file causes no new build. Packs
			// twice, so that it does not lean on the test before it.
			new("pack: the same pack again names the same packages, up to date", async () => {
				
				if(await RestoreAsync(setSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				await PackSetAsync();
				
				var answer = await PackSetAsync();
				
				return Verdict(AllOf(answer, upToDate: true), answer);
			}),
			
			new("pack: a project that is not packable is no success, though dotnet ends without an error", async () => {
				
				if(await RestoreAsync(setSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = set.PathOf("No/No.csproj") });
				
				return Verdict(!Is(answer, "succeeded") && Text(answer, "exit_code") == "0" && Count(answer, "packages") == 0
					&& Count(answer, "not_packable") == 1 && Text(answer, "hint").Contains("IsPackable"), answer);
			}),
			
			// Debug is built by no test here, so there is nothing to pack.
			new("pack: noBuild under a configuration that was never built says so", async () => {
				
				if(await RestoreAsync(setSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = set.PathOf("Lib/Lib.csproj"), configuration = "Debug", noBuild = true });
				
				return Verdict(!Is(answer, "succeeded") && Count(answer, "packages") == 0 && Text(answer, "hint").Contains("noBuild"), answer);
			}),
			
			// The error is under #if RELEASE: its declaration is found only when the file is read with
			// the symbols of the configuration that was packed.
			new("pack: an error in one project is listed in its place, beside the package of the other", async () => {
				
				if(await RestoreAsync(brokenSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = brokenSolution });
				var file   = answer?["files"]?[0];
				
				return Verdict(!Is(answer, "succeeded") && Text(answer, "error_count") == "1" && Text(file, "file") == "Bad/Bad.cs"
					&& Text(file?["in"]?[0], "declaration") == "method Value"
					&& Count(answer, "packages") == 1 && Text(Package(answer, "Fixture699.Good"), "version") == "1.0.0", answer);
			}),
			
			// dotnet pack of one project names no solution, and the import then fails (#697).
			new("pack: one project of a solution is told its solution", async () => {
				
				if(await RestoreAsync(brokenSolution) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = broken.PathOf("Good/Good.csproj") });
				
				return Verdict(Is(answer, "succeeded") && Count(answer, "packages") == 1 && Package(answer, "Fixture699.Good") is not null, answer);
			}),
			
			// The tool's file must give way to the project's: were the project's dropped, the package
			// would be built without the targets its repository relies on.
			new("pack: a project with targets in the same place keeps them, and its package is still named", async () => {
				
				if(await RestoreAsync(ownProject) is { } unavailable)
					
					return Skip.SetupUnavailable(unavailable);
				
				var answer = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = ownProject });
				
				return Verdict(Is(answer, "succeeded") && File.Exists(own.PathOf("ran.txt")) && Text(Package(answer, "Own"), "version") == "1.0.0"
					&& Text(answer, "_caution").Contains("CustomAfterMicrosoftCommonTargets"), answer);
			}),
			
			// A ';' in a property's value begins a second property on dotnet's command line; a folder
			// outside the workspace is one nobody opened. Refused before dotnet is started.
			new("pack: a version that is none and a folder outside the workspace or in .git are refused", async () => {
				
				var version = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = setSolution, version = "1.0.0;Configuration=Debug" });
				var outside = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = setSolution, outputPath = "../elsewhere699" });
				var git     = await ctx.CallToolJsonAsync("roslyn_pack_project", new { projectPath = setSolution, outputPath = ".git/packages" });
				
				return Verdict(Text(version, "error").Contains("Invalid version") && Text(outside, "hint").Contains("outputPath") && Text(git, "error").Contains(".git"),
					new JsonArray(version?.DeepClone(), outside?.DeepClone(), git?.DeepClone()));
			}),
		};
		
		return new TestGroup($"Pack Project ({tests.Count} tests)", tests, Teardown: () => { set.Dispose(); broken.Dispose(); own.Dispose(); return Task.CompletedTask; });
	}
}
