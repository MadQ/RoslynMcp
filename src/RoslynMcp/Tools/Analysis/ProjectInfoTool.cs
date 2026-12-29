using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class ProjectInfoTool : RoslynMcpTool
{
	public ProjectInfoTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	// Matches a TFM segment in a path like ...\net8.0\... or .../net11.0/...
	private static readonly Regex TfmPattern = new(@"[/\\](net\d+\.\d+(?:-\w+)?)[/\\]", RegexOptions.Compiled)
	;
	
	// Matches NuGet package paths: ...\.nuget\packages\<name>\<version>\...
	private static readonly Regex NuGetPattern = new(@"[/\\]packages[/\\]([^/\\]+)[/\\]([^/\\]+)[/\\]", RegexOptions.Compiled | RegexOptions.IgnoreCase)
	;
	
	const int MaxDeclaredItems  = 200;
	const int MaxEvaluatedItems = 100;
	const int MaxItemKinds      = 10;
	
	// The Include part of an 'ItemType:Include' entry, with * and ? as wildcards over the whole
	// include and either slash as the other.
	static Regex ItemGlob(string pattern) => new(
		"^" + Regex.Escape(pattern.Trim().Replace('\\', '/')).Replace("\\*", ".*").Replace("\\?", ".") + "$",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
	
	/// <summary>
	///     Where the items a call asks about are declared (#527): each element of an asked kind
	///     in the files a person edits, for one project or every project of a solution. Text
	///     only. What an evaluation would add (a glob's items, the SDK's) is in no file, and a
	///     process per project is not started for it; the question agents had was where a package
	///     is pinned, which the files answer.
	/// </summary>
	(ToolResult? Error, string Detail, DeclaredItemsResult? Declared) DeclaredItems(string projectPath, string rootPath, bool isMSBuild, string? csprojPath, string[] items, bool evaluating, CancellationToken cancellationToken)
	{
		if(evaluating)
			
			return (new ErrorResult("items is answered alone: properties, evaluatedItems, configuration and targetFramework belong to a call without it.", "items answers where items are declared, from the text of the project files; evaluatedItems answers the items MSBuild evaluates for one project."), "", null);
		
		if(!isMSBuild)
			
			return (new ErrorResult("There is no project file to read items from: the workspace was built from the source files of a directory (AdhocWorkspace)."), "", null);
		
		var asked = new List<(System.Text.RegularExpressions.Regex Type, System.Text.RegularExpressions.Regex? Include)>();
		
		foreach(var item in items) {
			
			var colon = item.IndexOf(':');
			var type  = (colon < 0 ? item : item[..colon]).Trim();
			
			if(type.Length == 0 || item.Length > 400)
				
				return (new ErrorResult($"'{(item.Length > 60 ? item[..60] + "…" : item)}' names no kind of item. Write 'ItemType' or 'ItemType:Include', e.g. 'PackageReference:Newtonsoft.*'."), "", null);
			
			asked.Add((ItemGlob(type), colon < 0 || item[(colon + 1)..].Trim() is not { Length: > 0 } include ? null : ItemGlob(include)));
		}
		
		if(!TryResolveFileContext(projectPath, out _, out var boundary, out var contextError))
			
			return (contextError, "", null);
		
		string[] projectFiles;
		
		if(ResolvedSolutionPath(projectPath) is not null) {
			
			if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
				
				return (solutionError, "", null);
			
			projectFiles = [..solution.Projects.Select(project => project.FilePath).OfType<string>().Distinct(SecurityBoundary.PathComparer)];
		}
		else
			projectFiles = [ResolvedTargetPath(projectPath, csprojPath)];
		
		var seen   = new HashSet<string>(SecurityBoundary.PathComparer);
		var found  = new List<ProjectElementInfo>();
		var unread = new List<string>();
		var total  = 0;
		var parsed = 0;
		
		var incomplete = false;
		
		foreach(var projectFile in projectFiles) {
			
			cancellationToken.ThrowIfCancellationRequested();
			
			// The project file and the Directory files above it by name as well: AuthoredFiles
			// passes over a file it cannot read, which would then be missing without a word.
			if(!boundary.IsPathAllowed(projectFile))
				unread.Add($"{Path.GetRelativePath(rootPath, projectFile)} (outside what the workspace may read)");
			
			IEnumerable<string> candidates = [
				..boundary.IsPathAllowed(projectFile) ? [projectFile] : Array.Empty<string>(),
				..ProjectEvaluation.AuthoredFiles(projectFile, boundary, _ => true, out _, out var whole).Select(file => file.Path),
				..ProjectEvaluation.DirectoryFilesAbove([projectFile]).Where(boundary.IsPathAllowed)
			];
			
			incomplete |= !whole;
			
			foreach(var path in candidates) {
				
				if(!seen.Add(path))
					continue;
				
				var shown = Path.GetRelativePath(rootPath, path);
				
				ProjectXml? xml;
				string      text;
				
				try {
					
					text = FileReader.ReadAllText(path, FileReader.DocumentLimit);
					xml  = ProjectXml.TryParse(text, out _);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
					
					(xml, text) = (null, "");
				}
				
				if(xml is null) {
					
					unread.Add(shown);
					continue;
				}
				
				parsed++;
				
				foreach(var element in xml.Descendants()) {
					
					if(element.Parent is not { Name: "ItemGroup" } || ProjectXml.Ancestors(element).Any(ancestor => ancestor.Name == "Target"))
						continue;
					
					var names = ProjectXml.Includes(element["Include"]).Concat(ProjectXml.Includes(element["Update"])).Concat(ProjectXml.Includes(element["Remove"]));
					
					if(!asked.Any(one => one.Type.IsMatch(element.Name) && (one.Include is null || names.Any(name => one.Include.IsMatch(name.Replace('\\', '/'))))))
						continue;
					
					if(++total > MaxDeclaredItems)
						continue;
					
					var written = text[element.Start..element.OpenEnd].Trim();
					
					found.Add(new(shown, element.Line, ProjectXml.ConditionOf(element), written.Length > 300 ? written[..300] + "…" : written) { ItemType = element.Name });
				}
			}
		}
		
		string? caution = total > found.Count ? $"The first {found.Count} of {total} are listed: narrow items." : null;
		
		if(unread.Count > 0)
			caution = JoinCautions(caution, $"Not searched, since it could not be read: {string.Join(", ", unread.Take(10))}.");
		
		else if(incomplete)
			caution = JoinCautions(caution, "A file the project files import could not be read and was not searched.");
		
		return (null, $"{total} item element(s) in {parsed} file(s)", new DeclaredItemsResult([..found], total, parsed) {
			Caution = caution,
			Hint    = total == 0 ? "No file declares such an item. One that comes from a glob or from the SDK (every .cs file is a Compile item) is in no file." : null
		});
	}
	
	[
		McpServerTool(Name = "roslyn_get_project_info", ReadOnly = true, Title = "Get Project Info", OpenWorld = false, Idempotent = true)
	,	Description(
			"Use this to inspect project metadata — target framework, language version, nullable context, " +
			"output kind, NuGet package references, and additional files — and to ask what an MSBuild property evaluates to. " +
			"Prefer this over reading the .csproj directly: a project file does not say what Directory.Build.props, a condition or the SDK make of it. " +
			"When an MSBuildWorkspace is active, target_frameworks (every framework the project is loaded for), root_namespace, " +
			"allow_unsafe_blocks and warnings_as_errors are what the loaded project has; for a project MSBuild failed to load cleanly (see load_warnings) the options may be defaults, so the last two are absent and nullable, language_version and output_kind answer 'Unknown'. " +
			"For one project (not a solution), version is the evaluated Version, and properties: ['RuntimeIdentifiers', 'OutputPath', ...] " +
			"returns the evaluated value of each property named, as a build would see it: MSBuild evaluates the project (dotnet msbuild, no target runs, about a second). " +
			"configuration and targetFramework say what to evaluate for, since a value can depend on both; without them the evaluation is made as the workspace is loaded (loaded_under names a configuration or properties the session set; else the project's defaults). " +
			"evaluatedItems: ['PackageReference', 'Compile:*.g.cs'] returns, by the same evaluation, the items of each kind as a build starts with them, a glob's and the SDK's included: " +
			"evaluated_items: [{ item_type, total, items: [{ include, metadata, defined_in }] }], with the metadata that is the item's own (Version, PrivateAssets, Link; not the path parts MSBuild derives for every item), " +
			"the file that declared it (by name alone for a file of the SDK or a package), and the first 100 of a kind (total counts all; narrow with 'ItemType:Include', * and ? as wildcards). " +
			"No target runs, so an item a target adds is not there. Under central package management a PackageReference has no Version until restore: central_version and central_version_in give its PackageVersion pin. " +
			"A property that is not set has an empty value. A value that is an environment variable of the server process and that no project file sets is not given: the property says withheld. So does a property or an item whose value holds such a variable that the project files read as $(NAME). Each property comes with set_in: the elements that set it in the project file, in the " +
			"Directory.Build.props / Directory.Build.targets / Directory.Packages.props above it and in the files those import, with file, line, " +
			"condition and text, so the place to read or edit is known; is_value marks the element whose text is the evaluated value, and is absent " +
			"where the text needs evaluating. The SDK's own files are not searched. When the project cannot be evaluated (no project file, a legacy " +
			"project dotnet cannot evaluate, a failure), evaluation_unavailable says why and version is read from the .csproj XML as written. " +
			"By default (directOnly=true) package references are read directly from the .csproj XML, returning only " +
			"packages your project explicitly declares. Set directOnly=false to infer packages from resolved metadata " +
			"references — useful when no .csproj is available, but may include transitive dependencies. " +
			"Note: the target framework is inferred from the output path or metadata reference paths and may be null " +
			"if the project has not been built. " +
			"load_warnings (null when healthy) reports load-health issues: MSBuild workspace load failures and " +
			"projects whose metadata references were silently dropped by the design-time build — symbol results " +
			"over those projects may be incomplete; roslyn_reload (a fresh load) usually clears it, and a project that was " +
			"never restored needs roslyn_restore_packages. " +
			"For a solution (projectPath omitted with a solution as default workspace, or a .sln/.slnx given) the answer is " +
			"{ solution, projects: [...] } with every project in that same shape and version as the .csproj XML has it; " +
			"properties, evaluatedItems, configuration and targetFramework need one project, named by projectPath. " +
			"items: ['PackageReference:Newtonsoft.*', 'InternalsVisibleTo'] answers instead where items are declared: every element of that kind (and, behind ':', with that Include, Update or Remove; * and ? are wildcards) " +
			"in the project files and the props and targets files above them, for one project or every project of a solution, as { items: [{ file, line, item_type, condition, text }], total, files_searched }. " +
			"Read off the text, without MSBuild: an item that comes from a glob or the SDK is in no file and is not listed (evaluatedItems lists those, for one project). roslyn_edit_project changes such an item by its name. " +
			"For build errors or NuGet restore issues, use roslyn_build_project instead.")
	]
	public async Task<object> GetProjectInfo(
		CancellationToken cancellationToken,
		[Description("When true (default), reads package references directly from the .csproj — fast and accurate for explicit references only. When false, infers packages from resolved metadata reference paths, which may include transitive dependencies.")] bool directOnly = true,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("MSBuild property names to evaluate, e.g. ['Version', 'RuntimeIdentifiers', 'OutputPath']. Needs one project: name it with projectPath when the default workspace is a solution. Default: none.")] string[]? properties = null,
		[Description("The configuration to evaluate properties for, e.g. 'Release'. Default: the project's own default.")] string? configuration = null,
		[Description("The target framework to evaluate properties for, e.g. 'net10.0': a multi-targeted project sets some properties per framework. Default: none, the evaluation every framework shares.")] string? targetFramework = null,
		[Description("Item kinds to find the declarations of, each 'ItemType' or 'ItemType:Include', e.g. ['PackageReference:Newtonsoft.*', 'ProjectReference']; * and ? are wildcards in both parts. The answer is then where those items are declared, and nothing else. Default: none.")] string[]? items = null,
		[Description("Item kinds to evaluate, each 'ItemType' or 'ItemType:Include', e.g. ['PackageReference', 'ProjectReference', 'Compile:Generated/*']: the item type is a name, and * and ? are wildcards in the Include part. Evaluated by MSBuild for configuration and targetFramework, as properties are. Needs one project: name it with projectPath when the default workspace is a solution. Default: none.")] string[]? evaluatedItems = null)
	{
		using var scope = BeginTool("roslyn_get_project_info", null, new { directOnly, projectPath, properties, configuration, targetFramework, items, evaluatedItems });
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out var csprojPath, out var wsError))
			
			return scope.Error(wsError);
		
		if(items is { Length: > 0 }) {
			
			var (itemsError, itemsDetail, declared) = DeclaredItems(projectPath, rootPath, isMSBuild, csprojPath, items, properties is { Length: > 0 } || evaluatedItems is { Length: > 0 } || configuration is not null || targetFramework is not null, cancellationToken);
			
			return itemsError is not null ? scope.Error(itemsError) : scope.Outcome(itemsDetail, declared!);
		}
		
		string[] asked = [..(properties ?? []).Select(name => name.Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
		
		configuration   = configuration?.Trim() is { Length: > 0 } givenConfiguration ? givenConfiguration : null;
		targetFramework = targetFramework?.Trim() is { Length: > 0 } givenFramework ? givenFramework : null;
		
		if(ProjectEvaluation.Invalid(asked, configuration, targetFramework) is { } invalid)
			
			return scope.Error(new ErrorResult(invalid));
		
		// The kinds of item to evaluate, each with the includes asked for or none for all of them:
		// two entries of one kind are one kind, since MSBuild is asked for it once.
		var itemKinds = new List<(string Type, List<Regex>? Includes)>();
		
		foreach(var entry in evaluatedItems ?? []) {
			
			if(string.IsNullOrWhiteSpace(entry))
				continue;
			
			var colon = entry.IndexOf(':');
			var type  = (colon < 0 ? entry : entry[..colon]).Trim();
			
			if(entry.Length > 400 || ProjectEvaluation.InvalidItemType(type) is not null)
				
				return scope.Error(new ErrorResult(ProjectEvaluation.InvalidItemType(type) ?? "An entry of evaluatedItems is longer than 400 characters."));
			
			var include = colon >= 0 && entry[(colon + 1)..].Trim() is { Length: > 0 } given ? ItemGlob(given) : null;
			var known   = itemKinds.FindIndex(kind => kind.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
			
			if(known < 0)
				itemKinds.Add((type, include is null ? null : [include]));
			
			else if(include is null || itemKinds[known].Includes is null)
				itemKinds[known] = (itemKinds[known].Type, null);
			
			else
				itemKinds[known].Includes!.Add(include);
		}
		
		if(itemKinds.Count > MaxItemKinds)
			
			return scope.Error(new ErrorResult($"At most {MaxItemKinds} kinds of item can be evaluated in one call."));
		
		var evaluating = asked.Length > 0 || itemKinds.Count > 0 || configuration is not null || targetFramework is not null;
		
		// How the load went, asked once the solution or project is at hand: getting those runs a
		// pending reload, and warnings read before it would be the load before's, beside the
		// projects of the new one. The projects MSBuild failed on can have their compilation
		// options at defaults (#300).
		string[]?    LoadWarnings() => workspace.GetLoadWarnings(projectPath) is { Length: > 0 } warnings ? warnings : null;
		ProjectKey[] LoadFailed()   => TryGetHealth(projectPath)?.ProjectsWithLoadFailures ?? [];
		
		// A solution, given or the default one, is every project of it (#296): a multi-targeted
		// project once, since its frameworks share the project file the facts are read from.
		if(isMSBuild && ResolvedSolutionPath(projectPath) is { } solutionPath) {
			
			if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
				
				return scope.Error(solutionError);
			
			var projectFiles = solution.Projects
				.Where(candidate => candidate.FilePath is not null)
				.DistinctBy(candidate => candidate.FilePath, SecurityBoundary.PathComparer)
				.ToArray()
			;
			
			// An evaluation is one MSBuild run per project, and what is asked about is one
			// project's property: which one has to be said.
			if(evaluating)
				
				return scope.Error(new ErrorResult(
					"properties, evaluatedItems, configuration and targetFramework are evaluated for one project, and the path given stands for a solution.",
					$"Pass projectPath with one of: {string.Join(", ", projectFiles.Take(20).Select(candidate => Path.GetRelativePath(rootPath, candidate.FilePath!)))}"));
			
			var failedInSolution = LoadFailed();
			
			ProjectInfoResult[] projects = [..projectFiles.Select(candidate => Describe(candidate, rootPath, isMSBuild, directOnly, null, null, failedInSolution))];
			
			// Said once, and for a project without a version too: that is the very case of a
			// version set in Directory.Build.props, which reads as "none" without a word.
			return scope.Outcome($"{projects.Length} project(s)", new SolutionInfoResult(Path.GetRelativePath(rootPath, solutionPath), projects, LoadWarnings()) {
				LoadedUnder = BuildSettingsInfo.From(BuildSettingsOf(projectPath)),
				Caution = "Each project's version is what its project file writes, and absent where the file writes none: Directory.Build.props, conditions and the SDK are not taken into account for a solution. Name one project with projectPath for its evaluated version."
			});
		}
		
		if(!TryGetProject(projectPath, out var project, out var error))
			
			return scope.Error(error);
		
		// What the workspace is loaded under is what an evaluation is made under too, where the
		// call names no configuration of its own (#603): the answer is then about the project the
		// other tools see.
		var settings  = BuildSettingsOf(projectPath);
		var described = Describe(project, rootPath, isMSBuild, directOnly, AdhocCaution(projectPath), LoadWarnings(), LoadFailed()) with { LoadedUnder = BuildSettingsInfo.From(settings) };
		
		if(!isMSBuild || project.FilePath is not { } projectFile)
			
			return scope.Outcome(project.Name, evaluating
				? described with { EvaluationUnavailable = "There is no project file to evaluate: the workspace was built from the source files of a directory (AdhocWorkspace)." }
				: described);
		
		if(!TryResolveFileContext(projectPath, out _, out var boundary, out var contextError))
			
			return scope.Error(contextError);
		
		// What the evaluated version stands on: kept while the workspace has not changed, so that
		// a call that asks for nothing else does not start MSBuild, and wait for its turn behind
		// a build, each time. Read before the evaluation: a change during it must not be missed.
		WorkspaceChangeCounter? changes = null;
		var                     at      = 0L;
		
		try {
			changes = workspace.GetChangeCounter(projectPath, reloadFirst: true);
			at      = changes.Value;
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			scope.Record($"no change counter, version not kept: {ex.GetType().Name}");
		}
		
		if(!evaluating && changes is not null && ProjectEvaluation.KeptVersion(projectFile, changes) is { } kept)
			
			return scope.Outcome($"{project.Name}; version as last evaluated", described with { Version = kept.Length > 0 ? kept : null });
		
		ProjectEvaluation.Evaluated evaluated;
		
		// Under central package management a reference has no version until NuGet applies its pin
		// at restore: the switch and the pins are asked for with the references, to say the pin.
		const string CentralSwitch = "ManagePackageVersionsCentrally";
		
		var packagesAsked = itemKinds.Any(kind => kind.Type.Equals("PackageReference", StringComparison.OrdinalIgnoreCase));
		
		try {
			// Version with whatever was asked for: the one fixed field the loaded project does not have.
			evaluated = await ProjectEvaluation.EvaluateAsync(
				projectFile,
				[..asked.Append("Version").Concat(packagesAsked ? [CentralSwitch] : []).Distinct(StringComparer.OrdinalIgnoreCase)],
				[..itemKinds.Select(kind => kind.Type).Concat(packagesAsked ? ["PackageVersion"] : []).Distinct(StringComparer.OrdinalIgnoreCase)],
				configuration, targetFramework, settings, scope.Record, cancellationToken);
		}
		catch(OperationCanceledException) {
			// Logged as a cancellation rather than an unhandled exception; the SDK answers the client.
			scope.Failed("cancelled");
			throw;
		}
		
		if(evaluated.Values is not { } values)
			
			return scope.Outcome($"{project.Name}; not evaluated", described with {
				// MSBuild's own words for why, which quote what it could not use (#681).
				EvaluationUnavailable = evaluated.Failure is { } failure ? ProjectEvaluation.ReadInText([projectFile], boundary, CallersOwn).Redact(failure) : null,
				Caution               = described.Version is not null
					? "version is read from the .csproj XML as written: conditions, Directory.Build.props and the SDK are not taken into account."
					: "version is absent because the project could not be evaluated and its project file writes none; it may be set in Directory.Build.props."
			});
		
		var evaluatedVersion = values.GetValueOrDefault("Version", "");
		
		// The files are read for every answer that evaluated, also one that asks for the version
		// alone: whether a file sets a value, and which variables of the server the files read,
		// decide whether the version is given as much as a property asked for by name.
		// Whether the files read are all the evaluation read of what a person edits: not where an
		// import could not be followed by its text or a file could not be read, nor where a
		// property of the session decides which files are imported.
		var files      = ProjectEvaluation.AuthoredFiles(projectFile, boundary, _ => true, out _, out var whole, out var unfollowed);
		var filesVouch = whole && !unfollowed && !settings.ChangesImports;
		
		// The variables of the server the files read (#538): a value that holds one is not given,
		// whatever the property or item is called.
		var read = ProjectEvaluation.ReferencedEnvironment(files, CallersOwn, everyVariable: false);
		
		// What is withheld from a property asked for (below) is withheld from the version too.
		var versionWhy      = WhyWithheld("Version", evaluatedVersion, ProjectEvaluation.Sources(files, "Version", evaluatedVersion, rootPath));
		var versionWithheld = versionWhy is not null;
		
		if(versionWithheld)
			evaluatedVersion = "";
		
		// Only the evaluation every later call without arguments would make.
		else if(changes is not null && configuration is null && targetFramework is null)
			ProjectEvaluation.KeepVersion(projectFile, changes, at, evaluatedVersion);
		
		// MSBuild hands out every environment variable of the process as a property, and the
		// server's environment is not the project's to read: a token, a key. A value that is the
		// variable's, with no element in the files that could have set it, is not given. Not the
		// configuration or the target framework this call itself passed, nor what the session set
		// (#603): that value is the caller's. Where a property of the session decides which files
		// are imported, the files read here are not the ones evaluated, and an element in one
		// MSBuild left out vouches for nothing. A value that holds a variable the files read
		// (<Foo>$(TOKEN)</Foo>) is the variable's under another name, and is not given either;
		// where the files read a variable and also compute values (a property function, an
		// item transform), what an element that needs evaluating comes to cannot be told from it. That second rule goes by the files read alone: with every variable
		// counted as read, each absolute path would hold the user's name.
		string? WhyWithheld(string name, string value, PropertySourceInfo[] sources)
		{
			if(CallersOwn(name))
				
				return null;
			
			if(ProjectEvaluation.IsEnvironmentValue(name, value) && (settings.ChangesImports || !sources.Any(source => source.IsValue != false)))
				
				return "The value is an environment variable of the server process, which no project file sets: it is not given.";
			
			return read.Holds(value) || read.Opaque && value.Length > 0 && sources.Any(source => source.Text.Contains("$(", StringComparison.Ordinal))
				? "The value holds an environment variable of the server process that the project files read: it is not given."
				: null;
		}
		
		bool CallersOwn(string name) =>
			(configuration ?? settings.Configuration) is not null && name.Equals("Configuration", StringComparison.OrdinalIgnoreCase)
			|| settings.Properties.Any(set => set.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
			|| targetFramework is not null && name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase);
		
		EvaluatedItemsInfo[]? itemsEvaluated = null;
		string?               itemsCaution   = null;
		
		if(itemKinds.Count > 0) {
			
			// An item has no name to compare with the environment as a property has: what is
			// withheld is a value that holds a variable the files read (#538). Where the files
			// read are not all that was evaluated, they vouch for nothing and every variable
			// counts as read.
			var held    = filesVouch ? read : ProjectEvaluation.ReferencedEnvironment(files, CallersOwn, everyVariable: true);
			var central  = values.GetValueOrDefault(CentralSwitch, "").Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
			var pins     = central ? evaluated.Items.GetValueOrDefault("PackageVersion") ?? [] : [];
			
			// A file of the workspace by its path there, any other (the SDK's, a package's) by
			// name. Asked once per file: the items of a kind mostly share theirs, and the
			// boundary resolves links for each answer.
			var places = new Dictionary<string, (bool Inside, string Shown)>(SecurityBoundary.PathComparer);
			
			(bool Inside, string? Shown) Place(string? path)
			{
				if(path is null)
					
					return (true, null);
				
				if(!places.TryGetValue(path, out var place))
					places[path] = place = boundary.IsPathAllowed(path)
						? (true, Path.GetRelativePath(rootPath, path))
						: (false, $"{Path.GetFileName(path)} (outside the workspace)");
				
				return place;
			}
			
			// With a variable read through a property function, no value an item of the
			// workspace's own files has can be told from the variable's.
			bool Hidden(ProjectEvaluation.Item item, string value) =>
				value.Length > 0 && (held.Holds(value) || held.Opaque && Place(item.DefinedIn).Inside);
			
			EvaluatedItemInfo Shown(ProjectEvaluation.Item item, bool isPackage)
			{
				var withheld = false;
				
				string Given(ProjectEvaluation.Item of, string value)
				{
					if(!Hidden(of, value))
						
						return value;
					
					withheld = true;
					
					return "";
				}
				
				var include  = Given(item, item.Include);
				var metadata = item.Metadata.Count > 0 ? item.Metadata.ToDictionary(pair => pair.Key, pair => Given(item, pair.Value)) : null;
				
				var pin = isPackage && !item.Metadata.ContainsKey("Version") && !item.Metadata.ContainsKey("VersionOverride")
					? pins.FirstOrDefault(one => one.Include.Equals(item.Include, StringComparison.OrdinalIgnoreCase))
					: null;
				
				var pinned = pin?.Metadata.GetValueOrDefault("Version") is { Length: > 0 } version ? Given(pin, version) : null;
				
				return new(include, metadata, Place(item.DefinedIn).Shown) {
					CentralVersion   = pinned,
					CentralVersionIn = pinned is null ? null : Place(pin!.DefinedIn).Shown,
					Withheld         = withheld ? "A value of this item holds, or cannot be told from, an environment variable of the server process that the project files read (or may read, where not all of them could be read): it is not given." : null
				};
			}
			
			if(described.TargetFrameworks is { Length: > 1 } && targetFramework is null)
				itemsCaution = "The project targets several frameworks and none was given: an item under a condition on the target framework is not there. Pass targetFramework for the items of one framework.";
			
			itemsEvaluated = [..itemKinds.Select(kind => {
				
				var isPackage = kind.Type.Equals("PackageReference", StringComparison.OrdinalIgnoreCase);
				var leftOut   = 0;
				
				// A pattern is never matched against an include that is withheld: whether it
				// matched would say what the include holds, a character a call.
				ProjectEvaluation.Item[] matched = [..(evaluated.Items.GetValueOrDefault(kind.Type) ?? []).Where(item => {
					
					if(kind.Includes is null)
						
						return true;
					
					if(Hidden(item, item.Include)) {
						
						leftOut++;
						
						return false;
					}
					
					return kind.Includes.Any(include => include.IsMatch(item.Include.Replace('\\', '/')));
				})];
				
				if(leftOut > 0)
					itemsCaution = JoinCautions(itemsCaution, $"{kind.Type}: {leftOut} item(s) whose include is withheld are left out and not counted, since a pattern is not matched against such an include; '{kind.Type}' without a pattern lists them.");
				
				if(matched.Length > MaxEvaluatedItems)
					itemsCaution = JoinCautions(itemsCaution, $"{kind.Type}: the first {MaxEvaluatedItems} of {matched.Length} are listed; narrow it with '{kind.Type}:<pattern>'.");
				
				return new EvaluatedItemsInfo(kind.Type, matched.Length, [..matched.Take(MaxEvaluatedItems).Select(item => Shown(item, isPackage))]);
			})];
		}
		
		return scope.Outcome($"{project.Name}; {asked.Length} propert{(asked.Length == 1 ? "y" : "ies")} evaluated{(itemsEvaluated is null ? "" : $", {itemsEvaluated.Sum(kind => kind.Total)} item(s) of {itemsEvaluated.Length} kind(s)")}", described with {
			EvaluatedItems = itemsEvaluated,
			Version      = evaluatedVersion.Length > 0 ? evaluatedVersion : null,
			Properties   = asked.Length > 0
				? [..asked.Select(name => {
					
					var value   = values.GetValueOrDefault(name, "");
					var sources = ProjectEvaluation.Sources(files, name, value, rootPath);
					
					return WhyWithheld(name, value, sources) is { } why
						? new EvaluatedPropertyInfo(name, "", sources.Length > 0 ? sources : null) { Withheld = why }
						: new EvaluatedPropertyInfo(name, value, sources.Length > 0 ? sources : null);
				})]
				: null,
			EvaluatedFor = configuration is not null || targetFramework is not null ? new(configuration, targetFramework) : null,
			Caution      = JoinCautions(versionWithheld
				? described.Caution is null ? $"version is absent: {versionWhy}" : $"{described.Caution} version is absent: {versionWhy}"
				: described.Caution, itemsCaution)
		});
	}
	
	/// <summary>
	///     The facts of one project. <paramref name="adhocCaution"/> and <paramref name="loadWarnings"/>
	///     are the single-project call's; for a solution they are said once, on the whole answer.
	/// </summary>
	static ProjectInfoResult Describe(Project project, string rootPath, bool isMSBuild, bool directOnly, string? adhocCaution, string[]? loadWarnings, ProjectKey[] loadFailed)
	{
		var compOpts  = project.CompilationOptions  as CSharpCompilationOptions;
		var parseOpts = project.ParseOptions         as CSharpParseOptions;
		
		var fromProject = isMSBuild && project.FilePath is not null;
		
		// A project MSBuild failed on can have its options at defaults (#300): Nullable off in a
		// project that enables it, the language version the compiler's own, AllowUnsafe and the
		// warnings-as-errors switch a confident false. What the options say is then not known,
		// and is answered so; load_warnings, in the same answer, says why. By project file: the
		// answer is one per file, whichever of its frameworks is described.
		var defaulted = fromProject && loadFailed.Any(failed => SecurityBoundary.PathComparer.Equals(failed.File, project.FilePath));
		var trusted   = fromProject && !defaulted;
		
		if(defaulted)
			(compOpts, parseOpts) = (null, null);
		
		var tfm          = InferTfm(project);
		var outputKind   = compOpts?.OutputKind.ToString() ?? "Unknown";
		var nullable     = compOpts?.NullableContextOptions.ToString() ?? "Unknown";
		var langVersion  = parseOpts?.LanguageVersion.ToDisplayString() ?? "Unknown";
		var packages     = directOnly && project.FilePath is not null
			? ExtractDirectPackages(project.FilePath)
			: ExtractPackages(project.MetadataReferences)
		;
		string[] extraFiles = [..
			project.AdditionalDocuments
				.Select(d => Path.GetRelativePath(rootPath, d.FilePath ?? d.Name))
				.Order()
		];
		
		
		// The version as the project file writes it: the one fact here the loaded project does
		// not have. A call for one project replaces it with the evaluated one (#244).
		var version = fromProject ? ReadVersion(project.FilePath!) : null;
		
		// What the design-time build made of the project, not what its XML says (#244): the XML's
		// first TargetFrameworks element was taken with its condition ignored, and a value set in
		// Directory.Build.props was not seen at all. A multi-targeted project is one project per
		// framework, named Foo(net8.0).
		string[]? frameworks = fromProject
			? [..project.Solution.Projects
				.Where(sibling => SecurityBoundary.PathComparer.Equals(sibling.FilePath, project.FilePath))
				.Select(sibling => BuildTool.FrameworkOf(sibling) ?? InferTfm(sibling))
				.OfType<string>()
				.Distinct(StringComparer.OrdinalIgnoreCase)]
			: null
		;
		
		
		return new ProjectInfoResult(
			project.Name,
			project.AssemblyName,
			project.FilePath is not null
				? Path.GetRelativePath(rootPath, project.FilePath)
				: null,
			tfm,
			langVersion,
			outputKind,
			nullable,
			isMSBuild,
			packages,
			extraFiles,
			version,
			fromProject ? project.DefaultNamespace : null,
			frameworks is { Length: > 0 } ? frameworks : null,
			trusted ? compOpts?.AllowUnsafe : null,
			trusted && compOpts is not null ? compOpts.GeneralDiagnosticOption == ReportDiagnostic.Error : null,
			loadWarnings)
		{
			Caution = adhocCaution
		};
	}
	
	private static string? InferTfm(Project project)
	{
		// Try output path first — most reliable, e.g. bin\Debug\net11.0\RoslynMcp.exe
		var candidate = project.OutputFilePath ?? project.FilePath;
		
		if(candidate is not null) {
			
			var m = TfmPattern.Match(candidate);
			
			if(m.Success)
				
				return m.Groups[1].Value;
		}
		
		// Fall back: scan metadata reference paths for a consistent TFM segment.
		foreach(var r in project.MetadataReferences) {
			
			if(r.Display is null)
				continue;
			
			var m = TfmPattern.Match(r.Display);
			
			if(m.Success)
				
				return m.Groups[1].Value;
		}
		
		return null;
	}
	
	private static PackageRef[] ExtractPackages(IReadOnlyList<MetadataReference> references)
	{
		// NuGet packages end up in the global packages cache — parse name+version from the path.
		// Framework assemblies (from dotnet/shared/...) are not NuGet packages and are skipped.
		
		return [..
			references
				.Select(r => r.Display)
				.Where(p => p is not null)
				.Select(p => {
					
					var m = NuGetPattern.Match(p!);
					
					return m.Success
						? new PackageRef(m.Groups[1].Value, m.Groups[2].Value)
						: null;
				})
				.Where(p => p is not null)
				.Select(p => p!)
				.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
				.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
		]
		;
	}
	
	// The version as the project file's XML has it, in MSBuild's order: Version, then
	// VersionPrefix[-VersionSuffix], then AssemblyVersion. First element of each, conditions not
	// evaluated: the answer for a solution, and for a project that could not be evaluated.
	private static string? ReadVersion(string csprojPath)
	{
		try {
			
			var doc = FileReader.LoadXml(csprojPath);
			
			string? Prop(string name) =>
				doc.Descendants(name).FirstOrDefault()?.Value?.Trim() is { Length: > 0 } v ? v : null
			;
			
			var prefix = Prop("VersionPrefix");
			var suffix = Prop("VersionSuffix");
			
			return Prop("Version")
				?? (prefix is not null ? suffix is not null ? $"{prefix}-{suffix}" : prefix : null)
				?? Prop("AssemblyVersion");
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) {
			
			return null;
		}
	}
	
	
	private static PackageRef[] ExtractDirectPackages(string csprojPath)
	{
		try {
			
			var doc = FileReader.LoadXml(csprojPath);
			
			return [..
				doc.Descendants("PackageReference")
					.Select(e => new PackageRef(
						e.Attribute("Include")?.Value ?? "?",
						e.Attribute("Version")?.Value ?? "*"
					))
					.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
					.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
			]
			;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) {
			return [];
		}
	}
	
	private sealed record PackageRef(string Name, string Version);
}
