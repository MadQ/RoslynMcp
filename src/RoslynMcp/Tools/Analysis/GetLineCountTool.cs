using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class GetLineCountTool : RoslynMcpTool
{
    public GetLineCountTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }

    [McpServerTool(Name = "roslyn_get_line_count", ReadOnly = true, Title = "Get Line Count", OpenWorld = false, Idempotent = true)]
    [Description(
        "Returns the line count for one or more files — useful for gauging file size before deciding " +
        "whether to read the full content with roslyn_read_file. " +
        "Accepts a comma-separated list of paths for efficient batch queries in a single call. " +
        "Tracked Roslyn text documents are counted from the in-memory workspace; untracked files are read " +
        "from disk, so counts reflect the saved state for untracked files. Either way a count is the total_lines " +
        "roslyn_read_file reports for the file (every line break it counts: CRLF, CR, LF, U+0085, U+2028 and U+2029; an empty file is one line). " +
        "Files not found return a null count with a per-entry error message rather than failing the " +
        "whole request — safe to use on mixed lists where some files may be absent.")]
    public async Task<object> GetLineCount(
		[Description("Relative file path or comma-separated list of paths, e.g. 'WorkspaceManager.cs' or 'Foo.cs,Bar.cs,appsettings.json'. Paths are trimmed of whitespace.")] string filePaths,
		[Description(OptionalProjectPathDescription)] string? projectPath = null)
	{
		using var scope = BeginTool("roslyn_get_line_count", filePaths);
		
		// Not anchored to a file: the list can span projects, and every path is counted from the
		// solution or disk. The not-on-disk compilation fallback below needs one project per path, which
		// it resolves per entry when projectPath is a solution.
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveFileContext(projectPath, out var rootPath, out var boundary, out var resolveError))
			
			return scope.Error(resolveError);
		
		// Soft resolve: a file on disk counts correctly with no workspace at all, so a transient load
		// failure must degrade to the disk path rather than failing the whole batch. Resolved once and
		// reused for every path, so each entry is classified against one snapshot (#288).
		var solution = TryResolveSolution(projectPath, out var resolved, out _) ? resolved : null;
		
		var paths    = filePaths
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
		;
		
		var results = new List<object>(paths.Length);
		
		foreach(var filePath in paths) {
			
			var normalized = NormalizePath(filePath);
			var fullPath   = ResolveFilePath(filePath, rootPath, boundary, PathUse.Read, out var ambiguousOnDisk);
			
			var refused    = ambiguousOnDisk is { Error: OutsideWorkspace } ? ambiguousOnDisk : null;
			
			if(fullPath is not null) {
				
				var textDocument = solution is not null
					? WorkspaceTextDocumentInfo.Resolve(solution, fullPath).GetDocument(solution)
					: null;
				
				if(textDocument is not null) {
					
					var text = await textDocument.GetTextAsync();
					
					results.Add(new LineCountEntry(Path.GetRelativePath(rootPath, textDocument.FilePath ?? fullPath), text.Lines.Count, null));
				}
				else {
					
					try {
						
						var lineCount = await CountLinesAsync(fullPath);
						results.Add(new LineCountEntry(Path.GetRelativePath(rootPath, fullPath), lineCount, null));
					}
					catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
						
						var held = FileReader.IsHeldByAnotherHandle(ex) ? $" {HeldFileHint}" : "";
						
						results.Add(new LineCountEntry(filePath, null, ex.Message + held));
					}
				}
				
				continue;
			}
			
			if(IsCSharpSourcePath(normalized)) {
				
				// For a solution — the default one, or one given — the project that holds this file: a
				// suffix-only name such as 'Dup.cs' may live in any of its projects (#376).
				if(!TryResolveProjectArg(projectPath, filePath, out var entryProject, out var entryError)) {
					
					results.Add(new LineCountEntry(filePath, null, entryError is PathErrorResult { FoundIn: { } projects }
						? $"ambiguous: in {string.Join(", ", projects.Select(Path.GetFileName))}"
						: entryError.Error ?? "project not resolved"));
					continue;
				}
				
				// One entry's failure is that entry's answer: the rest of the batch still counts.
				if(!TryGetCompilation(entryProject, out var compilation, out var error)) {
					
					results.Add(new LineCountEntry(filePath, null, error.Error ?? "project not resolved"));
					continue;
				}
				
				// A path the boundary refuses (#575) is counted only from a document the workspace
				// holds at exactly that path: one whose path only ends the same way is another file.
				if(refused is not null) {
					
					var held = ExactTree(compilation, filePath, rootPath);
					
					results.Add(held is null
						? new LineCountEntry(filePath, null, refused.Message)
						: new LineCountEntry(Path.GetRelativePath(rootPath, held.FilePath), (await held.GetTextAsync()).Lines.Count, null));
					continue;
				}
				
				var tree = FindSyntaxTree(compilation, filePath, entryProject, rootPath, out var ambiguous);
				
				if(ambiguous.Length > 0) {
					
					results.Add(new LineCountEntry(filePath, null, $"ambiguous: matches {string.Join(", ", ambiguous)}"));
					continue;
				}
				
				if(tree is null) {
					
					results.Add(new LineCountEntry(filePath, null, "not found in compilation"));
					continue;
				}
				
				var text = await tree.GetTextAsync();
				
				results.Add(new LineCountEntry(Path.GetRelativePath(rootPath, tree.FilePath), text.Lines.Count, null));
				
				continue;
			}
			
			// A C# file was looked for in the compilation above, where a project may hold one
			// of the files a path ends; for any other file the files on disk are all there is.
			results.Add(new LineCountEntry(filePath, null, refused is not null
				? refused.Message
				: ambiguousOnDisk is { FoundIn: { } several }
					? $"ambiguous: matches {string.Join(", ", several)}"
					: "file not found on disk"));
		}
		
		var total      = results.Count;
		var filesArr   = results.ToArray();
		
		return scope.Outcome($"{total} file(s)", new LineCountResult(
			Files: filesArr)
		{
			Caution = AdhocCaution(projectPath)
		});
	}

    /// <summary>
    ///     Counts lines as <c>SourceText</c> and <c>TextLineReader</c> number them, the count
    ///     <c>roslyn_read_file</c> reports as <c>total_lines</c>: a line ends at CR LF, CR, LF,
    ///     U+0085, U+2028 or U+2029, and what follows the last break is a line, so N breaks are
    ///     N + 1 lines and an empty file is one. Counting LF bytes gave a file with CR line ends
    ///     one line, and a UTF-16 file a count of its byte pattern.
    /// </summary>
    /// <remarks>
    ///     Not <c>TextLineReader</c> itself: its line limit would refuse to count a file without
    ///     line breaks, which a count streams through a fixed buffer and keeps nothing of. Decoded
    ///     as <c>FileReader.OpenLines</c> decodes (byte order mark, else UTF-8).
    /// </remarks>
    private static async Task<int> CountLinesAsync(string fullPath)
    {
        const char NextLine           = (char) 0x0085;
        const char LineSeparator      = (char) 0x2028;
        const char ParagraphSeparator = (char) 0x2029;

        var buffer    = new char[8192];
        var lineCount = 1;
        var afterCr   = false;

        // Shared with writers: a count is never written back, so a log another program is still
        // writing can be counted (#349).
        await using var stream = FileReader.OpenForCount(fullPath);
        using var reader       = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        int read;

        while((read = await reader.ReadAsync(buffer)) > 0) {

            for(var i = 0; i < read; i++) {

                var c = buffer[i];

                // The LF of a CR LF ends the line the CR already ended, also across two buffers.
                if(c == '\n' && afterCr) {

                    afterCr = false;
                    continue;
                }

                afterCr = c == '\r';

                if(c is '\r' or '\n' or NextLine or LineSeparator or ParagraphSeparator)
                    lineCount++;
            }
        }

        return lineCount;
    }
}
