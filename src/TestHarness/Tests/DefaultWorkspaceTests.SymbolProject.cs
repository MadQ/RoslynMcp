using System.Text.Json.Nodes;

// No tool needs to be told its project (#296): a tool that names a symbol finds the project that
// declares it, in the default solution or one given, and a tool that covers a project covers every
// project of a solution. The fixture's solution lists App first and Lib second, and App references
// Lib, so an answer taken from the first project alone is told apart from the right one.
static partial class DefaultWorkspaceTests
{
	static List<TestCase> SymbolProjectTests(Fixture f)
	{
		var rootedCtx = f.Rooted;
		var fx        = f.Fx;
		var single    = f.Single;
		
		return new List<TestCase> {
			
			// The issue's first acceptance case. Greet is declared in Lib and called from App. With
			// no projectPath the references must be found, and the one in App's Consumer.cs among
			// them: the search starts from the declaring project and covers the solution.
			new("DefaultWorkspace: find_references without projectPath finds a symbol declared in the second project", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Greet", containingType = "Greeter" });
				var text       = data?.ToJsonString() ?? "null";
				
				return Verdict(ok && data?["error"] is null && text.Contains("Consumer.cs"),
					$"expected the reference in App/Consumer.cs; got {text}");
			}),
			
			// The second acceptance case. TwiceDeclared is a type in App and another in Lib. The
			// server must never prefer one: the call fails with one candidate per project, each
			// naming its project, and passing a candidate's project back must then succeed with
			// that project's declaration.
			new("DefaultWorkspace: a name declared in two projects is a candidate list with the projects", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "TwiceDeclared" });
				var projects   = data?["candidates"]?.AsArray().Select(c => c?["project"]?.GetValue<string>() ?? "").ToArray() ?? [];
				var lib        = projects.FirstOrDefault(p => p.EndsWith("Lib.csproj")) ?? "";
				
