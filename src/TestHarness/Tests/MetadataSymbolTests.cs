using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>
///     Covers symbols of referenced assemblies (#602): found by name by the tools that search for
///     uses, named with the package they come from, offered as near matches when a name was
///     guessed wrong, and searched by pattern with <c>roslyn_search_metadata</c>. Before, a type a
///     package declares was "not found" by <c>roslyn_find_references</c>, and what a package offers
///     could only be read out of its files.
///     <para>
///         The fixture needs a package without a network: a small library is compiled here, with
///         its XML documentation, into a folder shaped as the NuGet cache shapes one
///         (<c>fake.gateway/2.0.1/lib/net10.0</c>, with NuGet's marker file beside <c>lib</c>), and
///         two projects of one solution reference it by path. Two projects, because a symbol of a
///         referenced assembly is found in the first project that sees it and its uses are wanted
///         from all of them. The library's assembly version (2.0.0.0) is not the package's (2.0.1):
///         an answer that names the package's shows it was read off the folder.
///     </para>
/// </summary>
static class MetadataSymbolTests
{
	const string Library = """
		namespace Fake.Gateway
		{
			/// <summary>Talks to the payment gateway.</summary>
			public class GatewayClient
			{
				/// <summary>Authorizes a payment.</summary>
				public AuthorizeResponse Authorize(decimal amount) => new();
				
				/// <summary>Authorizes a payment in a currency.</summary>
				public AuthorizeResponse Authorize(decimal amount, string currency) => new();
				
				/// <summary>Captures an authorized payment.</summary>
				public void Capture(string id) { }
				
				internal void CaptureQuietly() { }
			}
			
			/// <summary>What an authorization answers.</summary>
			public class AuthorizeResponse
			{
				public string Id { get; set; } = "";
			}
			
			public class Ledger { public void Post() { } }
		}
		
		namespace Fake.Gateway.Legacy
		{
			public class Ledger { public void Post() { } public void Settle() { } }
		}
		""";
	
	// A second package, for what the first must not change the counts of: one name with two
	// arities, and an overload a derived type adds to the ones it inherits.
	const string Shapes = """
		namespace Sample.Shapes
		{
			public class Batch { public void Run() { } }
			
			public class Batch<T> { public void Run() { } }
			
			public class VoucherBase { public void Redeem(int points) { } }
			
			public class Voucher : VoucherBase { public void Redeem(string code) { } }
		}
		""";
	
	// An assembly in a folder shaped as the package of the netstandard2.0 reference assemblies is:
	// no lib or ref folder directly below the version.
	const string Shim = "namespace Std.Shim { public class ShimThing { } }";
	
