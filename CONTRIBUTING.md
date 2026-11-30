# Contributing to RoslynMcp

Thank you for your interest in contributing to RoslynMcp! This document provides guidelines and instructions for contributing.

---

## Recognition

**All contributors will be acknowledged!** Your contributions — whether code, documentation, bug reports, or ideas — help make RoslynMcp better.

- **Code contributors:** Listed in release notes and CHANGELOG.md
- **Significant contributions:** May be acknowledged in README.md or a dedicated CONTRIBUTORS file
- **First-time contributors:** Especially welcome — we're happy to help you get started!

By contributing, you're helping AI agents work better with C# code. That's worth celebrating. 🎉

---

## Your First Pull Request

The short path. Everything after this section is detail you can look up when you need it.

1. **Pick something.** Issues labelled [`good first issue`](https://github.com/MadQ/RoslynMcp/labels/good%20first%20issue) are small and self-contained; [`help wanted`](https://github.com/MadQ/RoslynMcp/labels/help%20wanted) are larger. A typo or a clearer tool description needs no issue. For anything bigger, comment on the issue first, so two people do not build the same thing.
2. **Fork, clone, and branch from `dev`**: `feat/issue-NNN-short-name`, or `fix/…` / `docs/…`. You need the .NET SDK `global.json` names (`10.0.302`, or a later `10.0` feature band; a .NET 11 SDK alone does not build it). Once after cloning, run `git config core.hooksPath .githooks`: the hook strips the byte-order marks Visual Studio adds to `.cs` files.
3. **Make the change, in your own style.** Keep the style of the code around a small edit; new code is formatted as you like (see [Code Style Guidelines](#code-style-guidelines)).
4. **Run the tests your change touches**, not the whole suite. A new tool or behaviour gets a test in its group.
   ```bash
   dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --list
   dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet --only "group name"
   ```
   The first names the groups; the second runs the groups whose name contains the text.
5. **Add a line to `CHANGELOG.md`** under `[Unreleased]`, saying what changed for a user or a contributor.
6. **Open a pull request against `dev`.** CI runs the full test suite on Linux for every pull request, so you do not need a full local run; on a first pull request from a fork, the run starts once the maintainer approves it. The maintainer reviews and merges.

What you can skip: the per-issue loop, the review loops and the git rules in `AGENTS.md` are the maintainer's own workflow and that of the maintainer's agents. What `AGENTS.md` describes of the code you do keep current: a new tool gets its row in the architecture table and the tool count (see [Adding a New Tool](#adding-a-new-tool)). If you work with an AI agent, do point it at `AGENTS.md`: its tool rules (the `roslyn_*` tools for C#, never a shell build or grep) are written for it.

---

## How to Contribute

### Reporting Issues

- **Search existing issues** before creating a new one
- Use the issue templates provided
- Include:
  - Clear description of the problem or feature request
  - Steps to reproduce (for bugs)
  - Expected vs. actual behavior
  - Environment details (.NET version, OS, MCP client)
  - Relevant logs or error messages

### Submitting Pull Requests

1. **Fork the repository** and create a feature branch from `dev`
2. **Follow the code style** (see `AGENTS.md`)
3. **Add tests** for new tools or significant changes
4. **Update documentation** (README.md, CHANGELOG.md, and for a new tool the architecture table and tool count in AGENTS.md, etc.)
5. **Build, and run the test groups your change touches** (the full suite runs in CI for every pull request):
   ```bash
   # AI agents should use roslyn_build_project / roslyn_get_diagnostics.
   dotnet build src/RoslynMcp/RoslynMcp.csproj -f net10.0
   dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet --only "group name"
   ```
6. **Commit with clear messages** — describe *what* and *why*, not *how*
7. **Submit PR against `dev` branch** (not `main`)

---

## Development Setup

### Prerequisites

- The .NET SDK `global.json` names: `10.0.302`, or a later `10.0` feature band (a .NET 11 SDK alone does not build the repository)
- Git
- Your preferred code editor (Visual Studio, VS Code, Rider, etc.)

### Dev Environment Setup

After cloning, run this one-liner to activate the pre-commit hook that strips UTF-8 BOMs from staged `.cs` files:

```bash
git config core.hooksPath .githooks
```

**Why?** VS 17.14+ re-adds BOMs to `.cs` files via the Roslyn language service on background reload. The hook detects and strips them automatically on each commit, keeping the repository BOM-free.

The `.githooks/pre-commit` script is committed to the repo — `core.hooksPath` tells git to use it instead of `.git/hooks/`.

---

### Building

```bash
# Clone your fork
git clone https://github.com/MadQ/RoslynMcp.git
cd RoslynMcp

# AI agents should use roslyn_build_project.
# CLI alternative for human contributors:
dotnet build src/RoslynMcp/RoslynMcp.csproj -f net10.0
```

### Running Tests

```bash
# The groups your change touches (--list names them)
dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet --only "group name"

# The whole suite, about three minutes on Windows
dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet
```

Tests run RoslynMcp against itself (dogfooding). The groups your change touches should pass before you open a pull request; CI runs the whole suite on Linux for every pull request, and on Windows, Linux and macOS every night.

### Testing Locally with MCP Client

Publish a Release build and configure your MCP client to use it:

1. Publish RoslynMcp:
   ```bash
   dotnet publish src/RoslynMcp/RoslynMcp.csproj -c Release -f net10.0 -o ./publish/net10.0
   ```

2. Configure your MCP client:
   ```json
   {
     "servers": {
       "MadQ.RoslynMcp": {
         "type": "stdio",
         "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe",
         "args": ["/path/to/test/project"]
       }
     }
   }
   ```

3. Test tool calls interactively

**Note:** Avoid Visual Studio's "Publish" UI (may trigger `WebToolsException`). Use `dotnet publish` command line.

---

## Code Style Guidelines

**Respect each other's style.** See [AGENTS.md § Code Style](AGENTS.md#code-style); in short:

- In a small change, keep the style of the code around it.
- In new code (a method, a type, a file), use your own.
- Never restyle code that is not otherwise being changed.

There is no project-wide formatting standard, and no style script or linter enforces one. AGENTS.md lists the owner's habits for reference only; it is also where the "Right Code" principle and the RoslynMcp-specific tool conventions are.

### Code Quality Tools

**PRs that add `.editorconfig` files will not be approved.** A committed one would impose one person's preferences on everyone. The file is gitignored: keep a private one if you like.

**Custom analyzers are acceptable** if they enforce narrow, high-value rules. `RoslynMcp.Analyzers` includes error-severity rules (RMCP003: missing `BeginTool` scope, RMCP004: return bypasses scope terminal, RMCP005: `BeginTool` name mismatch, RMCP007: missing `[Description]` on tool method, RMCP008: missing `[Description]` on tool parameter, RMCP009: `projectPath` must be `string? projectPath = null` with `[Description(OptionalProjectPathDescription)]`, RMCP011: `mode` must use `[Description(MatchModeDescription)]`, optionally followed by its default) and warning-severity rules (RMCP001/RMCP002: prefer `nint`/`nuint` over `IntPtr`/`UIntPtr`, RMCP006: `TODO` placeholder in `scope.Outcome`/`scope.Failed` detail strings, RMCP010: a string literal names a tool without its `roslyn_` prefix). New analyzer contributions follow the same pattern.

---

## Adding a New Tool

1. **Create the tool class** in the appropriate folder under `src/RoslynMcp/Tools/`:
   - `Analysis/` for read-only semantic queries
   - `Search/` for file/content discovery
   - `Editing/` for file mutation tools
   - `Rename/`, `CodeFix/` and `Refactoring/` for preview/apply workflows
   - `Build/` for build / restore / clean tooling

   ```csharp
   [McpServerToolType]
   internal sealed class MyNewTool : RoslynMcpTool
   {
       public MyNewTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache)
           : base(workspace, logger, paginationCache) { }

       [McpServerTool(Name = "roslyn_my_tool", ReadOnly = true)]
       [Description("...")]
       public object MyToolMethod(
           [Description("...")] string parameter,
           [Description(OptionalProjectPathDescription)] string? projectPath = null)
       {
           using var scope = BeginTool("roslyn_my_tool", parameter);

           // An omitted projectPath becomes the session's default workspace (see AGENTS.md
           // § Parameter Conventions for the overloads that find a project by file or by symbol).
           if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
               return scope.Error(projectError);

           if(!TryGetCompilation(projectPath, out var compilation, out var error))
               return scope.Error(error!);

           // Use Roslyn APIs here
           // Typed result records are preferred over anonymous objects
           return scope.Outcome("summary of result", new MyToolResult(...));
       }
   }
   ```

   **Required rules (enforced by analyzer errors):**
   - `using var scope = BeginTool(...)` must be the **first statement** — ensures every exit path logs timing (RMCP003)
   - Every return must flow through `scope.Error(error)`, `scope.Outcome(detail, value)`, or `scope.Failed(reason, value)` — bare `return` bypasses logging (RMCP004)
   - `[Description("...")]` is required on the tool method and every parameter (RMCP007/RMCP008)
   - `projectPath` must be declared `string? projectPath = null` with `[Description(OptionalProjectPathDescription)]`, not an inline string (RMCP009)
   - A `mode` parameter must use `[Description(MatchModeDescription + "Default: '<mode>'.")]` (or the constant alone), not an inline string (RMCP011)

2. **No manual DI registration needed** — `WithToolsFromAssembly()` in `src/RoslynMcp/Program.cs` auto-discovers all `[McpServerToolType]` classes

3. **Add tests** under `src/TestHarness/Tests/`, and add a new group to `HarnessGroups.All` in `src/TestHarness/HarnessGroups.cs` if the new coverage needs one

4. **Update documentation**:
   - README.md (tool catalog table)
   - AGENTS.md (architecture table and tool count)

---

## Exception Handling in Tools

Tools are the user-facing API surface. Exception handling must be explicit, informative, and never silent.

### Rules for User-Facing Tools

**✅ Do:**
- Catch **specific exception types** (`ArgumentException`, `IOException`, `UnauthorizedAccessException`, etc.)
- Return tool errors through the scope terminal with structured error objects:
  ```csharp
  return scope.Error(new ErrorResult("Short description", hint: "..."));
  ```

**❌ Don't:**
- Bare `catch { }` without explanation — always catch specific types or add a comment explaining why broad catch is needed
- Swallow exceptions that indicate programming errors (`NullReferenceException`, `InvalidOperationException` from bugs)
- Return generic "something went wrong" messages — be specific about what failed

### Examples

**Good** — specific exception, structured error:
```csharp
try {
    var regex = new Regex(pattern);
}
catch(ArgumentException ex) {
    return scope.Error(new ErrorResult($"Invalid regex pattern: {ex.Message}"));
}
```

**Acceptable** — broad catch with clear justification:
```csharp
try {
    AddOrUpdateDocument(adhoc, projectId, fullPath);
}
catch {
    // File may be locked mid-write by another process;
    // next FileSystemWatcher event will retry automatically.
}
```

**Bad** — silent, broad catch with no context:
```csharp
try {
    return ParseXmlDocumentation(symbol);
}
catch {
    return null;  // Why? What failed? Should the user know?
}
```

### Internal Helpers vs User-Facing Tools

**User-facing tools** (methods with `[McpServerTool]`) must return explicit errors.

**Internal helpers** (private methods, file watchers, background processing) may use broader catches if:
1. Failure is non-fatal and recoverable
2. A comment explains the failure scenario and why it's safe to ignore
3. The outer system remains in a valid state

When in doubt, catch specific types and log or return the error.

### Exception Filters

Exception filters (`when` clauses) have a reputation for being obscure or "too clever." That's mostly cargo-cult thinking. They're just another tool — and a good one when the alternative is copy-pasting the same `catch` block five times. Try them. You might be pleasantly surprised.

**Use `when` clauses to consolidate multiple related exception types or add conditional logic:**

```csharp
// Consolidate multiple file system exceptions
catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) {
    return scope.Error(new ErrorResult("File system error", hint: ex.Message));
}

// Conditional catch based on exception state
catch(IOException ex) when(IsTransientError(ex)) {
    // Retry logic or ignore
}

// Log-and-rethrow pattern (filter returns false, so catch never executes)
catch(Exception ex) when(LogError(ex)) {
    // Never reached — filter logs and returns false
}

static bool LogError(Exception ex) {
    Console.Error.WriteLine($"[ERROR] {ex}");
    return false; // Don't catch, just observe
}
```

Exception filters are especially useful for:
- **DRYing up multiple catch blocks** with similar handling
- **Conditional catching** based on exception properties (error codes, inner exceptions)
- **Logging without catching** (filter returns false after logging)

---

## Project Structure

```
RoslynMcp/
├── src/
│   ├── RoslynMcp/              # Main MCP server project
│   │   ├── Tools/              # Tool implementations (Analysis, Search, Editing, Rename, CodeFix, Refactoring, Build)
│   │   ├── Cli/                # Subcommands of the tool command (setup, setup-project, hook, update, …)
│   │   ├── CodeActions/        # Code fix and refactoring providers (CodeActionHost and its helpers)
│   │   ├── Program.cs          # MCP protocol + DI setup
│   │   ├── WorkspaceManager*.cs # Workspace caching (partial: .cs, .Resolution.cs, .Instance.cs, .Instance.*.cs)
│   │   ├── SecurityBoundary*.cs # Which paths the file tools may read and write
│   │   ├── ApprovalStore.cs    # Approval state of the preview/apply workflows
│   │   └── SolutionDiff.cs     # Unified diff generation
│   ├── RoslynMcp.Analyzers/    # Roslyn analyzers (RMCP001–RMCP011) applied to this repository
│   ├── RoslynMcp.DevHost/      # Development host that swaps server builds under running sessions
│   ├── RoslynMcp.LogViewer/    # Development log viewer
│   └── TestHarness/            # Test suite
├── .github/                # GitHub-specific files (workflows, issue templates, extensions)
├── .githooks/              # Pre-commit hook (strips BOMs from .cs files)
├── benchmarks/             # Benchmark baseline
├── scripts/                # Development scripts (dev host publishing, WSL harness run, server start)
├── docs/                   # Project documentation
│   ├── development/        # Internals: workspace sync, dev host, discovery pattern
│   ├── guides/             # Troubleshooting guide
│   ├── plans/              # Design plans (historical)
│   ├── process/            # Checklists and process guides
│   ├── reference/          # Workspace modes and tool assessments
│   ├── tools/              # Per-tool references
│   ├── troubleshooting/    # Specific known issues
│   └── MSBUILD_API_ANALYSIS.md  # MSBuild vs Roslyn architecture rationale
├── README.md               # Main documentation
├── INSTALLATION.md         # Setup instructions
└── CHANGELOG.md            # Version history
```

---

## Technical Notes

### CRLF vs LF in MCP Tool Matching

MCP transmits tool parameters as JSON, which uses `\n` (LF) for newlines. But files on Windows use `\r\n` (CRLF). Any tool that does literal string matching on file content — find-and-replace, anchor-based insertion, pattern search — will silently fail when a multi-line pattern arrives with LF but the file contains CRLF.

This is not specific to RoslynMcp. **Any MCP server that matches tool input against file content is affected.** The pattern (content from disk with platform line endings, pattern from JSON with LF-only) is universal.

RoslynMcp addresses this with `BuildLiteralRegex` in the tool base class, which splits a literal pattern at its newlines, escapes each line, and joins them with `\r?\n` so they match both line ending styles. Writing tools also offer a `normalizeLineEndings` parameter (default `true`) that adjusts replacement text to match the file's existing convention.

If you're building MCP tools that edit files, consider handling this in your implementation.

---

## Questions or Need Help?

- **Open an issue** for questions or discussions
- **Check existing issues** and documentation first
- Be respectful and constructive

---

## Code of Conduct

- Be professional and respectful
- Focus on technical merit
- Assume good intent
- Help others learn

---

## License

By contributing, you agree that your contributions will be licensed under the MIT License.

**You retain copyright** to your contributions, but grant the project and users the rights specified in the MIT License. Your name will appear in the git history and (for significant contributions) in release notes and acknowledgments.
