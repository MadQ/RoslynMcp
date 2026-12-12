using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
///     Covers what <c>roslyn_get_diagnostics</c> and <c>roslyn_build_project</c> do with errors that
///     follow from a load, and with the findings of files nobody changed (#603).
///     <para>
///         The report: a solution whose projects reference packages under one configuration and
///         projects under another was restored under the second and loaded under the first. Every
///         project had an assets file and every reference it listed, so the load was healthy, and
///         a small edit was answered with 485 errors for the packages' namespaces, one by one, with
///         nothing about the load. Fixture <c>stale</c> is that state: a package under a condition
///         on the configuration, restored under the configuration that leaves it out. The package
///         exists nowhere, and nothing ever restores it, so no feed is needed. A second project
///         of its solution is whole and has unknown names of its own: what is counted is only
///         what the short restore explains.
///     </para>
///     <para>
///         A restore that lacks a declared package is read off the project file's text, and a
///         wrong reading would explain real errors away. Fixture <c>unsettled</c> is the control:
///         the same errors under a condition the text does not settle, which must be listed whole.
///         Fixture <c>unowed</c> is the control for the readings that looked settled and were
///         not: a package for a framework the project does not target, one in a file behind a
///         conditional import, one that is removed again, and one under a comparison of more
///         than the configuration. Fixture <c>never</c> is the case the workspace itself
///         reports, a project never restored.
///     </para>
///     <para>
///         <c>changedOnly</c> asks git, so its fixtures are repositories made here: a committed
///         file, a renamed one and an untracked one, each with one warning. A rename is the
///         entry of a status listing that takes two names, the second where the file came
///         from. The renamed file was <c>ab c.cs</c>: read as an entry of its own, that name
///         is a status <c>ab</c> of a file <c>c.cs</c>, and a committed <c>c.cs</c> with a
///         warning is there to be listed by a reader that makes the mistake.
///     </para>
///     Every fixture is written, restored and committed before the server first sees it.
/// </summary>
static class LoadErrorsTests
{
	// Four uses of a namespace that only the package has, in five files: twenty errors, which with
	// the shape of them (all of one kind, in several files) is what counts as a flood.
	const int UseFiles = 5, UsesPerFile = 4;
	
	// Parameters, which draw no warning of their own: a field of an unknown type is also "never assigned".
	const string Uses = "{ void M(Fake.Gateway.Client a, Fake.Gateway.Client b, Fake.Gateway.Client c, Fake.Gateway.Client d) { } }";
	
	// An error that has nothing to do with references: it must stay listed whatever is counted.
	const string RealError = "class Real { int number = \"text\"; }\n";
	
	static string Warns(string type) => $"class {type} {{ void M() {{ int unused; }} }}\n";
	
	// An answer names a file with the separator of its system.
	static readonly IEqualityComparer<string> PathsAlike = EqualityComparer<string>.Create((left, right) => left?.Replace('\\', '/') == right?.Replace('\\', '/'), path => path.Replace('\\', '/').GetHashCode());
	
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		// Under two conditions the text settles, one above the other: the framework the project
		// targets, and the configuration.
		const string conditional = """<ItemGroup Condition="'$(TargetFramework)' == 'net10.0'"><PackageReference Include="Fake.Gateway" Version="2.0.1" Condition="'$(Configuration)' != 'DebugRefs'" /></ItemGroup>""";
		
		// A solution: the project whose restore is short, and one beside it that is whole and has
		// unknown names of its own. Those are the code's, and must stay listed.
		var stale = TestFixtures.NewAdhocDir("StaleRestore");
		
		static string Project(string items) => $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{items}</Project>\n";
		
		stale.Write("StaleRestore.slnx", "<Solution>\n  <Project Path=\"Short/Short.csproj\" />\n  <Project Path=\"Beside/Beside.csproj\" />\n</Solution>\n");
		stale.Write("Short/Short.csproj", Project(conditional));
		stale.Write("Beside/Beside.csproj", Project(""));
		stale.Write("Beside/Miss.cs", "class Miss { void M(Nowhere.Thing a, Nowhere.Thing b, Nowhere.Thing c, Nowhere.Thing d, Nowhere.Thing e, Nowhere.Thing f) { } }\n");
		
		var staleSln = stale.PathOf("StaleRestore.slnx");
		
		var unsettled = TestFixtures.NewMsBuildProject("UnsettledRestore", extraProjectXml:
			"""<ItemGroup Condition="'$(UseGateway)' == 'true'"><PackageReference Include="Fake.Gateway" Version="2.0.1" /></ItemGroup>""");
		
