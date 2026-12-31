# Security Policy

## Supported Versions

RoslynMcp is pre-1.0. Only the latest release on NuGet (`MadQ.RoslynMcp`) is supported: security fixes land on the `dev` branch and ship in the next release, not as patches to older versions.

## Important: Execution Model

RoslynMcp runs as a local process with your user permissions; it is not a sandbox.

The file tools (read, list, search, write, edit, undo) are held to a per-workspace boundary ([Issue #9](https://github.com/MadQ/RoslynMcp/issues/9)). A path is allowed when it lies under:

- the workspace root;
- the root of the git repository the workspace root is in (the nearest directory at or above it with a `.git` entry; for a linked worktree or a submodule, its own checkout; found along the workspace root's path as it is written, not through a link), with the same exceptions as the next entry;
- the directory of a project the loaded solution brings in from outside the root (a shared project in a sibling directory, for example), unless that directory is a drive root, a system directory or one that holds a system directory, or the home directory or one above it;
- or it is one of the single files outside those roots that the build itself uses: a source file a project links in from elsewhere, and the nearest `Directory.Build.props`, `Directory.Build.targets` and `Directory.Packages.props` above each project. Files in build output, package folders and the .NET SDK are never trusted this way.

The directories and files outside the root widen what can be read, written and looked up by path. The search of C# source covers every document of the loaded solution, outside the root included; the walk of files on disk (listing, and the search of other files) stays in the workspace root.

Paths are normalized before the check, and a symbolic link or junction inside a trusted root is followed only when it leads to somewhere inside a trusted root.

The boundary keeps an agent away from paths nobody opened; it is **no defence against a hostile repository**. Loading a solution runs its MSBuild evaluation and design-time targets, every compilation runs the source generators its projects reference (and any tool that reads semantics compiles), `roslyn_build_project`, `roslyn_pack_project`, `roslyn_restore_packages` and `roslyn_clean_solution` run `dotnet` on it, `roslyn_run_tests` builds it and runs its tests, and `roslyn_get_diagnostics` with `includeAnalyzers` and the code fix and refactoring tools load the analyzer and provider assemblies the projects reference. All of that executes with your permissions. Only run RoslynMcp with agents you trust, on projects you trust.

## Reporting a Vulnerability

If you discover a security vulnerability, please report it responsibly:

1. **Do not** open a public GitHub issue.
2. Use [GitHub's private vulnerability reporting](https://github.com/MadQ/RoslynMcp/security/advisories/new). If that is unavailable, contact the maintainer privately via [github.com/MadQ](https://github.com/MadQ).
3. Include steps to reproduce and any relevant details.

You should receive an acknowledgment within 48 hours. We will work with you to understand the scope and coordinate a fix before any public disclosure.
