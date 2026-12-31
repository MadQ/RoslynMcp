using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace RoslynMcp.Tools;

// Where a build's output goes when a call names a folder for it (#660), for roslyn_build_project
// and for roslyn_run_tests (#662): one rule for both, since a test run that built into a folder
// the build tool refuses would be the way around the refusal.
internal abstract partial class RoslynMcpTool
{
	/// <summary>
	///     The folder a call names for what dotnet writes, as the boundary resolved it, so that what was
	///     approved is where it is written: for <c>artifactsPath</c>, and for the folder of the packages
	///     of <c>roslyn_pack_project</c> (#699). <paramref name="parameter"/> and <paramref name="example"/>
	///     are for the messages. Refused: a path outside the boundary, a file, and a path MSBuild reads
	///     as more than a path.
	/// </summary>
	protected bool TryResolveOutputFolder(string parameter, string example, string given, string projectPath, string rootPath, string buildDirectory,
		[NotNullWhen(true)] out string? folder, [NotNullWhen(true)] out SecurityBoundary? writable, [NotNullWhen(false)] out ToolResult? error)
	{
		folder = null;
		
		if(!TryResolveFileContext(projectPath, out _, out writable, out error))
			
			return false;
		
		string full;
		
		try {
			
			// A relative path is read from the root paths are reported from, as every tool
			// reads one (#626), where that names a place in this workspace; else from the
			// workspace's own root.
			var reported = Path.GetFullPath(given, rootPath);
			
			full = SecurityBoundary.IsUnderDirectory(reported, buildDirectory) ? reported : Path.GetFullPath(given, buildDirectory);
			
			// Read from the workspace's root, a path that begins with a directory of the
			// reported root would make that directory's name a second time, inside this
			// workspace: it was meant from the reported root, where it is another workspace's.
			// Only where the two roots differ, and not for a name the workspace has too: a
			// directory of that name in both is this workspace's.
			if(!SecurityBoundary.PathComparer.Equals(rootPath, buildDirectory) && !ReferenceEquals(full, reported) && !Path.IsPathRooted(given)
			   && given.Split('/', '\\').FirstOrDefault(part => part is not ("" or ".")) is { } first && first != ".."
			   && Directory.Exists(Path.Combine(rootPath, first)) && !Directory.Exists(Path.Combine(buildDirectory, first))) {
				
				error = new ErrorResult($"{parameter} '{given}' names a place below '{first}', which is not in the workspace being built.") {
					Hint = "Name a folder inside the workspace of the project or solution that is built, by its path from the root or as an absolute path."
				};
				
				return false;
			}
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or PathTooLongException) {
			
			error = new ErrorResult($"{parameter} '{given}' is no path: {ex.Message}");
			
			return false;
		}
		
		if(writable.ResolveAllowed(full) is not { } approved) {
			
			error = OutsideWorkspaceError(given, full, writable) with {
				Hint = $"{parameter} must be a folder inside the workspace: the build writes there. Name one below the workspace root, e.g. '{example}'."
			};
			
			return false;
		}
		
		if(File.Exists(approved)) {
			
			error = new ErrorResult($"{parameter} '{given}' is a file. Name a folder.");
			
			return false;
		}
		
		// The path reaches MSBuild as the value of a property, where a ';' or a ',' begins a
		// second one and '%xx' is unescaped: text the boundary approved as a folder's name
		// would send the output somewhere else. The rule BuildSettings has for a value.
		if(approved.AsSpan().IndexOfAny(";,\"%") >= 0 || approved.Contains("$(") || approved.Contains("@(") || approved.Any(char.IsControl)) {
			
			error = new ErrorResult($"The path of {parameter} '{given}', '{approved}', holds a character MSBuild reads as more than a path (one of ; , \" % $( @( or a control character).") {
				Hint = $"Name a folder whose path has none of them. Where the character is in the workspace's own path, no folder inside it can be named, and {parameter} cannot be used for this workspace."
			};
			
			return false;
		}
		
		folder = approved;
		
		return true;
	}
	
