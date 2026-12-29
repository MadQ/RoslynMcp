using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Tools;

/// <summary>
///     Whether a set of text changes compiles, asked before any of them is written (#630): the
///     changed documents get their new text in a copy of the solution, and the errors of that copy
///     are compared with the errors the solution has now.
///     <para>
///         The syntax check of the edit tools stops at the file. A changed signature whose callers
///         are in another file, a removed member that is still used, a misspelled type: each of
///         those is written without a word, and found by the diagnostics call that follows, which
///         is then answered with a workspace that is already broken. Asked first, the answer comes
///         while nothing has changed and there is nothing to undo.
///     </para>
///     <para>
///         Two steps, so that a caller can look at the projects the check would compile before it
///         compiles them: a workspace that loaded without their references answers with errors
///         that are not the code's. The copy is a fork of an immutable solution; the workspace
///         never sees it.
///     </para>
/// </summary>
internal sealed partial class CompileCheck
{
	/// <summary>
	///     One file as the change leaves it: every path it is known under, and its new text. A file
	///     the change creates (#658) is no document yet, and names in <paramref name="AddTo"/> the
	///     projects that will compile it (<see cref="OwnersOf"/>).
	/// </summary>
	internal readonly record struct Change(string[] Paths, SourceText Text, ProjectId[]? AddTo = null);
	
	/// <summary>
	///     The projects a new C# file at <paramref name="path"/> will belong to, by the rule of an
	///     SDK project's default items: the project whose directory is the nearest above the file,
	///     once per target framework. <paramref name="projectFile"/> is that project's file, for
	///     the caller to ask whether it lists its Compile items itself, in which case nothing
	///     compiles the file until it is added there. A solution without project files (an
	///     AdhocWorkspace) has one project, which takes every source file under its root.
	/// </summary>
	public static ProjectId[] OwnersOf(Solution solution, string path, out string? projectFile)
	{
		projectFile = null;
		
		if(solution.Projects.All(project => project.FilePath is null))
			
			return [..solution.ProjectIds];
		
		string? nearest = null;
		var     depth   = -1;
		
		foreach(var project in solution.Projects) {
			
			if(project.Language != LanguageNames.CSharp || project.FilePath is not { } file || Path.GetDirectoryName(file) is not { Length: > 0 } directory)
				continue;
			
			if(directory.Length > depth && SecurityBoundary.StartsWithPath(path, directory))
				(nearest, depth) = (file, directory.Length);
		}
		
		if(nearest is null)
			
			return [];
		
		// Not below a directory the default items leave out: the project's own build output,
		// which is bin and obj directly in its directory and nowhere deeper (Models/Obj is a
		// folder of sources), and at any depth the directories whose name begins with a dot.
		// Compiled here, a file there could refuse a batch for errors no build will see; left
		// out where a build takes it, the edits that use it would be refused instead.
		var parts  = Path.GetRelativePath(Path.GetDirectoryName(nearest)!, Path.GetDirectoryName(path) ?? "").Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var byName = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		
		if(parts[0].Equals("bin", byName) || parts[0].Equals("obj", byName) || parts.Any(part => part.Length > 1 && part[0] == '.' && part != ".."))
			
			return [];
		
		projectFile = nearest;
		
		return [..solution.Projects.Where(project => project.FilePath is { } file && SecurityBoundary.PathComparer.Equals(file, nearest)).Select(project => project.Id)];
	}
	
	/// <summary>
	///     The errors the changes add, as places in the changed text, and the number of projects
	///     compiled for them, each project file once whatever the number of its target frameworks.
	///     <see cref="Left"/> names the projects the time limit left uncompiled: with any, no errors
	///     found is not "it compiles". <see cref="Uncompared"/> says of the project the limit ended in,
	///     once its errors were in hand and before they were compared with the ones it had, how
	///     many it has; <see cref="FromLoad"/> is the number of added errors set aside as the load's.
	///     <see cref="Usings"/> are the using directives the added errors come down to, where one does.
	/// </summary>
	internal sealed record Verdict(DiagnosticPlace[] Added, int Projects, string[] Left, string? Uncompared, int FromLoad, int Standing, string[] StandingFiles, MissingUsing[] Usings);
	
	/// <summary>A name that was not found in a file, and the namespace of the one type it can be (#688).</summary>
	internal readonly record struct MissingUsing(string Name, string Namespace, string File);
	
