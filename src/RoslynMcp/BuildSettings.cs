using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace RoslynMcp;

/// <summary>
///     The configuration and the global properties a workspace is evaluated under (#603): what
///     <c>dotnet build -c X -p:Name=Value</c> says on a command line, for the loads, which had no
///     way to say it. A solution whose projects reference packages in one configuration and
///     projects in another was loaded in the default one, whatever had been restored, and every
///     namespace of the packages was an error.
///     <para>
///         Settled once per workspace, when it is first loaded, and used by every reload of it
///         and by every <c>dotnet</c> command run for it: a restore under another configuration
///         than the load's is the very state this exists to end. A changed setting applies to a
///         workspace loaded after it, so after <c>roslyn_reload</c>.
///     </para>
///     <para>
///         The values reach an MSBuild command line, and some come from a committed file, so each
///         is checked before it is kept: a name is an MSBuild property name, and a value holds
///         nothing that would set a second property or be expanded (<c>;</c>, <c>,</c>, a quote,
///         <c>$(</c>, <c>@(</c>, <c>%</c>). <c>Configuration</c> has its own setting, and
///         <c>TargetFramework</c> as a global property breaks every multi-targeted project, so
///         neither is taken as a property. No trust is asked for the file's values: loading a
///         solution runs its targets already, and whoever can commit the file can edit a project.
///     </para>
/// </summary>
internal sealed partial record BuildSettings(
	string? Configuration,
	string? ConfigurationSource,
	ImmutableArray<KeyValuePair<string, string>> Properties,
	string? PropertiesSource)
{
	/// <summary>The most properties one source may set.</summary>
	public const int MaxProperties = 20;
	
	const int MaxValueLength = 1000;
	
	/// <summary>Nothing set: a load as MSBuild evaluates a project by default.</summary>
	public static readonly BuildSettings None = new(null, null, [], null);
	
	// An MSBuild property name: no '.', which a name to read may hold (an item's metadata)
	// and MSBuild refuses in one to set (MSB4177). \z, not $: that also matches before a final
	// line break.
	[GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_\-]{0,99}\z")]
	private static partial Regex PropertyName();
	
	// A configuration name: no ';', ',' or '=', which would set a second property, no quote or space.
	[GeneratedRegex(@"\A[A-Za-z0-9_.+\-]{1,100}\z")]
	private static partial Regex ConfigurationName();
	
	/// <summary>
	///     Whether a property decides which of the files above a project MSBuild imports
	///     (<c>ImportDirectoryBuildProps=false</c>, <c>DirectoryBuildPropsPath</c>, and the same
	///     for the targets and the packages file). What reads those files as text, taking the
	///     default import for granted, then reads files the load did not.
	/// </summary>
	public bool ChangesImports
		=> Properties.Any(property => ImportProperties.Contains(property.Key, StringComparer.OrdinalIgnoreCase));
	
	static readonly string[] ImportProperties = [
		"ImportDirectoryBuildProps", "ImportDirectoryBuildTargets", "ImportDirectoryPackagesProps",
		"DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
	];
	
	// The properties MSBuild sets itself and refuses to have set, and the names of its elements.
	// Not every name that starts with MSBuild: MSBuildTreatWarningsAsErrors is one to set, and
	// MSBuildExtensionsPath and its kin are well-known, not reserved: a repository overrides
	// them to say where its own targets are.
	static readonly string[] Reserved = [
		"MSBuildProjectDirectory", "MSBuildProjectDirectoryNoRoot", "MSBuildProjectFile", "MSBuildProjectExtension",
		"MSBuildProjectFullPath", "MSBuildProjectName", "MSBuildProjectDefaultTargets", "MSBuildBinPath",
		"MSBuildToolsPath", "MSBuildToolsVersion", "MSBuildStartupDirectory", "MSBuildNodeCount",
		"MSBuildLastTaskResult", "MSBuildProgramFiles32", "MSBuildRuntimeType", "MSBuildVersion",
		"MSBuildAssemblyVersion", "MSBuildSemanticVersion", "MSBuildFileVersion", "MSBuildInteractive",
		"Project", "PropertyGroup", "ItemGroup", "ItemDefinitionGroup", "ImportGroup", "Import", "Target",
		"Choose", "When", "Otherwise", "UsingTask", "ProjectExtensions", "OnError", "Output", "Sdk",
	];
	
	/// <summary>Whether nothing is set.</summary>
	public bool IsNone => Configuration is null && Properties.IsEmpty;
	
	/// <summary>
	///     The solution file of a workspace that is a solution, else null (#697). No setting: it
	///     follows from what was loaded, and is here because it must reach the same two places the
	///     settings reach, the load and every <c>dotnet</c> command run for a project of it.
	///     MSBuild tells each project of a solution it builds which solution that is
	///     (<c>SolutionDir</c> and four more), and a project that imports
	///     <c>$(SolutionDir)Versions.targets</c> evaluates only with that. An <c>.slnx</c> is loaded
	///     project by project and a command on one project names no solution, so neither said it:
	///     the project loaded with MSBuild's failure and default options, and its build alone failed
	///     with MSB4019.
	/// </summary>
	public string? SolutionFile { get; init; }
	
	/// <summary>
	///     The properties MSBuild sets for the projects of a solution it builds, for
	///     <see cref="SolutionFile"/>: none without one, none of a name the session sets itself
	///     (but for the directory of an <c>.sln</c>, which the load has from Roslyn), and
	///     none whose value could not go on a command line as it is (<see cref="InvalidValue"/>),
	///     which leaves a solution in such a directory as it was before.
	/// </summary>
	public IEnumerable<KeyValuePair<string, string>> SolutionProperties()
	{
		if(SolutionFile is null || Path.GetDirectoryName(SolutionFile) is not { Length: > 0 } directory)
			
			yield break;
		
		// With the separator at its end, as MSBuild gives it: it is written directly before a file name.
		if(!Path.EndsInDirectorySeparator(directory))
			directory += Path.DirectorySeparatorChar;
		
		KeyValuePair<string, string>[] all = [
			new("SolutionDir", directory),
			new("SolutionPath", SolutionFile),
			new("SolutionName", Path.GetFileNameWithoutExtension(SolutionFile)),
			new("SolutionFileName", Path.GetFileName(SolutionFile)),
			new("SolutionExt", Path.GetExtension(SolutionFile)),
		];
		
		// All five or none: a project that asks whether it is built in a solution by one of them
		// ('$(SolutionName)' != '') and then reads another must not find the first without the second.
		if(all.Any(property => InvalidValue(property.Value) is not null))
			
			yield break;
		
		// A name the session sets is the session's. But for the directory of an .sln: Roslyn
		// opens that file itself and sets the directory over whatever the workspace was created
		// with, so the load has the solution's, and a command with the session's would evaluate
		// the project as the load did not.
		var roslynSetsDirectory = SolutionFile.EndsWith(".sln", StringComparison.OrdinalIgnoreCase);
		
		foreach(var property in all)
			if((roslynSetsDirectory && property.Key == "SolutionDir") || !Properties.Any(set => set.Key.Equals(property.Key, StringComparison.OrdinalIgnoreCase)))
				yield return property;
	}
	
	/// <summary>
	///     The settings for a workspace loaded from <paramref name="pathInProject"/>: the command
	///     line, then the environment (both in <see cref="ServerArgs"/>), then the project file.
	///     Each of the two settings is decided on its own, and the properties of the winning
	///     source replace the others whole, as an ignore list does.
	/// </summary>
	public static BuildSettings For(string pathInProject, FileLogger logger)
	{
		var args = ServerArgs.Current;
		
		// The file is asked only where it can still decide something: a lookup walks directories.
		var file = args.Configuration is null || args.Properties.IsEmpty
			? ProjectConfig.ForPath(pathInProject, logger)
			: ProjectConfig.Empty;
		
		var configuration = args.Configuration ?? file.Configuration;
		var properties    = args.Properties.IsEmpty ? file.Properties : args.Properties;
		
		if(configuration is null && properties.IsEmpty)
			
			return None;
		
		return new(
			configuration,
			configuration is null ? null : args.Configuration is not null ? args.ConfigurationSource : ProjectConfig.FileName,
			properties,
			properties.IsEmpty ? null : args.Properties.IsEmpty ? ProjectConfig.FileName : args.PropertiesSource);
	}
	
	/// <summary>Why <paramref name="value"/> is no configuration name, or null when it is one.</summary>
	public static string? InvalidConfiguration(string? value)
		=> value is not null && ConfigurationName().IsMatch(value)
			? null
			: "a configuration name is letters, digits, '_', '.', '+' and '-'";
	
	/// <summary>Why the property cannot be set, or null when it can.</summary>
	public static string? InvalidProperty(string? name, string? value)
	{
		if(name is null || !PropertyName().IsMatch(name))
			
			return "a property name is letters, digits, '_' and '-', starting with a letter or '_'";
		
		if(name.Equals("Configuration", StringComparison.OrdinalIgnoreCase))
			
			return "the configuration has a setting of its own";
		
		// MSBuild's own: set from outside, each fails the evaluation (MSB4004 for a reserved
		// property, and an element's name is no property), and so every load of every project.
		if(name.StartsWith("MSBuildThisFile", StringComparison.OrdinalIgnoreCase) || Reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
			
			return "the name is reserved by MSBuild";
		
		if(name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase) || name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase))
			
			return "a target framework set for every project breaks the ones that target several";
		
		return InvalidValue(value);
	}
	
	/// <summary>Why <paramref name="value"/> cannot be a property's value, or null when it can.</summary>
	public static string? InvalidValue(string? value)
	{
		if(value is null)
			
			return "a property needs a value";
		
		if(value.Length > MaxValueLength)
			
			return $"a value is at most {MaxValueLength} characters";
		
		// What would set a second property, end the argument, or be expanded by MSBuild in one of
		// the two ways the value reaches it (a command line, the workspace's property table) and
		// not in the other. A ',' is the first: a command line's -p: splits at it as at a ';'
		// ("x,TargetFramework=net48" set the property refused above, and "CS1591,CS0618" failed
		// every command with MSB1006), while the table took the value whole.
		if(value.AsSpan().IndexOfAny([';', ',', '"', '%']) >= 0 || value.Contains("$(", StringComparison.Ordinal) || value.Contains("@(", StringComparison.Ordinal) || value.Any(char.IsControl))
			
			return "a value holds no ';', ',', '\"', '%', '$(' or '@(' and no control character";
		
		return null;
	}
	
	/// <summary>
	///     The valid properties of <paramref name="entries"/>, a later one replacing an earlier of
	///     the same name, with a line in <paramref name="problems"/> for each that was left out.
	/// </summary>
	public static ImmutableArray<KeyValuePair<string, string>> Accept(IEnumerable<(string? Name, string? Value)> entries, string source, List<string> problems)
	{
		var accepted = new List<KeyValuePair<string, string>>();
		
		foreach(var (name, value) in entries) {
			
			if(InvalidProperty(name, value) is { } why) {
				
				problems.Add($"{source}: property '{name}' is not set: {why}");
				
				continue;
			}
			
			accepted.RemoveAll(kept => kept.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
			
			if(accepted.Count == MaxProperties) {
				
				problems.Add($"{source}: property '{name}' is not set: at most {MaxProperties} properties");
				
				continue;
			}
			
			accepted.Add(new(name!, value!));
		}
		
		return [..accepted];
	}
	
	/// <summary><c>Name=Value</c> split at its first <c>=</c>; a text without one has no value.</summary>
	public static (string? Name, string? Value) Split(string text)
	{
		var at = text.IndexOf('=');
		
		return at < 0 ? (text.Trim(), null) : (text[..at].Trim(), text[(at + 1)..].Trim());
	}
	
	/// <summary>The global properties for a workspace load.</summary>
	public Dictionary<string, string> GlobalProperties()
	{
		var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		
		if(Configuration is not null)
			properties["Configuration"] = Configuration;
		
		foreach(var (name, value) in Properties)
			properties[name] = value;
		
		// Also for an .sln, where Roslyn sets the directory alone.
		foreach(var (name, value) in SolutionProperties())
			properties[name] = value;
		
		return properties;
	}
	
	/// <summary>
	///     The same settings as arguments of a <c>dotnet</c> command, each one argument:
	///     <c>-p:Configuration=X</c> is what <c>-c X</c> says, and every command takes it, where
	///     <c>dotnet restore</c> and <c>dotnet msbuild</c> have no <c>-c</c>.
	///     <paramref name="configuration"/> is the one to pass, for a caller that was given
	///     another than the session's. <paramref name="target"/> is the file the command is run
	///     on: a project of a solution is told its solution (#697), and a solution is not, since
	///     MSBuild says that itself to the projects of a solution it is given.
	/// </summary>
	public IEnumerable<string> Arguments(string? configuration, string target)
	{
		if(configuration is not null)
			yield return $"-p:Configuration={configuration}";
		
		KeyValuePair<string, string>[] told = target.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
			? []
			: [..SolutionProperties()];
		
		// Not a name the solution's properties have: that is the directory of an .sln, which the
		// load has from the solution whatever the session sets.
		foreach(var (name, value) in Properties)
			if(!told.Any(property => property.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
				yield return $"-p:{name}={value}";
		
		foreach(var (name, value) in told)
			yield return $"-p:{name}={value}";
	}
	
	/// <summary>
	///     What to say when a <c>dotnet</c> command on a solution failed because the solution file
	///     has no such pair of configuration and platform (MSB4126) and the session set one of the
	///     two, or null when <paramref name="output"/> shows no such failure or the session set
	///     neither. A load takes each project on its own, so it succeeds under a configuration only
	///     the projects declare; a command on the solution asks the solution file first, and the
	///     remedy a hint named (a restore) then failed with MSBuild's words alone. The error is
	///     about the pair, so both are named: with a <c>Platform</c> property the configuration may
	///     well be one the solution has.
	/// </summary>
	public string? SolutionConfigurationHint(string output) => SolutionConfigurationHint(output, null);

	/// <summary>
	///     The same for a command given a configuration of its own (#670): the pair it names is the
	///     call's configuration with the session's platform, and either may be what the solution lacks.
	/// </summary>
	public string? SolutionConfigurationHint(string output, string? ofCall)
	{
		if(!output.Contains("MSB4126", StringComparison.Ordinal))
			
			return null;
		
		// Null where no such property is set: the default of the pair has no value.
		var platform      = Properties.FirstOrDefault(property => property.Key.Equals("Platform", StringComparison.OrdinalIgnoreCase)).Value;
		var configuration = ofCall ?? Configuration;
		
		if(configuration is null && platform is null)
			
			return null;
		
		var set = string.Join(" and ", ((string?[]) [
			configuration is null ? null : $"configuration '{configuration}' ({(ofCall is not null ? "the call's" : ConfigurationSource)})",
			platform is null ? null : $"platform '{platform}' ({PropertiesSource})",
		]).OfType<string>());
		
		return $"The solution file has no such pair of configuration and platform (MSB4126), and {(ofCall is not null ? "this build was given" : "the session sets")} {set}: "
			+ "a command on a whole solution needs the pair there, while the workspace loads each project on its own. "
			+ "Add it to the solution file, or pass a project file as projectPath.";
	}
	
	/// <summary>The settings in a line of the log or a hint: <c>configuration DebugRefs, Foo=1</c>.</summary>
	public string Describe()
		=> IsNone ? "default configuration" : string.Join(", ", ((string?[]) [
			Configuration is null ? null : $"configuration {Configuration}",
			..Properties.Select(property => $"{property.Key}={property.Value}"),
		]).OfType<string>());
}