				var (retryOk, retry) = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "TwiceDeclared", projectPath = lib });
				
				return Verdict(ok
					&& projects.Length == 2 && projects.Any(p => p.EndsWith("App.csproj")) && lib.Length > 0
					&& retryOk && retry?["error"] is null && (retry?.ToJsonString() ?? "").Contains("Lib"),
					$"expected two candidates naming App.csproj and Lib.csproj, and Lib's declaration on the retry; got {data?.ToJsonString() ?? "null"} / {retry?.ToJsonString() ?? "null"}");
			}),
			
			// #552: a candidate's project file as projectPath is answered from the solution above that
			// project, which for a shared library is not the one asked about. So each candidate carries
			// what picks it in the solution the call named: its qualified name for a type (App.TwiceDeclared
			// against Lib.TwiceDeclared), its qualified containing type for a member (Mark in both), and the
			// hint names those, not the project. Each must then answer with no projectPath, which is the
			// default solution. A qualified member name (Lib.TwiceDeclared.Mark) passed the project lookup
			// and was then "not found" by the tool itself: it must answer too.
			new("DefaultWorkspace: candidates carry qualified names that pick one in the same solution", async () => {
				
				var (typeOk, types)     = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "TwiceDeclared" });
				var (memberOk, members) = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Mark" });
				
				string[] Values(JsonNode? data, string field) =>
					[..(data?["candidates"]?.AsArray() ?? []).Select(candidate => candidate?[field]?.GetValue<string>() ?? "").Order()];
				
				var hint = types?["hint"]?.GetValue<string>() ?? "";
				
				var (byTypeOk, byType)         = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "Lib.TwiceDeclared" });
				var (byContainingOk, byMember) = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Mark", containingType = "Lib.TwiceDeclared" });
				var (qualifiedOk, qualified)   = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Lib.TwiceDeclared.Mark" });
				
				// The declaration itself, by its file: the definition's own, or a reference search's declarations.
				static bool Declared(JsonNode? data, string file) =>
					data?["error"] is null
					&& ((data?["file"] ?? data?["declarations"]?[0]?["file"])?.GetValue<string>() ?? "").Replace('\\', '/') == file
					&& data?["declarations"]?.AsArray().Count is null or 1;
				
				static bool InLib(JsonNode? data) => Declared(data, "Lib/TwiceDeclared.cs");
				
				// A handed-out qualified name that is the end of another's still picks its own.
				var (suffixedOk, suffixed) = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "Suffixed" });
				var (exactOk, exact)       = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "Lib.Suffixed" });
				
				if(!suffixedOk || !Values(suffixed, "qualifiedName").SequenceEqual(["Contoso.Lib.Suffixed", "Lib.Suffixed"]) || !exactOk || !Declared(exact, "Lib/Suffixed.cs"))
					
					return Verdict(false, $"expected two Suffixed candidates and Lib.Suffixed picking Lib's alone; got {suffixed?.ToJsonString() ?? "null"} / {exact?.ToJsonString() ?? "null"}");
				
				return Verdict(typeOk && memberOk
					&& Values(types, "qualifiedName").SequenceEqual(["App.TwiceDeclared", "Lib.TwiceDeclared"])
					&& Values(members, "containingType").SequenceEqual(["App.TwiceDeclared", "Lib.TwiceDeclared"])
					&& hint.Contains("qualifiedName") && hint.Contains("same projectPath")
					&& byTypeOk && InLib(byType) && byContainingOk && InLib(byMember) && qualifiedOk && InLib(qualified),
					$"expected qualified candidates, a hint naming them, and Lib's declaration for each narrowed call; got {types?.ToJsonString() ?? "null"} / {members?.ToJsonString() ?? "null"} / {byType?.ToJsonString() ?? "null"} / {byMember?.ToJsonString() ?? "null"} / {qualified?.ToJsonString() ?? "null"}");
			}),
			
			// What a tool is after decides which declarations count. Shadowed is a class in Lib and
			// a method in App, and the method calls ShadowHelper. A type before any member, applied
			// across the solution, sent the call graph of the method to Lib, where the class has no
			// calls: an empty answer with no error. The call graph must show the call, so it was
			// taken in App; the type tool must land in Lib. A tool that searches by name takes
			// neither side: both are candidates, each with its project.
			new("DefaultWorkspace: the kind of symbol a tool is after picks the project, or neither", async () => {
				
				var (graphOk, graph)     = await Call(rootedCtx, "roslyn_get_call_graph", new { symbolName = "Shadowed" });
				var (membersOk, members) = await Call(rootedCtx, "roslyn_get_type_members", new { typeName = "Shadowed" });
				var (refsOk, refs)       = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Shadowed" });
				
				var projects = refs?["candidates"]?.AsArray().Select(c => c?["project"]?.GetValue<string>() ?? "").ToArray() ?? [];
				
				return Verdict(graphOk && (graph?.ToJsonString() ?? "").Contains("ShadowHelper")
					&& membersOk && members?["error"] is null
					&& refsOk && projects.Length == 2 && projects.Any(p => p.EndsWith("App.csproj")) && projects.Any(p => p.EndsWith("Lib.csproj")),
					$"expected the call to ShadowHelper, the type's members, and two candidates for the search; got {graph?.ToJsonString() ?? "null"} / {members?.ToJsonString() ?? "null"} / {refs?.ToJsonString() ?? "null"}");
			}),
			
			// Several names in one call (#459). Agents ask about several symbols at once, and nearly
			// every symbol lookup in the logs was a text search for names joined by '|', because the
			// semantic tools took one name a call. Four names, one of each outcome: Greet and Greeter
			// are declared in Lib, the second project, so each name must find its own project;
			// TwiceDeclared is declared in both, which is that name's own error, with the candidates;
			// the last is declared nowhere. Two definitions and two errors, in the order asked, and
			// neither error may fail the call. A comma separates as well as '|'.
			new("DefaultWorkspace: get_symbol_definition answers several names, each with its definition or its own error", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_symbol_definition", new { symbolName = "Greet|TwiceDeclared, NoSuchName459|Greeter" });
				var entries    = data?["definitions"]?.AsArray();
				
				string Name(int index) => entries?[index]?["name"]?.GetValue<string>() ?? "";
				
				return Verdict(ok && data?["error"] is null && entries?.Count == 4
					&& Name(0) == "Greet" && (entries[0]?["definition"]?["file"]?.GetValue<string>() ?? "").Contains("Lib")
					&& Name(1) == "TwiceDeclared" && entries[1]?["definition"] is null && entries[1]?["failed"]?["candidates"]?.AsArray().Count == 2
					&& Name(2) == "NoSuchName459" && (entries[2]?["failed"]?["error"]?.GetValue<string>() ?? "").Contains("not found")
					&& Name(3) == "Greeter" && entries[3]?["definition"]?["symbol_kind"] is not null
					&& data?["found"]?.GetValue<int>() == 2 && data["failed"]?.GetValue<int>() == 2,
					$"expected two definitions and two errors for the four names; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// The same for references, with what a text search gave for free: where each symbol is
			// declared. Roslyn's reference search leaves the declaration out, so "where is it and who
			// uses it" took two tools. Greet is declared in Lib and called from App's Consumer.cs:
			// its entry must name both, the declaration under declarations and not among the
			// references. The unknown name is an error of its own beside it. A single name must keep
			// today's answer (references at the top level, paged) and gain the declarations; so must
			// a list that comes to one name, 'Greet|', which was searched as the text 'Greet|' and
			// not found. A chat prefix is taken off each name of a list, not the first alone, and a
			// skip sent with a list is answered with a hint, since it is not applied.
			new("DefaultWorkspace: find_references answers several names, and says where each is declared", async () => {
				
				var (ok, data)         = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Greet|NoSuchName459", containingType = (string?) null });
				var (singleOk, single1) = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Greet", containingType = "Greeter" });
				var (_, trailing)       = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "Greet|", containingType = "Greeter" });
				var (_, prefixed)       = await Call(rootedCtx, "roslyn_find_references", new { symbolName = "#sym:Greet|#sym:Greeter", skip = 5 });

				var greet    = data?["symbols"]?[0];
				
				// Since #487 a reference is listed under the declaration it is in, with the line's
				// text, as a search hit is, and a declaration says what it is, the lines it takes and
				// where it starts: the read that followed every reference search is in the answer.
				var declaredAt = greet?["declarations"]?.AsArray() ?? [];
				var hits       = SearchHits.In(greet?["references"]) ?? [];
				var declared   = declaredAt.Select(d => $"{d?["file"]?.GetValue<string>()}:{d?["line"]?.GetValue<int>()}").ToArray();
				var used       = hits.Select(hit => $"{hit.File}:{hit.Line}").ToArray();
				var inConsumer = hits.FirstOrDefault(hit => hit.File.Contains("Consumer.cs"));
				
				return Verdict(ok && data?["error"] is null && data?["symbols"]?.AsArray().Count == 2
					&& greet?["name"]?.GetValue<string>() == "Greet"
					&& declared.Length > 0 && declared.All(d => d.Contains("Lib"))
					&& used.Any(r => r.Contains("Consumer.cs")) && !used.Intersect(declared).Any()
					&& greet?["total_references"]?.GetValue<int>() == used.Length
					&& inConsumer is { Declaration: not null, Lines: not null, At: not null } && inConsumer.Text.Contains("Greet")
					&& (declaredAt[0]?["declaration"]?.GetValue<string>() ?? "").Contains("Greet")
					&& declaredAt[0]?["lines"] is not null && declaredAt[0]?["at"] is not null
					&& (data["symbols"]?[1]?["failed"]?["error"]?.GetValue<string>() ?? "").Contains("not found")
					&& singleOk && single1?["references"] is JsonArray && single1["symbols"] is null
					&& single1["declarations"]?.AsArray().Count > 0
					&& JsonNode.DeepEquals(trailing?["references"], single1["references"])
					&& prefixed?["found"]?.GetValue<int>() == 2 && prefixed["symbols"]?[1]?["name"]?.GetValue<string>() == "Greeter"
					&& (prefixed["hint"]?.GetValue<string>() ?? "").Contains("skip"),
					$"expected Greet with its declaration in Lib and its use in Consumer.cs, an error for the unknown name, a single name in today's shape, 'Greet|' as Greet, and both prefixed names found with a hint about skip; got {data?.ToJsonString() ?? "null"} / {single1?.ToJsonString() ?? "null"} / {trailing?.ToJsonString() ?? "null"} / {prefixed?.ToJsonString() ?? "null"}");
			}),
			

			// A qualified containing type must narrow. Mark is a member of TwiceDeclared in both
			// projects; by the type's simple name that is two projects, and qualifying it did not
			// help, since only the last part was compared. Lib.TwiceDeclared is one of them: the
			// body must be Lib's, the one that returns 2.
			new("DefaultWorkspace: a qualified containing type picks one of two projects", async () => {
				
				var (bareOk, bare) = await Call(rootedCtx, "roslyn_get_member_body", new { symbolName = "Mark", containingType = "TwiceDeclared" });
				
				await rootedCtx!.SendAsync(new { jsonrpc = "2.0", id = rootedCtx.NextId(), method = "tools/call", @params = new { name = "roslyn_get_member_body", arguments = new { symbolName = "Mark", containingType = "Lib.TwiceDeclared" } } });
				
				var blocks = (await rootedCtx.ReceiveAsync())?["result"]?["content"]?.AsArray();
				var body   = blocks is { Count: > 1 } ? blocks[1]?["text"]?.GetValue<string>() ?? "" : "";
				
				return Verdict(bareOk && bare?["candidates"]?.AsArray().Count == 2 && body.Contains("=> 2"),
					$"expected two candidates by the simple name and Lib's body by the qualified one; got {bare?.ToJsonString() ?? "null"} / {body}");
			}),
			
			// Greet is declared in Lib and visible from App. Asked for through App, the call graph
			// cannot read its body: the file is not App's. It used to throw, and with the foreign
			// files skipped it would answer with an empty graph, which reads as "calls nothing". It
			// must say that the symbol is another project's.
			new("DefaultWorkspace: the call graph of a symbol declared in a referenced project is an error, not an empty graph", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_call_graph", new { symbolName = "Greet", containingType = "Greeter", projectPath = fx.PathOf("App/App.csproj") });
				
				return Verdict(ok && (data?["error"]?.GetValue<string>() ?? "").Contains("another project"),
					$"expected an error naming another project; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// A qualified name that no source declaration answers to is not handed to a declaration
			// of its last part. App and Lib each declare a class Timer; System.Threading.Timer is
			// the framework's. Taken by its last part the name is "declared in 2 projects", an
			// error. Two namesakes, not one: with one the call would land in that project, whose
			// compilation resolves the framework type all the same, and the test could not fail.
			// The hierarchy must be the framework type's, whose base is MarshalByRefObject.
			new("DefaultWorkspace: a qualified framework name is not taken for a source type of the same simple name", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_type_hierarchy", new { typeName = "System.Threading.Timer" });
				var text       = data?.ToJsonString() ?? "null";
				
				return Verdict(ok && data?["error"] is null && text.Contains("MarshalByRefObject"),
					$"expected the hierarchy of System.Threading.Timer, with MarshalByRefObject; got {text}");
			}),
			
			// A constructor is in the declaration index under its type's name, not as .ctor, so the
			// index has nothing for it and each project's compilation is asked. CtorHolder's
			// constructor is in Lib and calls CtorInit: the graph must show that call.
			new("DefaultWorkspace: a constructor is found through the per-project lookup", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_call_graph", new { symbolName = ".ctor", containingType = "CtorHolder" });
				var text       = data?.ToJsonString() ?? "null";
				
				return Verdict(ok && data?["error"] is null && text.Contains("CtorInit"),
					$"expected the call to CtorInit; got {text}");
			}),
			
			// The frameworks of a multi-targeted project are one project. Split has two target
			// frameworks, so Roslyn holds it twice, and its class is declared "twice"; a lookup
			// through its solution must find one project and return the member, not a candidate
			// list of the project against itself.
			new("DefaultWorkspace: the target frameworks of one project are not two declaring projects", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_member_body", new { symbolName = "M", containingType = "Split", projectPath = single.PathOf("Tfm/Tfm.slnx") });
				
				return Verdict(ok && data?["candidates"] is null && (data?["file"]?.GetValue<string>() ?? "").Contains("Split.cs"),
					$"expected M from Split.cs; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// A solution may list a project that lies outside its own directory, under another
			// solution: Sln/Apart.slnx lists ../Apart/Apart.csproj, and the nearest solution above
			// Apart is Single.slnx, which does not list it. The project found for the symbol must be
			// read in the solution it was found in, not in whichever solution its path leads to.
			new("DefaultWorkspace: a symbol's project outside its solution's directory is read in that solution", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_member_body", new { symbolName = "Warned", projectPath = single.PathOf("Sln/Apart.slnx") });
				
				return Verdict(ok && (data?["file"]?.GetValue<string>() ?? "").Contains("Warned.cs"),
					$"expected Warned from Apart/Warned.cs; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// A name with no declaration in source is not "not found" when it is a symbol of a
			// referenced assembly: IDisposable is declared in no project and seen by all. The call
			// must go on with a project that sees it and answer, not fail for want of a declaration.
			new("DefaultWorkspace: a symbol of a referenced assembly is found without projectPath", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_find_implementations", new { symbolName = "IDisposable" });
				
				return Verdict(ok && data?["error"] is null,
					$"expected an answer for IDisposable; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// The third acceptance case. The warning (CS0168) is in Lib, the second project. With no
			// projectPath the diagnostics must cover it, and say which project it is in, since the
			// answer now mixes projects.
			new("DefaultWorkspace: get_diagnostics without projectPath covers every project and names each item's", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_get_diagnostics", new { severity = "warnings", take = 200 });
				
				var inLib = DiagnosticItems.Of(data)?.AsArray().FirstOrDefault(item =>
					item?["code"]?.GetValue<string>() == "CS0168" && (item["file"]?.GetValue<string>() ?? "").Contains("Warn.cs"));
				
				return Verdict(ok && inLib?["project"]?.GetValue<string>() == "Lib",
					$"expected CS0168 in Lib/Warn.cs with project Lib; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// list_types answered for one project. Without projectPath it lists both projects' types,
			// each once and under its own project: Greeter is visible from App too, through the
			// reference, and must not be listed a second time as App's.
			new("DefaultWorkspace: list_types without projectPath lists every project's types under their project", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_list_types", new { take = 500 });
				var types      = data?["types"]?.AsArray().Select(t => t?.GetValue<string>() ?? "").ToArray() ?? [];
				
				return Verdict(ok
					&& types.Any(t => t.Contains("Greeter") && t.EndsWith("[Lib]"))
					&& types.Any(t => t.Contains("Consumer") && t.EndsWith("[App]"))
					&& types.Count(t => t.Contains("Greeter")) == 1,
					$"expected Greeter once under [Lib] and Consumer under [App]; got {string.Join(", ", types)}");
			}),
			
			// get_project_info for a solution is every project of it, each in the single-project
			// shape, and a single project keeps that shape as it was.
			new("DefaultWorkspace: get_project_info without projectPath describes every project of the solution", async () => {
				
				var (ok, data)   = await Call(rootedCtx, "roslyn_get_project_info", new { });
				var names        = data?["projects"]?.AsArray().Select(p => p?["name"]?.GetValue<string>() ?? "").ToArray() ?? [];
				var (oneOk, one) = await Call(rootedCtx, "roslyn_get_project_info", new { projectPath = fx.PathOf("Lib/Lib.csproj") });
				
				return Verdict(ok && names.Contains("App") && names.Contains("Lib")
					&& oneOk && one?["name"]?.GetValue<string>() == "Lib" && one["projects"] is null,
					$"expected projects App and Lib, and the flat shape for Lib alone; got {data?.ToJsonString() ?? "null"} / {one?.ToJsonString() ?? "null"}");
			}),
			
			// find_unused looked at one project's symbols. Unreferenced is an internal class of Lib
			// that nothing uses; without projectPath it must be reported, with its project.
			new("DefaultWorkspace: find_unused without projectPath reports the second project's unused symbols", async () => {
				
				var (ok, data) = await Call(rootedCtx, "roslyn_find_unused", new { take = 200 });
				
				// On the one entry: another entry's project would not do.
				var entry = data?["unused"]?.AsArray().FirstOrDefault(item => (item?["name"]?.GetValue<string>() ?? "").Contains("Unreferenced"));
				
				return Verdict(ok && entry?["project"]?.GetValue<string>() == "Lib",
					$"expected Unreferenced with project Lib; got {data?.ToJsonString() ?? "null"}");
			}),
			
			// A snippet names no symbol and no file, so nothing says which project's types it is to be
			// checked against: with includeSemantics and neither path, on a solution, the call must
			// say that it needs a project and that a filePath names one. With a file of Lib it must
			// resolve Lib's type, which App's compilation would not: the snippet uses an internal
			// type of Lib that only Lib itself can name.
			new("DefaultWorkspace: check_syntax with semantics asks for a project or a file, and takes the file's project", async () => {
				
				var (ok, data)         = await Call(rootedCtx, "roslyn_check_syntax", new { code = "Lib.WarnHolder holder = null!;", includeSemantics = true });
				var (fileOk, withFile) = await Call(rootedCtx, "roslyn_check_syntax", new { code = "Lib.WarnHolder holder = null!;", includeSemantics = true, filePath = "Lib/Greeter.cs" });
				
				return Verdict(ok && data?["error"]?.GetValue<string>() == "solution_needs_project" && (data["hint"]?.GetValue<string>() ?? "").Contains("filePath")
					&& fileOk && withFile?["error_count"]?.GetValue<int>() == 0,
					$"expected a hint naming filePath, and no errors through Lib/Greeter.cs; got {data?.ToJsonString() ?? "null"} / {withFile?.ToJsonString() ?? "null"}");
			}),
			
			// The rename workflow with no projectPath on either call: the preview finds Lib by the
			// symbol, and the apply takes the workspace from the token. The file on disk must hold
			// the new name afterwards.
			new("DefaultWorkspace: a rename previews and applies without projectPath", async () => {
				
				var (ok, preview) = await Call(rootedCtx, "roslyn_preview_rename", new { symbolName = "OldName", newName = "NewName", containingType = "NoProjectRename" });
				
				if(!ok || preview?["token"]?.GetValue<string>() is not { } token)
					
					return (false, $"FAIL  (the preview: {preview?.ToJsonString() ?? "null"})");
				
				var (applyOk, applied) = await Call(rootedCtx, "roslyn_apply_rename", new { token, approval = "y" });
				var onDisk             = File.ReadAllText(fx.PathOf("Lib/NoProjectRename.cs"));
				
				return Verdict(applyOk && onDisk.Contains("NewName") && !onDisk.Contains("OldName"),
					$"expected NewName in Lib/NoProjectRename.cs; got {applied?.ToJsonString() ?? "null"} and the file: {onDisk}");
			}),
		};
	}
}
