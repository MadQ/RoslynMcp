using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RoslynSymbolFinder = Microsoft.CodeAnalysis.FindSymbols.SymbolFinder;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class FindReferencesTool : RoslynMcpTool
{
	public FindReferencesTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpServerTool(Name = "roslyn_find_references", ReadOnly = true, Title = "Find References", OpenWorld = false, Idempotent = true)]
	[Description(
		"Finds all usages (call sites, type references, field accesses) of a named symbol across the project — " +
		"use this instead of grep for symbol searches; text search cannot resolve overloads, aliases, or cross-file semantics. " +
		"Essential before renaming or refactoring to understand full impact. " +
		"With no projectPath, or a solution, the project is the one that declares the name: a name declared in several projects " +
		"fails with the candidates and their projects, never a union across them. " +
		"Without containingType, searches ALL symbols matching the name in the project and returns the union of their references, " +
		"ensuring no call sites are missed when multiple types share a member name. " +
		"Provide containingType to search only the members of that name declared on that specific type (every overload). " +
		"A name no project declares is looked for in the referenced assemblies: a type of a package or of the framework by its simple or full name " +
		"('JsonNode', 'System.Text.Json.Nodes.JsonNode'), a member with its type ('JsonSerializer.Deserialize', or containingType; every overload). " +
		"symbols_searched then names the package or assembly in brackets, and declarations is empty. A simple name of types in several namespaces " +
		"fails with the candidates and their qualified names. " +
		"Returns the references grouped by file and, within a file, by the declaration each is in, as roslyn_search_files lists its hits: " +
		"references[].in[] names the declaration ('method Enqueue'), its lines ('108-158': pass them to roslyn_read_file to read the whole member) " +
		"and where its node starts ('112:2': the line and column roslyn_replace_in_code takes), followed by matches[] with the line and its text. " +
		"So a reference can be judged, read in full or edited without another lookup. Two references on one line are listed once. " +
		"Use roslyn_find_implementations instead to discover subtypes or method overrides. " +
		"Pass filePath+line (and optional column) to resolve the symbol at an exact source position instead of " +
		"by name — the precise way to target one specific overload, local, or parameter. " +
		"The answer also says where the symbol is declared (declarations: file, line, and for a member or type its declaration, lines and at), so one call answers both where it is " +
		"and who uses it. " +
		"Several names can be asked in one call (symbolName 'A|B|C'): the answer is then symbols[], one entry per name with its " +
		"declarations, its total and its first references (take applies per name, and there is no page token: ask a name alone " +
		"to page through it), or with that name's own error. " +
		"In a session whose root holds several solutions the search covers the solution the call lands in; allSolutions: true goes on " +
		"in the other solutions that hold the symbol's project and answers once for all (solutions[] says what was done with each; one name per call). " +
		"Results are paged; use skip/take for large result sets.")]
	public async Task<object> FindReferences(
		[Description("The symbol name to find, e.g. 'WindowKey', 'RestoreFromPlacements', 'trackedWindows'." + SeveralNamesDescription)] string symbolName,
		CancellationToken cancellationToken,
		IProgress<ProgressNotificationValue> progress,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional type name to disambiguate when multiple types have a member with the same name, e.g. 'WindowTracker'. Without this, all symbols matching symbolName are searched and their references are combined.")] string? containingType = null,
		[Description("Number of references to skip. Default: 0.")] int skip = 0,
		[Description("Maximum number of references to return. Default: 50, max: 200.")] int take = 50,
		[Description(PageTokenDescription)] string? page_token = null,
		[Description("Optional relative file path for position-based resolution, e.g. 'Core/Foo.cs'. Required when line is specified.")] string? filePath = null,
		[Description("Optional 1-based line number. When > 0, resolves the symbol at filePath:line:column instead of by name.")] int line = 0,
		[Description("1-based column for position-based resolution. Default: 1.")] int column = 1,
		[Description(AllSolutionsDescription)] bool allSolutions = false,
		[Description(MaxSecondsDescription)] int maxSeconds = 60)
	{
		using var scope = BeginTool("roslyn_find_references", symbolName, new { projectPath, containingType, skip, take, filePath, line, column, allSolutions, maxSeconds });
		
		if(!TryStripChatSymbolRef(ref symbolName, out var refError) || !TryStripChatSymbolRefOptional(ref containingType, out refError))
			
			return scope.Error(refError!);
		
		if(scope.TryServeCachedPage<SourcePlace>(page_token, ref skip, ref take, 50, 200, out var cached))
			
			return scope.Outcome("cached page", cached);
		
		// A position names one symbol, whatever the name argument holds. Otherwise the argument is a
		// name or a list of names (#459), and a list that comes to one name ('Greet|') is that name.
		var names = line > 0 ? [] : SplitSymbolNames(symbolName);
		
		if(names is [var only])
			symbolName = only;
		
		// One name, or a position: a list of names is one lookup each, and stays in one solution.
		var askedAcross = allSolutions;
		
		allSolutions &= names.Length <= 1;
		
		if(CallLanding.Current is { } landing)
			landing.AllSolutions = allSolutions;
		
		// Several names: each is one lookup, with its own project and its own answer.
		if(names.Length > 1) {
			
			// Not bounded as the caller search's list is (#649): a list has been taken here since
			// #459, and a call that worked would be refused.
			var entries = new List<NamedReferences>(names.Length);
			var found   = 0;
			
			// As a single name's page reads it: a take below zero used to end the call with an exception.
			take = take <= 0 ? 50 : Math.Min(take, 200);
			
			foreach(var name in names) {
				
				var (references, failed, failure) = await ReferencesOfAsync(name, containingType, projectPath, filePath, cancellationToken);
				
				if(references is null) {
					
					// The entry's detail counts the names found; which one failed, and why, is this.
					scope.Record($"{name}: {failure}");
					entries.Add(new(name) { Failed = failed });
					
					continue;
				}
				
				// Not paged: the caution goes on the call (a list of names in one workspace says it once).
				NoteIncompleteLoad(references.Project);
				
				found++;
				entries.Add(new(name) {
					
					Declarations    = references.Declarations,
					SymbolsSearched = references.Searched,
					TotalReferences = references.Locations.Length,
					References      = SourcePlace.Group(references.Locations.Length > take ? references.Locations[..take] : references.Locations, sayDeclares: false),
					HasMore         = references.Locations.Length > take ? true : null,
				});
			}
			
			var answer = new SymbolsReferencesResult([..entries], found, names.Length - found) {
				
				// A cursor's position arrives as skip too, so this covers a page token sent with a list.
				Hint = skip > 0 ? "skip and page_token do not apply to a list of names: each name's first references are listed. Ask one name alone to page through its references." : null,
				
				// Said, since the note at a solution's edge may ask for the very argument that was given.
				Caution = askedAcross ? AllSolutionsNotForList : null,
			};
			
			return found > 0
				? scope.Outcome($"{found}/{names.Length} name(s) found, {entries.Sum(entry => entry.TotalReferences ?? 0)} reference(s)", answer)
				: scope.Failed($"none of {names.Length} name(s) found", answer);
		}
		
		SourcePlace[] allResults;
		DeclaredAt[]  declarations;
		string[]      symbolsSearched;
		ISymbol[]     searched;
		Solution      searchedIn;
		string        reportRoot;
		string?       positionNote = null;
		
		// By name: when containingType is specified, one symbol; without it ALL symbols matching the
		// name, which prevents silently incomplete results when multiple types share a member name.
		if(line <= 0) {
			
			var (references, failed, failure) = await ReferencesOfAsync(symbolName, containingType, projectPath, filePath, cancellationToken, allSolutions);
			
			if(references is null)
				
				return scope.Failed(failure!, failed!);
			
			projectPath = references.Project;
			(allResults, declarations, symbolsSearched) = (references.Locations, references.Declarations, references.Searched);
			(searched, searchedIn, reportRoot)          = (references.Symbols, references.Solution, references.ReportRoot);
		}
		else {
			
			// A position (line > 0) pinpoints one symbol.
			var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.All, filePath, cancellationToken);
			
			if(projectError is not null)
				
				return scope.Error(projectError);
			
			projectPath = resolvedProject;
			
			NoteSolutionEdge(projectPath);
			
			if(!TryGetCompilation(projectPath, out var compilation, out var error))
				
				return scope.Error(error);
			
			if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
				
				return scope.Error(solutionError);
			
			if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
				
				return scope.Error(rootError);
			
			if(filePath is null)
				
				return scope.Error(new ErrorResult("filePath is required when line is specified."));
			
			var tree = FindSyntaxTree(compilation, filePath, projectPath, rootPath, out var ambiguous);
			
			if(ambiguous.Length > 0)
				
				return scope.Error(AmbiguousSourceFileError(filePath, ambiguous));
			
			if(await FindSymbolAtPosition(compilation, tree, line, column, cancellationToken) is not { } positional)
				
				return scope.Failed("symbol not found", SymbolNotFoundError(symbolName, projectPath));
			
			// A position that is on no name resolves to the declaration around it, and a line number
			// from before an edit answered with the references of the class a member is in, as if
			// they were the member's (#639). The name given says which symbol was meant. Said, not
			// refused: a position is documented to resolve instead of the name, so a call may give
			// any name with one, and nothing is written from this answer.
			if(tree is not null && await PositionMismatchAsync(positional, symbolName, tree, line, column, cancellationToken) is { } mismatch)
				positionNote = $"{mismatch}The references listed are those of the symbol at the position.";
			
			// The position was found against the call's own root; the places are reported against this one.
			reportRoot = ReportRootFor(allSolutions, rootPath);
			
			(searched, searchedIn) = ([positional], solution);
			(allResults, declarations, symbolsSearched) = await CollectAsync(searched, solution, reportRoot, cancellationToken);
		}
		
		// In the page shape, so that a later page cut from the kept result says it too.
		var caution = JoinCautions(positionNote, JoinCautions(AdhocCaution(projectPath), IncompleteLoadCaution(projectPath)));
		
		if(allSolutions) {
			
			var across = await SearchOtherSolutionsAsync(
				searched, searchedIn,
				async (same, other, token) => (await CollectAsync(same, other, reportRoot, token)).Locations,
				maxSeconds, progress, cancellationToken);
			
			caution = JoinCautions(caution, across.Note);
			
			// Not kept between calls: nothing watches a solution that was loaded for the search, so
			// a page cut from a kept result could not be known to still stand.
			if(across.Applied) {
				
				var (places, seenFrom) = Merge(allResults, across);
				
				skip = Math.Clamp(skip, 0, places.Length);
				take = take <= 0 ? 50 : Math.Min(take, 200);
				
				var page = places[skip..Math.Min(skip + take, places.Length)];
				var more = skip + page.Length < places.Length;
				
				scope.Record(SourcePlace.GroupingNote(page, "reference(s)"));
				
				return scope.Outcome($"{page.Length}/{places.Length} reference(s) across {symbolsSearched.Length} symbol(s) and {1 + across.Found.Length} solution(s)",
					new FindReferencesResult(places.Length, symbolsSearched, skip, take, GroupAcross(page, seenFrom), null, more) {
						
						Declarations = declarations,
						Solutions    = across.ReportWith(allResults.Length),
						Caution      = caution,
						Hint         = more ? AcrossPagingHint : null,
					});
			}
		}
		
		if(allResults.Length == 0)
			
			return scope.Outcome("no references", new FindReferencesResult(0, symbolsSearched, skip, take, [], null, false) { Declarations = declarations, Caution = caution });
		
		var shape  = PageShape(symbolsSearched, declarations, caution);
		var result = PaginateAndStore(allResults, ref skip, take, shape);
		
		// How the page grouped, and what the same places took as file:line strings (#487).
		scope.Record(SourcePlace.GroupingNote(result.Items, "reference(s)"));
		
		return scope.Outcome($"{result.Items.Length}/{result.Total} reference(s) across {symbolsSearched.Length} symbol(s)", shape(result));
	}
	
	/// <summary>What the search for one name found: every reference, where the symbols are declared, which symbols they were, and the project they were found in.</summary>
	sealed record Found(SourcePlace[] Locations, DeclaredAt[] Declarations, string[] Searched, string Project, ISymbol[] Symbols, Solution Solution, string ReportRoot);
	
	/// <summary>
	///     The references of one name, for a single-name call and for each name of a list alike: the
	///     project that declares the name (or holds <paramref name="filePath"/>), every symbol of
	///     that name in it. Or the error the call fails with for that name, and the reason for the log.
	/// </summary>
	async Task<(Found? References, object? Failed, string? Failure)> ReferencesOfAsync(string symbolName, string? containingType, string? projectPath, string? filePath, CancellationToken cancellationToken, bool allSolutions = false)
	{
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.All, filePath, cancellationToken);
		
		if(projectError is not null)
			
			return (null, projectError, projectError.Error ?? "project not resolved");
		
		projectPath = resolvedProject;
		
		NoteSolutionEdge(projectPath);
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return (null, error, error.Error ?? "compilation not available");
		
		if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
			
			return (null, solutionError, solutionError.Error ?? "solution not resolved");
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return (null, rootError, rootError.Error ?? "root not resolved");
		
		// In source, or failing that in a referenced assembly (#602).
		var (symbols, ambiguous) = FindEverySymbol(compilation, symbolName, containingType);
		
		if(ambiguous is not null)
			
			return (null, ambiguous, "ambiguous symbol");
		
		if(symbols.Length == 0)
			
			return (null, SymbolNotFoundError(symbolName, projectPath), "symbol not found");
		
		rootPath = ReportRootFor(allSolutions, rootPath);
		
		var (locations, declarations, searched) = await CollectAsync(symbols, solution, rootPath, cancellationToken, compilation);
		
		return (new(locations, declarations, searched, projectPath, symbols, solution, rootPath), null, null);
	}
	
	/// <summary>
	///     Every reference to the symbols, as places sorted by file and line, with where the symbols
	///     are declared in source and what they are called. The declarations are their own list:
	///     Roslyn's reference search leaves a symbol's declaration out, so "where is it and who uses
	///     it" took a second tool, where a text search for the name answers both at once (#459).
	///     A symbol of a referenced assembly has no declaration to list; with <paramref name="origin"/>,
	///     the compilation it was found in, its name says which package or assembly it is from (#602).
	/// </summary>
	static async Task<(SourcePlace[] Locations, DeclaredAt[] Declarations, string[] Searched)> CollectAsync(ISymbol[] symbols, Solution solution, string rootPath, CancellationToken cancellationToken, Compilation? origin = null)
	{
		var allLocations = new List<SourcePlace>();
		
		foreach(var sym in symbols) {
			
			var refs = await RoslynSymbolFinder.FindReferencesAsync(sym, solution, cancellationToken: cancellationToken);
			
			allLocations.AddRange(refs.SelectMany(r => r.Locations).Select(l => SourcePlace.Of(l.Location, rootPath, cancellationToken)));
		}
		
		DeclaredAt[] declarations = [..
			SourcePlace.Sorted(
				symbols.SelectMany(symbol => symbol.Locations
					.Where(location => location.IsInSource)
					.Select(location => SourcePlace.Of(location, rootPath, cancellationToken) is var place && symbol.IsImplicitlyDeclared
						// A member the compiler declares (a record's ToString) is written nowhere:
						// its location is its type's name, which it does not declare, and the
						// lines and the start found there are the whole type's.
						? place with { Declares = false }
						: place)))
				.Select(place => place.AsDeclared())
		];
		
		return (SourcePlace.Sorted(allLocations), declarations, [.. symbols.Select(s => WithOrigin(origin, s, FormatSymbolName(s))).Distinct()]);
	}

	// Builds every page of one query, first and cached alike. A static factory taking plain values, so
	// the function the pagination cache holds never captures a symbol, the compilation, or the solution.
	static Func<PaginatedResult<SourcePlace>, object> PageShape(string[] symbolsSearched, DeclaredAt[] declarations, string? caution)
		=> page => new FindReferencesResult(
			TotalReferences: page.Total,
			SymbolsSearched: symbolsSearched,
			Skip: page.Skip, Take: page.Take,
			References: SourcePlace.Group(page.Items, sayDeclares: false),
			PageToken: page.PageToken,
			HasMore:   page.HasMore)
		{
			Declarations = declarations,
			Caution      = caution
		}
	;

}
