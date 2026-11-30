---
name: Bug Report
about: Report a bug or unexpected behavior
title: "[BUG] "
labels: bug
assignees: ''
---

> **Before starting work on this issue:** `git checkout dev && git checkout -b feat/issue-NNN-short-description`

## Description

A clear and concise description of the bug.

## Steps to Reproduce

1. Configure RoslynMcp for the target project.
2. Call the affected tool or reproduce the affected workflow with the parameters that trigger the bug.
3. Observe the error or unexpected behavior.

## Expected Behavior

What you expected to happen.

## Actual Behavior

What actually happened.

## Environment

- **Affected tool(s):** (for example: `roslyn_get_diagnostics`, `roslyn_build_project`, `roslyn_debug_attach`)
- **RoslynMcp version:** (`madq-roslynmcp --version`, or `dotnet tool run madq-roslynmcp --version` for a local tool install; or the commit hash if built from `dev`)
- **.NET SDK version:** (`dotnet --version`)
- **OS:** (e.g., Windows 11, macOS 14, Ubuntu 22.04)
- **MCP Client:** (e.g., GitHub Copilot, Claude Desktop)
- **Target project:** (language, framework, size)

## Logs / Error Messages

```
Paste relevant logs or error messages here
```

## Additional Context

Any other information that might be relevant (screenshots, related issues, etc.)
