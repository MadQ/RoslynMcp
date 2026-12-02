using Microsoft.CodeAnalysis;
using System.Text.Json;

namespace RoslynMcp;

internal sealed partial class WorkspaceManager
{
	sealed partial class WorkspaceInstance
	{
		/// <summary>
		///     Finds the projects that loaded with only part of their package references (#456), by
		///     comparing what each resolved with what its restore said it would get.
		///     <para>
		///         <c>project.assets.json</c> lists, per target framework, the compile-time assemblies
		///         of every package: what the build hands the compiler after conditions, asset
		///         exclusions and package pruning. A design-time build that came up short has metadata
		///         references for fewer of them.
		///     </para>
		///     <para>
		///         Assemblies are compared by file name, not by path. The SDK's conflict resolution
		///         replaces a package's assembly with the framework's own copy of it when that is as
		///         new, so the path the assets file names is often not the one referenced, while an
		///         assembly of that name still is. Only packages are compared: a framework reference
		///         is in no package, and a project is a project reference.
		///     </para>
		///     <para>
		///         Where the comparison cannot be made, nothing is found: no assets file (a project
		///         that was never restored is reported as that), a file that cannot be read, a target
		///         framework the file does not name the way the project does. A finding makes the
		///         workspace unhealthy and is worth a reload, so a doubt must not be one.
		///     </para>
		///     <para>
		///         Known to be reported though intended: a build that takes a package's assembly out
		///         of its references itself, in a target of its own. The assets file still lists it.
		///     </para>
		///     A type of its own because it needs nothing of the workspace but the solution it is
		///     handed.
		/// </summary>
		static class ReferenceCheck
		{
			/// <summary>
			///     The projects of <paramref name="solution"/> that lack a compile-time assembly of
			///     their packages. <paramref name="compared"/> counts the projects that could be
			///     compared, <paramref name="assetsFiles"/> the files read for them: the targets of a
			///     multi-targeted project share one. <paramref name="foreign"/> counts the projects left
			///     out because their assets file names another project file: the right answer for two
			///     project files in one directory, and the sign of a check that is off for a workspace
			///     opened under another spelling of its path than the restore saw (a substituted drive,
			///     a junction, a copied tree).
			/// </summary>
			public static PartialReferences[] Find(Solution solution, out int compared, out int assetsFiles, out int foreign)
			{
				var read  = new Dictionary<string, AssetsFile?>(SecurityBoundary.PathComparer);
				var found = new List<PartialReferences>();
				
				compared = 0;
				foreign  = 0;
				
				// The project files that are several projects: one per target framework.
				var multiTargeted = solution.Projects
					.Where(project => project.FilePath is not null)
					.GroupBy(project => project.FilePath!, SecurityBoundary.PathComparer)
					.Where(group => group.Skip(1).Any())
					.Select(group => group.Key)
					.ToHashSet(SecurityBoundary.PathComparer)
				;
				
				foreach(var project in solution.Projects) {
					
					// A project with no references at all is the finding next to this one.
					if(project.MetadataReferences.Count == 0)
						continue;
					
					if(FindAssetsFile(project).Path is not { } path)
						continue;
					
					if(!read.TryGetValue(path, out var assets))
						read[path] = assets = AssetsFile.TryRead(path);
					
					// The file found is the one in the project's directory or above its output, and two
					// project files can share a directory: one that restores elsewhere would be compared
					// with the other's packages. A file that names its project must name this one.
					if(assets is null)
						continue;
					
					if(assets.ProjectPath is { } owner && !SecurityBoundary.PathComparer.Equals(owner, project.FilePath)) {
						
						foreign++;
						
						continue;
					}
					
					if(assets.TargetOf(project.Name, multiTargeted.Contains(project.FilePath!)) is not { } expected)
						continue;
					
					compared++;
					
					var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					
					foreach(var reference in project.MetadataReferences)
						if(reference is PortableExecutableReference { FilePath: { Length: > 0 } file })
							referenced.Add(Path.GetFileName(file));
					
					var missing = expected.Where(assembly => !referenced.Contains(assembly.FileName)).ToArray();
					
					if(missing.Length == 0)
						continue;
					
					string[] names = [..missing
						.Select(assembly => assembly.FileName)
						.Distinct(StringComparer.OrdinalIgnoreCase)
						.Order(StringComparer.OrdinalIgnoreCase)];
					
					var expectedNames = expected.Select(assembly => assembly.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
					
					// One file gone is enough for "restore": a package the cache lost can cost a project
					// the assemblies of its other packages too, and the reload after a restore heals
					// whatever else was short.
					found.Add(new(ProjectKey.Of(project), expectedNames, names, missing.Any(assets.IsGone)));
				}
				
				assetsFiles = read.Count;
				
				return [..found];
			}
			
			/// <summary>
			///     The packages <paramref name="project"/> declares that its restore does not hold (#603): a
			///     <c>PackageReference</c> in the files a person edits whose id is in no target of the
			///     project's assets file. A solution whose projects reference packages under one
			///     configuration and projects under another was restored under the second and loaded
			///     under the first: every project had an assets file and every reference it listed, so
			///     the load was healthy, and the first sign was 485 errors for the packages' namespaces.
			///     <para>
			///         Read off the text, as <see cref="DeclaresPackages"/> reads it, so a condition is
			///         not evaluated by MSBuild. A wrong "not restored" here would explain real errors
			///         away, so only what the text settles counts: an element under no condition, under
			///         a plain comparison of the target framework with one the assets file has a target
			///         for (a shared props file's package for net48 is none of a net10.0 project's), or
			///         under a plain comparison of the configuration, judged for
			///         <paramref name="configuration"/>. A package under any other condition (a property
			///         of a shared props file, say, that only test projects set) is left out, and so is
			///         a file reached only through an import under such a condition, and a package any
			///         <c>Remove</c> names, whatever that is under and whichever of the files read it
			///         is in (an import by a path that needs evaluating is not among them). Empty
			///         where nothing can be said: no assets file, one that names another project, a file
			///         that cannot be read, a <c>Remove</c> that needs evaluating.
			///     </para>
			/// </summary>
			public static string[] DeclaredNotRestored(Project project, SecurityBoundary boundary, string configuration)
			{
				if(project.FilePath is not { } projectFile || FindAssetsFile(project).Path is not { } path || AssetsFile.TryReadKept(path) is not { } assets)
					
					return [];
				
				if(assets.ProjectPath is { } owner && !SecurityBoundary.PathComparer.Equals(owner, projectFile))
					
					return [];
				
				try {
					
					static System.Xml.Linq.XElement[] References(IEnumerable<System.Xml.Linq.XDocument> documents) => [..documents
						.SelectMany(document => document.Descendants())
						.Where(element => element.Name.LocalName == "PackageReference")];
					
					// A legacy project by its own file only, for the reason DeclaresPackages gives.
					var legacy = MSBuildBootstrap.DetectProjectStyle(projectFile) == WorkspaceMode.Vs;
					
					IEnumerable<System.Xml.Linq.XDocument> own = legacy && boundary.IsPathAllowed(projectFile) ? [FileReader.LoadXml(projectFile)] : [];
					
					var whole    = true;
					var followed = new HashSet<string>(SecurityBoundary.PathComparer);
					
					// Every file once, with which of them the text settles are read.
					List<(string Path, System.Xml.Linq.XDocument Document)> files = legacy ? []
						: Tools.ProjectEvaluation.AuthoredFiles(projectFile, boundary, import => Applies(import, configuration, assets), out followed, out whole);
					
					// A file that is there and was not read (held by an editor mid-save, malformed, past
					// the walk's limit) may hold the Remove or the condition that says otherwise.
					if(!whole)
						
						return [];
					
					// What is declared: only in the files the text settles are read.
					var references = References(legacy ? own : files.Where(file => followed.Contains(file.Path)).Select(file => file.Document));
					
					// What is taken out again: in every file, one behind a conditional import included,
					// and whatever condition the Remove is under. Whether it applies is MSBuild's to
					// say, and a package it may have removed is not claimed.
					var removes = Array.FindAll(
						References(legacy ? own : files.Select(file => file.Document)),
						element => element.Attribute("Remove") is not null);
					
					// A Remove that needs evaluating (@(PackageReference), a property, a wildcard) may
					// take out any of them, so nothing is claimed.
					if(removes.Any(element => NeedsEvaluating((string) element.Attribute("Remove")!)))
						
						return [];
					
					var removed = removes.SelectMany(element => Ids(element, "Remove")).ToHashSet(StringComparer.OrdinalIgnoreCase);
					
					return [..references
						.Where(element => Applies(element, configuration, assets))
						.SelectMany(element => Ids(element, "Include"))
						.Distinct(StringComparer.OrdinalIgnoreCase)
						.Where(id => !removed.Contains(id) && !assets.Libraries.Contains(id))
						.Order(StringComparer.OrdinalIgnoreCase)];
				}
				catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException) {
					
					return [];
				}
			}
			
