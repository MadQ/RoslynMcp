using System.Text.Json.Nodes;

/// <summary>
///     Covers the session default workspace (#295): tools called without <c>projectPath</c>.
///     <para>
///         The end-to-end half starts its own servers rather than using the harness server, because the
///         default depends on startup inputs (<c>--root</c>, CWD) the shared server cannot vary, and a
///         default resolved from the harness CWD would be the dogfood repo. One server is rooted at a
///         two-project solution fixture; a second is rooted at an empty directory to observe the
///         no-default error. Both run with their CWD under <see cref="TestFixtures.TempRoot"/>, so an
///         ignored <c>--root</c> could never fall back to the repo.
///     </para>
///     <para>
///         The fixture solution lists <c>App</c> before <c>Lib</c>, and <c>App</c> references
///         <c>Lib</c>. That order is load-bearing: the solution's default project is <c>App</c>, whose
///         compilation holds none of <c>Lib</c>'s syntax trees, so a file-anchored tool reaching a
///         <c>Lib</c> file without <c>projectPath</c> proves the owning-project inference ran — a tool
///         that simply used the default project would report "not found in the compilation".
///     </para>
///     <para>
///         The reflection half exercises the pure resolution rules (flag precedence, solution pinning,
///         ambiguity) in-process, the way <see cref="VsVersionPinTests"/> does, because each case would
///         otherwise need its own server process.
///     </para>
/// </summary>
static partial class DefaultWorkspaceTests
{
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		
		var fx    = TestFixtures.NewAdhocDir("DefaultWorkspace");
		var empty = TestFixtures.NewAdhocDir("DefaultWorkspaceEmpty");
		
		// All fixture files are written before either server starts, so the initial load sees them.
		fx.Write("DefaultWs.slnx", """
			<Solution>
			  <Project Path="App/App.csproj" />
			  <Project Path="Lib/Lib.csproj" />
			</Solution>
			""");
		fx.Write("Lib/Lib.csproj", """
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			  </PropertyGroup>
			</Project>
			""");
		// Line 5 holds a reference (Text, columns 27-30) for get_symbol_info — the tool resolves
		// references, not declaration names.
		fx.Write("Lib/Greeter.cs", "namespace Lib;\n\npublic class Greeter\n{\n\tpublic string Greet() => Text;\n\tconst string Text = \"hi\";\n}\n");
		fx.Write("App/App.csproj", """
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			  </PropertyGroup>
			  <ItemGroup>
			    <ProjectReference Include="../Lib/Lib.csproj" />
			  </ItemGroup>
			</Project>
			""");
		fx.Write("App/Consumer.cs", "namespace App;\n\npublic class Consumer\n{\n\tpublic string Use() => new Lib.Greeter().Greet();\n}\n");
		fx.Write("Notes.md", "# notes\n");
		
		// #296: a type declared under one name in both projects, for the candidate list; a member of
		// Lib renamed with no projectPath on either call; and a symbol of Lib nothing refers to.
		fx.Write("App/TwiceDeclared.cs", "namespace App;\n\npublic class TwiceDeclared\n{\n\tpublic int Mark() => 1;\n}\n");
		fx.Write("Lib/TwiceDeclared.cs", "namespace Lib;\n\npublic class TwiceDeclared\n{\n\tpublic int Mark() => 2;\n}\n");
		fx.Write("Lib/NoProjectRename.cs", "namespace Lib;\n\npublic class NoProjectRename\n{\n\tpublic int OldName(int a) => a;\n}\n");
		fx.Write("Lib/Unreferenced.cs", "namespace Lib;\n\ninternal class Unreferenced { }\n");
		// #296 review: one name for a type in Lib and for a method in App.
		fx.Write("Lib/Shadowed.cs", "namespace Lib;\n\npublic class Shadowed { }\n");
		
