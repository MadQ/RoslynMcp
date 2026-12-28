# Copilot Instructions — RoslynMcp 🏴‍☠️

**Primary Reference:** All architecture, coding standards, tool usage, and working rules are in **[`AGENTS.md`](../AGENTS.md)** at the repository root.

This file contains Copilot-specific overrides and notes only.

---

## Copilot-Specific Notes

### Respect the Style That Is There (And Think Like a Rebel) 🏴‍☠️

Nobody's formatting is the rule in this repo. See AGENTS.md § Code Style; in short:

- **In a small change, keep the style of the code around it** — its braces, spacing and blank lines
- **In new code (a method, a type, a file), use your own**
- **Never restyle code that is not otherwise being changed** — no formatting passes, no drive-by fixes

**Your role:**
- ✅ **Think like a rebel** — question assumptions, propose better approaches, challenge "best practices"
- ✅ **Innovate freely** — new patterns, better designs, creative solutions
- ✅ **Push back on bad ideas** — including mine! If I'm wrong, say so and explain why
- ✅ **Comments:** explain *why*, not *what*; update/remove stale comments after edits

### GitHub Copilot Chat Integration
- When suggesting code, prefer using RoslynMcp tools to understand the codebase semantically
- Always dogfood the tools — use `roslyn_search_files`, `roslyn_get_type_members`, `roslyn_find_references`, etc.
- For C# edits, use `roslyn_replace_in_file` for a few lines and `roslyn_replace_in_code` for a whole member; both check the syntax of what they write
- **Performance:** Default to modern zero-allocation patterns (`Span<T>`, `ReadOnlySpan<T>`, `stackalloc`) when equally readable — see AGENTS.md § Performance & Allocation

### ⚠️ Zero-Byte File Check — Required Before Every Commit
A known working-tree rollback issue silently empties `.cs` files on disk while the in-memory Roslyn workspace still shows the correct content. Always verify before committing:
```powershell
Get-ChildItem src\RoslynMcp -Recurse -Filter *.cs | Where-Object { $_.Length -lt 50 } | Select-Object FullName, Length
```
Any result is a red flag. Before reaching for git, check the RoslynMcp backup store — `roslyn_write_file` snapshots files before every write. **Use PowerShell directly, not `roslyn_*` tools** (the workspace is equally stale when a file is 0 bytes on disk):
```powershell
$f = "MyFile.cs"
$dir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'RoslynMcp/backups'
Get-ChildItem $dir -Recurse |
    Where-Object { $_.Name -like "${f}_*.bak" -and $_.Length -gt 0 } |
    Sort-Object LastWriteTime -Descending |
    Select-Object Name, LastWriteTime, Length
```
Backup naming: `{originalFileName}_{unixMs}_{nonce}.pre.bak` (pre-write) or `{originalFileName}_{unixMs}_{nonce}.post.bak` (post-write). Filter `Length -gt 0` and sort descending — some backups may themselves be 0 bytes. **Read and validate the content before copying** — confirm it contains the expected class/type names and is the correct version, not a stale draft. Cross-reference `LastWriteTime` against `git log` to pick the right snapshot. Only after validation: `Copy-Item $best.FullName "path\to\MyFile.cs"`. **After copying, read the restored file with `roslyn_get_file_outline` or `roslyn_get_member_body` and reason explicitly about whether it reflects the correct state for the work in progress** — backups predate the write that caused the zeroing, so in-session edits may be missing and need to be re-applied. If no usable backup exists, fall back to `git checkout <sha> -- path/to/file.cs`. Also run the size check after merges. See `docs/process/WORKING_TREE_ROLLBACK.md` for the full procedure.

### Quick Reference

**All details in [`AGENTS.md`](../AGENTS.md):**
- Project overview and architecture
- All 55 tool descriptions (54 public + 1 debug-only)
- Code style rules (braces, naming, blank lines, etc.)
- MCP protocol patterns
- Roslyn API patterns
- Git and terminal rules
- Testing procedures
- Rename workflow

**Key reminder:** Get this through your thick pirate skull: DOGFOOD the living daylights out of all RoslynMcp tools! 🏴‍☠️