			// The ids an attribute of a PackageReference names outright: nothing that needs evaluating.
			static IEnumerable<string> Ids(System.Xml.Linq.XElement element, string attribute)
				=> ((string?) element.Attribute(attribute) ?? "")
					.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Where(id => !NeedsEvaluating(id))
			;
			
			static bool NeedsEvaluating(string value) => value.IndexOfAny(['$', '@', '%', '*', '?']) >= 0;
			
			// '$(Configuration)' == 'Debug', with either operator and either side first.
			static readonly System.Text.RegularExpressions.Regex PlainComparison = new(
				@"^\s*'(?<left>[^']*)'\s*(?<operator>==|!=)\s*'(?<right>[^']*)'\s*$",
				System.Text.RegularExpressions.RegexOptions.CultureInvariant);
			
			/// <summary>
			///     Whether the text settles that an element takes part under <paramref name="configuration"/>:
			///     every condition on it and above it is a plain comparison of one property with a value,
			///     <c>'$(Configuration)' == 'Debug'</c> with either operator and either side first, that holds.
			///     The configuration is judged as given. A target framework is settled only by <c>==</c> with a
			///     framework <paramref name="assets"/> has a target for: the libraries compared with are those
			///     of every target, so that the package is one of them is all that is asked, and a framework
			///     the project does not target (a shared props file's package for net48) would be claimed
			///     for a restore that never owed it. Anything else is not settled and counts as no: a
			///     branch of a <c>Choose</c>, an element inside a <c>Target</c>, a function call, and a property side that is more than the property
			///     (<c>'$(Configuration)|$(Platform)'</c>, <c>'$(Configuration)|AnyCPU'</c>).
			/// </summary>
			static bool Applies(System.Xml.Linq.XElement element, string configuration, AssetsFile assets)
			{
				foreach(var at in element.AncestorsAndSelf()) {
					
					// A target may never run, and a When is taken only when no When before it was.
					if(at.Name.LocalName is "Otherwise" or "When" or "Target")
						
						return false;
					
					if(((string?) at.Attribute("Condition"))?.Trim() is not { Length: > 0 } condition)
						continue;
					
					if(PlainComparison.Match(condition) is not { Success: true } comparison)
						
						return false;
					
					var (left, right) = (comparison.Groups["left"].Value.Trim(), comparison.Groups["right"].Value.Trim());
					
					// The side that is not the property is the value compared with.
					var (property, value) = left.StartsWith("$(", StringComparison.Ordinal) ? (left, right) : (right, left);
					
					if(value.Contains("$(", StringComparison.Ordinal))
						
						return false;
					
					var equal = comparison.Groups["operator"].Value == "==";
					
					if(property.Equals("$(Configuration)", StringComparison.OrdinalIgnoreCase)) {
						
						if(value.Equals(configuration, StringComparison.OrdinalIgnoreCase) != equal)
							
							return false;
					}
					else if(!property.Equals("$(TargetFramework)", StringComparison.OrdinalIgnoreCase) || !equal || !assets.Targets(value))
						
						return false;
				}
				
				return true;
			}
			
