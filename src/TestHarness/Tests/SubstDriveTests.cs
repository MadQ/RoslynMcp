using System.Text.Json.Nodes;

/// <summary>
///     A workspace opened on a substituted drive (#335). On Windows <c>subst Q: J:\real</c> gives a
///     directory a second spelling that is no link: the workspace root <c>Q:\ws</c> stays as written
///     when the boundary resolves it, while a junction inside the workspace names its target on the
///     real drive (<c>J:\real\ws\store</c>). The path behind the junction was then under no root as
///     text, and every file behind a link inside such a workspace was refused, though it lies in the
///     workspace. The boundary now asks the system where both really are before it refuses.
///     <para>
///         Two things are pinned, through <c>roslyn_replace_in_file</c> on the real server, because
///         an edit asks the boundary both whether the path is allowed and where to write:
///     </para>
///     <list type="bullet">
///         <item>
///             A file behind a junction that leads to a directory <b>inside</b> the workspace is
///             edited, and the file at the real path has the new text. <c>ws/shared</c> is a
///             junction to <c>ws/store</c>, made with the real path as its target.
///         </item>
///         <item>
///             A junction that leads <b>out</b> of the workspace is still refused, and the file
///             behind it keeps its text. <c>ws/escape</c> leads to a second fixture directory. This
///             is the test that the new comparison did not open the boundary: it compares real
///             places, and the second fixture is really elsewhere.
///         </item>
///     </list>
///     <para>
///         The fixture is an AdhocWorkspace directory: the boundary is the same for every workspace
///         kind, and no project has to load from the substituted drive. The junctions are made with
///         <c>mklink /J</c>, which needs no privilege. The drive letter is the last free one, taken
///         by <c>subst</c> itself, and given back in the teardown. Nothing is mocked. Substituted
///         drives exist only on Windows; elsewhere the tests are skipped as not applicable.
///     </para>
/// </summary>
static class SubstDriveTests
{
	internal static TestGroup Build(TestContext ctx)
	{
		var fx      = TestFixtures.NewAdhocDir("SubstDrive");
		var outside = TestFixtures.NewAdhocDir("SubstDriveOutside");

		fx.Write("ws/Probe.cs", "class SubstProbe { }\n");

		var note   = fx.Write("ws/store/note.txt", "behind the junction\n");
		var secret = outside.Write("secret.txt", "outside the workspace\n");
		// With the system's separators throughout: mklink reads a forward slash as a switch.
		var store  = Path.GetFullPath(fx.PathOf("ws/store"));
		var shared = Path.GetFullPath(fx.PathOf("ws/shared"));
		var escape = Path.GetFullPath(fx.PathOf("ws/escape"));

		string? drive = null;
		var     built = false;

		if(OperatingSystem.IsWindows()) {

			var real = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fx.Dir));
			var used = DriveInfo.GetDrives().Select(info => char.ToUpperInvariant(info.Name[0])).ToHashSet();

			// subst itself says whether a letter is free: a mapped drive that is not connected is
			// not among the drives listed.
			for(var letter = 'Z'; letter >= 'G' && drive is null; letter--)
				if(!used.Contains(letter) && TestFixtures.RunTool("subst", $"{letter}:", real).Ok)
					drive = $"{letter}:";

			// The targets are spelled with the real path, as a junction made outside the
			// substituted drive has them.
			built = drive is not null
				&& TestFixtures.RunTool("cmd", "/c", "mklink", "/J", shared, store).Ok
				&& TestFixtures.RunTool("cmd", "/c", "mklink", "/J", escape, Path.TrimEndingDirectorySeparator(Path.GetFullPath(outside.Dir))).Ok;
		}

		var projectPath = $@"{drive}\ws";

		Task<JsonNode?> Replace(string filePath, string pattern, string replacement)
			=> ctx.CallToolJsonAsync("roslyn_replace_in_file", new { filePath, pattern, replacement, projectPath });

		(bool, string)? Unavailable()
			=> !OperatingSystem.IsWindows() ? Skip.NotApplicable("substituted drives exist only on Windows")
			: !built                        ? Skip.SetupUnavailable("no drive could be substituted, or no junction made")
			: null;

		var tests = new List<TestCase> {

			new("subst drive: a file behind a junction inside the workspace is edited",
				async () => {

					if(Unavailable() is { } skip)

						return skip;

					var result  = await Replace("shared/note.txt", "behind", "through");
					var content = File.ReadAllText(note);

					return result?["error"] is null && content.Contains("through the junction")
						? (true,  "PASS")
						: (false, $"FAIL  (file at the real path: {content.Trim()}; result: {result?.ToJsonString() ?? "none"})");
				}),

			new("subst drive: a junction that leads out of the workspace is still refused",
				async () => {

					if(Unavailable() is { } skip)

						return skip;

					var result  = await Replace("escape/secret.txt", "outside", "changed");
					var content = File.ReadAllText(secret);

					return result?["error"]?.GetValue<string>() == "path_outside_workspace" && content == "outside the workspace\n"
						? (true,  "PASS")
						: (false, $"FAIL  (file outside: {content.Trim()}; result: {result?.ToJsonString() ?? "none"})");
				}),
		};

		return new TestGroup($"Substituted Drive ({tests.Count} tests)", tests, Teardown: () => {

			// The junctions first, so that deleting the tree cannot reach through one.
			foreach(var junction in new[] { shared, escape })
				try {
					if(new DirectoryInfo(junction).LinkTarget is not null)
						Directory.Delete(junction);
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }

			if(drive is not null)
				TestFixtures.RunTool("subst", drive, "/D");

			fx.Dispose();
			outside.Dispose();

			return Task.CompletedTask;
		});
	}
}
