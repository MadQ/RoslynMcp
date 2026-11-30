import { joinSession } from "@github/copilot-sdk/extension";

const SWEEP_PROMPT = `
You have been asked to perform a full doc↔code sweep of the RoslynMcp repository.

## What this sweep is

A comprehensive cross-reference of every .md file against every .cs file in the solution.
Fixes go ONLY into .md files — source code is the authoritative truth.
The ScratchPad*.md files (docs/ScratchPad.md, docs/ScratchPad2.md) are gitignored; where present, they may be read as reference context but are NOT authoritative.

## All .md files to read and audit

Root level:
- README.md
- AGENTS.md
- CHANGELOG.md
- INSTALLATION.md
- CONTRIBUTING.md
- ROADMAP.md
- SECURITY.md
- CODE_OF_CONDUCT.md
- NUGET.md

docs/:
- docs/guides/TROUBLESHOOTING.md
- docs/reference/WORKSPACE_MODES.md
- docs/reference/tools-assessment.md
- docs/process/DOC_REVIEW_CHECKLIST.md
- docs/process/RELEASE_CHECKLIST.md
- docs/process/WORKING_TREE_ROLLBACK.md
- docs/development/DEV_HOST.md
- docs/development/DISCOVERY_PATTERN.md
- docs/development/RENAME_FILE_BEHAVIOR.md
- docs/development/WORKSPACE_SYNC.md
- docs/troubleshooting/ISSUE_ONEDRIVE_CONTAMINATION.md
- docs/tools/roslyn_get_trivia.md
- docs/tools/roslyn_get_trivia_quickref.md
- docs/AGENT-INSTRUCTIONS.md
- docs/MSBUILD_API_ANALYSIS.md
- docs/battle-test-results.md
- docs/plans/apply-style-plan.md
- docs/plans/change-signature-tool.md
- docs/plans/code-audit.md
- docs/plans/code-refactorings.md
- docs/plans/multi-instance-architecture.md
- docs/plans/mvp-alpha-release.md
- docs/plans/oop-dry-opportunities.md
- docs/plans/pagination-cache.md
- docs/plans/style-analysis-plan.md
- docs/plans/style-preservation.md
- docs/plans/tool-suggestions.md
- docs/plans/v040-implementation.md
- docs/sessions/HANDOFF.md (gitignored and local; reference only, if present)
- docs/ScratchPad.md (gitignored; reference only, not authoritative, if present)
- docs/ScratchPad2.md (gitignored; reference only, not authoritative, if present)

.github/:
- .github/copilot-instructions.md
- .github/PULL_REQUEST_TEMPLATE.md
- .github/ISSUE_TEMPLATE/feature_request.md
- .github/ISSUE_TEMPLATE/bug_report.md
- .github/agents/roslyn-compliance-reviewer.agent.md
- .github/skills/pr-re-review/SKILL.md
- .github/pr-297-review-status.md

Other:
- benchmarks/BASELINE.md
- src/RoslynMcp/Tools/CodeFix/README.md
- src/RoslynMcp.Analyzers/AnalyzerReleases.Shipped.md
- src/RoslynMcp.Analyzers/AnalyzerReleases.Unshipped.md

## All .cs files to read (source of truth)

src/RoslynMcp/ (core server):
- Program.cs, ServerArgs.cs, ProjectConfig.cs, UserConfig.cs, VsVersionPin.cs
- WorkspaceManager.cs, WorkspaceManager.Resolution.cs, WorkspaceManager.Instance.cs and every WorkspaceManager.Instance.*.cs
- WorkspaceResolver.cs, WorkspaceMode.cs, WorkspaceChangeCounter.cs, WorkspaceTextDocumentInfo.cs, WorkspaceTextSetter.cs
- WorkspaceWalker.cs, WorkspaceWatchSet.cs, WatchStatus.cs, SolutionSet.cs, GitWorktrees.cs, IgnoreRules.cs
- MSBuildBootstrap.cs, MSBuildGate.cs, MefComposition.cs, AnalyzerLoading.cs, ShadowCopyAnalyzerLoader.cs
- SecurityBoundary.cs, SecurityBoundary.PathComparer.cs, FileIdentity.cs
- FileReader.cs, FileWriter.cs, TextLineReader.cs, BackupStore.cs, FilePruner.cs, Backoff.cs
- FileLogger.cs, LogEntry.cs, ThreadPoolProbe.cs, ServerHeartbeat.cs
- PaginationCache.cs, ApprovalStore.cs, PreviewFileStateBuilder.cs, PhysicalSolutionApply.cs
- SolutionDiff.cs, SymbolFormatter.cs, SymbolVisitors.cs, RoslynMcpJson.cs, Exceptions.cs
- Cli/ (AgentClient, AgentConfigPatcher, AgentDetector, CliCommand, HookCommand, HookCommand.ShellCommand, ListCommand, ProcessChecker, SetupCommand, SetupProjectCommand, ToolCommand, UpdateCommand, VerifyCommand)
- CodeActions/ (CodeActionChangeValidator, CodeActionConfig, CodeActionHost, CodeActionOperations, CodeActionProviders, ExportedProviderTypes, NuGetPackageLocator)
- Tools/RoslynMcpTool.cs, Tools/RoslynMcpTool.ToolScope.cs, Tools/RoslynMcpTool.Discovery.cs, Tools/RoslynMcpTool.SymbolProject.cs, Tools/RoslynMcpTool.AcrossSolutions.cs
- Tools/ToolResults.cs, Tools/ErrorResult.cs, Tools/SourcePlace.cs, Tools/CodeActionApplyTool.cs
- Tools/InfoTool.cs, Tools/ReloadTool.cs, Tools/IgnoreTool.cs, Tools/DebugAttachTool.cs
- Tools/Analysis/ (all files: AnalyzeRegionTool, AnalyzeRegionTool.RegionResolver, AnnotateSourceTool, CheckDriftTool, CheckSyntaxTool, DiagnosticPlace, DiagnosticsTool, ExpressionFacts, FileOutlineTool, FindCallersTool, FindImplementationsTool, FindOverloadsTool, FindReferencesTool, FindUnusedTool, GetCallGraphTool, GetLineCountTool, GetMemberBodyTool, GetSymbolDefinitionTool, GetSymbolDocumentationTool, GetSymbolsInScopeTool, GetTriviaTool, GetUsingsTool, ListTypesTool, ProjectEvaluation, ProjectInfoTool, ReadFileTool, SymbolInfoTool, TypeDependenciesTool, TypeHierarchyTool, TypeMembersTool)
- Tools/Build/ (BuildTool, CleanSolutionTool, DotnetRunner, RestorePackagesTool)
- Tools/CodeFix/ (ApplyCodeFixTool, CodeFixTestProvider, PreviewCodeFixTool)
- Tools/Editing/ (DocAttachment, EditChecks, EditPlan, InsertLinesTool, LocalHistoryTool, MultiEditTool, ReplaceInCodeTool, ReplaceInFileTool, WriteFileTool)
- Tools/Rename/ (ApplyRenameTool, PreviewRenameTool)
- Tools/Refactoring/ (ApplyRefactoringTool, ApplySignatureChangeTool, ChangeSignatureTool, ListRefactoringsTool, PreviewRefactoringTool, RefactoringResults, RefactoringToolBase, and the SignatureChange/ subfolder)
- Tools/Search/ (EnclosingDeclaration, FindStringLiteralTool, GlobBraces, GlobMatcher, ListFilesTool, SearchFilesTool, SemanticSearchTool)

src/RoslynMcp.Analyzers/:
- PreferNintOverIntPtrAnalyzer.cs, PreferNintOverIntPtrCodeFixProvider.cs, ToolDescriptionAnalyzer.cs, ToolNamePrefixAnalyzer.cs
- ToolScopeAnalyzer.cs, ToolScopeCodeFixProvider.cs, ToolScopeHelpers.cs, ToolScopeRefactoringProvider.cs

src/TestHarness/:
- TestHarnessProgram.cs, HarnessGroups.cs, TestContext.cs, TestFixtures.cs, TestCase.cs, Skip.cs (and Tests/ for what a test checks)

src/RoslynMcp.LogViewer/:
- ViewerHtml.cs, LogViewerProgram.cs, LogTailer.cs (LogEntry.cs is linked from src/RoslynMcp)

src/RoslynMcp.DevHost/:
- DevHostProgram.cs, DevHome.cs, HostLog.cs, HostSession.cs, LineReader.cs, MessageHead.cs, ServerProcess.cs

## Step 0: Resolve the authoritative tool count

Before auditing any docs, run this search to get the real tool count from the source:

  roslyn_search_files(pattern: 'McpServerTool\\(Name = "roslyn_\\w+"', projectPath: "src/RoslynMcp/RoslynMcp.csproj")

Read total_matches: one per [McpServerTool(Name = "roslyn_...")] attribute, so one per tool. (A bare 'Name = "roslyn_' also matches the test harness and comments across the solution.) ([McpServerToolType] marks a class, which may hold more than one tool, so it is not the count.) That is the authoritative total. Cross-reference:
- 'roslyn_debug_attach' → the 1 debug-only tool (DEBUG builds only); every other tool is public

Use only this computed count when fixing doc files. Do NOT trust any hardcoded number, including this prompt.

## Step 0b: Verify the .md file list

This extension contains a hardcoded list of .md files. It may be stale. Before launching agents:

1. Run: roslyn_list_files(pattern: "**/*.md", projectPath: "src/RoslynMcp/RoslynMcp.csproj")
   Also run it on the repo root (use projectPath: ".") to catch root-level and docs/ .md files.
2. Compare the result against the list in this prompt.
3. Report to the user:
   - Any .md files found on disk that are NOT in the list above (newly added — sweep these too)
   - Any .md files in the list above that do NOT exist on disk (deleted — skip them)
4. Tell the user: "The doc-sweep extension file list may need updating — see above for the delta."
5. Proceed with the union of both lists (prompt list + discovered files) for the sweep itself.

## What to check (from DOC_REVIEW_CHECKLIST.md)

- Tool count accurate everywhere (use the count you computed in Step 0)
- Architecture tables list all tools and components correctly
- Component descriptions match actual implementation
- Version numbers, milestone assignments, feature status
- File paths (all should use src/ prefix)
- Planned/deferred features that have since shipped — remove the "planned" label
- Code examples that compile against current API shapes
- .mcp.json examples use published executable (not dotnet run)
- No broken relative links between docs

## Mandatory subagent constraints (include verbatim in every subagent you launch)

MANDATORY TOOL CONSTRAINTS — do NOT violate these:
- You MUST use roslyn_* MCP tools for ALL C# file operations.
- Do NOT use Bash find, grep, cat, sed, awk, xargs, or wc on .cs files.
- Do NOT use cd — the CWD is already correct.
- Do NOT use the Read tool for .cs files — use roslyn_read_file instead.
- Do NOT use the Grep tool for .cs files — use roslyn_search_files instead.
- Do NOT use the Glob tool — use roslyn_list_files instead.
- Build: roslyn_build_project (NEVER dotnet build in terminal)
- Diagnostics: roslyn_get_diagnostics
- Do NOT run Test-CodeStyle.ps1 — style passes are suspended. Violators get the dunce cap. 🎓
- Do NOT reformat, reorder, or restyle any code while fixing docs — you are a doc editor, not a formatter
- Do NOT commit without being explicitly asked

## Process

1. Use parallel background subagents — one per logical doc group
2. Each agent reads its assigned .md files AND reads the relevant .cs source
3. Each agent fixes drift in its .md files only
4. After all agents complete, run a final diagnostics check: roslyn_get_diagnostics (severity: errors)
5. Once the doc fleet is done, also run a GitHub issues sweep:
   list all open issues, cross-reference against current codebase, ask before editing any.
   For recently closed issues (last 90 days): report inaccuracies but ask before touching anything.
6. Commit: \`docs: audit and fix documentation drift\`

Start now. Launch the subagent fleet.
`.trim();

// ---------------------------------------------------------------------------
// Session wiring
// ---------------------------------------------------------------------------

const session = await joinSession({
    commands: [
        {
            name: "doc-sweep",
            description: "Run a full doc↔code accuracy sweep — reads every .md and .cs file, fixes drift in docs only.",
            handler: async () => {
                session.send({ prompt: SWEEP_PROMPT });
            },
        },
    ],
});