			/// <summary>A compile-time assembly of a package: its file name, and where the package has it.</summary>
			readonly record struct Assembly(string FileName, string PackagePath, string Asset);
			
			/// <summary>What the check takes from one assets file: the assemblies per target, and the folders packages are in.</summary>
			sealed class AssetsFile
			{
				// By the target's name in the file, for the targets without a runtime identifier.
				readonly Dictionary<string, Assembly[]> targets = new(StringComparer.OrdinalIgnoreCase);
				
				// The name a project gives a target framework (its TargetFramework value) to the
				// target's name in the file, where the file says they differ.
				readonly Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
				
				readonly List<string> packageFolders = [];
				
				/// <summary>The ids of the libraries the restore resolved, packages and projects, over every target.</summary>
				public HashSet<string> Libraries { get; } = new(StringComparer.OrdinalIgnoreCase);
				
				/// <summary>
				///     Whether the restore has a target for a framework, by the target's name in the file or
				///     the name the project gives it. No for a file whose targets are named in full
				///     (<c>.NETFramework,Version=v4.8</c>, as older SDKs wrote them) and asked by the short
				///     name: a package under such a condition is then not claimed, which is the answer
				///     that hides nothing.
				/// </summary>
				public bool Targets(string framework) => targets.ContainsKey(framework) || aliases.ContainsKey(framework);
				