		// Seven packages the restore lacks, six it never owed and one the text cannot say it owes.
		// The last two: one in a target nothing runs, and one in the second branch of a Choose
		// whose first branch holds, under a condition that read alone is true. Each has a name of its own, so that a
		// failure says which reading went wrong.
		var unowed = TestFixtures.NewMsBuildProject("UnowedPackages", extraProjectXml:
			"""
			<ItemGroup Condition="'$(TargetFramework)' == 'net48'"><PackageReference Include="Fake.OtherFramework" Version="1.0.0" /></ItemGroup>
			<Import Project="Sometimes.props" Condition="'$(UseGateway)' == 'true'" />
			<ItemGroup><PackageReference Include="Fake.Removed" Version="1.0.0" /><PackageReference Remove="Fake.Removed" /></ItemGroup>
			<ItemGroup Condition="'$(Configuration)|AnyCPU' != 'Debug|AnyCPU'"><PackageReference Include="Fake.Platform" Version="1.0.0" /></ItemGroup>
			<ItemGroup><PackageReference Include="Fake.TakenOut" Version="1.0.0" /></ItemGroup>
			<Target Name="NeverRun"><ItemGroup><PackageReference Include="Fake.InTarget" Version="1.0.0" /></ItemGroup></Target>
			<Choose>
			  <When Condition="'$(Configuration)' != 'Nowhere'"><PropertyGroup><FirstBranchWon>true</FirstBranchWon></PropertyGroup></When>
			  <When Condition="'$(Configuration)' == 'Debug'"><ItemGroup><PackageReference Include="Fake.SecondBranch" Version="1.0.0" /></ItemGroup></When>
			</Choose>
			<Import Project="Drops.props" Condition="'$(DropIt)' == 'true'" />
			""");
		
		unowed.Write("Sometimes.props", "<Project><ItemGroup><PackageReference Include=\"Fake.Imported\" Version=\"1.0.0\" /></ItemGroup></Project>\n");
		
		// The Remove of a package the project file declares outright, in a file behind a
		// condition the text does not settle. The fixture is restored with the property set, so
		// the restore lacks the package; whether the load has the Remove is MSBuild's to say.
		unowed.Write("Drops.props", "<Project><ItemGroup><PackageReference Remove=\"Fake.TakenOut\" /></ItemGroup></Project>\n");
		
		// A Remove that needs evaluating may take out any package, so none is claimed. A fixture
		// of its own: it silences every claim, and would hide a wrong one in the fixture above.
		var swept = TestFixtures.NewMsBuildProject("SweptPackages", extraProjectXml:
			"""<ItemGroup><PackageReference Include="Fake.Swept" Version="1.0.0" /><PackageReference Remove="@(PackageReference)" /></ItemGroup>""");
		
		// Never restored, with a package: the workspace reports this one itself (#549).
		var never = TestFixtures.NewMsBuildProject("NeverRestored", extraProjectXml:
			"""<ItemGroup><PackageReference Include="Fake.Gateway" Version="2.0.1" /></ItemGroup>""");
		
		foreach(var (fx, directory) in new[] { (stale, "Short/"), (unsettled, ""), (unowed, ""), (swept, ""), (never, "") }) {
			
			for(var file = 1; file <= UseFiles; file++)
				fx.Write($"{directory}Use{file}.cs", $"class Use{file} {Uses}\n");
			
			fx.Write($"{directory}Real.cs", RealError);
		}
		
		// The warnings of files nobody changed, in a build that succeeds.
		var repo = TestFixtures.NewMsBuildProject("ChangedOnly");
		
		repo.Write("Old.cs", Warns("Old"));
		repo.Write("ab c.cs", Warns("Moved"));
		repo.Write("c.cs", Warns("C"));
		
		// The same with an error in a committed file: errors are listed wherever they are.
		var errs = TestFixtures.NewMsBuildProject("ChangedOnlyErrors");
		
		errs.Write("Old.cs", Warns("Old"));
		errs.Write("Bad.cs", RealError);
		
		// Two projects and one they are built on, which has an error (#614). App uses it and has
		// an error of its own; Clean has none.
		var builtOn = TestFixtures.NewAdhocDir("BuiltOn");
		
