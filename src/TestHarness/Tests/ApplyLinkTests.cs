using System.Text.Json.Nodes;

/// <summary>
///     Covers what the shared apply step does with a source file that is a symbolic link (#334).
///     <c>roslyn_apply_rename</c>, <c>roslyn_apply_signature_change</c> and
///     <c>roslyn_apply_code_fix</c> all write through <c>PhysicalSolutionApplier</c>, which used
///     to swap every file at the document's own path. A document that was a link was therefore
///     replaced by a regular file and silently cut off from the file it pointed at, while every
///     other write tool wrote through the link (#322).
///     <para>
///         Seven rules are pinned, one test each, through <c>roslyn_apply_rename</c> because
///         the tools share the one apply step, and through <c>roslyn_apply_refactoring</c> for
///         the one that needs a file to be created:
///     </para>
///     <list type="bullet">
///         <item>
///             A link that stays <b>inside</b> the workspace is written through: the link is
///             still a link afterwards and the file behind it has the new content.
///             <c>LinkInside.cs</c> points at <c>store/Inside.source</c>, a name the project does
///             not compile, so the link is the only document for that file.
///         </item>
///         <item>
///             A link that leads <b>out</b> of the workspace is not written through — that is the
///             escape the workspace boundary exists to stop. <c>LinkOutside.cs</c> points at a
///             file in a second fixture directory. The link is replaced where it sits by a
///             regular file with the new content, the file outside keeps its old content, and
///             the result says so in <c>_caution</c>, because otherwise nothing would.
///         </item>
///         <item>
///             A link and the file it points at, <b>both</b> in one change, apply cleanly.
///             <c>Shared.cs</c> and the link <c>SharedLink.cs</c> are both compiled, so the one
///             file is two documents, each a declaration of the same empty partial class — the
///             only shape in which one file can be compiled twice without errors. A rename
///             changes both documents. Before the fix the second entry's stale check saw the
///             first entry's write and reported a partial apply that had not happened.
///         </item>
///         <item>
///             A link whose target passes <b>through a linked directory</b> is written through as
///             well. <c>LinkVia.cs</c> points at <c>alias/Via.source</c>, and <c>alias</c> is a
///             directory link to <c>store</c>. The apply step writes to the place the workspace
///             boundary resolved — <c>store/Via.source</c>, with no link left in the path — not
///             to the link's target as text, which a repointed <c>alias</c> would send somewhere
///             else. The repointing itself cannot be staged through a tool call; what the test
///             pins is that the resolved path is the right file and both links survive.
///         </item>
///         <item>
///             A regular source file <b>below a linked directory that leads out</b> is not written
///             at all (#335). <c>vendor</c> is a directory link to a second fixture directory, and
///             the project compiles <c>vendor/Vendored.cs</c> through it. The boundary used to be
///             asked only about a document that is itself a link, so the rename rewrote the file
///             where the directory led. A link to a directory cannot be replaced by a file as a
///             file link is, and a rename without that file would leave the code half renamed, so
///             the change is refused whole, at the preview, naming the file.
///         </item>
///         <item>
///             A regular source file reached <b>through a linked directory inside</b> the
///             workspace is written at the real file (#583). <c>through</c> is a directory link
///             to <c>lib</c>, so <c>lib/Dir.cs</c> and <c>through/Dir.cs</c> are one file and two
///             documents, an empty partial class as above. Every entry is written at the place
///             the boundary resolved, so both entries name the one real file and it is written
///             once. The outcome is the one before #583, when the two entries were known as
///             one file by their directory; the test pins that the resolved place is the right
///             one and that the check before each swap aborts neither entry.
///         </item>
///         <item>
///             A file <b>created</b> below that linked directory is created in the real one
///             (#583). <c>through/Two.cs</c> holds two classes and is compiled under that name
///             only; moving one of them to a file of its own creates <c>through/TwoFirst.cs</c>,
///             which must arrive as <c>lib/TwoFirst.cs</c>. A new file is the entry the change
///             of #583 matters for: nothing but its path says where it goes. With the link
///             left alone the file arrived there before as well, through the link; the test
///             pins the resolved place, not the race.
///         </item>
///     </list>
///     <para>
///         The class names differ from the file names on purpose: a rename of a type whose name
///         matches its file also renames the file, which is a separate step and not what is
///         under test. Every fixture file is written before the first tool call, and the checks
///         look at the file system directly; nothing is mocked.
///     </para>
///     <para>
///         Creating a link needs a privilege Windows grants only to administrators or in developer
///         mode. Where it is refused the fixture cannot be built: the tests are reported as
///         skipped on a developer's machine and as failed on a CI runner (see <see cref="Skip"/>),
///         never as passed.
///     </para>
/// </summary>
static class ApplyLinkTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		
		// lib/Two*.cs is compiled under one name only, through/Two*.cs: a file with two ordinary
		// classes cannot be compiled twice as an empty partial class can.
		var fx      = TestFixtures.NewMsBuildProject("ApplyLinks", extraProjectXml: """
			<ItemGroup>
			  <Compile Remove="lib/Two*.cs" />
			</ItemGroup>
			""");
		var outside = TestFixtures.NewAdhocDir("ApplyLinksOutside");
		
		var insideReal  = fx.Write("store/Inside.source", "class InsideTargetOld { }\n");
		var insideLink  = fx.PathOf("LinkInside.cs");
		var outsideReal = outside.Write("Outside.source", "class OutsideTargetOld { }\n");
		var outsideLink = fx.PathOf("LinkOutside.cs");
		var sharedReal  = fx.Write("Shared.cs", "partial class SharedPairOld { }\n");
		var sharedLink  = fx.PathOf("SharedLink.cs");
		var viaReal     = fx.Write("store/Via.source", "class ViaTargetOld { }\n");
		var alias       = fx.PathOf("alias");
		var viaLink     = fx.PathOf("LinkVia.cs");
		var vendorReal  = outside.Write("vendored/Vendored.cs", "class VendoredOld { }\n");
		var vendor      = fx.PathOf("vendor");
		var dirReal     = fx.Write("lib/Dir.cs", "partial class DirPairOld { }\n");
		var twoReal     = fx.Write("lib/Two.cs", "namespace Fixture;\n\npublic class TwoFirst\n{\n}\n\npublic class TwoSecond\n{\n}\n");
		var through     = fx.PathOf("through");
		var linked      = false;
		
		try {
			
			Directory.CreateSymbolicLink(alias,  fx.PathOf("store"));
			Directory.CreateSymbolicLink(vendor, outside.PathOf("vendored"));
			Directory.CreateSymbolicLink(through, fx.PathOf("lib"));
			File.CreateSymbolicLink(viaLink,     Path.Combine(alias, "Via.source"));
			File.CreateSymbolicLink(insideLink,  insideReal);
			File.CreateSymbolicLink(outsideLink, outsideReal);
			File.CreateSymbolicLink(sharedLink,  sharedReal);
			
			linked = true;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
		
		// Calls a tool and returns its parsed result, or null when the call failed outright.
		Task<JsonNode?> Call(string tool, object args) => ctx.CallToolJsonAsync(tool, args);
		
		// Previews and applies one rename; returns the apply result, or the preview when it gave no token.
		async Task<JsonNode?> Rename(string symbolName, string newName)
		{
			
			var preview = await Call("roslyn_preview_rename", new { symbolName, newName, projectPath = fx.Csproj });
			
			if(preview?["token"]?.GetValue<string>() is not { } token)
				
				return preview;
			
			return await Call("roslyn_apply_rename", new { token, approval = "y", projectPath = fx.Csproj });
		}
		
		static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;
		
		static string Show(JsonNode? result) => result?.ToJsonString() ?? "none";
		
		// A skip on a developer's machine, a failure on a CI runner — see Skip.
		const string noLinks = "this machine may not create symbolic links";
		
		var tests = new List<TestCase> {
			
			// The link must survive, and the proof that it was written through is the file
			// behind it: that file has no document of its own, so nothing else changes it.
			new("apply through links: a rename keeps a linked source file a link and changes the file behind it",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var result = await Rename("InsideTargetOld", "InsideTargetNew");
					
					var stillLink = IsLink(insideLink);
					var content   = File.ReadAllText(insideReal);
					
					return result?["error"] is null && stillLink && content.Contains("InsideTargetNew")
						? (true,  "PASS")
						: (false, $"FAIL  (still a link: {stillLink}; file behind it: {content.Trim()}; result: {Show(result)})");
				}),
			
			// The part that must not give: the file outside keeps its old content. The rename
			// itself still has to land, in the workspace, and the result has to say that the
			// link is gone.
			new("apply through links: a link that leads out of the workspace is replaced, not written through",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var result = await Rename("OutsideTargetOld", "OutsideTargetNew");
					
					var outsideContent = File.ReadAllText(outsideReal);
					var untouched      = outsideContent.Contains("OutsideTargetOld") && !outsideContent.Contains("OutsideTargetNew");
					var replaced       = !IsLink(outsideLink) && File.ReadAllText(outsideLink).Contains("OutsideTargetNew");
					var caution        = result?["_caution"]?.GetValue<string>();
					
					return result?["error"] is null && untouched && replaced && caution?.Contains("LinkOutside.cs") == true
						? (true,  "PASS")
						: (false, $"FAIL  (file outside untouched: {untouched}; link replaced by the new content: {replaced}; caution: {caution ?? "none"}; result: {Show(result)})");
				}),
			
			// Both documents are in the change, and they are one file. The apply must report
			// success for both, the link must stay, and the file must have the new name once.
			new("apply through links: a link and its target in one change apply cleanly",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var result = await Rename("SharedPairOld", "SharedPairNew");
					
					var states = result?["files"]?.AsArray()
						.Select(file => file?["state"]?.GetValue<string>())
						.ToArray()
						?? []
					;
					var bothWritten = states.Length == 2 && states.All(state => state == "written");
					var stillLink   = IsLink(sharedLink);
					var content     = File.ReadAllText(sharedReal);
					
					return result?["error"] is null && bothWritten && stillLink && content.Trim() == "partial class SharedPairNew { }"
						? (true,  "PASS")
						: (false, $"FAIL  (both documents written: {bothWritten}; still a link: {stillLink}; file: {content.Trim()}; result: {Show(result)})");
				}),
			
			// The file is reached through two links: the file link, and the directory link in
			// its target. Both must still be links, and the content must have arrived in the
			// one real file.
			new("apply through links: a link whose target passes through a linked directory is written through",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var result = await Rename("ViaTargetOld", "ViaTargetNew");
					
					var fileLinkKept = IsLink(viaLink);
					var dirLinkKept  = new DirectoryInfo(alias).LinkTarget is not null;
					var content      = File.ReadAllText(viaReal);
					
					return result?["error"] is null && fileLinkKept && dirLinkKept && content.Contains("ViaTargetNew")
						? (true,  "PASS")
						: (false, $"FAIL  (file link kept: {fileLinkKept}; directory link kept: {dirLinkKept}; file behind them: {content.Trim()}; result: {Show(result)})");
				}),
			
			// The document is a regular file; the link is the directory above it. No token may be
			// handed out for the change, and the file outside must keep its text. What Rename
			// returns here is the preview's answer, since there is no token to apply.
			new("apply through links: a source file below a linked directory that leads out is not written",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var result = await Rename("VendoredOld", "VendoredNew");
					
					var content = File.ReadAllText(vendorReal);
					var refusal = result?["message"]?.GetValue<string>();
					
					return refusal?.Contains("outside the workspace") == true && refusal.Contains("Vendored.cs") && result?["token"] is null && content == "class VendoredOld { }\n"
						? (true,  "PASS")
						: (false, $"FAIL  (file outside: {content.Trim()}; result: {Show(result)})");
				}),
			
			// The document is a regular file and the link is a directory above it, inside the
			// workspace this time. lib/Dir.cs and through/Dir.cs are one file and two documents,
			// so the change has two entries, each written at the place the boundary resolved for
			// it: the same real file. Both must be reported written, the file must hold the new
			// name once, and the directory link must still be a link. Where the project system
			// does not compile through a linked directory there is one document and nothing of
			// this is asked, so the test is a skip there, not a pass.
			new("apply through links: a file reached through a linked directory inside the workspace is written once, at the real file",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var probe = await Call("roslyn_read_file", new { filePath = "through/Dir.cs", projectPath = fx.Csproj });
					
					if(probe?["source"]?.GetValue<string>() != "roslyn")
						
						return Skip.NotApplicable("the project system does not compile files under a linked directory here");
					
					var result = await Rename("DirPairOld", "DirPairNew");
					
					var states = result?["files"]?.AsArray()
						.Select(file => file?["state"]?.GetValue<string>())
						.ToArray()
						?? []
					;
					var bothWritten = states.Length == 2 && states.All(state => state == "written");
					var linkKept    = new DirectoryInfo(through).LinkTarget is not null;
					var content     = File.ReadAllText(dirReal);
					
					return result?["error"] is null && bothWritten && linkKept && content.Trim() == "partial class DirPairNew { }"
						? (true,  "PASS")
						: (false, $"FAIL  (both documents written: {bothWritten}; directory link kept: {linkKept}; file: {content.Trim()}; result: {Show(result)})");
				}),
			
			// The case #583 is about: a file that does not exist yet has no content a stale check
			// could compare, so where it is created rests on the path alone. Moving TwoFirst out
			// of through/Two.cs creates through/TwoFirst.cs, and the apply creates it at the
			// resolved place, lib/TwoFirst.cs, with no link in the path it writes to. Repointing
			// the directory link between the check and the write cannot be staged through a tool
			// call; what is pinned is that the resolved place is the right one, that the old
			// file lost the type, and that the link is still a link. Last in the group: the new
			// file flags a reload.
			new("apply through links: a file created below a linked directory is created in the real directory",
				async () => {
					
					if(!linked)
						
						return Skip.SetupUnavailable(noLinks);
					
					var probe = await Call("roslyn_read_file", new { filePath = "through/Two.cs", projectPath = fx.Csproj });
					
					if(probe?["source"]?.GetValue<string>() != "roslyn")
						
						return Skip.NotApplicable("the project system does not compile files under a linked directory here");
					
					// From here on the file is a document, and a list without actions is a failure of
					// the tool, never a reason to skip.
					var at   = new { filePath = "through/Two.cs", line = 3, column = 14, projectPath = fx.Csproj };
					var list = await Call("roslyn_list_refactorings", at);
					
					if(list?["actions"] is null)
						
						return (false, $"FAIL  (no list of refactorings: {Show(list)})");
					
					var index = list["actions"]!.AsArray()
						.Where(action => action?["provider"]?.GetValue<string>().EndsWith(".MoveTypeCodeRefactoringProvider", StringComparison.Ordinal) == true)
						.Select(action => action?["index"]?.GetValue<int>())
						.FirstOrDefault()
					;
					
					if(index is null)
						
						return (false, $"FAIL  (no action that moves the type: {Show(list)})");
					
					var preview = await Call("roslyn_preview_refactoring", new { at.filePath, at.line, at.column, at.projectPath, actionIndex = index.Value });
					
					if(preview?["token"]?.GetValue<string>() is not { } token)
						
						return (false, $"FAIL  (preview: {Show(preview)})");
					
					var result = await Call("roslyn_apply_refactoring", new { token, approval = "y", projectPath = fx.Csproj });
					
					var created  = Path.Combine(Path.GetDirectoryName(twoReal)!, "TwoFirst.cs");
					var arrived  = File.Exists(created) && File.ReadAllText(created).Contains("class TwoFirst");
					var moved    = !File.ReadAllText(twoReal).Contains("class TwoFirst");
					var linkKept = new DirectoryInfo(through).LinkTarget is not null;
					
					return result?["error"] is null && arrived && moved && linkKept
						? (true,  "PASS")
						: (false, $"FAIL  (created in the real directory: {arrived}; the old file lost the type: {moved}; directory link kept: {linkKept}; result: {Show(result)})");
				}),
		};
		
		return new TestGroup($"Apply Through Links ({tests.Count} tests)", tests, Teardown: () => {
			
			foreach(var directoryLink in new[] { alias, vendor, through })
				try {
					if(new DirectoryInfo(directoryLink).LinkTarget is not null)
						Directory.Delete(directoryLink);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			// The links first, and only the links: the file one of them points at is in the
			// other fixture.
			foreach(var link in new[] { insideLink, outsideLink, sharedLink, viaLink })
				try {
					if(IsLink(link))
						File.Delete(link);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
			
			fx.Dispose();
			outside.Dispose();
			
			return Task.CompletedTask;
		});
	}
}
