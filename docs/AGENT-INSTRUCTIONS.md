# Agent Instructions for RoslynMcp

Copy the section below into your project's `CLAUDE.md`, `AGENTS.md`, `.github/copilot-instructions.md`, or equivalent agent instruction file. This ensures your AI agent uses RoslynMcp tools instead of falling back to grep, file reads, and text edits.

If your agent still reaches for a built-in tool, ask it *why* it chose that tool instead of the roslyn equivalent. The answer usually reveals a gap in the instructions -- update them with stronger wording. If a tool description is unclear or missing a use case, [open an issue](https://github.com/MadQ/RoslynMcp/issues) or submit a PR.

---

## Copy-Paste Instructions

```markdown
## RoslynMcp Tool Preferences

ALWAYS prefer roslyn_* MCP tools over built-in tools when working with C# code.
These tools use the Roslyn compiler for semantic understanding -- they are more
accurate than grep, Read, or Edit for C# projects. Use them FIRST; fall back to
built-in tools only if a roslyn tool fails.

### Reading Code

- `roslyn_get_member_body` — Read a single method, property, or type body.
  Use this INSTEAD OF reading the entire file. Returns only the code you need.
- `roslyn_read_file` — Read a file from the Roslyn workspace (in-memory, always
  up-to-date for tracked text documents: `.cs` source, declared `AdditionalFiles`
  items, and `.editorconfig`/`.globalconfig`). Use INSTEAD OF Read for .cs files. Everything else
  is read from disk.
- `roslyn_get_file_outline` — Get the structure of a file (types, members,
  signatures). Use INSTEAD OF reading a file to understand its layout.
- `roslyn_get_line_count` — Get line counts for one or more files. Use INSTEAD
  OF Read + counting lines.
- `roslyn_get_trivia` (**EXPERIMENTAL**) — Inspect whitespace, blank lines,
  comment placement, and indentation trivia in a C# file. Use when you need to
  understand the formatting context at a specific location before inserting code.

### Discovering Code

- `roslyn_search_files` — Regex search over the project's C# source; a
  `filePattern` such as `*.csproj`, `*.md` or `*` also searches the other text
  files under the root. Each hit comes under the declaration it is in, with the
  `lines` to read it and the `at` to edit it. Use INSTEAD OF Grep for code
  search within a .NET project.
- `roslyn_semantic_search` — Search filtered by semantic context: comments,
  strings, identifiers, XML docs, or code-only. Use when you need to find
  matches in a specific context (e.g., "TODO" in comments only).
- `roslyn_search_metadata` — Search the names of the types and members of
  referenced packages and assemblies by pattern: what a library offers, with
  signatures, package and version, and doc summaries.
- `roslyn_find_string_literal` — Search C# string literals by pattern, returning
  each literal's source line and its decoded value (quotes stripped, escape
  sequences resolved), under the declaration it is in. Supports glob matching (`mode: "glob"`) and decoded
  value matching (e.g., search for a tab character, not `\\t`). Use INSTEAD OF
  `roslyn_semantic_search` `context:"strings"` when you need glob patterns,
  decoded-value matching, or the decoded `value` of each literal.
- `roslyn_list_files` — List files in the project with glob filtering. Use
  INSTEAD OF Glob for .NET project files.
- `roslyn_list_types` — List all types in the project, optionally filtered by
  namespace. Use to discover available types.

### Navigating Symbols

- `roslyn_find_references` — Find all references to a symbol across the entire
  solution. Use INSTEAD OF Grep for symbol usage search -- it understands
  overloads, namespaces, and cross-project references.
- `roslyn_find_callers` — Find all methods that call a named symbol. The inverse
  of `roslyn_find_references`. Semantically impossible with text search alone.
  Each calling line comes under the declaration that calls, with the `lines`
  to read that caller and the `at` to edit it. Filter by `isDirect` to exclude
  interface dispatch or delegate calls.
- `roslyn_find_unused` — Find private/internal source symbols with zero direct
  static references. Use before dead-code cleanup; attributed symbols and
  inheritance/interface-dispatched members are conservatively excluded.
- `roslyn_get_call_graph` — Find all methods invoked within a named method body.
  Answers "what does this method depend on?" by walking the Roslyn IOperation
  tree — finds actual invocations, not text patterns. Pair with
  `roslyn_find_callers` to trace the full call chain in both directions.
- `roslyn_analyze_region` — Compiler data-flow and control-flow facts for a line
  range: what an extracted method would take and return, what a lambda captures,
  whether every path returns. Covers locals, parameters and `this` only; fields
  and properties never appear.
- `roslyn_annotate_source` — A member's source (or a line range's) followed by
  what the compiler knows that the text does not say: the type behind each `var`,
  each dereferenced value that may be null, and the overload a call to the
  solution's own method resolved to (calls into the framework are not annotated).
  One call in place of a `roslyn_get_symbol_info` per position. The annotations
  come after the source as `line: fact`; quote only the source in an edit.
- `roslyn_find_implementations` — Find implementations of an interface or
  overrides of a virtual/abstract method. Grep cannot do this.
- `roslyn_get_symbol_definition` — Jump to a symbol's declaration. Returns file,
  line, signature and doc summary, with the `lines` the declaration takes and
  the `at` its node starts on.
- `roslyn_get_symbol_info` — Resolve the symbol at a specific file/line/column,
  on a reference or a declaration. Returns kind, containing type and type, plus
  what text cannot show: nullable flow state at that point, implicit conversions,
  constant values, and the candidates of a failed overload resolution.
- `roslyn_get_symbol_documentation` — Get XML documentation for a symbol.
- `roslyn_get_symbols_in_scope` — List all symbols visible at a specific
  location. Useful for understanding what's available in a method body.

### Understanding Types

- `roslyn_get_type_members` — List all members of a type with full signatures.
  Use INSTEAD OF reading the file and scanning for members.
- `roslyn_find_overloads` — List all overloads for a method on a containing
  type. Use before editing, calling, renaming, or changing a method that may
  have overloads.
- `roslyn_get_type_dependencies` — List direct type dependencies from a type
  declaration and member signatures. Use before extracting, moving, or
  refactoring a type.
- `roslyn_get_type_hierarchy` — Show base types, interfaces, and derived types.
  Grep cannot reliably determine inheritance chains.
- `roslyn_get_usings` — Extract using directives from a file.
- `roslyn_get_project_info` — Get project metadata: target framework, packages,
  project references.

### Editing Code

- `roslyn_check_syntax` — Validate a C# snippet for syntax (and optionally
  semantic) errors without writing to disk. Use as a pre-flight check BEFORE
  calling `roslyn_replace_in_code` or `roslyn_write_file` to catch mistakes
  early without a write round-trip. Set `includeSemantics: true` to validate
  against project-defined types and all referenced assemblies.
- `roslyn_replace_in_code` — Syntax-aware find-and-replace. Targets specific
  node kinds (MethodDeclaration, IdentifierName, etc.) so replacements are
  precise. Use INSTEAD OF Edit for C# files when replacing a whole member or
  statement.
- `roslyn_replace_in_file` — Text-level find-and-replace with regex support.
  Use INSTEAD OF Edit, for any file type. A literal snippet must match once
  (`replaceAll: true` replaces every match). On a C# file it refuses an edit
  that adds a syntax error, and `inMember: "Type.Member"` limits the matches
  to one declaration.
- `roslyn_insert_lines` — Insert lines at a specific location (by line number
  or anchor pattern). Use when ADDING new lines rather than replacing existing
  content -- no need to construct surrounding-context patterns.
- `roslyn_multi_edit` — Several edits of the three tools above in one call, in
  one file or several. Positions refer to the files as last read, and all edits
  are written or none. Use whenever a change is more than one edit. With
  `checkCompiles: true` the batch is compiled first, in a copy of the solution,
  and refused when it adds compile errors, also in files it does not touch. For a
  type that lacks only its `using` directive, the refusal's `hint` names the line.
  The check runs no analyzers, and says so where their findings fail the build.
- `roslyn_write_file` — Write or create files atomically with automatic
  crash-safe backup snapshots. Use for wholesale file rewrites or creating new files.
  Returns a backup token usable with `roslyn_local_history` to undo.
- `roslyn_local_history` — List, preview, and apply crash-safe file backup
  snapshots created automatically before destructive writes. Use to undo destructive writes.

### Refactoring

Before retyping code by hand, ask whether Roslyn has a refactoring for it. It
usually does, and the refactoring keeps trivia, updates every reference and
cannot mistype a line.

- `roslyn_list_refactorings` — What Roslyn can refactor at a caret or selection:
  Move type to file, Extract method, Introduce local, Inline temporary, Invert
  if, Convert to interpolated string, Use expression body, and the rest of
  Visual Studio's Ctrl+. menu. Use INSTEAD OF planning a hand edit for a
  structural change. An empty list means nothing applies there.
- `roslyn_preview_refactoring` — Turn one listed action into a unified diff and
  an approval token; names the files it will create or delete. Always preview.
- `roslyn_apply_refactoring` — Apply a previewed refactoring with crash-safe
  writes. Use INSTEAD OF `roslyn_write_file` for moving a type to its own file,
  extracting a method, or any other change the list offered.
- `roslyn_preview_code_fix` — Roslyn's own fixers, the project's analyzer
  packages and the server's for a diagnostic at a location (CS or IDE id): add
  a missing using, remove an unnecessary one, generate a missing member, make a
  method async, and many more. Use INSTEAD OF editing by hand to clear a
  diagnostic. Returns the choices or a diff plus token.
- `roslyn_apply_code_fix` — Apply a previewed code fix.
- `roslyn_preview_rename` — Generate a diff showing what a semantic rename would
  change across the entire solution. Always preview before applying.
- `roslyn_apply_rename` — Apply a previously previewed rename. Writes changes to
  disk across all affected files.
- `roslyn_change_signature` — Add parameters to a method with automatic
  forwarding overload generation. Preview before applying.
- `roslyn_apply_signature_change` — Apply a previously previewed signature
  change.

### Building and Diagnostics

- `roslyn_build_project` — Smart build: checks Roslyn diagnostics first, only
  invokes MSBuild if clean. Use INSTEAD OF running `dotnet build` in a terminal.
  NEVER run `dotnet build` directly.
- `roslyn_get_diagnostics` — Get compiler errors and warnings without building.
  `changedOnly: true` (here and on `roslyn_build_project`) lists warnings only for
  the files the git working tree changes and counts the rest.
  Use `severity: "errors"` for fast error-only checks during editing. With
  `includeAnalyzers: true` it also runs the project's analyzers and Roslyn's IDE
  analyzers (IDE0xxx: unnecessary usings, unused values, code style); their
  findings are mostly info or hidden, so pass `severity: "all"` to see them,
  then clear one with `roslyn_preview_code_fix` by its id.
- `roslyn_restore_packages` — Run `dotnet restore`. Use when NuGet packages need
  updating.
- `roslyn_pack_project` — Run `dotnet pack` and get each package's path, id and
  version, also of one that was up to date, and the projects that make none.
- `roslyn_clean_solution` — Run `dotnet clean`. Use when build artifacts need
  clearing.

### Diagnostics & Info

- `roslyn_info` — Server version, PID, uptime, MSBuild discovery method, and
  log markers. Use to verify the server is running and check its configuration.
- `roslyn_check_drift` — Workspace health: files changed on disk that the
  workspace missed, projects that loaded badly or were never restored, and a
  reload still pending. Use when results look stale or diagnostics report
  errors you do not believe.
- `roslyn_reload` — Unload every workspace, so the next call loads it from disk
  as a fresh server would. Use when a workspace loaded badly and did not
  recover by itself.
```

---

## Compact Version

If the full instructions are too long for your agent's context, use this shorter version:

```markdown
## RoslynMcp

ALWAYS use roslyn_* tools FIRST for C# code. They use the Roslyn compiler and
are more accurate than grep/Read/Edit.

- Reading: `roslyn_get_member_body` (single method) > `roslyn_read_file` > Read
- Structure: `roslyn_get_file_outline` > reading the whole file
- Search: `roslyn_search_files` / `roslyn_semantic_search` / `roslyn_find_string_literal` (string literals) > Grep
- References: `roslyn_find_references` > Grep (semantic, cross-project)
- Callers: `roslyn_find_callers` (who calls X?) + `roslyn_get_call_graph` (what does X call?)
- Types: `roslyn_get_type_members` / `roslyn_get_type_hierarchy` > reading files
- Syntax check: `roslyn_check_syntax` (pre-flight before writes, optional semantic validation)
- Editing: `roslyn_replace_in_code` (C#) / `roslyn_replace_in_file` (any) > Edit
- Insert: `roslyn_insert_lines` (by line or anchor) > Edit with context patterns
- Several edits: `roslyn_multi_edit` (one call, all written or none) > a run of single edits
- Write/Undo: `roslyn_write_file` (create/rewrite) + `roslyn_local_history` (undo)
- Rename: `roslyn_preview_rename` + `roslyn_apply_rename` > find-and-replace
- Refactor: `roslyn_preview_refactoring` with `action` (the refactoring's name: move type to file, extract method, introduce local, …) → `roslyn_apply_refactoring` > retyping code; `roslyn_list_refactorings` when the name is not known
- Fix a diagnostic: `roslyn_preview_code_fix` + `roslyn_apply_code_fix` (Roslyn's own fixers) > hand edits; the same diagnostic many times: add `fixAll: "document"` or `"project"`, one preview for all
- Analyzers: `roslyn_get_diagnostics` with `includeAnalyzers: true` and `severity: "all"` for IDE0xxx findings
- Build: `roslyn_build_project` > NEVER `dotnet build` in terminal
- Diagnostics: `roslyn_get_diagnostics` for fast error checks
- Info: `roslyn_info` for server version, PID, uptime, MSBuild discovery
```

---

## Subagents and Delegated Tasks

If your AI tool supports spawning subagents (e.g., Claude Code's Agent tool, background workers, or task delegation), those subagents **do not inherit your agent instructions**. They will default to Bash `find`/`grep`/`sed` chains that trigger permission prompts and waste resources.

When delegating C# work to a subagent, include this block **verbatim** in the prompt:

```
MANDATORY TOOL CONSTRAINTS — do NOT violate these:
- You MUST use roslyn_* MCP tools for ALL C# file operations.
- Do NOT use Bash find, grep, cat, sed, awk, xargs, or wc on .cs files.
- Do NOT use cd — the CWD is already correct.
- Do NOT use the Read tool for .cs files — use roslyn_read_file instead.
- Do NOT use the Grep tool for .cs files — use roslyn_search_files instead.
- Do NOT use the Glob tool — use roslyn_list_files instead.

Specific alternatives for common tasks:
- Count tools:    roslyn_search_files with pattern 'Name = "roslyn_'
- Read .cs file:  roslyn_read_file (not Read, not cat)
- Search code:    roslyn_search_files or roslyn_semantic_search (not Grep, not grep)
- File structure: roslyn_get_file_outline (not Read on the whole file)
- List files:     roslyn_list_files (not Glob, not find)
- Read method:    roslyn_get_member_body (not Read on the whole file)
- Find usages:    roslyn_find_references (not Grep)
- Edit C#:        roslyn_replace_in_code or roslyn_replace_in_file (not Edit)
- Several edits:  roslyn_multi_edit (one call, positions from the files as last read)
- Insert lines:   roslyn_insert_lines (not Edit)
- Refactor:       roslyn_preview_refactoring with action: 'Extract method' (or 'Move type to file', …) → roslyn_apply_refactoring; roslyn_list_refactorings when the name is not known (not retyping code)
- Fix diagnostic: roslyn_preview_code_fix → roslyn_apply_code_fix (not hand edits)
- Build:          roslyn_build_project (NEVER dotnet build in terminal)
- Diagnostics:    roslyn_get_diagnostics
- Server info:    roslyn_info (version, PID, uptime, MSBuild discovery)

Violation triggers permission prompts that block the user.
```

This is easy to forget — the main agent follows the instructions perfectly, then delegates to a subagent that reverts to grep and file reads. If you notice a subagent using built-in tools on C# files, that's the cause.

**Resource note:** Each subagent spawns its own MCP server process with its own Roslyn workspace (~100MB+ RAM, ~10s load time). Limit parallel subagents on large solutions to avoid resource exhaustion. See [#85](https://github.com/MadQ/RoslynMcp/issues/85) for ongoing work on shared workspaces and subagent specialization.
