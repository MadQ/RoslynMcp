# Documentation Review Checklist

Run this checklist before making the repository public or after significant structural changes.

---

## AI Agent: Running a Full Sweep

When a user says `/doc-sweep`, "doc sweep", or "doc↔code sync", the sweep briefing loads
in **Copilot** via the `doc-sweep` extension (`.github/extensions/doc-sweep/extension.mjs`).
The repository has no equivalent for other hosts (there is no Claude Code skill for it), so
elsewhere, follow this summary directly or paste the extension's prompt. (The issues sweep is a
separate command: `/issue-sweep`, from `.github/extensions/issue-sweep/extension.mjs`.)

**Scope:** Read EVERY `.md` and EVERY `.cs` file in the solution. Fix only `.md` files — code is truth.
- `docs/ScratchPad*.md` — gitignored; where present, read as reference context, not authoritative
- `docs/plans/` — historical; update if obviously stale, otherwise leave alone
- Skip `scratch/ScratchA.cs` and `.test_*_temp.cs` (scratch/temp files)

**Subagent grouping (launch in parallel):**
| Agent | Docs | Key .cs source |
|-------|------|----------------|
| A | README.md + INSTALLATION.md | Program.cs, all Tools/ |
| B | AGENTS.md | All Tools/, WorkspaceManager*, WorkspaceResolver |
| C | CHANGELOG.md + ROADMAP.md | git log, GitHub issues/milestones |
| D | CONTRIBUTING.md + SECURITY.md + CODE_OF_CONDUCT.md | RoslynMcp.Analyzers, Tools/RoslynMcpTool*.cs, SecurityBoundary*.cs, src/ layout |
| E | WORKSPACE_MODES.md + TROUBLESHOOTING.md + DISCOVERY_PATTERN.md + WORKSPACE_SYNC.md | WorkspaceManager*, MSBuildBootstrap |
| F | DOC_REVIEW_CHECKLIST.md + RELEASE_CHECKLIST.md + .github/extensions/doc-sweep/extension.mjs (its file lists) | AGENTS.md § Development Workflow, .github/workflows, scripts |
| G | docs/tools/*.md + docs/reference/tools-assessment.md + src/RoslynMcp/Tools/CodeFix/README.md | Relevant tool .cs files |
| H | .github/copilot-instructions.md + docs/AGENT-INSTRUCTIONS.md + .github/agents/*.agent.md + .github/skills/*/SKILL.md | Current state of everything |
| I | docs/plans/*.md + battle-test-results.md + MSBUILD_API_ANALYSIS.md | Historical; flag stale claims |
| J | .github/PULL_REQUEST_TEMPLATE.md + ISSUE_TEMPLATE/*.md | GitHub workflow accuracy |
| K | NUGET.md + benchmarks/BASELINE.md + docs/development/DEV_HOST.md + docs/development/RENAME_FILE_BEHAVIOR.md + docs/process/WORKING_TREE_ROLLBACK.md + docs/troubleshooting/*.md + src/RoslynMcp.Analyzers/AnalyzerReleases.*.md | Catch-all for docs not covered by A–J |

The grouping is a starting point: check it against `git ls-files "*.md"` before launching, and give every tracked `.md` file to one agent.

**Every subagent must include this constraint block verbatim:**
```
MANDATORY TOOL CONSTRAINTS — do NOT violate these:
- Use roslyn_* MCP tools for ALL C# file operations.
- Do NOT use cd — the CWD is already correct.
- Do NOT use roslyn_read_file on non-.cs files — use the host's plain file reader (Read/view) instead.
- Do NOT reformat, reorder, or restyle any code while fixing docs — you are a doc editor, not a formatter.
- Do NOT commit without being explicitly asked.
- Build check: roslyn_get_diagnostics (severity: errors) only — never dotnet build.
```

**Commit when done:** `docs: audit and fix documentation drift`

---

## Code Sweep

The counterpart of the doc-sweep for the code, run before a release after the doc-sweep (first run for `0.9.0`, #493). It looks for what is **wrong or dead, never style**: no formatting, naming taste, refactorings for their own sake, performance ideas or new features.

**What it checks:**

1. **The texts agents read**: every tool's and parameter's `[Description]`, and every error, `hint`, `_caution` and note a tool answers, against what the code does. A description that promises an error the code never gives, a remedy that names a tool or parameter that does not exist, a field the answer does not have.
2. **Comments and doc comments** that name a type, member, tool, file or setting that no longer exists, or describe behaviour the code no longer has.
3. **Dead code**: every symbol `roslyn_find_unused` reports, read one by one (entry points, DI constructors, serialized record properties, analyzer exports and members used under `#if DEBUG` are false positives), and the findings of `roslyn_get_diagnostics` with `includeAnalyzers: true` and `severity: "info"` that mean dead or wrong code (unused private members and parameters, unread assignments). The style ids are left alone.
4. **Suppressions and markers**: each `#pragma warning disable`, `[SuppressMessage]` and `NoWarn` still needed and saying why; each `TODO`, `FIXME` and `HACK` still relevant and naming its question.

**How:**

- **Phase 1, read-only.** Agents split by area (the tools in two or three groups by folder, the comments of the rest of the server in two, dead code and suppressions in one) report each finding with `file:line`, what the text or code says against what the code does, the evidence, a proposed fix, and whether the fix changes behaviour. Nothing is edited.
- **The gate.** The findings are merged and de-duplicated; the maintainer chooses what is fixed. A behaviour change gets a test that fails without it.
- **Phase 2.** Agents on disjoint sets of files make the fixes without running the harness (concurrent builds collide); the affected harness groups run afterwards, then the review loop.

For `0.9.0` the dev-only `src/RoslynMcp.LogViewer` was left out, since it was being worked on separately (#410).

---

## Documentation Structure (current)

### Primary User-Facing Docs
- **README.md** — Quick overview, selling points, tool list (keep concise, link to details)
- **INSTALLATION.md** — Client-specific setup (self-contained for UX)
- **CONTRIBUTING.md** — Contributor workflow, testing, PR guidelines

### Technical Reference
- **AGENTS.md** — AI agent working rules, architecture, code patterns
- **docs/reference/WORKSPACE_MODES.md** — MSBuildWorkspace vs AdhocWorkspace deep-dive
- **docs/guides/TROUBLESHOOTING.md** — Comprehensive issue resolution guide

### Process Docs
- **docs/process/DOC_REVIEW_CHECKLIST.md** — This file
- **docs/process/RELEASE_CHECKLIST.md** — Pre-release verification
- **docs/process/WORKING_TREE_ROLLBACK.md** — Recovering `.cs` files emptied on disk

---

## Quick Validation Commands

These `rg` (ripgrep) commands catch common documentation drift issues:

```powershell
# 1. Check for old-style project paths (should be src/RoslynMcp/, not RoslynMcp/)
rg "RoslynMcp/RoslynMcp\.csproj" --type md --glob "!HANDOFF*.md"

# 2. Check for dotnet run in MCP configs (should use published executable)
rg "dotnet.*run.*--project.*\.mcp\.json" --type md -A 3 -B 3

# 3. Verify the tool count is consistent. Compute it first; never trust a number in a doc, this one included:
#    roslyn_search_files(pattern: 'McpServerTool\(Name = "roslyn_\w+"') → total_matches is the tool count
#    (roslyn_debug_attach is the one debug-only tool; every other tool is public). Then look for stale counts:
rg "\b\d\d (MCP )?tools\b|\b\d\d public\b" --type md

# 4. Check for stale "deferred" or "planned" features that shipped
rg -i "deferred|planned feature|TODO:" --type md --glob "README.md" --glob "AGENTS.md" --glob "INSTALLATION.md"

# 5. Check for placeholder URLs or usernames
rg "YOUR_USERNAME|example\.com|PLACEHOLDER" --type md

# 6. Check for TestHarness paths (should be src/TestHarness/)
rg "TestHarness/TestHarness\.csproj" --type md | rg -v "src/TestHarness"
```

---

## Manual Review Sections

### File/Directory Structure
- [ ] All code examples use `src/RoslynMcp/` not `RoslynMcp/`
- [ ] All code examples use `src/TestHarness/` not `TestHarness/`
- [ ] `.mcp.json` examples use published executable, not `dotnet run`
- [ ] Build commands reference correct paths
- [ ] No broken relative links between docs

### Tool Count & Architecture
- [ ] Tool count is accurate in:
  - [ ] README.md
  - [ ] AGENTS.md
- [ ] Architecture tables list every tool consistently (count from the source, see Quick Validation #3)
- [ ] New tools added to all relevant docs

### Code Examples
- [ ] C# code examples compile against current API
- [ ] MCP protocol examples match current implementation
- [ ] Roslyn pattern examples are idiomatic
- [ ] JSON examples are valid and complete

### Installation & Setup
- [ ] README.md installation steps are current
- [ ] INSTALLATION.md matches README.md intent (some duplication acceptable for UX)
- [ ] Prerequisites are accurate (.NET versions, etc.)
- [ ] Published executable approach is documented
- [ ] No references to abandoned approaches

### Reference Documentation
- [ ] docs/reference/WORKSPACE_MODES.md is accurate and complete
- [ ] docs/guides/TROUBLESHOOTING.md covers common issues
- [ ] All links to reference docs from main docs work

### Feature Completeness
- [ ] Remove "planned feature" notes for shipped features
- [ ] Remove "deferred enhancements" for completed work
- [ ] Update status badges if applicable
- [ ] Verify CHANGELOG.md is up to date

### Public Repo Readiness
- [ ] No internal/private references
- [ ] No placeholder text (YOUR_USERNAME, etc.)
- [ ] LICENSE file exists and is correct
- [ ] CONTRIBUTING.md is welcoming and accurate
- [ ] Issue templates exist and are relevant
- [ ] No sensitive information in examples

---

## File-Specific Review

### README.md
- [ ] Project description is accurate
- [ ] Installation instructions work
- [ ] Tool count matches reality
- [ ] Tool selection guidance is clear
- [ ] Links to other docs work
- [ ] Examples are copy-paste ready

### AGENTS.md
- [ ] Architecture table has every tool (count from the source, see Quick Validation #3)
- [ ] Code style rules are current
- [ ] MCP/Roslyn patterns are accurate
- [ ] Testing section references correct paths
- [ ] `.mcp.json` example uses executable approach

### INSTALLATION.md
- [ ] Matches README.md installation steps (some duplication OK)
- [ ] Paths are correct (src/ structure)
- [ ] Published executable approach documented
- [ ] Links to reference docs work

### AGENTS.md
- [ ] Tool count in the Project table matches the computed count
- [ ] Links to docs/reference/ work
- [ ] Workspace modes summary is current

### docs/reference/WORKSPACE_MODES.md
- [ ] MSBuildWorkspace section complete and accurate
- [ ] AdhocWorkspace section complete and accurate
- [ ] FAQ addresses common questions
- [ ] Performance comparison up to date

### docs/guides/TROUBLESHOOTING.md
- [ ] Covers common installation issues
- [ ] Workspace/type resolution issues documented
- [ ] Platform-specific solutions included
- [ ] Links to other docs work
- [ ] Platform-specific notes are accurate

### CONTRIBUTING.md
- [ ] References to AGENTS.md are correct
- [ ] Code style section is in sync with AGENTS.md
- [ ] Exception handling guidelines are current
- [ ] Adding a new tool instructions work

### `docs/sessions/HANDOFF.md` (gitignored, local to a checkout; only where one is kept)
- [ ] Tool count in header is current (computed, see Quick Validation #3)
- [ ] Test status is current
- [ ] Last commit message matches reality
- [ ] Commands Reference paths include src/

### CHANGELOG.md
- [ ] Latest release notes are accurate
- [ ] Version numbers match tags
- [ ] Breaking changes are documented
- [ ] Links to issues/PRs work

---

## Post-Review Actions

After fixing issues found:

1. **Commit changes:**
   ```bash
   git add -A
   git commit -m "docs: audit and fix documentation drift"
   ```

2. **Update `docs/sessions/HANDOFF.md`** with an audit summary, if the checkout keeps one (it is gitignored and never committed)

3. **Validate and test:**
   ```text
   roslyn_get_diagnostics(projectPath: "src/RoslynMcp/RoslynMcp.csproj", severity: "errors")
   ```
   ```bash
   dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet
   ```

4. **Final verification:**
   - Re-run quick validation commands above
   - Read README.md as if you're a new user
   - Follow installation instructions in a clean directory

---

## Integration with Development Workflow

### When to Run This Checklist

- ✅ **Before making repository public**
- ✅ **Before major releases** (v0.x.0, v1.0.0)
- ✅ **After structural changes** (file moves, project restructure)
- ✅ **After adding/removing tools**
- ⚠️ **When docs feel stale** (trust your gut)

### Quick Checks During Development

For routine changes, just verify:
- Tool count if you added/removed tools
- Architecture tables if you added components
- Code examples if you changed APIs
- Paths if you moved files

Full audit only needed for major milestones.

---

## Automation (Future)

**Phase 2 ideas (when we feel pain):**
- Add doc validation tests to TestHarness
- Run in CI as warning (not failure)
- Automated tool count verification
- Link checker for internal references

**Not implementing now** — manual checklist sufficient for MVP and public launch.