	/// <summary>
	///     The folder <paramref name="artifactsPath"/> names, as the boundary resolved it: the path
	///     handed to <c>dotnet --artifacts-path</c>, so that what was approved is where the build
	///     writes. Refused: a path outside the boundary, a file, a path MSBuild reads as more than
	///     a path, and a folder a project would compile the generated sources of
	///     (<see cref="MisplacedArtifacts"/>).
	/// </summary>
	protected bool TryResolveArtifacts(string artifactsPath, string projectPath, string rootPath, string buildDirectory, string? csprojPath, ToolScope scope,
		[NotNullWhen(true)] out string? artifacts, [NotNullWhen(false)] out ToolResult? error)
	{
		artifacts = null;
		
		if(!TryResolveOutputFolder("artifactsPath", ".artifacts/alt", artifactsPath, projectPath, rootPath, buildDirectory, out var approved, out var writable, out error))
			
			return false;
		
		// The projects the folder is judged against: the loaded ones, and the one that is
		// built where the workspace does not hold it. A workspace that is being reloaded at
		// this moment has none to show, and the target alone is judged.
		Solution? held = null;
		
		try {
			held = workspace.PeekSolution(projectPath);
		}
		catch(Exception ex) when(ex is InvalidOperationException or IOException) {
			scope.Record($"the loaded projects could not be read for artifactsPath: {ex.Message}");
		}
		
		var target = ResolvedTargetPath(projectPath, csprojPath);
		
		// A solution whose projects cannot be read has none to judge the folder against,
		// and unjudged it could lie in one of them.
		if(held is null && !target.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) {
			
			error = new ErrorResult("The workspace's projects could not be read at this moment, so artifactsPath could not be checked against their directories.") {
				Hint = "Call again; the workspace is probably being reloaded."
			};
			
			return false;
		}
		
		var projectFiles = (held?.Projects ?? []).Select(project => project.FilePath).OfType<string>()
			.Append(target)
			.Where(file => file.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
			.Distinct(SecurityBoundary.PathComparer)
		;
		
		if(MisplacedArtifacts(approved, buildDirectory, projectFiles, directory => writable.ResolveAllowed(directory)) is { } misplaced) {
			
			error = new ErrorResult($"artifactsPath '{artifactsPath}' {misplaced}") {
				Hint = "Name a folder whose name begins with a dot, or one below it, e.g. '.artifacts/alt': the default items of a project leave such folders out."
			};
			
			return false;
		}
		
		artifacts = approved;
		
		return true;
	}
	
	/// <summary>
	///     Why a folder is no place for a build's output (#660), or null. The default items of a
	///     project take every source file below its directory but the ones in its own bin and obj
	///     and in folders whose name begins with a dot; with an artifacts folder elsewhere below
	///     it, the files the build generates there (assembly attributes, global usings) are
	///     compiled by the project's next ordinary build and load, as duplicates.
	/// </summary>
	private protected static string? MisplacedArtifacts(string folder, string workspaceRoot, IEnumerable<string> projectFiles, Func<string, string?> resolved)
	{
		static bool Dotted(string part) => part.Length > 1 && part[0] == '.' && part != "..";
		
		// As the file system names them: a project's Bin is its bin where case does not count.
		var byName = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		
		// Below the workspace's root only: a workspace that itself lies in a directory of that
		// name is not refused for it.
		if(Path.GetRelativePath(workspaceRoot, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part.Equals(".git", byName)))
			
			return "is inside a .git directory.";
		
		foreach(var file in projectFiles) {
			
			if(Path.GetDirectoryName(file) is not { } written)
				continue;
			
			// The folder has its links resolved, so a project reached through a linked directory
			// is compared by where that leads as well.
			foreach(var directory in new[] { written, resolved(written) }.OfType<string>().Distinct(SecurityBoundary.PathComparer)) {
				
				if(!SecurityBoundary.IsUnderDirectory(Path.Combine(folder, "x"), directory))
					continue;
				
				var parts = Path.GetRelativePath(directory, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				
				if(!parts.Any(Dotted) && !parts[0].Equals("bin", byName) && !parts[0].Equals("obj", byName))
					
					return $"is in the directory of {Path.GetFileName(file)}, whose later builds would compile the source files this build generates there.";
			}
		}
		
		return null;
	}
}
