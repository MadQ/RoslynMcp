using System.Text;
using System.Text.Json.Nodes;

/// <summary>
///     <c>roslyn_edit_project</c> and the <c>items</c> of <c>roslyn_get_project_info</c> (#527):
///     a property or an item of a project changed by its name. An agent that bumped a package
///     edited three files with <c>sed</c>, since no tool knew which file pins a version.
///     <para>
///         What is pinned is mostly the file after the edit, byte for byte: the tool's promise
///         is that the one element changes and nothing else does, and a tool that wrote the XML
///         back from a document would pass every check of the answer while it requoted the
///         attributes and moved the comments. So the first fixture is written to be easy to
///         damage: CRLF line breaks, tabs, a comment, attributes in single quotes, blanks inside
///         a start tag, metadata as a child element. Each test starts from that text and
///         compares the whole file with the one replacement expected.
///     </para>
///     <para>
///         Beside that: several elements that could be meant are an error with candidates and
///         no write, and a condition picks one though it is spelled with other spacing and case;
///         an item no file declares is refused with the way to remove it; and with central
///         package management over a solution of two projects, a version is changed where it is
///         pinned (the props file, and a project's <c>VersionOverride</c>), and a new package is
///         written to both files. The second fixture has LF line breaks and two spaces, so
///         that what an added element looks like is read off the file and not assumed.
///     </para>
///     <para>
///         The packages do not exist and nothing is restored: the tool reads text, and the
///         projects load without their references, which no check here depends on.
///     </para>
/// </summary>
static class EditProjectTests
{
	static string Lines(string eol, params string[] lines) => string.Join(eol, lines) + eol;
	
	static readonly string Plain = Lines("\r\n",
		"<Project Sdk=\"Microsoft.NET.Sdk\">",
		"",
		"\t<!-- kept: a comment with  two spaces -->",
		"\t<PropertyGroup>",
		"\t\t<TargetFramework>net10.0</TargetFramework>",
		"\t\t<LangVersion>12</LangVersion>",
		"\t\t<Nullable   >enable</Nullable>",
		"\t</PropertyGroup>",
		"",
		"\t<PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\">",
		"\t\t<DefineConstants>A</DefineConstants>",
		"\t</PropertyGroup>",
		"\t<PropertyGroup Condition=\"'$(Configuration)' == 'Release'\">",
		"\t\t<DefineConstants>B</DefineConstants>",
		"\t</PropertyGroup>",
		"",
		"\t<ItemGroup>",
		"\t\t<PackageReference Include='Fake.One' Version='1.0.0' />",
		"\t\t<PackageReference Include=\"Fake.Two\">",
		"\t\t\t<Version>2.0.0</Version>",
		"\t\t\t<PrivateAssets>all</PrivateAssets>",
		"\t\t</PackageReference>",
		"\t</ItemGroup>",
		"",
		"\t<ItemGroup>",
		"\t\t<InternalsVisibleTo Include=\"Friend\" />",
		"\t</ItemGroup>",
		"</Project>");
	
	static readonly string Pins = Lines("\n",
		"<Project>",
		"  <PropertyGroup>",
		"    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>",
		"  </PropertyGroup>",
		"  <ItemGroup>",
		"    <PackageVersion Include=\"Fake.Lib\" Version=\"1.0.0\" />",
		"  </ItemGroup>",
		"</Project>");
	
	static string Member(string reference) => Lines("\n",
		"<Project Sdk=\"Microsoft.NET.Sdk\">",
		"  <PropertyGroup>",
		"    <TargetFramework>net10.0</TargetFramework>",
		"  </PropertyGroup>",
		"  <ItemGroup>",
		$"    {reference}",
		"  </ItemGroup>",
		"</Project>");
	