	/// <param name="ctx">The harness server.</param>
	internal static async Task<TestGroup> BuildAsync(TestContext ctx)
	{
		var fx = TestFixtures.NewAdhocDir("Metadata");
		
		var solution = fx.PathOf("app/MetadataApp.slnx");
		var built    = BuildLibrary(fx.PathOf("packages/fake.gateway/2.0.1/lib/net10.0"), "Fake.Gateway", Library)
			?? BuildLibrary(fx.PathOf("packages/sample.shapes/1.0.0/lib/net10.0"), "Sample.Shapes", Shapes)
			?? BuildLibrary(fx.PathOf("packages/netstandard.library/2.0.3/build/netstandard2.0/ref"), "Std.Shim", Shim);
		
		fx.Write("packages/sample.shapes/1.0.0/.nupkg.metadata", "{ \"version\": 2 }\n");
		
		// What makes the folder a package's: NuGet writes this file beside lib when it extracts one.
		fx.Write("packages/fake.gateway/2.0.1/.nupkg.metadata", "{ \"version\": 2 }\n");
		
		fx.Write("app/MetadataApp.slnx", "<Solution>\n  <Project Path=\"One/One.csproj\" />\n  <Project Path=\"Two/Two.csproj\" />\n</Solution>\n");
		
		foreach(var name in (string[]) ["One", "Two"])
			fx.Write($"app/{name}/{name}.csproj",
				"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
				+ "<ItemGroup><Reference Include=\"Fake.Gateway\"><HintPath>../../packages/fake.gateway/2.0.1/lib/net10.0/Fake.Gateway.dll</HintPath></Reference>"
				+ (name == "One"
					? "<Reference Include=\"Sample.Shapes\"><HintPath>../../packages/sample.shapes/1.0.0/lib/net10.0/Sample.Shapes.dll</HintPath></Reference>"
						+ "<Reference Include=\"Std.Shim\"><HintPath>../../packages/netstandard.library/2.0.3/build/netstandard2.0/ref/Std.Shim.dll</HintPath></Reference>"
					: "")
				+ "</ItemGroup></Project>\n");
		
		// One use on a line each: two uses on one line are one place.
		fx.Write("app/One/UseShapes.cs",
			"using Sample.Shapes;\n\npublic class UseShapes\n{\n\tpublic void Go()\n\t{\n\t\tvar plain = new Batch();\n\t\tvar typed = new Batch<int>();\n\t\t\n\t\tplain.Run();\n\t\ttyped.Run();\n\t\t\n\t\tvar voucher = new Voucher();\n\t\t\n\t\tvoucher.Redeem(1);\n\t\tvoucher.Redeem(\"x\");\n\t}\n}\n");
		
		fx.Write("app/One/UseOne.cs",
			"using Fake.Gateway;\n\npublic class UseOne\n{\n\tpublic void Pay()\n\t{\n\t\tvar client = new GatewayClient();\n\t\t\n\t\tclient.Authorize(1m);\n\t\tclient.Authorize(1m, \"EUR\");\n\t\tclient.Capture(\"x\");\n\t}\n}\n");
		
		// Two overloads in source, each used once: a search by name inside the type must find both uses.
		// On two lines, since two uses on one line are one place.
		fx.Write("app/One/Calc.cs",
			"public class Calc\n{\n\tpublic int Add(int a) => a;\n\t\n\tpublic int Add(int a, int b) => a + b;\n\t\n\tpublic int First() => Add(1);\n\t\n\tpublic int Second() => Add(1, 2);\n}\n");
		
		fx.Write("app/Two/UseTwo.cs",
			"public class UseTwo\n{\n\tpublic Fake.Gateway.AuthorizeResponse Last = new Fake.Gateway.GatewayClient().Authorize(2m);\n}\n");
		
		// The load, before the first test: its time is not the first test's.
		await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = solution });
		
		const string Package = "Fake.Gateway 2.0.1";
		
		static string? ErrorOf(JsonNode? answer) => answer is null ? "no result" : answer["error"]?.GetValue<string>();
		
		// Every test needs the library: without it there is nothing to find.
		(bool pass, string message)? Unbuilt() => built is null ? null : Skip.SetupUnavailable(built);
		
		Task<JsonNode?> References(string symbolName, string? containingType = null) => containingType is null
			? ctx.CallToolJsonAsync("roslyn_find_references", new { symbolName, projectPath = solution })
			: ctx.CallToolJsonAsync("roslyn_find_references", new { symbolName, containingType, projectPath = solution });
		
		static int TotalOf(JsonNode? answer) => answer?["total_references"]?.GetValue<int>() ?? -1;
		
		static string[] FilesOf(JsonNode? answer, string list) => [..(answer?[list]?.AsArray() ?? []).Select(group => group?["file"]?.GetValue<string>() ?? "")];
		
		static string[] Strings(JsonNode? list) => [..(list?.AsArray() ?? []).Select(item => item?.GetValue<string>() ?? "")];
		
		Task<JsonNode?> Search(object arguments) => ctx.CallToolJsonAsync("roslyn_search_metadata", arguments);
		
		// The types of the fake package in a search answer, by their full name.
		static Dictionary<string, JsonNode> TypesOf(JsonNode? answer) => (answer?["assemblies"]?.AsArray() ?? [])
			.SelectMany(assembly => assembly?["types"]?.AsArray() ?? [])
			.OfType<JsonNode>()
			.ToDictionary(type => type["type"]!.GetValue<string>());
		
		var tests = new List<TestCase> {
			
			// The reported case: a type a package declares, by its simple name. Its uses are in both
			// projects, and the answer says which package the name was found in.
			new("metadata: the uses of a package's type are found by its simple name, in every project", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await References("GatewayClient");
				
				if(ErrorOf(answer) is { } error)
					
					return (false, $"FAIL  ({error})");
				
				var files    = FilesOf(answer, "references");
				var searched = Strings(answer?["symbols_searched"]);
				
				return files.Any(file => file.EndsWith("UseOne.cs")) && files.Any(file => file.EndsWith("UseTwo.cs")) && searched is [var only] && only.EndsWith($"[{Package}]")
					? (true, $"PASS  ({TotalOf(answer)} reference(s) in both projects, searched {only})")
					: (false, $"FAIL  (files: {string.Join(", ", files)}; searched: {string.Join(", ", searched)})");
			}),
			
			new("metadata: the same by its full name", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await References("Fake.Gateway.AuthorizeResponse");
				
				return ErrorOf(answer) is null && FilesOf(answer, "references").Any(file => file.EndsWith("UseTwo.cs"))
					? (true, $"PASS  ({TotalOf(answer)} reference(s))")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// A member is named with its type, and the name means every overload: two calls in One
			// (one of each overload) and one in Two. By 'Type.Member' and by containingType alike.
			new("metadata: a member named with its type is every overload of it", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var qualified = await References("GatewayClient.Authorize");
				var contained = await References("Authorize", "GatewayClient");
				
				return TotalOf(qualified) == 3 && TotalOf(contained) == 3
					? (true, "PASS  (3 references by either form)")
					: (false, $"FAIL  (Type.Member: {qualified?.ToJsonString()}; containingType: {contained?.ToJsonString()})");
			}),
			
			// The same rule in source, where the first overload alone used to be searched.
			new("metadata: in source too, a member inside a containing type is every overload", async () =>
			{
				var answer = await References("Add", "Calc");
				
				return TotalOf(answer) == 2
					? (true, "PASS  (the uses of both overloads)")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			new("metadata: the callers of a package's method are found", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await ctx.CallToolJsonAsync("roslyn_find_callers", new { symbolName = "GatewayClient.Capture", projectPath = solution });
				
				return ErrorOf(answer) is null && answer?["total_callers"]?.GetValue<int>() == 1 && FilesOf(answer, "callers") is [var file] && file.EndsWith("UseOne.cs")
					? (true, "PASS  (one calling line, in UseOne.cs)")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// Two types of one simple name in two namespaces are not searched as one: the answer
			// lists them, and a candidate's qualified name picks it.
			new("metadata: a name of two types of a package is a candidate list, and the qualified name picks one", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer     = await References("Ledger");
				var candidates = answer?["candidates"]?.AsArray() ?? [];
				
				string[] names = [..candidates.Select(candidate => candidate?["qualifiedName"]?.GetValue<string>() ?? "").Order()];
				
				if(ErrorOf(answer) is null || names is not ["Fake.Gateway.Ledger", "Fake.Gateway.Legacy.Ledger"] || candidates.Any(candidate => candidate?["assembly"]?.GetValue<string>() != Package))
					
					return (false, $"FAIL  (no candidate list of the two types with their package: {answer?.ToJsonString()})");
				
				var picked = await References("Fake.Gateway.Legacy.Ledger");
				
				return ErrorOf(picked) is null && TotalOf(picked) == 0
					? (true, "PASS  (two candidates with their package; the qualified name is searched)")
					: (false, $"FAIL  (the qualified name was not searched: {picked?.ToJsonString()})");
			}),
			
			// With a containing type the first type of the name used to be taken, whichever the walk
			// met: the same two types are candidates here, and the hint says where the name goes.
			new("metadata: a containing type that names two types of a package is a candidate list too", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await References("Post", "Ledger");
				
				if(ErrorOf(answer) is null || answer?["candidates"]?.AsArray().Count != 2 || !(answer["hint"]?.GetValue<string>() ?? "").Contains("as containingType"))
					
					return (false, $"FAIL  ({answer?.ToJsonString()})");
				
				// As 'Type.Member' the candidates name the member with its type, and one of them is searched.
				var named  = await References("Ledger.Post");
				var picked = await References("Fake.Gateway.Legacy.Ledger.Post");
				
				string[] names = [..(named?["candidates"]?.AsArray() ?? []).Select(candidate => candidate?["qualifiedName"]?.GetValue<string>() ?? "").Order()];
				
				return names is ["Fake.Gateway.Ledger.Post", "Fake.Gateway.Legacy.Ledger.Post"] && ErrorOf(picked) is null
					? (true, "PASS  (two candidates by either form, and a candidate's name is searched)")
					: (false, $"FAIL  (Type.Member: {named?.ToJsonString()}; picked: {picked?.ToJsonString()})");
			}),
			
			// Only one of the two Ledger types has a Settle: a type without the member is no candidate
			// for it, so the name is searched, by either form. And a member neither has is not found.
			new("metadata: a member only one of two types of a name has is not ambiguous", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var qualified = await References("Ledger.Settle");
				var contained = await References("Settle", "Ledger");
				var neither   = await References("Ledger.Bogus");
				
				return ErrorOf(qualified) is null && ErrorOf(contained) is null && Strings(qualified?["symbols_searched"]) is [var only] && only.Contains("Legacy.Ledger.Settle")
					&& ErrorOf(neither) is { } error && error.Contains("not found")
					? (true, $"PASS  (searched {only}; a member of neither is not found)")
					: (false, $"FAIL  (Type.Member: {qualified?.ToJsonString()}; containingType: {contained?.ToJsonString()}; neither: {neither?.ToJsonString()})");
			}),
			
			// Batch and Batch<T> are one name: no qualified name tells them apart, so a candidate
			// list of the two could not be answered. The name means both, and so does a member of it.
			new("metadata: a name with two arities is searched as one, and so is a member of it", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var types   = await References("Batch");
				var members = await References("Batch.Run");
				var full    = await References("Sample.Shapes.Batch");
				
				if(ErrorOf(types) is not null || TotalOf(types) != 2 || TotalOf(members) != 2 || TotalOf(full) != 2)
					
					return (false, $"FAIL  (Batch: {types?.ToJsonString()}; Batch.Run: {members?.ToJsonString()}; full name: {full?.ToJsonString()})");
				
				// A name that says its arity means that type alone: in metadata's spelling, as C#
				// writes it (which is how roslyn_search_metadata prints a generic type), and as a
				// containing type without an arity, which is every arity again.
				var ticked    = await References("Sample.Shapes.Batch`1.Run");
				var written   = await References("Sample.Shapes.Batch<T>");
				var contained = await References("Run", "Sample.Shapes.Batch");
				
				return TotalOf(ticked) == 1 && TotalOf(written) == 1 && TotalOf(contained) == 2
					? (true, "PASS  (both arities by a name without one; one by a name with it)")
					: (false, $"FAIL  (Batch`1.Run: {ticked?.ToJsonString()}; Batch<T>: {written?.ToJsonString()}; containingType: {contained?.ToJsonString()})");
			}),
			
			// Redeem(string) is Voucher's own and Redeem(int) its base type's: the name in Voucher is both.
			new("metadata: an overload a derived type adds does not hide the one it inherits", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				// Both forms: the overloads are declared in two types and are one name in one type,
				// which 'Type.Member' once took for an ambiguity between the two.
				var contained = await References("Redeem", "Voucher");
				var qualified = await References("Voucher.Redeem");
				
				return TotalOf(contained) == 2 && ErrorOf(qualified) is null && TotalOf(qualified) == 2
					? (true, "PASS  (the uses of both, by either form)")
					: (false, $"FAIL  (containingType: {contained?.ToJsonString()}; Type.Member: {qualified?.ToJsonString()})");
			}),
			
			// A member's name alone is not looked for in referenced assemblies, and the answer says how to name it.
			new("metadata: a package's member without its type is not found, and the hint says how to name it", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				// Not 'Capture', which is a type of the framework's regular expressions.
				var answer = await References("Authorize");
				
				return ErrorOf(answer) is { } error && error.Contains("not found") && (answer?["hint"]?.GetValue<string>() ?? "").Contains("'Type.Member'")
					? (true, "PASS  (not found, with the hint)")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// A symbol without source is an answer, not an error: what it is and where it comes from.
			new("metadata: the definition of a package's type is its signature, its package and its summary", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "GatewayClient", projectPath = solution });
				
				return ErrorOf(answer) is null
					&& answer?["location"]?.GetValue<string>() == "metadata"
					&& answer?["assembly"]?.GetValue<string>() == Package
					&& (answer?["signature"]?.GetValue<string>() ?? "").Contains("class GatewayClient")
					&& answer?["doc_summary"]?.GetValue<string>() == "Talks to the payment gateway."
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// One symbol is asked for and a method name has several: the answer shows the first and says so.
			new("metadata: the definition of an overloaded method of a package says how many overloads there are", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await ctx.CallToolJsonAsync("roslyn_get_symbol_definition", new { symbolName = "GatewayClient.Authorize", projectPath = solution });
				
				return ErrorOf(answer) is null && (answer?["hint"]?.GetValue<string>() ?? "").StartsWith("One of 2 overloads")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// A tool that takes a type is not offered a method: 'Pay' is a method of UseOne and no type.
			new("metadata: a type that is not found is offered types only", async () =>
			{
				var answer = await ctx.CallToolJsonAsync("roslyn_get_type_members", new { typeName = "Pay", projectPath = fx.PathOf("app/One/One.csproj") });
				var near   = Strings(answer?["did_you_mean"]);
				
				// Through the solution the miss is answered by the lookup of the project, which must know the same.
				var across = await ctx.CallToolJsonAsync("roslyn_get_type_members", new { typeName = "Pay", projectPath = solution });
				
				return ErrorOf(answer) is not null && !near.Any(name => name.EndsWith(".Pay")) && ErrorOf(across) is not null && !Strings(across?["did_you_mean"]).Any(name => name.EndsWith(".Pay"))
					? (true, $"PASS  (did_you_mean: {string.Join(", ", near)})")
					: (false, $"FAIL  (project: {answer?.ToJsonString()}; solution: {across?.ToJsonString()})");
			}),
			
			// The namespace was guessed: the answer has the real one, with the package.
			new("metadata: a type asked for in the wrong namespace is offered in the right one", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await ctx.CallToolJsonAsync("roslyn_get_type_members", new { typeName = "Fake.Payments.AuthorizeResponse", projectPath = fx.PathOf("app/One/One.csproj") });
				var near   = Strings(answer?["did_you_mean"]);
				
				return ErrorOf(answer) is not null && near.Contains($"Fake.Gateway.AuthorizeResponse [{Package}]")
					? (true, $"PASS  (did_you_mean: {string.Join(", ", near)})")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// Another case, and a name cut short: a package's type, and a type in source.
			new("metadata: a name in another case, and the start of a name in source, are offered", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var cased = Strings((await References("gatewayclient"))?["did_you_mean"]);
				var cut   = Strings((await References("UseOn"))?["did_you_mean"]);
				
				return cased.Contains($"Fake.Gateway.GatewayClient [{Package}]") && cut.Contains("UseOne")
					? (true, "PASS")
					: (false, $"FAIL  (another case: {string.Join(", ", cased)}; cut short: {string.Join(", ", cut)})");
			}),
			
			// The question of the report: does the package have such methods, on which types, and
			// what do they say. Both overloads and Capture under their type with their summaries, the
			// response type by its own name, and nothing the package keeps to itself.
			new("roslyn_search_metadata: a pattern finds a package's members and types, with package and summaries", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var answer = await Search(new { pattern = "Authorize|Capture", projectPath = solution });
				
				if(ErrorOf(answer) is { } error)
					
					return (false, $"FAIL  ({error})");
				
				var types = TypesOf(answer);
				
				string[] members = [..(types.GetValueOrDefault("Fake.Gateway.GatewayClient")?["members"]?.AsArray() ?? []).Select(member => member?["signature"]?.GetValue<string>() ?? "")];
				
				var capture = (types.GetValueOrDefault("Fake.Gateway.GatewayClient")?["members"]?.AsArray() ?? [])
					.FirstOrDefault(member => (member?["signature"]?.GetValue<string>() ?? "").Contains("Capture("));
				
				var response = types.GetValueOrDefault("Fake.Gateway.AuthorizeResponse");
				
				return answer?["assemblies"]?.AsArray() is [var assembly] && assembly?["assembly"]?.GetValue<string>() == Package
					&& members.Length == 3 && members.Count(member => member.Contains("Authorize(")) == 2
					&& capture?["summary"]?.GetValue<string>() == "Captures an authorized payment."
					&& response?["matched"]?.GetValue<bool>() == true && response["summary"]?.GetValue<string>() == "What an authorization answers." && response["members"] is null
					&& (response["signature"]?.GetValue<string>() ?? "").Contains("class AuthorizeResponse")
					&& answer?["total_matches"]?.GetValue<int>() == 4
					? (true, "PASS  (3 members of GatewayClient and the response type, in Fake.Gateway 2.0.1)")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
			
			// The framework holds most names and is left out unless asked for; the answer says that
			// it was, so that nothing found is not read as nothing there.
			new("roslyn_search_metadata: the framework is searched only on request, and the answer says when it was not", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var without = await Search(new { pattern = "^JsonNode$", kind = "type", projectPath = solution });
				var with    = await Search(new { pattern = "^JsonNode$", kind = "type", includeFramework = true, projectPath = solution });
				
				if(without?["total_matches"]?.GetValue<int>() != 0 || (without?["framework_assemblies_not_searched"]?.GetValue<int>() ?? 0) == 0 || !(without?["hint"]?.GetValue<string>() ?? "").Contains("includeFramework"))
					
					return (false, $"FAIL  (without the framework: {without?.ToJsonString()})");
				
				return TypesOf(with).ContainsKey("System.Text.Json.Nodes.JsonNode") && (with?["assemblies"]?[0]?["assembly"]?.GetValue<string>() ?? "").EndsWith("(framework)")
					? (true, "PASS  (not found without, found in a framework assembly with)")
					: (false, $"FAIL  (with the framework: {with?.ToJsonString()})");
			}),
			
			// The netstandard2.0 reference assemblies lie under build/netstandard2.0/ref of their
			// package, not under a lib folder: an assembly there is the framework's all the same.
			new("roslyn_search_metadata: an assembly of a framework package is the framework wherever it lies in it", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var without = await Search(new { pattern = "^ShimThing$", projectPath = solution });
				var with    = await Search(new { pattern = "^ShimThing$", includeFramework = true, projectPath = solution });
				
				return without?["total_matches"]?.GetValue<int>() == 0 && (with?["assemblies"]?[0]?["assembly"]?.GetValue<string>() ?? "").EndsWith("(framework)")
					? (true, "PASS")
					: (false, $"FAIL  (without: {without?.ToJsonString()}; with: {with?.ToJsonString()})");
			}),
			
			// The filters, and the pages: a kind, an assembly by wildcard, a namespace; a second page from the token alone.
			new("roslyn_search_metadata: kind, assembly and namespace narrow the search, and a token gets the next page", async () =>
			{
				if(Unbuilt() is { } skip) return skip;
				
				var typesOnly = await Search(new { pattern = ".", kind = "type", assembly = "fake.*", projectPath = solution });
				
				if(typesOnly?["total_matches"]?.GetValue<int>() != 4 || TypesOf(typesOnly).Values.Any(type => type["members"] is not null))
					
					return (false, $"FAIL  (kind 'type' in the package: {typesOnly?.ToJsonString()})");
				
				var legacy = await Search(new { pattern = ".", namespaceFilter = "Fake.Gateway.Legacy", projectPath = solution });
				
				if(TypesOf(legacy).Keys.ToArray() is not ["Fake.Gateway.Legacy.Ledger"])
					
					return (false, $"FAIL  (the namespace filter: {legacy?.ToJsonString()})");
				
				var first = await Search(new { pattern = ".", kind = "type", assembly = "Fake.Gateway", take = 3, projectPath = solution });
				var token = first?["page_token"]?.GetValue<string>();
				
				if(token is null || first?["has_more"]?.GetValue<bool>() != true)
					
					return (false, $"FAIL  (no second page: {first?.ToJsonString()})");
				
				var second = await Search(new { pattern = ".", kind = "type", assembly = "Fake.Gateway", page_token = token, projectPath = solution });
				
				return TypesOf(second).Count == 1 && second?["has_more"]?.GetValue<bool>() == false && !TypesOf(first).Keys.Intersect(TypesOf(second).Keys).Any()
					? (true, "PASS")
					: (false, $"FAIL  (the second page: {second?.ToJsonString()})");
			}),
			
			new("roslyn_search_metadata: an unknown kind is an error that names the kinds", async () =>
			{
				var answer = await Search(new { pattern = "x", kind = "delegate", projectPath = solution });
				
				return ErrorOf(answer) is { } error && error.Contains("delegate") && (answer?["hint"]?.GetValue<string>() ?? "").Contains("method")
					? (true, "PASS")
					: (false, $"FAIL  ({answer?.ToJsonString()})");
			}),
		};
		
		return new TestGroup($"Metadata Symbols ({tests.Count} tests)", tests, Teardown: () => { fx.Dispose(); return Task.CompletedTask; });
	}
	
	/// <summary>
	///     Compiles <paramref name="source"/> into <paramref name="directory"/> as the assembly
	///     <paramref name="name"/> with its documentation file, against the reference assemblies of the SDK the harness runs
	///     on: a library compiled against the runtime's own assemblies would name types the
	///     projects that reference it cannot resolve. Returns why it could not, or
	///     <see langword="null"/>.
	/// </summary>
	static string? BuildLibrary(string directory, string name, string source)
	{
		// <dotnet>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll → <dotnet>/packs/Microsoft.NETCore.App.Ref/<version>/ref/net10.0
		var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
		var dotnet  = runtime is null ? null : Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
		var packs   = dotnet is null ? null : Path.Combine(dotnet, "packs", "Microsoft.NETCore.App.Ref");
		
		var reference = packs is null || !Directory.Exists(packs) ? null : Directory.EnumerateDirectories(packs)
			.Select(version => Path.Combine(version, "ref", "net10.0"))
			.Where(Directory.Exists)
			.OrderDescending(StringComparer.Ordinal)
			.FirstOrDefault();
		
		if(reference is null)
			
			return $"no net10.0 reference assemblies under {packs ?? "the runtime's directory"}";
		
		var compilation = CSharpCompilation.Create(
			name,
			[CSharpSyntaxTree.ParseText("[assembly: System.Reflection.AssemblyVersion(\"2.0.0.0\")]\n" + source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse))],
			Directory.EnumerateFiles(reference, "*.dll").Select(file => MetadataReference.CreateFromFile(file)),
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
		
		Directory.CreateDirectory(directory);
		
		using var assembly      = File.Create(Path.Combine(directory, name + ".dll"));
		using var documentation = File.Create(Path.Combine(directory, name + ".xml"));
		
		var emitted = compilation.Emit(assembly, xmlDocumentationStream: documentation);
		
		return emitted.Success ? null : "the library did not compile: " + string.Join("; ", emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(3));
	}
}
