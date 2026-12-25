using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

[McpServerToolType]
internal sealed class GetMemberBodyTool : RoslynMcpTool
{
	public GetMemberBodyTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache) : base(workspace, logger, paginationCache) { }
	
	[McpMeta(UpfrontTools.MetaKey, true)]
	[McpServerTool(Name = "roslyn_get_member_body", ReadOnly = true, Title = "Get Member Body", OpenWorld = false, Idempotent = true)]
	[Description(
		"Returns the full source code of a single method, property, field, or type by name — including " +
		"file path and start/end line numbers. " +
		"Use this instead of roslyn_read_file when you need only one specific declaration rather than the " +
		"whole file; use roslyn_get_file_outline when you only need signatures without body content. " +
		"The response is a one-line JSON header (symbol_name, symbol_kind, file, start_line, end_line) followed by " +
		"the declaration as raw text: unescaped and unnumbered, so it can be copied verbatim into an edit. " +
		"For partial types or partial methods split across multiple files, the header carries the part count " +
		"(parts) instead of a location, and each part follows as its own one-line JSON header " +
		"(part, file, start_line, end_line) and then that part's raw text. " +
		"Lines are joined with '\\n' and one newline is added after the last line of each part. " +
		"Returns a structured metadata error (not source) if the symbol is defined in a compiled assembly " +
		"rather than project source code. " +
		"To read several members, make ONE call with the names in symbolName ('A|B|Type.C', up to 20) instead of a call per member: " +
		"the answer then starts with a line that counts them (symbols, found, failed, not_read), and each name follows in the order asked " +
		"with its own header and source, or with its own error (name, failed), which does not fail the others. " +
		"Such a call returns 2,000 lines at most: a name past that is marked not_read, to ask for again.")]
	public async Task<object> GetMemberBody(
		[Description("The declared symbol name, e.g. 'GetCompilation', 'RootPath', 'WorkspaceManager'. A simple name, or a qualified one ('Type.Member', 'Ns.Type') to pick one of several declarations of the name." + SeveralNamesDescription)] string symbolName,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("Optional containing type to disambiguate when multiple types have a member with the same name, e.g. 'WorkspaceManager'. Applies to every name of a list.")] string? containingType = null,
		CancellationToken ct = default)
	{
		using var scope = BeginTool("roslyn_get_member_body", symbolName, new { containingType, projectPath });
		
		if(!TryStripChatSymbolRef(ref symbolName, out var refError) || !TryStripChatSymbolRefOptional(ref containingType, out refError))
			
			return scope.Error(refError!);
		
		var names = SplitSymbolNames(symbolName);
		
		if(names.Length <= 1) {
			
			var body = await BodyOfAsync(names is [var only] ? only : symbolName, containingType, projectPath, ct);
			
			if(body.Error is not null)
				
				return body.Failure is null ? scope.Error(body.Error) : scope.Failed(body.Failure, body.Error);
			
			return scope.Outcome($"{body.Lines} line(s)", body.Header!, body.Parts!);
		}
		
		if(names.Length > ReadFileTool.MaxPlaces)
			
			return scope.Error(new ErrorResult($"{names.Length} names in one call; the most is {ReadFileTool.MaxPlaces}.", "Ask for the rest in another call."));
		
		// Several names (#649): each is one lookup, with its own project, and its own answer.
		var parts   = new List<(object? Header, string? Source)>(names.Length);
		var found   = 0;
		var failed  = 0;
		var notRead = 0;
		var lines   = 0;
		
		string? caution = null;
		
		foreach(var name in names) {
			
			// Nothing more fits: the name is not looked up for a body that cannot be answered.
			if(lines >= ReadFileTool.MaxLines) {
				
				notRead++;
				parts.Add((new PlaceNotRead(null, name, null, null, null, ReadFileTool.NotReadNote(lines)), null));
				
				continue;
			}
			
			var body = await BodyOfAsync(name, containingType, projectPath, ct);
			
			if(body.Error is not null) {
				
				failed++;
				parts.Add((new PlaceNotRead(null, name, null, null, body.Error, null), null));
				
				// The entry's detail counts the names found; which one failed, and why, is this.
				scope.Record($"{name}: {body.Failure ?? body.Error.Error}");
				
				continue;
			}
			
			if(found > 0 && lines + body.Lines > ReadFileTool.MaxLines) {
				
				notRead++;
				parts.Add((new PlaceNotRead(null, name, null, null, null, ReadFileTool.NotReadNote(lines)), null));
				
				continue;
			}
			
			found++;
			lines   += body.Lines;
			caution ??= body.Header!.Caution;
			
			// Said once, on the answer's first line. A single declaration's header is followed by its
			// source; a partial one's by a header and the source of each part.
			var header = body.Header! with { Caution = null };
			
			if(body.Parts is [(null, var source)])
				parts.Add((header, source));
			else {
				
				parts.Add((header, null));
				parts.AddRange(body.Parts!);
			}
		}
		
		var answer = new MemberBodiesResult(names.Length, found, failed, notRead > 0 ? notRead : null) {
			Hint    = ReadFileTool.NotReadHint(notRead),
			Caution = caution,
		};
		
		return found > 0
			? scope.Outcome($"{found}/{names.Length} name(s), {lines} line(s)", answer, parts)
			: scope.Failed($"none of {names.Length} name(s) found", answer, parts);
	}

	/// <summary>One name answered: its header, its source in parts and their lines, or the answer it fails with and, where that is not the answer's own error, the reason for the log.</summary>
	readonly record struct Body(ToolResult? Header, List<(object? Header, string? Source)>? Parts, int Lines, ToolResult? Error, string? Failure)
	{
		public static Body Failed(ToolResult error, string? failure = null) => new(null, null, 0, error, failure);
	}

	/// <summary>The source of one symbol, for a call that names one and for each name of a list alike.</summary>
	async Task<Body> BodyOfAsync(string symbolName, string? containingType, string? projectPath, CancellationToken ct)
	{
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.Any, null, ct);
		
		if(projectError is not null)
			
			return Body.Failed(projectError);
		
		projectPath = resolvedProject;
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return Body.Failed(error!);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return Body.Failed(rootError);
		
		var symbol = FindSymbol(compilation, symbolName, containingType);
		
		if(symbol is null)
			
			return Body.Failed(SymbolNotFoundError(symbolName, projectPath), "symbol not found");
		
		var syntaxRefs = symbol.DeclaringSyntaxReferences;
		
		if(syntaxRefs.Length == 0)
			
			return Body.Failed(new MetadataSymbolResult(
				FormatSymbolName(symbol),
				symbol.Kind.ToString().ToLowerInvariant(),
				"metadata")
			{
				Error = "This symbol is defined in metadata (compiled assembly), not source code."
			});
		
		var single     = syntaxRefs.Length == 1;
		var parts      = new List<(object? Header, string? Source)>(syntaxRefs.Length);
		var files      = new HashSet<string>();
		var totalLines = 0;
		
		MemberBodyPart? first = null;
		
		for(var i = 0; i < syntaxRefs.Length; i++) {
			
			var node      = await syntaxRefs[i].GetSyntaxAsync(ct);
			var tree      = node.SyntaxTree;
			var text      = await tree.GetTextAsync(ct);
			var span      = tree.GetLineSpan(node.Span);
			var startLine = span.StartLinePosition.Line;
			var endLine   = span.EndLinePosition.Line;
			
			// Whole lines, so the declaration keeps its indentation.
			var lines = new string[endLine - startLine + 1];
			
			for(var ln = startLine; ln <= endLine; ln++)
				lines[ln - startLine] = text.Lines[ln].ToString();
			
			var filePath = string.IsNullOrEmpty(tree.FilePath)
				? "?"
				: Path.GetRelativePath(rootPath, tree.FilePath)
			;
			
			var part = new MemberBodyPart(i + 1, filePath, startLine + 1, endLine + 1);
			
			// A single declaration is located by the response header, so its source needs no header
			// of its own.
			parts.Add((single ? null : part, string.Join("\n", lines)));
			files.Add(filePath);
			
			totalLines += lines.Length;
			first     ??= part;
		}
		
		var displayName = FormatSymbolName(symbol);
		var kind        = symbol.Kind.ToString().ToLowerInvariant();
		
		ToolResult header = single
			? new MemberBodySingleResult(displayName, kind, first!.File, first.StartLine, first.EndLine)
			{
				Caution = AdhocCaution(projectPath)
			}
			: new MemberBodyPartialResult(
				displayName,
				kind,
				parts.Count,
				$"Partial declaration — {parts.Count} parts across {files.Count} file(s).")
			{
				Caution = AdhocCaution(projectPath)
			}
		;
		
		return new(header, parts, totalLines, null, null);
	}


}
