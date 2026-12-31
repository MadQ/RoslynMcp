# MadQ.RoslynMcp

**A [Model Context Protocol](https://modelcontextprotocol.io/) server that gives AI coding agents real Roslyn-powered code intelligence for C#.**

Instead of grepping text, your agent gets resolved type information, live compiler diagnostics, cross-file references, symbol resolution, and safe semantic edits — all from an in-process Roslyn workspace, with no build spawned and no leaving the process.

---

## Install

`MadQ.RoslynMcp` ships as a .NET global tool:

```bash
dotnet tool install -g MadQ.RoslynMcp
```

This installs the `madq-roslynmcp` command on your PATH. Requires a **.NET 10** (or newer) runtime.

> Naming note: the plain `RoslynMcp` / `roslynmcp` names belong to an unrelated package, so this tool is namespaced under **`MadQ`** — package **`MadQ.RoslynMcp`**, command **`madq-roslynmcp`**.

## Configure your MCP client

Add a stdio server entry (the outer key varies by client — `"mcpServers"` for Claude, `"servers"` for Copilot):

```json
{
  "MadQ.RoslynMcp": {
    "type": "stdio",
    "command": "madq-roslynmcp"
  }
}
```

Restart your client. Full per-client setup (Claude Desktop, Claude Code, GitHub Copilot, and more) is in the [Installation Guide](https://github.com/MadQ/RoslynMcp/blob/v0.9.0/INSTALLATION.md).

## What you get

Workspace-scoped `roslyn_*` tools take a `projectPath`, so one running server can serve multiple projects without a restart. Highlights from the 56 tools (55 public + 1 debug-only):

- **Semantic analysis** — diagnostics (with the project's analyzers and Roslyn's IDE analyzers on request), symbol info, type members, hierarchies, dependencies, references, callers, and call graphs.
- **Precise search** — regex file search, syntax-tree-aware semantic search, and string-literal search with glob and decoded-value matching.
- **Roslyn's own refactorings and fixes, headless** — Move type to file, Extract method, Introduce local and the rest of Visual Studio's Ctrl+. menu through **list → preview → apply**; code fixes from Roslyn's fixers and your analyzer packages, by diagnostic. Providers from your NuGet packages and configured assemblies load too.
- **Safe edits** — semantic C# node replacement that validates syntax and preserves formatting, plus a two-phase **preview → apply** flow for renames and signature changes.
- **Crash-safe writes** — automatic pre/post-write backups with token-based local-history undo.
- **Build & project** — Roslyn-first diagnostics, `dotnet` build/clean/restore/pack, and project metadata.

Auto-detects a `.csproj`/`.sln` for a full **MSBuildWorkspace** (NuGet resolution, multi-project) and falls back to a fast source-only **AdhocWorkspace** when none is found.

## Links

- **Repository:** https://github.com/MadQ/RoslynMcp
- **Installation guide:** https://github.com/MadQ/RoslynMcp/blob/v0.9.0/INSTALLATION.md
- **Changelog:** https://github.com/MadQ/RoslynMcp/blob/v0.9.0/CHANGELOG.md
- **Issues:** https://github.com/MadQ/RoslynMcp/issues

## Security

RoslynMcp runs with your user permissions. Its file tools are bounded to the workspace: the project or solution root, plus the directories of projects it loads from outside that root, and single files the build uses from outside them (a linked source file, the nearest `Directory.Build.*` above a project). A `projectPath` can still name any project you can read, and loading a project runs its MSBuild targets, so use RoslynMcp only with trusted agents and on projects you control.

## License

MIT © Quinten Martens
