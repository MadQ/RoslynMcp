using System.Diagnostics.CodeAnalysis;

namespace RoslynMcp.Tools;

// Where a whole file is written, for roslyn_write_file and for its op in roslyn_multi_edit (#658):
// one rule for both, since a batch that created a file where the tool alone refuses to would be
// the way around the refusal.
internal abstract partial class RoslynMcpTool
{
	/// <summary>
	///     The path a whole file is written to: the file <paramref name="filePath"/> names, or
	///     where a new one is made. A path that names no file is created without
	///     <paramref name="createNew"/> when it has a directory and that directory exists (#637);
	///     a name alone, a missing directory and a path whose file name exactly one other file
	///     has are refused without it.
	/// </summary>
	/// <returns>
	///     <c>false</c> with one of the two errors: <paramref name="pathError"/> for a path that
	///     cannot be used, <paramref name="missing"/> for a file that is not there and is not
	///     created, which the tools answer as "file not found".
	/// </returns>
	protected bool TryResolveWriteTarget(string filePath, bool createNew, string rootPath, SecurityBoundary boundary,
		[NotNullWhen(true)] out string? fullPath, out PathErrorResult? pathError, out ErrorResult? missing)
	{
		(fullPath, missing) = (null, null);
		
		if(createNew)
			
			return TryResolveTargetPath(filePath, rootPath, boundary, out fullPath, out pathError);
		
		var existing = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
		
		// A path that names no file while one file of its name is elsewhere is not created
		// without being asked to: that file may be the one meant. The refusal names the way
		// on for a file that is new, which it used not to (#637).
		if(ambiguousFile is not null) {
			
			pathError = ambiguousFile.Error == NamedElsewhere
				? ambiguousFile with { Hint = $"{ambiguousFile.Hint} For a new file at this path, set createNew: true." }
				: ambiguousFile;
			
			return false;
		}
		
		pathError = null;
		
		if(existing is not null) {
			
			fullPath = existing;
			
			return true;
		}
		
		// A path that names no file, in a directory that exists, is created (#637). The
		// refusal came after the whole content had been sent, which was then sent a second
		// time; the answer's caution is what is left of the guard against a mistyped path.
		// A directory that is missing is still refused: a path that is wrong from its
		// first part on would otherwise make a tree. So is a name alone: that is how a file
		// that exists is named by the end of its path, and a mistyped one would become a
		// new file in the workspace root, which a project there compiles.
		if(string.IsNullOrEmpty(Path.GetDirectoryName(filePath))) {
			
			missing = new ErrorResult($"File not found: {filePath}. A name alone is not created, since it may be meant for a file that exists: give the new file's path from the workspace root, or set createNew: true.") { Hint = TakenFrom(filePath, rootPath) };
			
			return false;
		}
		
		if(!TryResolveTargetPath(filePath, rootPath, boundary, out var target, out pathError))
			
			return false;
		
		if(!Directory.Exists(Path.GetDirectoryName(target))) {
			
			missing = new ErrorResult($"File not found: {filePath}, and its directory does not exist. Set createNew: true to create the file together with its directory.") { Hint = TakenFrom(filePath, rootPath) };
			
			return false;
		}
		
		fullPath = target;
		
		return true;
	}
}
