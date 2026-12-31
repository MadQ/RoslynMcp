namespace RoslynMcp;

/// <summary>
///     The instructions the server sends a client in its answer to <c>initialize</c> (#599). A
///     client puts them in the agent's context whether or not the tools are loaded: Claude Code
///     defers most MCP tools, so an agent sees their names alone, and the built-in file tools it
///     knows best won by default. The text says when a roslyn_* tool takes the place of a built-in
///     one and why; what each tool does is its own description's job, so the tools are named, not
///     described, and the list is kept to what replaces reading, searching and editing.
/// </summary>
internal static class ServerInstructions
{
	internal const string Text =
		"C# code intelligence from the Roslyn compiler: symbols resolved as the compiler resolves them, diagnostics without a build, "
		+ "and edits whose syntax is checked before they are written. For .cs files, and for the project and props files beside them, "
		+ "prefer these tools to built-in file tools and to the shell:\n"
		+ "- Read: roslyn_get_file_outline for a file's members, roslyn_get_member_body for one member, roslyn_read_file for lines. "
		+ "Several places are one call, not one per place: ranges on roslyn_read_file, a name list ('A|B') on roslyn_get_member_body.\n"
		+ "- Search: roslyn_search_files (regex; each hit names the declaration it is in), roslyn_semantic_search (comments, strings, identifiers or code only), "
		+ "roslyn_find_references and roslyn_find_callers for a symbol's uses (a package's type or member too), roslyn_get_symbol_definition for its declaration, "
		+ "roslyn_search_metadata for what a referenced package offers (names by pattern, with signatures and doc summaries).\n"
		+ "- Edit: roslyn_replace_in_file for a few lines, roslyn_replace_in_code for a whole member, roslyn_multi_edit for several edits in one call; "
		+ "an edit that adds a syntax error is refused. Before retyping code, roslyn_preview_refactoring with the refactoring's name as action (move a type to its own file, extract a method; roslyn_list_refactorings says what applies at a place), "
		+ "and roslyn_preview_rename for a rename.\n"
		+ "- Check: roslyn_get_diagnostics says whether the code compiles; roslyn_build_project only when a real build is needed; roslyn_run_tests runs the tests and answers the failed ones with their place in source; roslyn_pack_project makes the NuGet packages and answers where they are.\n"
		+ "- Project files: roslyn_get_project_info for a property's evaluated value and where it is set, a project's evaluated items, or where an item is declared; roslyn_edit_project to set a property or an item (a package's version) by name.\n"
		+ "projectPath is optional on most tools: it defaults to the solution of the session's root.";
}