				/// <summary>The project file the restore that wrote the file was for, where the file says.</summary>
				public string? ProjectPath { get; private set; }
				
				// The files last read for an answer, with what each was when it was read. An answer
				// that explains errors asks for the same few files call after call, and an assets
				// file is megabytes of JSON. Not the load's reads: those are every project of a
				// solution, once.
				static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, long Length, AssetsFile File)> kept = new(SecurityBoundary.PathComparer);
				
				const int MaxKept = 32;
				
				/// <summary>
				///     <see cref="TryRead"/>, with the answer kept while the file has the write time and
				///     the length it had: a restore writes it anew.
				/// </summary>
				public static AssetsFile? TryReadKept(string path)
				{
					DateTime written;
					long     length;
					
					try {
						
						var info = new FileInfo(path);
						
						(written, length) = (info.LastWriteTimeUtc, info.Length);
					}
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
						
						return null;
					}
					
					if(kept.TryGetValue(path, out var held) && held.Written == written && held.Length == length)
						
						return held.File;
					
					if(TryRead(path) is not { } file)
						
						return null;
					
					// Emptied whole at the limit: which entry was asked for last is not worth tracking
					// for a cache that a solution's few short projects fill.
					if(kept.Count >= MaxKept)
						kept.Clear();
					
					kept[path] = (written, length, file);
					
					return file;
				}
				
