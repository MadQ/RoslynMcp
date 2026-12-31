using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RoslynMcp.Tools;

/// <summary>
///     The evaluated value of a project's MSBuild properties, and where in the authored files a
///     property is set (#244).
///     <para>
///         <c>roslyn_get_project_info</c> read the project file's XML and nothing else: a version set
///         in <c>Directory.Build.props</c> was null, a conditional element was taken or left by its
///         place in the file, and a property the tool did not know by name could not be asked for.
///         The value a build would use is only had by evaluating, and the evaluation is MSBuild's:
///         <c>dotnet msbuild -getProperty</c> evaluates the project with the SDK its directory
///         resolves, as a build does, and runs no target. Not MSBuild's API in this process: that is
///         the server's own MSBuild, which is not the project's wherever a <c>global.json</c> says
///         otherwise, and cannot be loaded at all for a Visual Studio (.NET Framework) instance.
///     </para>
///     <para>
///         That gives values and no origins. Where a property is set is looked for in the files a
///         person would edit: the project file, the <c>Directory.Build.props</c>,
///         <c>Directory.Build.targets</c> and <c>Directory.Packages.props</c> above it, and what
///         those import by a path that can be read off the text, all inside the workspace's
///         boundary. Each element that sets the property is listed with its file, line and
///         condition; which of several won is MSBuild's to say, so an element is only marked when
///         its text is the evaluated value. The SDK's own files are not searched: nobody edits them.
///     </para>
///     <para>
///         Items are evaluated by the same run (#538, <c>-getItem</c>): each with its include, the
///         metadata that is its own and the file that declared it, which MSBuild does say for an
///         item. What a target would add is not there, since none runs.
///     </para>
/// </summary>
internal static partial class ProjectEvaluation
{
	const int MaxProperties   = 50;
	const int MaxFiles        = 30;
	const int MaxSources      = 20;
	const int MaxSourceLength = 200;
	
	// An MSBuild property name, and nothing that could end the switch it is passed in.
	// \z, not $: that also matches before a final line break, which would then reach MSBuild.
	[GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.\-]*\z")]
	private static partial Regex PropertyName();
	
	// A configuration or a target framework: no ';' or '=', which would set a second property, and
	// no quote or space.
	[GeneratedRegex(@"\A[A-Za-z0-9_.+\-]+\z")]
	private static partial Regex GlobalValue();
	
	// An MSBuild item type: no '.', which a property name may hold and an item type may not.
	[GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_\-]*\z")]
	private static partial Regex ItemType();
	
	/// <summary>Why <paramref name="type"/> cannot be passed to MSBuild as an item type, or null when it can.</summary>
	public static string? InvalidItemType(string type) => ItemType().IsMatch(type)
		? null
		: $"'{(type.Length > 60 ? type[..60] + "…" : type)}' is not an MSBuild item type: letters, digits, '_' and '-', starting with a letter or '_'. Write 'ItemType' or 'ItemType:Include', e.g. 'PackageReference' or 'Compile:*.g.cs'.";
	
	// What MSBuild derives for every item from its include and the file that declared it: fifteen
	// values an item, of which only the declaring file says anything the include does not.
	static readonly HashSet<string> wellKnownMetadata = new(StringComparer.OrdinalIgnoreCase) {
		"Identity", "FullPath", "RootDir", "Filename", "Extension", "RelativeDir", "Directory", "RecursiveDir",
		"ModifiedTime", "CreatedTime", "AccessedTime",
		"DefiningProjectFullPath", "DefiningProjectDirectory", "DefiningProjectName", "DefiningProjectExtension"
	};
	
	/// <summary>An item as MSBuild evaluated it: its include, the metadata that is its own, and the file that declared it.</summary>
	public sealed record Item(string Include, Dictionary<string, string> Metadata, string? DefinedIn);
	
	// Asked for with every evaluation, so that there are always two properties: MSBuild prints one
	// property bare and several as JSON. A name no project sets and no caller asks for, since it
	// is left out of the answer.
	const string Sentinel = "_RoslynMcpEvaluationSentinel";
	
	/// <summary>Why the arguments cannot be passed to MSBuild, or null when they can.</summary>
	public static string? Invalid(IReadOnlyCollection<string> properties, string? configuration, string? targetFramework)
	{
		if(properties.Count > MaxProperties)
			
			return $"At most {MaxProperties} properties can be asked for in one call.";
		
		if(properties.FirstOrDefault(name => !PropertyName().IsMatch(name)) is { } bad)
			
			return $"'{bad}' is not an MSBuild property name: letters, digits, '_', '.' and '-', starting with a letter or '_'.";
		
		if(configuration is not null && !GlobalValue().IsMatch(configuration))
			
			return $"configuration '{configuration}' is not a configuration name: letters, digits, '_', '.', '+' and '-'.";
		
		if(targetFramework is not null && !GlobalValue().IsMatch(targetFramework))
			
			return $"targetFramework '{targetFramework}' is not a target framework: letters, digits, '_', '.', '+' and '-'.";
		
		return null;
	}
	
