using System.Collections.Frozen;

namespace RoslynMcp;

/// <summary>
///     The tools a client loads from the start instead of deferring them (#631). Claude Code lists
///     a deferred MCP tool by name only, and an agent has to load it with ToolSearch before it can
///     call it; the built-in Read, Grep and Edit are there already, and won. A tool whose
///     <c>tools/list</c> entry carries <c>"_meta": { "anthropic/alwaysLoad": true }</c> is loaded
///     upfront. Every such tool's schema sits in every session from the first turn, so the set is
///     the first read, search and edit and nothing more: about 9,000 tokens, as Claude Code's <c>/context</c> counts them. The batch is in it
///     because nine of ten edits in the logs were part of a run of edits (#475). Claude Code keeps
///     4,096 characters of the description of a tool that loads upfront, and harness group
///     <i>Discovery Tools</i> holds each of these to it. Other clients ignore the key.
/// </summary>
internal static class UpfrontTools
{
	/// <summary>The <c>_meta</c> key Claude Code reads, for <c>[McpMeta(MetaKey, true)]</c>.</summary>
	internal const string MetaKey = "anthropic/alwaysLoad";
	
	/// <summary>
	///     The tools marked with <see cref="MetaKey"/>. The attribute is on each tool's method; this
	///     list is what the hook reads, and the harness fails when the two disagree.
	/// </summary>
	internal static readonly FrozenSet<string> Names = FrozenSet.Create(StringComparer.Ordinal,
		"roslyn_read_file",
		"roslyn_get_member_body",
		"roslyn_get_file_outline",
		"roslyn_search_files",
		"roslyn_replace_in_file",
		"roslyn_multi_edit"
	);
}