	readonly Solution    before;
	readonly Solution    after;
	readonly ProjectId[] changed;
	readonly ProjectId[] affected;
	
	CompileCheck(Solution before, Solution after, ProjectId[] changed, ProjectId[] affected, int[] untracked)
	{
		this.before    = before;
		this.after     = after;
		this.changed   = changed;
		this.affected  = affected;
		this.Untracked = untracked;
	}
	
	/// <summary>The changes, by index, whose file is no source document of the solution: nothing compiles them, so nothing was checked for them.</summary>
	public int[] Untracked { get; }
	
	/// <summary>Whether any change is to a source document: without one there is nothing to compile.</summary>
	public bool HasWork => affected.Length > 0;
	
	/// <summary>The projects whose own files the changes are in, as the changes leave them: not the ones built on them.</summary>
	public IEnumerable<Project> ChangedProjects => changed.Select(after.GetProject).OfType<Project>();
	
	/// <summary>The project files of what <see cref="RunAsync"/> compiles, each once: the question to put to the workspace's health.</summary>
	public IEnumerable<string> ProjectFiles => affected
		.Select(id => before.GetProject(id)?.FilePath)
		.OfType<string>()
		.Distinct(SecurityBoundary.PathComparer)
	;
	
	/// <summary>
	///     The copy of <paramref name="solution"/> with the changes in it, and what has to be
	///     compiled to judge them: the projects of the changed documents and every project built
	///     on one of them, since a changed signature breaks its callers wherever they are. A file
	///     linked into several projects, or in a project with several target frameworks, is one
	///     document in each, and each gets the text.
	/// </summary>
	public static CompileCheck Plan(Solution solution, IReadOnlyList<Change> changes)
	{
		var fork      = solution;
		var changed   = new HashSet<ProjectId>();
		var untracked = new List<int>();
		
		for(var index = 0; index < changes.Count; index++) {
			
			var found = false;
			
			foreach(var id in changes[index].Paths.SelectMany(path => solution.GetDocumentIdsWithFilePath(path)).Distinct()) {
				
				// An additional file or an analyzer config has an id too, and no syntax tree.
				if(solution.GetDocument(id) is null)
					continue;
				
				fork  = fork.WithDocumentText(id, changes[index].Text);
				found = true;
				
				changed.Add(id.ProjectId);
			}
			
			// A file the change creates is in no project yet (#658): it is added to the ones that
			// will compile it, so that the file and the edits that use it are judged as one change.
			if(!found && changes[index].AddTo is { Length: > 0 } owners) {
				
				var path = changes[index].Paths[0];
				
				foreach(var owner in owners) {
					
					fork = fork.AddDocument(DocumentId.CreateNewId(owner), Path.GetFileName(path), changes[index].Text, filePath: path);
					
					changed.Add(owner);
				}
				
				found = true;
			}
			
			if(!found)
				untracked.Add(index);
		}
		
		var graph    = solution.GetProjectDependencyGraph();
		var affected = new HashSet<ProjectId>(changed);
		
		foreach(var id in changed)
			affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));
		
		return new(solution, fork, [..changed], [..affected], [..untracked]);
	}
	
	/// <summary>
	///     Compiles the affected projects of the copy and answers the errors the solution did not
	///     have. Compared by code, message and file, never by line, which every edit above an error
	///     moves; and counted, so a second error of a kind the file already had is one added. A
	///     project that is broken already stays editable: what it had is not the change's.
	///     <para>
	///         An error that was there and now reads differently is still that error: a type the
	///         changes rename is named in the messages of the errors around it. So what the first
	///         comparison leaves over is compared once more by code, file and the declaration the
	///         error is in: by code and file alone, an error the changes repair paid for any new
	///         one of its code in the file. Two limits remain. An error that moved to another
	///         file or another member with its code is not recognised, and counts as added; and
	///         within one member, a repaired error still pays for a new one of the same code.
	///     </para>
	///     <para>
	///         A project of the copy without errors is not compiled as it was: nothing can have
	///         been added to it. For code that compiles, which is the usual case, the check costs
	///         one compilation per project and not two.
	///     </para>
	///     <para>
	///         Every project built on a changed one is bound anew, which for a project at the
	///         bottom of a large solution is all of it. <paramref name="limit"/> is looked at
	///         before each project and ends the one being compiled: the errors found until then
	///         are real, and the projects left are counted.
	///     </para>
	/// </summary>
	/// <param name="nameOf">A file's path as the answer names it.</param>
	/// <param name="isShort">
	///     Whether a project's restore lacks packages its project file declares. Asked only of a
	///     project the changes add an error to for a name, type or namespace that was not found, and of
	///     the projects it is built on: such an error there is what the missing package comes out
	///     as for new code that uses it, so it is counted in <see cref="Verdict.FromLoad"/> and
	///     refuses nothing. Every other added error of the project still counts.
	/// </param>
	/// <param name="sourceOnly">
	///     A workspace without project files, which has no references to be short of and nobody
	///     to ask. There the same errors are set aside in a project that had one of them before
	///     the changes: its sources name something the workspace does not hold.
	/// </param>
	/// <param name="limit">The time the check may take; none left ends it before the first project.</param>
	public async Task<Verdict> RunAsync(Func<string, string?> nameOf, Func<Project, bool>? isShort, bool sourceOnly, TimeSpan limit, CancellationToken cancellationToken)
	{
		static (string Code, string Message, string File) Key(Diagnostic error) => (error.Id, error.GetMessage(), error.Location.GetLineSpan().Path ?? "");
		
		static async Task<Diagnostic[]> ErrorsAsync(Solution solution, ProjectId id, CancellationToken cancellationToken)
			=> solution.GetProject(id) is { } project && await project.GetCompilationAsync(cancellationToken) is { } compilation
				? [..compilation.GetDiagnostics(cancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && !diagnostic.IsSuppressed)]
				: []
		;
		
		// The declaration an error is in, by kind and name, or nothing for one outside any.
		static string DeclarationOf(Diagnostic error, CancellationToken cancellationToken)
		{
			if(error.Location.SourceTree is not { } tree)
				
				return "";
			
			var source = tree.GetText(cancellationToken);
			
			return EnclosingDeclaration.At(tree.GetRoot(cancellationToken), source, Math.Min(error.Location.SourceSpan.Start, source.Length)).Declaration is { } inside
				? $"{inside.Kind} {inside.Name}"
				: ""
			;
		}
		
		bool ShortAt(Project project) => isShort is not null && (isShort(project) || after.GetProjectDependencyGraph()
			.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id)
			.Any(id => after.GetProject(id) is { } dependency && isShort(dependency)))
		;
		
		using var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		
		// A timer of no length fires when the pool gets to it, and a project compiled until then
		// would make the answer depend on the pool.
		if(limit <= TimeSpan.Zero)
			timed.Cancel();
		else
			timed.CancelAfter(limit);
		
		var added    = new List<DiagnosticPlace>();
		var usings   = new List<MissingUsing>();
		var compiled = new HashSet<string>(SecurityBoundary.PathComparer);
		var reached  = new HashSet<ProjectId>();
		var fromLoad = new HashSet<(string Code, string File, int Start)>();
		
		// The errors the batch leaves that were there before it (#647): "no new errors" was read
		// as "it compiles". By place, since a file is compiled once per target framework.
		var standing = new HashSet<(string Code, string File, int Start)>();
		
		string? uncompared = null;
		
		try {
			
			foreach(var id in affected) {
				
				timed.Token.ThrowIfCancellationRequested();
				
				var fresh         = new List<Diagnostic>();
				var hadLoadErrors = false;
				
				var has = await ErrorsAsync(after, id, timed.Token);
				
				if(has.Length > 0) {
					
					// From here to the comparison's end the limit can still fall, and then these errors
					// are known and their being new is not: said, since the project counts as left.
					uncompared = $"{after.GetProject(id)?.Name ?? "A project"} has {has.Length} error(s) as the batch leaves it, which were not compared with the ones it had";
					
					var known = new Dictionary<(string, string, string), List<Diagnostic>>();
					
					foreach(var error in await ErrorsAsync(before, id, timed.Token)) {
						
						if(!known.TryGetValue(Key(error), out var same))
							known[Key(error)] = same = [];
						
						same.Add(error);
					}
					
					hadLoadErrors = known.Keys.Any(key => LoadErrors.IsOne(key.Item1));
					
					var unmatched = new List<Diagnostic>();
					
					foreach(var error in has)
						if(known.TryGetValue(Key(error), out var same) && same.Count > 0)
							same.RemoveAt(same.Count - 1);
						else
							unmatched.Add(error);
					
					// What neither side matched, by code, file and the declaration it is in.
					var reworded = new Dictionary<(string, string, string), int>();
					
					if(unmatched.Count > 0)
						foreach(var error in known.Values.SelectMany(left => left)) {
							
							var within = (error.Id, Key(error).File, DeclarationOf(error, timed.Token));
							
							reworded[within] = reworded.GetValueOrDefault(within) + 1;
						}
					
					foreach(var error in unmatched) {
						
						var file   = Key(error).File;
						var within = (error.Id, file, DeclarationOf(error, timed.Token));
						
						if(reworded.GetValueOrDefault(within) > 0) {
							
							reworded[within]--;
							continue;
						}
						
						fresh.Add(error);
					}
					
					foreach(var error in has.Except(fresh))
						standing.Add((error.Id, Key(error).File, error.Location.SourceSpan.Start));
				}
				
				// What a missing reference comes out as, where the load is known to be short of one:
				// new code that uses the package is not what is wrong there.
				if(fresh.Exists(error => LoadErrors.IsOne(error.Id)) && after.GetProject(id) is { } project && (sourceOnly ? hadLoadErrors : ShortAt(project))) {
					
					foreach(var error in fresh.Where(error => LoadErrors.IsOne(error.Id)))
						fromLoad.Add((error.Id, Key(error).File, error.Location.SourceSpan.Start));
					
					fresh.RemoveAll(error => LoadErrors.IsOne(error.Id));
				}
				
				foreach(var error in fresh) {
					
					var file = Key(error).File;
					
					added.Add(DiagnosticPlace.Of(error, null, file.Length > 0 ? nameOf(file) ?? file : null, cancellationToken));
				}
				
				uncompared = null;
				
				reached.Add(id);
				
				// Under the call's token and not the limit's: the project is judged, and the limit
				// falling here must not count it as left.
				if(fresh.Count > 0 && after.GetProject(id) is { } erring && await erring.GetCompilationAsync(cancellationToken) is { } broken) {
					
					var missing = new MissingUsings(broken, before.GetProject(id) is { } was ? await was.GetCompilationAsync(cancellationToken) : null);
					
					foreach(var error in fresh)
						if(missing.For(error, cancellationToken) is { } lacks)
							usings.Add(new(lacks.Name, lacks.Namespace, nameOf(Key(error).File) ?? Key(error).File));
				}
				
				// A project with several target frameworks is one project to whoever reads the count.
				if(after.GetProject(id) is { } done)
					compiled.Add(done.FilePath ?? done.Name);
			}
		}
		// The limit's, and not the call's: a cancelled call ends as every cancelled call does.
		catch(OperationCanceledException) when(timed.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
		
		// A file of a project with several target frameworks is compiled once for each, with the
		// same error at the same place.
		// Left as compiled is counted, by project file: a project the limit cut between two of its
		// target frameworks is left, and not compiled as well.
		// Named as a reader knows it: the project file's name, or the project's own where a
		// workspace of sources alone has no project file.
		var left = new Dictionary<string, string>(SecurityBoundary.PathComparer);
		
		foreach(var id in affected)
			if(!reached.Contains(id) && after.GetProject(id) is { } project)
				left.TryAdd(project.FilePath ?? project.Name, project.FilePath is { } file ? Path.GetFileNameWithoutExtension(file) : project.Name);
		
		foreach(var key in left.Keys)
			compiled.Remove(key);
		
		// The files with the most of them first, three at most: the count is the news, and the
		// diagnostics list the rest.
		string[] standingFiles =
		[
			..standing
				.Where(error => error.File.Length > 0)
				.GroupBy(error => error.File, SecurityBoundary.PathComparer)
				.OrderByDescending(file => file.Count())
				.ThenBy(file => file.Key, StringComparer.OrdinalIgnoreCase)
				.Take(3)
				.Select(file => nameOf(file.Key) ?? file.Key)
		];
		
		return new(DiagnosticPlace.Sorted(added.Distinct()), compiled.Count, [..left.Values.Order(StringComparer.OrdinalIgnoreCase)], uncompared, fromLoad.Count, standing.Count, standingFiles, [..usings.Distinct()]);
	}
}
