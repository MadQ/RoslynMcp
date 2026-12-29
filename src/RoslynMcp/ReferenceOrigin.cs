using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace RoslynMcp;

/// <summary>
///     Where a referenced assembly comes from, as an agent needs it said (#602): the NuGet package
///     and its version, the framework, or the assembly alone. A type is asked about by the package
///     that brought it, and an assembly's own version (<c>13.0.0.0</c>) is not the package's
///     (<c>13.0.3</c>).
///     <para>
///         Read off the reference's path, which is all a compilation has: a package lies at
///         <c>&lt;id&gt;/&lt;version&gt;/lib|ref/…</c> with NuGet's own files beside that folder
///         (<c>.nupkg.metadata</c>, a nuspec), the framework's reference assemblies below a
///         <c>packs</c> directory of the SDK or in a package of a known name. A path of that shape
///         without NuGet's files is no package: a build output folder can be called anything.
///     </para>
/// </summary>
internal sealed record ReferenceOrigin(string Assembly, string AssemblyVersion, string? Package, string? PackageVersion, bool IsFramework)
{
	/// <summary>How the origin is written beside a name: <c>Newtonsoft.Json 13.0.3</c>, <c>System.Text.Json 10.0.0.0 (framework)</c>, <c>Legacy.Lib 1.0.0.0 (assembly)</c>.</summary>
	public string Label => Package is not null
		? $"{Package} {PackageVersion}"
		: $"{Assembly} {AssemblyVersion} ({(IsFramework ? "framework" : "assembly")})"
	;
	
	// The packages that are the framework's reference assemblies wherever they lie: below the
	// SDK's packs directory, or in the package cache for a framework the SDK does not carry.
	static readonly string[] FrameworkPackages = [
		"Microsoft.NETCore.App.Ref", "Microsoft.AspNetCore.App.Ref", "Microsoft.WindowsDesktop.App.Ref",
		"NETStandard.Library", "NETStandard.Library.Ref", "Microsoft.NETFramework.ReferenceAssemblies",
	];
	
	// Per path: the answer needs a look at the disk, and a search asks it for every assembly of
	// every call. A package folder does not turn into something else while the server runs.
	static readonly ConcurrentDictionary<string, (string? Package, string? Version, bool IsFramework)> byPath = new(SecurityBoundary.PathComparer);
	
	/// <summary>
	///     The origin of an assembly the compilation references from a file, or
	///     <see langword="null"/> for one it does not: the compilation's own, or another project of
	///     the solution, which is source.
	/// </summary>
	public static ReferenceOrigin? Of(Compilation compilation, IAssemblySymbol assembly)
	{
		if(compilation.GetMetadataReference(assembly) is not PortableExecutableReference { FilePath: { Length: > 0 } path })
			
			return null;
		
		// A path that could not be looked at is asked again: the failure may be of the moment.
		if(!byPath.TryGetValue(path, out var known) && Classify(path) is { } read)
			byPath.TryAdd(path, known = read);
		
		var (package, version, isFramework) = known;
		
		// The cache spells a package's folder in lower case; the assembly usually has the id as its author wrote it.
		if(package is not null && string.Equals(package, assembly.Identity.Name, StringComparison.OrdinalIgnoreCase))
			package = assembly.Identity.Name;
		
		return new(assembly.Identity.Name, assembly.Identity.Version.ToString(), package, version, isFramework);
	}
	
	static (string? Package, string? Version, bool IsFramework)? Classify(string path)
	{
		try {
			
			var parts = Path.GetFullPath(path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			
			// A framework package wherever its assemblies lie in it: NETStandard.Library has them
			// under build/netstandard2.0/ref, the .NET Framework's under build/.NETFramework/v4.8.
			for(var index = 0; index < parts.Length - 2; index++)
				if(IsVersion(parts[index + 1]) && IsFrameworkPackage(parts[index]))
					
					return (null, null, true);
			
			// From the file up: the nearest lib or ref folder with an id and a version above it.
			for(var index = parts.Length - 2; index >= 2; index--) {
				
				if(!parts[index].Equals("lib", StringComparison.OrdinalIgnoreCase) && !parts[index].Equals("ref", StringComparison.OrdinalIgnoreCase))
					continue;
				
				var (id, version) = (parts[index - 2], parts[index - 1]);
				
				if(!IsVersion(version))
					continue;
				
				if(index >= 3 && parts[index - 3].Equals("packs", StringComparison.OrdinalIgnoreCase))
					
					return (null, null, true);
				
				var folder = string.Join(Path.DirectorySeparatorChar, parts[..index]);
				
				// The nuspec of this package, not any: a folder of work called 2024 may hold one too.
				if(File.Exists(Path.Combine(folder, ".nupkg.metadata"))
					|| Directory.EnumerateFiles(folder, "*.nuspec").Any(file => Path.GetFileNameWithoutExtension(file).Equals(id, StringComparison.OrdinalIgnoreCase)))
					
					return (id, version, false);
			}
			
			// The .NET Framework's reference assemblies, and a runtime's own directory.
			var isFramework = path.Contains($"{Path.DirectorySeparatorChar}Reference Assemblies{Path.DirectorySeparatorChar}Microsoft{Path.DirectorySeparatorChar}Framework", StringComparison.OrdinalIgnoreCase)
				|| path.Contains($"{Path.DirectorySeparatorChar}shared{Path.DirectorySeparatorChar}Microsoft.", StringComparison.OrdinalIgnoreCase)
			;
			
			return (null, null, isFramework);
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
			
			// A path that cannot be looked at is an assembly of unknown origin for this answer, and is not kept.
			return null;
		}
	}

	/// <summary>
	///     Whether an analyzer at <paramref name="path"/> comes with the .NET SDK or the framework, and
	///     so with every project: below the SDK's own <c>Sdks</c> directory, or in one of the
	///     framework's packages.
	/// </summary>
	public static bool ComesWithSdk(string path)
	{
		var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		
		// Sdks where an SDK has it: below sdk/<version> of a dotnet installation, or below
		// Visual Studio's MSBuild directory. A folder of that name in a repository is the
		// user's own (#691), and its analyzers are ones the project chose.
		bool IsSdks(int index) => parts[index].Equals("Sdks", StringComparison.OrdinalIgnoreCase)
			&& parts[index + 1].StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
			&& (index >= 2 && IsVersion(parts[index - 1]) && parts[index - 2].Equals("sdk", StringComparison.OrdinalIgnoreCase)
				|| index >= 1 && parts[index - 1].Equals("MSBuild", StringComparison.OrdinalIgnoreCase));
		
		for(var index = 0; index < parts.Length - 2; index++)
			if(IsVersion(parts[index + 1]) && IsFrameworkPackage(parts[index]) || IsSdks(index))
				
				return true;
		
		return false;
	}
	
	static bool IsVersion(string part) => part.Length > 0 && char.IsAsciiDigit(part[0]);
	
	static bool IsFrameworkPackage(string id)
	{
		foreach(var known in FrameworkPackages)
			if(id.StartsWith(known, StringComparison.OrdinalIgnoreCase) && (id.Length == known.Length || id[known.Length] == '.'))
				
				return true;
		
		return false;
	}
}