		// One qualified name the end of another (#552 review): Lib.Suffixed must pick Lib's, not App's too.
		fx.Write("Lib/Suffixed.cs", "namespace Lib;\n\npublic class Suffixed { }\n");
		fx.Write("App/Suffixed.cs", "namespace Contoso.Lib;\n\npublic class Suffixed { }\n");
		fx.Write("App/ShadowUser.cs", "namespace App;\n\npublic class ShadowUser\n{\n\tpublic int Shadowed() => ShadowHelper();\n\n\tint ShadowHelper() => 1;\n}\n");
		// #444: a constructor with a call in it, which the declaration index lists under another
		// name than .ctor; and a source type that shares its simple name with a framework type.
		fx.Write("Lib/CtorHolder.cs", "namespace Lib;\n\npublic class CtorHolder\n{\n\tpublic CtorHolder() { CtorInit(); }\n\n\tvoid CtorInit() { }\n}\n");
		fx.Write("App/Timer.cs", "namespace App;\n\npublic class Timer { }\n");
		fx.Write("Lib/Timer.cs", "namespace Lib;\n\npublic class Timer { }\n");
		
		// #376: a warning (CS0168) in Lib, the solution's second project, for the solution-wide
		// diagnostics test; and a project under the solution's directory that the solution does not
		// list, so that a .csproj loads the solution and still names none of its projects.
		// #384: members of Lib, the solution's second project, renamed and re-signed through the solution.
		fx.Write("Lib/ApplyTarget.cs", "namespace Lib;\n\npublic class ApplyTarget\n{\n\tpublic int Before(int a) => a;\n\tpublic int Shape(int a) => a;\n\tpublic int Kept(int a) => a;\n}\n");
		// #384 review, round 3: one file per apply through Linked/, so neither depends on the other's write
		// having reached the workspace the next preview runs in.
		fx.Write("Lib/ViaSolution.cs", "namespace Lib;\n\npublic class ViaSolutionTarget\n{\n\tpublic int Early(int a) => a;\n}\n");
		fx.Write("Lib/ViaProject.cs", "namespace Lib;\n\npublic class ViaProjectTarget\n{\n\tpublic int Early(int a) => a;\n}\n");
		fx.Write("Lib/Warn.cs", "namespace Lib;\n\ninternal class WarnHolder\n{\n\tvoid M()\n\t{\n\t\tint unused;\n\t}\n}\n");
		// #693: a type of Stray's own, so that an answer can be seen to come from Stray.
		fx.Write("Stray/StrayOwn.cs", "namespace Stray;\n\npublic class StrayOwn\n{\n\tpublic int Solo() => 1;\n}\n");
		fx.Write("Stray/Stray.csproj", """
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			  </PropertyGroup>
			</Project>
			""");
		
		// #384 review: Twin/Lib.csproj shares only its name with Lib/Lib.csproj, a listed project, so it
		// is not that project. Alias/Lib.csproj is a symbolic link to Lib/Lib.csproj in another directory:
		// the same file, but MSBuild evaluates it from Alias/, so it is not that project either (where
		// links can be created).
		// #693: a type of Twin's own, and below one of Alias's, so that each can be seen to answer for itself.
		fx.Write("Twin/TwinOwn.cs", "namespace Twin;\n\npublic class TwinOwn\n{\n\tpublic int TwinSolo() => 1;\n}\n");
		fx.Write("Alias/AliasOwn.cs", "namespace Alias;\n\npublic class AliasOwn\n{\n\tpublic int AliasSolo() => 1;\n}\n");
		fx.Write("Twin/Lib.csproj", """
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net10.0</TargetFramework>
			  </PropertyGroup>
			</Project>
			""");
		
		var aliasLinked = false;
		
