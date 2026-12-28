# RoslynMcp Installation Guide

Complete setup instructions for all major MCP-compatible AI coding assistants.

> **⚠️ Security Note:** RoslynMcp runs with your user permissions. File access is bounded to the resolved workspace tree — project/solution root plus referenced projects ([#9](https://github.com/MadQ/RoslynMcp/issues/9)), and single files the build uses from outside them (a linked source file, the nearest `Directory.Build.*` above a project) — but `projectPath` can still target any project you can read, so only use with trusted agents and on projects you control.

> **⚠️ Not all configurations have been verified in production.**  
> GitHub Copilot and Claude Desktop are tested and confirmed working. Other clients follow documented MCP patterns but may require adjustments. Contributions and corrections welcome!

> **Also see:** [README.md](README.md) for the tool catalog, agent instructions, and architecture details.

> All `roslyn_*` tools support multi-project workflows via the `projectPath` parameter. Individual tool calls can target different projects without restarting the server. Every tool that takes a `projectPath` also accepts it omitted and then uses the session's default workspace — see [`--root`](#cli-flags).

---

## Quick Start

1. **Get the binary:** Install as a global .NET tool:

   ```bash
   dotnet tool install -g MadQ.RoslynMcp --prerelease
   ```

   Or download the latest `net10.0` release zip from the [Releases page](https://github.com/MadQ/RoslynMcp/releases/latest) and extract it anywhere.

2. **Configure your client.** If you installed via `dotnet tool`, run:

   ```bash
   madq-roslynmcp setup
   ```

   `setup` detects your installed MCP-compatible clients and writes the server config for you. Otherwise, add a JSON block like this to your client's config (the outer key name varies — `"mcpServers"` for Claude, `"servers"` for Copilot, etc.):

   ```json
   {
     "MadQ.RoslynMcp": {
       "type": "stdio",
       "command": "madq-roslynmcp"
     }
   }
   ```

   Or with an absolute path if you downloaded the zip:

   ```json
   {
     "MadQ.RoslynMcp": {
       "type": "stdio",
       "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
     }
   }
   ```

3. **Restart your client.** That's it.

> Tool calls can always name their project with `projectPath`. To let agents omit it, give the server a default workspace with `"args": ["--root", "/absolute/path/to/your/repo"]` — otherwise the server's working directory is used, and many clients do not start servers in the project directory.

See the client sections below for exact config file locations and JSON structure.

---

## Full Installation

### Step 1: Get RoslynMcp

**Option A — dotnet tool** (recommended for .NET developers, requires .NET SDK):

```bash
dotnet tool install -g MadQ.RoslynMcp --prerelease
```

This installs `madq-roslynmcp` globally on PATH. Use `"madq-roslynmcp"` as the command in your client config — no path needed. Then run `madq-roslynmcp setup` to auto-detect your installed clients and write the config for you (see Step 2 for the manual alternative).

**Option B — Download and extract** (simplest, no SDK required):

Download the latest release from the [Releases page](https://github.com/MadQ/RoslynMcp/releases/latest) — grab the `net10.0` asset. Extract it anywhere and note the full path to `RoslynMcp.exe`.

**Option C — Clone and build** (requires .NET 10 or 11 SDK; for contributing or testing local changes):

```bash
git clone https://github.com/MadQ/RoslynMcp.git
cd RoslynMcp
dotnet pack src/RoslynMcp/RoslynMcp.csproj -o nupkg -c PackDebug
dotnet tool install --global MadQ.RoslynMcp --add-source ./nupkg --version 0.8.1-beta
```

This installs your local build as `madq-roslynmcp` on PATH — exactly like Option A, so use the **Option A / C** config below. After making code changes and re-packing, run `dotnet tool uninstall --global MadQ.RoslynMcp` before reinstalling — a stale global install otherwise keeps serving the old build.

> **Pack config matters.** Only `-c PackDebug` (debug build) and `-c Pack` (release, used for published releases) produce the `MadQ.RoslynMcp` tool package. A plain `dotnet pack -c Debug` / `-c Release` now fails with a guard error, rather than silently emitting a non-tool `MadQ.RoslynMcp` package that `dotnet tool install` cannot use.

### Step 2: Configure Your MCP Client

Point your MCP client to the server using one of these approaches:

**Option B — absolute path** (download and extract):

```json
{
  "MadQ.RoslynMcp": {
    "type": "stdio",
    "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
  }
}
```

**Option A / C — dotnet tool (global install):**

```json
{
  "MadQ.RoslynMcp": {
    "type": "stdio",
    "command": "madq-roslynmcp"
  }
}
```

**Local tool install (advanced — per-project version pinning):**

```bash
dotnet tool install --create-manifest-if-needed MadQ.RoslynMcp --prerelease
```

Local tools require `dotnet tool run` as the invocation, and your client config must set `cwd` to the project root so the tool manifest is found:

```json
{
  "MadQ.RoslynMcp": {
    "type": "stdio",
    "command": "dotnet",
    "args": ["tool", "run", "madq-roslynmcp"],
    "cwd": "/absolute/path/to/your/project"
  }
}
```

> Not all MCP clients support `cwd`. Global install (`-g`) is recommended for most users.

With `cwd` set, the project root is also the server's default workspace, so tool calls may omit `projectPath`. Client-specific examples below.

---

## Requirements

- Running the published binary or release zip does not require a .NET SDK on PATH
- Building from source requires the .NET 10 SDK pinned in `global.json` (`10.0.302` or a later `10.0` feature band)
- MSBuild on PATH (installed with .NET SDK or Visual Studio) for full project resolution

---

## GitHub Copilot (Visual Studio / VS Code / CLI)

Add to `.mcp.json` at your workspace root:

```json
{
  "servers": {
    "MadQ.RoslynMcp": {
      "type": "stdio",
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Global config alternative:** Add the same `"servers"` block to `~/.copilot/mcp-config.json` (`%USERPROFILE%\.copilot\mcp-config.json` on Windows) to make the server available across all projects.

**Restart:** Reload window or restart GitHub Copilot extension after editing `.mcp.json`.

---

## Claude Code

**Project config** — create `.mcp.json` in your project root:

```json
{
  "mcpServers": {
    "MadQ.RoslynMcp": {
      "type": "stdio",
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Global config** — add the same block to `~/.claude.json` (`%USERPROFILE%\.claude.json` on Windows) to make the server available across all projects. Note: do **not** put MCP config in `~/.claude/settings.json` — it is silently ignored there.

> **Note:** Project config (`.mcp.json`) takes precedence over global (`~/.claude.json`).

**Restart:** Restart the Claude Code session after editing either config file.

---

## Claude Desktop

Add to your Claude Desktop MCP settings file:

| Platform | Path |
|----------|------|
| **Windows** | `%APPDATA%\Claude\claude_desktop_config.json` |
| **macOS** | `~/Library/Application Support/Claude/claude_desktop_config.json` |
| **Linux** | `~/.config/Claude/claude_desktop_config.json` |

```json
{
  "mcpServers": {
    "MadQ.RoslynMcp": {
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Restart:** Quit and relaunch Claude Desktop.

---

## Cursor

**Option 1: Workspace config** (recommended)

Add to `.cursor/mcp.json` in your project root:

```json
{
  "mcpServers": {
    "MadQ.RoslynMcp": {
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Option 2: Global config**

1. Open Cursor Settings: **File → Preferences → Cursor Settings**
2. Navigate to **Tools & Integrations**
3. In **MCP Tools** section, select **New MCP Server**
4. Add the configuration to the `mcp.json` file that opens

> `${workspaceFolder}` auto-resolves to the current workspace directory.

**Restart:** Reload window (Cmd/Ctrl+Shift+P → "Developer: Reload Window").

---

## Windsurf

**Option 1: Workspace config** (recommended)

Add to `.windsurf/mcp_config.json` in your project root:

```json
{
  "mcpServers": {
    "MadQ.RoslynMcp": {
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Option 2: Global config**

1. Open Windsurf Settings: **File → Preferences → Windsurf Settings**
2. Select **Manage MCPs**
3. Select **View raw config** to edit `mcp_config.json`
4. Add the configuration

**Global config path:**
- **Windows**: `%USERPROFILE%\.codeium\windsurf\mcp_config.json`
- **macOS/Linux**: `~/.codeium/windsurf/mcp_config.json`

**Restart:** Reload window or restart Windsurf.

---

## Cline (VS Code)

**Option 1: Extension settings** (recommended)

1. Open VS Code Settings: **Settings → Extensions → Cline → MCP Servers**
2. Edit the JSON configuration directly
3. Add:

```json
{
  "MadQ.RoslynMcp": {
    "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
  }
}
```

**Option 2: Workspace config**

Add to `.vscode/mcp.json` or `.cline/mcp_settings.json` in your project root (exact filename depends on Cline version):

```json
{
  "mcpServers": {
    "MadQ.RoslynMcp": {
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Restart:** Reload VS Code window.

---

## Continue (VS Code / JetBrains)

Add to `.continue/config.json` in your project root:

```json
{
  "experimental": {
    "modelContextProtocolServers": [
      {
        "name": "MadQ.RoslynMcp",
        "transport": {
          "type": "stdio",
          "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
        }
      }
    ]
  }
}
```

**Restart:** Reload window or restart Continue extension.

---

## Roo Code (VS Code)

Roo Code uses VS Code's standard MCP configuration.

Add to `.vscode/mcp.json` in your project root:

```json
{
  "servers": {
    "MadQ.RoslynMcp": {
      "type": "stdio",
      "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
    }
  }
}
```

**Restart:** Reload VS Code window.

---

## Zed

Add to `~/.config/zed/settings.json`:

```json
{
  "context_servers": {
    "MadQ.RoslynMcp": {
      "settings": {
        "command": "/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe"
      }
    }
  }
}
```

**Config file location:**
- **macOS/Linux**: `~/.config/zed/settings.json`
- **Windows**: `%APPDATA%\Zed\settings.json`

**Restart:** Quit and relaunch Zed.

---

## Direct CLI Usage

Run RoslynMcp directly from the command line:

```bash
# Minimal — no preloading
/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe

# Preload a workspace for faster first tool call
/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe --preload /path/to/your/project

# Force a specific workspace mode
/absolute/path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe --workspace adhoc --preload /path/to/your/project
```

This starts the MCP server on stdio — useful for testing or custom integrations. See [CLI flags](#cli-flags) for all options.

---

## Troubleshooting

See **[Troubleshooting Guide](docs/guides/TROUBLESHOOTING.md)** for comprehensive solutions.

### Server fails to start

**Error:** `Could not execute because the specified command or file was not found.`

**Fix:** Verify `command` in your config points to the published `RoslynMcp.exe`. Use an absolute path. Ensure you've built or extracted the release first.

### MSBuild not found

**Cause:** MSBuildWorkspace requires MSBuild on PATH.

**Fix:** Install .NET SDK or Visual Studio — both include MSBuild. If the SDK is in a non-standard location, pass `--msbuild-path` (or set `ROSLYNMCP_MSBUILD_PATH` or `DOTNET_ROOT`). RoslynMcp automatically falls back to AdhocWorkspace (source-only) if MSBuild isn't available.

### No type resolution (AdhocWorkspace fallback)

**Symptom:** NuGet types (`List<T>`, `HttpClient`) not resolved.

**Cause:** No `.csproj` in the target directory.

**Fix:** Ensure `projectPath` points to a directory containing a `.csproj`. See [Workspace Modes Reference](docs/reference/WORKSPACE_MODES.md).

### MCP client doesn't see tools

**Checklist:**
1. Server process started (check client logs)
2. MCP session initialized — `tools/list` returns the full `roslyn_*` tool set
3. Config file is valid JSON and in the correct location for your client
4. Client restarted completely after editing config (not just "reload window" in some clients)

### Changes not detected

**Fix:** RoslynMcp auto-detects file changes via `FileSystemWatcher`. If diagnostics aren't updating, verify `projectPath` points to your source directory.

### Tools re-prompt for approval after renaming the server key

**Symptom:** Previously "always allowed" write/build/rename tools ask for permission again after you change the MCP server key (e.g. upgrading from the legacy `roslyn` key to `MadQ.RoslynMcp`).

**Cause:** MCP clients cache tool approvals keyed to the server name, so the old approvals no longer match.

**Fix:** Either re-approve ("always allow") on the next prompt, or tell your agent to migrate the stale approvals to the new server name. See [Troubleshooting Guide → Tools re-prompt for approval after renaming the MCP server key](docs/guides/TROUBLESHOOTING.md#tools-re-prompt-for-approval-after-renaming-the-mcp-server-key) for the full procedure (including a copy-paste instruction for your agent).

---

## Advanced Configuration

### CLI flags

```bash
RoslynMcp.exe [root] [options]
```

| Argument | Description |
|----------|-------------|
| `--root <path>`, or a bare `[root]` | The session's **default workspace**, used by any tool call that omits `projectPath`. A directory resolves to the one `.sln`/`.slnx` in it (pick among several with `"solution"` in `.madq_roslynmcp.json`), else the nearest solution above it, else its single `.csproj`; a `.sln`/`.slnx`/`.csproj` path is used as-is. Only for a root that was named (`--root`, a bare `[root]` or `ROSLYNMCP_ROOT`, never the working directory, a home directory or one above it), and only when nothing was found so far, the solutions up to four directory levels below it are looked for: one of them is the default workspace; several make the root a set of solutions, where a call lands in the solution above the file it names and a call that names nothing asks for a solution. Drive roots and system directories are rejected. Default: the server's working directory. When nothing qualifies, tool calls that omit `projectPath` fail with `missing_project_path`. |
| `-p`, `--preload <path>` | Pre-warm a workspace on startup. Repeat the flag to preload multiple projects. Preloading does not change the default workspace — use `--root` for that. |
| `--workspace` | Override workspace mode: `auto` (default), `sdk`, `vs`, `adhoc`. See [Workspace Modes Reference](docs/reference/WORKSPACE_MODES.md). |
| `--configuration <name>` | The MSBuild configuration every workspace is loaded, restored and built under (`Release`, `DebugRefs`). Default: none, which is MSBuild's own default, `Debug` in most projects. For a solution whose projects reference something else under another configuration (packages under one, projects under another): a workspace loaded under the default one then has the references of the wrong one. `roslyn_info` names what each workspace was loaded under (`workspaces[].loaded_under`). Applies to a workspace when it is loaded, so after a change, `roslyn_reload`. For a command on a whole solution (restore, build, clean) the solution file must declare the configuration too: a workspace loads each project on its own, so the load succeeds without, and the command then fails with MSB4126, which the answer explains. Ignored in `adhoc`. |
| `--property <Name=Value>` | An MSBuild global property for every load, restore, build, clean and evaluation, as `-p:Name=Value` is for `dotnet build`. Repeat the flag for several, twenty at most. `Configuration` and the target framework are not set this way (`--configuration`; a target framework is a tool's `targetFramework`), and a name is letters, digits, `_` and `-`, and a value may not hold `;`, `,`, `"`, `%`, `$(` or `@(` (MSBuild's command line splits a value at a comma as at a semicolon). The values are named in `roslyn_info` and in the log: no place for a secret. |
| `--ignore <name>` | An extra directory name the server stays out of when listing, resolving, and watching files. Repeat the flag for several. A bare directory name only — no paths or wildcards. `node_modules`, `.git`, `.vs`, and `packages` are always skipped. Also settable per project as `"ignore": ["name", …]` in `.madq_roslynmcp.json`, whose list also takes paths relative to the file (`a/b`, `a/*`, and `!a/b` as an exception). The `roslyn_ignore` tool lists the rules in effect, explains one directory, and adds or removes an entry of that file while a session runs. |
| `--log-path` | Override the log file base path. Pass an empty string to disable logging. |
| `--msbuild-path` | Override the MSBuild installation path used for workspace loading — a dotnet SDK directory or a Visual Studio `MSBuild\Current\Bin` directory. Honored in `auto`, `sdk`, and `vs` modes; ignored in `adhoc`, which skips MSBuild entirely. If the path is invalid, the server falls through to normal discovery. |
| `--vs-version` | Pin the Visual Studio version used to load legacy (.NET Framework) projects: `17`, `17.14`, or a vswhere range like `[17.0,18.0)`. Steers Roslyn's MSBuild BuildHost in every mode except `adhoc`; `--msbuild-path` still wins. Also settable per project as `vsVersion` in `.madq_roslynmcp.json`. See [Pinning the Visual Studio Version](docs/reference/WORKSPACE_MODES.md#pinning-the-visual-studio-version). |
| `--elicit` | On an ambiguous symbol match, ask the user to pick interactively (MCP elicitation) instead of returning a structured candidate list. Opt-in; requires client elicitation support. Default: off. |
| `--no-buildhost-pin` | Disable pinning Roslyn's out-of-process MSBuild BuildHost to the Visual Studio instance the server resolved. By default, when a VS instance is used, the server sets `VSINSTALLDIR`/`VSCMD_VER` so the BuildHost selects that same instance instead of the newest installed one (which may be an incompatible preview that crashes on load). Pass this flag to let the BuildHost pick on its own. |
| `--code-actions <on\|off>` | Roslyn's code refactorings and code fixes: the `roslyn_list_refactorings` / `roslyn_preview_refactoring` / `roslyn_apply_refactoring` tools and the fixers of `roslyn_preview_code_fix` other than the server's bundled ones. Default: on, unless a config file turns them off (`codeActions.enabled`). |
| `--trust-project-providers` | Let a committed `.madq_roslynmcp.json` load code-action provider assemblies by path. That is third-party code from a checkout, so it is off by default. Package entries need no trust: they resolve from the local NuGet cache only. |
| `-v`, `--version` | Print the server version and exit. |
| `-h`, `--help` | Show CLI help and exit. |

### Environment variables

Where a variable has an equivalent CLI flag, the **flag wins** — the full order is
`CLI arg > env var > project file > built-in default`, with the user config file (`ROSLYNMCP_USER_CONFIG`) between the project file and the default for the `codeActions` settings.

`%LOCALAPPDATA%\RoslynMcp` in the defaults below is the Windows path of the server's data directory. On Linux it is `~/.local/share/RoslynMcp` (`$XDG_DATA_HOME/RoslynMcp` when that variable is set), on macOS `~/Library/Application Support/RoslynMcp`.

| Variable | Default | Description |
|----------|---------|-------------|
| `ROSLYNMCP_ROOT` | *(server working directory)* | Same as `--root` (which, like a bare positional root, takes precedence) — the default workspace for tool calls that omit `projectPath`. |
| `ROSLYNMCP_WORKSPACE` | `auto` | Same as `--workspace` flag — `sdk`, `vs`, `adhoc`, or `auto` |
| `ROSLYNMCP_CONFIGURATION` | *(none)* | Same as `--configuration` (which takes precedence). |
| `ROSLYNMCP_PROPERTIES` | *(none)* | Same as `--property`, several separated by semicolons: `Flavor=blue;UseLocalRefs=true`. When `--property` is given, this list is not read at all. |
| `ROSLYNMCP_IGNORE` | *(none)* | Same as `--ignore` — extra directory names to skip, separated by commas or semicolons. Names only: paths and exceptions (`"ignore": ["Libs/*", "!Libs/Keep"]`) go in `.madq_roslynmcp.json`, whose list this replaces when set. |
| `ROSLYNMCP_LOG_PATH` | `%LOCALAPPDATA%\RoslynMcp\logs\roslynmcp.{pid}.log` | Log file base path. PID is always injected before the extension. Set to empty string to disable logging. |
| `ROSLYNMCP_BACKUP_PATH` | `%LOCALAPPDATA%\RoslynMcp\backups` | Backup store root for `roslyn_write_file` / `roslyn_local_history`. Set to empty to disable backups. |
| `ROSLYNMCP_HEARTBEAT_PATH` | `%LOCALAPPDATA%\RoslynMcp` | Directory of the heartbeat files each server writes and the [tool-use hook](#tool-use-hooks) reads, to stay silent in a session no server works for. Set it for the servers and the hook alike. |
| `ROSLYNMCP_LOG_MAX_AGE_DAYS` | `30` | Delete old per-PID log files after this many days. |
| `ROSLYNMCP_BACKUP_MAX_AGE_DAYS` | `90` | Delete old backup snapshots after this many days. |
| `ROSLYNMCP_BACKUP_ORPHAN_MAX_AGE_DAYS` | `7` | Delete a backup snapshot after this many days when the tree its file was in has been removed whole (a deleted checkout, a temporary directory): the file, its folder and its project are gone, and no folder above it holds a repository, a solution or a project. Nothing is left to restore it into. Everything else keeps the full retention: a file deleted from a project that still exists, a renamed project folder inside a repository, and anything on a drive or volume that may only be detached. Never more than `ROSLYNMCP_BACKUP_MAX_AGE_DAYS`. |
| `ROSLYNMCP_PRUNE_MIN_RUNS` | `3` | Minimum server starts before log/backup pruning runs. |
| `ROSLYNMCP_MAX_CACHED_WORKSPACES` | `5` | LRU workspace cache size. Increase for large multi-project workflows. |
| `ROSLYNMCP_MSBUILD_PATH` | *(auto-detected)* | Same as `--msbuild-path` (which takes precedence) — force a specific MSBuild installation path. |
| `ROSLYNMCP_VS_VERSION` | *(newest installed)* | Same as `--vs-version` (which takes precedence) — pin the Visual Studio version (`17`, `17.14`, or a vswhere range like `[17.0,18.0)`) used to load legacy .NET Framework projects. Also settable per project as `vsVersion` in `.madq_roslynmcp.json`. |
| `ROSLYNMCP_LOAD_TIMEOUT_SECONDS` | `300` | Timeout for MSBuild workspace loads. Values 1–9 clamp to 10; `0` or negative disables the timeout. |
| `ROSLYNMCP_DISABLE_PATH_CACHE` | `false` | Set to `true` to disable the path resolution cache (useful for debugging workspace issues). |
| `ROSLYNMCP_ELICIT` | `false` | Set to `true` to enable interactive elicitation on ambiguous symbol matches (same as `--elicit`). Not all MCP clients support elicitation; unsupported clients fall back to the structured candidate list. |
| `ROSLYNMCP_NO_BUILDHOST_PIN` | `false` | Set to `true` to disable pinning the MSBuild BuildHost to the resolved Visual Studio instance (same as `--no-buildhost-pin`). |
| `ROSLYNMCP_CODE_ACTIONS` | *(config files, else `on`)* | `on` or `off`, same as `--code-actions` (which takes precedence). Unset, `codeActions.enabled` in the project file, then the user file, decides. |
| `ROSLYNMCP_TRUST_PROJECT_PROVIDERS` | `false` | Set to `true` to enable `--trust-project-providers`. |
| `ROSLYNMCP_USER_CONFIG` | `%LOCALAPPDATA%\RoslynMcp\config.json` | The user config file: settings for every workspace, today a `codeActions` section like the project file's, which here may also set `trustProjectProviders`. |

A value that is not understood (`ROSLYNMCP_WORKSPACE=skd`, `ROSLYNMCP_DISABLE_PATH_CACHE=1`, a number that is no number) never stops the server: it falls back as described above, and the server's log says so at startup, one `Config — WARN:` line per value, with what was used instead.

**Ambiguous symbol handling.** By default, when a name in `roslyn_preview_rename` or `roslyn_change_signature` matches multiple symbols, the tool returns a structured `candidates` list and the agent retries with a `containingType` (or `filePath`+`line`) on its own — no interruption. Enabling `--elicit` (or `ROSLYNMCP_ELICIT=true`) instead prompts you to pick interactively via MCP elicitation, in clients that support it (Claude Code/Desktop do; many others don't and fall back to the candidate list). The `madq-roslynmcp setup` wizard offers this as an opt-in prompt; you can also add it by hand to the server entry's args: `"args": ["--elicit"]`. A committed project file can also enable it per repo — see the next section.

### Tool-use hooks

Agents reach for their built-in file tools out of habit, and for the shell. RoslynMcp ships a hook that answers a built-in read, search, listing or edit of a `.cs` file, or of a project or props file, with one line naming the `roslyn_*` tools for that operation. Only what the call works on counts (the file it reads or edits, the glob or file type a search is limited to), never the text being written. A shell command gets the same when it searches, reads, edits or lists a `.cs` file or a project or props file (`grep`, `cat`, `sed -i`, `find`, `Select-String`, …), and `dotnet build`, `restore` and `clean` get the build tools; where the command is plain, the hint carries the call that does the same. It never blocks a call and never decides a permission: the built-in tool or the command always runs.

| Client | Installed by | Where | When the agent sees the hint |
|---|---|---|---|
| Claude Code | `madq-roslynmcp setup` | `~/.claude/settings.json`, a `PreToolUse` hook | Before the built-in tool runs |
| Copilot CLI | `madq-roslynmcp setup-project` | `.github/hooks/roslynmcp.json` in the repository, a `postToolUse` hook; commit it | With the built-in tool's result, in time for the next call |

The two differ because the clients do. Claude Code lets a `PreToolUse` hook add context. Copilot CLI's `preToolUse` hook can only allow, deny or ask, so the hint goes out from `postToolUse`, where Copilot appends a hook's `additionalContext` to the tool's result.

**The Copilot CLI hook is experimental.** It is built from Copilot CLI's hook documentation and tested against events in the documented format, but it has not been run under Copilot CLI itself. If it stays silent there, please open an issue with the hook file and the Copilot CLI version.

The hook stays silent unless a RoslynMcp server is running for the directory the session works in: a server started on that directory, on one above it, or on one inside it. A server that belongs to another project does not count, so a session without RoslynMcp is not pointed at tools it does not have.

In Claude Code the first hint of each kind in a session is the full one, and the hints after it are a short line naming the tools. Every hint that names a deferred tool also says how to load it, since Claude Code usually defers an MCP server's tools until a `ToolSearch` loads them: with the key the server is configured under (found in `~/.claude.json`, for the project or the user, or in the project's `.mcp.json`; a server the project's settings disable does not count), it is the exact call, `ToolSearch("select:mcp__MadQ_RoslynMcp__roslyn_read_file,…")`. The hook remembers which sessions it has hinted in small files in `hook-sessions` in the server's [data directory](#environment-variables) (beside the heartbeats, so `ROSLYNMCP_HEARTBEAT_PATH` moves them too), deleted after a day.

Independent of the hook, the server sends its clients instructions when a session starts: which `roslyn_*` tools take the place of reading, searching and editing a C# file. A client puts them in the agent's context even while the tools themselves are deferred.

**Upgrading from a version before this one (Copilot CLI):** run `madq-roslynmcp setup-project` again in the repository and commit the result. Earlier versions wrote the hook to `.github/roslynmcp.json`, which Copilot CLI does not read, and registered it for `preToolUse`. The command writes `.github/hooks/roslynmcp.json` and takes the hook out of the old file, deleting that file when the hook was all it held.

**Upgrading from a version before this one (Claude Code):** run `madq-roslynmcp setup` again. Earlier versions started the hook for the built-in file tools only; the new entry adds the shell tools (`Bash`, `PowerShell`) and keeps the hook's command as it is.

`madq-roslynmcp hook --log` writes one `HOOK` entry per call to the server log, for finding out why a hint did or did not appear, and how well the hints work. Its `detail` is the outcome (`pass-through`, `allow + guidance`, …) and, where they apply: `kind:` the hint's kind (`read`, `search`, `edit`, `list`, `build`, …) with `call` when a filled-in call came with it; `programs:` the programs of a shell command; `unknown:` those of them the hook does not know that were given a C# or project file, which are the commands it has no hint for yet; `session:` the client's session id and `server:` the process id of each server the hint was for, whose log has the calls that followed. `kind:` and `server:` are there only when a hint was given. A program is named only when it is a plain word (letters, digits, `-`, `_`; no dot, no path) standing where a command does; anything else is `(other)`. That keeps file names, paths and quoted text out, but the hook reads a command line loosely and this is no proof that no word of a command is ever taken for a program: do not turn `--log` on where a command's words must not be written down.

### Tools loaded from the start (Claude Code)

Claude Code defers MCP tools: an agent sees their names, and has to load a tool with `ToolSearch` before it can call it, while its built-in Read, Grep and Edit are always there. The server asks Claude Code to load six tools from the start instead, the first reads, searches and edits: `roslyn_read_file`, `roslyn_get_file_outline`, `roslyn_get_member_body`, `roslyn_search_files`, `roslyn_replace_in_file` and `roslyn_multi_edit`. Their definitions take about 9,000 tokens of context in every session that has the server. The other tools stay deferred, and the hook and the skill name them when they are needed. Other clients ignore the request.

To keep every tool deferred, set `"alwaysLoad": false` on the server's entry in your MCP configuration (Claude Code v2.1.287 or later):

```json
{ "mcpServers": { "MadQ.RoslynMcp": { "command": "madq-roslynmcp", "alwaysLoad": false } } }
```

### A skill for Claude Code

Claude Code loads most MCP tools by name only: an agent sees `roslyn_replace_in_code` in a list, and reads its description only after loading it. The server's instructions and the hook above name the tool for one operation. What spans several tools (which edit tool for which change, preview and apply, how to check an edit) is in a skill:

```bash
madq-roslynmcp setup-project   # answer y to "Write the skill…"
```

It writes `.claude/skills/roslynmcp/SKILL.md` in the repository. Commit it, and every Claude Code session in the repository lists the skill's one-line description and loads the page when it starts on C# or project files. A few points:

- **Per project, and asked for.** Enter at the prompt is no. There is no user-level skill: it would name the tools in sessions that have no RoslynMcp server.
- **Kept current.** A later `setup-project` replaces a file it wrote with that version's text, without asking. The last line of the file holds a revision and a hash of the text above it, which is how the command knows the file is still its own. A file written by a later version than the one installed is left as it is, so contributors on different versions do not rewrite it in turn.
- **Yours once edited.** A file edited by hand is never overwritten; the command says so. Delete it and rerun to get the shipped text back.
- **Where `.claude/` is ignored by git**, the file stays local to the checkout. To share it, the ignore rule has to let git into the directory: a negation below an ignored directory does nothing, so replace `.claude/` in `.gitignore` with `.claude/*` followed by `!.claude/skills/`.

### Project-local server settings

`madq-roslynmcp setup-project` can additionally write a committable `.madq_roslynmcp.json` at the repo root, so a team shares server preferences per project instead of every contributor hand-setting them in their global agent config:

```json
{
  "version": 1,
  "elicit": true,
  "workspace": "sdk"
}
```

- **Honored keys:** `elicit` (boolean), `workspace` (`"sdk"`, `"vs"`, or `"adhoc"`), `vsVersion` (see `--vs-version`), `configuration` (see `--configuration`) and `properties` (an object of MSBuild property names and values, see `--property`; the list of the command line or the environment replaces it whole), `solution` — the file name of one `.sln`/`.slnx` beside the config file, selecting the default workspace when that directory holds several (a path with any directory component is ignored), `ignore` (directory names and paths; see `--ignore`), and `codeActions` (see `--code-actions`). Unknown keys are ignored.
- **Discovery:** the server finds the file by walking up from each tool call's resolved `projectPath` — no reliance on the server's working directory. The file is read again when it changes, so an edit takes effect without a restart; a loaded workspace keeps the mode it was loaded in, and the default workspace the solution it settled on, until `roslyn_reload`.
- **Precedence:** an explicit setting always wins over the committed file — CLI arg > env var > project file > built-in default. Note that `--elicit` written into an agent's global MCP config by `madq-roslynmcp setup` is a CLI arg and therefore overrides this file.
- **Security:** the file is committed and potentially untrusted, so machine-specific settings (`--log-path`, `--msbuild-path`, backup paths) and `--preload` are never read from it.

### Multi-project workspaces

Every `roslyn_*` tool takes a `projectPath` parameter (a `.csproj`, `.sln`/`.slnx`, directory, or source file), enabling multi-project workflows without restarting the server. Where it is optional and omitted, the default workspace from `--root` is used; file-based tools then pick the project in that solution that contains the file, and build/clean/restore target the whole solution.

RoslynMcp can analyze multiple projects if they're part of a `.sln` file or linked via `<ProjectReference>`. Point `--root` (or `--preload`, for pre-warming) at the solution directory or primary project directory.

**See [Workspace Modes Reference](docs/reference/WORKSPACE_MODES.md) for details on MSBuildWorkspace vs AdhocWorkspace.**

### Custom compilation options

RoslynMcp uses project-defined settings when using MSBuildWorkspace. In AdhocWorkspace mode, defaults to C# preview with `DEBUG` defined.

**See [Workspace Modes Reference](docs/reference/WORKSPACE_MODES.md) for mode details and tradeoffs.**

### Performance tuning

For large codebases (>100K LOC), consider:
- Using MSBuildWorkspace (incremental compilation)
- Excluding test projects if not needed
- Pointing to a specific subdirectory instead of solution root

---

## Next Steps

- **Tell your agent to use RoslynMcp** — agents default to file reads and grep. Add a few lines to your `CLAUDE.md`, `AGENTS.md`, or `.github/copilot-instructions.md`. See [Agent Instructions](README.md#agent-instructions) in README.md for ready-to-paste snippets, or [docs/AGENT-INSTRUCTIONS.md](docs/AGENT-INSTRUCTIONS.md) for the full version.
- Try the [tool catalog](README.md#tool-catalog) to see what RoslynMcp can do
- Read the [Workspace Modes Reference](docs/reference/WORKSPACE_MODES.md) for MSBuildWorkspace vs AdhocWorkspace details
- Review the [refactoring tools](README.md#refactoring) for semantic rename and signature change

---

## Support

- **Documentation:** [README.md](README.md), [AGENTS.md](AGENTS.md)
- **Issues:** [GitHub Issues](https://github.com/MadQ/RoslynMcp/issues)
- **Contributing:** [CONTRIBUTING.md](CONTRIBUTING.md)
