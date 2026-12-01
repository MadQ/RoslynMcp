using System.Text.Json.Nodes;

/// <summary>
///     The members a tool lists for a declaration are the ones that declaration has:
///     <c>roslyn_find_implementations</c> on a method of an interface lists the methods that
///     implement it, and <c>roslyn_get_file_outline</c> lists a part of a partial type with the
///     members of that part and names a record a record.
/// </summary>
/// <remarks>
///     <c>IGreeter.Greet</c> is implemented twice in Greeters.cs, once implicitly and once
///     explicitly. <c>Split</c> is declared in two files with one method each. Records.cs holds
///     a record class and a record struct.
/// </remarks>
static class MemberListingTests
{
	const string Greeters =
		"interface IGreeter { string Greet(); }\n" +
		"\n" +
		"class Loud : IGreeter { public string Greet() => \"HI\"; }\n" +
		"\n" +
		"class Quiet : IGreeter { string IGreeter.Greet() => \"hi\"; }\n";
	
	internal static TestGroup Build(TestContext ctx)
	{
		var fx = TestFixtures.NewMsBuildProject("MemberListings");
		
		fx.Write("Greeters.cs", Greeters);
		fx.Write("SplitA.cs", "partial class Split\n{\n\tpublic void InA() { }\n}\n");
		fx.Write("SplitB.cs", "partial class Split\n{\n\tpublic void InB() { }\n}\n");
		fx.Write("Records.cs", "record Point(int X, int Y);\n\nrecord struct Size(int Width);\n");
		
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		static (bool, string) Verdict(bool pass, JsonNode? answer) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"})");
		
		var tests = new List<TestCase> {
			
			// An interface member is implemented, never overridden, and the tool asked Roslyn for
			// its overrides only: every interface method was answered "no overrides". Two classes
			// implement Greet here, one of them explicitly, which is the form a name search misses
			// too; both must be listed, each with where it is declared.
			new("roslyn_find_implementations: an interface method lists the methods that implement it", async () => {
				
				var answer  = await Call("roslyn_find_implementations", new { symbolName = "Greet", containingType = "IGreeter", projectPath = fx.Csproj });
				var entries = answer?["overrides"]?.AsArray() ?? [];
				var names   = entries.Select(entry => entry?["name"]?.GetValue<string>() ?? "").ToArray();
				
				return Verdict(answer?["total_overrides"]?.GetValue<int>() == 2
					&& names.Any(name => name.StartsWith("Loud.", StringComparison.Ordinal))
					&& names.Any(name => name.StartsWith("Quiet.", StringComparison.Ordinal))
					&& entries.All(entry => (entry?["file"]?.GetValue<string>() ?? "").EndsWith("Greeters.cs", StringComparison.Ordinal)), answer);
			}),
			
			// The outline listed the type's members, so the outline of one part of a partial type
			// listed the other part's members as this file's, and a read of them there found
			// nothing. SplitA.cs declares InA only.
			new("roslyn_get_file_outline: a part of a partial type lists only its own members", async () => {
				
				var answer  = await Call("roslyn_get_file_outline", new { filePath = "SplitA.cs", projectPath = fx.Csproj });
				var methods = answer?["types"]?[0]?["members"]?["method"]?.AsArray().Select(method => method?.GetValue<string>() ?? "").ToArray() ?? [];
				
				return Verdict(methods is [var only] && only.Contains("InA", StringComparison.Ordinal), answer);
			}),
			
			// The description promises 'record' among the kinds, and TypeKind has none: a record
			// came out as 'class' and a record struct as 'struct'.
			new("roslyn_get_file_outline: a record and a record struct are named so", async () => {
				
				var answer = await Call("roslyn_get_file_outline", new { filePath = "Records.cs", projectPath = fx.Csproj });
				var kinds  = answer?["types"]?.AsArray().ToDictionary(type => type?["name"]?.GetValue<string>() ?? "", type => type?["kind"]?.GetValue<string>()) ?? [];
				
				return Verdict(kinds.GetValueOrDefault("Point") == "record" && kinds.GetValueOrDefault("Size") == "record struct", answer);
			}),
		};
		
		return new TestGroup($"Member Listings ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
}