	/// <summary>The values MSBuild evaluated, by property name as asked for, or why there are none.</summary>
	public sealed record Evaluated(Dictionary<string, string>? Values, string? Failure)
	{
		/// <summary>The items of each type asked for, by type; a type the project has no item of is there with none.</summary>
		public Dictionary<string, List<Item>> Items { get; init; } = new(StringComparer.OrdinalIgnoreCase);
	}
	
	/// <summary>
	///     Evaluates <paramref name="projectFile"/> and returns the value of each of
	///     <paramref name="names"/>: empty for a property that is not set, which MSBuild does not
	///     tell from one set to nothing; and the items of each of <paramref name="itemTypes"/>, as
	///     the evaluation alone leaves them. Takes the MSBuild gate, as every <c>dotnet</c> run does.
	/// </summary>
	public static async Task<Evaluated> EvaluateAsync(
		string projectFile, IReadOnlyCollection<string> names, IReadOnlyCollection<string> itemTypes, string? configuration, string? targetFramework, BuildSettings settings,
		Action<string> record, CancellationToken cancellationToken)
	{
		// The project's own directory: dotnet picks the SDK by the global.json above where it is
		// started, and the project's is the one a build of it would use.
		var workingDirectory = Path.GetDirectoryName(projectFile) ?? Environment.CurrentDirectory;
		
		List<string> args = ["msbuild", projectFile, "-nologo", "-tl:off", $"-getProperty:{Sentinel}"];
		
		args.AddRange(names.Select(name => $"-getProperty:{name}"));
		args.AddRange(itemTypes.Select(type => $"-getItem:{type}"));
		
		// The workspace's own configuration and properties (#603), with the configuration this
		// call names in place of the workspace's where it names one.
		args.AddRange(settings.Arguments(configuration ?? settings.Configuration, projectFile));
		
		if(targetFramework is not null)
			args.Add($"-p:TargetFramework={targetFramework}");
		
		string output;
		int    exitCode;
		
		try {
			(output, _, exitCode) = await DotnetRunner.RunAsync([..args], workingDirectory, record, cancellationToken, previewOutput: false);
		}
		catch(InvalidOperationException ex) {
			
			return new(null, ex.Message);
		}
		
		if(exitCode != 0)
			
			return new(null, $"MSBuild could not evaluate the project (exit code {exitCode}): {Brief(ErrorLines(output))}");
		
		// The output is the JSON object alone, or the object behind whatever MSBuild printed
		// before it (a warning of the evaluation) and before what the error stream added: each
		// of its braces has a line of its own, and no value does, since values are escaped.
		var json = output.Trim();
		
		if(!json.StartsWith('{') || !json.EndsWith('}')) {
			
			var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
			var open  = Array.IndexOf(lines, "{");
			var close = Array.LastIndexOf(lines, "}");
			
			if(open < 0 || close < open)
				
				return new(null, "MSBuild's answer was not understood: it holds no JSON object.");
			
			json = string.Join('\n', lines[open..(close + 1)]);
		}
		
		// Not quoted when it is not understood: it holds the values, of which some are withheld.
		try {
			
			using var document = JsonDocument.Parse(json);
			
			if(!document.RootElement.TryGetProperty("Properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
				
				return new(null, "MSBuild's answer was not understood: it has no Properties object.");
			
			var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			
			foreach(var property in properties.EnumerateObject())
				if(!property.NameEquals(Sentinel))
					values[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.GetRawText();
			
			var items = new Dictionary<string, List<Item>>(StringComparer.OrdinalIgnoreCase);
			
			if(document.RootElement.TryGetProperty("Items", out var kinds) && kinds.ValueKind == JsonValueKind.Object)
				foreach(var kind in kinds.EnumerateObject()) {
					
					if(kind.Value.ValueKind != JsonValueKind.Array)
						continue;
					
					var ofKind = new List<Item>(kind.Value.GetArrayLength());
					
					foreach(var one in kind.Value.EnumerateArray()) {
						
						if(one.ValueKind != JsonValueKind.Object)
							continue;
						
						var     include   = "";
						string? definedIn = null;
						var     metadata  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
						
						foreach(var entry in one.EnumerateObject()) {
							
							var value = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() ?? "" : entry.Value.GetRawText();
							
							if(entry.NameEquals("Identity"))
								include = value;
							
							else if(entry.NameEquals("DefiningProjectFullPath"))
								definedIn = value.Length > 0 ? value : null;
							
							else if(!wellKnownMetadata.Contains(entry.Name))
								metadata[entry.Name] = value;
						}
						
						ofKind.Add(new(include, metadata, definedIn));
					}
					
					items[kind.Name] = ofKind;
				}
			
			return new(values, null) { Items = items };
		}
		catch(JsonException ex) {
			
			return new(null, $"MSBuild's answer was not understood: {ex.Message}");
		}
	}
	
	// The evaluated Version of a project file, for the evaluation without a configuration or a
	// target framework, with the state of the workspace it was evaluated in. Any change of the
	// workspace ends it: an edit of a props file reloads, and a reload counts.
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (WorkspaceChangeCounter Changes, long At, long KeptAt, string Version)> versions = new(SecurityBoundary.PathComparer);
	
	const int MaxKeptVersions = 500;
	
	// A version can stand on what the workspace does not watch: a text file a property function
	// reads, the date. So it is kept for a short while only: long enough for the calls of one
	// stretch of work, not for the rest of the session.
	const long KeptForMs = 60_000;
	
	/// <summary>The version last evaluated for <paramref name="projectFile"/> while <paramref name="changes"/> has not moved since; empty for a project without one, null when nothing is kept.</summary>
	public static string? KeptVersion(string projectFile, WorkspaceChangeCounter changes) =>
		versions.TryGetValue(projectFile, out var kept) && ReferenceEquals(kept.Changes, changes) && !changes.Retired && changes.Value == kept.At
			&& Environment.TickCount64 - kept.KeptAt < KeptForMs ? kept.Version : null;
	
	/// <summary>Keeps <paramref name="version"/> as evaluated when <paramref name="changes"/> stood at <paramref name="at"/>.</summary>
	public static void KeepVersion(string projectFile, WorkspaceChangeCounter changes, long at, string version)
	{
		// Entries of workspaces long gone are not worth a sweep: start over.
		if(versions.Count >= MaxKeptVersions)
			versions.Clear();
		
		versions[projectFile] = (changes, at, Environment.TickCount64, version);
	}
	
	/// <summary>
	///     Whether <paramref name="value"/> is what an environment variable of this process named
	///     like the property holds. MSBuild hands out every environment variable as a property, and
	///     the server's environment is not a project's to read: a token, a key. Names are compared
	///     without regard to case, as MSBuild compares property names: on Linux and macOS the
	///     environment itself tells <c>GITHUB_TOKEN</c> from <c>github_token</c>, and a lookup by
	///     the name asked for would miss. The value is compared as it is and as MSBuild unescapes it
	///     (<c>%3B</c> for a semicolon).
	/// </summary>
	public static bool IsEnvironmentValue(string name, string value)
	{
		if(value.Length == 0)
			
			return false;
		
		foreach(System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
			if(variable.Key is string key && key.Equals(name, StringComparison.OrdinalIgnoreCase) && variable.Value is string held
				&& (held == value || Escaped().Replace(held, match => ((char) Convert.ToInt32(match.Groups[1].Value, 16)).ToString()) == value))
				
				return true;
		
		return false;
	}
	
	[GeneratedRegex("%([0-9A-Fa-f]{2})")]
	private static partial Regex Escaped();
	
	// A property read in a value: $(Name), with the '.' of a property function or the '[' of an
	// indexer behind the name where one follows ($(Name[0]) is a character of the value).
	[GeneratedRegex(@"\$\(\s*([A-Za-z_][A-Za-z0-9_\-]*)\s*(\.|\[)?")]
	private static partial Regex PropertyReference();
	
	// MSBuild's own names, which a process can have in its environment (the server's
	// Configuration is a documented source of the configuration, Windows sets OS) and every
	// other project file reads in a path: 'Release' is no secret, and is in each OutputPath.
	static readonly HashSet<string> notSecret = new(StringComparer.OrdinalIgnoreCase) { "Configuration", "Platform", "OS" };
	
	// Shorter than this is no secret, and is in every other value: 'true', '1', a drive.
	const int MinEnvironmentValueLength = 6;
	
	// In a message, for a variable that counts as read only because the files vouch for nothing.
	const int MinUnreadLengthInText = 16;
	
	/// <summary>
	///     The values of this process's environment variables that an evaluation may have put into an
	///     item or a property (#538), and whether a given value holds one.
	/// </summary>
	public sealed class EnvironmentValues
	{
		readonly List<string>    whole     = [];
		readonly HashSet<string> fragments = new(StringComparer.Ordinal);
		
		/// <summary>
		///     The files read a variable and also compute values: a property function
		///     (<c>$(TOKEN.Substring(1))</c>, or a step away, <c>$(P.Substring(1))</c> for a
		///     <c>P</c> set from the variable), a static function (<c>$([System.String]::Copy(…))</c>)
		///     or an item transform (<c>@(A->Replace(…))</c>). What comes of one is not the variable's
		///     value and cannot be known by it, and which function took the variable is a question of
		///     data flow the text does not answer: so no value that the files of the workspace compute
		///     can be vouched for.
		/// </summary>
		public bool Opaque { get; internal set; }
		
		internal void Add(string held)
		{
			whole.Add(held);
			
			// MSBuild splits an Include at ';' and trims the parts: each is an item of its own, and
			// none holds the whole value.
			if(held.Contains(';'))
				foreach(var fragment in held.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
					fragments.Add(fragment);
		}
		
		/// <summary>What <see cref="Redact"/> puts where a variable's value stood.</summary>
		public const string Marker = "(an environment variable of the server, withheld)";
		
		/// <summary>
		///     <paramref name="text"/> with every variable's value, and every part of a list value
		///     that is long enough to be told, replaced by <see cref="Marker"/> (#681): for a message
		///     MSBuild wrote, which quotes what it could not use. One pass over the text, the longest
		///     value first, so that the marker's own words are never looked into. By comparison and
		///     no pattern: an alternation of every value is one the linear engine refuses past a
		///     size an environment with a certificate in it reaches, and a health answer must not be
		///     one that can throw. The values are listed once, after the last <see cref="Add"/>.
		/// </summary>
		public string Redact(string text)
		{
			if(text.Length == 0 || whole.Count == 0)
				
				return text;
			
			var (values, firsts) = listed ??= Listed();
			
			System.Text.StringBuilder? told = null;
			
			var from = 0;
			
			for(var at = 0; at < text.Length;) {
				
				string? found = null;
				
				if(firsts.Contains(text[at]))
					foreach(var value in values)
						if(string.CompareOrdinal(text, at, value, 0, value.Length) == 0) {
							
							found = value;
							break;
						}
				
				if(found is null) {
					
					at++;
					continue;
				}
				
				(told ??= new()).Append(text, from, at - from).Append(Marker);
				
				at  += found.Length;
				from = at;
			}
			
			return told is null ? text : told.Append(text, from, text.Length - from).ToString();
		}
		
		Needles Listed()
		{
			string[] values = [..whole
				.Concat(fragments.Where(fragment => fragment.Length >= MinEnvironmentValueLength))
				.Distinct(StringComparer.Ordinal)
				.OrderByDescending(value => value.Length)];
			
			return new(values, [..values.Select(value => value[0])]);
		}
		
		// The values to look for, longest first, and the characters one begins with. Two threads
		// that both list them leave either list, which are equal.
		sealed record Needles(string[] Values, HashSet<char> Firsts);
		
		volatile Needles? listed;
		
		/// <summary>Whether <paramref name="value"/> contains a variable's value, is one of the parts a list value splits into, or contains such a part that is long enough to be told.</summary>
		public bool Holds(string value)
		{
			if(value.Length == 0)
				
				return false;
			
			foreach(var held in whole)
				if(value.Contains(held, StringComparison.Ordinal))
					
					return true;
			
			if(fragments.Count == 0)
				
				return false;
			
			if(fragments.Contains(value.Trim()))
				
				return true;
			
			foreach(var fragment in fragments)
				if(fragment.Length >= MinEnvironmentValueLength && value.Contains(fragment, StringComparison.Ordinal))
					
					return true;
			
			return false;
		}
	}

	/// <summary>
	///     The values of this process's environment variables that <paramref name="files"/> could put
	///     into an item (#538): those of a variable a file reads as <c>$(Name)</c>. An item has no
	///     name to compare with the environment, as a property has (<see cref="IsEnvironmentValue"/>),
	///     so what is looked for is the reference: without one in the files a person edits, no item of
	///     theirs holds the variable. A condition is not a value: <c>'$(CI)' == 'true'</c> puts nothing
	///     into an item, and is in every other repository. An element that sets a property of the
	///     variable's name exempts nothing: under a condition, or before another element reads the
	///     name, the environment's value is still what is read, and where the file's value does win,
	///     no evaluated value holds the environment's and nothing is withheld for it. Each value as
	///     it is and as MSBuild unescapes it. Not found: a property function that reads the
	///     environment itself (<c>GetEnvironmentVariable</c>), which the property rule does not
	///     find either.
	///     <para>
	///         With <paramref name="everyVariable"/> the files vouch for nothing and every variable
	///         counts as read: the caller's word that the files read here may not be all that was
	///         evaluated (an import that could not be followed, a file that could not be read). A
	///         variable that is a path or a list of paths is then left out unless a file does read
	///         it, and so is one whose value is a part of such a path (the user's name, the
	///         machine's): it is no secret, and is in every absolute path an item has.
	///         <see cref="EnvironmentValues.Opaque"/> goes by the variables a file does read, in
	///         either mode: with every variable counted, one function anywhere would withhold all.
	///     </para>
	///     <para>
	///         With <paramref name="notPaths"/> a path, and a part of one, is left out also where a
	///         file reads it: for the values looked for in a message (#681), which names files, and
	///         would lose every path below a directory the project reads from the environment.
	///     </para>
	/// </summary>
	public static EnvironmentValues ReferencedEnvironment(List<(string Path, XDocument Document)> files, Func<string, bool> exempt, bool everyVariable, bool notPaths = false)
	{
		var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var computes   = false;
		
		void Read(string text)
		{
			computes |= text.Contains("@(", StringComparison.Ordinal) && text.Contains("->", StringComparison.Ordinal);
			
			if(!text.Contains("$(", StringComparison.Ordinal))
				
				return;
			
			computes |= text.Contains("$([", StringComparison.Ordinal);
			
			foreach(Match reference in PropertyReference().Matches(text)) {
				
				referenced.Add(reference.Groups[1].Value);
				
				computes |= reference.Groups[2].Success;
			}
		}
		
		foreach(var (_, document) in files)
			foreach(var element in document.Descendants()) {
				
				// A condition puts nothing into a value, but MSBuild quotes one it cannot compare
				// (MSB4086) as it evaluated: for a message, a variable read there is read.
				foreach(var attribute in element.Attributes())
					if(notPaths || attribute.Name.LocalName != "Condition")
						Read(attribute.Value);
				
				foreach(var text in element.Nodes().OfType<XText>())
					Read(text.Value);
			}
		
		var values = new EnvironmentValues();
		
		if(referenced.Count == 0 && !everyVariable)
			
			return values;
		
		var environment = Environment.GetEnvironmentVariables();
		
		// The parts of the paths the environment names: a variable that is one of them (USERNAME
		// in USERPROFILE) names a place too.
		var pathParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		
		if(everyVariable || notPaths)
			foreach(System.Collections.DictionaryEntry variable in environment)
				if(variable.Value is string path && IsPathLike(path))
					foreach(var part in path.Split(['\\', '/', Path.PathSeparator], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
						pathParts.Add(part);
		
		foreach(System.Collections.DictionaryEntry variable in environment) {
			
			if(variable.Key is not string key || variable.Value is not string { Length: >= MinEnvironmentValueLength } held || exempt(key) || notSecret.Contains(key))
				continue;
			
			var isRead = referenced.Contains(key);
			
			if(!isRead && (!everyVariable || IsPathLike(held) || pathParts.Contains(held)))
				continue;
			
			// A variable no file reads is looked for in a message only when it is long: a short
			// word of the environment ('Console', a locale) is in file names and in MSBuild's own
			// sentences, and a token or a key is not short.
			if(notPaths && (IsPathLike(held) || pathParts.Contains(held) || !isRead && held.Length < MinUnreadLengthInText))
				continue;
			
			values.Add(held);
			
			if(Escaped().Replace(held, match => ((char) Convert.ToInt32(match.Groups[1].Value, 16)).ToString()) is var unescaped && unescaped != held && unescaped.Length >= MinEnvironmentValueLength)
				values.Add(unescaped);
			
			if(isRead && computes)
				values.Opaque = true;
		}
		
		return values;
	}

	/// <summary>
	///     The values to take out of a message MSBuild wrote about <paramref name="projectFiles"/>
	///     (#681): those of the variables their authored files read, paths left out. A load warning
	///     quotes what MSBuild could not use (<c>Invalid NuGet version string: '1.0-…'</c>), and
	///     stands in the answer beside the values <see cref="ReferencedEnvironment"/> withholds.
	///     Where the files read are not all that was evaluated, or the caller says so with
	///     <paramref name="everyVariable"/> (a project the message names could not be read), every
	///     variable that is no path counts as read. Only for text the server hands out as its own
	///     finding: a build's output is not covered, since a target prints what it likes.
	/// </summary>
	public static EnvironmentValues ReadInText(IEnumerable<string> projectFiles, SecurityBoundary boundary, Func<string, bool> exempt, bool everyVariable = false)
	{
		var files = new List<(string Path, XDocument Document)>();
		var seen  = new HashSet<string>(SecurityBoundary.PathComparer);
		var vouch = true;
		
		foreach(var projectFile in projectFiles) {
			
			var read = AuthoredFiles(projectFile, boundary, _ => true, out _, out var whole, out var unfollowed);
			
			foreach(var file in read)
				if(seen.Add(file.Path))
					files.Add(file);
			
			vouch &= whole && !unfollowed;
		}
		
		return ReferencedEnvironment(files, exempt, everyVariable: everyVariable || !vouch, notPaths: true);
	}
	
	// A directory or file that is there, a list of rooted paths (PATH), or a place on another
	// machine: what a variable holds that names a place, not a secret. A network path is taken
	// at its word: asking whether it is there can take seconds off the network (LOGONSERVER).
	static bool IsPathLike(string value)
	{
		var parts = value.Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		
		if(parts.Length == 0 || !parts.All(Path.IsPathRooted))
			
			return false;
		
		return parts.Length > 1
			|| value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal)
			|| Directory.Exists(value) || File.Exists(value);
	}
	
	// The lines of an output that say what went wrong, or all of it when none says so.
	static string ErrorLines(string output)
	{
		var errors = output.Split('\n')
			.Select(line => line.Trim())
			.Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase))
			.Take(3)
			.ToArray()
		;
		
		return errors.Length > 0 ? string.Join(" ", errors) : output;
	}
	
	static string Brief(string text) => text.Trim() is { Length: > 600 } longer ? longer[..600] + "…" : text.Trim();
	
	/// <summary>An <c>Import</c> element whose file is not there: the file that has it, its line, its <c>Project</c> as written, and the path that was looked for.</summary>
	public readonly record struct MissingImportPlace(string File, int Line, string Import, string Path);
	
	/// <summary>
	///     The imports of <paramref name="projectFile"/> that name a file which is not there and that a
	///     build is certain to fail on (MSB4019), read off the text (#707). The load says nothing of
	///     them: Roslyn's design-time build evaluates a project with missing imports passed over, so
	///     the project is loaded without whatever the file sets (symbols, a language version, package
	///     versions, analyzers) and counted as healthy, while every real build of it fails.
	///     <para>
	///         Only what the text settles is claimed. An import counts when neither it nor an
	///         element around it has a <c>Condition</c>, it is in no <c>Choose</c>, names no SDK, and
	///         its path is literal once <c>MSBuildThisFileDirectory</c>,
	///         <c>MSBuildProjectDirectory</c> and the load's global properties
	///         (<paramref name="globals"/>: a project file cannot set those, but for a file that takes
	///         one back with <c>TreatAsLocalProperty</c>, where none is filled in) are written out: no
	///         other property, no wildcard, no item or escape. It is reached from the project file,
	///         and from the <c>Directory.Build.*</c> files above it where
	///         <paramref name="directoryFiles"/> allows, the project names its SDK on its root
	///         element and no file read before them, nor the environment, names a switch for them, through imports that count themselves: what a condition may keep out is not
	///         read. A network path is not asked about, since that can stall a load.
	///     </para>
	///     <para>
	///         The files are the ones MSBuild read for the load a moment before, wherever they
	///         lie, and nothing of them is answered but the import that is missing.
	///     </para>
	/// </summary>
	public static List<MissingImportPlace> MissingImports(string projectFile, IReadOnlyDictionary<string, string> globals, bool directoryFiles)
	{
		var missing = new List<MissingImportPlace>();
		var seen    = new HashSet<string>(SecurityBoundary.PathComparer);
		var queue   = new Queue<string>();
		
		queue.Enqueue(projectFile);
		
		// The files MSBuild takes by their name, and what may keep it from them. A switch for them
		// is a property, set by the project, by a file read before the one it switches off, or by the
		// environment; whether it turns a file off is a value, and values are not read here. So
		// the props file is read only when the project file names no switch, and the two read
		// after it (targets, package versions) only when no file read until then names one.
		string[] above        = [];
		var      switched     = !directoryFiles || importSwitches.Any(name => Environment.GetEnvironmentVariable(name) is { Length: > 0 });
		var      keepsGlobals = true;
		
		while(seen.Count < MaxFiles) {
			
			if(queue.Count == 0) {
				
				if(switched || above.Length == 0)
					break;
				
				foreach(var later in above)
					queue.Enqueue(later);
				
				above = [];
				
				continue;
			}
			
			var path = queue.Dequeue();
			
			if(!seen.Add(path) || IsRemote(path))
				continue;
			
			XDocument document;
			
			try {
				document = FileReader.LoadXml(path, LoadOptions.SetLineInfo);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or XmlException) {
				continue;
			}
			
			switched |= document.Descendants().Any(element => importSwitches.Contains(element.Name.LocalName, StringComparer.OrdinalIgnoreCase));
			
			// Only for a project of an SDK, whose props and targets import those files: a project
			// without one imports what it names, and that may not be the common props.
			if(ReferenceEquals(path, projectFile) && !switched && document.Root?.Attribute("Sdk") is not null) {
				
				var files = DirectoryFilesAbove([projectFile]).ToArray();
				
				foreach(var props in files.Where(file => Path.GetFileName(file).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)))
					queue.Enqueue(props);
				
				above = [..files.Where(file => !Path.GetFileName(file).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))];
			}
			
			// A file that takes global properties back does so for what it imports as well, and the
			// order of this walk is not MSBuild's: from the first such file on, none is filled in.
			keepsGlobals &= document.Root?.Attribute("TreatAsLocalProperty") is null;
			
			var directory = Path.GetDirectoryName(path)!;
			
			// Where MSBuild takes an import: directly in the project, or in an ImportGroup there.
			foreach(var import in (document.Root?.Elements() ?? []).SelectMany(element => element.Name.LocalName == "ImportGroup" ? element.Elements().Prepend(element) : [element]).Where(element => element.Name.LocalName == "Import")) {
				
				if(import.Attribute("Sdk") is not null || ((string?) import.Attribute("Project"))?.Trim() is not { Length: > 0 } written)
					continue;
				
				if(import.AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null))
					continue;
				
				var project = written
					.Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
					.Replace("$(MSBuildProjectDirectory)", Path.GetDirectoryName(projectFile), StringComparison.OrdinalIgnoreCase)
				;
				
				if(keepsGlobals)
					foreach(var (name, value) in globals)
						project = project.Replace($"$({name})", value, StringComparison.OrdinalIgnoreCase);
				
				if(project.Contains("$(", StringComparison.Ordinal) || project.Contains("@(", StringComparison.Ordinal) || project.AsSpan().IndexOfAny(['*', '?', '%', ';']) >= 0)
					continue;
				
				string target;
				
				try {
					target = Path.GetFullPath(project.Replace('\\', Path.DirectorySeparatorChar), directory);
				}
				catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
					continue;
				}
				
				if(IsRemote(target))
					continue;
				
				if(File.Exists(target))
					queue.Enqueue(target);
				else
					missing.Add(new(path, ((IXmlLineInfo) import).LineNumber, written, target));
			}
		}
		
		return missing;
	}
	
