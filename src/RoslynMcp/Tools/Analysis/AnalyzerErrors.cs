using Microsoft.CodeAnalysis;

namespace RoslynMcp.Tools;

/// <summary>
///     Whether a project's build can fail on what its analyzers find, asked where no analyzer ran:
///     a clean answer of <c>roslyn_get_diagnostics</c> (#647) and a batch that passed the compile
///     check of <c>roslyn_multi_edit</c> (#688). Both were read as "the build passes", and the build
///     that followed failed on an analyzer's finding.
/// </summary>
internal static class AnalyzerErrors
{
	// An analyzer-config line that makes an analyzer's finding an error: one id that is not the
	// compiler's, or all of them.
	static readonly System.Text.RegularExpressions.Regex ErrorLine = new(
		@"^\s*dotnet_(diagnostic\.(?!(CS|SYSLIB|NU|MSB|NETSDK)\d)\w+|analyzer_diagnostic(\.\w[\w.-]*)?)\.severity\s*=\s*error\b",
		System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
	
	// The ids that are no analyzer's: the compiler's (SYSLIB is its report of an obsolete API),
	// NuGet's and MSBuild's. The SDK raises NU1605 and SYSLIB0011 to errors in every project, so
	// without this every project made "analyzer findings errors".
	static readonly string[] NotAnAnalyzers = ["CS", "SYSLIB", "NU", "MSB", "NETSDK"];
	
	// Those letters and then a number, as the line above reads it (#691): NUnit's analyzer names
	// its rules NUnit1001, which begins as NuGet's NU1605 does and was taken for one of them.
	static bool IsAnAnalyzers(string id) => !NotAnAnalyzers.Any(prefix => id.Length > prefix.Length && char.IsAsciiDigit(id[prefix.Length]) && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
	
	/// <summary>
	///     What to say with a clean answer that ran no analyzer, for projects whose build fails on
	///     analyzer findings (#647): warnings as errors (<c>TreatWarningsAsErrors</c>), an id that
	///     is not the compiler's raised to error (<c>WarningsAsErrors</c>), an analyzer-config
	///     file with such a line, or a rule its analyzer declares an error (#688), which no setting
	///     shows. Null where no project has analyzers and one of these. The compiler's own warnings
	///     need no word: the compilation already reports them as errors. No analyzer is run for it,
	///     so it says that a build can fail, never that it will.
	/// </summary>
	public static async Task<string?> NoteAsync(IEnumerable<Project?> projects, CancellationToken cancellationToken)
	{
		var strict = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var project in projects) {
			
			if(project is not { CompilationOptions: { } options, AnalyzerReferences.Count: > 0 } || strict.Contains(project.FilePath ?? project.Name))
				continue;
			
			var raised = options.GeneralDiagnosticOption == ReportDiagnostic.Error
				|| options.SpecificDiagnosticOptions.Any(option => option.Value == ReportDiagnostic.Error && IsAnAnalyzers(option.Key));
			
			// The note goes with an answer that is right without it: a batch that passed, a clean
			// list. A config file that cannot be read, or a compilation that fails, leaves the
			// project out of the note and must not fail that answer (#691: a batch that had
			// passed its check was not written).
			try {
				
				if(!raised)
					// The files a person writes, by their names: the SDK's own global configs
					// (analysislevel_*.globalconfig) come with every project and are not the project's choice.
					foreach(var config in project.AnalyzerConfigDocuments.Where(config => Path.GetFileName(config.FilePath) is ".editorconfig" or ".globalconfig"))
						if(ErrorLine.IsMatch((await config.GetTextAsync(cancellationToken)).ToString())) {
							
							raised = true;
							break;
						}
				
				// Last, since it loads the analyzers, once per file for the life of the process.
				if(raised || await HasErrorRuleAsync(project, cancellationToken))
					strict.Add(project.FilePath ?? project.Name);
			}
			catch(Exception ex) when(ex is not OperationCanceledException) {
				
				// What the settings alone said still counts.
				if(raised)
					strict.Add(project.FilePath ?? project.Name);
			}
		}
		
		return strict.Count == 0 ? null
			: $"Analyzers were not run, and {(strict.Count == 1 ? "the project makes" : $"{strict.Count} projects make")} analyzer findings errors (warnings as errors, an id set to error, or a rule that is an error by default), "
				+ "so a build can fail on a finding that is not here (CA…, IDE…, a package's or the project's own): roslyn_get_diagnostics with includeAnalyzers: true runs them.";
	}
	
	// Whether an analyzer the project chose has a rule that is an error as its author declared it,
	// and that is still one for some file of the project. The analyzers that come with the SDK are
	// left out: every project has them, and the note would be on every clean answer.
	static async Task<bool> HasErrorRuleAsync(Project project, CancellationToken cancellationToken)
	{
		var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		
		// Somebody else's code, and files another process may hold: whatever goes wrong here, the
		// answer the note would go with is right without it and must not fail for it.
		try {
			
			foreach(var analyzer in AnalyzerLoading.GetShadowedAnalyzers(project, reference => reference.FullPath is { } path && !ReferenceOrigin.ComesWithSdk(path))) {
				
				// One that cannot name its rules has none to go by; the others still have theirs.
				try {
					
					foreach(var rule in analyzer.SupportedDiagnostics)
						// Whatever its id: a rule of a loaded analyzer is an analyzer's.
						if(rule is { DefaultSeverity: DiagnosticSeverity.Error, IsEnabledByDefault: true })
							ids.Add(rule.Id);
				}
				catch(Exception ex) when(ex is not OperationCanceledException) { }
			}
		}
		catch(Exception ex) when(ex is not OperationCanceledException) { }
		
		if(ids.Count == 0 || await project.GetCompilationAsync(cancellationToken) is not { } compilation)
			
			return false;
		
		var provider = compilation.Options.SyntaxTreeOptionsProvider;
		
		// The files the build generates are in no section a person wrote for the sources, so a rule
		// that is off in all of those would still be on there.
		var      generated = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
		SyntaxTree[] trees = [..compilation.SyntaxTrees.Where(tree => !tree.FilePath.Contains(generated, StringComparison.OrdinalIgnoreCase))];
		
		// In the compiler's order: a project property (NoWarn), then the file's section of an
		// .editorconfig, then a global config, then what the analyzer says.
		bool IsError(string id, SyntaxTree tree)
		{
			if(!compilation.Options.SpecificDiagnosticOptions.TryGetValue(id, out var report)
				&& provider?.TryGetDiagnosticValue(tree, id, cancellationToken, out report) != true
				&& provider?.TryGetGlobalDiagnosticValue(id, cancellationToken, out report) != true)
				
				return true;
			
			return report is ReportDiagnostic.Default or ReportDiagnostic.Error;
		}
		
		return ids.Any(id => trees.Any(tree => IsError(id, tree)));
	}
}