		builtOn.Write("BuiltOn.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n  <Project Path=\"Clean/Clean.csproj\" />\n  <Project Path=\"Lib/Lib.csproj\" />\n</Solution>\n");
		builtOn.Write("Clean/Clean.csproj", Project("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>"));
		builtOn.Write("Clean/Clean.cs", "class Clean { int value = Lib.Value(); }\n");
		builtOn.Write("Lib/Lib.csproj", Project(""));
		builtOn.Write("Lib/Lib.cs", "public class Lib { int number = \"text\"; public static int Value() => 1; }\n");
		builtOn.Write("App/App.csproj", Project("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>"));
		builtOn.Write("App/App.cs", "class App { int value = Lib.Value(); int wrong = \"text\"; }\n");
		
		// The same with the project built on in a directory beside the solution's, so outside the
		// workspace root: its errors are the cause wherever its files are.
		var beside = TestFixtures.NewAdhocDir("BuiltBeside");
		
		beside.Write("In/In.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n  <Project Path=\"../Out/Lib/Lib.csproj\" />\n</Solution>\n");
		beside.Write("Out/Lib/Lib.csproj", Project(""));
		beside.Write("Out/Lib/Lib.cs", "public class Lib { int number = \"text\"; public static int Value() => 1; }\n");
		beside.Write("In/App/App.csproj", Project("<ItemGroup><ProjectReference Include=\"../../Out/Lib/Lib.csproj\" /></ItemGroup>"));
		beside.Write("In/App/App.cs", "class App { int value = Lib.Value(); int wrong = \"text\"; }\n");
		
		var setupProblem = await RestoreAsync(stale.PathOf("Short/Short.csproj"), "-p:Configuration=DebugRefs")
			?? await RestoreAsync(builtOn.PathOf("App/App.csproj"))
			?? await RestoreAsync(beside.PathOf("In/App/App.csproj"))
			?? await RestoreAsync(builtOn.PathOf("Clean/Clean.csproj"))
			?? await RestoreAsync(stale.PathOf("Beside/Beside.csproj"))
			?? await RestoreAsync(unsettled.Csproj!)
			?? await RestoreAsync(unowed.Csproj!, "-p:DropIt=true")
			?? await RestoreAsync(swept.Csproj!)
			?? await RestoreAsync(repo.Csproj!)
			?? await RestoreAsync(errs.Csproj!);
		
		string? gitProblem = null;
		