	// The properties that say whether, and from where, the files above a project are imported.
	static readonly string[] importSwitches = [
		"ImportDirectoryBuildProps", "ImportDirectoryBuildTargets", "ImportDirectoryPackagesProps",
		"DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
	];
	
	// A share, or on Windows a drive letter that stands for one: asking whether a file is there
	// can take seconds off the network.
	static bool IsRemote(string path)
	{
		if(path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
			
			return true;
		
		if(!OperatingSystem.IsWindows() || Path.GetPathRoot(path) is not { Length: > 0 } root)
			
			return false;
		
		try {
			return new DriveInfo(root).DriveType == DriveType.Network;
		}
		catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException) {
			return false;
		}
	}
	
	static readonly string[] directoryFileNames = ["Directory.Build.props", "Directory.Packages.props", "Directory.Build.targets"];
	
	/// <summary>
	///     The files MSBuild takes by their name from the directories above a project: for each of
	///     <paramref name="projectFiles"/> and each name, the nearest one at or above the project's
	///     directory, where MSBuild stops too. Up to the top of the drive, whatever boundary the
	///     workspace has: these are the directories the load has just walked for the same names, and
	///     only whether a file is there is asked. Reading one is the boundary's to allow (#568).
	/// </summary>
	public static IEnumerable<string> DirectoryFilesAbove(IEnumerable<string> projectFiles)
	{
		// The projects of a solution share most of the way up, so each directory is asked once.
		var nearest = new Dictionary<string, string?>(SecurityBoundary.PathComparer);
		var walked  = new List<string>();
		var yielded = new HashSet<string>(SecurityBoundary.PathComparer);
		
		foreach(var projectFile in projectFiles)
			foreach(var name in directoryFileNames) {
				
				string? found = null;
				
				walked.Clear();
				
				for(var directory = Path.GetDirectoryName(projectFile); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory)) {
					
					var candidate = Path.Combine(directory, name);
					
					if(nearest.TryGetValue(candidate, out found))
						break;
					
					walked.Add(candidate);
					
					if(File.Exists(candidate)) {
						
						found = candidate;
						
						break;
					}
				}
				
				foreach(var candidate in walked)
					nearest[candidate] = found;
				
				if(found is not null && yielded.Add(found))
					yield return found;
			}
	}
	
	/// <summary>
	///     The authored files a property of <paramref name="projectFile"/> can be set in, loaded
	///     with their line numbers: see the type's remarks. A file that cannot be read or is not
	///     XML is left out.
	/// </summary>
	public static List<(string Path, XDocument Document)> AuthoredFiles(string projectFile, SecurityBoundary boundary)
		=> AuthoredFiles(projectFile, boundary, _ => true, out _, out _, out _)
	;
	
	/// <summary><see cref="AuthoredFiles(string, SecurityBoundary, Func{XElement, bool}, out HashSet{string}, out bool, out bool)"/> for a reader that does not ask about imports the walk could not follow.</summary>
	public static List<(string Path, XDocument Document)> AuthoredFiles(string projectFile, SecurityBoundary boundary, Func<XElement, bool> follows, out HashSet<string> followed, out bool whole)
		=> AuthoredFiles(projectFile, boundary, follows, out followed, out whole, out _)
	;
	
	/// <summary>
	///     <see cref="AuthoredFiles(string, SecurityBoundary)"/>, saying which of the files are reached
	///     without an <c>Import</c> element that <paramref name="follows"/> turns down (#603,
	///     <paramref name="followed"/>): a reader that claims what the files declare must not take a
	///     file a condition on its import keeps out, while what a file takes away again counts
	///     wherever it is. One walk for both, since each reads every file. Such a reader must also
	///     know when the list is short of a file that is there: <paramref name="whole"/> is false
	///     when one could not be read or was not XML, or when the walk stopped at its limit of files.
	///     <paramref name="unfollowed"/> is true when a file was named that the walk did not go to: an
	///     import whose path needs evaluating or holds a wildcard, or a file the boundary refuses
	///     (#538). What such a file holds is then not in the list, though MSBuild may have read it.
	/// </summary>
	public static List<(string Path, XDocument Document)> AuthoredFiles(string projectFile, SecurityBoundary boundary, Func<XElement, bool> follows, out HashSet<string> followed, out bool whole, out bool unfollowed)
	{
		whole      = true;
		unfollowed = false;
		
		// The imports that were not turned down, from the file that has them to the file they name.
		var taken = new List<(string From, string To)>();
		var roots = new List<string> { projectFile };
		
		var files = new List<(string Path, XDocument Document)>();
		var seen  = new HashSet<string>(SecurityBoundary.PathComparer);
		var queue = new Queue<string>();
		
		queue.Enqueue(projectFile);
		
		// Read below only when the boundary allows it: one above the workspace root is a file the
		// boundary trusts by itself (#568), since the build reads it wherever it is.
		foreach(var above in DirectoryFilesAbove([projectFile])) {
			
			queue.Enqueue(above);
			roots.Add(above);
		}
		
		while(queue.Count > 0 && files.Count < MaxFiles) {
			
			var path = queue.Dequeue();
			
			if(!seen.Add(path))
				continue;
			
			if(!boundary.IsPathAllowed(path)) {
				
				unfollowed = true;
				continue;
			}
			
			XDocument document;
			
			try {
				document = FileReader.LoadXml(path, LoadOptions.SetLineInfo);
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or XmlException) {
				
				whole = false;
				continue;
			}
			
			files.Add((path, document));
			
			var directory = Path.GetDirectoryName(path)!;
			
			foreach(var import in document.Descendants().Where(element => element.Name.LocalName == "Import")) {
				
				// An import from an SDK names a file of the SDK's, not one beside this file.
				if(import.Attribute("Sdk") is not null || ((string?) import.Attribute("Project"))?.Trim() is not { Length: > 0 } project)
					continue;
				
				project = project
					.Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
					.Replace("$(MSBuildProjectDirectory)", Path.GetDirectoryName(projectFile), StringComparison.OrdinalIgnoreCase)
				;
				
				// A path that needs evaluating, or a wildcard: not read off the text.
				if(project.Contains("$(", StringComparison.Ordinal) || project.Contains('*') || project.Contains('?')) {
					
					unfollowed = true;
					continue;
				}
				
				try {
					
					var target = Path.GetFullPath(project.Replace('\\', Path.DirectorySeparatorChar), directory);
					
					// The boundary first: a path the text names can be anywhere, a share included.
					if(!boundary.IsPathAllowed(target))
						unfollowed = true;
					
					else if(File.Exists(target)) {
						
						queue.Enqueue(target);
						
						if(follows(import))
							taken.Add((path, target));
					}
				}
				catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
					
					unfollowed = true;
				}
			}
		}
		
		// Stopped at the limit with files still to read.
		if(queue.Any(path => !seen.Contains(path)))
			whole = false;
		
		// From the project file and the files taken by their name, along the imports not turned
		// down: a file two imports name is followed when either of them is.
		followed = new(SecurityBoundary.PathComparer);
		
		var next = new Stack<string>(roots);
		
		while(next.TryPop(out var from))
			if(followed.Add(from))
				foreach(var (_, to) in taken.Where(import => SecurityBoundary.PathComparer.Equals(import.From, from)))
					next.Push(to);
		
		return files;
	}
	
	/// <summary>
	///     The elements of <paramref name="files"/> that set <paramref name="property"/>, in the
	///     order the files were found and the elements stand in them. <c>IsValue</c> (<c>is_value</c>) is said
	///     only where the element's text needs no evaluating.
	/// </summary>
	public static PropertySourceInfo[] Sources(List<(string Path, XDocument Document)> files, string property, string evaluated, string rootPath)
	{
		var sources = new List<PropertySourceInfo>();
		
		foreach(var (path, document) in files)
			foreach(var element in document.Descendants().Where(element =>
				element.Name.LocalName.Equals(property, StringComparison.OrdinalIgnoreCase)
				// Not a group inside a target: that is set when the target runs, and an evaluation
				// runs none. One inside a Choose is evaluated like any other.
				&& element.Parent is { Name.LocalName: "PropertyGroup" } group && !group.Ancestors().Any(ancestor => ancestor.Name.LocalName == "Target"))) {
				
				if(sources.Count == MaxSources)
					
					return [..sources];
				
				var text = element.Value.Trim();
				
				// A condition on the group holds for the element as much as its own, and so does
				// that of the When a group inside a Choose stands in.
				string?[] conditions = [
					(string?) element.Parent!.Parent?.Attribute("Condition") is { } when && element.Parent.Parent!.Name.LocalName == "When" ? when : null,
					(string?) element.Parent.Attribute("Condition"),
					(string?) element.Attribute("Condition")];
				
				sources.Add(new(
					Path.GetRelativePath(rootPath, path),
					((IXmlLineInfo) element).LineNumber,
					string.Join(" and ", conditions.Where(condition => !string.IsNullOrWhiteSpace(condition)).Select(condition => condition!.Trim())) is { Length: > 0 } condition ? condition : null,
					text.Length > MaxSourceLength ? text[..MaxSourceLength] + "…" : text,
					text.Contains("$(", StringComparison.Ordinal) || text.Contains("@(", StringComparison.Ordinal) ? null : string.Equals(text, evaluated.Trim(), StringComparison.Ordinal)));
			}
		
		return [..sources];
	}
}
