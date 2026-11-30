# RoslynMcp Roadmap

## Vision

Make RoslynMcp the tool that serious C# developers actually want their AI agents to use — precise, fast, style-aware, and trustworthy enough that you don't second-guess its output.

---

## Shipped Releases

Highlights per shipped release. The latest tagged version is v0.8.1-beta; the current source also contains part of the planned v0.9.0 semantic-analysis work:

| Release | Key additions |
|---------|---------------|
| v0.4.0 | Fixed 5 unregistered tools, pagination crash, GetRootPath, SolutionDiff `\r\n`, SemanticSearch duplicates |
| v0.5.0 | Fixed wrong answers across analysis tools, TypeHierarchy for interfaces, rename workflow consistency, ReplaceInCode fallback, SemanticSearch correctness |
| v0.6.0 | Fixed workspace infrastructure (LRU, lock, FSW loop), SolutionDiff O(n²) memory, GetTrivia bounds, DiagnosticsTool single-file scoping |
| v0.7.0 | `roslyn_get_member_body`, hardened defaults for list_types and find_references, filtering parameters across tools, AGENTS.md update |
| v0.7.1 | `roslyn_info`, `roslyn_insert_lines`, workspace mode CLI arg (`--workspace sdk\|vs\|adhoc\|auto`) |
| v0.7.2 | `roslyn_write_file`, `roslyn_local_history`, `BackupStore` (crash-safe backup infrastructure), NDJSON log format with `response_peek` pipeline, structured `roslyn_get_diagnostics` response (#111), tool metadata improvements (#112) |
| v0.7.3 | `BackupStore` gains git branch/commit metadata in snapshots (#122), `RoslynMcpJson` shared serializer options — no `\uXXXX` spam (#123), `ToolResults.cs` normalized to PascalCase C# + snake_case JSON (#124), `ToolErrorResult` abstract base record — replaces `ExtractDetail` switch; `PathErrorResult`/`UnexpectedErrorResult` inherit it (#125), `BuildLiteralRegex` CRLF fix (#126), `ToolScopeAnalyzer` RMCP003/004/005 + code fix provider (#127, #128), `roslyn_get_project_info` MSBuild-derived fields (#117), `roslyn_build_project` MSBuild tail on exit-code failures (#131), retry with exponential backoff on file write contention (#129), `TryServeCachedPage` moved to `ToolScope` (#130), `roslyn_get_diagnostics` success/locked-file fix (#114) |
| v0.7.4 | `FileEncoding` shared BOM-detection helper; BOM fixes in `roslyn_write_file` and `roslyn_replace_in_code`; `ToolScopeAnalyzer` RMCP003 now fires on expression-bodied tool methods; `TryServeCachedPage` gains `[NotNullWhen(true)]`, eliminating 10× CS8603 warnings |
| v0.7.6 | `roslyn_find_callers`, `roslyn_get_call_graph`; write-retry telemetry (#136); FSW reload suppression + let Roslyn save (#140); `roslyn_local_history` double-write fix (#141); `roslyn_find_callers` dedup fix (#143); `roslyn_build_project` false-failure fix; `FileWriter` centralised write entry point (#139); RMCP007/008/009 diagnostics; BOM fixes; tool description improvements (#99) |
| v0.7.8 | Thread-safety hardening, DotnetRunner deadlock fix, BackupStore async, SemanticSearch correctness, self-healing truncation, pre/post backups, TFM context in build diagnostics, rename stale-file fix, MSBuildBootstrap hardening (#145, #151, #153–#159, #161–#163, #165–#166) |
| v0.7.9 | TestHarness split (#167), shutdown fix (#170), TFM context fix in project-level diagnostics (#169); folded into v0.8.0-beta — no separate tag |
| v0.8.0-beta | `roslyn_find_string_literal`, `roslyn_check_syntax`, `roslyn_find_unused`, `roslyn_get_type_dependencies`, `roslyn_find_overloads`; `--help`/`-h` flag + TTY auto-help (#181); LogViewer port auto-increment + multi-file watch (#180); BackupStore pruning + per-PID logs (#172); `setup-hooks` → `setup-project` command rename; BOM fixes |
| v0.8.1-beta | Breaking (pre-1.0): tool identity namespaced under `MadQ` — NuGet package id `MadQ.RoslynMcp`, command `madq-roslynmcp`, MCP server key `MadQ.RoslynMcp` (#215); now published on NuGet via Trusted Publishing (OIDC); duplicate hook-entry fix and third-party MCP entry collision guard (#215, #216) |

---

## Milestones

### v0.4.0-alpha — Fix Crashes and Invisible Tools

The tools that exist must be visible and not crash on valid input. This is the minimum bar.

| # | Type | Title | Scope | Audit refs |
|---|------|-------|-------|------------|
| 1 | bug | Fix 5 unregistered tools | FileOutlineTool, GetSymbolsInScopeTool, GetUsingsTool, GetLineCountTool, SearchFilesTool all missing `[McpServerTool]` attribute — 20% of tools are invisible | #3 |
| 2 | bug | Fix pagination crash when skip >= results | `AsSpan(skip, ...)` throws `ArgumentOutOfRangeException` in FindImplementationsTool, FindReferencesTool, TypeHierarchyTool, TypeMembersTool, FileOutlineTool | #4 |
| 3 | bug | Fix GetRootPath for AdhocWorkspaces | `Path.GetDirectoryName` on a directory returns the parent — all relative paths wrong for adhoc workspaces | #1 |
| 4 | bug | Fix semantic_search duplicate results | Multi-TFM projects produce one `Project` per target framework with identical source files; documents processed twice | — |
| 5 | bug | Fix SolutionDiff \r\n + MSBuildWorkspace comment | Diff output has spurious `\r` on Windows; comment incorrectly claims MSBuildWorkspace auto-watches files | #20, #2 |

**Theme:** Trust. A project where 20% of tools are invisible and pagination crashes on valid input doesn't attract contributors.

---

### v0.5.0-alpha — Fix Wrong Answers

Tools that run without crashing but return incorrect results. Each of these silently misleads agents.

| # | Type | Title | Scope | Audit refs |
|---|------|-------|-------|------------|
| 6 | bug | Fix analysis tool output correctness | FormatModifiers drops `protected internal` / `private protected` (3 tools); DiagnosticsTool sorts warnings before errors; DiagnosticsTool error.ToString() on anonymous object | #5, #21 |
| 7 | bug | Fix TypeHierarchyTool for interfaces | `FindDerivedClassesAsync` returns nothing for interfaces; should use `FindImplementationsAsync` | #9 |
| 8 | bug | Fix Rename workflow solution consistency | Symbol from compilation may not exist in separately-fetched solution; stale solution overwrites post-preview edits; SymbolKey doesn't distinguish overloads | #10, #11, #13 |
| 9 | bug | Fix ReplaceInCodeTool + SimpleNameFinder | `ParseExpression` fallback wrong for statements/directives/using; SimpleNameFinder discards namespace from dotted names | #7, #8 |
| 10 | bug | Fix SemanticSearchTool correctness | Dead comment-skip code (trivia kinds on tokens never match); `SearchInCode` can't match multi-token patterns | #6, #22 |

**Theme:** Correctness. Every tool that claims to return results must return the *right* results.

---

### v0.6.0-alpha — Robustness and Performance

Tools work correctly but have performance pitfalls, missing validation, or resource leaks.

| # | Type | Title | Scope | Audit refs |
|---|------|-------|-------|------------|
| 11 | bug | Fix workspace infrastructure | LRU eviction gap in GetSolution/GetProject/GetWorkspaceInfo; cacheLock held during multi-second workspace loading blocks all tools; `TryApplyChanges` return value ignored; `msbuildRegistered` lacks `volatile` | #14, #17, #19 |
| 12 | bug | Fix SolutionDiff O(n*m) LCS memory | 400 MB allocation for two 10K-line files; consider Myers diff or line-hashing | #15 |
| 13 | bug | Fix tool robustness | GetTriviaTool no bounds checking on startLine/endLine; DiagnosticsTool uses full-project diagnostics for single-file queries; ApprovalStore has no eviction for unconsumed pending operations | #18, #16, #23 |

**Theme:** Production-readiness. No tool should OOM, deadlock, or leak memory under normal use.

---

### v0.7.0-alpha — Make It Genuinely Useful

The highest-value new tool, hardened defaults for existing tools, and updated contributor docs.

| # | Type | Title | Scope | Audit refs |
|---|------|-------|-------|------------|
| 14 | feature | Implement `roslyn_get_member_body` | Returns source of a single method/property/field — the biggest token reduction win | — |
| 15 | enhancement | Harden `roslyn_list_types` and `roslyn_find_references` defaults | list_types: default namespace filter to project types (audit #12); find_references: search all matching symbols when no containingType given | #12 |
| 16 | enhancement | Add filtering/output parameters to existing tools | get_type_members: includeInherited; get_project_info: directOnly; get_diagnostics: severity filter; semantic_search: containingKind; get_symbol_info: structured JSON output | — |
| 17 | docs | Update AGENTS.md | Fix constructor pattern (missing FileLogger); fix Rename pattern (SymbolRenameOptions); incorporate tool gotchas from assessment. Version tracked via `Directory.build.props`. | — |

**Theme:** Quality of life. This is where someone trying RoslynMcp says "oh, this is actually good."

---

### v0.8.0-beta — Public Launch

Distribution infrastructure and pre-launch hardening. First beta release — the "IPO".

| # | Type | Title | Scope | Refs |
|---|------|-------|-------|------|
| ✅ | feature | Global BackupStore pruning + per-PID logs | Max-age eviction with run-count guard; PID-suffixed log files for multi-process safety | #172 |
| ✅ | feature | dotnet tool packaging | `<PackAsTool>true</PackAsTool>`, `ToolCommandName`, `PackageId`, NuGet packaging support | #173 |
| — | feature | MCP marketplace listings | smithery.yaml, listings on Smithery / mcp.so / glama.ai, README badges — not done; deferred past v0.9.0 | #174 |

**Theme:** Ship it. Anyone can install in 30 seconds; AI tool directories surface RoslynMcp to new users.

---

### v0.9.0 — Semantic Analysis

Capabilities that text search fundamentally cannot provide — the tools that justify RoslynMcp's existence.

| # | Type | Title | Scope | Refs |
|---|------|-------|-------|------|
| ✅ | feature | `roslyn_find_unused` | Find unused private/internal/effectively-internal source symbols with conservative semantic filtering — shipped in v0.8.0-beta | #33 |
| ✅ | feature | `roslyn_get_type_dependencies` | Return direct type dependencies from a type declaration and member signatures — shipped in v0.8.0-beta | #33 |
| ✅ | feature | `roslyn_find_overloads` | List all ordinary overloads declared on a containing type — shipped in v0.8.0-beta | #33 |
| ✅ | feature | `roslyn_check_syntax` | Validate arbitrary C# snippet syntax without a full compilation — shipped in v0.8.0-beta | — |
| ✅ | feature | `roslyn_apply_code_fix` | Apply a Roslyn code fix by diagnostic ID (Phase 1) — shipped in Unreleased | #86, #110, #242 |
| ✅ | investigation | LogViewer rework | `RoslynMcp.LogViewer` reworked (closed before v0.8.0-beta) and kept a dev-only tool, not part of the MCP server or the tool package | #118 |
| — | bug | LogViewer: a tailer stays stale after a lost file-watcher event | Open | #410 |
| — | investigation | Audit Roslyn workspace events | Evaluate `DocumentChanged` / `WorkspaceChanged` events for simplification opportunities — deferred past v0.9.0 | #142 |
| ✅ | enhancement | Surface persistent prune/log failures | `roslyn_info` now exposes `prune_errors` for persistent backup/log pruning failures — shipped in v0.8.0-beta | #176 |
| ✅ | enhancement | Per-project server args in `setup-project` | `setup-project` writes a committable `.madq_roslynmcp.json` at the repo root, read by the server itself (works with every MCP client, unlike per-agent project configs) and carrying `elicit` / `workspace`; follow-up to the #219 `setup` opt-in — shipped (Unreleased) | #220 |
| ✅ | feature | Roslyn's semantic analyses for agents | `roslyn_analyze_region`, expression facts in `roslyn_get_symbol_info`, `roslyn_annotate_source` — shipped (Unreleased) | #351, #355, #502 |
| ✅ | feature | Code refactorings and Roslyn's own fixers | `roslyn_list_refactorings` → `roslyn_preview_refactoring` → `roslyn_apply_refactoring`; `roslyn_preview_code_fix` offers Roslyn's and the project's fixers — shipped (Unreleased) | #389 |
| ✅ | enhancement | Places under their declarations | References, callers, diagnostics, search hits and literals are grouped under the declaration they are in, with the line's text; leaner answers; previews send their diff as raw text — shipped (Unreleased) | #460, #487, #490, #491 |
| ✅ | feature | Editing | `roslyn_multi_edit`; syntax and project-file XML checks on `roslyn_replace_in_file` — shipped (Unreleased) | #475, #476, #245 |
| ✅ | feature | `roslyn_get_project_info` evaluates | The value of any MSBuild property, and the elements that set it — shipped (Unreleased) | #244 |
| ✅ | feature | A root of several solutions | Each call lands in the solution above what it names; `allSolutions` searches across them — shipped (Unreleased) | #501, #551, #552, #555 |
| ✅ | feature | Ignore paths and `roslyn_ignore` | `ignore` takes paths, a one-level wildcard and exceptions; the rules can be listed, explained and changed while a session runs — shipped (Unreleased) | #543, #545 |
| ✅ | enhancement | `roslyn_reload` replaces `roslyn_respawn` | Unloads every workspace without ending the process — shipped (Unreleased) | #554 |
| ✅ | enhancement | Load health and watching | Partly loaded, unrestored and badly loaded projects are reported; a file watcher that cannot start or fails is said — shipped (Unreleased) | #456, #495, #499, #547, #549 |
| ✅ | security | Workspace boundary follow-ups | Project directories outside the root and the files a build uses are trusted; unreadable links lead out; every apply writes where the boundary resolved — shipped (Unreleased) | #335, #541, #568, #570, #583 |
| — | enhancement | Findings from the first session on a root of several solutions | Open | #546 |
| — | meta | Release plan for v0.9.0 | Open | #493 |
| — | feature | `roslyn_run_tests`, refactoring parameters for dialog actions, "eager" steering, `roslyn_find_symbols_with_attribute` | Deferred past v0.9.0 | #556, #443, #442, #263 |

**Theme:** The "wow" release. Capabilities that grep can't match and agents can't fake.

---

### Future — Style-Aware Editing

Agents that use RoslynMcp don't just understand code — they respect the author's formatting choices. Not scheduled: the v1.0.0-beta milestone was removed, and these issues are on the *Future* milestone.

| # | Type | Title | Scope | Audit refs |
|---|------|-------|-------|------------|
| — | feature | Implement `roslyn_get_style_profile` | StyleSampler helper; trivia-based style inference; returns named style properties | #34 |
| — | feature | Add `preserveStyle` flag to `replace_in_code` | StyleNormalizer helper; contextual trivia normalization during targeted edits | #35 |
| — | feature | Implement `roslyn_preview_style` / `roslyn_apply_style` | Two-phase style normalization; column alignment scoped to per-type bodies | #36 |
| — | feature | Full file-wide column alignment rebalancing | Cross-type trivia rewriting; the hardest case | #37 |

**Theme:** Respect. The author's column alignment, blank line patterns, and comment placement survive AI-assisted editing.

---

### v1.0.0 — Stable Release

Everything from alpha and beta, battle-tested.

**Entry criteria:**
- All planned v1.0.0 issues closed
- TestHarness passes on net8.0, net10.0, and net11.0
- README updated with the full tool list and accurate descriptions
- No open bugs marked as affecting correctness

---

## Dependency Graph

```
v0.4.0 (crashes + invisible tools)
  └─► v0.5.0 (wrong answers)
        └─► v0.6.0 (robustness + performance)
              └─► v0.7.0 (get_member_body + enhancements + AGENTS.md)
                    ├─► v0.8.0-beta (dotnet tool + marketplace — public launch)
                    └─► v0.9.0 (semantic analysis tools)
                          └─► v1.0.0 (stable)

Future (unscheduled): style-aware editing
```

v0.8.0-beta and v0.9.0 are independent — they can be developed in parallel once v0.7.x ships.

---

## Audit Coverage

All 23 items from `docs/plans/code-audit.md` are mapped to issues above. Cross-reference:

| Audit # | Title | Issue # | Milestone |
|---------|-------|---------|-----------|
| 1 | GetRootPath wrong for AdhocWorkspace | 3 | v0.4.0 |
| 2 | MSBuildWorkspace doesn't watch files | 5 | v0.4.0 |
| 3 | 5 unregistered tools | 1 | v0.4.0 |
| 4 | AsSpan pagination crash | 2 | v0.4.0 |
| 5 | FormatModifiers accessibility gaps | 6 | v0.5.0 |
| 6 | SemanticSearch dead comment-skip | 10 | v0.5.0 |
| 7 | ReplaceInCode ParseExpression fallback | 9 | v0.5.0 |
| 8 | SimpleNameFinder namespace qualification | 9 | v0.5.0 |
| 9 | TypeHierarchy FindDerivedClasses for interfaces | 7 | v0.5.0 |
| 10 | PreviewRename symbol/solution mismatch | 8 | v0.5.0 |
| 11 | ApplyRename stale solution overwrites | 8 | v0.5.0 |
| 12 | ListTypes walks all assemblies | 15 | v0.7.0 |
| 13 | SymbolKey doesn't distinguish overloads | 8 | v0.5.0 |
| 14 | cacheLock held during workspace loading | 11 | v0.6.0 |
| 15 | LCS O(n*m) memory | 12 | v0.6.0 |
| 16 | DiagnosticsTool full-project for single-file | 13 | v0.6.0 |
| 17 | TryApplyChanges return ignored | 11 | v0.6.0 |
| 18 | GetTriviaTool no bounds checking | 13 | v0.6.0 |
| 19 | msbuildRegistered lacks volatile | 11 | v0.6.0 |
| 20 | SolutionDiff \r\n splitting | 5 | v0.4.0 |
| 21 | DiagnosticsTool error.ToString() | 6 | v0.5.0 |
| 22 | SemanticSearch token-level matching | 10 | v0.5.0 |
| 23 | ApprovalStore no eviction | 13 | v0.6.0 |
| 24 | FSW feedback loop (TryApplyChanges writes) | 49 | v0.6.0 |

The semantic_search duplicate results (multi-TFM) was discovered during tool testing and is not in the audit — it's issue #18.
The DiagnosticsTool ordering (warnings before errors) was in the original analysis but not the audit — it's folded into issue #20.
The PreviewRenameTool error.ToString() was found during v0.5.0 work — issue #46.
The MSBuild FSW (external changes invisible) was found during v0.5.0 testing — issue #47.
The FSW feedback loop (TryApplyChanges re-triggers FSW) was found during v0.6.0 work — audit item #24, issue #49.

---

## Superseded Documents

| Document | Status |
|----------|--------|
| `roslyn-code-analysis.md` | **Deleted** — superseded by `docs/plans/code-audit.md` |
| `roslyn-mcp-v040-contributions.md` | **Deleted** — superseded by this roadmap |
| `roslyn-mcp-v040-plan.md` | **Moved** to `docs/plans/v040-implementation.md` — implementation details for early items still useful |

## Active Reference Documents

| Document | Contents |
|----------|----------|
| [docs/plans/code-audit.md](docs/plans/code-audit.md) | Source of truth: 23 confirmed bugs with file locations and descriptions |
| [docs/reference/tools-assessment.md](docs/reference/tools-assessment.md) | Honest evaluation of all existing tools — what works, what's broken, comparison to standard tools |
| [docs/plans/tool-suggestions.md](docs/plans/tool-suggestions.md) | Proposed new tools and enhancements, priority-ranked |
| [docs/plans/style-preservation.md](docs/plans/style-preservation.md) | Design discussion: how to preserve author style during edits |
| [docs/plans/style-analysis-plan.md](docs/plans/style-analysis-plan.md) | Implementation plan for style inference and preserveStyle flag |
| [docs/plans/apply-style-plan.md](docs/plans/apply-style-plan.md) | Implementation plan for preview_style / apply_style |

---

## For Contributors

RoslynMcp is designed to be straightforward to extend. Every tool follows the same pattern: inherit from `RoslynMcpTool`, call `TryGetCompilation`, use Roslyn APIs, return structured results. See `AGENTS.md` for project layout, code style, and tool-choice guidance.

**Most accessible to new contributors:**
- **Issue #263** (`roslyn_find_symbols_with_attribute`) — a new read-only tool that follows the established pattern; labelled *good first issue*
- **Issue #99** (making agents reliably choose `roslyn_*` tools) — *help wanted*; descriptions and guidance rather than Roslyn internals

**Needs deep Roslyn experience:**
- **Issues #34–35** (style inference, `preserveStyle`) — trivia manipulation at scale
- **Issues #36–37** (style application, file-wide column alignment) — the hardest correctness guarantees in the project
- **Issue #86** (shared workspace service via named pipes) — *help wanted*; a multi-instance architecture