		foreach(var fx in new[] { repo, errs }) {
			
			fx.Write(".gitignore", "bin/\nobj/\n");
			
			gitProblem ??= Git(fx, "init", "-q")
				?? Git(fx, "add", "-A")
				?? Git(fx, "-c", "user.name=Harness", "-c", "user.email=harness@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "initial");
			
			// After the commit: a file git has never seen.
			fx.Write("New.cs", Warns("New"));
		}
		
		// A rename, staged: the one entry of a status listing that takes two names.
		gitProblem ??= Git(repo, "mv", "ab c.cs", "Moved.cs");
		
		if(setupProblem is null)
			foreach(var fx in new[] { stale, unsettled, unowed, swept, never, repo, errs, builtOn })
				await fx.WarmAsync(ctx);
		
		// By its solution: the fixture's own directory holds none, and would load as loose sources.
		if(setupProblem is null)
			await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = beside.PathOf("In/In.slnx") });
		
		Task<JsonNode?> Diagnose(object args) => ctx.CallToolJsonAsync("roslyn_get_diagnostics", args);
		Task<JsonNode?> Build(object args)    => ctx.CallToolJsonAsync("roslyn_build_project", args);
		
		static string[] Files(JsonNode? answer) =>
			answer?["files"] is JsonArray files ? [..files.Select(file => file?["file"]?.GetValue<string>() ?? "").Order(StringComparer.Ordinal)] : [];
		
		static string[] Codes(JsonNode? answer) =>
			answer?["files"] is JsonArray files
				? [..files
					.SelectMany(file => file?["in"] as JsonArray ?? [])
					.SelectMany(group => group?["findings"] as JsonArray ?? [])
					.Select(finding => finding?["code"]?.GetValue<string>() ?? "")]
				: [];
		
		static string Text(JsonNode? answer, string property) => answer?[property]?.GetValue<string>() ?? "";
		
		const int uses = UseFiles * UsesPerFile;
		
		// In the solution: the uses, the error that is no unknown name, and the six unknown names beside.
		const int besides = 6, inSolution = uses + 1 + besides;
		
		var tests = new List<TestCase> {
			
			// The report itself. The load is healthy, so before this the answer was twenty-one errors
			// and a guess. It now names the package and the project, sends the caller to a restore,
			// counts the twenty errors with their code, and still lists the one error that is the code's.
			new("load errors: a restore without a declared package leads the answer, and its errors are counted", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer  = await Diagnose(new { projectPath = staleSln });
				var hint    = Text(answer, "hint");
				var counted = answer?["errors_from_load"];
				
				if(!hint.Contains("Short (Fake.Gateway)") || !hint.Contains("roslyn_restore_packages") || !hint.StartsWith($"{uses} of the {inSolution} error(s)"))
					
					return (false, $"FAIL  (the hint does not lead with the count, the project, the package and the restore: '{hint}')");
				
				if(counted?["count"]?.GetValue<int>() != uses || counted["codes"]?["CS0246"]?.GetValue<int>() != uses || counted["files"]?.GetValue<int>() != UseFiles || counted["examples"] is not JsonArray { Count: 1 })
					
					return (false, $"FAIL  (errors_from_load is not {uses} CS0246 in {UseFiles} files with their one message: {counted?.ToJsonString()})");
				
				// What stays listed: the error that is no unknown name, and the unknown names of the
				// project beside, whose restore is whole.
				return answer?["error_count"]?.GetValue<int>() == inSolution
					&& answer["total"]?.GetValue<int>() == 1 + besides
					&& Files(answer).SequenceEqual(["Beside/Miss.cs", "Short/Real.cs"], PathsAlike)
					&& answer["possible_workspace_load_issue"]?.GetValue<bool>() == true
					? (true, "PASS  (led with the restore; twenty errors counted, every error in error_count, the other project's and the code's own listed)")
					: (false, $"FAIL  (expected {inSolution} in error_count and only Beside/Miss.cs and Short/Real.cs listed: {answer?.ToJsonString()})");
			}),
			
			// The way to see the counted errors: one file's are listed, with the same explanation.
			new("load errors: with filePath the file's errors are listed, under the same explanation", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Diagnose(new { projectPath = staleSln, filePath = "Short/Use1.cs" });
				
				return answer?["errors_from_load"] is null && Codes(answer).SequenceEqual(["CS0246"]) && answer?["total"]?.GetValue<int>() == UsesPerFile && Text(answer, "hint").Contains("roslyn_restore_packages")
					? (true, "PASS  (the four errors of the file are listed, and the hint names the restore)")
					: (false, $"FAIL  (expected the file's four CS0246 listed and the restore named: {answer?.ToJsonString()})");
			}),
			
			// The build tool's Roslyn check stops at the same errors. A build without a restore
			// would print them all again, so none runs, and the answer is the one above.
			new("load errors: roslyn_build_project runs no build on such errors and says the same", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Build(new { projectPath = staleSln });
				
				return answer?["build_skipped"]?.GetValue<bool>() == true
					&& Text(answer, "skip_reason").Contains("roslyn_restore_packages")
					&& Text(answer, "hint").Contains("Short (Fake.Gateway)")
					&& answer["errors_from_load"]?["count"]?.GetValue<int>() == uses
					&& answer["error_count"]?.GetValue<int>() == inSolution
					&& Files(answer).SequenceEqual(["Beside/Miss.cs", "Short/Real.cs"], PathsAlike)
					? (true, "PASS  (no build; the restore is named, twenty errors counted, the rest listed)")
					: (false, $"FAIL  (expected a skipped build with the errors counted: {answer?.ToJsonString()})");
			}),
			
			// The control. The same errors, and a package in the project file that the restore
			// lacks, but under a condition on a property only MSBuild can evaluate. Nothing is
			// claimed and nothing is counted: the answer is the guess it was before.
			new("load errors: a package under a condition the text does not settle is not claimed", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Diagnose(new { projectPath = unsettled.Csproj });
				var hint   = Text(answer, "hint");
				
				return answer?["errors_from_load"] is null && answer?["total"]?.GetValue<int>() == uses + 1 && !hint.Contains("Fake.Gateway") && hint.Contains("High volume")
					? (true, "PASS  (every error listed, the package not named, the hint a guess from the shape)")
					: (false, $"FAIL  (expected all {uses + 1} errors listed and no claim about the restore: {answer?.ToJsonString()})");
			}),
			
			// The readings that looked settled. A package for net48 in a net10.0 project, one in a
			// props file whose import is under a condition, one included and removed again, and one
			// under a comparison of the configuration and a platform, which is false in Debug: the
			// restore owes none of them, and claiming one would count twenty real errors as the
			// load's and send the caller to a restore that changes nothing. The fifth is removed in
			// a file behind a conditional import, which is read for what it removes though not for
			// what it declares.
			new("load errors: a package of another framework, a conditional import, a removed one or a compound comparison is not claimed", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Diagnose(new { projectPath = unowed.Csproj });
				var hint   = Text(answer, "hint");
				
				return answer?["errors_from_load"] is null && answer?["total"]?.GetValue<int>() == uses + 1 && !hint.Contains("Fake.") && hint.Contains("High volume")
					? (true, "PASS  (every error listed, none of the seven packages named)")
					: (false, $"FAIL  (expected all {uses + 1} errors listed and no package claimed, hint '{hint}': {answer?.ToJsonString()})");
			}),
			
			// A Remove of every package reference, as an item expression. Without it the project
			// would declare Fake.Swept under no condition, which the restore lacks; what the
			// expression takes out is not read off the text, so nothing is claimed.
			new("load errors: nothing is claimed of a project with a Remove that needs evaluating", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Diagnose(new { projectPath = swept.Csproj });
				var hint   = Text(answer, "hint");
				
				return answer?["errors_from_load"] is null && answer?["total"]?.GetValue<int>() == uses + 1 && !hint.Contains("Fake.") && hint.Contains("High volume")
					? (true, "PASS  (every error listed, the package not named)")
					: (false, $"FAIL  (expected all {uses + 1} errors listed and no package claimed, hint '{hint}': {answer?.ToJsonString()})");
			}),
			
			// What the workspace reports itself: a project never restored. Its errors are counted too.
			new("load errors: the errors of a project that was never restored are counted", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				if(File.Exists(never.PathOf("obj/project.assets.json")))
					
					return Skip.SetupUnavailable("the fixture has an assets file though nothing restored it");
				
				var answer = await Diagnose(new { projectPath = never.Csproj });
				var hint   = Text(answer, "hint");
				
				if(answer?["errors_from_load"]?["codes"]?["CS0246"] is null)
					
					return Skip.SetupUnavailable($"this SDK resolves no references at all without an assets file, so the errors are of other kinds: {answer?.ToJsonString()}");
				
				return answer["errors_from_load"]?["count"]?.GetValue<int>() == uses && hint.Contains("of the") && hint.Contains("never restored") && hint.Contains("roslyn_restore_packages") && Codes(answer).Contains("CS0029")
					? (true, "PASS  (twenty errors counted under the hint that it was never restored; the code's own error listed)")
					: (false, $"FAIL  (expected the errors counted and the restore named: {answer.ToJsonString()})");
			}),
			
			// changedOnly. The control first: without it every warning is listed.
			new("changed only: without it, the warnings of every file are listed", async () =>
			{
				if((setupProblem ?? gitProblem) is { } problem)
					
					return Skip.SetupUnavailable(problem);
				
				var answer = await Diagnose(new { projectPath = repo.Csproj });
				
				return Files(answer).SequenceEqual(["Moved.cs", "New.cs", "Old.cs", "c.cs"]) && answer?["not_listed"] is null
					? (true, "PASS  (four files, one warning each)")
					: (false, $"FAIL  (expected a warning in each of the four files: {answer?.ToJsonString()})");
			}),
			
			// The renamed file and the untracked one are changed; the committed ones are counted,
			// c.cs among them, which the name the rename came from must not make a changed file.
			// The counts of the answer still cover everything.
			new("changed only: a warning is listed for a renamed and an untracked file, and counted for a committed one", async () =>
			{
				if((setupProblem ?? gitProblem) is { } problem)
					
					return Skip.SetupUnavailable(problem);
				
				var answer = await Diagnose(new { projectPath = repo.Csproj, changedOnly = true });
				
				return Files(answer).SequenceEqual(["Moved.cs", "New.cs"])
					&& Text(answer, "not_listed") == "2 warning(s) in 2 unchanged file(s)"
					&& answer?["warning_count"]?.GetValue<int>() == 4
					&& answer["total"]?.GetValue<int>() == 2
					&& Text(answer, "summary").Contains("not listed: 2 warning(s)")
					? (true, "PASS  (two files listed, two warnings counted, four in warning_count)")
					: (false, $"FAIL  (expected Moved.cs and New.cs listed and Old.cs and c.cs counted: {answer?.ToJsonString()})");
			}),
			
			// The case of the report: a build that succeeds, with the warnings of files nobody touched.
			new("changed only: a successful build lists the warnings of changed files only", async () =>
			{
				if((setupProblem ?? gitProblem) is { } problem)
					
					return Skip.SetupUnavailable(problem);
				
				var answer = await Build(new { projectPath = repo.Csproj, changedOnly = true });
				
				if(answer?["succeeded"]?.GetValue<bool>() != true || Text(answer, "source") != "msbuild")
					
					return (false, $"FAIL  (the fixture did not build: {answer?.ToJsonString()})");
				
				return Files(answer).SequenceEqual(["Moved.cs", "New.cs"]) && Text(answer, "not_listed") == "2 warning(s) in 2 unchanged file(s)" && answer["warning_count"]?.GetValue<int>() == 4
					? (true, "PASS  (built; two files listed, two warnings counted, four in warning_count)")
					: (false, $"FAIL  (expected Moved.cs and New.cs listed and Old.cs and c.cs counted: {answer.ToJsonString()})");
			}),
			
			// An error is never left out: Bad.cs is committed and unchanged, and is listed.
			new("changed only: an error in an unchanged file is still listed", async () =>
			{
				if((setupProblem ?? gitProblem) is { } problem)
					
					return Skip.SetupUnavailable(problem);
				
				var answer = await Diagnose(new { projectPath = errs.Csproj, changedOnly = true });
				
				return Files(answer).SequenceEqual(["Bad.cs", "New.cs"]) && Text(answer, "not_listed") == "1 warning(s) in 1 unchanged file(s)" && answer?["error_count"]?.GetValue<int>() == 1
					? (true, "PASS  (the error and the changed file's warning listed, the unchanged file's warning counted)")
					: (false, $"FAIL  (expected Bad.cs and New.cs listed and Old.cs counted: {answer?.ToJsonString()})");
			}),
			
			// The same through the build tool's Roslyn check, which is where a build with errors ends.
			new("changed only: the Roslyn check of roslyn_build_project applies it too", async () =>
			{
				if((setupProblem ?? gitProblem) is { } problem)
					
					return Skip.SetupUnavailable(problem);
				
				var answer = await Build(new { projectPath = errs.Csproj, changedOnly = true });
				
				return answer?["build_skipped"]?.GetValue<bool>() == true && Files(answer).SequenceEqual(["Bad.cs", "New.cs"]) && Text(answer, "not_listed") == "1 warning(s) in 1 unchanged file(s)" && answer["warning_count"]?.GetValue<int>() == 2
					? (true, "PASS  (no build; the error and the changed file's warning listed, the other counted)")
					: (false, $"FAIL  (expected a skipped build with Bad.cs and New.cs listed: {answer?.ToJsonString()})");
			}),
			
			// A project is built with the projects it references, and the check that stands in for
			// the build must see their errors (#614). App has no error of its own: checked alone it
			// was clean, and where its code used what the broken project declares, the errors listed
			// were App's and pointed at a file where nothing was wrong. Lib's one error (a string
			// given to an int) must be listed, with no build run, and the hint must name Lib as
			// what App is built on.
			new("build: the Roslyn check of one project lists the errors of a project it is built on", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Build(new { projectPath = builtOn.PathOf("App/App.csproj") });
				
				var files = Files(answer);
				
				return answer?["build_skipped"]?.GetValue<bool>() == true && files.Length == 2
					&& files.Contains("Lib/Lib.cs", PathsAlike) && files.Contains("App/App.cs", PathsAlike)
					&& Text(answer, "hint").Contains("1 error is in Lib.csproj") && Text(answer, "hint").Contains("built on")
					? (true, "PASS  (no build; Lib's error listed beside App's and named as the cause)")
					: (false, $"FAIL  (expected a skipped build with App/App.cs and Lib/Lib.cs listed and Lib.csproj named: {answer?.ToJsonString()})");
			}),
			
			// The solution, where Lib is itself among the projects checked: its error is listed by
			// the pass over the targets, and is named as where to start all the same. Left out of
			// the hint because it was listed already, an agent read App's and Lib's errors as equals.
			new("build: the Roslyn check of a solution names the project its other projects are built on", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Build(new { projectPath = builtOn.PathOf("BuiltOn.slnx") });
				
				return answer?["build_skipped"]?.GetValue<bool>() == true && Files(answer).Length == 2
					&& Text(answer, "hint").Contains("1 error is in Lib.csproj, which the projects checked are built on")
					? (true, "PASS  (no build; Lib.csproj named as the cause)")
					: (false, $"FAIL  (expected a skipped build with Lib.csproj named in the hint: {answer?.ToJsonString()})");
			}),
			
			// Through a solution of several projects, a C# file that no project has is answered before
			// any compilation is asked (#617): that answer names the directory the path was looked for
			// in too, the solution's, where it said "the workspace root" and left which one to guess.
			new("a file in no project of a solution is answered with the directory its path was looked for in", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var root    = Path.GetFileName(Path.GetDirectoryName(builtOn.PathOf("BuiltOn.slnx"))!);
				var outline = await ctx.CallToolJsonAsync("roslyn_get_file_outline", new { filePath = "App/Missing617.cs", projectPath = builtOn.PathOf("BuiltOn.slnx") });
				var read    = await ctx.CallToolJsonAsync("roslyn_read_file", new { filePath = "App/Missing617.cs", projectPath = builtOn.PathOf("BuiltOn.slnx") });
				
				bool Names(JsonNode? answer) => Text(answer, "error").Contains("Missing617.cs") && Text(answer, "hint").Contains("taken from the workspace root") && Text(answer, "hint").Contains(root);
				
				return Names(outline) && Names(read)
					? (true, "PASS  (the outline and the read both name the solution's directory)")
					: (false, $"FAIL  (expected the root in both hints: {outline?.ToJsonString()} / {read?.ToJsonString()})");
			}),
			
			// A project with no error of its own is not held back by the check: what it is built on
			// is looked at only to explain errors the check found, and here it found none. The build
			// runs, fails in Lib, and names the file itself.
			new("build: a project without errors of its own is built, and the build names the project it is built on", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var answer = await Build(new { projectPath = builtOn.PathOf("Clean/Clean.csproj") });
				
				// The build that ran says what it ran under (#617): no configuration is set for the
				// harness's servers, so MSBuild's default, named as that; or what the machine's
				// Configuration variable says, which the build inherits.
				return answer?["build_skipped"]?.GetValue<bool>() != true && answer?["source"]?.GetValue<string>() != "roslyn"
					&& Files(answer).Any(file => file.Replace('\\', '/').EndsWith("Lib/Lib.cs", StringComparison.Ordinal))
					&& (Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
							.Where(variable => "Configuration".Equals(variable.Key as string, StringComparison.OrdinalIgnoreCase))
							.Select(variable => variable.Value as string).FirstOrDefault(value => value is { Length: > 0 }) is { } inherited
						? Text(answer, "configuration") == inherited && Text(answer, "configuration_source").Contains("environment")
						: Text(answer, "configuration") == "Debug" && Text(answer, "configuration_source").Contains("MSBuild's default"))
					? (true, "PASS  (built under Debug; the build's error is in Lib/Lib.cs)")
					: (false, $"FAIL  (expected a Debug build that fails in Lib/Lib.cs: {answer?.ToJsonString()})");
			}),
			
			// The project built on lies beside the solution's directory. Its error is listed all the
			// same, and named as the cause: for the project alone, where it is diagnosed as what App
			// is built on, and for the solution, where it is a project checked itself and the pass
			// over those leaves out files outside the root. A check that is skipped has no
			// configuration to name.
			new("build: the errors of a project built on are listed where its files lie beside the workspace root", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var project  = await Build(new { projectPath = beside.PathOf("In/App/App.csproj") });
				var solution = await Build(new { projectPath = beside.PathOf("In/In.slnx") });
				
				bool Named(JsonNode? answer, string built) => answer?["build_skipped"]?.GetValue<bool>() == true && answer["configuration"] is null
					&& Files(answer).Length == 2 && Files(answer).Any(file => file.Replace('\\', '/').EndsWith("Out/Lib/Lib.cs", StringComparison.Ordinal))
					&& Text(answer, "hint").Contains($"1 error is in Lib.csproj, which {built} built on");
				
				return Named(project, "the project is") && Named(solution, "the projects checked are")
					? (true, "PASS  (Lib's error listed and named, for the project and for the solution)")
					: (false, $"FAIL  (expected Out/Lib/Lib.cs listed and Lib.csproj named in both: {project?.ToJsonString()} / {solution?.ToJsonString()})");
			}),
			
			// A workspace in no repository has no changed files to ask for. Leaving every warning
			// out would read as a clean project, so everything is listed and the answer says why.
			new("changed only: outside a git repository everything is listed, with a caution", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				var plain  = await Diagnose(new { projectPath = unsettled.Csproj });
				var answer = await Diagnose(new { projectPath = unsettled.Csproj, changedOnly = true });
				
				return Text(answer, "_caution").Contains("changedOnly was not applied") && answer?["not_listed"] is null && answer?["total"]?.GetValue<int>() == plain?["total"]?.GetValue<int>()
					? (true, "PASS  (cautioned, and as many findings as without it)")
					: (false, $"FAIL  (expected the caution and the whole list: {answer?.ToJsonString()})");
			}),
			
			// The compile check of roslyn_multi_edit, asked as dry runs so the fixture stays as it
			// is. New code in Short that uses the package its restore lacks is an unknown name the
			// load explains: refusing it would refuse every use of that package until a restore.
			// It is not counted, the answer says so with the project and the package, and it does
			// not claim that the batch compiles. Two things must still refuse, or the rule has
			// switched the check off: an error of another kind in Short, and an unknown name in
			// Beside, whose restore is whole.
			new("load errors: the compile check of roslyn_multi_edit sets an unknown name aside only where the restore is short", async () =>
			{
				if(setupProblem is not null)
					
					return Skip.SetupUnavailable(setupProblem);
				
				Task<JsonNode?> Would(string filePath, string pattern, string replacement) => ctx.CallToolJsonAsync("roslyn_multi_edit", new {
					edits = new[] { new { op = "roslyn_replace_in_file", filePath, pattern, replacement } }, dryRun = true, checkCompiles = true, projectPath = staleSln });
				
				var aside   = await Would("Short/Real.cs", "int number = \"text\";", "int number = \"text\"; Fake.Gateway.Client client;");
				var other   = await Would("Short/Real.cs", "int number = \"text\";", "int number = \"text\"; int more = \"text\";");
				var whole   = await Would("Beside/Miss.cs", "Nowhere.Thing f)", "Nowhere.Thing f, Nowhere.Thing g)");
				var caution = Text(aside, "_caution");
				
				return aside?["added_errors"] is null && aside?["compile_check"] is null && Text(aside, "message").StartsWith("Dry run", StringComparison.Ordinal)
					&& caution.Contains("1 error(s) the batch would add") && caution.Contains("Short (Fake.Gateway)") && caution.Contains("roslyn_restore_packages")
					&& other?["added_error_count"]?.GetValue<int>() == 1
					&& whole?["added_error_count"]?.GetValue<int>() == 1
					? (true, "PASS  (the use of the missing package was set aside and said; the other error and the other project's unknown name were refused)")
					: (false, $"FAIL  (expected one set aside and two refused: {aside?.ToJsonString()} / {other?.ToJsonString()} / {whole?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Load Errors ({tests.Count} tests)", tests, Teardown: () => {
			
			foreach(var fx in new[] { stale, unsettled, unowed, swept, never, repo, errs, builtOn, beside })
				fx.Dispose();
			
			return Task.CompletedTask;
		});
	}
	
	// Runs git in a fixture. Null when it worked, else why not: a machine without git cannot build
	// the changedOnly fixtures.
	static string? Git(FixtureProject fx, params string[] arguments)
	{
		var (ok, output) = TestFixtures.RunTool("git", ["-C", fx.Dir, ..arguments]);
		
		return ok ? null : $"git {arguments[0]} failed in the fixture{(output.Length > 0 ? $": {output.Trim()}" : " (is git installed?)")}";
	}
	
	// Restores a fixture outside the server, before its first load, as Partial References does.
	// Null when it worked, else why not.
	internal static async Task<string?> RestoreAsync(string csproj, params string[] more)
	{
		try {
			
			var psi = new ProcessStartInfo("dotnet") {
				WorkingDirectory       = Path.GetDirectoryName(csproj)!,
				RedirectStandardOutput = true,
				RedirectStandardError  = true,
				UseShellExecute        = false,
			};
			
			foreach(var argument in (string[]) ["restore", csproj, "/nologo", "-tl:off", ..more])
				psi.ArgumentList.Add(argument);
			
			using var process = Process.Start(psi)!;
			
			var output = process.StandardOutput.ReadToEndAsync();
			var errors = process.StandardError.ReadToEndAsync();
			
			await process.WaitForExitAsync();
			
			var text = (await output + await errors).Trim();
			
			return process.ExitCode == 0 ? null : $"dotnet restore failed for the fixture (exit code {process.ExitCode}): {(text.Length > 400 ? text[^400..] : text)}";
		}
		catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) {
			
			return $"dotnet restore could not be started for the fixture: {ex.Message}";
		}
	}
}
