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
internal sealed class CompileCheck
{
	/// <summary>One file as the change leaves it: every path it is known under, and its new text.</summary>
	internal readonly record struct Change(string[] Paths, SourceText Text);
	
	/// <summary>
	///     The errors the changes add, as places in the changed text, and the number of projects
	///     compiled for them, each project file once whatever the number of its target frameworks.
	///     <see cref="Left"/> is the number the time limit left uncompiled: with any, no errors
	///     found is not "it compiles".
	/// </summary>
	internal sealed record Verdict(DiagnosticPlace[] Added, int Projects, int Left);
	
	readonly Solution    before;
	readonly Solution    after;
	readonly ProjectId[] affected;
	
	CompileCheck(Solution before, Solution after, ProjectId[] affected, int[] untracked)
	{
		this.before    = before;
		this.after     = after;
		this.affected  = affected;
		this.Untracked = untracked;
	}
	
	/// <summary>The changes, by index, whose file is no source document of the solution: nothing compiles them, so nothing was checked for them.</summary>
	public int[] Untracked { get; }
	
	/// <summary>Whether any change is to a source document: without one there is nothing to compile.</summary>
	public bool HasWork => affected.Length > 0;
	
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
			
			if(!found)
				untracked.Add(index);
		}
		
		var graph    = solution.GetProjectDependencyGraph();
		var affected = new HashSet<ProjectId>(changed);
		
		foreach(var id in changed)
			affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));
		
		return new(solution, fork, [..affected], [..untracked]);
	}
	
	/// <summary>
	///     Compiles the affected projects of the copy and answers the errors the solution did not
	///     have. Compared by code, message and file, never by line, which every edit above an error
	///     moves; and counted, so a second error of a kind the file already had is one added. A
	///     project that is broken already stays editable: what it had is not the change's.
	///     <para>
	///         An error that was there and now reads differently is still that error: a type the
	///         changes rename is named in the messages of the errors around it. So what the first
	///         comparison leaves over is compared once more by code and file alone. An error that
	///         moved to another file with its code is not recognised, and counts as added.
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
	public async Task<Verdict> RunAsync(Func<string, string?> nameOf, TimeSpan limit, CancellationToken cancellationToken)
	{
		static (string Code, string Message, string File) Key(Diagnostic error) => (error.Id, error.GetMessage(), error.Location.GetLineSpan().Path ?? "");
		
		static async Task<Diagnostic[]> ErrorsAsync(Solution solution, ProjectId id, CancellationToken cancellationToken)
			=> solution.GetProject(id) is { } project && await project.GetCompilationAsync(cancellationToken) is { } compilation
				? [..compilation.GetDiagnostics(cancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && !diagnostic.IsSuppressed)]
				: []
		;
		
		using var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		
		timed.CancelAfter(limit);
		
		var added    = new List<DiagnosticPlace>();
		var compiled = new HashSet<string>(SecurityBoundary.PathComparer);
		var done     = 0;
		
		try {
			
			foreach(var id in affected) {
				
				timed.Token.ThrowIfCancellationRequested();
				
				var has = await ErrorsAsync(after, id, timed.Token);
				
				if(has.Length > 0) {
					
					var known = new Dictionary<(string, string, string), int>();
					
					foreach(var error in await ErrorsAsync(before, id, timed.Token))
						known[Key(error)] = known.GetValueOrDefault(Key(error)) + 1;
					
					var unmatched = new List<Diagnostic>();
					
					foreach(var error in has)
						if(known.GetValueOrDefault(Key(error)) > 0)
							known[Key(error)]--;
						else
							unmatched.Add(error);
					
					// What neither side matched, by code and file alone.
					var reworded = new Dictionary<(string, string), int>();
					
					foreach(var ((code, _, file), count) in known)
						if(count > 0)
							reworded[(code, file)] = reworded.GetValueOrDefault((code, file)) + count;
					
					foreach(var error in unmatched) {
						
						var (code, _, file) = Key(error);
						
						if(reworded.GetValueOrDefault((code, file)) > 0) {
							
							reworded[(code, file)]--;
							continue;
						}
						
						added.Add(DiagnosticPlace.Of(error, null, file.Length > 0 ? nameOf(file) ?? file : null, cancellationToken));
					}
				}
				
				done++;
				
				// A project with several target frameworks is one project to whoever reads the count.
				compiled.Add(after.GetProject(id)?.FilePath ?? id.Id.ToString());
			}
		}
		// The limit's, and not the call's: a cancelled call ends as every cancelled call does.
		catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested) { }
		
		// A file of a project with several target frameworks is compiled once for each, with the
		// same error at the same place.
		return new(DiagnosticPlace.Sorted(added.Distinct()), compiled.Count, affected.Length - done);
	}
}
