using System.Text.Json.Serialization;

namespace RoslynMcp.Tools;

// ── Shared ──────────────────────────────────────────────────────────────────

/// <summary>A compact, inclusive range of 1-based line numbers.</summary>
internal sealed record LineRange(
	[property: JsonPropertyName("start")] int Start,
	[property: JsonPropertyName("end")]   int End
);

/// <summary>A single compiler diagnostic item returned by <c>roslyn_get_diagnostics</c> and <c>roslyn_build_project</c>.</summary>
/// <remarks>
/// <c>target_frameworks</c> is populated by <c>roslyn_build_project</c> when MSBuild emits TFM context
/// in the bracket suffix (e.g. <c>[proj::TargetFramework=net10.0]</c>). Always <c>null</c> on the
/// Roslyn fast path — Roslyn diagnostics carry no per-diagnostic TFM information.
/// </remarks>
internal sealed record DiagnosticItem(
	[property: JsonPropertyName("code")]              string   Code,
	[property: JsonPropertyName("severity")]          string   Severity,
	[property: JsonPropertyName("file")]              string?  File,
	[property: JsonPropertyName("line")]              int      Line,
	[property: JsonPropertyName("column")]            int      Column,
	[property: JsonPropertyName("message")]           string   Message,
	[property: JsonPropertyName("target_frameworks")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? TargetFrameworks = null
)
{
	/// <summary>
	///     The project the diagnostic was found in, set by <c>roslyn_get_diagnostics</c> when the
	///     path stands for several projects (a solution, given or the default one; #296).
	/// </summary>
	[JsonPropertyName("project")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Project { get; init; }
}

// ── Analysis tools ──────────────────────────────────────────────────────────

internal sealed record FileOutlineResult(
	[property: JsonPropertyName("file")]        string   File,
	[property: JsonPropertyName("total_types")] int      TotalTypes,
	[property: JsonPropertyName("skip")]        int      Skip,
	[property: JsonPropertyName("take")]        int      Take,
	[property: JsonPropertyName("types")]       object[] Types,
	[property: JsonPropertyName("page_token")]  string?  PageToken,
	[property: JsonPropertyName("has_more")]    bool     HasMore
) : ToolResult;

internal sealed record FindReferencesResult(
	[property: JsonPropertyName("total_references")] int      TotalReferences,
	[property: JsonPropertyName("symbols_searched")] string[] SymbolsSearched,
	[property: JsonPropertyName("skip")]             int      Skip,
	[property: JsonPropertyName("take")]             int      Take,
	// By file, and within a file by the declaration each reference is in, as a text search
	// lists its hits (#487).
	[property: JsonPropertyName("references")]       SearchFileGroup[] References,
	[property: JsonPropertyName("page_token")]       string?  PageToken,
	[property: JsonPropertyName("has_more")]         bool     HasMore
) : ToolResult
{
	/// <summary>
	///     Where the symbols searched are declared in source (#459), each with the lines it takes
	///     and where its node starts (#487). Roslyn's reference search leaves the declaration out,
	///     and "where is it and who uses it" is one question to an agent.
	/// </summary>
	[JsonPropertyName("declarations")]
	[JsonPropertyOrder(-1)]
	public DeclaredAt[] Declarations { get; init; } = [];
	
	/// <summary>What a search across solutions did with each solution (#555); absent for a search of one.</summary>
	[JsonPropertyName("solutions")]
	[JsonPropertyOrder(-1)]
	public SolutionSearched[]? Solutions { get; init; }
}

/// <summary>
///     Where a symbol is declared: the file and the line of its name, what is declared there
///     (<c>method Read</c>), the lines it takes from its attached comment to its end, and where
///     its node starts, as <c>roslyn_replace_in_code</c> takes it. The last three are absent for
///     a declaration that is no member or type of its own: a local, a parameter.
/// </summary>
internal sealed record DeclaredAt(
	[property: JsonPropertyName("file")] string File,
	[property: JsonPropertyName("line")] int    Line
)
{
	[JsonPropertyName("declaration")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Declaration { get; init; }
	
	[JsonPropertyName("lines")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Lines { get; init; }
	
	[JsonPropertyName("at")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? At { get; init; }
}

/// <summary>
///     The answer of <c>roslyn_find_callers</c> to several names (#649): one entry per name, in the
///     order asked, as <c>roslyn_find_references</c> answers a list.
/// </summary>
internal sealed record SymbolsCallersResult(
	[property: JsonPropertyName("symbols")] NamedCallers[] Symbols,
	[property: JsonPropertyName("found")]   int            Found,
	[property: JsonPropertyName("failed")]  int            Failed
) : ToolResult;

/// <summary>
///     One name of a list: how many lines call it and the first of them, or the error a single-name
///     call would have failed with. <see cref="HasMore"/> is set when there are more calling lines
///     than were listed: the name asked alone pages them.
/// </summary>
internal sealed record NamedCallers([property: JsonPropertyName("name")] string Name)
{
	[JsonPropertyName("total_callers")]
	public int? TotalCallers { get; init; }
	
	[JsonPropertyName("callers")]
	public SearchFileGroup[]? Callers { get; init; }
	
	[JsonPropertyName("has_more")]
	public bool? HasMore { get; init; }
	
	[JsonPropertyName("failed")]
	public object? Failed { get; init; }
}

/// <summary>
///     The answer of <c>roslyn_find_references</c> to several names (#459): one entry per name, in
///     the order asked.
/// </summary>
internal sealed record SymbolsReferencesResult(
	[property: JsonPropertyName("symbols")]   NamedReferences[] Symbols,
	[property: JsonPropertyName("found")]     int               Found,
	[property: JsonPropertyName("failed")]    int               Failed
) : ToolResult;

/// <summary>
///     One name of a list: where it is declared, how often it is referenced and its first
///     references, or the error a single-name call would have failed with. <see cref="HasMore"/>
///     is set when there are more references than were listed: the name asked alone pages them.
/// </summary>
internal sealed record NamedReferences([property: JsonPropertyName("name")] string Name)
{
	[JsonPropertyName("declarations")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public DeclaredAt[]? Declarations { get; init; }
	
	[JsonPropertyName("symbols_searched")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? SymbolsSearched { get; init; }
	
	[JsonPropertyName("total_references")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? TotalReferences { get; init; }
	
	[JsonPropertyName("references")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public SearchFileGroup[]? References { get; init; }
	
	[JsonPropertyName("has_more")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? HasMore { get; init; }
	
	[JsonPropertyName("failed")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public object? Failed { get; init; }
}

internal sealed record UnusedSymbolEntry(
	[property: JsonPropertyName("kind")]          string Kind,
	[property: JsonPropertyName("name")]          string Name,
	[property: JsonPropertyName("accessibility")] string Accessibility,
	[property: JsonPropertyName("confidence")]    string Confidence,
	[property: JsonPropertyName("reason")]        string Reason,
	[property: JsonPropertyName("file")]          string File,
	[property: JsonPropertyName("line")]          int    Line
)
{
	/// <summary>The project that declares the symbol, set when the call covers several projects (#296).</summary>
	[JsonPropertyName("project")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Project { get; init; }
	
	/// <summary>Set when the project lies outside the solution's directory: its own solution may use the symbol (#624).</summary>
	[JsonPropertyName("outside_solution")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? OutsideSolution { get; init; }
	
	/// <summary>The lines the declaration takes, from its attached comment to its end: what to read to see it, or to remove (#487).</summary>
	[JsonPropertyName("lines")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Lines { get; init; }
	
	/// <summary>Where the declaration's node starts, as <c>roslyn_replace_in_code</c> takes it (#487).</summary>
	[JsonPropertyName("at")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? At { get; init; }
}

internal sealed record FindUnusedResult(
	[property: JsonPropertyName("total_unused")] int                 TotalUnused,
	[property: JsonPropertyName("skip")]         int                 Skip,
	[property: JsonPropertyName("take")]         int                 Take,
	[property: JsonPropertyName("unused")]       UnusedSymbolEntry[] Unused,
	[property: JsonPropertyName("page_token")]   string?             PageToken,
	[property: JsonPropertyName("has_more")]     bool                HasMore
) : ToolResult;

internal sealed record FindImplementationsResult(
	[property: JsonPropertyName("symbol_type")]           string   SymbolType,
	[property: JsonPropertyName("symbol_name")]           string   SymbolName,
	[property: JsonPropertyName("total_implementations")] int      TotalImplementations,
	[property: JsonPropertyName("skip")]                  int      Skip,
	[property: JsonPropertyName("take")]                  int      Take,
	[property: JsonPropertyName("implementations")]       ImplementationEntry[] Implementations,
	[property: JsonPropertyName("page_token")]            string?  PageToken = null,
	[property: JsonPropertyName("has_more")]              bool     HasMore   = false
) : ToolResult
{
	/// <summary>What a search across solutions did with each solution (#555); absent for a search of one.</summary>
	[JsonPropertyName("solutions")]
	[JsonPropertyOrder(-1)]
	public SolutionSearched[]? Solutions { get; init; }
}

internal sealed record FindOverridesResult(
	[property: JsonPropertyName("symbol_type")]     string   SymbolType,
	[property: JsonPropertyName("symbol_name")]     string   SymbolName,
	[property: JsonPropertyName("total_overrides")] int      TotalOverrides,
	[property: JsonPropertyName("skip")]            int      Skip,
	[property: JsonPropertyName("take")]            int      Take,
	[property: JsonPropertyName("overrides")]       ImplementationEntry[] Overrides,
	[property: JsonPropertyName("page_token")]      string?  PageToken = null,
	[property: JsonPropertyName("has_more")]        bool     HasMore   = false
) : ToolResult
{
	/// <summary>What a search across solutions did with each solution (#555); absent for a search of one.</summary>
	[JsonPropertyName("solutions")]
	[JsonPropertyOrder(-1)]
	public SolutionSearched[]? Solutions { get; init; }
}

/// <summary>
///     One implementing type or overriding method (#487): what it is, and where it is declared,
///     with the lines it takes and where its node starts. An implementation is a declaration
///     itself, and reading it was the next call. The place is absent for one declared in a
///     referenced assembly; a type declared in parts names its first.
/// </summary>
internal sealed record ImplementationEntry([property: JsonPropertyName("name")] string Name)
{
	[JsonPropertyName("file")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? File { get; init; }
	
	[JsonPropertyName("line")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Line { get; init; }
	
	[JsonPropertyName("lines")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Lines { get; init; }
	
	[JsonPropertyName("at")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? At { get; init; }
}

internal sealed record FindCallersResult(
	[property: JsonPropertyName("symbol_searched")] string        SymbolSearched,
	[property: JsonPropertyName("total_callers")]   int           TotalCallers,
	[property: JsonPropertyName("skip")]            int           Skip,
	[property: JsonPropertyName("take")]            int           Take,
	// The calling lines by file, and within a file by the declaration each is in (#487): that
	// declaration is the caller, which used to be a qualified name beside every line.
	[property: JsonPropertyName("callers")]         SearchFileGroup[] Callers,
	[property: JsonPropertyName("page_token")]      string?       PageToken,
	[property: JsonPropertyName("has_more")]        bool          HasMore
) : ToolResult
{
	/// <summary>What a search across solutions did with each solution (#555); absent for a search of one.</summary>
	[JsonPropertyName("solutions")]
	[JsonPropertyOrder(-1)]
	public SolutionSearched[]? Solutions { get; init; }
}

/// <summary>
///     One call in the method a call graph was asked for: what is called, the line and its text.
///     <see cref="File"/> is set only for a call in another file than the one the answer names,
///     which takes a method declared in parts.
/// </summary>
internal sealed record CallSiteEntry(
	[property: JsonPropertyName("callee")] string Callee,
	[property: JsonPropertyName("line")]   int    Line,
	[property: JsonPropertyName("text")]   string Text
)
{
	[JsonPropertyName("file")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? File { get; init; }
}

internal sealed record GetCallGraphResult(
	[property: JsonPropertyName("method")]      string          Method,
	// Where the method is, said once for all its calls (#487): its file, the lines it takes from
	// its attached comment to its end, and where its node starts. Absent when it has no body here.
	[property: JsonPropertyName("file")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? File,
	[property: JsonPropertyName("lines")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lines,
	[property: JsonPropertyName("at")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? At,
	[property: JsonPropertyName("total_calls")] int             TotalCalls,
	[property: JsonPropertyName("skip")]        int             Skip,
	[property: JsonPropertyName("take")]        int             Take,
	[property: JsonPropertyName("calls")]       CallSiteEntry[] Calls,
	[property: JsonPropertyName("page_token")]  string?         PageToken,
	[property: JsonPropertyName("has_more")]    bool            HasMore
) : ToolResult;

internal sealed record ListTypesResult(
	[property: JsonPropertyName("total_types")] int      TotalTypes,
	[property: JsonPropertyName("skip")]        int      Skip,
	[property: JsonPropertyName("take")]        int      Take,
	[property: JsonPropertyName("types")]       string[] Types,
	[property: JsonPropertyName("page_token")]  string?  PageToken,
	[property: JsonPropertyName("has_more")]    bool     HasMore
) : ToolResult;

internal sealed record ListTypesEmptyResult(
	[property: JsonPropertyName("message")] string Message
) : ToolResult;

internal sealed record TypeDependencyEntry(
	[property: JsonPropertyName("type_name")]       string  TypeName,
	[property: JsonPropertyName("dependency_kind")] string  DependencyKind,
	[property: JsonPropertyName("member")]          string? Member
);

internal sealed record TypeDependenciesResult(
	[property: JsonPropertyName("type_name")]          string                TypeName,
	[property: JsonPropertyName("type_kind")]          string                TypeKind,
	[property: JsonPropertyName("total_dependencies")] int                   TotalDependencies,
	[property: JsonPropertyName("skip")]               int                   Skip,
	[property: JsonPropertyName("take")]               int                   Take,
	[property: JsonPropertyName("dependencies")]       TypeDependencyEntry[] Dependencies,
	[property: JsonPropertyName("page_token")]         string?               PageToken,
	[property: JsonPropertyName("has_more")]           bool                  HasMore
) : ToolResult;

internal sealed record TypeHierarchyResult(
	[property: JsonPropertyName("type_name")]              string   TypeName,
	[property: JsonPropertyName("type_kind")]              string   TypeKind,
	[property: JsonPropertyName("base_types")]             string[] BaseTypes,
	[property: JsonPropertyName("total_interfaces")]       int      TotalInterfaces,
	[property: JsonPropertyName("total_derived_types")]    int      TotalDerivedTypes,
	[property: JsonPropertyName("skip")]                   int      Skip,
	[property: JsonPropertyName("take")]                   int      Take,
	[property: JsonPropertyName("interfaces_and_derived")] string[] InterfacesAndDerived,
	[property: JsonPropertyName("page_token")]             string?  PageToken,
	[property: JsonPropertyName("has_more")]               bool     HasMore
) : ToolResult;

internal sealed record TypeMembersResult(
	[property: JsonPropertyName("type_name")]     string    TypeName,
	[property: JsonPropertyName("type_kind")]     string    TypeKind,
	[property: JsonPropertyName("total_members")] int       TotalMembers,
	[property: JsonPropertyName("skip")]          int       Skip,
	[property: JsonPropertyName("take")]          int       Take,
	[property: JsonPropertyName("members")]       object    Members,
	[property: JsonPropertyName("page_token")]    string?   PageToken,
	[property: JsonPropertyName("has_more")]      bool      HasMore
) : ToolResult
{
	/// <summary>The type's base class, unless it is object, ValueType or Enum (#624).</summary>
	[JsonPropertyName("base_type")]
	public string? BaseType { get; init; }
}

// Headers of the source-returning tools (#328). The source itself is not a property: it follows
// the header as raw text blocks — see ToolScope.Outcome(detail, header, source).
internal sealed record ReadFileResult(
	[property: JsonPropertyName("file")]        string File,
	[property: JsonPropertyName("source")]      string Source,
	[property: JsonPropertyName("total_lines")] int    TotalLines,
	[property: JsonPropertyName("start_line")]  int    StartLine,
	[property: JsonPropertyName("end_line")]    int    EndLine
) : ToolResult;

/// <summary>
///     The first line of a <c>roslyn_read_file</c> answer to several ranges (#649): how many were
///     asked for, read, failed, and left unread because the call's lines were used up. Each range
///     follows with its own header, in the order asked.
/// </summary>
internal sealed record ReadRangesResult(
	[property: JsonPropertyName("ranges")]   int  Ranges,
	[property: JsonPropertyName("read")]     int  Read,
	[property: JsonPropertyName("failed")]   int  Failed,
	[property: JsonPropertyName("not_read")] int? NotRead
) : ToolResult;

/// <summary>
///     The header of one place, of several asked for in one call, that has no source (#649): the
///     error a call for it alone fails with, or why it was left unread. <see cref="Range"/> is its
///     1-based position in the call, <see cref="Name"/> the symbol name asked for.
/// </summary>
internal sealed record PlaceNotRead(
	[property: JsonPropertyName("range")]    int?    Range,
	[property: JsonPropertyName("name")]     string? Name,
	[property: JsonPropertyName("file")]     string? File,
	[property: JsonPropertyName("lines")]    string? Lines,
	[property: JsonPropertyName("failed")]   object? Failed,
	[property: JsonPropertyName("not_read")] string? NotRead
);

/// <summary>The first line of a <c>roslyn_get_member_body</c> answer to several names (#649).</summary>
internal sealed record MemberBodiesResult(
	[property: JsonPropertyName("symbols")]  int  Symbols,
	[property: JsonPropertyName("found")]    int  Found,
	[property: JsonPropertyName("failed")]   int  Failed,
	[property: JsonPropertyName("not_read")] int? NotRead,
	// The names whose source is inside another name's of the same answer (#672).
	[property: JsonPropertyName("shown_in_another")] int? ShownInAnother
) : ToolResult;

internal sealed record LineCountResult(
	[property: JsonPropertyName("files")] object[] Files
) : ToolResult;

internal sealed record LineCountEntry(
	[property: JsonPropertyName("file")]       string  File,
	[property: JsonPropertyName("line_count")] int?    LineCount,
	[property: JsonPropertyName("error")]      string? Error  // Per-file I/O error, not a tool-level failure.
)
;

internal sealed record MemberBodySingleResult(
	[property: JsonPropertyName("symbol_name")] string SymbolName,
	[property: JsonPropertyName("symbol_kind")] string SymbolKind,
	[property: JsonPropertyName("file")]        string File,
	[property: JsonPropertyName("start_line")]  int    StartLine,
	[property: JsonPropertyName("end_line")]    int    EndLine
) : ToolResult
{
	/// <summary>For a local function, the member it is declared in (#672).</summary>
	[JsonPropertyName("within")]
	public string? Within { get; init; }
	
	/// <summary>
	///     In an answer to several names, the name whose source holds this declaration (#672): no
	///     source follows this header, since it would be sent twice.
	/// </summary>
	[JsonPropertyName("shown_in")]
	public string? ShownIn { get; init; }
}

/// <summary>Several local functions have the name asked for (#672): each with the name that picks it and where it is.</summary>
internal sealed record LocalFunctionCandidatesError(
	[property: JsonPropertyName("candidates")] LocalFunctionCandidate[] Candidates
) : ToolResult, IToolError;

internal sealed record LocalFunctionCandidate(
	[property: JsonPropertyName("qualifiedName")] string QualifiedName,
	[property: JsonPropertyName("file")]          string File,
	[property: JsonPropertyName("lines")]         string Lines
);

internal sealed record MemberBodyPartialResult(
	[property: JsonPropertyName("symbol_name")] string SymbolName,
	[property: JsonPropertyName("symbol_kind")] string SymbolKind,
	[property: JsonPropertyName("parts")]       int    Parts,
	[property: JsonPropertyName("note")]        string Note
) : ToolResult;

/// <summary>Header line that precedes the source of one part of a partial declaration.</summary>
internal sealed record MemberBodyPart(
	[property: JsonPropertyName("part")]       int    Part,
	[property: JsonPropertyName("file")]       string File,
	[property: JsonPropertyName("start_line")] int    StartLine,
	[property: JsonPropertyName("end_line")]   int    EndLine
);

internal sealed record MetadataSymbolResult(
	[property: JsonPropertyName("symbol_name")] string SymbolName,
	[property: JsonPropertyName("symbol_kind")] string SymbolKind,
	[property: JsonPropertyName("location")]    string Location
) : ToolResult, IToolError;

/// <summary>
///     The definition of a symbol a referenced assembly declares (#602): no file and no line, but
///     what it is, its signature, and the package (with its version) or assembly it comes from.
/// </summary>
internal sealed record MetadataDefinitionResult(
	[property: JsonPropertyName("symbol_name")] string  SymbolName,
	[property: JsonPropertyName("symbol_kind")] string  SymbolKind,
	[property: JsonPropertyName("location")]    string  Location,
	[property: JsonPropertyName("assembly")]    string? Assembly,
	[property: JsonPropertyName("signature")]   string  Signature,
	[property: JsonPropertyName("doc_summary")] string? DocSummary
) : ToolResult;

internal sealed record SymbolDefinitionResult(
	[property: JsonPropertyName("symbol_name")] string  SymbolName,
	[property: JsonPropertyName("symbol_kind")] string  SymbolKind,
	[property: JsonPropertyName("file")]        string  File,
	[property: JsonPropertyName("line")]        int     Line,
	[property: JsonPropertyName("column")]      int     Column,
	[property: JsonPropertyName("signature")]   string  Signature,
	[property: JsonPropertyName("doc_summary")] string? DocSummary
) : ToolResult
{
	/// <summary>The lines the declaration takes, from its attached comment to its end: what to pass to <c>roslyn_read_file</c> (#487).</summary>
	[JsonPropertyName("lines")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Lines { get; init; }
	
	/// <summary>Where the declaration's node starts, as <c>roslyn_replace_in_code</c> takes it (#487). Not the place of the name, which <c>line</c> and <c>column</c> are.</summary>
	[JsonPropertyName("at")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? At { get; init; }
}

/// <summary>
///     The answer of <c>roslyn_get_symbol_definition</c> to several names (#459): one entry per name,
///     in the order asked.
/// </summary>
internal sealed record SymbolDefinitionsResult(
	[property: JsonPropertyName("definitions")] NamedDefinition[] Definitions,
	[property: JsonPropertyName("found")]       int               Found,
	[property: JsonPropertyName("failed")]      int               Failed
) : ToolResult;

/// <summary>One name of a list with its definition, or with its own error in the shape a single-name call fails with.</summary>
internal sealed record NamedDefinition(
	[property: JsonPropertyName("name")]                                    string  Name,
	[property: JsonPropertyName("definition")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Definition,
	[property: JsonPropertyName("failed")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Failed
);

internal sealed record SymbolDocumentationResult(
	[property: JsonPropertyName("symbol_name")] string  SymbolName,
	[property: JsonPropertyName("symbol_kind")] string  SymbolKind,
	[property: JsonPropertyName("summary")]     string? Summary,
	[property: JsonPropertyName("parameters")]  object? Parameters,
	[property: JsonPropertyName("returns")]     string? Returns,
	[property: JsonPropertyName("remarks")]     string? Remarks,
	[property: JsonPropertyName("example")]     string? Example
) : ToolResult;

internal sealed record SymbolDocumentationEmptyResult(
	[property: JsonPropertyName("symbol_name")]   string  SymbolName,
	[property: JsonPropertyName("symbol_kind")]   string  SymbolKind,
	[property: JsonPropertyName("documentation")] string? Documentation
) : ToolResult, IToolError;

/// <summary>Result of <c>roslyn_analyze_region</c>. <c>control_flow</c> is null for an expression region: Roslyn analyzes control flow over statements only.</summary>
internal sealed record AnalyzeRegionResult(
	[property: JsonPropertyName("file")]         string        File,
	[property: JsonPropertyName("region")]       LineRange     Region,
	[property: JsonPropertyName("data_flow")]    DataFlowFacts DataFlow,
	[property: JsonPropertyName("control_flow")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	ControlFlowFacts? ControlFlow
) : ToolResult;

/// <summary>Symbols named by Roslyn's data-flow analysis. An empty list is null, so it costs no tokens.</summary>
internal sealed record DataFlowFacts(
	[property: JsonPropertyName("variables_declared")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? VariablesDeclared,
	[property: JsonPropertyName("data_flows_in")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? DataFlowsIn,
	[property: JsonPropertyName("data_flows_out")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? DataFlowsOut,
	[property: JsonPropertyName("always_assigned")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? AlwaysAssigned,
	[property: JsonPropertyName("definitely_assigned_on_entry")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? DefinitelyAssignedOnEntry,
	[property: JsonPropertyName("definitely_assigned_on_exit")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? DefinitelyAssignedOnExit,
	[property: JsonPropertyName("read_inside")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? ReadInside,
	[property: JsonPropertyName("written_inside")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? WrittenInside,
	[property: JsonPropertyName("read_outside")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? ReadOutside,
	[property: JsonPropertyName("written_outside")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? WrittenOutside,
	[property: JsonPropertyName("captured")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? Captured
);

/// <summary>Reachability and jumps from Roslyn's control-flow analysis. Lines are 1-based; an empty list is null.</summary>
internal sealed record ControlFlowFacts(
	[property: JsonPropertyName("start_reachable")] bool StartReachable,
	[property: JsonPropertyName("end_reachable")]   bool EndReachable,
	[property: JsonPropertyName("entry_points")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	int[]? EntryPoints,
	[property: JsonPropertyName("exit_points")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	ExitPoint[]? ExitPoints,
	[property: JsonPropertyName("throws")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	int[]? Throws
);

internal sealed record ExitPoint(
	[property: JsonPropertyName("kind")] string Kind,
	[property: JsonPropertyName("line")] int    Line
);


/// <summary>
///     Result of <c>roslyn_get_symbol_info</c>. The positional properties describe the symbol at the
///     position. The rest are facts about the enclosing expression and are omitted when empty.
/// </summary>
internal sealed record SymbolInfoResult(
	[property: JsonPropertyName("kind")]            string  Kind,
	[property: JsonPropertyName("name")]            string  Name,
	[property: JsonPropertyName("containing_type")] string? ContainingType,
	[property: JsonPropertyName("type_or_return")]  string? TypeOrReturn
) : ToolResult
{
	/// <summary>The expression's type after flow analysis, or the declared type at a declaration.</summary>
	[JsonPropertyName("type")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Type { get; init; }
	
	/// <summary>The type after an implicit conversion; null when it is the same as <see cref="Type"/>.</summary>
	[JsonPropertyName("converted_type")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? ConvertedType { get; init; }
	
	[JsonPropertyName("nullable_flow")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? NullableFlow { get; init; }
	
	/// <summary>"disabled" where nullable analysis is off, so a missing flow state is not read as "not null".</summary>
	[JsonPropertyName("nullable_context")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? NullableContext { get; init; }
	
	[JsonPropertyName("conversion")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Conversion { get; init; }
	
	[JsonPropertyName("constant_value")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? ConstantValue { get; init; }
	
	[JsonPropertyName("candidates")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? Candidates { get; init; }
	
	[JsonPropertyName("candidate_reason")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? CandidateReason { get; init; }
	
	[JsonPropertyName("overloads")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? Overloads { get; init; }
}

internal sealed record SymbolsInScopeResult(
	[property: JsonPropertyName("file")]       string                             File,
	[property: JsonPropertyName("line")]       int                                Line,
	[property: JsonPropertyName("column")]     int                                Column,
	[property: JsonPropertyName("locals")]     GetSymbolsInScopeTool.SymbolInfo[] Locals,
	[property: JsonPropertyName("parameters")] GetSymbolsInScopeTool.SymbolInfo[] Parameters,
	[property: JsonPropertyName("fields")]     GetSymbolsInScopeTool.SymbolInfo[] Fields,
	[property: JsonPropertyName("properties")] GetSymbolsInScopeTool.SymbolInfo[] Properties,
	[property: JsonPropertyName("methods")]    GetSymbolsInScopeTool.SymbolInfo[] Methods,
	[property: JsonPropertyName("types")]      GetSymbolsInScopeTool.SymbolInfo[] Types,
	[property: JsonPropertyName("other")]      GetSymbolsInScopeTool.SymbolInfo[] Other
) : ToolResult;

internal sealed record GetUsingsResult(
	[property: JsonPropertyName("file")]          string                        File,
	[property: JsonPropertyName("usings")]        GetUsingsTool.UsingDirective[] Usings,
	[property: JsonPropertyName("global_usings")] string[]                       GlobalUsings
) : ToolResult;

/// <summary>
///     What <c>roslyn_edit_project</c> did, or with <c>dryRun</c> would do (#527): each element
///     it changed, added or removed, and the files it wrote with the token that puts each back.
/// </summary>
internal sealed record EditProjectResult(
	[property: JsonPropertyName("applied")] bool            Applied,
	[property: JsonPropertyName("action")]  string          Action,
	[property: JsonPropertyName("changes")] ProjectChange[] Changes
) : ToolResult
{
	[JsonPropertyName("files")]
	public EditedProjectFile[]? Files { get; init; }
	
	[JsonPropertyName("message")]
	public string? Message { get; init; }
}

/// <summary>One element a project edit changes. <c>line</c> is the element's line before the edit, and absent for one the edit adds.</summary>
internal sealed record ProjectChange(
	[property: JsonPropertyName("file")]    string File,
	[property: JsonPropertyName("line")]    int?   Line,
	[property: JsonPropertyName("element")] string Element,
	[property: JsonPropertyName("change")]  string Change
)
{
	/// <summary>The conditions the element is under, its own and its group's.</summary>
	[JsonPropertyName("condition")]
	public string? Condition { get; init; }
}

internal sealed record EditedProjectFile(
	[property: JsonPropertyName("file")]         string  File,
	[property: JsonPropertyName("backup_token")] string? BackupToken);

/// <summary>An element of a project file that declares an item or sets a property: where, under which conditions, and as written.</summary>
internal sealed record ProjectElementInfo(
	[property: JsonPropertyName("file")]      string  File,
	[property: JsonPropertyName("line")]      int     Line,
	[property: JsonPropertyName("condition")] string? Condition,
	[property: JsonPropertyName("text")]      string  Text
)
{
	/// <summary>The kind of item, where a list holds several kinds.</summary>
	[JsonPropertyName("item_type")]
	public string? ItemType { get; init; }
}

/// <summary>
///     Where items are declared (#527): the answer of <c>roslyn_get_project_info</c> to
///     <c>items</c>, read off the project files' text without an evaluation.
/// </summary>
internal sealed record DeclaredItemsResult(
	[property: JsonPropertyName("items")]          ProjectElementInfo[] Items,
	[property: JsonPropertyName("total")]          int                  Total,
	[property: JsonPropertyName("files_searched")] int                  FilesSearched
) : ToolResult;

/// <summary>A project edit that names something several elements set: nothing was written, and these are the elements to pick from.</summary>
internal sealed record ProjectCandidatesError(string Error, string? Hint) : ErrorResult(Error, Hint)
{
	[JsonPropertyName("candidates")]
	public ProjectElementInfo[]? Candidates { get; init; }
}
/// <summary>
///     What <c>roslyn_get_project_info</c> returns for a solution, given or the default one (#296):
///     the solution and every project of it, each in the shape a single project is returned in.
/// </summary>
internal sealed record SolutionInfoResult(
	[property: JsonPropertyName("solution")]      string              Solution,
	[property: JsonPropertyName("projects")]      ProjectInfoResult[] Projects,
	[property: JsonPropertyName("load_warnings")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]? LoadWarnings
) : ToolResult
{
	/// <summary>
	///     The configuration and properties the solution's workspace was loaded under (#603);
	///     absent for the defaults. Said once and not on each project: a workspace has one
	///     setting for all of them.
	/// </summary>
	[JsonPropertyName("loaded_under")]
	public BuildSettingsInfo? LoadedUnder { get; init; }
}

internal sealed record ProjectInfoResult(
	[property: JsonPropertyName("name")]                 string    Name,
	[property: JsonPropertyName("assembly_name")]        string    AssemblyName,
	[property: JsonPropertyName("file_path")]            string?   FilePath,
	[property: JsonPropertyName("target_framework")]     string?   TargetFramework,
	[property: JsonPropertyName("language_version")]     string    LanguageVersion,
	[property: JsonPropertyName("output_kind")]          string    OutputKind,
	[property: JsonPropertyName("nullable")]             string    Nullable,
	[property: JsonPropertyName("is_msbuild_workspace")] bool      IsMsbuildWorkspace,
	[property: JsonPropertyName("package_references")]   object[]  PackageReferences,
	[property: JsonPropertyName("additional_files")]     string[]  AdditionalFiles,
	[property: JsonPropertyName("version")]              string?   Version,
	[property: JsonPropertyName("root_namespace")]       string?   RootNamespace,
	[property: JsonPropertyName("target_frameworks")]    string[]? TargetFrameworks,
	[property: JsonPropertyName("allow_unsafe_blocks")]  bool?     AllowUnsafeBlocks,
	[property: JsonPropertyName("warnings_as_errors")]   bool?     WarningsAsErrors,
	[property: JsonPropertyName("load_warnings")]        string[]? LoadWarnings
) : ToolResult
{
	/// <summary>The evaluated value of each property asked for (#244), in the order asked.</summary>
	[JsonPropertyName("properties")]
	public EvaluatedPropertyInfo[]? Properties { get; init; }
	
	/// <summary>The items of each kind asked for as MSBuild evaluated them (#538), in the order asked.</summary>
	[JsonPropertyName("evaluated_items")]
	public EvaluatedItemsInfo[]? EvaluatedItems { get; init; }
	
	/// <summary>The configuration and target framework the evaluation was given, when it was given any.</summary>
	[JsonPropertyName("evaluated_for")]
	public EvaluatedForInfo? EvaluatedFor { get; init; }
	
	/// <summary>The configuration and properties the workspace was loaded under (#603); absent for the defaults.</summary>
	[JsonPropertyName("loaded_under")]
	public BuildSettingsInfo? LoadedUnder { get; init; }
	
	/// <summary>Why nothing was evaluated, where an evaluation was asked for or belongs to the answer.</summary>
	[JsonPropertyName("evaluation_unavailable")]
	public string? EvaluationUnavailable { get; init; }
}

/// <summary>
///     A property as MSBuild evaluated it. <c>value</c> is empty for a property that is not set:
///     MSBuild does not tell that from one set to nothing. <c>set_in</c> lists the elements of the
///     authored files that set it, absent when there is none in the files searched.
/// </summary>
internal sealed record EvaluatedPropertyInfo(
	[property: JsonPropertyName("name")]   string                Name,
	[property: JsonPropertyName("value")]  string                Value,
	[property: JsonPropertyName("set_in")] PropertySourceInfo[]? SetIn)
{
	/// <summary>Why <c>value</c> is empty though the property has one: it is not the project's to give.</summary>
	[JsonPropertyName("withheld")]
	public string? Withheld { get; init; }
}

/// <summary>
///     An element that sets a property: where it is, the condition on it or on its group, and its
///     text as written. <c>is_value</c> says whether that text is the evaluated value, and is absent
///     where the text holds a <c>$(…)</c> or <c>@(…)</c> that only an evaluation resolves.
/// </summary>
internal sealed record PropertySourceInfo(
	[property: JsonPropertyName("file")]      string  File,
	[property: JsonPropertyName("line")]      int     Line,
	[property: JsonPropertyName("condition")] string? Condition,
	[property: JsonPropertyName("text")]      string  Text,
	[property: JsonPropertyName("is_value")]  bool?   IsValue);

/// <summary>
///     The items of one kind as MSBuild evaluated them (#538). <c>total</c> counts the items the
///     entry matched, of which <c>items</c> lists the first; none for a kind the project has no
///     item of, which MSBuild does not tell from a kind nobody declares.
/// </summary>
internal sealed record EvaluatedItemsInfo(
	[property: JsonPropertyName("item_type")] string              ItemType,
	[property: JsonPropertyName("total")]     int                 Total,
	[property: JsonPropertyName("items")]     EvaluatedItemInfo[] Items);

/// <summary>
///     An evaluated item: its include, the metadata that is its own (not what MSBuild derives for
///     every item from its path), and the file that declared it, by its name alone where that is
///     no file of the workspace (the SDK's, a package's).
/// </summary>
internal sealed record EvaluatedItemInfo(
	[property: JsonPropertyName("include")]    string                      Include,
	[property: JsonPropertyName("metadata")]   Dictionary<string, string>? Metadata,
	[property: JsonPropertyName("defined_in")] string?                     DefinedIn)
{
	/// <summary>
	///     For a package reference without a version of its own under central package management:
	///     the version its <c>PackageVersion</c> pin has. NuGet applies the pin at restore, so the
	///     evaluated item has no <c>Version</c>.
	/// </summary>
	[JsonPropertyName("central_version")]
	public string? CentralVersion { get; init; }
	
	/// <summary>The file that declares the pin <c>central_version</c> is from.</summary>
	[JsonPropertyName("central_version_in")]
	public string? CentralVersionIn { get; init; }
	
	/// <summary>Why a value of the item is empty though it has one: it is not the project's to give.</summary>
	[JsonPropertyName("withheld")]
	public string? Withheld { get; init; }
}
internal sealed record EvaluatedForInfo(
	[property: JsonPropertyName("configuration")]    string? Configuration,
	[property: JsonPropertyName("target_framework")] string? TargetFramework);

internal sealed record CheckDriftResult(
	[property: JsonPropertyName("drifted")]              bool     Drifted,
	[property: JsonPropertyName("drifted_count")]        int      DriftedCount,
	[property: JsonPropertyName("drifted_files")]        string[] DriftedFiles,
	[property: JsonPropertyName("checked_count")]        int      CheckedCount,
	[property: JsonPropertyName("last_synced_utc")]      string   LastSyncedUtc,
	[property: JsonPropertyName("is_msbuild_workspace")] bool     IsMsbuildWorkspace,
	// Reference health is a second, independent axis: source can be perfectly in sync while the
	// workspace holds no metadata references at all. Reporting only drift gave a false all-clear
	// on exactly that failure (issue #235).
	[property: JsonPropertyName("workspace_healthy")]    bool     WorkspaceHealthy,
	[property: JsonPropertyName("projects_without_references")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]?                                            ProjectsWithoutReferences,
	// Kept their references, but MSBuild failed on their project file, so their compilation
	// options can be defaults: the same false all-clear, on options instead of references (#300).
	[property: JsonPropertyName("projects_with_load_failures")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]?                                            ProjectsWithLoadFailures,
	// The projects of projects_without_references that were never restored: no assets file, so a
	// newer SDK's design-time build gave them no references, and only a restore helps (#399).
	[property: JsonPropertyName("projects_not_restored")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]?                                            ProjectsNotRestored,
	// Have references, but not every compile-time assembly of their packages: a load that came up
	// short, which neither of the lists above can show (#456).
	[property: JsonPropertyName("projects_with_missing_references")]
	MissingReferencesInfo[]?                             ProjectsWithMissingReferences,
	[property: JsonPropertyName("last_unhealthy_load")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string?                                              LastUnhealthyLoad,
	// A third axis, and the only one that can report a file the workspace does not know about
	// yet: drifted_files is built from existing documents, so a brand-new file is invisible to it.
	[property: JsonPropertyName("reload_pending")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	bool                                                 ReloadPending
) : ToolResult
{
	/// <summary>
	///     A fourth axis (#495): the directories whose file watcher could not start. A change made
	///     there outside the server raises no event, so the three axes above are the only way it is
	///     found, and a new file is found by none of them. Absent when everything is watched.
	/// </summary>
	[JsonPropertyName("unwatched_roots")]
	public WatchRootProblemInfo[]? UnwatchedRoots { get; init; }
	
	/// <summary>
	///     The directories whose watcher runs and reported that it cannot watch everything under
	///     them (#499): changes in some of their subdirectories raise no event. Absent when there
	///     are none.
	/// </summary>
	[JsonPropertyName("degraded_roots")]
	public WatchRootProblemInfo[]? DegradedRoots { get; init; }
	
	/// <summary>
	///     The projects that import a file which is not there (#707): the load passed over the import,
	///     so they are held without what that file sets, and a build of them fails. Absent when none.
	/// </summary>
	[JsonPropertyName("projects_with_missing_imports")]
	public MissingImportInfo[]? ProjectsWithMissingImports { get; init; }
}

/// <summary>One import of a file that is not there: the project, the file and line of the <c>Import</c> element, its path as written, and the file that was looked for.</summary>
internal sealed record MissingImportInfo(
	[property: JsonPropertyName("project")]    string Project,
	[property: JsonPropertyName("file")]       string File,
	[property: JsonPropertyName("line")]       int    Line,
	[property: JsonPropertyName("import")]     string Import,
	[property: JsonPropertyName("looked_for")] string LookedFor);

/// <summary>
///     A project of <c>projects_with_missing_references</c>: how many of its packages' compile-time
///     assemblies it has no reference to, of how many, and the first of their file names.
/// </summary>
internal sealed record MissingReferencesInfo(
	[property: JsonPropertyName("project")]        string   Project,
	[property: JsonPropertyName("missing_count")]  int      MissingCount,
	[property: JsonPropertyName("expected_count")] int      ExpectedCount,
	[property: JsonPropertyName("missing")]        string[] Missing);

internal sealed record GetTriviaNoMatchResult(
	[property: JsonPropertyName("message")]       string   Message,
	[property: JsonPropertyName("provided_kind")] string   ProvidedKind,
	[property: JsonPropertyName("common_kinds")]  string[] CommonKinds
) : ToolResult, IToolError;

internal sealed record TriviaNodeSpan(
	[property: JsonPropertyName("start")]      int Start,
	[property: JsonPropertyName("end")]        int End,
	[property: JsonPropertyName("start_line")] int StartLine,
	[property: JsonPropertyName("end_line")]   int EndLine
);

internal sealed record TriviaNodeResult(
	[property: JsonPropertyName("node_kind")]       string         NodeKind,
	[property: JsonPropertyName("node_span")]       TriviaNodeSpan NodeSpan,
	[property: JsonPropertyName("node_text")]       string         NodeText,
	[property: JsonPropertyName("leading_trivia")]  object[]       LeadingTrivia,
	[property: JsonPropertyName("trailing_trivia")] object[]       TrailingTrivia
);

internal sealed record GetTriviaResult(
	[property: JsonPropertyName("file")]           string   File,
	[property: JsonPropertyName("total_nodes")]    int      TotalNodes,
	[property: JsonPropertyName("filtered_nodes")] int      FilteredNodes,
	[property: JsonPropertyName("skip")]           int      Skip,
	[property: JsonPropertyName("take")]           int      Take,
	[property: JsonPropertyName("results")]        object[] Results,
	[property: JsonPropertyName("page_token")]     string?  PageToken,
	[property: JsonPropertyName("has_more")]       bool     HasMore
) : ToolResult;

internal sealed record TriviaEntry(
	[property: JsonPropertyName("kind")] string     Kind,
	[property: JsonPropertyName("text")] string     Text,
	[property: JsonPropertyName("span")] TriviaSpan Span
);

internal sealed record TriviaSpan(
	[property: JsonPropertyName("start")] int Start,
	[property: JsonPropertyName("end")]   int End
);

/// <summary>The findings of <c>roslyn_get_diagnostics</c> in one file (#487), by the declaration each is in.</summary>
internal sealed record DiagnosticFileGroup(
	[property: JsonPropertyName("file")] string File,
	// Set where the call covers several projects (#296).
	[property: JsonPropertyName("project")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Project,
	[property: JsonPropertyName("in")]   DiagnosticDeclarationGroup[] In
);

/// <summary>
///     The findings in one declaration: what it is, the lines it takes and where its node starts,
///     as a text search names them. All three are absent for findings in no declaration: a using
///     directive, a namespace line.
/// </summary>
internal sealed record DiagnosticDeclarationGroup(
	[property: JsonPropertyName("declaration")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Declaration,
	[property: JsonPropertyName("lines")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lines,
	[property: JsonPropertyName("at")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? At,
	[property: JsonPropertyName("findings")] DiagnosticFinding[] Findings
);

/// <summary>
///     One thing found, once for all the places it was found in within a declaration: an analyzer
///     reports one message many times. <see cref="Places"/> is absent for a finding with no place
///     in a file, which names its <see cref="Project"/> instead where there are several.
/// </summary>
internal sealed record DiagnosticFinding(
	[property: JsonPropertyName("code")]     string Code,
	[property: JsonPropertyName("severity")] string Severity,
	[property: JsonPropertyName("message")]  string Message
)
{
	[JsonPropertyName("places")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public DiagnosticPlaceAt[]? Places { get; init; }
	
	[JsonPropertyName("project")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Project { get; init; }
	
	/// <summary>The target frameworks a build reported the finding under, where MSBuild says (<c>roslyn_build_project</c>).</summary>
	[JsonPropertyName("target_frameworks")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[]? TargetFrameworks { get; init; }
}

/// <summary>Where a finding is: the line, the column, and the text of the line.</summary>
internal sealed record DiagnosticPlaceAt(
	[property: JsonPropertyName("line")]   int Line,
	[property: JsonPropertyName("column")] int Column,
	[property: JsonPropertyName("text")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text
);

internal sealed record DiagnosticsResult(
	[property: JsonPropertyName("summary")]       string           Summary,
	[property: JsonPropertyName("source")]        string           Source,
	[property: JsonPropertyName("error_count")]   int              ErrorCount,
	[property: JsonPropertyName("warning_count")] int              WarningCount,
	[property: JsonPropertyName("total")]         int              Total,
	[property: JsonPropertyName("returned")]      int              Returned,
	[property: JsonPropertyName("has_more")]      bool             HasMore,
	[property: JsonPropertyName("page_token")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string?                                       PageToken,
	// The findings that have a place in a file, by file and by the declaration each is in
	// (#487). Null when no findings were asked for (take: 0), empty when none were found.
	[property: JsonPropertyName("files")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	DiagnosticFileGroup[]?                        Files,
	// The findings with no place in a file: an analyzer that did not load, a missing reference.
	[property: JsonPropertyName("general")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	DiagnosticFinding[]?                          General,
	[property: JsonPropertyName("possible_workspace_load_issue")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	bool                                         PossibleWorkspaceLoadIssue,
	// Present only when the workspace is genuinely unhealthy — the symptom shows up here, so the
	// evidence has to be here too rather than only on roslyn_get_project_info (issue #235).
	[property: JsonPropertyName("load_warnings")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]?                                    LoadWarnings
) : ToolResult
{
	/// <summary>With includeAnalyzers: how many analyzers ran. Absent when none did.</summary>
	[JsonPropertyName("analyzers_run")]
	public AnalyzersRun? AnalyzersRun { get; init; }
	
	/// <summary>The errors that follow from the load, counted instead of listed (#603). Absent when every error is listed.</summary>
	[JsonPropertyName("errors_from_load")]
	public ErrorsFromLoad? ErrorsFromLoad { get; init; }
	
	/// <summary>With changedOnly: what was found in files the git working tree does not change, counted (<c>25 warning(s) in 14 unchanged file(s)</c>).</summary>
	[JsonPropertyName("not_listed")]
	public string? NotListed { get; init; }
}

/// <summary>
///     The errors a load that came up short of references leaves in the code, counted (#603): how
///     many, by code, in how many files, and the messages that come most often, which name the
///     namespaces that were not found.
/// </summary>
internal sealed record ErrorsFromLoad(
	[property: JsonPropertyName("count")]    int                     Count,
	[property: JsonPropertyName("codes")]    Dictionary<string, int> Codes,
	[property: JsonPropertyName("files")]    int                     Files,
	[property: JsonPropertyName("examples")] string[]                Examples
);

/// <summary>
///     The analyzers a diagnostics call ran: Roslyn's IDE analyzers, and the ones the project's
///     analyzer references gave. Over a solution, the sum of its projects.
/// </summary>
internal sealed record AnalyzersRun(
	[property: JsonPropertyName("built_in")]     int BuiltIn,
	[property: JsonPropertyName("from_project")] int FromProject
);

internal sealed record ListFilesResult(
	[property: JsonPropertyName("files")]      string[] Files,
	[property: JsonPropertyName("count")]      int      Count,
	[property: JsonPropertyName("skip")]       int      Skip,
	[property: JsonPropertyName("take")]       int      Take,
	[property: JsonPropertyName("page_token")] string?  PageToken,
	[property: JsonPropertyName("has_more")]   bool     HasMore
) : ToolResult;

internal sealed record ListFilesEmptyResult(
	[property: JsonPropertyName("files")]         string[]  Files,
	[property: JsonPropertyName("count")]         int       Count,
	[property: JsonPropertyName("close_matches")] string[]? CloseMatches
) : ToolResult;

/// <summary>
///     The hits of <c>roslyn_search_files</c> in one file (#460), by the declaration each is in.
/// </summary>
internal sealed record SearchFileGroup(
	[property: JsonPropertyName("file")] string                   File,
	// "disk" for a file read from disk (#327); absent for a document of the workspace, the usual case.
	[property: JsonPropertyName("source")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source,
	[property: JsonPropertyName("in")]   SearchDeclarationGroup[] In
)
{
	/// <summary>
	///     In a search across solutions (#555), the solutions the file's places were seen from,
	///     when that is not every solution searched: a file of the shared project is seen from
	///     all of them, and saying so on every file would say nothing.
	/// </summary>
	[JsonPropertyName("solutions")]
	[JsonPropertyOrder(1)]
	public string[]? Solutions { get; init; }
}

/// <summary>
///     What a search across solutions (#555) did with one solution of the set: <c>searched</c>,
///     <c>skipped</c>, <c>failed</c> or <c>not reached</c>, with the reason for all but the first.
///     <see cref="Loaded"/> is set when the solution was loaded for the search, and says whether
///     it was kept. <see cref="Found"/> counts what the search of that solution found, before
///     the places several solutions share are listed once.
/// </summary>
internal sealed record SolutionSearched(
	[property: JsonPropertyName("solution")] string Solution,
	[property: JsonPropertyName("state")]    string State
)
{
	[JsonPropertyName("found")]
	public int? Found { get; init; }
	
	[JsonPropertyName("loaded")]
	public string? Loaded { get; init; }
	
	[JsonPropertyName("ms")]
	public long? Ms { get; init; }
	
	[JsonPropertyName("reason")]
	public string? Reason { get; init; }
}

/// <summary>
///     The files a search over disk files did not search (#327), by reason. A count that is zero is
///     left out, and the whole object when every file was searched.
/// </summary>
internal sealed record SearchSkipped(
	[property: JsonPropertyName("binary")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Binary,
	[property: JsonPropertyName("unreadable")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Unreadable,
	[property: JsonPropertyName("line_too_long")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int LineTooLong,
	[property: JsonPropertyName("outside_workspace")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int OutsideWorkspace,
	[property: JsonPropertyName("pattern_timeout")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int PatternTimeout
);

/// <summary>
///     The hits in one declaration: what it is (<c>method Enqueue</c>), the lines it takes from its
///     attached comment to its end (<c>108-158</c>, what to read to see all of it), and where its
///     node starts (<c>112:2</c>, the line and column <c>roslyn_replace_in_code</c> takes). All
///     three are absent for hits in no declaration: a using directive, a namespace line.
/// </summary>
internal sealed record SearchDeclarationGroup(
	[property: JsonPropertyName("declaration")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?     Declaration,
	[property: JsonPropertyName("lines")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?     Lines,
	[property: JsonPropertyName("at")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?     At,
	[property: JsonPropertyName("matches")]                                 SearchHit[] Matches
);

/// <summary>One matching line. <see cref="Declares"/> is set when the match is on the name of the declaration it is in.</summary>
internal sealed record SearchHit(
	[property: JsonPropertyName("line")] int    Line,
	[property: JsonPropertyName("text")] string Text,
	[property: JsonPropertyName("declares")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Declares
)
{
	// What the tools that find more than a line say about a place (#487). A string literal:
	// the column it starts at, since a line can hold several, and its decoded value. A semantic
	// search over all contexts: the context this match was found in.
	[JsonPropertyName("column")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? Column { get; init; }
	
	[JsonPropertyName("context")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Context { get; init; }
	
	[JsonPropertyName("value")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Value { get; init; }
}

internal sealed record SearchFilesResult(
	[property: JsonPropertyName("files")]         SearchFileGroup[] Files,
	[property: JsonPropertyName("total_matches")] int      TotalMatches,
	[property: JsonPropertyName("returned")]      int      Returned,
	[property: JsonPropertyName("page_token")]    string?  PageToken,
	[property: JsonPropertyName("has_more")]      bool     HasMore
) : ToolResult
{
	[JsonPropertyName("skipped")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public SearchSkipped? Skipped { get; init; }
}

internal sealed record SemanticSearchResult(
	// By file and declaration, as roslyn_search_files lists its hits (#487).
	[property: JsonPropertyName("files")]         SearchFileGroup[] Files,
	[property: JsonPropertyName("total_matches")] int      TotalMatches,
	[property: JsonPropertyName("returned")]      int      Returned,
	[property: JsonPropertyName("page_token")]    string?  PageToken,
	[property: JsonPropertyName("has_more")]      bool     HasMore,
	[property: JsonPropertyName("context")]       string?  Context = null
) : ToolResult;

internal sealed record DiscoveryKindsResult(
	[property: JsonPropertyName("mode")]         string   Mode,
	[property: JsonPropertyName("count")]        int      Count,
	[property: JsonPropertyName("common_kinds")] string[] CommonKinds,
	[property: JsonPropertyName("all_kinds")]    string[] AllKinds
) : ToolResult;

internal sealed record DetailedErrorResult(
	[property: JsonPropertyName("details")] string Details
) : ToolResult, IToolError;

// ── Build tools ─────────────────────────────────────────────────────────────

/// <summary>One project's output of a build: the project as MSBuild names it, and the assembly it wrote.</summary>
internal sealed record BuildOutput(
	[property: JsonPropertyName("project")] string Project,
	[property: JsonPropertyName("path")]    string Path);
internal sealed record BuildResult(
	[property: JsonPropertyName("succeeded")]     bool             Succeeded,
	[property: JsonPropertyName("error_count")]   int              ErrorCount,
	[property: JsonPropertyName("warning_count")] int              WarningCount,
	// The errors and warnings as roslyn_get_diagnostics lists its findings (#487): by file and
	// by the declaration each is in, once per code and message with its places. The ones with
	// no place in a source file (a restore error, an MSBuild error of the project) are under
	// general, each with the file MSBuild named as its project.
	[property: JsonPropertyName("files")]         DiagnosticFileGroup[] Files,
	[property: JsonPropertyName("general")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DiagnosticFinding[]? General,
	[property: JsonPropertyName("source")]        string           Source,
	[property: JsonPropertyName("build_skipped")] bool             BuildSkipped,
	[property: JsonPropertyName("skip_reason")]   string?          SkipReason,
	[property: JsonPropertyName("duration_ms")]   long             DurationMs,
	[property: JsonPropertyName("exit_code")]     int?             ExitCode,      // null when build_skipped is true (no build ran)
	[property: JsonPropertyName("error_details")] string?          ErrorDetails = null // the failed build's output tail, when its output parsed into no error finding (files[] and general hold none)
) : ToolResult
{
	/// <summary>The errors of the Roslyn check that follow from the load, counted instead of listed (#603).</summary>
	[JsonPropertyName("errors_from_load")]
	public ErrorsFromLoad? ErrorsFromLoad { get; init; }
	
	/// <summary>With changedOnly: the warnings in files the git working tree does not change, counted.</summary>
	[JsonPropertyName("not_listed")]
	public string? NotListed { get; init; }
	
	/// <summary>
	///     The configuration a build ran under (#617); absent where none ran. An agent about to start
	///     what it had built looked at the output's timestamp to learn which build that was.
	/// </summary>
	[JsonPropertyName("configuration")]
	public string? Configuration { get; init; }
	
	/// <summary>What the build wrote, per project, as MSBuild reported it (#660); absent where none ran or nothing was written. Thirty at most.</summary>
	[JsonPropertyName("outputs")]
	public BuildOutput[]? Outputs { get; init; }
	
	/// <summary>How many outputs there are, where <see cref="Outputs"/> does not list them all.</summary>
	[JsonPropertyName("output_count")]
	public int? OutputCount { get; init; }
	
	/// <summary>What named <see cref="Configuration"/>: the session, the environment, or MSBuild's default, which is a default and no more.</summary>
	[JsonPropertyName("configuration_source")]
	public string? ConfigurationSource { get; init; }
}

/// <summary>
///     What a test run came to (#662). The counts are absent where neither a result file nor the
///     run's summary gave them (a run ended at its limit, a runner that wrote in another language):
///     a zero there would read as "no test failed".
/// </summary>
internal sealed record RunTestsResult(
	[property: JsonPropertyName("succeeded")]   bool   Succeeded,
	[property: JsonPropertyName("total")]       int?   Total,
	[property: JsonPropertyName("passed")]      int?   Passed,
	[property: JsonPropertyName("failed")]      int?   Failed,
	[property: JsonPropertyName("skipped")]     int?   Skipped,
	[property: JsonPropertyName("duration_ms")] long   DurationMs,
	[property: JsonPropertyName("platform")]    string Platform
) : ToolResult
{
	/// <summary>Where the counts and the tests listed come from: <c>trx</c>, a result file, or <c>output</c>, the run's own summary, which names no test.</summary>
	[JsonPropertyName("results_from")]
	public string? ResultsFrom { get; init; }
	
	/// <summary>The exit code of <c>dotnet test</c>; absent where no test run was started or it was ended at its limit.</summary>
	[JsonPropertyName("exit_code")]
	public int? ExitCode { get; init; }
	
	[JsonPropertyName("timed_out")]
	public bool? TimedOut { get; init; }
	
	/// <summary>The failed tests, thirty at most; <see cref="FailedNotListed"/> counts the rest.</summary>
	[JsonPropertyName("failed_tests")]
	public FailedTest[]? FailedTests { get; init; }
	
	[JsonPropertyName("failed_not_listed")]
	public int? FailedNotListed { get; init; }
	
	[JsonPropertyName("skipped_tests")]
	public SkippedTest[]? SkippedTests { get; init; }
	
	[JsonPropertyName("skipped_not_listed")]
	public int? SkippedNotListed { get; init; }
	
	/// <summary>The end of the run's output, where the tests listed do not explain how it ended.</summary>
	[JsonPropertyName("output")]
	public string? Output { get; init; }
	
	/// <summary>Set where the build before the run failed: no test ran, and the errors follow as the build tool lists them.</summary>
	[JsonPropertyName("build_failed")]
	public bool? BuildFailed { get; init; }
	
	[JsonPropertyName("error_count")]
	public int? ErrorCount { get; init; }
	
	[JsonPropertyName("files")]
	public DiagnosticFileGroup[]? Files { get; init; }
	
	[JsonPropertyName("general")]
	public DiagnosticFinding[]? General { get; init; }
	
	[JsonPropertyName("error_details")]
	public string? ErrorDetails { get; init; }
}

/// <summary>
///     One failed test: what it said, and the first frame of its stack that is in a source file
///     the workspace may read, as a search names a place: the file, the line with its text, and
///     the declaration around it with the lines to read and where its node starts.
/// </summary>
internal sealed record FailedTest(
	[property: JsonPropertyName("name")]    string  Name,
	[property: JsonPropertyName("message")] string? Message
)
{
	[JsonPropertyName("file")]
	public string? File { get; init; }
	
	[JsonPropertyName("line")]
	public int? Line { get; init; }
	
	[JsonPropertyName("text")]
	public string? Text { get; init; }
	
	[JsonPropertyName("in")]
	public string? In { get; init; }
	
	[JsonPropertyName("lines")]
	public string? Lines { get; init; }
	
	[JsonPropertyName("at")]
	public string? At { get; init; }
	
	/// <summary>The frames of the stack that name a source file, eight at most, with paths from the workspace root.</summary>
	[JsonPropertyName("stack")]
	public string[]? Stack { get; init; }
	
	/// <summary>What the test wrote to standard output, cut to 2,000 characters.</summary>
	[JsonPropertyName("output")]
	public string? Output { get; init; }
	
	[JsonPropertyName("duration_ms")]
	public long? DurationMs { get; init; }
	
	/// <summary>The test assembly, where the run had several.</summary>
	[JsonPropertyName("assembly")]
	public string? Assembly { get; init; }
	
	/// <summary>The target framework the test failed under, where the run had several.</summary>
	[JsonPropertyName("target_framework")]
	public string? Framework { get; init; }
}

internal sealed record SkippedTest(
	[property: JsonPropertyName("name")]   string  Name,
	[property: JsonPropertyName("reason")] string? Reason
);
internal sealed record ReplaceInCodeResult(
	[property: JsonPropertyName("applied")]       bool     Applied,
	[property: JsonPropertyName("change_count")]  int      ChangeCount,
	[property: JsonPropertyName("changed_nodes")] object[] ChangedNodes,
	[property: JsonPropertyName("message")]       string?  Message     = null,
	// Set only where the file as the edit leaves it was parsed and found free of errors (a write,
	// a dry run); absent where nothing was parsed (no match, several matches), which it used to
	// answer true for as well.
	[property: JsonPropertyName("syntax_valid")]  bool?    SyntaxValid = null
) : ToolResult
{
	// What the file holds instead, when nothing matched (#476).
	[JsonPropertyName("candidates")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public ReplaceInCodeCandidate[]? Candidates { get; init; }
	
	// The snapshot of the file as it was before the write (#513): what roslyn_local_history
	// restores it from in one call. Absent when nothing was written.
	[JsonPropertyName("backup_token")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? BackupToken { get; init; }
}

/// <summary>A node <c>roslyn_replace_in_code</c> could have been pointed at: its declared name, or the start of its text, and where it starts.</summary>
internal sealed record ReplaceInCodeCandidate(
	[property: JsonPropertyName("name")]   string Name,
	[property: JsonPropertyName("line")]   int    Line,
	[property: JsonPropertyName("column")] int    Column
);

internal sealed record ReplaceInCodeNodeInfo(
	[property: JsonPropertyName("original_text")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string? OriginalText,
	[property: JsonPropertyName("line")]   int Line,
	[property: JsonPropertyName("column")] int Column
);

internal sealed record ReplaceInCodeSyntaxError(
	[property: JsonPropertyName("details")]
	string    Details,
	[property: JsonPropertyName("changed_nodes")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	object[]? ChangedNodes = null
) : ToolResult, IToolError;

internal sealed record ReloadResult(
	[property: JsonPropertyName("message")]  string   Message,
	[property: JsonPropertyName("unloaded")] string[] Unloaded
) : ToolResult;

internal sealed record DebugAttachResult(
	[property: JsonPropertyName("attached")] bool   Attached,
	[property: JsonPropertyName("pid")]      int    Pid,
	[property: JsonPropertyName("message")]  string Message
) : ToolResult;

internal sealed record DebugAlreadyAttachedResult(
	[property: JsonPropertyName("already_attached")] bool   AlreadyAttached,
	[property: JsonPropertyName("pid")]              int    Pid,
	[property: JsonPropertyName("message")]          string Message
) : ToolResult;

// ── Base class error shapes ──────────────────────────────────────────────────

internal sealed record PathErrorResult(
	[property: JsonPropertyName("message")]        string    Message,
	[property: JsonPropertyName("provided_path")]  string?   ProvidedPath  = null,
	[property: JsonPropertyName("search_path")]    string?   SearchPath    = null,
	[property: JsonPropertyName("directory")]      string?   Directory     = null,
	[property: JsonPropertyName("file_name")]      string?   FileName      = null,
	[property: JsonPropertyName("found_projects")] string[]? FoundProjects = null,
	[property: JsonPropertyName("found_in")]       string[]? FoundIn       = null,
	[property: JsonPropertyName("found_solutions")] string[]? FoundSolutions = null,
	[property: JsonPropertyName("searched_solutions")] string[]? SearchedSolutions = null
) : ToolResult, IToolError;

internal sealed record UnexpectedErrorResult(
	[property: JsonPropertyName("message")] string Message,
	[property: JsonPropertyName("type")]    string Type
) : ToolResult, IToolError;

/// <summary>
///     Transient workspace failure — almost always the workspace resolving a project mid-reload:
///     a prior edit triggered an MSBuild reload and this call landed before it settled. The operation
///     is safe to retry once the reload completes (seconds). <see cref="Fault"/> carries the underlying
///     exception type and message for log diagnosis; <see cref="Retryable"/> is always <see langword="true"/>.
///     Returned by <see cref="RoslynMcpTool"/>'s resolution guards, for every tool, instead of letting the
///     exception propagate unhandled (which the MCP transport reports as an opaque invocation error).
/// </summary>
internal sealed record TransientWorkspaceError(
	[property: JsonPropertyName("fault")]     string Fault,
	[property: JsonPropertyName("retryable")] bool   Retryable = true
) : ToolResult, IToolError;


// ── Editing tools ────────────────────────────────────────────────────────────

internal sealed record ReplaceInFileResult : ToolResult
{
	public ReplaceInFileResult(bool applied, int matchCount, IEnumerable<int> changedLines, string? Message = null)
	{
		Applied           = applied;
		MatchCount        = matchCount;
		ChangedLineRanges = CompactLineRanges(changedLines);
		this.Message      = Message;
	}

	[property: JsonPropertyName("applied")]             public bool        Applied           { get; }
	[property: JsonPropertyName("match_count")]         public int         MatchCount        { get; }
	[property: JsonPropertyName("changed_line_ranges")] public LineRange[] ChangedLineRanges { get; }
	[property: JsonPropertyName("message")]             public string?     Message           { get; }
	
	// The places a literal pattern matched, when it matched several and none was replaced (#476):
	// grouped as a text search groups its hits, so the answer shows which one to narrow to.
	[JsonPropertyName("matches")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public SearchDeclarationGroup[]? Matches { get; init; }
	
	// The snapshot of the file as it was before the write (#513): what roslyn_local_history
	// restores it from in one call. The tool agents edit with is the one whose edits are undone
	// most, and it answered no handle for that. Absent when nothing was written.
	[JsonPropertyName("backup_token")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? BackupToken { get; init; }
}

/// <summary>
///     The answer of <c>roslyn_multi_edit</c> (#475): whether the batch was written, how many
///     edits it had, and the files with what changed in them. <see cref="Edits"/> has the edits
///     that cannot be made when the batch is refused for them (#643), and every edit's outcome
///     when the batch was written in part. For a batch that can be
///     made it has only the edits that changed another number of places than one, and is absent
///     when there is none (#490).
/// </summary>
internal sealed record MultiEditResult(
	[property: JsonPropertyName("applied"), JsonPropertyOrder(-2)] bool            Applied,
	[property: JsonPropertyName("edit_count")] int                 EditCount,
	[property: JsonPropertyName("edits")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MultiEditOutcome[]? Edits,
	[property: JsonPropertyName("files")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MultiEditFile[]? Files,
	// Before every list (#643): a refusal read after the edits it lists was read past.
	[property: JsonPropertyName("message"), JsonPropertyOrder(-1)]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?          Message
) : ToolResult
{
	internal static LineRange[] Ranges(IEnumerable<int> sortedDistinctLines) => CompactLineRanges(sortedDistinctLines);
	
	/// <summary>What the compile check of a batch that asked for one came to, when it found nothing (#630): absent where nothing was compiled.</summary>
	[JsonPropertyName("compile_check")]
	public string? CompileCheck { get; init; }
	
	/// <summary>The number of compile errors the batch would add, of which <see cref="AddedErrors"/> may list only the first.</summary>
	[JsonPropertyName("added_error_count")]
	public int? AddedErrorCount { get; init; }
	
	/// <summary>The compile errors the batch would add, grouped as <c>roslyn_get_diagnostics</c> groups its findings.</summary>
	[JsonPropertyName("added_errors")]
	public DiagnosticFileGroup[]? AddedErrors { get; init; }
	
	/// <summary>The added errors with no place in a file.</summary>
	[JsonPropertyName("added_errors_general")]
	public DiagnosticFinding[]? AddedErrorsGeneral { get; init; }
	
	/// <summary>
	///     The token a batch that was not written is kept under (#652): the next call names it as
	///     <c>retry</c> and sends only the edits that change. Before the lists, beside the message
	///     that says how.
	/// </summary>
	[JsonPropertyName("retry_token"), JsonPropertyOrder(-1)]
	public string? RetryToken { get; init; }
}

/// <summary>
///     One edit of a batch: which it was (1-based), whether it can be made, and what it does or
///     why not. <see cref="Error"/> is the answer the edit's own tool would have given, whole.
/// </summary>
internal sealed record MultiEditOutcome(
	[property: JsonPropertyName("edit")]   int    Edit,
	[property: JsonPropertyName("op")]     string Op,
	[property: JsonPropertyName("file")]   string File,
	[property: JsonPropertyName("ok")]     bool   Ok,
	[property: JsonPropertyName("detail")] string Detail
)
{
	[JsonPropertyName("error")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public object? Error { get; init; }
}

/// <summary>
///     One file of a batch: the line ranges the batch changed, in the file as it is afterwards, and
///     the token that restores it. <see cref="State"/> is absent for a file that was written, and
///     says <c>failed</c> or <c>not_written</c> otherwise.
/// </summary>
internal sealed record MultiEditFile(
	[property: JsonPropertyName("file")]                string      File,
	[property: JsonPropertyName("changed_line_ranges")] LineRange[] ChangedLineRanges
)
{
	[JsonPropertyName("backup_token")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? BackupToken { get; init; }
	
	/// <summary><c>true</c> for a file the batch creates (#658); absent for one that was there.</summary>
	[JsonPropertyName("created")]
	public bool? Created { get; init; }
	
	/// <summary>The line endings of a file the batch writes whole, as <c>roslyn_write_file</c> names them.</summary>
	[JsonPropertyName("line_endings")]
	public string? LineEndings { get; init; }
	
	[JsonPropertyName("state")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? State { get; init; }
	
	[JsonPropertyName("error")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Error { get; init; }
}

internal sealed record InsertLinesResult : ToolResult
{
	public InsertLinesResult(bool applied, int insertedAt, int lineCount, IEnumerable<int> insertedLines, string? backupToken = null, string? message = null)
	{
		Applied            = applied;
		InsertedAt         = insertedAt;
		LineCount          = lineCount;
		InsertedLineRanges = CompactLineRanges(insertedLines);
		BackupToken        = backupToken;
		Message            = message;
	}

	[property: JsonPropertyName("applied")]              public bool        Applied             { get; }
	[property: JsonPropertyName("inserted_at")]          public int         InsertedAt          { get; }
	[property: JsonPropertyName("line_count")]           public int         LineCount           { get; }
	[property: JsonPropertyName("inserted_line_ranges")] public LineRange[] InsertedLineRanges  { get; }
	[property: JsonPropertyName("backup_token")]         public string?     BackupToken         { get; }
	[property: JsonPropertyName("message")]              public string?     Message             { get; }
}

// ── Refactoring tools ────────────────────────────────────────────────────────

internal sealed record ChangeSignatureResult(
	// Never set: the diff follows the record as raw text, where it is not escaped (#491).
	[property: JsonPropertyName("diff")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string?  Diff,
	[property: JsonPropertyName("token")]               string   Token,
	[property: JsonPropertyName("message")]             string   Message,
	[property: JsonPropertyName("parameters_added")]    string[] ParametersAdded,
	[property: JsonPropertyName("deprecation_message")] string?  DeprecationMessage,
	[property: JsonPropertyName("files_affected")]      int      FilesAffected
) : ToolResult;

// ── Syntax check ─────────────────────────────────────────────────────────────

/// <summary>Result returned by <c>roslyn_check_syntax</c>.</summary>
internal sealed record CheckSyntaxResult(
	[property: JsonPropertyName("valid")]         bool             Valid,
	[property: JsonPropertyName("error_count")]   int              ErrorCount,
	[property: JsonPropertyName("warning_count")] int              WarningCount,
	[property: JsonPropertyName("items")]         DiagnosticItem[] Items
) : ToolResult
{
	/// <summary>Where a snippet checked in a file went (#625): the file's type, the end of its namespace, or the whole file.</summary>
	[JsonPropertyName("placed_in")]
	public string? PlacedIn { get; init; }
	
	/// <summary>The declarations of the file the snippet's own took the place of (#625).</summary>
	[JsonPropertyName("replaced")]
	public string[]? Replaced { get; init; }
}

// ── Server info ──────────────────────────────────────────────────────────────

internal sealed record InfoResult(
	[property: JsonPropertyName("version")]           string  Version,
	[property: JsonPropertyName("pid")]               int     Pid,
	[property: JsonPropertyName("uptime_seconds")]    long    UptimeSeconds,
	[property: JsonPropertyName("msbuild_discovery")] string  MsbuildDiscovery,
	[property: JsonPropertyName("prune_errors")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	IReadOnlyDictionary<string, DateTimeOffset[]>?    PruneErrors = null,
	[property: JsonPropertyName("marker")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string?                                           Marker = null,
	[property: JsonPropertyName("code_actions")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	CodeActionsInfo?                                  CodeActions = null,
	[property: JsonPropertyName("default_workspace")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	DefaultWorkspaceInfo?                             DefaultWorkspace = null
) : ToolResult
{
	/// <summary>
	///     The workspaces the server holds, each with its live watch roots, the ones that are not
	///     watched (#495) and the ones watched only in part (#499). The sum of <c>watch_roots</c> is the watcher instances the server takes
	///     from the system, of which Linux gives a user 128 by default.
	/// </summary>
	[JsonPropertyName("workspaces")]
	public WorkspaceWatchInfo[]? Workspaces { get; init; }
	
	/// <summary>
	///     The configuration and properties the command line or the environment set for every
	///     workspace (#603); absent when neither set any. What a project's own config file sets is
	///     said per workspace, in <c>loaded_under</c>.
	/// </summary>
	[JsonPropertyName("build_settings")]
	public BuildSettingsInfo? BuildSettings { get; init; }
}

/// <summary>
///     One loaded workspace in <c>roslyn_info</c>: its root, its file watching, and the projects in it that were
///     never restored (#549), which otherwise showed first as errors for every type of their packages.
/// </summary>
internal sealed record WorkspaceWatchInfo(
	[property: JsonPropertyName("root")]            string           Root,
	[property: JsonPropertyName("watch_roots")]     int              WatchRoots,
	[property: JsonPropertyName("unwatched_roots")] WatchRootProblemInfo[]? UnwatchedRoots,
	[property: JsonPropertyName("degraded_roots")]  WatchRootProblemInfo[]? DegradedRoots,
	[property: JsonPropertyName("projects_not_restored")] string[]? ProjectsNotRestored = null
)
{
	/// <summary>The configuration and properties the workspace was loaded under (#603); absent for the defaults.</summary>
	[JsonPropertyName("loaded_under")]
	public BuildSettingsInfo? LoadedUnder { get; init; }
}

/// <summary>
///     A configuration and global properties as an answer names them (#603), each with the setting it
///     came from (<c>--configuration</c>, <c>ROSLYNMCP_PROPERTIES</c>, <c>.madq_roslynmcp.json</c>, …).
/// </summary>
internal sealed record BuildSettingsInfo(
	[property: JsonPropertyName("configuration")]        string?                     Configuration,
	[property: JsonPropertyName("configuration_source")] string?                     ConfigurationSource,
	[property: JsonPropertyName("properties")]           Dictionary<string, string>? Properties,
	[property: JsonPropertyName("properties_source")]    string?                     PropertiesSource
)
{
	/// <summary>The settings as an answer names them, or null where none is set.</summary>
	public static BuildSettingsInfo? From(BuildSettings settings)
		=> settings.IsNone ? null : new(
			settings.Configuration,
			settings.ConfigurationSource,
			settings.Properties.IsEmpty ? null : settings.Properties.ToDictionary(property => property.Key, property => property.Value),
			settings.PropertiesSource);
}

/// <summary>A directory that is not watched, or only in part, with the watcher's own words, as an answer names it.</summary>
internal sealed record WatchRootProblemInfo(
	[property: JsonPropertyName("path")]   string Path,
	[property: JsonPropertyName("reason")] string Reason
);

/// <summary>
///     What an omitted <c>projectPath</c> stands for, as <c>roslyn_info</c> reports it (#298): the
///     solution or project, or <paramref name="Unavailable"/> saying why there is none, with the
///     root it was looked for in and what named that root (<c>--root</c>, <c>positional argument</c>,
///     <c>ROSLYNMCP_ROOT</c> or <c>server working directory</c>).
/// </summary>
internal sealed record DefaultWorkspaceInfo(
	[property: JsonPropertyName("path")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string? Path,
	[property: JsonPropertyName("root")]        string Root,
	[property: JsonPropertyName("root_source")] string RootSource,
	[property: JsonPropertyName("unavailable")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string? Unavailable
)
{
	/// <summary>
	///     The solutions below a root that is a solution set (#501), where there is no one path:
	///     a call lands in the solution above the file it names.
	/// </summary>
	[JsonPropertyName("solutions")]
	public SolutionSetMember[]? Solutions { get; init; }
}

/// <summary>One solution of a solution set, relative to the root, and whether its workspace is loaded.</summary>
internal sealed record SolutionSetMember(
	[property: JsonPropertyName("path")]   string Path,
	[property: JsonPropertyName("loaded")] bool   Loaded
);

/// <summary>
///     The code-action host as <c>roslyn_info</c> reports it (#389): whether the Features composition
///     has happened and what it cost, and every provider source loaded so far with what it yielded
///     and what went wrong — the place to look when a configured provider does not show up.
/// </summary>
internal sealed record CodeActionsInfo(
	[property: JsonPropertyName("composed")]       bool                 Composed,
	[property: JsonPropertyName("composition_ms")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	long?                                                               CompositionMs,
	[property: JsonPropertyName("assemblies")]
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	string[]?                                                           Assemblies,
	[property: JsonPropertyName("user_config")]    string               UserConfig,
	[property: JsonPropertyName("sources")]        ProviderSourceInfo[] Sources
)
{
	/// <summary>
	///     The project sources left out of <see cref="Sources"/> because they loaded without a problem
	///     and hold neither a refactoring nor a fix (#448): the helper assemblies of analyzer packages,
	///     source generators and analyzer-only assemblies, which made up some thirty of forty-two
	///     entries on a repository with a few analyzer packages. Absent when none was left out.
	/// </summary>
	[JsonPropertyName("sources_without_providers")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? SourcesWithoutProviders { get; init; }
}
