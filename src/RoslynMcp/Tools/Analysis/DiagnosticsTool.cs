using System.Collections.Immutable;
using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;


[McpServerToolType]
internal sealed class DiagnosticsTool(WorkspaceResolver workspace, CodeActionHost codeActionHost, FileLogger logger, PaginationCache paginationCache) : RoslynMcpTool(workspace, logger, paginationCache)
{
	[McpServerTool(Name = "roslyn_get_diagnostics", ReadOnly = true, Title = "Get Diagnostics", OpenWorld = false, Idempotent = true)]
	[Description(
		"Check your code for compiler errors and warnings — fast, in-process, no build needed. " +
		"Use this after editing code to verify correctness before committing or continuing work. " +
		"Returns a structured summary (error count, warning count) plus the findings, paged, grouped as roslyn_search_files groups its hits: " +
		"files[] by file, in[] by the declaration the findings are in — its name ('method Enqueue'), its lines ('108-158': pass them to roslyn_read_file to read the whole member) " +
		"and where its node starts ('112:2': the line and column roslyn_replace_in_code takes) — and findings[], one entry per code and message with places[]: " +
		"the line, the column and the text of the line for each place it was found, so a finding can often be fixed without reading the file. " +
		"Findings with no place in a file (a missing reference, a program without an entry point) are under general. " +
		"The file with the most severe finding comes first; take counts places. " +
		"A solution — a .sln/.slnx projectPath, or projectPath omitted with a solution as default workspace — checks every project in it, and each file then names its project " +
		"(with filePath: the project or projects that compile that file). " +
		"Pass take: 0 for a lightweight error-count-only check " +
		"with no findings returned. When take: 0, the response includes full counts but files is absent — " +
		"not an empty array. An empty array means findings were requested but none matched; absent means they were not requested. " +
		"Covers C# type/symbol errors by default; set includeAnalyzers: true to also run the project's " +
		"analyzer references and Roslyn's IDE analyzers (IDE0xxx: unnecessary usings, unused values, code style) and include " +
		"their diagnostics — slower; analyzer assemblies are shadow-copied before loading, so the originals are never locked. " +
		"IDE diagnostics are mostly info or hidden, so pass severity 'info, hidden' (or 'all') to list them; " +
		"roslyn_preview_code_fix then fixes them by id. " +
		"When the projects loaded without the references of their packages (never restored, or restored without packages the project files declare), " +
		"the answer leads with that and its remedy, and the errors that follow from it (types and namespaces not found) are counted in errors_from_load " +
		"instead of listed; with filePath they are listed. " +
		"For NuGet restore failures, MSBuild target errors, or " +
		"source generator issues, use roslyn_build_project instead.")]
	public async Task<object> GetDiagnostics(
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional relative file path to scope results, e.g. 'Core/Foo.cs'. Omit to check all files in the project. A path that names no file in the compilation is an error, never an empty (clean) result.")] string? filePath = null,
		[Description("Which severities to list, comma-separated: 'error', 'warning', 'info' (also 'message'), 'hidden', or 'all' for every level, e.g. 'warning, info'. Each word is that level only. Default: errors and warnings. The answer's error and warning counts cover everything diagnosed (the file with filePath, else every project the path stands for), whatever is listed.")] string? severity = null,
		[Description("Number of items to skip. Default: 0.")] int skip = 0,
		[Description("Maximum items to return (default 50, max 200). Pass 0 to return only the summary counts — a fast way to check if there are any errors without retrieving the findings. When take: 0, files is absent from the response (not an empty array).")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null,
		[Description("When true, also runs the project's analyzer references (NuGet + project analyzers) and Roslyn's IDE analyzers via CompilationWithAnalyzers and includes their diagnostics. Slower than compiler-only; assemblies are shadow-copied so the originals are never locked. IDE findings are mostly info or hidden: see severity. The answer's analyzers_run counts the analyzers that ran: Roslyn's own (built_in) and the ones the project's analyzer references gave (from_project). Default: false.")] bool includeAnalyzers = false,
		[Description("When true, warnings and lesser findings are listed only for the files the git working tree changes (modified, added or untracked, staged or not); the ones in other files are counted in not_listed ('25 warning(s) in 14 unchanged file(s)'). Errors are always listed, wherever they are. For checking an edit without the project's standing warnings. Default: false.")] bool changedOnly = false)
	{
		// Every argument that decides the result is in here, the project among them: together with
		// the tool's name and the file they are what a cached result set is found again by.
		// The severity as one spelling of its levels, so that 'warning, error' and 'errors,warnings'
		// are one query to the cache.
		using var scope = BeginTool("roslyn_get_diagnostics", filePath, new { projectPath, severity = SeverityKey(severity), skip, take, includeAnalyzers, changedOnly });
		
		if(!TryParseSeverities(severity, out var levels, out var severityError))
			
			return scope.Error(new ErrorResult(severityError));
		
		// A later page of a query whose result is still cached is cut from it (#435). The token
		// used to be a bare position, and every page computed the whole result again to skip
		// into it: the compilation's diagnostics from its cache, but every analyzer anew, which on
		// a solution with analyzer packages took over twenty seconds a page. A count-only call
		// has no page to serve; a negative take asks for no items either. Any other take is
		// brought into 1..200 here, and not again below.
		var countOnly = take <= 0;
		
		if(!countOnly && scope.TryServeCachedPage<DiagnosticPlace>(page_token, ref skip, ref take, 50, 200, out var cached))
			
			// With the counts of the run the page comes from, as a computed page logs them.
			return scope.Outcome(cached is DiagnosticsResult page ? $"{page.Summary} (cached page)" : "cached page", cached);
		
		// Omitted, the path is the default workspace: for a solution, every project of it (#296).
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return scope.Error(rootError);
		
		// A file is diagnosed in the project that compiles it. For a solution that is the project
		// holding the file, found the way every file-anchored tool finds it — a short name that two
		// projects' files end with is ambiguous_file, never the two files' diagnostics merged.
		var givenPath     = projectPath;
		
		// An edit made outside the server a moment ago is diagnosed, not the text before it (#647).
		// Before the file is looked up, so that a file created a moment ago is found in its project
		// by the reload this flags. At a root of several solutions the path given is no workspace,
		// and the call only lands in one with the file: there it follows the lookup.
		var atSetRoot = workspace.SolutionSetContext(projectPath) is not null;
		
		if(!atSetRoot)
			CatchUpWithDisk(projectPath);
		
		var solutionGiven = filePath is not null && ResolvedSolutionPath(projectPath) is not null;
		
		if(filePath is not null && !TryResolveProjectArg(projectPath, filePath, out projectPath, out var fileError))
			
			return scope.Error(fileError);
		
		if(atSetRoot)
			CatchUpWithDisk(projectPath);
		
		// What the path stands for, compilation by compilation (#376): every project of a solution,
		// and every target framework of a project — each is compiled on its own, and an error under
		// one framework's #if is not an error under another. Given the solution, the tool used to
		// check its first project alone, and its "0 errors" said nothing about the rest.
		var (targets, targetError) = await GetTargetsAsync(projectPath, forFile: filePath is not null, cancellationToken);
		
		if(targetError is not null)
			
			return scope.Error(targetError);
		
		// A file is looked up by the name given until its own path is known.
		var fileKey = filePath;
		
		// One file can be compiled by several projects of a solution (a linked or shared source),
		// and it can be an error in one and fine in another. The lookup above stops at the first
		// project that has it; given the solution, every other project with that same file is
		// diagnosed too — by the file's full path, which names that one file and no namesake.
		if(solutionGiven
			&& targets.Length > 0
			&& FindSyntaxTree(targets[0].Compilation, filePath!, targets[0].Project?.FilePath ?? projectPath, rootPath, out _) is { FilePath: { Length: > 0 } sharedPath }
			&& TryResolveSolution(givenPath, out var whole, out _)) {
			
			fileKey = sharedPath;
			
			var present = targets.Select(target => target.Project?.Id).OfType<ProjectId>().ToHashSet();
			var others  = new List<(Compilation Compilation, Project? Project)>();
			
			foreach(var projectId in whole.GetDocumentIdsWithFilePath(sharedPath).Select(id => id.ProjectId).Distinct())
				if(present.Add(projectId) && whole.GetProject(projectId) is { } other && await other.GetCompilationAsync(cancellationToken) is { } otherCompilation)
					others.Add((otherCompilation, other));
			
			targets = [..targets, ..others];
		}
		
		var diagnostics = new List<Diagnostic>();
		var notes       = new List<string>();
		
		// The analyzer references not found, over every target analyzed (#424).
		var missingReferences = new HashSet<string>(SecurityBoundary.PathComparer);
		
		// The analyzers that ran, per project file, so that a multi-targeted project counts once: the
		// set of the last target that ran. Targets whose analyzer references differ are rare.
		var analyzerSets = new Dictionary<string, AnalyzerSet>(SecurityBoundary.PathComparer);
		var fileFound   = false;
		
		// Each item names its project where the path stands for more than one (#296): the same
		// file name, and the same error, can sit in several. A diagnostic with a place in a file
		// is its tree's project's. One without (a missing reference, no entry point) is told by
		// the compilation it came from, which only the loop below knows.
		var projectOf = ProjectsByTree(targets);
		var unlocated = new Dictionary<Diagnostic, string>(ReferenceEqualityComparer.Instance);
		
		foreach(var (compilation, project) in targets) {
			
			// A project's own directory counts as well as the root: a solution may list a project
			// outside its directory (../Lib/Lib.csproj), and that project's errors are no less
			// real. The filter is for external and generated files (#113), not for them.
			var projectDirectory = Path.GetDirectoryName(project?.FilePath);
			
			bool Ours(Diagnostic diagnostic)
				=> IsUnderRoot(diagnostic, rootPath)
					|| (projectDirectory is not null && IsUnderRoot(diagnostic, projectDirectory))
			;
			
			void Keep(IEnumerable<Diagnostic> found)
			{
				foreach(var diagnostic in found) {
					
					diagnostics.Add(diagnostic);
					
					if(projectOf is not null && diagnostic.Location.SourceTree is null && project?.FilePath is { } file)
						unlocated[diagnostic] = Path.GetFileNameWithoutExtension(file);
				}
			}
			
			SyntaxTree? tree = null;
			
			if(filePath is not null) {
				
				// Single-file: use SemanticModel for that tree only — avoids compiling the entire project.
				tree = FindSyntaxTree(compilation, fileKey!, project?.FilePath ?? projectPath, rootPath, out var ambiguous);
				
				if(ambiguous.Length > 0)
					
					return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
				
				if(tree is null)
					continue;
				
				fileFound = true;
				Keep(compilation.GetSemanticModel(tree).GetDiagnostics());
			}
			else
				Keep(compilation.GetDiagnostics().Where(Ours));
			
			if(includeAnalyzers && project is not null) {
				
				var (analyzerDiags, note, missing, ran) = await RunAnalyzersAsync(project, compilation, cancellationToken);
				
				missingReferences.UnionWith(missing);
				
				if(ran is not null)
					analyzerSets[project.FilePath ?? project.Name] = ran;
				
				// Across several compilations a note is about one of them: "no analyzer references"
				// for one project is not that no analyzer ran.
				if(note is not null)
					notes.Add(targets.Length > 1 ? $"{project.Name}: {note}" : note);
				
				var ours = analyzerDiags.Where(Ours);
				
				// Keep file-scoped queries file-scoped for analyzer output too.
				Keep(tree is null ? ours : ours.Where(d => d.Location.SourceTree == tree));
			}
		}
		
		// An empty result here would read as "this file is clean" for a mistyped path, a file of
		// another project, or one the workspace has not loaded — the worst answer for the edit
		// check this tool is used for (#366). Fail like every other file-based tool.
		if(filePath is not null && !fileFound)
			
			return scope.Failed("file not found", NotInCompilationError(filePath, rootPath));
		
		// An analyzer that did not run is the first thing to know about a clean result.
		if(MissingReferencesNote(missingReferences) is { } missingNote)
			notes.Insert(0, missingNote);
		
		string? analyzerNote = notes.Count > 0 ? string.Join(" ", notes.Distinct()) : null;
		
		// Deduplicate by identity tuple — multi-TFM workspaces can surface the same
		// diagnostic from duplicate document entries across target frameworks. One with no
		// place in a file is one per project: the same missing reference in two projects is two.
		var found = diagnostics
			.DistinctBy(d => (d.Severity, d.Id, d.Location.SourceTree?.FilePath, d.Location.GetLineSpan().StartLinePosition.Line, d.Location.GetLineSpan().StartLinePosition.Character, d.GetMessage(), unlocated.GetValueOrDefault(d)))
			.ToArray()
		;
		
		// What is listed is what was asked for; the counts are of everything diagnosed, the file or
		// every project the path stands for (#579). Counted after the filter, 'warnings' answered
		// "0 errors" for a project with fourteen, and an agent took that for the project's.
		var filtered = found
			.Where(d => levels.Contains(d.Severity))
			.OrderByDescending(d => d.Severity)
			.ThenBy(d => d.Location.SourceTree?.FilePath)
			.ThenBy(d => d.Location.GetLineSpan().StartLinePosition.Line)
			.ThenBy(d => d.Location.GetLineSpan().StartLinePosition.Character)
			.ThenBy(d => d.Id)
			.ThenBy(d => d.GetMessage())
			.ToArray()
		;
		
		var errorsOnly   = Array.FindAll(found, d => d.Severity == DiagnosticSeverity.Error);
		var errorCount   = errorsOnly.Length;
		var warningCount = Array.FindAll(found, d => d.Severity == DiagnosticSeverity.Warning).Length;
		
		// The analyzers' findings at the levels the list leaves out, counted over what the list is
		// drawn from (the files diagnosed, each finding once): a list that is
		// partial must say so, or it reads as complete, and a count of anything else promised what no
		// level would list. With 'hidden' meaning hidden only, an agent told to pass it for the IDE
		// findings would otherwise lose the info ones unseen. Only where the analyzers ran: the
		// compiler's own info and hidden findings are few, and a default call stays as it was.
		if(includeAnalyzers && LeftOut(found, levels) is { } leftOut)
			analyzerNote = analyzerNote is null ? leftOut : $"{analyzerNote} {leftOut}";
		
		var       possibleLoadIssue = false;
		string?   hint              = null;
		string[]? loadWarnings      = null;
		
		// Ask the workspace directly before falling back to the shape of the errors. A workspace
		// that loaded without metadata references, or with an MSBuild failure on a project file
		// (#300), is an authoritative answer, and it does not
		// depend on error volume: a small project produces only a handful of phantom errors, far
		// below what counts as a flood, and would otherwise be reported as ordinary broken code.
		var health = TryGetHealth(projectPath)
		;
		
		// Only what these compilations are built from: a broken project elsewhere in the solution does not
		// make this one's diagnostics phantom.
		if(health is not null && targets.FirstOrDefault(target => target.Project is not null).Project is { } first)
			health = health.Covering(first.Solution, targets.Select(target => target.Project?.FilePath).OfType<string>());
		
		var unhealthy = health is { IsHealthy: false };
		
		// The shape of a load that came up short, over every error, whatever is listed: the guess is
		// about the workspace, not the page. Full-project queries only: one file full of unknown
		// names is plausibly that file's own breakage.
		var ofTheCodes = Array.FindAll(errorsOnly, d => LoadErrors.IsOne(d.Id));
		var flood      = filePath is null && LoadErrors.IsFlood(errorCount, ofTheCodes.Length, errorsOnly.Select(d => d.Location.SourceTree?.FilePath).Distinct().Count());
		
		// A load can be healthy and still lack packages (#603): restored under another configuration,
		// each project has an assets file and every reference it lists. Asked only when there are
		// such errors to explain, and only of the projects that have them: it reads files.
		LoadErrors.Stale[] stale = [];
		
		if(!unhealthy && ofTheCodes.Length > 0 && TryResolveFileContext(projectPath, out _, out var boundary, out _))
			stale = LoadErrors.StaleRestores(
				targets.Where(target => ofTheCodes.Any(d => d.Location.SourceTree is { } tree && target.Compilation.ContainsSyntaxTree(tree))).Select(target => target.Project),
				boundary, BuildSettingsOf(projectPath));
		
		if(unhealthy) {
			
			possibleLoadIssue = true;
			loadWarnings      = health!.LoadWarnings is { Length: > 0 } w ? w : null;
			
			// "May be": a failure of the project file itself (an import that is not there) and a real
			// error in the source can come together, and no reload repairs the first (#300 review).
			// A project that was never restored is not contention, and no reload repairs it (#399).
			hint = health.OnlyNeedsRestore
				? $"These diagnostics are not the code's: the workspace {health.Problem}. Until the projects are restored, "
					+ "no reload gives them their packages' references."
				: $"These diagnostics may be phantom. The workspace {health.Problem}. Usually that is a contended "
					+ "MSBuild design-time build — something else writing the same obj\\ files — and roslyn_reload "
					+ "loads it afresh. If load_warnings show a failure of the project file itself, fix that instead: no "
					+ "reload will. roslyn_build_project tells the two apart — it detects this state and runs a real "
					+ "dotnet build rather than trusting this compilation.";
		}
		else if(stale.Length > 0) {
			
			possibleLoadIssue = true;
			hint              = LoadErrors.StaleHint(stale, flood);
		}
		else if(flood) {
			
			// The workspace reports itself healthy, so this is a guess — but the old advice
			// ("wait a few seconds and retry, or call roslyn_build_project to verify") was
			// actively wrong: the state is latched until a reload, and build_project
			// short-circuits on this same compilation and repeats the errors (issue #235).
			possibleLoadIssue = true;
			
			hint = "High volume of CS0246/CS0103/CS0234/CS0012 across many files. If the project really "
				+ "does build, the workspace may have loaded badly — call roslyn_reload, or "
				+ "roslyn_check_drift to inspect workspace health. Note that roslyn_build_project "
				+ "short-circuits on this same compilation, so pass forceBuild: true to run a real build.";
		}
		
		static LoadErrors.Finding Read(Diagnostic d) => new(d.Id, d.Severity.ToString().ToLowerInvariant(), d.Location.SourceTree?.FilePath, d.GetMessage());
		
		// The errors that follow from such a load are counted, not listed (#603): 485 of them after a
		// small edit read as 485 things the edit broke. Where the load itself says it is short, and
		// where a stale restore and the shape of the errors agree; a guess from the shape alone lists
		// everything, as does a call for one file, which is how the counted ones are seen.
		ErrorsFromLoad? fromLoad = null;
		
		// Only in the projects the load left short, and those built on them: an unknown name in a
		// project beside them is the code's. A project with no references at all has nothing but
		// such errors, and they are counted whatever their number. One that lacks some of its
		// assemblies, and one built on a short project, compiles most of its names: a handful of
		// unknown ones there is as likely a missing using directive, so those count only where
		// the errors have the shape of a short load too.
		if(filePath is null && (unhealthy || (stale.Length > 0 && flood))) {
			
			var explained = !unhealthy
				? LoadErrors.FilesOf(targets, project => stale.Any(one => SecurityBoundary.PathComparer.Equals(one.File, project.FilePath)), andBuiltOn: true)
				: flood
					? LoadErrors.FilesOf(targets, project => health!.LacksReferences(ProjectKey.Of(project)), andBuiltOn: true)
					: LoadErrors.FilesOf(targets, project => health!.HasNoReferences(ProjectKey.Of(project)), andBuiltOn: false)
			;
			
			(filtered, fromLoad) = LoadErrors.Count(filtered, Read, explained);
		}
		
		if(fromLoad is not null)
			hint = LoadErrors.Lead(fromLoad, errorCount) + hint;
		
		// Only what changed (#603): the standing warnings of files nobody touched are counted.
		string? notListed = null;
		string? caution   = null;
		
		if(changedOnly) {
			
			var (changed, problem) = await LoadErrors.ChangedFilesAsync(WalkRootOf(rootPath), cancellationToken);
			
			caution = problem;
			
			if(changed is not null)
				(filtered, notListed) = LoadErrors.ChangedOnly(filtered, Read, changed);
		}
		
		var total = filtered.Length;
		
		var summary = errorCount == 0 && warningCount == 0
			? "0 errors, 0 warnings"
			: $"{errorCount} error(s), {warningCount} warning(s)"
		;
		
		// What is listed, where it is not the default: the counts above are not what the list holds.
		if(!levels.SetEquals(DefaultLevels))
			summary += $"; listing {Describe(levels)}: {total}";
		
		if(fromLoad is not null)
			summary += $"; {fromLoad.Count} error(s) from the load counted, not listed";
		
		if(notListed is not null)
			summary += $"; not listed: {notListed}";
		
		// A recovered episode still explains results the caller may have already acted on.
		if(possibleLoadIssue && health?.LastUnhealthyLoad is { Length: > 0 } episode)
			hint += $" Last unhealthy load: {episode}";
		
		if(analyzerNote is not null)
			hint = hint is null ? analyzerNote : $"{analyzerNote} {hint}";
		
		// "0 errors" without the analyzers is not "the build passes" where their findings are
		// errors (#647): a clean answer was followed by a build that failed on CA1416 and RS0016.
		if(!includeAnalyzers && errorCount == 0 && await AnalyzerErrorsNoteAsync(targets.Select(target => target.Project), cancellationToken) is { } notRun)
			hint = hint is null ? notRun : $"{hint} {notRun}";
		
		// How many analyzers ran, and how many of them the project's references gave: a clean answer
		// from a run in which the project's own analyzers did not load reads like one from a run with
		// them, and Roslyn says nothing (#421). A note used to carry the two counts and went with #579.
		var analyzersRun = analyzerSets.Count == 0 ? null
			: new AnalyzersRun(analyzerSets.Values.Sum(set => set.BuiltIn), analyzerSets.Values.Sum(set => set.FromProject));
		
		// take: 0 fast path — return counts only. files is null (not []) to distinguish
		// "not requested" from "requested but empty".
		if(countOnly)
			return scope.Outcome(summary, new DiagnosticsResult(
				summary,
				"roslyn",
				errorCount,
				warningCount,
				total,
				0,
				total > 0,
				PageToken: null,
				Files: null,
				General: null,
				possibleLoadIssue,
				loadWarnings) {
					Hint = hint,
					AnalyzersRun = analyzersRun,
					ErrorsFromLoad = fromLoad,
					NotListed = notListed,
					Caution = caution
				}
			);
		
		// The whole result, in the shape it is returned in, so that a later page costs a slice of
		// it. Every page of the query carries the counts, the hint and the load findings of this
		// run: they are about the result as a whole, not about the page. With every level listed
		// with analyzers on a solution this is the largest set any tool keeps, some tens of
		// thousands of small records; the cache holds fifty sets at most and lets one go a
		// minute after its last page was asked for. The shape below keeps strings and counts,
		// never a compilation.
		object Shape(PaginatedResult<DiagnosticPlace> page)
			=> new DiagnosticsResult(
				summary,
				"roslyn",
				errorCount,
				warningCount,
				page.Total,
				page.Items.Length,
				page.HasMore,
				page.PageToken,
				DiagnosticPlace.Group(page.Items),
				DiagnosticPlace.General(page.Items),
				possibleLoadIssue,
				loadWarnings) {
					Hint = hint,
					AnalyzersRun = analyzersRun,
					ErrorsFromLoad = fromLoad,
					NotListed = notListed,
					Caution = caution
				}
		;
		
		// By file, with the line's text and the declaration each finding is in (#487): what
		// the read that followed a finding used to fetch.
		var items = DiagnosticPlace.Sorted(filtered.Select(d => DiagnosticPlace.Of(
			d,
			d.Location.SourceTree is { } tree ? projectOf?.GetValueOrDefault(tree) : unlocated.GetValueOrDefault(d),
			TryMakeRelative(d.Location.GetLineSpan().Path, rootPath),
			cancellationToken)));
		
		var served = PaginateAndStore(items, ref skip, take, Shape);
		
		scope.Record(DiagnosticPlace.GroupingNote(served.Items));
		
		return scope.Outcome(summary, Shape(served));
	}
	
	// An analyzer-config line that makes an analyzer's finding an error: one id that is not the
	// compiler's, or all of them.
	static readonly System.Text.RegularExpressions.Regex AnalyzerErrorLine = new(
		@"^\s*dotnet_(diagnostic\.(?!(CS|SYSLIB|NU|MSB|NETSDK)\d)\w+|analyzer_diagnostic(\.\w[\w.-]*)?)\.severity\s*=\s*error\b",
		System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
	
	// The ids that are no analyzer's: the compiler's (SYSLIB is its report of an obsolete API),
	// NuGet's and MSBuild's. The SDK raises NU1605 and SYSLIB0011 to errors in every project, so
	// without this every project made "analyzer findings errors".
	static readonly string[] NotAnAnalyzers = ["CS", "SYSLIB", "NU", "MSB", "NETSDK"];
	
	/// <summary>
	///     What to say with a clean answer that ran no analyzer, for projects whose build fails on
	///     analyzer findings (#647): warnings as errors (<c>TreatWarningsAsErrors</c>), an id that
	///     is not the compiler's raised to error (<c>WarningsAsErrors</c>), or an analyzer-config
	///     file with such a line. Null where no project has analyzers and such a setting. The
	///     compiler's own warnings need no word: the compilation already reports them as errors.
	///     Read off the options and the config text, without running an analyzer, so it says that
	///     a build may fail, never that it will.
	/// </summary>
	static async Task<string?> AnalyzerErrorsNoteAsync(IEnumerable<Project?> projects, CancellationToken cancellationToken)
	{
		var strict = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var project in projects) {
			
			if(project is not { CompilationOptions: { } options, AnalyzerReferences.Count: > 0 } || strict.Contains(project.FilePath ?? project.Name))
				continue;
			
			var raised = options.GeneralDiagnosticOption == ReportDiagnostic.Error
				|| options.SpecificDiagnosticOptions.Any(option => option.Value == ReportDiagnostic.Error && !NotAnAnalyzers.Any(prefix => option.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
			
			if(!raised)
				// The files a person writes, by their names: the SDK's own global configs
				// (analysislevel_*.globalconfig) come with every project and are not the project's choice.
				foreach(var config in project.AnalyzerConfigDocuments.Where(config => Path.GetFileName(config.FilePath) is ".editorconfig" or ".globalconfig"))
					if(AnalyzerErrorLine.IsMatch((await config.GetTextAsync(cancellationToken)).ToString())) {
						
						raised = true;
						break;
					}
			
			if(raised)
				strict.Add(project.FilePath ?? project.Name);
		}
		
		return strict.Count == 0 ? null
			: $"Analyzers were not run, and {(strict.Count == 1 ? "the project makes" : $"{strict.Count} projects make")} analyzer findings errors (warnings as errors, or an id set to error), "
				+ "so a build can fail on a finding that is not here (CA…, IDE…, a package's): includeAnalyzers: true runs them.";
	}
	
	/// <summary>
	///     Runs the project's analyzers and Roslyn's IDE analyzers over the compilation. Their findings are
	///     mostly info or hidden; the caller counts the ones the levels asked for leave out (#579).
	/// </summary>
	private async Task<(Diagnostic[] Diagnostics, string? Note, ImmutableArray<string> Missing, AnalyzerSet? Ran)> RunAnalyzersAsync(Project project, Compilation compilation, CancellationToken cancellationToken)
	{
		// The references that were not found are the caller's to report, once for all the targets it
		// runs, and whatever becomes of the run itself: a failed run must not hide them.
		ImmutableArray<string> missing = [];
		
		try {
			
			var set = codeActionHost.AnalyzersFor(project);
			
			missing = set.MissingReferences;
			
			if(set.Analyzers.IsEmpty)
				
				return ([], missing.IsEmpty
					? "includeAnalyzers was requested, but the project has no analyzer references, and Roslyn's IDE analyzers are turned off for it (codeActions)."
					: "No analyzer ran: the project's analyzer references were not found, and Roslyn's IDE analyzers are turned off for it (codeActions).", missing, null);
			
			var options = new CompilationWithAnalyzersOptions(
				project.AnalyzerOptions,
				onAnalyzerException: null,
				concurrentAnalysis: true,
				logAnalyzerExecutionTime: false);
			
			var result = await new CompilationWithAnalyzers(compilation, set.Analyzers, options)
				.GetAnalysisResultAsync(cancellationToken)
			;
			
			return ([..result.GetAllDiagnostics()], null, missing, set);
		}
		catch(Exception ex) when(ex is not OperationCanceledException) {
			
			logger.LogError("Diagnostics", $"Analyzer run failed: {ex.GetType().Name}: {ex.Message}");
			
			return ([], $"Analyzer execution failed ({ex.GetType().Name}) — showing compiler diagnostics only.", missing, null);
		}
	}

	// The info and hidden findings the levels leave out, as a note; null when there are none.
	static string? LeftOut(Diagnostic[] found, HashSet<DiagnosticSeverity> levels)
	{
		string[] counts = [..new[] { DiagnosticSeverity.Info, DiagnosticSeverity.Hidden }
			.Where(level => !levels.Contains(level))
			.Select(level => (Level: level, Count: found.Count(diagnostic => diagnostic.Severity == level)))
			.Where(left => left.Count > 0)
			.Select(left => $"{left.Count} {Describe([left.Level])}")];
		
		return counts.Length == 0 ? null
			: $"Also found: {string.Join(" and ", counts)} finding(s), which the levels listed ({Describe(levels)}) leave out: add those levels to severity (e.g. 'error, warning, info, hidden'), or pass 'all'.";
	}
	
	// Errors and warnings: what is listed when no severity is given.
	static readonly DiagnosticSeverity[] DefaultLevels = [DiagnosticSeverity.Error, DiagnosticSeverity.Warning];

	/// <summary>
	///     The levels a severity names (#579): a comma-separated list of 'error', 'warning', 'info' (or
	///     'message'), 'hidden' and 'all', singular or plural, each that level only. Three of the words
	///     used to be thresholds ('info' was info and above, 'hidden' everything), which a list cannot
	///     combine; each is now what it says, and 'all' is every level. Nothing given is the default.
	/// </summary>
	static bool TryParseSeverities(string? severity, out HashSet<DiagnosticSeverity> levels, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
	{
		levels = [..DefaultLevels];
		error  = null;
		
		var words = (severity ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		
		if(words.Length == 0)
			
			return true;
		
		levels.Clear();
		
		foreach(var word in words) {
			
			switch(word.ToLowerInvariant()) {
				
				case "error" or "errors":                     levels.Add(DiagnosticSeverity.Error);   break;
				case "warning" or "warnings":                 levels.Add(DiagnosticSeverity.Warning); break;
				case "info" or "infos" or "message" or "messages": levels.Add(DiagnosticSeverity.Info);    break;
				case "hidden":                                levels.Add(DiagnosticSeverity.Hidden);  break;
				
				case "all":
					levels.UnionWith([DiagnosticSeverity.Error, DiagnosticSeverity.Warning, DiagnosticSeverity.Info, DiagnosticSeverity.Hidden]);
					break;
				
				default:
					error = $"Unknown severity '{word}'. Accepted: 'error', 'warning', 'info' (also 'message'), 'hidden' and 'all', each that level only; several are separated by commas, e.g. 'warning, info'.";
					
					return false;
			}
		}
		
		return true;
	}

	// One spelling of what a severity names, for the cache: the levels from most severe down, or the
	// argument as it was when it names none, which then answers with its error.
	static string? SeverityKey(string? severity)
		=> TryParseSeverities(severity, out var levels, out _) ? string.Join(",", levels.OrderByDescending(level => level)) : severity
	;

	// The levels in words, most severe first: "warnings and info".
	static string Describe(IEnumerable<DiagnosticSeverity> levels)
	{
		string[] words = [..levels.OrderByDescending(level => level).Select(level => level switch {
			
			DiagnosticSeverity.Error   => "errors",
			DiagnosticSeverity.Warning => "warnings",
			DiagnosticSeverity.Info    => "info",
			_                          => "hidden",
		})];
		
		return words.Length == 4 ? "every level" : words.Length == 1 ? words[0] : string.Join(", ", words[..^1]) + " and " + words[^1];
	}
	
	// Roslyn answers an analyzer reference whose file is missing with no analyzers and no word, so a
	// clean analyzer run would say nothing of the ones that were never there (#424). By file name,
	// the first few: a project can miss a dozen. Said once for every target the call ran, since the
	// targets of one project, and the projects of one solution, mostly miss the same files.
	private static string? MissingReferencesNote(IReadOnlyCollection<string> missing)
	{
		const int named = 5;
		
		if(missing.Count == 0)
			
			return null;
		
		var names = string.Join(", ", missing.Take(named).Select(Path.GetFileName));
		var more  = missing.Count > named ? $" and {missing.Count - named} more" : "";
		
		return $"{missing.Count} analyzer reference(s) were not found, so their analyzers did not run: {names}{more}. {AnalyzerLoading.MissingReferenceRemedy(missing)}";
	}
	
	/// <summary>
	///     The name of the project each syntax tree is compiled by, or <see langword="null"/> when the
	///     targets are one project (its frameworks included), where naming it on every item would
	///     say nothing. Each project parses its own tree of a file, so a file compiled by several
	///     projects is told apart here; it is the caller's de-duplication that keeps one of them.
	/// </summary>
	static Dictionary<SyntaxTree, string>? ProjectsByTree((Compilation Compilation, Project? Project)[] targets)
	{
		if(targets.Select(target => target.Project?.FilePath).OfType<string>().Distinct(SecurityBoundary.PathComparer).Count() < 2)
			
			return null;
		
		var projects = new Dictionary<SyntaxTree, string>();
		
		foreach(var (compilation, project) in targets)
			if(project?.FilePath is { } file)
				foreach(var tree in compilation.SyntaxTrees)
					projects.TryAdd(tree, Path.GetFileNameWithoutExtension(file));
		
		return projects;
	}
}
