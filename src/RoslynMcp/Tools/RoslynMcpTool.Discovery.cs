using Microsoft.CodeAnalysis.CSharp;
using System.Diagnostics.CodeAnalysis;

namespace RoslynMcp.Tools;

/// <summary>
///     Discovery helpers for RoslynMcpTool — provides educational/enumeration capabilities
///     for tools that accept Roslyn enum values as parameters.
/// </summary>
internal abstract partial class RoslynMcpTool
{
// ── Precomputed Kind Arrays ───────────────────────────────────────────────────

// Computed once at startup to avoid repeated Enum.GetValues allocations per tool call.
private static readonly string[] AllSyntaxKinds = [..
Enum.GetValues(typeof(SyntaxKind))
.Cast<SyntaxKind>()
.Where(k => k != SyntaxKind.None && k != SyntaxKind.List)
.Select(k => k.ToString())
.OrderBy(s => s)
]
;

private static readonly string[] AllTriviaKinds = [..
Enum.GetValues(typeof(SyntaxKind))
.Cast<SyntaxKind>()
.Where(k => k.ToString().EndsWith("Trivia"))
.Select(k => k.ToString())
.OrderBy(s => s)
]
;

protected static readonly string[] CommonSyntaxKinds = [
// Control flow
"IfStatement", "ElseClause",
"ForStatement", "ForEachStatement", "WhileStatement", "DoStatement",
"SwitchStatement", "SwitchExpression",

// Error handling
"TryStatement", "CatchClause", "FinallyClause",

// Declarations
"MethodDeclaration", "PropertyDeclaration", "FieldDeclaration",
"ClassDeclaration", "InterfaceDeclaration", "StructDeclaration", "RecordDeclaration",
"NamespaceDeclaration", "FileScopedNamespaceDeclaration",

// Statements
"UsingDirective", "LocalDeclarationStatement",
"ReturnStatement", "ThrowStatement", "YieldReturnStatement"
];

protected static readonly string[] CommonTriviaKinds = [
"WhitespaceTrivia",
"EndOfLineTrivia",
"SingleLineCommentTrivia",
"MultiLineCommentTrivia",
"SingleLineDocumentationCommentTrivia",
"MultiLineDocumentationCommentTrivia",
"DisabledTextTrivia",
"PreprocessingMessageTrivia"
];

// ── Try-Pattern Discovery Handler ─────────────────────────────────────────────

/// <summary>
///     Handles discovery requests using the Try pattern. Returns true if a discovery
///     parameter was set, with the discovery result in the out parameter.
/// </summary>
protected static bool TryHandleDiscovery(
bool listSyntaxKinds,
bool listTriviaKinds,
[NotNullWhen(true)] out object? discovery)
{
discovery = null;

if(listSyntaxKinds) {

discovery = ListSyntaxKinds();
return true;
}

if(listTriviaKinds) {

discovery = ListTriviaKinds();
return true;
}

return false;
}

// ── Individual Discovery Methods ──────────────────────────────────────────────

private static object ListSyntaxKinds()
{
return new DiscoveryKindsResult(
"list_syntax_kinds",
AllSyntaxKinds.Length,
CommonSyntaxKinds,
AllSyntaxKinds
);
}

private static object ListTriviaKinds()
{
return new DiscoveryKindsResult(
"list_trivia_kinds",
AllTriviaKinds.Length,
CommonTriviaKinds,
AllTriviaKinds
);
}

/// <summary>
///     Whether a name is one of Roslyn's trivia kinds. A trivia filter is matched against each
///     trivia's kind and nothing else, so a misspelled one filtered every trivia out and answered
///     an empty list, which reads as a file without such trivia.
/// </summary>
protected static bool IsTriviaKind(string kind) => AllTriviaKinds.Contains(kind);
}