		try {
			
			Directory.CreateDirectory(fx.PathOf("Alias"));
			File.CreateSymbolicLink(fx.PathOf("Alias/Lib.csproj"), fx.PathOf("Lib/Lib.csproj"));
			
			// Round 4: the same kind of link, listed by a solution of its own.
			Directory.CreateDirectory(fx.PathOf("Other"));
			File.CreateSymbolicLink(fx.PathOf("Other/Lib.csproj"), fx.PathOf("Lib/Lib.csproj"));
			fx.Write("Other/Other.slnx", """
				<Solution>
				  <Project Path="Lib.csproj" />
				</Solution>
				""");
			
			aliasLinked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// #384 review, round 3: Linked/Linked.slnx lists Lib through a directory link, Linked/LibLink →
		// Lib, so its project is Lib under another name. In a directory of its own: a second solution
		// beside DefaultWs.slnx would make the default workspace ambiguous.
		var dirLinked = false;
		
		try {
			
			Directory.CreateDirectory(fx.PathOf("Linked"));
			Directory.CreateSymbolicLink(fx.PathOf("Linked/LibLink"), fx.PathOf("Lib"));
			fx.Write("Linked/Linked.slnx", """
				<Solution>
				  <Project Path="LibLink/Lib.csproj" />
				</Solution>
				""");
			
			dirLinked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// #386: Same/Alias.csproj is a link to Same.csproj beside it — the same file, evaluated from the
		// same directory, but MSBuild names the project after the link (Alias), so it is another project.
		// Same.slnx makes Same.csproj a project of the workspace a path in Same/ loads; Other/Alias.slnx
		// lists the link. Same.csproj is written regardless, so the short-name test has a project to name.
		// The two share Same/obj, whose project.assets.json is not named after the project: no test here
		// may restore or build through Alias, or Same's restore state is overwritten.
		fx.Write("Same/Same.slnx", "<Solution>\n  <Project Path=\"Same.csproj\" />\n</Solution>\n");
		fx.Write("Same/Same.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		fx.Write("Same/Pick.cs", "namespace Same;\n\npublic class Pick\n{\n\tpublic int Early(int a) => a;\n}\n");
		
		var sameDirLinked = false;
		
		try {
			
			File.CreateSymbolicLink(fx.PathOf("Same/Alias.csproj"), fx.PathOf("Same/Same.csproj"));
			fx.Write("Same/Other/Alias.slnx", "<Solution>\n  <Project Path=\"../Alias.csproj\" />\n</Solution>\n");
			
			sameDirLinked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// #390 review: Uni.slnx lists Café.csproj (NFC); Café.csproj (NFD) is a link to it
		// beside it. Where the two spellings are two entries (Linux, NTFS) the link is another project,
		// as Alias is above; macOS file systems make them one entry, so the link cannot be created there.
		var nfcProject = "Café.csproj";
		var nfdProject = "Café.csproj";
		
		fx.Write("Uni/Uni.slnx", $"<Solution>\n  <Project Path=\"{nfcProject}\" />\n</Solution>\n");
		fx.Write($"Uni/{nfcProject}", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		fx.Write("Uni/Brew.cs", "namespace Uni;\n\npublic class Brew\n{\n\tpublic int Pour() => 1;\n}\n");
		
		// Probed before the link exists: where the NFD spelling already names the NFC file, the file system
		// treats the two as one entry and the test does not apply. Anywhere else a failure to create the
		// link is a fixture that could not be built — a failure on a CI runner, not a skip.
		var unicodeDistinct = !File.Exists(fx.PathOf($"Uni/{nfdProject}"));
		var unicodeLinked   = false;
		
		if(unicodeDistinct) {
			
			try {
				
				File.CreateSymbolicLink(fx.PathOf($"Uni/{nfdProject}"), fx.PathOf($"Uni/{nfcProject}"));
				
				unicodeLinked = Directory.GetFiles(fx.PathOf("Uni"), "*.csproj").Length == 2;
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		}
		
		// Same file name, different files, different projects — the Program.cs-in-every-project case.
		fx.Write("App/Shared.cs", "namespace App;\n\ninternal class AppShared { }\n");
		fx.Write("Lib/Shared.cs", "namespace Lib;\n\ninternal class LibShared { }\n");
		
		// Same trailing path twice in one project (#362): a root file and a nested one, and two nested
		// ones with nothing at the root. The project-level check above cannot see either case.
		fx.Write("App/Program.cs",       "namespace App;\n\ninternal class RootProgram { }\n");
		fx.Write("App/Tools/Program.cs", "namespace App.Tools;\n\ninternal class ToolsProgram { }\n");
		fx.Write("Lib/A/Dup.cs",         "namespace Lib.A;\n\ninternal class DupA { }\n");
		fx.Write("Lib/B/Dup.cs",         "namespace Lib.B;\n\ninternal class DupB { }\n");
		
		// #376: a solution of one project with another, unlisted project beside it. One project is no
		// reason to take any path for it.
		var single = TestFixtures.NewAdhocDir("DefaultWorkspaceSingle");
		
		single.Write("Single.slnx", "<Solution>\n  <Project Path=\"Only/Only.csproj\" />\n</Solution>\n");
		single.Write("Only/Only.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		single.Write("Only/OnlyType.cs", "namespace Only;\n\npublic class OnlyType\n{\n\tpublic int Value() => 1;\n}\n");
		// #384 review: a member renamed through the solution of one project, which names that project.
		single.Write("Only/SoleTarget.cs", "namespace Only;\n\npublic class SoleTarget\n{\n\tpublic int Old() => 0;\n}\n");
		single.Write("Beside/Beside.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		single.Write("Beside/BesideType.cs", "namespace Beside;\n\npublic class BesideType\n{\n\tpublic int Near() => 2;\n}\n");
		
		// Review of #378: a solution in a directory of its own that lists a project outside it, and
		// a project with two target frameworks whose warnings differ by framework — net10.0-windows
		// defines WINDOWS. EnableWindowsTargeting lets it load on Linux too; it needs no other pack.
		single.Write("Sln/Apart.slnx", "<Solution>\n  <Project Path=\"../Apart/Apart.csproj\" />\n  <Project Path=\"../Multi/Multi.csproj\" />\n</Solution>\n");
		single.Write("Apart/Apart.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		single.Write("Apart/Warned.cs", "namespace Apart;\n\ninternal class Warned\n{\n\tvoid M()\n\t{\n\t\tint outsideTheSolutionDirectory;\n\t}\n}\n");
		single.Write("Multi/Multi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks>\n    <EnableWindowsTargeting>true</EnableWindowsTargeting>\n  </PropertyGroup>\n</Project>\n");
		single.Write("Multi/Both.cs", "namespace Multi;\n\ninternal class Both\n{\n\tvoid M()\n\t{\n#if WINDOWS\n\t\tint onlyOnWindows;\n#else\n\t\tint onlyElsewhere;\n#endif\n\t}\n}\n");
		
		// #383: a project with two target frameworks and a compile error under each one's branch of an
		// #if, so neither framework alone is clean and the test does not depend on which comes first.
		// In a solution of its own, so that no other project's diagnostics mix in.
		single.Write("Tfm/Tfm.slnx", "<Solution>\n  <Project Path=\"Split/Split.csproj\" />\n</Solution>\n");
		single.Write("Tfm/Split/Split.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks>\n    <EnableWindowsTargeting>true</EnableWindowsTargeting>\n  </PropertyGroup>\n</Project>\n");
		single.Write("Tfm/Split/Split.cs", "namespace Split;\n\ninternal class Split\n{\n\tint M()\n\t{\n#if WINDOWS\n\t\treturn missingOnWindows;\n#else\n\t\treturn missingElsewhere;\n#endif\n\t}\n}\n");
		
		// #393 review: Tfm/SplitLink is a link to Tfm/Split, so SplitLink/Split.csproj is Split under
		// another name (#384). Its frameworks are checked all the same, found through the project the
		// link resolves to rather than by the path as given.
		var splitLinked = false;
		
		try {
			
			Directory.CreateSymbolicLink(single.PathOf("Tfm/SplitLink"), single.PathOf("Tfm/Split"));
			splitLinked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// Review of #378, round 2: two projects that both compile Common/SharedSource.cs, which uses
		// a type each project declares and the other lacks — the file is an error in both, each
		// time for the other project's reason. And a file of the second project with a code fix,
		// for a preview/apply round trip through the solution. In a directory of its own, so that
		// Beside.csproj still finds only Single.slnx above it.
		single.Write("Shared/Shared.slnx", "<Solution>\n  <Project Path=\"P1/P1.csproj\" />\n  <Project Path=\"P2/P2.csproj\" />\n</Solution>\n");
		
		foreach(var name in new[] { "P1", "P2" }) {
			
			single.Write($"Shared/{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <Compile Include=\"../Common/SharedSource.cs\" Link=\"SharedSource.cs\" />\n  </ItemGroup>\n</Project>\n");
			single.Write($"Shared/{name}/OnlyIn{name}.cs", $"namespace Shared;\n\ninternal class OnlyIn{name} {{ }}\n");
		}
		
		single.Write("Shared/Common/SharedSource.cs", "namespace Shared;\n\ninternal class SharedSource\n{\n\tOnlyInP1? first;\n\tOnlyInP2? second;\n}\n");
		single.Write("Shared/P2/FixMe.cs", "class CodeFixFixture { TestMultipleActions value; }\n");
		
		// Review of #378: a solution in a directory whose project file pins the adhoc workspace. The
		// adhoc project has no file, so a solution's projects come out as none; the one compilation
		// must still be checked.
		var adhocSln = TestFixtures.NewAdhocDir("DefaultWorkspaceAdhocSln");
		
		adhocSln.Write(".madq_roslynmcp.json", "{ \"workspace\": \"adhoc\" }\n");
		adhocSln.Write("Pinned.slnx", "<Solution>\n  <Project Path=\"Pinned/Pinned.csproj\" />\n</Solution>\n");
		adhocSln.Write("Pinned/Pinned.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
		adhocSln.Write("Pinned/Broken.cs", "namespace Pinned;\n\ninternal class Broken\n{\n\tint M() => undefinedName;\n}\n");
		
		// Two names that differ only in case are two files only where the file system says so (Linux,
		// not Windows or a default macOS volume) — probed rather than assumed from the platform. The
		// pair lives in an Adhoc directory: MSBuildWorkspace on Linux loads only one of two Compile items
		// whose paths differ only in case (MSBuild itself lists both), so a project could not hold them.
		var caseFx = TestFixtures.NewAdhocDir("DefaultWorkspaceCase");
		
		caseFx.Write("Case/Name.cs", "namespace Probe;\n\ninternal class UpperName { }\n");
		
		var caseSensitive = !File.Exists(caseFx.PathOf("Case/name.cs"));
		
		if(caseSensitive) {
			
			caseFx.Write("Case/name.cs", "namespace Probe;\n\ninternal class LowerName { }\n");
			
			// The same pair in an MSBuild project, where only one of the two is loaded.
			fx.Write("App/Case/Name.cs", "namespace App.Case;\n\ninternal class UpperName { }\n");
			fx.Write("App/Case/name.cs", "namespace App.Case;\n\ninternal class LowerName { }\n");
		}
		
		// #391: a directory whose names are case-sensitive on every platform that allows one — any directory
		// on Linux, one made so with fsutil on Windows (as WSL does; no admin rights needed, but the optional
		// Windows Subsystem for Linux feature), none on a default macOS volume. The server must take the
		// directory's rule, not the platform's. Kept apart from the fixtures above: Roslyn's own path lookups
		// on Windows ignore case, so the Compile-item tests there would fail for a reason not the server's.
		var caseDir          = TestFixtures.NewAdhocDir("DefaultWorkspaceCaseDir");
		var caseDirState     = TestFixtures.MakeCaseSensitive(caseDir.Dir);
		var caseLinked       = false;
		
		if(caseDirState == CaseSensitivity.Sensitive) {
			
			// #390 review: Same/same.csproj, a link to Same.csproj beside it whose name differs only in
			// case — another project where names are case-sensitive, as Alias.csproj is everywhere. The
			// project map ignored case and answered it as Same before the identity check ran.
			caseDir.Write("Same/Same.slnx", "<Solution>\n  <Project Path=\"Same.csproj\" />\n</Solution>\n");
			caseDir.Write("Same/Same.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
			caseDir.Write("Same/Pick.cs", "namespace Same;\n\npublic class Pick\n{\n\tpublic int Early(int a) => a;\n}\n");
			
			try {
				
				File.CreateSymbolicLink(caseDir.PathOf("Same/same.csproj"), caseDir.PathOf("Same/Same.csproj"));
				
				caseLinked = true;
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			// #390 review: two projects whose paths differ only in case, each in a workspace of its own —
			// MSBuildWorkspace on Linux cannot hold both in one solution, as with the Compile items above.
			// A token for one must not apply through the other: the binding's text check ignored case.
			// The solutions' names differ beyond case, so no case-blind lookup can take one for the other.
			foreach(var (dir, solution, name) in new[] { ("Upper", "A", "UpperTarget"), ("upper", "B", "LowerTarget") }) {
				
				caseDir.Write($"CaseProj/{dir}/{solution}.slnx", "<Solution>\n  <Project Path=\"Proj.csproj\" />\n</Solution>\n");
				caseDir.Write($"CaseProj/{dir}/Proj.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
				caseDir.Write($"CaseProj/{dir}/{name}.cs", $"namespace CaseProj;\n\npublic class {name}\n{{\n\tpublic int Early(int a) => a;\n}}\n");
			}
			
			// #391: a workspace rooted at Boundary/root, and beside it Boundary/ROOT — another directory
			// here, outside the workspace, which a case-blind prefix check counted as inside.
			caseDir.Write("Boundary/root/Root.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
			caseDir.Write("Boundary/root/Inside.cs", "namespace Boundary;\n\ninternal class Inside { }\n");
			caseDir.Write("Boundary/ROOT/Secret.txt", $"{CaseSecret}\n");
		}
		
		var (rooted, rootedCtx)   = await StartServerAsync(ctx, "rooted", fx.Dir);
		var (bare,   bareCtx)     = await StartServerAsync(ctx, "bare",   empty.Dir);
		
		var f = new Fixture(ctx, rootedCtx, bareCtx, fx, single, adhocSln, caseFx, caseDir, caseSensitive, caseDirState, aliasLinked, dirLinked, sameDirLinked, unicodeDistinct, unicodeLinked, caseLinked, splitLinked);
		
		// In the order the tests have always run: a few depend on an earlier one — the Stray build on the
		// restore before it, apply tests on files that earlier tests renamed.
		List<TestCase> tests = [.. FileTests(f), .. SolutionTests(f), .. ApplyTests(f), .. DefaultTests(f), .. FollowupTests(f), .. SymbolProjectTests(f)];
		
		return new TestGroup($"DefaultWorkspace ({tests.Count} tests)", tests, Teardown: async () => {
			
			await StopServerAsync(rooted, rootedCtx);
			await StopServerAsync(bare,   bareCtx);
			fx.Dispose();
			empty.Dispose();
			caseFx.Dispose();
			caseDir.Dispose();
			single.Dispose();
			adhocSln.Dispose();
		});
	}
	
	/// <summary>
	///     What every part of the group works against, built once by <see cref="BuildAsync"/>: the
	///     context of the harness, the rooted and bare servers (null when one did not start), the fixture
	///     directories, and what the machine allowed to be built (case-distinct names, symbolic links).
	///     Each part copies the members it uses into locals named as the tests have always named them,
	///     so the tests read as they did when they were one list (#387).
	/// </summary>
	sealed record Fixture(
		TestContext    Ctx,
		TestContext?   Rooted,
		TestContext?   Bare,
		FixtureProject Fx,
		FixtureProject Single,
		FixtureProject AdhocSln,
		FixtureProject CaseFx,
		FixtureProject CaseDir,
		bool           CaseSensitive,
		CaseSensitivity CaseDirState,
		bool           AliasLinked,
		bool           DirLinked,
		bool           SameDirLinked,
		bool           UnicodeDistinct,
		bool           UnicodeLinked,
		bool           CaseLinked,
		bool           SplitLinked)
	{
		public string AppProject => Fx.PathOf("App/App.csproj");
		public string LibProject => Fx.PathOf("Lib/Lib.csproj");
	}
	
	// Calls a tool on the given server and returns (no-protocol-error, parsed JSON data). A server
	// that failed to start yields a plain failure: the harness has no per-test exception guard, so
	// a null dereference here would abort the whole run instead of failing one test.
	static async Task<(bool ok, JsonNode? data)> Call(TestContext? server, string tool, object args)
	{
		
		if(server is null)
			
			return (false, null);
		
		await server.SendAsync(new { jsonrpc = "2.0", id = server.NextId(), method = "tools/call",
			@params = new { name = tool, arguments = args } });
		
		var resp = await server.ReceiveAsync();
		var text = resp?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
		
		JsonNode? data = null;
		
		try { data = JsonNode.Parse(text); }
		catch { }
		
		return (resp?["error"] is null && text.Length > 0, data);
	}
	
	static (bool pass, string message) Verdict(bool pass, string failure)
		=> pass ? (true, "PASS") : (false, $"FAIL  ({failure})");
	
	// The content of Boundary/ROOT/Secret.txt, outside the workspace: it must never come back.
	const string CaseSecret = "case-variant-sibling-secret";
}
