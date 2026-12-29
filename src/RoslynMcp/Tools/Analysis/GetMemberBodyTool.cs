using System.ComponentModel;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
		"A name that is no member is looked for among local functions ('Type.Method.Local', 'Method.Local', 'Type.Local' or the name alone): " +
		"one is answered with symbol_kind 'local function' and within, the member it is in; several are listed as candidates. " +
		"To read several members, make ONE call with the names in symbolName ('A|B|Type.C', up to 20) instead of a call per member: " +
		"the answer then starts with a line that counts them (symbols, found, failed, not_read), and each name follows in the order asked " +
		"with its own header and source, or with its own error (name, failed), which does not fail the others. " +
		"Such a call returns 2,000 lines at most: a name past that is marked not_read, to ask for again. " +
		"A name declared inside another name of the list (a method and its type) has its header with shown_in and no source of its own.")]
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
		var scan  = new LocalScan();
		
		if(names.Length <= 1) {
			
			var body = await BodyOfAsync(names is [var only] ? only : symbolName, containingType, projectPath, scan, ct);
			
			if(body.Error is not null)
				
				return body.Failure is null ? scope.Error(body.Error) : scope.Failed(body.Failure, body.Error);
			
			scope.Record(body.Note);
			
			var single = body.Stopped ? body.Header! with { Caution = Joined(body.Header!.Caution, StoppedNote) } : body.Header!;
			
			return scope.Outcome($"{body.Lines} line(s)", single, body.Parts!);
		}
		
		if(names.Length > ReadFileTool.MaxPlaces)
			
			return scope.Error(new ErrorResult($"{names.Length} names in one call; the most is {ReadFileTool.MaxPlaces}.", "Ask for the rest in another call."));
		
		// Several names (#649): each is one lookup, with its own project, and its own answer.
		var parts   = new List<(object? Header, string? Source)>(names.Length);
		var found   = 0;
		var failed  = 0;
		var notRead = 0;
		var lines   = 0;
		var shownIn = 0;
		var shown   = new List<Shown>(names.Length);
		
		// The names whose local function was found by a search that was stopped.
		var stopped = new List<string>();
		
		// The headers without source, each with the name it says its lines are in.
		var pointers = new List<(int Index, MemberBodySingleResult Header, Shown Holder)>();
		
		string? caution = null;
		
		foreach(var name in names) {
			
			// Looked up also when nothing more fits: a name inside one already shown costs no lines.
			var body = await BodyOfAsync(name, containingType, projectPath, scan, ct);
			
			if(body.Error is not null) {
				
				failed++;
				parts.Add((new PlaceNotRead(null, name, null, null, body.Error, null), null));
				
				// The entry's detail counts the names found; which one failed, and why, is this.
				scope.Record($"{name}: {body.Failure ?? body.Error.Error}");
				
				continue;
			}
			
			scope.Record(body.Note);
			
			if(body.Stopped)
				stopped.Add(name);
			
			var spans = body.Spans ?? [];
			
			// A declaration inside one this answer already shows is not sent a second time (#672):
			// its header says where its lines are.
			if(body.Header is MemberBodySingleResult inner && spans is [var place]
				&& shown.FirstOrDefault(earlier => !earlier.Withdrawn && earlier.Spans.Any(outer => Holds(outer, place))) is { } holder) {
				
				shownIn++;
				caution ??= inner.Caution;
				pointers.Add((parts.Count, inner with { Caution = null }, holder));
				parts.Add((inner with { Caution = null, ShownIn = holder.Name }, null));
				
				continue;
			}
			
			// The other way round, for a type asked after one of its members: the member's source
			// is taken back, and its lines are free again.
			Shown[] held = [..shown.Where(earlier => !earlier.Withdrawn && earlier.Single is not null && spans.Any(outer => Holds(outer, earlier.Spans[0])))];
			
			var heldLines = held.Sum(earlier => earlier.Lines);
			
			if(found - held.Length > 0 && lines - heldLines + body.Lines > ReadFileTool.MaxLines) {
				
				notRead++;
				parts.Add((new PlaceNotRead(null, name, null, null, null, ReadFileTool.NotReadNote(lines)), null));
				
				continue;
			}
			
			// Said once, on the answer's first line. A single declaration's header is followed by its
			// source; a partial one's by a header and the source of each part.
			var header  = body.Header! with { Caution = null };
			var shownAs = NameOf(header);
			var now     = new Shown(parts.Count, shownAs, header as MemberBodySingleResult, spans, body.Lines);
			
			foreach(var earlier in held) {
				
				earlier.Withdrawn = true;
				pointers.Add((earlier.Index, earlier.Single!, earlier));
			}
			
			// Every header that named one of those, the name's own included, names this one: a
			// header must not send the reader to a name that has no source either.
			for(var at = 0; at < pointers.Count; at++)
				if(pointers[at] is var (index, pointing, holding) && holding.Withdrawn) {
					
					parts[index] = (pointing with { ShownIn = shownAs }, null);
					pointers[at] = (index, pointing, now);
				}
			
			found   += 1 - held.Length;
			shownIn += held.Length;
			lines   += body.Lines - heldLines;
			caution ??= body.Header!.Caution;
			
			shown.Add(now);
			
			if(body.Parts is [(null, var source)])
				parts.Add((header, source));
			else {
				
				parts.Add((header, null));
				parts.AddRange(body.Parts!);
			}
		}
		
		if(shownIn > 0)
			scope.Record($"{shownIn} shown in another name's source");
		
		var answer = new MemberBodiesResult(names.Length, found, failed, notRead > 0 ? notRead : null, shownIn > 0 ? shownIn : null) {
			Hint    = ReadFileTool.NotReadHint(notRead),
			Caution = stopped.Count > 0 ? Joined(caution, $"{StoppedNote} That is for: {string.Join(", ", stopped)}.") : caution,
		};
		
		return found > 0
			? scope.Outcome($"{found}/{names.Length} name(s), {lines} line(s)", answer, parts)
			: scope.Failed($"none of {names.Length} name(s) found", answer, parts);
	}

	/// <summary>One name answered: its header, its source in parts and their lines, or the answer it fails with and, where that is not the answer's own error, the reason for the log.</summary>
	readonly record struct Body(ToolResult? Header, List<(object? Header, string? Source)>? Parts, int Lines, ToolResult? Error, string? Failure)
	{
		/// <summary>Where each part is, by file and 1-based lines: what tells that one name's source holds another's (#672).</summary>
		public List<(string File, int Start, int End)>? Spans { get; init; }
		
		/// <summary>For the log: how the name was found, where that was not the ordinary lookup.</summary>
		public string? Note { get; init; }
		
		/// <summary>
		///     The local function answered was found before the search was stopped at its limit:
		///     nothing says it is the only one of its name. Kept apart from the header's caution,
		///     which a list says once for all names and so would lose it or leave open whose it is.
		/// </summary>
		public bool Stopped { get; init; }
		
		public static Body Failed(ToolResult error, string? failure = null) => new(null, null, 0, error, failure);
	}
	
	/// <summary>One name of a list whose source the answer holds: where its header is among the parts, and what tells whether another name's source holds it.</summary>
	sealed record Shown(int Index, string Name, MemberBodySingleResult? Single, List<(string File, int Start, int End)> Spans, int Lines)
	{
		/// <summary>Its source was taken back for a later name that holds it.</summary>
		public bool Withdrawn { get; set; }
	}
	
	static bool Holds((string File, int Start, int End) outer, (string File, int Start, int End) inner)
		=> outer.File == inner.File && outer.Start <= inner.Start && outer.End >= inner.End;
	
	static string NameOf(ToolResult header) => header switch {
		MemberBodySingleResult single   => single.SymbolName,
		MemberBodyPartialResult partial => partial.SymbolName,
		_                               => "",
	};
	
	// A miss is usually a misspelled name, and must not cost a parse of every file that mentions a common word.
	const int LocalScanLimitMs = 2000;
	
	/// <summary>What one call may still spend looking for local functions, over all of its names: twenty misspelled names are one limit, not twenty.</summary>
	sealed class LocalScan
	{
		public long LeftMs = LocalScanLimitMs;
	}
	
	static string Joined(string? first, string second) => first is null ? second : first + " " + second;
	
	const string StoppedNote = "The search for local functions was stopped at the call's limit of two seconds, so others of the name may exist.";
	
	const int MaxLocalCandidates = 30;
	
	/// <summary>
	///     The answer for a name no symbol has (#672): the local function of that name, which is no
	///     member and so is known to neither the lookup of the declaring project nor
	///     <c>FindSymbol</c>. An agent that asked for one was told "not found" and read the whole method.
	///     <para>
	///         From syntax alone, in the documents whose text holds the name. The segments before
	///         the name must be around the local function, from the inside out and not necessarily
	///         all of them: <c>Type.Method.Local</c>, <c>Method.Local</c>, <c>Type.Local</c>, or the
	///         name alone. One is answered, several are candidates, and none is
	///         <paramref name="notFound"/> saying that local functions were looked for too.
	///     </para>
	/// </summary>
	async Task<Body> LocalFunctionAsync(string symbolName, string? containingType, string projectPath, bool wholeSolution, LocalScan scan, ErrorResult notFound, string? failure, CancellationToken ct)
	{
		var (local, stopped) = await LocalFunctionOrNoneAsync(symbolName, containingType, projectPath, wholeSolution, scan, ct);
		
		return local ?? Body.Failed(notFound with {
			Hint = (notFound.Hint is null ? "" : notFound.Hint + " ") + (stopped
				? "A local function of the name was looked for too, and that search was stopped at the call's limit of two seconds: if the name is one, read the member it is in."
				: "No local function has the name either."),
		}, failure);
	}
	
	/// <summary>
	///     The local function of the name, the candidates where several have it, or none; and whether
	///     the search was stopped at its limit. In every project of the solution
	///     <paramref name="projectPath"/> is in when <paramref name="wholeSolution"/>: the project a
	///     lookup settled on for a name it did not find in source is whichever came first.
	/// </summary>
	async Task<(Body? Found, bool Stopped)> LocalFunctionOrNoneAsync(string symbolName, string? containingType, string projectPath, bool wholeSolution, LocalScan scan, CancellationToken ct)
	{
		if(scan.LeftMs <= 0)
			
			return (null, true);
		
		var clock = Stopwatch.StartNew();
		
		// Only a search that found nothing is paid for: the limit is there for misspelled names,
		// and three local functions asked in one call must not use it up for the third.
		var charged = true;
		
		try {
			
			var result = await ScanForLocalFunctionAsync(symbolName, containingType, projectPath, wholeSolution, scan.LeftMs, clock, ct);
			
			charged = result.Found is null;
			
			return result;
		}
		finally {
			
			if(charged)
				scan.LeftMs -= clock.ElapsedMilliseconds;
		}
	}
	
	/// <summary>The search itself, which stops once <paramref name="clock"/> passes <paramref name="limitMs"/>.</summary>
	async Task<(Body? Found, bool Stopped)> ScanForLocalFunctionAsync(string symbolName, string? containingType, string projectPath, bool wholeSolution, long limitMs, Stopwatch clock, CancellationToken ct)
	{
		var asked = EnclosingDeclaration.NameSegments(symbolName);
		
		if(!string.IsNullOrWhiteSpace(containingType))
			asked = [..EnclosingDeclaration.NameSegments(containingType), ..asked];
		
		if(asked.Length == 0 || !TryResolveSolution(projectPath, out var solution, out _) || !TryResolveRoot(projectPath, out var rootPath, out _))
			
			return (null, false);
		
		bool IsAsked(Project project) => project.FilePath is { } listed && SecurityBoundary.PathComparer.Equals(listed, projectPath);
		
		var name       = asked[^1];
		var around     = asked[..^1];
		var oneProject = !wholeSolution && solution.Projects.Any(IsAsked);
		var seen       = new HashSet<string>(SecurityBoundary.PathComparer);
		var found      = new List<(LocalFunctionStatementSyntax Node, string File, string? Within, string Full)>();
		var stopped    = false;
		
		foreach(var project in solution.Projects) {
			
			if(stopped)
				break;
			
			if(project.Language != LanguageNames.CSharp || oneProject && !IsAsked(project))
				continue;
			
			foreach(var document in project.Documents) {
				
				// Once per file: a multi-targeted project has it once per target framework.
				if(document.FilePath is not { } path || !seen.Add(path))
					continue;
				
				ct.ThrowIfCancellationRequested();
				
				if(clock.ElapsedMilliseconds > limitMs) {
					
					stopped = true;
					
					break;
				}
				
				// The text first, also for a tree that is already parsed: a copy of it costs less
				// than a walk of every node of a file that does not hold the name.
				if(!(await document.GetTextAsync(ct)).ToString().Contains(name, StringComparison.Ordinal) || await document.GetSyntaxRootAsync(ct) is not { } root)
					continue;
				
				foreach(var local in root.DescendantNodes().OfType<LocalFunctionStatementSyntax>()) {
					
					if(local.Identifier.ValueText != name)
						continue;
					
					var chain = Around(local);
					var next  = around.Length - 1;
					
					foreach(var (outer, _) in chain)
						if(next >= 0 && outer == around[next])
							next--;
					
					if(next >= 0)
						continue;
					
					var within = string.Join(".", chain.Where(outer => !outer.Namespace).Select(outer => outer.Name).Reverse());
					
					var full   = string.Join(".", chain.Select(outer => outer.Name).Reverse().Append(name));
					
					found.Add((local, Path.GetRelativePath(rootPath, path), within.Length > 0 ? within : null, full));
				}
			}
		}
		
		if(found.Count == 0)
			
			return (null, stopped);
		
		static (int Start, int End) LinesOf(LocalFunctionStatementSyntax node)
		{
			var span = node.SyntaxTree.GetLineSpan(node.Span);
			
			return (span.StartLinePosition.Line, span.EndLinePosition.Line);
		}
		
		static string Qualified(string? within, string name) => within is null ? name : within + "." + name;
		
		if(found.Count > 1) {
			
			// Two that only a namespace tells apart are named with it; asked for so, each is found alone.
			var once  = new HashSet<string>();
			var twice = new HashSet<string>();
			
			foreach(var one in found)
				if(!once.Add(Qualified(one.Within, name)))
					twice.Add(Qualified(one.Within, name));
			
			return (Body.Failed(new LocalFunctionCandidatesError([..found.Take(MaxLocalCandidates).Select(one => {
				
				var (from, to) = LinesOf(one.Node);
				var plain      = Qualified(one.Within, name);
				
				return new LocalFunctionCandidate(twice.Contains(plain) ? one.Full : plain, one.File, $"{from + 1}-{to + 1}");
			})]) {
				Error = $"'{symbolName}' is no member, and {found.Count} local functions have the name.",
				Hint  = "Ask for one by its qualifiedName. Where two candidates share it, read the one meant with roslyn_read_file and its lines." + (stopped ? " " + StoppedNote : ""),
			}, "several local functions"), stopped);
		}
		
		var (node, file, member, _) = found[0];
		var (start, end)            = LinesOf(node);
		var source                  = await node.SyntaxTree.GetTextAsync(ct);
		
		// Whole lines, so the declaration keeps its indentation.
		var lines = new string[end - start + 1];
		
		for(var line = start; line <= end; line++)
			lines[line - start] = source.Lines[line].ToString();
		
		var header = new MemberBodySingleResult(Qualified(member, name), "local function", file, start + 1, end + 1) {
			Within  = member,
			Caution = AdhocCaution(projectPath),
		};
		
		return (new Body(header, [(null, string.Join("\n", lines))], lines.Length, null, null) {
			Spans   = [(file, start + 1, end + 1)],
			Note    = "local function",
			Stopped = stopped,
		}, stopped);
	}
	
	/// <summary>
	///     The named declarations around a node, from the inside out: local functions, members,
	///     types, a field whose initializer the node is in, and each part of a namespace's name. An
	///     operator, a conversion and top-level statements have no name to ask by and are passed over.
	/// </summary>
	static List<(string Name, bool Namespace)> Around(SyntaxNode node)
	{
		var chain = new List<(string Name, bool Namespace)>();
		
		for(var at = node.Parent; at is not null; at = at.Parent)
			switch(at) {
				
				case BaseNamespaceDeclarationSyntax space:
					
					var parts = space.Name.ToString().Split('.');
					
					for(var part = parts.Length - 1; part >= 0; part--)
						chain.Add((parts[part].Trim(), true));
					
					break;
				
				case LocalFunctionStatementSyntax local: chain.Add((local.Identifier.ValueText, false)); break;
				case BaseTypeDeclarationSyntax type:     chain.Add((type.Identifier.ValueText, false)); break;
				case MethodDeclarationSyntax method:     chain.Add((method.Identifier.ValueText, false)); break;
				case ConstructorDeclarationSyntax made:  chain.Add((made.Identifier.ValueText, false)); break;
				case DestructorDeclarationSyntax ended:  chain.Add((ended.Identifier.ValueText, false)); break;
				case PropertyDeclarationSyntax property: chain.Add((property.Identifier.ValueText, false)); break;
				case EventDeclarationSyntax raised:      chain.Add((raised.Identifier.ValueText, false)); break;
				case IndexerDeclarationSyntax:           chain.Add(("this", false)); break;
				
				// A field's declarator, not a local's: the lambda of an initializer can hold a local function.
				case VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field: chain.Add((field.Identifier.ValueText, false)); break;
			}
		
		return chain;
	}

	/// <summary>The source of one symbol, for a call that names one and for each name of a list alike.</summary>
	async Task<Body> BodyOfAsync(string symbolName, string? containingType, string? projectPath, LocalScan scan, CancellationToken ct)
	{
		// Before the scan for local functions too, which reads the name's parts as what is
		// around the function: 'Alpha.Helper' in Alpha asked for two Alphas around it (#687).
		(symbolName, containingType) = WithoutRepeatedType(symbolName, containingType);
		
		// Local functions are looked for in what the call named: one project only when it named one.
		var wholeSolution = projectPath is null || !projectPath.AsSpan().Trim().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
		
		var (resolvedProject, projectError) = await ResolveSymbolProjectArgAsync(projectPath, symbolName, containingType, SymbolSought.Any, null, ct);
		
		if(projectError is not null)
			
			// Only for a name nothing declares: one that several projects declare is a symbol.
			return projectError is ErrorResult missing && IsSymbolNotFound(missing)
				? await LocalFunctionAsync(symbolName, containingType, resolvedProject, wholeSolution, scan, missing, null, ct)
				: Body.Failed(projectError);
		
		projectPath = resolvedProject;
		
		if(!TryGetCompilation(projectPath, out var compilation, out var error))
			
			return Body.Failed(error!);
		
		if(!TryResolveRoot(projectPath, out var rootPath, out var rootError))
			
			return Body.Failed(rootError);
		
		var symbol = FindSymbol(compilation, symbolName, containingType);
		
		if(symbol is null)
			
			return await LocalFunctionAsync(symbolName, containingType, projectPath, wholeSolution, scan, SymbolNotFoundError(symbolName, projectPath), "symbol not found", ct);
		
		var syntaxRefs = symbol.DeclaringSyntaxReferences;
		
		// A name of a referenced assembly has no source to answer with, and a plain name is often
		// one by chance (an enum member called Inner): a local function of the name is what was asked for.
		var unsearched = false;
		
		if(syntaxRefs.Length == 0) {
			
			var (inSource, cut) = await LocalFunctionOrNoneAsync(symbolName, containingType, projectPath, wholeSolution, scan, ct);
			
			if(inSource is { } local)
				
				return local;
			
			unsearched = cut;
		}
		
		if(syntaxRefs.Length == 0)
			
			return Body.Failed(new MetadataSymbolResult(
				FormatSymbolName(symbol),
				symbol.Kind.ToString().ToLowerInvariant(),
				"metadata")
			{
				Error = "This symbol is defined in metadata (compiled assembly), not source code.",
				// Otherwise the answer reads as if no local function had the name.
				Hint  = unsearched ? "A local function of the name was looked for too, and that search was stopped at the call's limit of two seconds: if the name is one, read the member it is in." : null,
			});
		
		var single     = syntaxRefs.Length == 1;
		var parts      = new List<(object? Header, string? Source)>(syntaxRefs.Length);
		var files      = new HashSet<string>();
		var spans      = new List<(string File, int Start, int End)>(syntaxRefs.Length);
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
			spans.Add((filePath, startLine + 1, endLine + 1));
			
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
		
		return new(header, parts, totalLines, null, null) { Spans = spans };
	}


}