	internal static TestGroup Build(TestContext ctx)
	{
		var plain   = TestFixtures.NewMsBuildProject("EditProject");
		var central = TestFixtures.NewMsBuildProject("EditProjectCentral");
		
		var csproj = plain.Csproj!;
		
		File.WriteAllText(csproj, Plain);
		plain.Write("Probe.cs", "static class Probe527 { }\n");
		
		var memberA = Member("<PackageReference Include=\"Fake.Lib\" />");
		var memberB = Member("<PackageReference Include=\"Fake.Lib\" VersionOverride=\"0.9.0\" />");
		
		var pins = central.Write("Directory.Packages.props", Pins);
		var a    = central.Write("A/A.csproj", memberA);
		var b    = central.Write("B/B.csproj", memberB);
		var all  = central.Write("All.slnx", "<Solution>\n  <Project Path=\"A/A.csproj\" />\n  <Project Path=\"B/B.csproj\" />\n</Solution>\n");
		
		central.Write("A/A.cs", "static class A527 { }\n");
		central.Write("B/B.cs", "static class B527 { }\n");
		
		static (bool, string) Verdict(bool pass, JsonNode? answer, string? more = null) => pass
			? (true, "PASS")
			: (false, $"FAIL  ({answer?.ToJsonString() ?? "null"}{(more is null ? "" : $"; {more}")})");
		
		static string Text(JsonNode? node, string name) => node?[name]?.GetValue<string>() ?? "";
		
		// The file is exactly the text expected: its bytes, so that a byte order mark the tool
		// added, or a line break it changed, fails too.
		static bool Holds(string path, string expected) => File.ReadAllBytes(path).AsSpan().SequenceEqual(new UTF8Encoding(false).GetBytes(expected));
		
		static string Shown(string path) => File.ReadAllText(path).Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
		
		// One replacement in the fixture's text, which has to be there: an expectation that
		// replaced nothing would compare the file with itself.
		static string With(string text, string old, string @new) => text.Contains(old, StringComparison.Ordinal)
			? text.Replace(old, @new, StringComparison.Ordinal)
			: throw new InvalidOperationException($"The fixture does not hold '{old}'.");
		
		Task<JsonNode?> Edit(object arguments) => ctx.CallToolJsonAsync("roslyn_edit_project", arguments);
		
		var tests = new List<TestCase> {
			
			new("edit project: a property's value changes and nothing else in the file does; the backup token puts it back", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var answer = await Edit(new { action = "set_property", name = "LangVersion", value = "13", projectPath = csproj });
				var change = answer?["changes"]?[0];
				var token  = Text(answer?["files"]?[0], "backup_token");
				
				if(!(answer?["applied"]?.GetValue<bool>() == true && change?["line"]?.GetValue<int>() == 6 && Text(change, "change").Contains("'12'") && token.Length > 0
					&& Holds(csproj, With(Plain, "<LangVersion>12<", "<LangVersion>13<"))))
					
					return Verdict(false, answer, Shown(csproj));
				
				var undone = await ctx.CallToolJsonAsync("roslyn_local_history", new { action = "apply", token, projectPath = csproj });
				
				return Verdict(Holds(csproj, Plain), undone, Shown(csproj));
			}),
			
			new("edit project: a property set under two conditions is an error with both, and a condition picks one", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var refused = await Edit(new { action = "set_property", name = "DefineConstants", value = "X", projectPath = csproj });
				
				if(!(refused?["error"] is not null && refused?["candidates"]?.AsArray() is { Count: 2 } candidates
					&& Text(candidates[0], "condition") == "'$(Configuration)' == 'Debug'" && candidates[0]?["line"]?.GetValue<int>() == 11 && Holds(csproj, Plain)))
					
					return Verdict(false, refused, Shown(csproj));
				
				// Spelled with other spacing and in another case than the file has it.
				var answer = await Edit(new { action = "set_property", name = "DefineConstants", value = "X", condition = "'$(configuration)'=='debug'", projectPath = csproj });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(Plain, "<DefineConstants>A<", "<DefineConstants>X<")), answer, Shown(csproj));
			}),
			
			new("edit project: a property nothing sets goes into the first group without a condition, escaped; under a new condition, into a group of its own", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var added = await Edit(new { action = "set_property", name = "Fresh", value = "a<b", projectPath = csproj });
				var first = With(Plain, "\t\t<Nullable   >enable</Nullable>\r\n", "\t\t<Nullable   >enable</Nullable>\r\n\t\t<Fresh>a&lt;b</Fresh>\r\n");
				
				if(!(added?["applied"]?.GetValue<bool>() == true && Holds(csproj, first)))
					
					return Verdict(false, added, Shown(csproj));
				
				File.WriteAllText(csproj, Plain);
				
				var grouped = await Edit(new { action = "set_property", name = "Fresh", value = "1", condition = "'$(X)' == '1'", projectPath = csproj });
				
				return Verdict(grouped?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(Plain,
					"\t\t<DefineConstants>B</DefineConstants>\r\n\t</PropertyGroup>\r\n",
					"\t\t<DefineConstants>B</DefineConstants>\r\n\t</PropertyGroup>\r\n\r\n\t<PropertyGroup Condition=\"'$(X)' == '1'\">\r\n\t\t<Fresh>1</Fresh>\r\n\t</PropertyGroup>\r\n")), grouped, Shown(csproj));
			}),
			
			new("edit project: of a project file and a props file above it the project's own element is meant and the other is named; filePath picks the other; remove_property takes the line out", async () => {
				
				const string Above = "<Project>\n  <PropertyGroup>\n    <LangVersion>11</LangVersion>\n  </PropertyGroup>\n</Project>\n";
				
				File.WriteAllText(csproj, Plain);
				
				var props = plain.Write("Directory.Build.props", Above);
				
				try {
					
					var own     = await Edit(new { action = "set_property", name = "LangVersion", value = "13", projectPath = csproj });
					var changed = With(Plain, "<LangVersion>12<", "<LangVersion>13<");
					
					if(!(own?["applied"]?.GetValue<bool>() == true && Text(own, "_caution").Contains("Directory.Build.props") && Holds(csproj, changed) && Holds(props, Above)))
						
						return Verdict(false, own, Shown(csproj));
					
					var other = await Edit(new { action = "set_property", name = "LangVersion", value = "10", filePath = "Directory.Build.props", projectPath = csproj });
					
					if(!(other?["applied"]?.GetValue<bool>() == true && Holds(props, With(Above, ">11<", ">10<")) && Holds(csproj, changed)))
						
						return Verdict(false, other, Shown(props));
					
					var removed = await Edit(new { action = "remove_property", name = "LangVersion", projectPath = csproj });
					
					return Verdict(removed?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(changed, "\t\t<LangVersion>13</LangVersion>\r\n", "")), removed, Shown(csproj));
				}
				finally {
					File.Delete(props);
				}
			}),
			
			new("edit project: a dry run answers the change and writes nothing", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var answer = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.One", metadata = new Dictionary<string, string?> { ["Version"] = "1.5.0" }, dryRun = true, projectPath = csproj });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == false && answer?["files"] is null
					&& Text(answer?["changes"]?[0], "change").Contains("'1.0.0'") && Text(answer?["changes"]?[0], "change").Contains("'1.5.0'") && Holds(csproj, Plain), answer, Shown(csproj));
			}),
			
			new("edit project: metadata is changed in the form the item has it, an attribute in its own quotes or a child element; new metadata is an attribute, and null removes", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var one = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.One", metadata = new Dictionary<string, string?> { ["Version"] = "1.5.0", ["ExcludeAssets"] = "runtime" }, projectPath = csproj });
				var two = await Edit(new { action = "set_item", itemType = "PackageReference", include = "fake.two", metadata = new Dictionary<string, string?> { ["Version"] = "2.1.0", ["PrivateAssets"] = null }, projectPath = csproj });
				
				var expected = With(With(Plain,
					"Include='Fake.One' Version='1.0.0' />", "Include='Fake.One' Version='1.5.0' ExcludeAssets=\"runtime\" />"),
					"\t\t\t<Version>2.0.0</Version>\r\n\t\t\t<PrivateAssets>all</PrivateAssets>\r\n", "\t\t\t<Version>2.1.0</Version>\r\n");
				
				return Verdict(one?["applied"]?.GetValue<bool>() == true && two?["applied"]?.GetValue<bool>() == true && Holds(csproj, expected), two, $"{one?.ToJsonString()}; {Shown(csproj)}");
			}),
			
			new("edit project: a new item goes behind the last of its kind, written as the file indents", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				var answer = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.Three", metadata = new Dictionary<string, string?> { ["Version"] = "3.0.0" }, projectPath = csproj });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(Plain,
					"\t\t</PackageReference>\r\n", "\t\t</PackageReference>\r\n\t\t<PackageReference Include=\"Fake.Three\" Version=\"3.0.0\" />\r\n")), answer, Shown(csproj));
			}),
			
			new("edit project: removing a group's only item removes the group; an item no file declares is refused with the way to remove it", async () => {
				
				File.WriteAllText(csproj, Plain);
				
				// Probe.cs is a Compile item by the SDK's glob, which no file writes down.
				var refused = await Edit(new { action = "remove_item", itemType = "Compile", include = "Probe.cs", projectPath = csproj });
				
				if(!(refused?["error"] is not null && Text(refused, "hint").Contains("<Compile Remove=\"Probe.cs\" />") && Holds(csproj, Plain)))
					
					return Verdict(false, refused, Shown(csproj));
				
				var answer = await Edit(new { action = "remove_item", itemType = "InternalsVisibleTo", include = "Friend", projectPath = csproj });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(Plain,
					"\t<ItemGroup>\r\n\t\t<InternalsVisibleTo Include=\"Friend\" />\r\n\t</ItemGroup>\r\n", "")), answer, Shown(csproj));
			}),
			
			new("edit project: a comment beside a group's only item stays with the group; a name MSBuild refuses and metadata named twice are refused; a version pinned once per condition is an error with the pins, and the condition picks one", async () => {
				
				var noted = With(Plain, "\t\t<InternalsVisibleTo Include=\"Friend\" />\r\n", "\t\t<!-- friends -->\r\n\t\t<InternalsVisibleTo Include=\"Friend\" />\r\n");
				
				File.WriteAllText(csproj, noted);
				
				var kept = await Edit(new { action = "remove_item", itemType = "InternalsVisibleTo", include = "Friend", projectPath = csproj });
				
				if(!(kept?["applied"]?.GetValue<bool>() == true && Holds(csproj, With(noted, "\t\t<InternalsVisibleTo Include=\"Friend\" />\r\n", ""))))
					
					return Verdict(false, kept, Shown(csproj));
				
				// Two pins of one package, each under a condition, as a repository has them for a
				// package whose version goes with the target framework.
				const string Central = "<Project>\n  <PropertyGroup>\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n  <ItemGroup>\n"
					+ "    <PackageVersion Include=\"Fake.Zed\" Version=\"8.0.0\" Condition=\"'$(TargetFramework)' == 'net8.0'\" />\n"
					+ "    <PackageVersion Include=\"Fake.Zed\" Version=\"9.0.0\" Condition=\"'$(TargetFramework)' == 'net9.0'\" />\n  </ItemGroup>\n</Project>\n";
				
				var start = With(Plain, "\t\t<PackageReference Include=\"Fake.Two\">", "\t\t<PackageReference Include=\"Fake.Zed\" />\r\n\t\t<PackageReference Include=\"Fake.Two\">");
				
				File.WriteAllText(csproj, start);
				
				var props = plain.Write("Directory.Packages.props", Central);
				
				try {
					
					var dotted = await Edit(new { action = "set_property", name = "Foo.Bar", value = "1", projectPath = csproj });
					var twice  = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.One", metadata = new Dictionary<string, string?> { ["Version"] = "1", ["version"] = "2" }, projectPath = csproj });
					
					if(!(dotted?["error"] is not null && twice?["error"] is not null && Holds(csproj, start)))
						
						return Verdict(false, dotted, twice?.ToJsonString());
					
					var refused = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.Zed", metadata = new Dictionary<string, string?> { ["Version"] = "10.0.0" }, projectPath = csproj });
					
					if(!(refused?["error"] is not null && refused?["candidates"]?.AsArray() is { Count: 2 } && Holds(props, Central) && Holds(csproj, start)))
						
						return Verdict(false, refused, Shown(props));
					
					var picked = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.Zed", metadata = new Dictionary<string, string?> { ["Version"] = "10.0.0" }, condition = "'$(TargetFramework)' == 'net9.0'", projectPath = csproj });
					
					return Verdict(picked?["applied"]?.GetValue<bool>() == true && Holds(props, With(Central, "\"9.0.0\"", "\"10.0.0\"")) && Holds(csproj, start), picked, $"{Shown(props)} | {Shown(csproj)}");
				}
				finally {
					File.Delete(props);
				}
			}),
			
			new("project info: items answers where an item is declared, over every project of a solution and the props file above them", async () => {
				
				var answer = await ctx.CallToolJsonAsync("roslyn_get_project_info", new { projectPath = all, items = new[] { "PackageReference:fake.*", "PackageVersion" } });
				var items  = answer?["items"]?.AsArray() ?? [];
				var pin    = items.FirstOrDefault(item => Text(item, "item_type") == "PackageVersion");
				
				return Verdict(answer?["total"]?.GetValue<int>() == 3 && answer?["files_searched"]?.GetValue<int>() == 3
					&& items.Count(item => Text(item, "item_type") == "PackageReference") == 2
					&& Text(pin, "file") == "Directory.Packages.props" && pin?["line"]?.GetValue<int>() == 6 && Text(pin, "text") == "<PackageVersion Include=\"Fake.Lib\" Version=\"1.0.0\" />", answer);
			}),
			
			new("edit project: over a solution, a package's version changes where it is pinned, the central file and a project's override, and a reference without one stays", async () => {
				
				var answer = await Edit(new { action = "set_item", itemType = "PackageReference", include = "fake.lib", metadata = new Dictionary<string, string?> { ["Version"] = "2.0.0" }, projectPath = all });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true && answer?["files"]?.AsArray().Count == 2
					&& Holds(pins, With(Pins, "Version=\"1.0.0\"", "Version=\"2.0.0\""))
					&& Holds(b, With(memberB, "VersionOverride=\"0.9.0\"", "VersionOverride=\"2.0.0\""))
					&& Holds(a, memberA), answer, $"{Shown(pins)} | {Shown(b)}");
			}),
			
			new("edit project: a new package under central management is a reference without a version in the project and a pin in the central file", async () => {
				
				var (pinsBefore, aBefore) = (File.ReadAllText(pins), File.ReadAllText(a));
				
				var answer = await Edit(new { action = "set_item", itemType = "PackageReference", include = "Fake.New", metadata = new Dictionary<string, string?> { ["Version"] = "4.0.0" }, projectPath = a });
				
				return Verdict(answer?["applied"]?.GetValue<bool>() == true
					&& Holds(a, With(aBefore, "    <PackageReference Include=\"Fake.Lib\" />\n", "    <PackageReference Include=\"Fake.Lib\" />\n    <PackageReference Include=\"Fake.New\" />\n"))
					&& Holds(pins, With(pinsBefore, " />\n  </ItemGroup>", " />\n    <PackageVersion Include=\"Fake.New\" Version=\"4.0.0\" />\n  </ItemGroup>")), answer, $"{Shown(pins)} | {Shown(a)}");
			}),
		};
		
		return new TestGroup($"Edit Project ({tests.Count} tests)", tests, Teardown: () => { plain.Dispose(); central.Dispose(); return Task.CompletedTask; });
	}
}
