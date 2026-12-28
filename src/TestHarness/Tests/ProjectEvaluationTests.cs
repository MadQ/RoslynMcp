using System.Text.Json.Nodes;

/// <summary>
///     Covers the evaluated view of a project (#244). <c>roslyn_get_project_info</c> read the project
///     file's XML alone: a version set in <c>Directory.Build.props</c> was null, a conditional element
///     was taken or left by its place in the file, and no property could be asked for by name. The
///     tool now has MSBuild evaluate the project (<c>dotnet msbuild -getProperty</c>) and looks for
///     the elements that set a property in the files a person edits.
///     <para>
///         The fixture has a value in each place the answer must reach: a version prefix in
///         <c>Directory.Build.props</c>, a property the project file sets twice (once under a
///         condition on the configuration), and one set in an imported file from another property,
///         whose text therefore says nothing about its value.
///     </para>
///     <para>
///         Items are evaluated by the same run (#538): the fixture declares an item kind of its own
///         with metadata, one item of it under a condition on the configuration, one that only a
///         target adds, and items and a property that read an environment variable of the server,
///         in metadata, as the whole Include (which MSBuild splits at ';') and under a property that
///         a file sets only where the variable is empty. A second
///         fixture pins its packages centrally, where an evaluated reference has no version.
///     </para>
/// </summary>
static class ProjectEvaluationTests
{
	internal static async Task<TestGroup> BuildAsync(TestContext ctx, string logDir, string logGlob)
	{
		// More items of one kind than an answer lists.
		var many = string.Join(';', Enumerable.Range(1, 105).Select(number => $"m{number}"));
		
		var fx = TestFixtures.NewMsBuildProject("Evaluated", extraProjectXml: $"""
			<PropertyGroup><Flavor>plain</Flavor></PropertyGroup>
			<PropertyGroup Condition="'$(Configuration)' == 'Release'"><Flavor>fast</Flavor></PropertyGroup>
			<Import Project="extra.props" />
			<Choose><When Condition="'$(Flavor)' != ''"><PropertyGroup><Chosen>yes</Chosen></PropertyGroup></When></Choose>
			<Target Name="NeverRun"><PropertyGroup><Chosen>in-target</Chosen></PropertyGroup><ItemGroup><Probe538 Include="from-target" /></ItemGroup></Target>
			<ItemGroup>
			  <Probe538 Include="one;two" Kind="plain" />
			  <Probe538 Include="fast-only" Condition="'$(Configuration)' == 'Release'" />
			  <Leaky538 Include="leak" Held="x$(PATH)" Open="said" />
			  <Leaky538 Include="$(PATH)" />
			  <Many538 Include="{many}" />
			</ItemGroup>
			<PropertyGroup>
			  <PATH Condition="'$(PATH)' == ''">none</PATH>
			  <Indirect538>y$(PATH)</Indirect538>
			</PropertyGroup>
			""");
		
		fx.Write("Probe.cs", "class Probe { }\n");
		fx.Write("Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <VersionPrefix>3.2.1</VersionPrefix>\n  </PropertyGroup>\n</Project>\n");
		fx.Write("extra.props", "<Project>\n  <PropertyGroup>\n    <FromImport>$(Flavor)-x</FromImport>\n  </PropertyGroup>\n</Project>\n");
		
		// A project MSBuild cannot evaluate: its import is not there. The workspace still loads it.
		var broken = TestFixtures.NewMsBuildProject("EvaluatedBroken", extraProjectXml: """<Import Project="not-there.props" />""");
		
		broken.Write("Probe.cs", "class Probe { }\n");
		
		// Packages pinned centrally: one reference takes the pin, one overrides it. The packages
		// do not exist and nothing restores them: an evaluation reads the files alone.
		var central = TestFixtures.NewMsBuildProject("EvaluatedCentral", extraProjectXml: """
			<ItemGroup>
			  <PackageReference Include="Fixture538.Pinned" PrivateAssets="all" />
			  <PackageReference Include="Fixture538.Overridden" VersionOverride="9.9.9" />
			</ItemGroup>
			""");
		
		central.Write("Probe.cs", "class Probe { }\n");
		central.Write("Directory.Packages.props", "<Project>\n  <PropertyGroup>\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageVersion Include=\"Fixture538.Pinned\" Version=\"1.2.3\" />\n    <PackageVersion Include=\"Fixture538.Overridden\" Version=\"4.5.6\" />\n  </ItemGroup>\n</Project>\n");
		
		// A variable of the server read and then cut by a property function a step away: what
		// comes of it is not the variable's value, so it cannot be found by that value. The version
		// is computed from the variable too (its length, so that it stays a version the project
		// loads with), which a call that asks for nothing else must not give.
		var computed = TestFixtures.NewMsBuildProject("EvaluatedComputed", extraProjectXml: """
			<PropertyGroup>
			  <Step538>$(PATH)</Step538>
			  <Cut538>$(Step538.Substring(1))</Cut538>
			  <Plain538>literal</Plain538>
			  <Version>1.0.$(PATH.Length)</Version>
			</PropertyGroup>
			<ItemGroup><Cut538Item Include="x" Value="$(Cut538)" /></ItemGroup>
			""");
		
		computed.Write("Probe.cs", "class Probe { }\n");
		
		// The same a character at a time, by an indexer and nothing else that computes: each value
		// is one character of the variable, which no comparison with its value finds.
		var indexed = TestFixtures.NewMsBuildProject("EvaluatedIndexed", extraProjectXml: """
			<PropertyGroup>
			  <Step538>$(PATH)</Step538>
			  <First538>$(Step538[0])</First538>
			</PropertyGroup>
			""");
		
		indexed.Write("Probe.cs", "class Probe { }\n");
		
		// A version MSBuild rejects, built from a variable of the server that is no path (#681):
		// the load fails on the project, and MSBuild's message quotes the version it could not use.
		var rejected = TestFixtures.NewMsBuildProject("EvaluatedRejected", extraProjectXml: $"""
			<PropertyGroup><Version>1.0-$({TestFixtures.ProbeVariable})</Version></PropertyGroup>
			""");
		
		rejected.Write("Probe.cs", "class Probe { }\n");
		
		// The same failure without a variable at first: the test that uses it puts the variable in
		// after the warnings were first handed out.
		var late = TestFixtures.NewMsBuildProject("EvaluatedLate", extraProjectXml: """
			<PropertyGroup><Version>1.0-not a version</Version></PropertyGroup>
			""");
		
		late.Write("Probe.cs", "class Probe { }\n");
		
		// A condition MSBuild cannot compare, read from the same variable: its error quotes the
		// condition as evaluated, and the variable is read nowhere but in the condition.
		var compared = TestFixtures.NewMsBuildProject("EvaluatedCompared", extraProjectXml: $"""
			<PropertyGroup Condition="$({TestFixtures.ProbeVariable}) &gt; 1"><Never538>x</Never538></PropertyGroup>
			""");
		
		compared.Write("Probe.cs", "class Probe { }\n");
		
		var adhoc = TestFixtures.NewAdhocDir("EvaluatedAdhoc");
		
		File.WriteAllText(Path.Combine(adhoc.Dir, "Loose.cs"), "class Loose { }\n");
		
		await fx.WarmAsync(ctx);
		
		Task<JsonNode?> Info(object args) => ctx.CallToolJsonAsync("roslyn_get_project_info", args);
		
		static JsonNode? Property(JsonNode? answer, string name) =>
			(answer?["properties"] as JsonArray)?.FirstOrDefault(property => property?["name"]?.GetValue<string>() == name);
		
		static JsonNode? Kind(JsonNode? answer, string type) =>
			(answer?["evaluated_items"] as JsonArray)?.FirstOrDefault(kind => kind?["item_type"]?.GetValue<string>() == type);
		
		static JsonNode? Item(JsonNode? kind, string include) =>
			(kind?["items"] as JsonArray)?.FirstOrDefault(item => item?["include"]?.GetValue<string>() == include);
		
		static (bool, string) Verdict(bool pass, JsonNode? answer) => pass ? (true, "PASS") : (false, $"FAIL  ({answer?.ToJsonString() ?? "null"})");
		
		var tests = new List<TestCase> {
			
			// The version is nowhere in the project file: only an evaluation finds the prefix that
			// Directory.Build.props sets. The fixed fields beside it are the loaded project's.
			new("project evaluation: version is the evaluated one, also when Directory.Build.props sets it", async () =>
			{
				var info       = await Info(new { projectPath = fx.Csproj });
				var frameworks = info?["target_frameworks"] is JsonArray array ? array.Select(item => item?.GetValue<string>()).ToArray() : [];
				
				return Verdict(info?["version"]?.GetValue<string>() == "3.2.1"
					&& info["_caution"] is null
					&& info["evaluation_unavailable"] is null
					&& info["properties"] is null
					&& frameworks.Length == 1 && frameworks[0]?.StartsWith("net", StringComparison.Ordinal) == true, info);
			}),
			
			// Values as a build has them, and where they are set. Flavor has two elements: the one
			// without a condition is the value, the one for Release is not. FromImport is set from
			// another property, so its text does not say whether it is the value. A property that
			// is not set has an empty value and no place.
			new("project evaluation: properties come with their value and the elements that set them", async () =>
			{
				var info     = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor", "FromImport", "VersionPrefix", "NoSuchProperty_244", "Chosen" } });
				
				// A group inside a Choose is evaluated and is a place; one inside a target is neither.
				var chosen   = Property(info, "Chosen");
				var flavor   = Property(info, "Flavor");
				var imported = Property(info, "FromImport");
				var prefix   = Property(info, "VersionPrefix");
				var none     = Property(info, "NoSuchProperty_244");
				
				var flavorSet = flavor?["set_in"] as JsonArray ?? [];
				var plain     = flavorSet.FirstOrDefault(source => source?["text"]?.GetValue<string>() == "plain");
				var fast      = flavorSet.FirstOrDefault(source => source?["text"]?.GetValue<string>() == "fast");
				
				return Verdict(flavor?["value"]?.GetValue<string>() == "plain"
					&& flavorSet.Count == 2
					&& plain?["is_value"]?.GetValue<bool>() == true && plain["condition"] is null && plain["line"]?.GetValue<int>() > 0
					&& fast?["is_value"]?.GetValue<bool>() == false && fast["condition"]?.GetValue<string>().Contains("Release", StringComparison.Ordinal) == true
					&& plain["file"]?.GetValue<string>() == Path.GetFileName(fx.Csproj)
					&& imported?["value"]?.GetValue<string>() == "plain-x"
					&& imported["set_in"]?[0]?["file"]?.GetValue<string>() == "extra.props"
					&& imported["set_in"]?[0]?["line"]?.GetValue<int>() == 3
					&& imported["set_in"]?[0]?["is_value"] is null
					&& prefix?["set_in"]?[0]?["file"]?.GetValue<string>() == "Directory.Build.props"
					&& prefix["set_in"]?[0]?["line"]?.GetValue<int>() == 3
					&& prefix["set_in"]?[0]?["is_value"]?.GetValue<bool>() == true
					&& none?["value"]?.GetValue<string>() == "" && none["set_in"] is null
					&& chosen?["value"]?.GetValue<string>() == "yes"
					&& chosen["set_in"] is JsonArray { Count: 1 } chosenIn && chosenIn[0]?["text"]?.GetValue<string>() == "yes"
					&& chosenIn[0]?["condition"]?.GetValue<string>().Contains("$(Flavor)", StringComparison.Ordinal) == true
					&& info?["evaluated_for"] is null, info);
			}),
			
			// A value can depend on the configuration: asked for Release, the conditional element wins,
			// and the answer says what it was evaluated for.
			new("project evaluation: a configuration is evaluated for when given", async () =>
			{
				var info   = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor" }, configuration = "Release" });
				var flavor = Property(info, "Flavor");
				var fast   = (flavor?["set_in"] as JsonArray)?.FirstOrDefault(source => source?["text"]?.GetValue<string>() == "fast");
				
				return Verdict(flavor?["value"]?.GetValue<string>() == "fast"
					&& fast?["is_value"]?.GetValue<bool>() == true
					&& info?["evaluated_for"]?["configuration"]?.GetValue<string>() == "Release", info);
			}),
			
			// What reaches MSBuild's command line is a name or a plain value: a ';' would set a second
			// property, and is refused before anything runs.
			new("project evaluation: a property name or configuration that is none is refused", async () =>
			{
				var name   = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor;OutDir" } });
				var config = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor" }, configuration = "Debug;OutDir=x" });
				var inside = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor" }, configuration = "Rel\nease" });
				
				// White space around a value is not part of it: 'Release' with a line break behind it is
				// Release, where it used to pass the check and reach MSBuild as another configuration.
				var padded = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor" }, configuration = "Release\n" });
				
				return Verdict(name?["error"]?.GetValue<string>().Contains("not an MSBuild property name", StringComparison.Ordinal) == true
					&& config?["error"]?.GetValue<string>().Contains("not a configuration name", StringComparison.Ordinal) == true
					&& inside?["error"]?.GetValue<string>().Contains("not a configuration name", StringComparison.Ordinal) == true
					&& Property(padded, "Flavor")?["value"]?.GetValue<string>() == "fast"
					&& padded?["evaluated_for"]?["configuration"]?.GetValue<string>() == "Release", new JsonArray(name?.DeepClone(), config?.DeepClone(), inside?.DeepClone(), padded?.DeepClone()));
			}),
			
			// MSBuild hands out every environment variable as a property, and the server's environment
			// is not the project's: a variable no project file sets is named as withheld, its value not
			// given. Asked for in lower case: MSBuild does not tell the cases of a property name apart,
			// and where the environment does (Linux, macOS) a lookup by the name as asked missed it.
			// A target framework is evaluated for like a configuration.
			new("project evaluation: an environment variable is withheld, and a target framework is evaluated for", async () =>
			{
				var info      = await Info(new { projectPath = fx.Csproj, properties = new[] { "path", "TargetFramework" }, targetFramework = "net10.0" });
				var path      = Property(info, "path");
				var framework = Property(info, "TargetFramework");
				
				return Verdict(path?["value"]?.GetValue<string>() == ""
					&& path["withheld"]?.GetValue<string>().Contains("environment variable", StringComparison.Ordinal) == true
					&& info?.ToJsonString().Contains(Environment.GetEnvironmentVariable("PATH") is { Length: > 20 } value ? System.Text.Json.JsonSerializer.Serialize(value)[1..^1] : "\u0000never", StringComparison.Ordinal) == false
					&& framework?["value"]?.GetValue<string>() == "net10.0"
					&& info?["evaluated_for"]?["target_framework"]?.GetValue<string>() == "net10.0", info);
			}),
			
			// Items as a build starts with them (#538). The fixture's own kind has the two items of one
			// Include with the metadata written on it, and names the project file as their place; the
			// item under a Release condition and the one a target adds are not there. Probe.cs is a
			// Compile item no file declares: the SDK's glob makes it, so its place is a file outside
			// the workspace, named and not given as a path. The path parts MSBuild derives for every
			// item (FullPath, Filename) are not metadata of the answer. A kind nobody declares is there
			// with none, and properties asked in the same call are answered beside the items.
			new("project evaluation: items come evaluated, with their own metadata and the file that declared them", async () =>
			{
				var info    = await Info(new { projectPath = fx.Csproj, properties = new[] { "Flavor" }, evaluatedItems = new[] { "Probe538", "Compile:Probe.*", "NoSuchItem_538" } });
				var probe   = Kind(info, "Probe538");
				var compile = Kind(info, "Compile");
				var none    = Kind(info, "NoSuchItem_538");
				var one     = Item(probe, "one");
				var source  = Item(compile, "Probe.cs");
				
				return Verdict(probe?["total"]?.GetValue<int>() == 2
					&& one?["metadata"]?["Kind"]?.GetValue<string>() == "plain"
					&& one["metadata"] is JsonObject { Count: 1 }
					&& one["defined_in"]?.GetValue<string>() == Path.GetFileName(fx.Csproj)
					&& Item(probe, "two") is not null
					&& compile?["total"]?.GetValue<int>() == 1
					&& source?["metadata"] is null
					&& source?["defined_in"]?.GetValue<string>() is { } sdk && sdk.EndsWith("(outside the workspace)", StringComparison.Ordinal) && !Path.IsPathRooted(sdk)
					&& none?["total"]?.GetValue<int>() == 0 && none["items"] is JsonArray { Count: 0 }
					&& Property(info, "Flavor")?["value"]?.GetValue<string>() == "plain", info);
			}),
			
			// An item can depend on the configuration as a property can: asked for Release, the
			// conditional item is there. Two entries of one kind are one kind, with the items of either
			// pattern. What reaches MSBuild's command line is a name: an item type that is none is
			// refused before anything runs, and a solution is refused as it is for a property.
			new("project evaluation: items are evaluated for a configuration, and an item type that is none is refused", async () =>
			{
				var release  = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Probe538:fast-*", "probe538:t?o" }, configuration = "Release" });
				var bad      = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Probe538;Compile" } });
				var both     = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Probe538" }, items = new[] { "Probe538" } });
				var probe    = Kind(release, "Probe538");
				
				return Verdict(release?["evaluated_items"] is JsonArray { Count: 1 }
					&& probe?["total"]?.GetValue<int>() == 2
					&& Item(probe, "fast-only") is not null && Item(probe, "two") is not null
					&& release["evaluated_for"]?["configuration"]?.GetValue<string>() == "Release"
					&& bad?["error"]?.GetValue<string>().Contains("not an MSBuild item type", StringComparison.Ordinal) == true
					&& both?["error"]?.GetValue<string>().Contains("answered alone", StringComparison.Ordinal) == true, new JsonArray(release?.DeepClone(), bad?.DeepClone(), both?.DeepClone()));
			}),
			
			// An item has no name to compare with the environment, so the rule goes by what the files
			// read: the fixture puts $(PATH) into a metadata value, which no file sets, and that value
			// is not given, while the metadata beside it is. Nothing of the variable is in the answer.
			new("project evaluation: an item's value that holds an environment variable the files read is withheld", async () =>
			{
				if(Environment.GetEnvironmentVariable("PATH") is not { Length: > 20 } path)
					
					return Skip.SetupUnavailable("this process has no PATH to look for in the answer");
				
				// The same variable as a whole Include: MSBuild splits a list at ';' into one item a
				// part, none of which holds the whole value, so each part is looked for as well. The
				// file's own <PATH> element, set only where the variable is empty, exempts nothing:
				// the environment's value is what was read. And a property that reads the variable is
				// the variable under another name.
				var info   = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Leaky538" }, properties = new[] { "Indirect538" } });
				var leaky  = Kind(info, "Leaky538");
				var leak   = Item(leaky, "leak");
				var others = (leaky?["items"] as JsonArray ?? []).Where(item => item?["include"]?.GetValue<string>() != "leak").ToArray();
				var json   = info?.ToJsonString() ?? "";
				
				static string InJson(string text) => System.Text.Json.JsonSerializer.Serialize(text)[1..^1];
				
				var said = json.Contains(InJson(path), StringComparison.Ordinal)
					|| path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(part => part.Length >= 6 && json.Contains(InJson(part), StringComparison.Ordinal));
				
				return Verdict(leak?["metadata"]?["Held"]?.GetValue<string>() == ""
					&& leak["metadata"]?["Open"]?.GetValue<string>() == "said"
					&& leak["withheld"]?.GetValue<string>().Contains("environment variable", StringComparison.Ordinal) == true
					&& others.Length > 0
					&& others.All(item => item?["include"]?.GetValue<string>() == "" && item["withheld"] is not null)
					&& Property(info, "Indirect538")?["value"]?.GetValue<string>() == ""
					&& Property(info, "Indirect538")?["withheld"]?.GetValue<string>().Contains("project files read", StringComparison.Ordinal) == true
					&& !said, info);
			}),
			
			// Whether a pattern matched an include would say what the include holds, a character a
			// call: a pattern is not matched against a withheld include at all. Such items are left
			// out and not counted, whatever the pattern, and the answer says how many.
			new("project evaluation: a pattern is not matched against a withheld include", async () =>
			{
				var every = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Leaky538:*" } });
				var none  = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Leaky538:zzz-no-such-*" } });
				
				return Verdict(Kind(every, "Leaky538")?["total"]?.GetValue<int>() == 1
					&& Item(Kind(every, "Leaky538"), "leak") is not null
					&& every?["_caution"]?.GetValue<string>().Contains("left out and not counted", StringComparison.Ordinal) == true
					&& Kind(none, "Leaky538")?["total"]?.GetValue<int>() == 0
					&& none?["_caution"]?.GetValue<string>() == every["_caution"]?.GetValue<string>(), new JsonArray(every?.DeepClone(), none?.DeepClone()));
			}),
			
			// Where the files read a variable and also compute values, which value came of the
			// variable is not in the text: every value an element computes is withheld, and every
			// value of an item the project's own files declare, while a property written as a literal
			// is given. The version is computed from the variable, and is withheld in a call that
			// asks for nothing else: the files are read for it too.
			new("project evaluation: a value computed from an environment variable is withheld, and so is such a version", async () =>
			{
				if(Environment.GetEnvironmentVariable("PATH") is not { Length: > 20 } path)
					
					return Skip.SetupUnavailable("this process has no PATH to look for in the answer");
				
				var plain = await Info(new { projectPath = computed.Csproj });
				var info  = await Info(new { projectPath = computed.Csproj, properties = new[] { "Cut538", "Plain538" }, evaluatedItems = new[] { "Cut538Item" } });
				
				if(plain?["error"] is not null)
					
					return Skip.SetupUnavailable($"the workspace does not load a project whose version is no version: {plain.ToJsonString()}");
				
				var item = (Kind(info, "Cut538Item")?["items"] as JsonArray)?.FirstOrDefault();
				var cut  = System.Text.Json.JsonSerializer.Serialize(path[1..])[1..^1];
				
				return Verdict(plain?["version"] is null
					&& plain?["_caution"]?.GetValue<string>().Contains("version is absent", StringComparison.Ordinal) == true
					&& plain.ToJsonString().Contains(cut, StringComparison.Ordinal) == false
					&& Property(info, "Cut538")?["value"]?.GetValue<string>() == ""
					&& Property(info, "Cut538")?["withheld"] is not null
					&& Property(info, "Plain538")?["value"]?.GetValue<string>() == "literal"
					&& item?["metadata"]?["Value"]?.GetValue<string>() == ""
					&& item["withheld"] is not null
					&& info?.ToJsonString().Contains(cut, StringComparison.Ordinal) == false, new JsonArray(plain?.DeepClone(), info?.DeepClone()));
			}),
			
			// An indexer on a property is a function too: $(Step[0]), $(Step[1]), … would read a
			// variable out a character a property. The fixture computes in no other way, so the
			// property is withheld only if the indexer counts as computing.
			new("project evaluation: a character of an environment variable, by an indexer, is withheld", async () =>
			{
				if(Environment.GetEnvironmentVariable("PATH") is not { Length: > 20 })
					
					return Skip.SetupUnavailable("this process has no PATH for the fixture to read");
				
				var info = await Info(new { projectPath = indexed.Csproj, properties = new[] { "First538" } });
				
				return Verdict(Property(info, "First538")?["value"]?.GetValue<string>() == ""
					&& Property(info, "First538")?["withheld"] is not null, info);
			}),
			
			// load_warnings is MSBuild's own text for a project it failed on, and it quotes what it
			// could not use: here a version that holds a variable of the server. The warning must
			// still be there, since it says why the project is unhealthy, with the variable's value
			// taken out; and the value must be nowhere else in the answer either (the version is
			// withheld by the rule for values). A test that found no warning would prove nothing, so
			// the marker in a warning is asked for, not only the value's absence.
			new("project evaluation: a load warning does not quote an environment variable the project reads", async () =>
			{
				var info     = await Info(new { projectPath = rejected.Csproj });
				var warnings = (info?["load_warnings"] as JsonArray ?? []).Select(warning => warning?.GetValue<string>() ?? "").ToArray();
				
				return Verdict(warnings.Any(warning => warning.Contains("environment variable of the server, withheld", StringComparison.Ordinal))
					&& info?.ToJsonString().Contains(TestFixtures.ProbeValue, StringComparison.Ordinal) == false, info);
			}),
			
			// The values taken out are those the project files read when the warnings are handed
			// out, not when they first were: here the first answer has a warning with no variable
			// in it, and the project file is then edited to read one. The reload that follows fails
			// the same way, whether its workspace is kept or not, and its warning must come without
			// the value. Asked until the new warning is there, since the edit reaches the workspace
			// through the watcher; the value must be in none of the answers on the way.
			new("project evaluation: a variable read after the first load warning is taken out of the next", async () =>
			{
				var first = await Info(new { projectPath = late.Csproj });
				
				if(first?["load_warnings"] is not JsonArray { Count: > 0 })
					
					return Verdict(false, first);
				
				File.WriteAllText(late.Csproj!, File.ReadAllText(late.Csproj!).Replace("1.0-not a version", $"1.0-$({TestFixtures.ProbeVariable})", StringComparison.Ordinal));
				
				JsonNode? info = null;
				
				for(var attempt = 0; attempt < 60; attempt++) {
					
					await Task.Delay(500);
					
					info = await Info(new { projectPath = late.Csproj });
					
					var json = info?.ToJsonString() ?? "";
					
					if(json.Contains(TestFixtures.ProbeValue, StringComparison.Ordinal))
						
						return Verdict(false, info);
					
					if(json.Contains("environment variable of the server, withheld", StringComparison.Ordinal) && !json.Contains("not a version", StringComparison.Ordinal))
						
						return Verdict(true, info);
				}
				
				return Verdict(false, info);
			}),
			
			// A condition is no value, and the rule for items and properties leaves it out; but a
			// condition MSBuild cannot compare is quoted in its error as it evaluated, with the
			// variable's value in it. For a message, a variable read in a condition counts as read.
			new("project evaluation: a load warning does not quote a variable read in a condition", async () =>
			{
				var info = await Info(new { projectPath = compared.Csproj });
				var json = info?.ToJsonString() ?? "";
				
				return Verdict(json.Contains("environment variable of the server, withheld", StringComparison.Ordinal)
					&& !json.Contains(TestFixtures.ProbeValue, StringComparison.Ordinal), info);
			}),
			
			// A kind can have thousands of items (Compile): the first hundred are listed, the total
			// counts all, and the answer says how to narrow.
			new("project evaluation: the items of a kind are capped, with the total", async () =>
			{
				var info = await Info(new { projectPath = fx.Csproj, evaluatedItems = new[] { "Many538" } });
				var kind = Kind(info, "Many538");
				
				return Verdict(kind?["total"]?.GetValue<int>() == 105
					&& kind["items"] is JsonArray { Count: 100 }
					&& info?["_caution"]?.GetValue<string>().Contains("the first 100 of 105", StringComparison.Ordinal) == true, info?["_caution"]);
			}),
			
			// Under central package management NuGet gives a reference its version at restore, so the
			// evaluated item has none: the answer names the pin and the file it is in. A reference that
			// overrides its pin says so in its own metadata and is given no pin beside it.
			new("project evaluation: a centrally pinned package reference comes with its pin", async () =>
			{
				var info       = await Info(new { projectPath = central.Csproj, evaluatedItems = new[] { "PackageReference:Fixture538.*" } });
				var packages   = Kind(info, "PackageReference");
				var pinned     = Item(packages, "Fixture538.Pinned");
				var overridden = Item(packages, "Fixture538.Overridden");
				
				return Verdict(packages?["total"]?.GetValue<int>() == 2
					&& pinned?["central_version"]?.GetValue<string>() == "1.2.3"
					&& pinned["central_version_in"]?.GetValue<string>() == "Directory.Packages.props"
					&& pinned["metadata"]?["PrivateAssets"]?.GetValue<string>() == "all"
					&& pinned["metadata"]?["Version"] is null
					&& overridden?["metadata"]?["VersionOverride"]?.GetValue<string>() == "9.9.9"
					&& overridden["central_version"] is null
					// Asked for behind the caller's back to tell the pins: not the caller's to be answered.
					&& info?["properties"] is null && info?["evaluated_items"] is JsonArray { Count: 1 }, info);
			}),
			
			// A second call that asks for nothing is answered from the version kept, with the same
			// answer; and a project MSBuild cannot evaluate says why, with what the file writes.
			new("project evaluation: the version is kept between calls, and a failed evaluation says why", async () =>
			{
				var first  = await Info(new { projectPath = fx.Csproj });
				var second = await Info(new { projectPath = fx.Csproj });
				var failed = await Info(new { projectPath = broken.Csproj });
				
				if(failed?["error"] is not null)
					
					return Skip.SetupUnavailable($"the workspace does not load a project whose import is missing: {failed.ToJsonString()}");
				
				// That the second call did not evaluate is in the log alone: its answer is the same.
				if(!ServerLog.TryRead(logDir, logGlob, 1, out var lines, out var failure))
					
					return (false, $"FAIL  ({failure})");
				
				if(!lines.Any(line => line.Contains("EvaluatedFixture; version as last evaluated", StringComparison.Ordinal)))
					
					return (false, "FAIL  (no call was answered from the version kept: the log has no 'version as last evaluated' entry)");
				
				return Verdict(first?["version"]?.GetValue<string>() == "3.2.1"
					&& second?["version"]?.GetValue<string>() == "3.2.1"
					&& second["evaluation_unavailable"] is null
					&& failed?["evaluation_unavailable"]?.GetValue<string>().Contains("not-there.props", StringComparison.Ordinal) == true
					&& failed["version"] is null
					&& failed["_caution"]?.GetValue<string>().Contains("could not be evaluated", StringComparison.Ordinal) == true, new JsonArray(first?.DeepClone(), second?.DeepClone(), failed?.DeepClone()));
			}),
			
			// What cannot be evaluated is said, not left out: a directory of source files has no project
			// file, and a solution is several projects, of which one has to be named.
			new("project evaluation: a workspace without a project file, and a solution, say why nothing is evaluated", async () =>
			{
				var loose    = await Info(new { projectPath = adhoc.Dir, properties = new[] { "Version" } });
				var solution = await Info(new { properties = new[] { "Version" } });
				
				// The harness server's default workspace is this repository's solution; where it is
				// not, the call names one project and there is nothing to check.
				var solutionSaid = solution?["error"]?.GetValue<string>().Contains("one project", StringComparison.Ordinal) == true
					&& solution["hint"]?.GetValue<string>().Contains(".csproj", StringComparison.Ordinal) == true
					|| solution?["properties"] is not null;
				
				return Verdict(loose?["evaluation_unavailable"]?.GetValue<string>().Contains("no project file", StringComparison.Ordinal) == true
					&& loose["properties"] is null
					&& solutionSaid, new JsonArray(loose?.DeepClone(), solution?.DeepClone()));
			}),
		};
		
		return new TestGroup($"Project Evaluation ({tests.Count} tests)", tests, Teardown: () => {
			
			fx.Dispose();
			broken.Dispose();
			central.Dispose();
			computed.Dispose();
			indexed.Dispose();
			rejected.Dispose();
			late.Dispose();
			compared.Dispose();
			adhoc.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