				/// <summary>
				///     The file, or null when it cannot be read or is not what an assets file looks
				///     like: the comparison is then not made.
				/// </summary>
				public static AssetsFile? TryRead(string path)
				{
					try {
						
						using var document = JsonDocument.Parse(FileReader.ReadAllBytes(path, FileReader.DocumentLimit));
						
						var root = document.RootElement;
						
						if(!Object(root, "targets", out var targetList) || !Object(root, "libraries", out var libraries))
							
							return null;
						
						var file = new AssetsFile();
						
						// "Humanizer.Core/2.14.1": the id is what a project file names.
						foreach(var library in libraries.EnumerateObject())
							file.Libraries.Add(library.Name.IndexOf('/') is > 0 and var slash ? library.Name[..slash] : library.Name);
						
						foreach(var target in targetList.EnumerateObject()) {
							
							// "net10.0/win-x64": the same compile-time assemblies as "net10.0", for a
							// runtime. A project is matched to the target without one.
							if(target.Name.Contains('/') || target.Value.ValueKind != JsonValueKind.Object)
								continue;
							
							var assemblies = new List<Assembly>();
							
							foreach(var library in target.Value.EnumerateObject()) {
								
								if(!String(library.Value, "type", out var type) || type != "package" || !Object(library.Value, "compile", out var compile))
									continue;
								
								// Where the package is below a package folder; the library's name and
								// version in lower case where the file does not say.
								var packagePath = Object(libraries, library.Name, out var entry) && String(entry, "path", out var known)
									? known
									: library.Name.ToLowerInvariant();
								
								foreach(var asset in compile.EnumerateObject()) {
									
									var fileName = asset.Name[(asset.Name.LastIndexOf('/') + 1)..];
									
									// "_._" stands for "nothing for this framework"; anything else that
									// is no assembly is not referenced either.
									if(fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
										assemblies.Add(new(fileName, packagePath, asset.Name));
								}
							}
							
							file.targets[target.Name] = [..assemblies];
						}
						
						if(Object(root, "project", out var project) && Object(project, "frameworks", out var frameworks))
							foreach(var framework in frameworks.EnumerateObject())
								if(String(framework.Value, "targetAlias", out var alias) && file.targets.ContainsKey(framework.Name))
									file.aliases[alias] = framework.Name;
						
						if(Object(root, "project", out project) && Object(project, "restore", out var restore) && String(restore, "projectPath", out var projectPath))
							file.ProjectPath = projectPath;
						
						if(Object(root, "packageFolders", out var folders))
							foreach(var folder in folders.EnumerateObject())
								file.packageFolders.Add(folder.Name);
						
						return file;
					}
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
						
						return null;
					}
				}
				
				/// <summary>
				///     The assemblies of the target a project is built for, or null when the file does
				///     not say which that is. A multi-targeted project is one project per framework,
				///     named <c>Foo(net8.0)</c>, and gets the target of that name or none: a file from
				///     before a framework was added holds one target, which is not that framework's. A
				///     project with one framework has the file's one target, whatever its name ends in
				///     (<c>Foo (Legacy)</c>).
				/// </summary>
				public Assembly[]? TargetOf(string projectName, bool multiTargeted)
				{
					if(!multiTargeted)
						
						return targets.Count == 1 ? targets.Values.First() : null;
					
					var open = projectName.LastIndexOf('(');
					
					if(open < 0 || !projectName.EndsWith(')'))
						
						return null;
					
					var framework = projectName[(open + 1)..^1];
					
					if(targets.TryGetValue(framework, out var named))
						
						return named;
					
					return aliases.TryGetValue(framework, out var target) ? targets[target] : null;
				}
				
				/// <summary>
				///     Whether an assembly is in no package folder any more. Unknown counts as still
				///     there: "gone" changes the advice from a reload to a restore, and ends the retries.
				/// </summary>
				public bool IsGone(Assembly assembly)
				{
					if(packageFolders.Count == 0)
						
						return false;
					
					try {
						
						foreach(var folder in packageFolders)
							if(File.Exists(Path.Combine(folder, assembly.PackagePath, assembly.Asset)))
								return false;
						
						return true;
					}
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException) {
						
						return false;
					}
				}
				
				static bool Object(JsonElement element, string name, out JsonElement value) =>
					element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
				
				static bool String(JsonElement element, string name, out string value)
				{
					value = element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
						? property.GetString() ?? ""
						: "";
					
					return value.Length > 0;
				}
			}
		}
	}
}
