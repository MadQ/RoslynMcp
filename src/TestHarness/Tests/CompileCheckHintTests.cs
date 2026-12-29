using System.Text.Json.Nodes;

/// <summary>
///     What the compile check of <c>roslyn_multi_edit</c> says beyond its verdict (#688).
///     <para>
///         A batch that passed was written, and the next build failed on an analyzer's rule: the
///         check runs no analyzer and did not say so. <c>roslyn_get_diagnostics</c> said so only
///         where a project setting makes findings errors, which misses a rule its analyzer
///         declares an error. And a batch refused for <c>Regex</c> needs one using directive,
///         which the refusal did not name.
///     </para>
///     <para>
///         A hint that is there too often is not read, and a wrong directive is worse than none,
///         so half of what is pinned is silence: a project with only the SDK's analyzers, rules
///         that are turned off, a name two types have, a name that may be a variable.
///     </para>
///     <para>
///         Throwaway MSBuild projects, written before the first tool call. The analyzer is this
///         repository's own (RoslynMcp.Analyzers.dll, from the server's build output), seven of
///         whose rules are errors by default. Nothing is mocked, and no fixture breaks a rule:
///         the note is about what was not run, not about a finding.
///     </para>
/// </summary>
static class CompileCheckHintTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var analyzer = ShadowCopyTests.FindProviderAssembly(ctx.RepoRoot);
		var include  = $"<ItemGroup><Analyzer Include=\"{analyzer}\" /></ItemGroup>";
		
		var plain  = TestFixtures.NewMsBuildProject("HintPlain");
		var strict = TestFixtures.NewMsBuildProject("HintStrict", extraProjectXml: "<PropertyGroup><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>");
		var rules  = TestFixtures.NewMsBuildProject("HintRules", extraProjectXml: include);
		
		// Every rule of the analyzer that is an error by default is off, some by the project's NoWarn
		// and the others by its .editorconfig: the two ways there are, and the server reads them
		// in different places.
		var off = TestFixtures.NewMsBuildProject("HintOff", extraProjectXml: include + "<PropertyGroup><NoWarn>$(NoWarn);RMCP003;RMCP004;RMCP005</NoWarn></PropertyGroup>");
		
		off.Write(".editorconfig", "root = true\n\n[*.cs]\n" + string.Concat(new[] { "RMCP007", "RMCP008", "RMCP009", "RMCP011" }.Select(id => $"dotnet_diagnostic.{id}.severity = none\n")));
		
		// A source generator's output is a syntax tree of the compilation and no file of the project.
		// A review doubted that the rules count as off there (#691); they do, and nothing was
		// changed for it. The generator is here so that it stays so.
		off.Write("Gen.cs", "using System.Text.RegularExpressions;\nstatic partial class Gen\n{\n\t[GeneratedRegex(\"a\")]\n\tprivate static partial Regex A();\n}\n");
		
		// The rules of the analyzer off as in the fixture above, and one id raised to an error whose
		// first letters are NuGet's (#691): NUnit's analyzer names its rules so.
		var raised = TestFixtures.NewMsBuildProject("HintRaised", extraProjectXml: include + "<PropertyGroup><NoWarn>$(NoWarn);RMCP003;RMCP004;RMCP005;RMCP007;RMCP008;RMCP009;RMCP011</NoWarn><WarningsAsErrors>$(WarningsAsErrors);NUnit2005</WarningsAsErrors></PropertyGroup>");
		
		// The same with the word that stands for the compiler's nullable warnings, which begins with
		// NuGet's letters too and is no analyzer's id.
		var nullable = TestFixtures.NewMsBuildProject("HintNullable", extraProjectXml: include + "<PropertyGroup><NoWarn>$(NoWarn);RMCP003;RMCP004;RMCP005;RMCP007;RMCP008;RMCP009;RMCP011</NoWarn><WarningsAsErrors>$(WarningsAsErrors);nullable</WarningsAsErrors></PropertyGroup>");
		
		// A type a batch moves to another namespace, and a file the batch does not touch.
		plain.Write("Moved.cs", "namespace Old688 { class Moved688 { } }\nnamespace Stays688 { class Other { } }\n");
		plain.Write("Use_moved.cs", "using Stays688;\nusing Old688;\nstatic class Use_moved\n{\n\tstatic object? Go() => new Moved688();\n}\n");
		
		foreach(var fixture in new[] { plain, strict, rules, off, raised, nullable })
			fixture.Write("One.cs", "static class One\n{\n\tstatic int Go() => 1;\n}\n");
		
		// A type of the project that a batch renames, used by a file the batch does not touch, and
		// in Types.cs another type of its old name that the file never meant.
		plain.Write("Renamed.cs", "namespace Mine688 { class Gone688 { } }\n");
		plain.Write("Use_renamed.cs", "using Mine688;\nstatic class Use_renamed\n{\n\tstatic object? Go() => new Gone688();\n}\n");
		
		foreach(var name in new[] { "regex", "generic", "attribute", "twin", "variable", "qualified", "nested" })
			plain.Write($"Use_{name}.cs", $"static class Use_{name}\n{{\n\tstatic object? Go() => null;\n}}\n");
		
		// Box688 is one type for each number of type parameters; Twin688 is two types that nothing
		// in the code tells apart.
		plain.Write("Types.cs", "namespace First688 { class Box688<T> { } class Twin688 { } class Nest688 { public class Inner688 { } } }\nnamespace Second688 { class Box688 { } class Twin688 { } }\nnamespace Other688 { class Gone688 { } }\n");
		
		Task<JsonNode?> Change(FixtureProject fixture, string file, string pattern, string replacement, bool dryRun = false) => ctx.CallToolJsonAsync("roslyn_multi_edit", new {
			projectPath   = fixture.Csproj,
			checkCompiles = true,
			dryRun,
			edits         = new object[] { new { op = "roslyn_replace_in_file", filePath = file, pattern, replacement } },
		});
		
		static bool Applied(JsonNode? answer) => answer?["applied"]?.GetValue<bool>() == true;
		
		static string Text(JsonNode? answer, string property) => answer?[property]?.GetValue<string>() ?? "";
		
		static (bool, string) Verdict(bool pass, params JsonNode?[] answers) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({string.Join(" / ", answers.Select(answer => answer?.ToJsonString() ?? "null"))})");
		
		// A batch that must be refused, and whose hint must hold the text or, for null, name no directive.
		async Task<(bool, string)> Refused(string name, string replacement, string? directive)
		{
			var answer = await Change(plain, $"Use_{name}.cs", "static object? Go() => null;", replacement, dryRun: true);
			var hint   = Text(answer, "hint");
			
			return Verdict((answer?["added_error_count"]?.GetValue<int>() ?? 0) > 0
				&& (directive is null ? !hint.Contains("using directive") : hint.Contains(directive))
				// What the hint always said stays, behind the directive or alone.
				&& hint.Contains("Correct the edits"), answer);
		}
		
		const string NotRun = "Analyzers were not run";
		
		var tests = new List<TestCase> {
			
			// The reported case: no setting of the project says that a finding is an error, the rule
			// itself does. Both tools must say it, since both answers were read as "it builds"; the
			// diagnostics call that ran the analyzers has nothing left to say.
			new("compile check: a rule that is an error by default is said not to have run", async () => {
				
				if(analyzer is null)
					
					return Skip.SetupUnavailable("RoslynMcp.Analyzers.dll was not found in the server's build output");
				
				var batch = await Change(rules, "One.cs", "=> 1;", "=> 2;");
				var clean = await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = rules.Csproj });
				var ran   = await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = rules.Csproj, includeAnalyzers = true });
				
				return Verdict(Applied(batch) && Text(batch, "compile_check").StartsWith("no new compile errors", StringComparison.Ordinal)
					&& Text(batch, "compile_check").Contains(NotRun)
					&& Text(clean, "hint").Contains(NotRun)
					// That the analyzer loaded: without it the silence here would mean nothing.
					&& (ran?["analyzers_run"]?["from_project"]?.GetValue<int>() ?? 0) > 0
					&& !Text(ran, "hint").Contains(NotRun), batch, clean, ran);
			}),
			
			// The same analyzer with those rules off. A note here would be about rules nobody runs.
			new("compile check: rules that are turned off are not spoken of", async () => {
				
				if(analyzer is null)
					
					return Skip.SetupUnavailable("RoslynMcp.Analyzers.dll was not found in the server's build output");
				
				var batch = await Change(off, "One.cs", "=> 1;", "=> 2;");
				var clean = await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = off.Csproj });
				var ran   = await ctx.CallToolJsonAsync("roslyn_get_diagnostics", new { projectPath = off.Csproj, includeAnalyzers = true });
				
				return Verdict(Applied(batch) && Text(batch, "compile_check").Contains("no new compile errors") && !Text(batch, "compile_check").Contains(NotRun)
					&& clean?["error_count"]?.GetValue<int>() == 0 && !Text(clean, "hint").Contains(NotRun)
					// That this fixture's analyzer loaded: an analyzer that did not has no rules to be silent about.
					&& (ran?["analyzers_run"]?["from_project"]?.GetValue<int>() ?? 0) > 0, batch, clean, ran);
			}),
			
			// An id is an analyzer's unless it is the compiler's, NuGet's or MSBuild's, and those are
			// their letters followed by a number (#691): NUnit2005 begins as NU1605 does and was
			// taken for NuGet's, so a project that makes it an error got no note.
			new("compile check: an id raised to an error is an analyzer's though it begins with NuGet's letters", async () => {
				
				if(analyzer is null)
					
					return Skip.SetupUnavailable("RoslynMcp.Analyzers.dll was not found in the server's build output");
				
				var batch = await Change(raised, "One.cs", "=> 1;", "=> 2;");
				
				// 'nullable' is the compiler's, though no number follows its first letters: a project
				// with that common setting must not get the note for it.
				var compilers = await Change(nullable, "One.cs", "=> 1;", "=> 2;");
				
				return Verdict(Applied(batch) && Text(batch, "compile_check").Contains(NotRun)
					&& Applied(compilers) && !Text(compilers, "compile_check").Contains(NotRun), batch, compilers);
			}),
			
			// The setting roslyn_get_diagnostics already spoke of, now in the batch's answer too, and a
			// project with neither, which has only the analyzers of the SDK.
			new("compile check: warnings as errors is said, and a plain project gets no note", async () => {
				
				var raised = await Change(strict, "One.cs", "=> 1;", "=> 2;");
				var none   = await Change(plain, "One.cs", "=> 1;", "=> 2;");
				
				return Verdict(Applied(raised) && Text(raised, "compile_check").Contains(NotRun)
					&& Applied(none) && Text(none, "compile_check").Contains("no new compile errors") && !Text(none, "compile_check").Contains(NotRun), raised, none);
			}),
			
			// The other reported case, in both forms the compiler has for it: Regex as a type is
			// CS0246, Regex.IsMatch is CS0103. One directive serves both and is named once. Sent as
			// one more edit of the retry, it makes the batch pass, which is what the hint is for.
			new("compile check: a framework type without its using directive is refused with the directive, and the retry passes", async () => {
				
				var refused = await Change(plain, "Use_regex.cs", "static object? Go() => null;", "static Regex? Go() => Regex.IsMatch(\"a\", \"b\") ? null : new Regex(\"a\");");
				
				var written = await ctx.CallToolJsonAsync("roslyn_multi_edit", new { retry = Text(refused, "retry_token"), edits = new object[] {
					new { op = "roslyn_insert_lines", filePath = "Use_regex.cs", atLine = 1, text = "using System.Text.RegularExpressions;" } } });
				
				var codes = refused?["added_errors"]?.ToJsonString() ?? "";
				
				return Verdict(!Applied(refused) && codes.Contains("CS0246") && codes.Contains("CS0103")
					&& Text(refused, "hint").Contains("'using System.Text.RegularExpressions;' in Use_regex.cs (for Regex)")
					&& Applied(written), refused, written);
			}),
			
			// Two types are named Box688, and the number of type parameters says which one is meant.
			new("compile check: the directive is for the type with the number of type parameters the code gives", () =>
				Refused("generic", "static object? Go() => new Box688<int>();", "'using First688;'")),
			
			// An attribute is written without the end of its type's name.
			new("compile check: an attribute's directive is found by the name the code has", () =>
				Refused("attribute", "[DoesNotReturn] static object? Go() => throw null!;", "'using System.Diagnostics.CodeAnalysis;'")),
			
			// Two types that fit: naming one of them would be a guess that compiles.
			new("compile check: a name two types have gets no directive", () =>
				Refused("twin", "static object? Go() => new Twin688();", null)),
			
			// CS0103 for a name standing alone is a variable that is not there, whatever type has its name.
			new("compile check: a name that may be a variable gets no directive", () =>
				Refused("variable", "static object? Go() => Box688;", null)),
			
			// The name before a dot is a namespace as often as a type (#691). Box688 is one type, but
			// has nothing called Inner688 in it, so its directive would not make the line compile;
			// Nest688 has, and there the directive is what is missing.
			new("compile check: the name before a dot gets a directive only where the type has what follows", async () => {
				
				var (silent, why)  = await Refused("qualified", "static object? Go() => default(Box688.Inner688);", null);
				var (named, other) = await Refused("nested", "static object? Go() => default(Nest688.Inner688);", "'using First688;'");
				
				return silent && named ? (true, "PASS") : (false, $"{why} / {other}");
			}),
			
			// The batch renames the project's own Gone688, and the file that uses it is not in the
			// batch (#691). Another Gone688 is now the only type of the name: its directive would
			// compile, and bind the file to a type it never meant. The batch took the name away, so
			// the edits are what to correct and no directive is named.
			new("compile check: a name the batch itself took away gets no directive", async () => {
				
				var answer = await Change(plain, "Renamed.cs", "class Gone688", "class Kept688", dryRun: true);
				
				// A type the batch moves to another namespace is not taken away: it is new where it
				// is now, and its directive is the very line the file that uses it lacks.
				var moved = await Change(plain, "Moved.cs", "namespace Old688", "namespace New688", dryRun: true);
				
				return Verdict((answer?["added_error_count"]?.GetValue<int>() ?? 0) > 0 && !Text(answer, "hint").Contains("using directive")
					&& Text(answer, "hint").Contains("Correct the edits")
					&& Text(moved, "hint").Contains("'using New688;' in Use_moved.cs (for Moved688)"), answer, moved);
			}),
		};
		
		return new TestGroup($"Compile Check Hints ({tests.Count} tests)", tests, Teardown: () => {
			
			foreach(var fixture in new[] { plain, strict, rules, off, raised, nullable })
				fixture.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
