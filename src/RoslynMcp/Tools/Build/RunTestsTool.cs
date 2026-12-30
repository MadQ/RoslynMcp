using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     <c>roslyn_run_tests</c> (#662): builds, runs <c>dotnet test</c> and answers the failed tests
///     as data. Agents left the toolset for the shell to run tests more often than for anything
///     else, and each wrote the same there: the output into a file, a search of it for the
///     failures, and a second run for an assertion message the console had cut.
///     <para>
///         Two test platforms, and a repository is on one of them: <c>global.json</c> says so
///         (<c>test.runner</c>), and <c>dotnet test</c> refuses a project of the other. VSTest
///         writes a TRX file for every framework. Microsoft.Testing.Platform has no result file
///         every framework writes, and an option a test application does not know ends its run
///         before any test: the option for one is chosen by what the projects reference, a run
///         whose option was refused is made again without it, and without a result file the
///         run's summary gives the counts and its output the rest.
///     </para>
///     <para>
///         The build holds the MSBuild gate as every build does; the run does not
///         (<see cref="DotnetRunner.RunOutsideGateAsync"/>): it builds nothing, and minutes of tests
///         must not hold every workspace load behind them.
///     </para>
/// </summary>
[McpServerToolType]
internal sealed class RunTestsTool : RoslynMcpTool
{
	public RunTestsTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	const string TestingPlatform = "Microsoft.Testing.Platform";
	
	const int MaxListed  = 30;
	const int MaxMessage = 4000;
	const int MaxOutput  = 2000;
	const int MaxFrames  = 8;
	
	// A stack frame that names its source: "at Ns.Type.Method() in C:\repo\File.cs:line 12".
	// The word before the number is the runtime's and is translated; TUnit prints none.
	static readonly Regex Frame = new(@"\bin (?<file>.+?):(?:\w+ )?(?<line>\d+)\s*$");
	
	// The summary a run on Microsoft.Testing.Platform ends with, one count per line.
	static readonly Regex PlatformCount = new(@"^\s*(?<what>total|failed|succeeded|skipped):\s*(?<count>\d{1,9})\s*$", RegexOptions.Multiline);
	
	// VSTest's summary, one line per test assembly. Nine digits at most in both: the lines are
	// looked for in what tests print too, and a longer number is no count and no int.
	static readonly Regex VSTestCounts = new(@"Failed:\s*(?<failed>\d{1,9}),\s*Passed:\s*(?<passed>\d{1,9}),\s*Skipped:\s*(?<skipped>\d{1,9}),\s*Total:\s*(?<total>\d{1,9})(?!\d)");
	
	/// <summary>One test of a result file.</summary>
	sealed record Ran(string Name, string Outcome, long DurationMs, string? Message, string? Stack, string? Output, string? Assembly, string? Framework);
	
	[McpServerTool(Name = "roslyn_run_tests", Title = "Run Tests", OpenWorld = true, Destructive = false, Idempotent = false)]
	[Description(
		"Runs the tests of a project or solution and returns the counts (total, passed, failed, skipped) and each failed test as data: " +
		"its name, its message with expected and actual, the first frame of its stack that is in source (file, line, the line's text, and the declaration " +
		"with its lines for roslyn_read_file and where its node starts for roslyn_replace_in_code), the stack's frames in source, and what the test wrote. " +
		"Skipped tests come with their reason; passed tests are counted. " +
		"Use this instead of dotnet test in a shell: nothing needs to be redirected to a file and searched, and no message is cut. " +
		"Builds first, as roslyn_build_project does and without a restore; where the build fails no test runs and the answer has build_failed with the errors " +
		"grouped as that tool groups them. noBuild: true runs what is built already, for a second run with another filter. " +
		"filter runs some of the tests. The run then goes on without holding up other builds, for maxSeconds at most; " +
		"a build started while tests run can find the binaries in use (MSB3027 on Windows), so wait for the run or build with artifactsPath. " +
		"Works for xunit, NUnit, MSTest and TUnit, on VSTest and on Microsoft.Testing.Platform (platform in the answer says which; a repository's global.json decides it). " +
		"results_from is 'trx' where a result file gave the tests, and 'output' where the test projects write none: " +
		"then the counts come from the run's summary and output holds its end, which names the failed tests. " +
		"Tests run the repository's code, with whatever that reaches. " +
		"Requires a .csproj to be present.")]
	public async Task<object> RunTests(
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description(
			"Which tests to run, in the runner's own syntax, passed on as it is. For xunit, NUnit and MSTest the VSTest filter: " +
			"'FullyQualifiedName~OrderTests' (contains), 'Name=Adds', 'Category=Fast', joined with & and |. " +
			"For TUnit a tree filter: '/*/Namespace/Class/Method', with * for any part. Omit to run every test."
		)] string? filter = null,
		[Description("When true, no build runs before the tests: the binaries of the last build are tested as they are. Default: false.")] bool noBuild = false,
		[Description("The seconds the test run may take, 10 to 3600; the build before it is not counted. Past it the run is ended, tests in progress with it, and the answer has timed_out with the end of the output. Default: 300.")] int maxSeconds = 300,
		[Description("A folder for the build's output, as roslyn_build_project takes it (e.g. '.artifacts/tests'): for when a running application holds the usual bin folder. The tests then run from there. With noBuild, the folder an earlier call built into.")] string? artifactsPath = null,
		[Description("Environment variables for the test run, e.g. { \"UPDATE_SNAPSHOTS\": \"1\" }: values are strings, and null removes a variable the tests would inherit. Not set for the build before the run. No place for a secret: a call that is refused is logged with its arguments.")] Dictionary<string, string?>? environment = null)
	{
		using var scope = BeginTool("roslyn_run_tests", filter, new { filter, noBuild, maxSeconds, artifactsPath, environment = environment?.Keys });
		
		// What the system refuses in a variable's name or value would end the call unhandled.
		if(environment?.FirstOrDefault(variable => variable.Key.Length == 0 || variable.Key.AsSpan().ContainsAny('=', '\0') || variable.Value?.Contains('\0') == true) is { Key: { } refused })
			
			return scope.Error(new ErrorResult($"environment: '{refused}' cannot be set. A variable's name is not empty and holds no '=', and neither name nor value holds a NUL character."));
		
		if(environment is { Count: > 0 })
			scope.Record($"environment: {string.Join(", ", environment.Keys)}");
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out var csprojPath, out var wsError))
			
			return scope.Error(wsError);
		
		if(!isMSBuild)
			
			return scope.Error(new ErrorResult("No .csproj found — tests run only in MSBuildWorkspace mode."));
		
		// Where dotnet runs: the workspace's own directory, as for a build (#626).
		var buildDirectory = WalkRootOf(rootPath);
		
		string? artifacts = null;
		
		if(!string.IsNullOrWhiteSpace(artifactsPath) && !TryResolveArtifacts(artifactsPath, projectPath, rootPath, buildDirectory, csprojPath, scope, out artifacts, out var artifactsError))
			
			return scope.Error(artifactsError);
		
		if(string.IsNullOrWhiteSpace(filter))
			filter = null;
		
		var target     = ResolvedTargetPath(projectPath, csprojPath);
		var isSolution = !target.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
		var settings   = BuildSettingsOf(projectPath);
		var onPlatform = UsesTestingPlatform(buildDirectory);
		var platform   = onPlatform ? TestingPlatform : "VSTest";
		
		if(!settings.IsNone)
			scope.Record(settings.Describe());
		
		// The loaded projects say which options the test applications take, and how a file of
		// theirs is parsed. On the platform the options hang on the references, so a reload that
		// is waiting is run first: a restore flags one and runs none (#645), and the snapshot
		// from before it has no reference of any package. Elsewhere the snapshot the workspace
		// holds will do, and a reload is not worth waiting for.
		Solution? loaded = null;
		
		if(onPlatform && TryResolveSolution(projectPath, out var current, out _))
			loaded = current;
		else {
			
			try {
				loaded = workspace.PeekSolution(projectPath);
			}
			catch(Exception ex) when(ex is InvalidOperationException or IOException) {
				scope.Record($"the loaded projects could not be read: {ex.Message}");
			}
		}
		
		var (report, filterOption, mixed) = onPlatform ? PlatformOptions(loaded, target, isSolution) : (null, "--filter", false);
		
		if(mixed && filter is not null)
			
			return scope.Error(new ErrorResult("The test projects here take different filters: TUnit a tree filter (--treenode-filter), the others the VSTest filter (--filter). One filter cannot be handed to both.") {
				Hint = "Name one test project as projectPath, with the filter in its syntax."
			});
		
		var clock = System.Diagnostics.Stopwatch.StartNew();
		
		if(!noBuild) {
			
			string built;
			int    code;
			
			try {
				(built, _, code) = await DotnetRunner.RunAsync(BuildTool.BuildArgs(target, null, settings, artifacts, null), buildDirectory, scope.Record, cancellationToken);
			}
			catch(OperationCanceledException) {
				
				scope.Failed("cancelled");
				throw;
			}
			catch(InvalidOperationException ex) {
				
				return scope.Failed(ex.Message, new ErrorResult(ex.Message) { Hint = ex.InnerException?.Message });
			}
			
			if(!BuildTool.BuildSucceeded(built, code, rootPath, buildDirectory)) {
				
				SecurityBoundary? readable = TryResolveFileContext(projectPath, out _, out var allowed, out _) ? allowed : null;
				
				var findings = await BuildTool.LocateAsync(BuildTool.ParseMSBuildDiagnostics(built, rootPath, buildDirectory), readable, loaded, rootPath, cancellationToken);
				var errors   = Array.FindAll(findings, finding => finding.Severity == "error");
				
				return scope.Outcome("build failed — no test run", new RunTestsResult(false, null, null, null, null, clock.ElapsedMilliseconds, platform) {
					BuildFailed  = true,
					ErrorCount   = errors.Length,
					Files        = DiagnosticPlace.Group(errors),
					General      = DiagnosticPlace.General(errors),
					ErrorDetails = errors.Length == 0
						? BuildTool.TailLines(string.Join('\n', built.Split('\n').Where(line => BuildTool.OutputOn(line) is null)), 30)
						: null,
					Hint = settings.SolutionConfigurationHint(built)
						?? (built.Contains("NETSDK1004", StringComparison.Ordinal)
							? "The build failed, so no test ran: the projects are not restored, and the build runs without a restore. Call roslyn_restore_packages, then roslyn_run_tests again."
							: "The build failed, so no test ran. Only its errors are listed; roslyn_build_project answers the same build with its warnings.")
				});
			}
		}
		
		// The server's own folder for the result files, never one of the workspace: nothing a
		// project compiles or a search finds, and gone when the call has read it.
		// Made by the system, for this user alone: a folder all runs share under the temporary
		// directory is the first user's on a machine with several.
		string? results = null;
		
		string   output;
		TimeSpan elapsed;
		int      exitCode;
		bool     timedOut;
		var      ran = new List<Ran>();
		var      trx = 0;
		
		try {
			
			results = Directory.CreateTempSubdirectory("RoslynMcp.TestResults.").FullName;
			
			// Where the last attempt wrote, which is the one that is read.
			var read = results;
			
			for(var attempt = 0; ; attempt++) {
				
				// What a refused attempt wrote is not this attempt's: read with it, a test
				// application that ran before another refused would be counted twice.
				// A folder per attempt, and not the files deleted: one still held by the
				// application that refused would fail the call instead of running it again.
				var into = attempt == 0 ? results : Directory.CreateDirectory(Path.Combine(results, $"attempt{attempt}")).FullName;
				
				read = into;
				
				(output, elapsed, exitCode, timedOut) = await DotnetRunner.RunOutsideGateAsync(
					TestArgs(target, isSolution, onPlatform, report, filterOption, filter, into, artifacts, settings),
					buildDirectory, TimeSpan.FromSeconds(Math.Clamp(maxSeconds, 10, 3600)), scope.Record, cancellationToken, environment);
				
				// A test application that does not know an option runs no test and says which
				// (exit code 5), at once. The options were chosen by what the workspace knows
				// of the projects, which is nothing for one it has not loaded with its packages:
				// the run is made again without the option refused, twice at most. Told by the
				// option's own name in the output, whatever language the sentence is in.
				if(!onPlatform || timedOut || exitCode != 5 || attempt == 2)
					break;
				
				if(report is not null && output.Contains($"'{report}'", StringComparison.Ordinal)) {
					
					scope.Record($"{report} was refused: run again without a result file");
					report = null;
				}
				else if(filter is not null && output.Contains($"'{filterOption}'", StringComparison.Ordinal)) {
					
					var other = filterOption == "--filter" ? "--treenode-filter" : "--filter";
					
					scope.Record($"{filterOption} was refused: run again with {other}");
					filterOption = other;
				}
				else
					break;
			}
			
			foreach(var file in Directory.EnumerateFiles(read, "*.trx", SearchOption.AllDirectories)) {
				
				try {
					
					ran.AddRange(ReadTrx(file));
					trx++;
				}
				catch(Exception ex) when(ex is IOException or XmlException or UnauthorizedAccessException) {
					scope.Record($"a result file could not be read: {ex.Message}");
				}
			}
		}
		catch(OperationCanceledException) {
			
			scope.Failed("cancelled");
			throw;
		}
		catch(Exception ex) when(ex is InvalidOperationException or IOException or UnauthorizedAccessException) {
			
			return scope.Failed(ex.Message, new ErrorResult($"The test run could not be started: {ex.Message}") { Hint = ex.InnerException?.Message });
		}
		finally {
			
			try {
				
				if(results is not null && Directory.Exists(results))
					Directory.Delete(results, recursive: true);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				// A result file still held: left to the system's cleaning of its temporary folder.
			}
		}
		
		// The counts: from the result files where there are any, and a run that was ended left
		// none to trust; else from the summary the run printed; else unknown.
		int?    total = null, passed = null, failed = null, skipped = null;
		string? from  = null;
		
		if(trx > 0 && !timedOut) {
			
			(total, passed, failed, skipped) = (ran.Count, ran.Count(test => test.Outcome == "passed"), ran.Count(test => test.Outcome == "failed"), ran.Count(test => test.Outcome == "skipped"));
			from = "trx";
		}
		else if(!timedOut && CountsOf(output, onPlatform) is var (all, good, bad, left)) {
			
			(total, passed, failed, skipped) = (all, good, bad, left);
			from = "output";
		}
		
		// Only a run whose tests were counted: a project without tests ends with exit code 0
		// and no count, which is no test that passed.
		var succeeded = !timedOut && exitCode == 0 && failed is 0 && total is > 0;
		
		// The failed tests, each with the place in source its stack leads to.
		SecurityBoundary? boundary = TryResolveFileContext(projectPath, out _, out var trusted, out _) ? trusted : null;
		
		var sources    = new Dictionary<string, (SourceText Text, SyntaxNode Root)?>(SecurityBoundary.PathComparer);
		var assemblies = ran.Select(test => test.Assembly).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
		var frameworks = ran.Select(test => test.Framework).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
		var failures   = from == "trx" ? ran.Where(test => test.Outcome == "failed").OrderBy(test => test.Name, StringComparer.Ordinal).ThenBy(test => test.Framework, StringComparer.Ordinal).ToArray() : [];
		var skips      = from == "trx" ? ran.Where(test => test.Outcome == "skipped").OrderBy(test => test.Name, StringComparer.Ordinal).ToArray() : [];
		var listed     = new List<FailedTest>();
		
		foreach(var test in failures.Take(MaxListed))
			listed.Add(await FailedOfAsync(test, assemblies > 1, frameworks > 1, rootPath, boundary, loaded, sources, cancellationToken));
		
		// The run's own words, where the tests listed do not say how it ended.
		var tail = timedOut || from != "trx" || (!succeeded && listed.Count == 0) ? BuildTool.TailLines(output, 40) : null;
		
		var hint = timedOut
			? $"The run was ended after {(int) elapsed.TotalSeconds} s, the limit of the call, with tests still running: output is what it had printed. Raise maxSeconds, or run fewer tests with filter."
			: onPlatform && exitCode == 5
			? "The test application refused its command line (exit code 5), so no test ran: output says which option. "
				+ (filter is not null ? $"The filter was passed as {filterOption}; " : "")
				+ "A filter must be in the syntax of the project's test framework."
			: total is 0 && filter is not null
			? $"No test matched the filter, passed as {filterOption} '{filter}'. " + (filterOption == "--treenode-filter"
				? "A TUnit tree filter is '/Assembly/Namespace/Class/Method', with * for any part."
				: "A VSTest filter is 'FullyQualifiedName~Text', 'Name=Method' or 'Category=Value', joined with & and |.")
			: total is 0
			? "No test ran: the project or solution may hold no test project" + (noBuild ? ", or nothing is built where the run looked (noBuild)" : "") + ". output is the end of what the run printed."
			: total is null
			? "The run named no counts this tool could read, so it is not taken for passed: the project or solution may hold no test project. output is the end of what it printed."
			: from == "output" && failed > 0 && onPlatform
			? "These test projects write no result file, so the failed tests are named in output only. With the package Microsoft.Testing.Extensions.TrxReport referenced by the test projects, they are listed as data."
			: null
		;
		
		scope.Record(total is null ? $"counts unknown, exit {exitCode}" : $"{passed} passed, {failed} failed, {skipped} skipped from {from}");
		
		return scope.Outcome(timedOut ? "timed out" : succeeded ? "passed" : "failed", new RunTestsResult(succeeded, total, passed, failed, skipped, clock.ElapsedMilliseconds, platform) {
			ResultsFrom      = from,
			ExitCode         = timedOut ? null : exitCode,
			TimedOut         = timedOut ? true : null,
			FailedTests      = listed.Count > 0 ? [..listed] : null,
			FailedNotListed  = failures.Length > MaxListed ? failures.Length - MaxListed : null,
			SkippedTests     = skips.Length > 0 ? [..skips.Take(MaxListed).Select(test => new SkippedTest(test.Name, Cut(test.Message, 300)))] : null,
			SkippedNotListed = skips.Length > MaxListed ? skips.Length - MaxListed : null,
			Output           = tail,
			Hint             = hint
		});
	}
	
	/// <summary>
	///     Whether <c>dotnet test</c> run in <paramref name="directory"/> is on Microsoft.Testing.Platform:
	///     the <c>global.json</c> nearest above it says so, as dotnet reads it. A file that cannot
	///     be read says nothing, and VSTest is dotnet's default.
	/// </summary>
	static bool UsesTestingPlatform(string directory)
	{
		for(var at = directory; at is not null; at = Path.GetDirectoryName(at)) {
			
			var file = Path.Combine(at, "global.json");
			
			if(!File.Exists(file))
				continue;
			
			try {
				
				using var json = JsonDocument.Parse(FileReader.ReadAllText(file, FileReader.ConfigLimit), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
				
				return json.RootElement.ValueKind == JsonValueKind.Object
					&& json.RootElement.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.Object
					&& test.TryGetProperty("runner", out var runner) && runner.ValueKind == JsonValueKind.String
					&& string.Equals(runner.GetString(), TestingPlatform, StringComparison.OrdinalIgnoreCase);
			}
			catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException) {
				
				return false;
			}
		}
		
		return false;
	}
	
	/// <summary>
	///     The options the test applications of a run take, read off what their projects reference:
	///     the one that writes a TRX file, or none, and the one a filter is passed with. An option
	///     an application does not know ends its run before any test, so each is given only where
	///     every test project of the run has it. <c>Mixed</c>: some are TUnit and some are not, and
	///     no one filter option serves both.
	/// </summary>
	static (string? Report, string Filter, bool Mixed) PlatformOptions(Solution? solution, string target, bool isSolution)
	{
		// Each test application by the file names of its references; once per target framework
		// of a project, which changes no answer here.
		HashSet<string>[] applications = [..
			(solution?.Projects ?? [])
				.Where(project => isSolution || SecurityBoundary.PathComparer.Equals(project.FilePath, target))
				.Select(project => project.MetadataReferences.OfType<PortableExecutableReference>()
					.Select(reference => Path.GetFileName(reference.FilePath)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase))
				.Where(names => names.Contains("Microsoft.Testing.Platform.dll"))
		];
		
		// Nothing known, as for a project the workspace does not hold or has not restored: the
		// options most test applications take, which the run drops again where one is refused.
		if(applications.Length == 0)
			
			return ("--report-trx", "--filter", false);
		
		var tunit  = applications.Count(names => names.Contains("TUnit.Core.dll"));
		var report = applications.All(names => names.Contains("Microsoft.Testing.Extensions.TrxReport.dll")) ? "--report-trx"
			: applications.All(names => names.Contains("xunit.v3.core.dll")) ? "--report-xunit-trx"
			: null
		;
		
		return (report, tunit == applications.Length ? "--treenode-filter" : "--filter", tunit > 0 && tunit < applications.Length);
	}
	
	static string[] TestArgs(string target, bool isSolution, bool onPlatform, string? report, string filterOption, string? filter, string results, string? artifacts, BuildSettings settings)
	{
		var args = new List<string> { "test" };
		
		if(onPlatform) {
			
			// Without colours and without the progress lines a terminal would redraw.
			args.AddRange([isSolution ? "--solution" : "--project", target, "--no-build", "--no-ansi", "--no-progress", "--results-directory", results]);
			
			if(report is not null)
				args.Add(report);
		}
		else {
			
			// A prefix and no name: a solution's test assemblies each write a file there.
			args.AddRange([target, "--no-build", "--nologo", "--logger", "trx;LogFilePrefix=results", "--results-directory", results]);
		}
		
		if(filter is not null) {
			
			args.Add(filterOption);
			args.Add(filter);
		}
		
		if(artifacts is not null) {
			
			args.Add("--artifacts-path");
			args.Add(artifacts);
		}
		
		// Run as the workspace is loaded and built (#603): the configuration says where the
		// binaries are.
		args.AddRange(settings.Arguments(settings.Configuration, target));
		
		return [..args];
	}
	
	/// <summary>
	///     The tests of one TRX file. Only the results directly under <c>Results</c>: a data-driven
	///     MSTest test nests the result of each row inside its own, and counted with them it would
	///     be several tests. A test is named with its class where the file's own name for it has
	///     none (TUnit writes the method alone).
	/// </summary>
	static List<Ran> ReadTrx(string file)
	{
		var ran  = new List<Ran>();
		var root = FileReader.LoadXml(file).Root;
		
		if(root is null)
			
			return ran;
		
		var ns      = root.Name.Namespace;
		var methods = new Dictionary<string, (string? Class, string? Assembly, string? Framework)>(StringComparer.OrdinalIgnoreCase);
		
		foreach(var definition in root.Elements(ns + "TestDefinitions").Elements(ns + "UnitTest"))
			if(definition.Attribute("id")?.Value is { } id && definition.Element(ns + "TestMethod") is { } method)
				methods.TryAdd(id, (method.Attribute("className")?.Value, AssemblyOf(method.Attribute("codeBase")?.Value), FrameworkOf(method.Attribute("codeBase")?.Value)));
		
		foreach(var result in root.Elements(ns + "Results").Elements(ns + "UnitTestResult")) {
			
			var name = result.Attribute("testName")?.Value ?? "";
			var (type, assembly, framework) = result.Attribute("testId")?.Value is { } id && methods.TryGetValue(id, out var known) ? known : default;
			
			if(!string.IsNullOrEmpty(type) && !name.StartsWith(type, StringComparison.Ordinal))
				name = $"{type}.{name}";
			
			var outcome = result.Attribute("outcome")?.Value switch {
				// The second: the test passed and the run was ended later, which the exit code says.
				"Passed" or "PassedButRunAborted"            => "passed",
				"NotExecuted" or "Inconclusive" or "Pending" => "skipped",
				_                                           => "failed"
			};
			
			var said  = result.Element(ns + "Output");
			var error = said?.Element(ns + "ErrorInfo");
			var wrote = said?.Element(ns + "StdOut")?.Value;
			
			// Why a test was skipped is written in another place by each framework.
			var message = error?.Element(ns + "Message")?.Value
				?? (outcome == "skipped" ? said?.Element(ns + "DebugTrace")?.Value ?? wrote : null);
			
			if(outcome == "skipped" && message?.Trim() is { } reason)
				message = reason.StartsWith("Skipped: ", StringComparison.Ordinal) ? reason["Skipped: ".Length..] : reason;
			
			ran.Add(new(name, outcome,
				TimeSpan.TryParse(result.Attribute("duration")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var took) ? (long) took.TotalMilliseconds : 0,
				message, error?.Element(ns + "StackTrace")?.Value, outcome == "skipped" ? null : wrote, assembly, framework));
		}
		
		return ran;
	}
	
	/// <summary>The name of the test assembly a result file gives the path of; null for a path that is none.</summary>
	static string? AssemblyOf(string? codeBase)
	{
		try {
			return string.IsNullOrWhiteSpace(codeBase) ? null : Path.GetFileNameWithoutExtension(codeBase);
		}
		catch(ArgumentException) {
			return null;
		}
	}
	
	/// <summary>
	///     The target framework a test assembly was built for, read off the folder it lies in:
	///     <c>bin/Debug/net10.0</c>, or <c>debug_net10.0</c> below an artifacts folder. The result
	///     file names no framework, and a project built for several runs each test once per
	///     framework. Null where the folder's name is no framework's.
	/// </summary>
	static string? FrameworkOf(string? codeBase)
	{
		string? folder;
		
		try {
			folder = string.IsNullOrWhiteSpace(codeBase) ? null : Path.GetFileName(Path.GetDirectoryName(codeBase));
		}
		catch(ArgumentException) {
			return null;
		}
		
		if(folder is null)
			
			return null;
		
		var name = folder[(folder.LastIndexOf('_') + 1)..];
		
		// net10.0, net48, netstandard2.0, net10.0-windows: "net" and a version.
		return name.StartsWith("net", StringComparison.OrdinalIgnoreCase) && name.Any(char.IsAsciiDigit) ? name : null;
	}
	
	/// <summary>The counts a run printed in its summary, or null where it printed none this reads.</summary>
	static (int Total, int Passed, int Failed, int Skipped)? CountsOf(string output, bool onPlatform)
	{
		if(!onPlatform) {
			
			// One line per test assembly.
			var lines = VSTestCounts.Matches(output);
			
			long Sum(string group) => lines.Sum(line => long.Parse(line.Groups[group].Value));
			
			// Lines of that shape in what tests printed can add up to more than a count is.
			return lines.Count == 0 || Sum("total") > int.MaxValue || Sum("passed") > int.MaxValue || Sum("failed") > int.MaxValue || Sum("skipped") > int.MaxValue
				? null
				: ((int) Sum("total"), (int) Sum("passed"), (int) Sum("failed"), (int) Sum("skipped"));
		}
		
		// The last summary: a line of a test's own output may look like one of its lines.
		var summary = output.LastIndexOf("Test run summary:", StringComparison.Ordinal);
		
		if(summary < 0)
			
			return null;
		
		var counts = new Dictionary<string, int>(StringComparer.Ordinal);
		
		foreach(Match line in PlatformCount.Matches(output, summary))
			counts[line.Groups["what"].Value] = int.Parse(line.Groups["count"].Value);
		
		return counts.TryGetValue("total", out var total) && counts.TryGetValue("succeeded", out var passed)
			&& counts.TryGetValue("failed", out var failed) && counts.TryGetValue("skipped", out var skipped)
				? (total, passed, failed, skipped)
				: null;
	}
	
	/// <summary>
	///     A failed test as the answer lists it. Its place is the first frame of the stack whose
	///     file is C# source the boundary allows: the frames above it are the assertion library's
	///     or the framework's, and a file outside the workspace is not read.
	/// </summary>
	static async Task<FailedTest> FailedOfAsync(Ran test, bool nameAssembly, bool nameFramework, string rootPath, SecurityBoundary? boundary, Solution? solution,
		Dictionary<string, (SourceText Text, SyntaxNode Root)?> sources, CancellationToken cancellationToken)
	{
		var frames = new List<string>();
		var failed = new FailedTest(test.Name, Cut(test.Message, MaxMessage)) {
			Output     = Cut(test.Output, MaxOutput),
			DurationMs = test.DurationMs,
			Assembly   = nameAssembly ? test.Assembly : null,
			Framework  = nameFramework ? test.Framework : null
		};
		
		var placed    = false;
		var spellings = new Lazy<(string Link, string Real)?>(() => BuildTool.LinkAbove(rootPath));
		
		foreach(var raw in (test.Stack ?? "").Split('\n')) {
			
			if(Frame.Match(raw) is not { Success: true } frame || !int.TryParse(frame.Groups["line"].Value, out var number))
				continue;
			
			var file = frame.Groups["file"].Value;
			string shown;
			
			// The path is text a test run printed: one that is no path costs its frame, and
			// not the answer of a run that took minutes.
			try {
				
				if(!Path.IsPathRooted(file))
					continue;
				
				// The runtime names a file by its real path, which is not under a root that is
				// reached through a link: put back under the link, as a build's paths are (#516).
				if(!SecurityBoundary.IsUnderDirectory(file, rootPath) && spellings.Value is var (link, real) && SecurityBoundary.IsUnderDirectory(file, real))
					file = Path.Combine(link, Path.GetRelativePath(real, file));
				
				shown = TryMakeRelative(file, rootPath) ?? file;
			}
			catch(Exception ex) when(ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) {
				continue;
			}
			
			if(frames.Count < MaxFrames)
				frames.Add($"{raw[..frame.Index].Trim()} in {shown}:{number}");
			
			if(placed)
				continue;
			
			if(!sources.TryGetValue(file, out var known))
				sources[file] = known = await ReadAsync(file);
			
			// A line past the end: the file changed since it was built.
			if(known is not var (source, root) || number < 1 || number > source.Lines.Count)
				continue;
			
			var line   = source.Lines[number - 1];
			var text   = source.ToString(line.Span);
			var indent = text.Length - text.TrimStart().Length;
			
			placed = true;
			failed = failed with { File = shown, Line = number, Text = SearchFilesTool.Excerpt(text, indent) };
			
			if(EnclosingDeclaration.At(root, source, line.Start + indent).Declaration is { } inside)
				failed = failed with {
					In    = $"{inside.Kind} {inside.Name}".TrimEnd(),
					Lines = $"{inside.FirstLine}-{inside.EndLine}",
					At    = $"{inside.StartLine}:{inside.StartColumn}"
				};
		}
		
		return frames.Count > 0 ? failed with { Stack = [..frames] } : failed;
		
		async Task<(SourceText Text, SyntaxNode Root)?> ReadAsync(string file)
		{
			try {
				return await BuildTool.ReadSourceAsync(file, rootPath, boundary, solution, cancellationToken);
			}
			catch(Exception ex) when(ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) {
				return null;
			}
		}
	}
	
	/// <summary>Text for an answer: trimmed, with the line breaks of one kind, and cut where it is long, saying by how much.</summary>
	static string? Cut(string? text, int max)
	{
		if(string.IsNullOrWhiteSpace(text))
			
			return null;
		
		text = text.Replace("\r\n", "\n").Trim();
		
		return text.Length <= max ? text : $"{text[..max]}… ({text.Length - max} more characters)";
	}
}
