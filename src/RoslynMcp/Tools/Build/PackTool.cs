using System.ComponentModel;
using System.IO.Compression;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     <c>roslyn_pack_project</c> (#699): runs <c>dotnet pack</c> and answers the packages by path, id
///     and version. Agents packed in the shell and searched the output, or the folders, for the file.
///     <para>
///         What <c>dotnet pack</c> prints does not say what it made. A package that is up to date is
///         not named, a project with <c>IsPackable=false</c> is passed over without a word, and both
///         end with exit code 0. <c>-getItem</c> names the files and refuses a solution. So a target
///         of the tool's own runs after each project's <c>Pack</c> and writes down what that project
///         is and which files are its packages.
///     </para>
///     <para>
///         MSBuild imports the target through <c>CustomAfterMicrosoftCommonTargets</c>, given as an
///         environment variable and not as a property on the command line: a repository that sets
///         that property itself then keeps its own file, where a global property would have dropped
///         it from the build without a word. What such a project packed is read off the output.
///     </para>
/// </summary>
[McpServerToolType]
internal sealed partial class PackTool : RoslynMcpTool
{
	public PackTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	const string AfterCommon = "CustomAfterMicrosoftCommonTargets";
	const string AfterCross  = "CustomAfterMicrosoftCommonCrossTargetingTargets";
	
	const int MaxListed = 100;
	
	// The reports go beside the file itself, one per project under a name of its own, since the
	// projects of a solution are packed at the same time. The file takes the place of the one
	// MSBuild imports there by default, a machine's own, and so imports that itself. A report that
	// cannot be written is a warning and fails nobody's pack.
	const string Targets = """
		<Project>
		  <Import Project="$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.targets"
		          Condition="'$(IsCrossTargetingBuild)' != 'true' and Exists('$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.targets')" />
		  <Import Project="$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.CrossTargeting.targets"
		          Condition="'$(IsCrossTargetingBuild)' == 'true' and Exists('$(MSBuildExtensionsPath)\v$(MSBuildToolsVersion)\Custom.After.Microsoft.Common.CrossTargeting.targets')" />
		  <Target Name="_RoslynMcpReportPack" AfterTargets="Pack">
		    <ItemGroup>
		      <_RoslynMcpPacked Include="@(NuGetPackOutput->'%(FullPath)')" Condition="'%(Extension)' == '.nupkg' or '%(Extension)' == '.snupkg'" />
		      <_RoslynMcpLine Include="project|$(MSBuildProjectFullPath)" />
		      <_RoslynMcpLine Include="packable|$(IsPackable)" />
		      <_RoslynMcpLine Include="configuration|$(Configuration)" />
		      <_RoslynMcpLine Include="@(_RoslynMcpPacked->'file|%(FullPath)')" />
		    </ItemGroup>
		    <WriteLinesToFile File="$(MSBuildThisFileDirectory)$([System.Guid]::NewGuid()).txt" Lines="@(_RoslynMcpLine)" Overwrite="true" ContinueOnError="true" />
		  </Target>
		</Project>
		""";
	
	/// <summary>What one project's report says.</summary>
	sealed record Report(string Project, bool Packable, string? Configuration, string[] Files);
	
	[McpServerTool(Name = "roslyn_pack_project", Title = "Pack Project", OpenWorld = false, Destructive = false, Idempotent = false)]
	[Description(
		"Packs a project, or every packable project of a solution, into NuGet packages (dotnet pack) and returns packages[]: each with its project, id, version, " +
		"the path of the .nupkg, its symbols package where one is made, and up_to_date where the file was there already and nothing had changed. " +
		"Use this instead of dotnet pack in a shell: that names no package that was up to date, and ends without an error for a project that makes none. " +
		"not_packable[] names the projects passed over (IsPackable is false). succeeded is true only when the pack ran without an error and there is a package. " +
		"Builds first, without a restore (roslyn_restore_packages restores); a build error is listed as roslyn_build_project lists it, and what other projects of a solution packed is listed all the same. " +
		"version sets the version of every package of the call. " +
		"Without configuration, and with none set for the session, dotnet pack takes Release for projects that target .NET 8 or later, not Debug as a build does; each package says its configuration. " +
		"Never pushes a package to a feed. " +
		"Requires a .csproj to be present.")]
	public async Task<object> PackProject(
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("The version to pack, e.g. '1.2.3' or '1.2.3-dev.1'. It takes the place of the one the project sets (Version and PackageVersion), for every project packed or built by the call, so packages of one solution that depend on each other agree. Omit to pack the version the project has.")] string? version = null,
		[Description("The configuration to pack, e.g. 'Release', for this call only. Omit for the session's configuration, else what dotnet pack takes.")] string? configuration = null,
		[Description("The folder the packages go into, inside the workspace, relative to its root or absolute (e.g. 'artifacts/packages'); made when it is missing. Omit for where the projects put them, usually bin/<configuration>.")] string? outputPath = null,
		[Description("When true, nothing is built: the binaries of the last build under the configuration are packed as they are. Default: false.")] bool noBuild = false)
	{
		using var scope = BeginTool("roslyn_pack_project", version, new { version, configuration, outputPath, noBuild });
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out var csprojPath, out var wsError))
			
			return scope.Error(wsError);
		
		if(!isMSBuild)
			
			return scope.Error(new ErrorResult("No .csproj found — packing needs a project file."));
		
		version       = string.IsNullOrWhiteSpace(version) ? null : version.Trim();
		configuration = string.IsNullOrWhiteSpace(configuration) ? null : configuration;
		
		// Both are the value of a property on dotnet's command line, where a ';' would begin another.
		if(version is not null && !PackageVersion().IsMatch(version))
			
			return scope.Error(new ErrorResult($"Invalid version '{version}': a package version is one to four numbers, with an optional '-prerelease' and '+metadata' of letters, digits, '-' and '.', e.g. '1.2.3-dev.1'."));
		
		if(configuration is not null && BuildSettings.InvalidConfiguration(configuration) is { } invalid)
			
			return scope.Error(new ErrorResult($"Invalid configuration '{configuration}': {invalid}."));
		
		// Where dotnet runs: the workspace's own directory, as for a build (#626).
		var buildDirectory = WalkRootOf(rootPath);
		
		string? folder = null;
		
		if(!string.IsNullOrWhiteSpace(outputPath) && !TryResolvePackageFolder(outputPath, projectPath, rootPath, buildDirectory, out folder, out var folderError))
			
			return scope.Error(folderError);
		
		var target   = ResolvedTargetPath(projectPath, csprojPath);
		var settings = BuildSettingsOf(projectPath);
		
		if(!settings.IsNone)
			scope.Record(settings.Describe());
		
		var clock    = System.Diagnostics.Stopwatch.StartNew();
		var started  = DateTime.UtcNow;
		var reports  = new List<Report>();
		string? own  = null;
		string  output;
		int     exitCode;
		
		try {
			
			// The server's own folder, made by the system for this user alone: the file in it is
			// code the build runs.
			own = Directory.CreateTempSubdirectory("RoslynMcp.Pack.").FullName;
			
			var targets = Path.Combine(own, "Report.targets");
			
			await FileWriter.WriteWithRetryAsync(() => File.WriteAllTextAsync(targets, Targets, cancellationToken), targets);
			
			// Older than anything built: an imported file is an input of the compilation, and one made
			// a moment ago would have every project compiled and packed again.
			File.SetLastWriteTimeUtc(targets, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
			
			// One the server was started with stays, as one a project sets does.
			var environment = new Dictionary<string, string?>();
			
			foreach(var name in new[] { AfterCommon, AfterCross })
				if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
					environment[name] = targets;
			
			(output, _, exitCode) = await DotnetRunner.RunAsync(PackArgs(target, version, configuration, folder, noBuild, settings), buildDirectory, scope.Record, cancellationToken, environment: environment);
			
			foreach(var file in Directory.EnumerateFiles(own, "*.txt"))
				if(ReadReport(FileReader.ReadAllLines(file, FileReader.ConfigLimit)) is { } report)
					reports.Add(report);
		}
		catch(OperationCanceledException) {
			
			scope.Failed("cancelled");
			throw;
		}
		catch(Exception ex) when(ex is InvalidOperationException or IOException or UnauthorizedAccessException) {
			
			return scope.Failed(ex.Message, new ErrorResult($"The pack could not be run: {ex.Message}") { Hint = ex.InnerException?.Message });
		}
		finally {
			
			try {
				
				if(own is not null)
					Directory.Delete(own, recursive: true);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				// A file still held: left to the system's cleaning of its temporary folder.
			}
		}
		
		// The packages: what the projects reported, and what the output names beyond that, which is
		// from a project that has another file where the report is hooked in.
		var spellings  = new Lazy<(string Link, string Real)?>(() => BuildTool.LinkAbove(rootPath));
		var reported   = reports.SelectMany(report => report.Files.Select(file => (File: file, Report: (Report?) report))).ToArray();
		var known      = reported.Select(one => one.File).ToHashSet(SecurityBoundary.PathComparer);
		var unreported = PackagesNamed(output).Where(known.Add).ToArray();
		
		string Shown(string path) => TryMakeRelative(BuildTool.UnderRoot(path, rootPath, spellings), rootPath) ?? path;
		
		// A pack that failed half way can have reported a file it did not come to write.
		var files = reported.Concat(unreported.Select(file => (File: file, Report: (Report?) null)))
			.Where(one => File.Exists(one.File))
			.DistinctBy(one => one.File, SecurityBoundary.PathComparer)
			.ToArray()
		;
		
		// One per package: a project can leave symbols of both kinds beside it.
		var symbols  = files.Where(one => IsSymbols(one.File)).DistinctBy(one => StemOf(one.File), SecurityBoundary.PathComparer).ToDictionary(one => StemOf(one.File), one => one.File, SecurityBoundary.PathComparer);
		var packages = new List<PackedPackage>();
		
		foreach(var (file, report) in files.Where(one => !IsSymbols(one.File)).OrderBy(one => one.File, StringComparer.Ordinal)) {
			
			var (id, packed) = IdentityOf(file, scope);
			
			packages.Add(new(
				report is null ? null : Shown(report.Project), id, packed, Shown(file),
				symbols.TryGetValue(StemOf(file), out var beside) ? Shown(beside) : null,
				report?.Configuration,
				File.GetLastWriteTimeUtc(file) < started ? true : null));
		}
		
		string[] passedOver = [..reports.Where(report => !report.Packable).Select(report => Shown(report.Project)).Distinct().Order(StringComparer.Ordinal)];
		
		// What the build said, as roslyn_build_project answers it. The snapshot the workspace holds
		// says only how a file is parsed, under the configuration that was packed.
		SecurityBoundary? boundary = TryResolveFileContext(projectPath, out _, out var readable, out _) ? readable : null;
		Solution?         loaded   = null;
		
		try {
			loaded = BuildTool.WithSymbolsOf(workspace.PeekSolution(projectPath), configuration ?? settings.Configuration ?? reports.FirstOrDefault()?.Configuration ?? "Release");
		}
		catch(Exception ex) when(ex is InvalidOperationException or IOException) {
			scope.Record($"the loaded projects could not be read: {ex.Message}");
		}
		
		var findings  = await BuildTool.LocateAsync(BuildTool.ParseMSBuildDiagnostics(output, rootPath, buildDirectory), boundary, loaded, rootPath, cancellationToken);
		var errors    = findings.Count(finding => finding.Severity == "error");
		var succeeded = exitCode == 0 && packages.Count > 0;
		
		var hint = settings.SolutionConfigurationHint(output, configuration) is { } noSuch && exitCode != 0
			? noSuch
			: output.Contains("NETSDK1004", StringComparison.Ordinal)
			? "The projects are not restored, and the pack runs without a restore. Call roslyn_restore_packages, then roslyn_pack_project again."
			: noBuild && output.Contains("NU5026", StringComparison.Ordinal)
			? "Nothing is built under this configuration, and noBuild packs what is there. Call again without noBuild, or name the configuration that was built."
			: succeeded || exitCode != 0
			? null
			: passedOver.Length > 0
			? "No package was made: IsPackable is false for the projects in not_packable. roslyn_get_project_info with properties: ['IsPackable'] shows where it is set."
			: "The pack ended without an error and named no package. output has the end of what it printed. "
				+ $"Where a project or the environment sets {AfterCommon}, a package that was up to date is not named, so one may be there already: look in the output folder."
		;
		
		scope.Record($"{packages.Count} package(s), {passedOver.Length} not packable, {unreported.Length} read off the output, exit {exitCode}");
		
		return scope.Outcome(succeeded ? "packed" : exitCode == 0 ? "no package" : "failed", new PackResult(succeeded, errors, findings.Count(finding => finding.Severity == "warning"), [..packages.Take(MaxListed)]) {
			PackageCount = packages.Count > MaxListed ? packages.Count : null,
			NotPackable  = passedOver.Length > 0 ? passedOver : null,
			Files        = findings.Length > 0 ? DiagnosticPlace.Group(findings) : null,
			General      = DiagnosticPlace.General(findings),
			DurationMs   = clock.ElapsedMilliseconds,
			ExitCode     = exitCode,
			Output       = !succeeded && errors == 0 && (exitCode != 0 || passedOver.Length == 0)
				? BuildTool.TailLines(string.Join('\n', output.Split('\n').Where(line => BuildTool.OutputOn(line) is null)), 30)
				: null,
			Hint         = hint,
			Caution      = unreported.Length > 0
				? "Some projects set " + AfterCommon + " themselves, so their packages were read off the output: one that was up to date, and a project that makes none, is not named there."
				: null
		});
	}
	
	static string[] PackArgs(string target, string? version, string? configuration, string? folder, bool noBuild, BuildSettings settings)
	{
		// -nodeReuse:false: a worker process kept from an earlier build has that build's environment
		// variables for its properties, and the projects it is given would not see the report's file.
		var args = new List<string> { "pack", target, "--no-restore", "--nologo", "-v:minimal", "-tl:off", "-nodeReuse:false" };
		
		if(noBuild)
			args.Add("--no-build");
		
		if(folder is not null) {
			
			args.Add("-o");
			args.Add(folder);
		}
		
		args.AddRange(settings.Arguments(configuration ?? settings.Configuration, target));
		
		// Both: a project that sets PackageVersion itself takes nothing from Version. After the
		// session's properties, so that the call's version is the one that counts.
		if(version is not null) {
			
			args.Add($"-p:Version={version}");
			args.Add($"-p:PackageVersion={version}");
		}
		
		return [..args];
	}
	
	/// <summary>
	///     The folder <c>outputPath</c> names, by the rules of <c>artifactsPath</c> but for one: only
	///     packages are written there, which no project compiles, so it may lie in a project's directory.
	/// </summary>
	bool TryResolvePackageFolder(string outputPath, string projectPath, string rootPath, string buildDirectory,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? folder, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ToolResult? error)
	{
		if(!TryResolveOutputFolder("outputPath", "artifacts/packages", outputPath, projectPath, rootPath, buildDirectory, out folder, out _, out error))
			
			return false;
		
		if(MisplacedArtifacts(folder, buildDirectory, [], _ => null) is { } misplaced) {
			
			folder = null;
			error  = new ErrorResult($"outputPath '{outputPath}' {misplaced}");
			
			return false;
		}
		
		return true;
	}
	
	static Report? ReadReport(string[] lines)
	{
		string? Value(string name) => lines.FirstOrDefault(line => line.StartsWith(name + "|", StringComparison.Ordinal))?[(name.Length + 1)..];
		
		return Value("project") is not { Length: > 0 } project
			? null
			: new(project, !"false".Equals(Value("packable"), StringComparison.OrdinalIgnoreCase), Value("configuration"),
				[..lines.Where(line => line.StartsWith("file|", StringComparison.Ordinal)).Select(line => Path.GetFullPath(line[5..]))]);
	}
	
	// The packages the output names: "Successfully created package '<path>'.", by the quoted path at
	// the line's end and not by the words, which are translated.
	static IEnumerable<string> PackagesNamed(string output) => PackageLine().Matches(output)
		.Select(match => match.Groups["path"].Value)
		.Where(Path.IsPathFullyQualified)
		.Select(Path.GetFullPath)
	;
	
	static bool IsSymbols(string file)
		=> file.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase)
	;
	
	// The path without what tells a package from its symbols: the two lie side by side under one name.
	static string StemOf(string file)
	{
		var stem = file[..file.LastIndexOf('.')];
		
		return stem.EndsWith(".symbols", StringComparison.OrdinalIgnoreCase) && IsSymbols(file) ? stem[..^8] : stem;
	}
	
	/// <summary>
	///     The id and version in the package itself, from the nuspec at its root. Not taken from the
	///     project: one packed from a nuspec of its own has neither from its properties.
	/// </summary>
	static (string? Id, string? Version) IdentityOf(string file, ToolScope scope)
	{
		try {
			
			using var stream  = FileReader.OpenUnbounded(file);
			using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
			
			if(archive.Entries.FirstOrDefault(entry => entry.FullName == entry.Name && entry.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)) is not { } nuspec)
				
				return (null, null);
			
			using var content = nuspec.Open();
			using var reader  = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = FileReader.ConfigLimit });
			
			var metadata = XDocument.Load(reader).Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "metadata");
			
			string? Value(string name) => metadata?.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value.Trim();
			
			return (Value("id"), Value("version"));
		}
		catch(Exception ex) when(ex is IOException or InvalidDataException or XmlException or UnauthorizedAccessException) {
			
			scope.Record($"{Path.GetFileName(file)} could not be read for its id and version: {ex.Message}");
			
			return (null, null);
		}
	}
	
	[GeneratedRegex(@"^[0-9]{1,9}(\.[0-9]{1,9}){0,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
	private static partial Regex PackageVersion();
	
	[GeneratedRegex(@"['""«„“](?<path>[^'""\r\n]+\.s?nupkg)['""»“”]\W*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex PackageLine();
}

/// <summary>
///     What a pack came to (#699). <see cref="Succeeded"/> needs a package, not only an exit code of 0,
///     which <c>dotnet pack</c> gives for a project that makes none as well.
/// </summary>
internal sealed record PackResult(
	[property: JsonPropertyName("succeeded")]     bool            Succeeded,
	[property: JsonPropertyName("error_count")]   int             ErrorCount,
	[property: JsonPropertyName("warning_count")] int             WarningCount,
	[property: JsonPropertyName("packages")]      PackedPackage[] Packages
) : ToolResult
{
	/// <summary>How many packages there are, where <see cref="Packages"/> does not list them all.</summary>
	[JsonPropertyName("package_count")]
	public int? PackageCount { get; init; }
	
	[JsonPropertyName("not_packable")]
	public string[]? NotPackable { get; init; }
	
	[JsonPropertyName("files")]
	public DiagnosticFileGroup[]? Files { get; init; }
	
	[JsonPropertyName("general")]
	public DiagnosticFinding[]? General { get; init; }
	
	[JsonPropertyName("duration_ms")]
	public long DurationMs { get; init; }
	
	[JsonPropertyName("exit_code")]
	public int ExitCode { get; init; }
	
	/// <summary>The end of what the run printed, where neither a finding nor a project says why there is no package.</summary>
	[JsonPropertyName("output")]
	public string? Output { get; init; }
}

/// <summary>One package: <see cref="Id"/> and <see cref="Version"/> as they stand in it, <see cref="Project"/> absent where only the output named it.</summary>
internal sealed record PackedPackage(
	[property: JsonPropertyName("project")]       string? Project,
	[property: JsonPropertyName("id")]            string? Id,
	[property: JsonPropertyName("version")]       string? Version,
	[property: JsonPropertyName("path")]          string  Path,
	[property: JsonPropertyName("symbols")]       string? Symbols,
	[property: JsonPropertyName("configuration")] string? Configuration,
	[property: JsonPropertyName("up_to_date")]    bool?   UpToDate);
