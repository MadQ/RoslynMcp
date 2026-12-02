# Troubleshooting Guide

Common issues and solutions when setting up and using RoslynMcp.

---

## Installation & Setup Issues

### "Command not found: dotnet"

**Symptom:** MCP client reports `dotnet` command not found when starting RoslynMcp.

**Cause:** .NET SDK not installed or not on PATH.

**Solution:**
1. Install .NET SDK from [dotnet.microsoft.com/download](https://dotnet.microsoft.com/download)
2. Verify installation: `dotnet --version`
3. Restart your terminal/IDE after installation
4. Ensure .NET SDK bin directory is on your PATH

---

### "Could not execute because the specified command or file was not found"

**Symptom:** MCP client fails to start RoslynMcp.

**Cause:** The `command` path in your MCP configuration is incorrect or points to a non-existent file.

**Solution:**
1. Verify the path to `RoslynMcp.exe` is **absolute** (not relative)
2. Check the file exists at that location
3. Ensure you've published RoslynMcp first:
   ```bash
   dotnet publish src/RoslynMcp/RoslynMcp.csproj -c Release -f net10.0 -o ./publish/net10.0
   ```
4. Update your `.mcp.json` with the correct path

**Example (Windows):**
```json
{
  "command": "J:/Projects/RoslynMcp/publish/net10.0/RoslynMcp.exe"
}
```

---

### MCP server not appearing in client

**Symptom:** RoslynMcp tools don't appear in your MCP client's tool list.

**Cause:** Configuration file not in the correct location or invalid JSON.

**Solution:**
1. **Verify config file location:**
   - GitHub Copilot: `.mcp.json` in workspace root
   - Claude Desktop: `%APPDATA%\Claude\claude_desktop_config.json` (Windows) or `~/Library/Application Support/Claude/claude_desktop_config.json` (macOS)
   - See [INSTALLATION.md](../../INSTALLATION.md) for other clients

2. **Validate JSON syntax:**
   - No trailing commas
   - Proper quotes (double quotes `"`, not single `'`)
   - Use a JSON validator if unsure

3. **Restart client completely:**
   - Don't just reload window — fully quit and relaunch
   - Some clients require this to pick up config changes

4. **Check client logs:**
   - Look for error messages about MCP server startup
   - Check stderr output for RoslynMcp-specific errors

---

### MCP client doesn't see tools

**Symptom:** Server starts but `tools/list` returns empty or fails.

**Checklist:**
1. ✅ Server process started successfully (check client logs)
2. ✅ MCP session initialized (`initialize` request succeeded)
3. ✅ `projectPath` values are correct — or, where omitted, the server has a default workspace (`--root`)
4. ✅ RoslynMcp is built/published correctly

**Verification:**
```bash
# Test server manually
/path/to/RoslynMcp.exe .
# Should start and wait for input (stdio mode)
# Press Ctrl+C to exit
```

---

### Tools re-prompt for approval after renaming the MCP server key

**Symptom:** Roslyn tools that were previously "always allowed" (write/build/rename tools such as `roslyn_write_file`, `roslyn_replace_in_code`, `roslyn_build_project`, `roslyn_apply_rename`) suddenly ask for permission again. This commonly happens after **renaming your MCP server key** — for example, upgrading from the legacy `roslyn` / `RoslynMcp` identity to `MadQ.RoslynMcp`, or otherwise changing the key in your `.mcp.json` / `mcp-config.json`.

**Cause:** MCP clients cache tool approvals **keyed to the server name**. When the key changes, the old approvals no longer match the new server, so every previously-trusted tool prompts again. Read-only Roslyn tools (`roslyn_search_files`, `roslyn_read_file`, `roslyn_get_member_body`, …) auto-approve and are unaffected — only mutating tools (write / build / rename / restore) are re-gated.

For **GitHub Copilot CLI**, approvals live in `~/.copilot/permissions-config.json` (`%USERPROFILE%\.copilot\permissions-config.json` on Windows), under `locations.<repo-path>.tool_approvals` as entries shaped like:

```json
{ "kind": "mcp", "serverName": "roslyn", "toolName": "roslyn_write_file" }
```

After the rename, `"serverName": "roslyn"` no longer matches the live server (`MadQ.RoslynMcp`).

**Fix — pick one:**

1. **Re-approve on next prompt (simplest).** The first time each tool prompts, choose "always allow". The client persists the new approval under the new server name automatically. A handful of prompts and you're done.

2. **Ask your agent to migrate the approvals for you.** Because this is a mechanical find-and-mirror, you can just tell your coding agent:

   > "Update my GitHub Copilot CLI permissions file (`~/.copilot/permissions-config.json`) for this repo: for every MCP tool approval keyed to the old server name (`roslyn`), add a matching approval with the new server name (`MadQ.RoslynMcp`) and the same `toolName`. Back the file up first, keep the JSON valid, then have me restart the CLI so the changes lock in."

   Only the write/build/rename/restore tools need mirroring; the read-only tools don't appear in the file at all.

> ⚠️ **Restart after manual edits.** The running CLI holds the permissions file in memory and may overwrite it when you approve something new. After editing `permissions-config.json` by hand (or via your agent), restart the CLI (`/restart`) so it reloads the file — otherwise your additions can be clobbered.

Other MCP clients (Claude Desktop, Cursor, etc.) keep their own approval stores keyed by server name; the same principle applies — either re-approve, or update that client's approval cache to the new key.

---

## Workspace & Type Resolution Issues

### Hundreds of "missing assembly reference" errors, but the project builds fine

**Symptom:** `roslyn_get_diagnostics` reports a flood of `CS0246` / `CS0234` / `CS0103`
("The type or namespace name 'X' could not be found") across files you never touched, while
`dotnet build` succeeds.

**Cause:** the workspace loaded with **zero metadata references**. An MSBuild design-time build
that runs while another process holds one of the files it needs — typically your own editor or
agent writing a source file or the `.csproj` — can fail and silently yield projects with no
references at all. Every symbol query over that workspace is then wrong-but-plausible rather than
failing outright. Nothing is wrong with your code, and a real build will succeed. Inside the
server, workspace loads and `dotnet` builds, cleans and restores run one at a time, so it no
longer collides with itself; the other side of a collision is now outside it — an editor, another
server instance, or a build started from a terminal.

**Confirm it:**

```
roslyn_check_drift  →  "workspace_healthy": false,
                       "projects_without_references": ["YourProject"]
```

`roslyn_get_diagnostics` also sets `possible_workspace_load_issue: true` and returns
`load_warnings` explaining the failed load.

**Fix:** `roslyn_reload` to load the workspace afresh. The server retries a dropped-reference load
once automatically and will refuse to replace a healthy workspace with a reference-less one, so
this state is usually transient — it most often appears on the *first* load of a session.

> `roslyn_build_project` is the right tool to confirm the code itself is fine: it detects this
> state and runs a real `dotnet build` rather than short-circuiting on the same Roslyn compilation.
> Older versions did short-circuit and would simply repeat the phantom errors — pass
> `forceBuild: true` there.

`last_unhealthy_load` on `roslyn_check_drift` is retained after recovery, so you can still tell
whether an episode happened earlier in the session.

### A project that was never restored

**Symptom:** the same flood of `CS0246` / `CS0234` as above, in a project that has never been
restored (a fresh clone, say), and `roslyn_check_drift` reports
`"projects_not_restored": ["YourProject"]`. The first answer after the load says so too, and
`roslyn_info` lists the project under `workspaces[].projects_not_restored`.

**Cause:** design-time builds run in Roslyn's BuildHost, on the MSBuild of whatever SDK the
project's directory resolves: the nearest `global.json`, else the newest SDK installed. Not the
server's. Without `obj\project.assets.json`, a newer SDK's design-time build (11.0.100-rc.3 was
seen) resolves no references at all, and a 10.0 SDK's the framework's but none of the packages'.
Neither reports a failure. A project counts as not restored when it has no assets file and either
no references or a `PackageReference` or `GlobalPackageReference` (in the project file, the
`Directory.Build.props` / `.targets` / `Directory.Packages.props` above it, or what those import). A
project with only the framework's references loads the same restored or not, and is not reported.
The files are read as text, and only where the server may read files: the workspace root, the
directory of each loaded project (also one outside the root), and the nearest
`Directory.Build.props` / `.targets` / `Directory.Packages.props` above each project. A file those
import from anywhere else is not read, and a package declared only there is not seen; such a
project is reported only when it has no references at all. A legacy (non-SDK) project counts by
its own file only, since a shared props file often adds packages for SDK projects alone.

**Fix:** `roslyn_restore_packages`. It restores the projects and reloads the workspace. A reload
or `roslyn_reload` alone repeats the same load. A `global.json` that pins an older SDK also avoids
it, but a restore is the fix.

### A restore that lacks packages the project declares

**Symptom:** a flood of `CS0246` / `CS0234` for the namespaces of some packages, in projects that
were restored, while `roslyn_check_drift` reports a healthy workspace. The hint of
`roslyn_get_diagnostics` names the projects and the packages ("the restore lacks packages the
project files declare, on App (Contoso.Client)"), and the errors are counted in `errors_from_load`
instead of listed.

**Cause:** the projects were restored without those packages: under another configuration than
the one the workspace loads in (a `PackageReference` under `'$(Configuration)' != 'LocalRefs'`,
restored with `-p:Configuration=LocalRefs`), or before the packages were added. Each project has
an assets file and every reference it lists, so nothing about the load is wrong; the assets file
is. The server reads the declared packages off the project files' text and counts only what the
text settles: a package under no condition, under a plain `==` on a target framework the project
was restored for, or under a plain comparison of the configuration, which it judges for the
session's configuration (`Debug` when none is set).
A package under any other condition, in a file behind a conditional import, or removed again by a
`Remove` is not claimed, and the diagnostics are then listed whole.

**Fix:** decide which configuration the session is to work under. For the default one,
`roslyn_restore_packages` restores under it and reloads the workspace. For the other one, tell
the server: `--configuration LocalRefs` on its command line, `ROSLYNMCP_CONFIGURATION`, or
`"configuration": "LocalRefs"` in `.madq_roslynmcp.json`, and then `roslyn_reload`. Every load,
restore and build is then made under it, `roslyn_info` names it for each workspace
(`loaded_under`), and the server judges a package's configuration condition for it. A property
the projects switch on instead (`-p:UseLocalRefs=true`) is `--property UseLocalRefs=true`, or
`"properties"` in the config file. To see the counted errors of one file, pass `filePath`. If the claim is wrong for
your project, `roslyn_build_project` with `forceBuild: true` runs the build all the same.

If a restore, build or clean then fails with `MSB4126` ("The specified solution configuration …
is invalid"), the solution file does not declare that pair of configuration and platform: the
projects do, which is enough for the load. The answer names what the session sets (the
configuration, and a `Platform` property when there is one). Add the pair to the solution file,
or pass a project file as `projectPath`.

### A type from a package is "not found", but the project builds fine

**Symptom:** a tool answers "not found" for a type of a NuGet package, or `roslyn_get_diagnostics`
reports `CS0246` / `CS0234` for the namespaces of one or a few packages only, while `dotnet build`
succeeds.

**Cause:** the project loaded with **only part of its package references**. It has its framework
references and most of its packages, so it is not the state above, but the design-time build
handed on fewer assemblies than the restore lists. The server compares each project's references
with the compile-time assemblies in `obj\project.assets.json` after every load.

**Confirm it:**

```
roslyn_check_drift  →  "workspace_healthy": false,
                       "projects_with_missing_references": [
                         { "project": "YourProject", "missing_count": 2, "expected_count": 57,
                           "missing": ["Some.Package.dll", "Other.Package.dll"] } ]
```

**Fix:** usually none is needed: the server loads such a project once more by itself, and does not
replace a workspace that had all its references with one that does not. `roslyn_reload` loads
it afresh when it does not recover. When the hint says the packages are no longer in the package cache,
`roslyn_restore_packages` is the fix.

A project is also reported when its own build takes a package's assembly out of the references on
purpose (a target that removes `Reference` items): the restore still lists the assembly. The
finding is then true, and it is not free. The workspace counts as unhealthy for as long as the
project is loaded: the first load runs twice, `roslyn_build_project` runs a real build without
its quick Roslyn check, and the hints of `roslyn_get_diagnostics` and of "not found" answers name
the missing assembly. When the removal appears while the server runs (a branch switch), reloads
are held back for about a minute before the new state is taken. There is no setting that excludes
a project from the comparison; open an issue if a project of yours is one.

### Hundreds of nullable warnings (CS8632), but the project enables `Nullable`

**Symptom:** `roslyn_get_diagnostics` reports a flood of `CS8632` ("The annotation for nullable
reference types should only be used in code within a '#nullable' annotations context") in a
project whose `.csproj` sets `<Nullable>enable</Nullable>`, and `roslyn_get_project_info` shows
`nullable: "Unknown"` with the failure in `load_warnings` (it does not answer from options that
may be defaults; versions before 0.9.0 showed `nullable: "Disable"`).

**Cause:** the same contention as above, hitting a later step. The design-time build could not
write a file under `obj\` — `load_warnings` reads like `Msbuild failed when processing the file
'…\YourProject.csproj' with message: Could not write lines to file "obj\…\YourProject.AssemblyInfoInputs.cache"`
— and the project kept its references but lost its compilation options, which fell back to
defaults. Other options the project sets (`LangVersion`, `AllowUnsafeBlocks`, …) can be affected too.

**Confirm it:**

```
roslyn_check_drift  →  "workspace_healthy": false,
                       "projects_with_load_failures": ["YourProject"]
```

**Fix:** as above. The server handles it like a dropped-reference load: it retries, keeps a
healthy workspace rather than replace it with this one, and `roslyn_build_project` runs a real
build. When the failure is not contention but the project itself — an edit that broke an
`<Import>`, say — reloads stop being discarded after four in a row, and the workspace reports
itself unhealthy until the project is fixed (it retries every 30 s for about three more minutes,
in case the cause was contention after all). Only the projects built from the failing one are
affected: the diagnostics of an unrelated project in the same solution are not called phantom.

A **warning** of the design-time build reads the same in `load_warnings` (`Msbuild failed when
processing the file '…' with message: Detected package version outside of dependency constraint: …`
for NuGet's NU1608, say): Roslyn reports warnings in the words of a failure. Such a project is not
in `projects_with_load_failures` when its options show that the compiler step ran (`Deterministic`
on, the SDK's default, or a nullable context), and the message is only information. A project with
neither is counted as failed, since its options cannot be told from defaults.

### "MSBuild not found"

**Symptom:** Error message about MSBuild not being available.

**Actual source messages:**
- `MSBuild not found. Install .NET SDK or Visual Studio Build Tools. If installed in a non-standard location, pass --msbuild-path (or set ROSLYNMCP_MSBUILD_PATH or DOTNET_ROOT).`
- `Visual Studio MSBuild not found. Install Visual Studio or Build Tools, or pass --msbuild-path (or set ROSLYNMCP_MSBUILD_PATH) to a VS MSBuild\Current\Bin directory.`

**Cause:** RoslynMcp could not resolve an MSBuild instance for the selected workspace mode.

**Solution:**
1. **Install MSBuild support** via one of:
   - .NET SDK (includes MSBuild) — recommended
   - Visual Studio or Build Tools

2. **Or point RoslynMcp at your install directly.** The CLI flag takes precedence over the env var:

   ```bash
   # Highest precedence — a dotnet SDK dir, or a VS MSBuild\Current\Bin dir
   RoslynMcp.exe --msbuild-path "C:\Program Files\dotnet\sdk\<sdk-version>"
   RoslynMcp.exe --workspace vs --msbuild-path "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin"
   ```

   ```bash
   # Windows — env var equivalents
   set DOTNET_ROOT=C:\Program Files\dotnet
   set ROSLYNMCP_MSBUILD_PATH=C:\Program Files\dotnet\sdk\<sdk-version>

   # macOS/Linux
   export DOTNET_ROOT=/usr/local/share/dotnet
   ```

   The override is honored in `auto`, `sdk`, and `vs` modes. In `adhoc` it is ignored — that mode
   skips MSBuild entirely. An invalid path is not fatal: the server logs it and falls through to
   normal discovery for the selected mode.

3. **Choose the right mode explicitly:**
   - `--workspace sdk` for modern SDK-style projects
   - `--workspace vs` for Windows + Visual Studio MSBuild
   - `--workspace adhoc` only if you intentionally want reduced semantics

> RoslynMcp does **not** auto-fallback from a failed MSBuild initialization into a full MSBuildWorkspace equivalent. If you want source-only behavior, force `adhoc`.

---

### Non-SDK .NET Framework project fails with `XMakeElements` type-initializer error

**Symptom:** Loading a legacy (non-SDK) .NET Framework `.csproj` fails with:

```
Failed to load MSBuildWorkspace ... System.TypeInitializationException:
The type initializer for 'Microsoft.Build.Shared.XMakeElements' threw an exception.
```

The server log shows Roslyn's out-of-process BuildHost registered a **different** (usually newer)
MSBuild than the one the server resolved, e.g.:

```
info: Registered MSBuild 18.9.x instance at <some other VS install>\MSBuild\Current\Bin
```

**Cause:** These projects load via Roslyn's out-of-process **.NET Framework BuildHost**, which runs
its own MSBuild discovery and selects the **highest-versioned** Visual Studio install on the machine —
**including prereleases** — regardless of the instance RoslynMcp resolved. If that newest instance is
an incompatible/preview MSBuild, its assemblies crash when loaded in-process and the whole load fails.

**Solution:** By default RoslynMcp now **pins the BuildHost** to the VS instance it resolved (it sets
`VSINSTALLDIR`/`VSCMD_VER` so the BuildHost selects that instance instead of the newest one). If the
server still picks the wrong instance, force the one you want and keep the pin enabled:

```bash
RoslynMcp.exe --workspace vs --msbuild-path "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin"
```

To opt out of pinning entirely (let the BuildHost choose on its own), pass `--no-buildhost-pin`
(or set `ROSLYNMCP_NO_BUILDHOST_PIN=true`).

**Newest install is the broken one (e.g. VS 2026 / 18.x):** the pin above cannot help on its own —
`vswhere -latest` and the BuildHost agree on "newest", so the server pins the BuildHost to the very
instance that crashes (the log then shows `Registered MSBuild 9999.0 instance at <newest VS>`). Pin
the Visual Studio **version** instead. A version is portable across machines, so it can also be
committed per project:

```bash
RoslynMcp.exe --workspace vs --vs-version 17     # CLI
$env:ROSLYNMCP_VS_VERSION = "17"                 # env var
```

```json
// .madq_roslynmcp.json at the repo root (written by `madq-roslynmcp setup-project`)
{ "version": 1, "workspace": "vs", "vsVersion": "17" }
```

Accepts `17`, `17.14`, or a vswhere range like `[17.0,18.0)`. The version pin also works in
`auto`/`sdk` mode, where it steers only the BuildHost. See
[Pinning the Visual Studio Version](../reference/WORKSPACE_MODES.md#pinning-the-visual-studio-version).

---

### No type resolution (AdhocWorkspace fallback)

**Symptom:** NuGet types like `List<T>`, `HttpClient`, etc. don't resolve correctly.

**Cause:** Your `projectPath` resolved to a directory with no `.csproj`, or you explicitly selected `--workspace adhoc`, so RoslynMcp used AdhocWorkspace (source-only mode).

**Solution:**
1. **Ensure .csproj exists:**
   - Check your target directory contains a `.csproj` file
   - RoslynMcp needs the project file for full NuGet resolution

2. **Point to correct directory:** pass a `projectPath` naming the `.csproj` (or its directory), or set the server's default workspace:
   ```json
   {
     "args": ["--root", "src/MyApp"]  // Directory containing .csproj, or a solution directory
   }
   ```

3. **Restore NuGet packages:**
   ```bash
   dotnet restore src/MyApp/MyApp.csproj
   # OR use the tool:
   roslyn_restore_packages --projectPath src/MyApp
   ```

**See also:** [Workspace Modes Reference](../reference/WORKSPACE_MODES.md) for details on MSBuildWorkspace vs AdhocWorkspace.

---

### "Could not find project file"

**Symptom:** One of these path-resolution errors:
- `missing_project_path`
- `No .csproj file found in or above: ...`
- `Multiple .csproj files found in ...`
- `Invalid project path '...': ...`

**Cause:** `projectPath` is missing, ambiguous, or points at the wrong place.

**Solution:**
1. **`missing_project_path` on a call that omitted `projectPath`** means the server has no default workspace — its root (`--root`, `ROSLYNMCP_ROOT`, or its working directory) holds no solution or project, holds several solutions, or is a drive root/system directory. The error message says which. Pass `projectPath`, or start the server with `--root <repo dir>`; with several solutions, pin one with `"solution": "Foo.slnx"` in `.madq_roslynmcp.json`
   - **`root_needs_solution`** is the answer where the root holds several solutions below it and none itself (a directory of repositories, named with `--root`). The root is no workspace: pass one of `found_solutions` as `projectPath`, or name a file, and the call lands in the solution above that file. Listing, text search and reading files work on the whole root without one
   - **`symbol_not_in_loaded_solutions`** and **`symbol_in_shared_project`** come from the same kind of root, for a call that names only a symbol. The first: no loaded solution declares it; `found_solutions` are the ones not loaded whose source mentions the name. The second: the symbol's project is part of several loaded solutions, and the answer differs between them. Either way, pass one of `found_solutions` as `projectPath`, or name a file. For the second, the reference, caller and implementation searches also take `allSolutions: true`, which searches every solution that holds the project in one call
2. **Prefer the `.csproj` (or `.sln`/`.slnx`) path directly** when you have one
3. **If you pass a source file path,** RoslynMcp walks upward looking for exactly one `.csproj`
4. **If you pass a directory,** RoslynMcp checks that directory for `.csproj`; no match means AdhocWorkspace
5. **Check directory structure:**
   ```bash
   ls src/MyApp/MyApp.csproj  # Should exist
   ```

---

### Stale compilation after file changes

**Symptom:** Changes to `.cs` files don't reflect in tool results.

**Cause:** FileSystemWatcher may miss rapid changes or be disabled.

**Solution:**
1. **Wait a moment** — tools automatically rebuild on next call
2. **Call any tool again** — forces recompilation
3. **Call `roslyn_check_drift`** — it compares the files on disk with the workspace and says whether a reload is pending; `roslyn_reload` unloads every workspace so the next call loads it afresh
4. **Check file watcher** — ensure no antivirus/security software blocking file system events

---

## Build & Diagnostic Issues

### NETSDK1209 warnings in output

**Symptom:** Warning about Visual Studio not supporting target .NET version.

**Example:**
```
NETSDK1209: The current Visual Studio version does not support targeting .NET 11
```

**Impact:** None — these are informational warnings only.

**Solution:**
- These warnings are automatically filtered from `roslyn_build_project` output
- No action needed — your build still works

---

### Changes not detected

**Symptom:** File changes don't trigger recompilation, diagnostics are stale.

**Cause:** File watcher disabled or not monitoring the correct directory.

**Solution:**
1. **Verify target directory:**
   - Check the `projectPath` you passed to the tool
   - Prefer the `.csproj` path directly to avoid ambiguity

2. **Manually invalidate:**
   - Make a trivial edit and save
   - Call any RoslynMcp tool — forces recompilation
   - Or call `roslyn_reload`, which unloads every workspace so the next call loads it from disk

3. **Check FileSystemWatcher:**
   - Antivirus software may block file system events
   - Large directory trees (>10K files) may exceed watcher limits
   - `roslyn_check_drift` lists `unwatched_roots` and `degraded_roots`, the directories whose watcher could not start or lost part of its watches (see [Linux: edits made outside the server are not noticed](#linux-edits-made-outside-the-server-are-not-noticed-file-watching-is-off))

---

## Performance Issues

### Slow startup (>5 seconds)

**Symptom:** RoslynMcp takes a long time to start.

**Cause:** Large project with many NuGet dependencies.

**Solution:**
1. **Use MSBuildWorkspace** — caching makes subsequent calls instant
2. **Restore packages first:**
   ```bash
   dotnet restore src/MyApp/MyApp.csproj
   ```
3. **Point to subdirectory** — if you only need one project, pass its `.csproj` as `projectPath`, or make it the default workspace:
   ```json
   {
     "args": ["--root", "src/MyApp/MyApp.csproj"]  // Not the solution directory
   }
   ```

---

### High memory usage (>1 GB)

**Symptom:** RoslynMcp process consumes excessive memory.

**Cause:** Large solution with multiple projects loaded.

**Solution:**
1. **Target specific project** — don't load entire solution if unnecessary
2. **Use `projectPath` parameter** — prefer the exact `.csproj` you want to inspect
3. **Call `roslyn_reload`** — unloads every workspace the server holds; each loads again at its next use
4. **Keep fewer workspaces** — `ROSLYNMCP_MAX_CACHED_WORKSPACES` (default 5) caps how many the server holds at once
5. **Restart RoslynMcp** — starts with nothing loaded

**Expected memory usage:** highly project-dependent; multi-project MSBuild workspaces use
more memory than small Adhoc workspaces.

---

## Tool-Specific Issues

### `roslyn_build_project` stops after Roslyn errors

**Symptom:** Build tool reports:
`Roslyn reported errors — fix these first, then call roslyn_build_project again.`

**Cause:** Roslyn diagnostics detected errors, so MSBuild was skipped (fast path).

**Solution:**
1. **Fix Roslyn errors first** — use `roslyn_get_diagnostics` to see what's wrong
2. **Only use `forceBuild: true`** if you suspect an MSBuild-specific issue (restore, `.targets`, source generator crash):
   ```javascript
   roslyn_build_project({ forceBuild: true })
   ```

---

### `roslyn_preview_rename` shows no changes

**Symptom:** Rename preview returns empty diff.

**Cause:** Symbol not found or name unchanged.

**Solution:**
1. **Check symbol exists** — use `roslyn_find_references` first
2. **Verify symbol name** — case-sensitive, must match exactly
3. **Specify containing type** if ambiguous:
   ```javascript
   roslyn_preview_rename({
     symbolName: "DoWork",
     newName: "Execute",
     containingType: "MyService"
   })
   ```

---

### `roslyn_replace_in_code` fails with syntax error

**Symptom:** Semantic replacement fails with "invalid syntax" error.

**Cause:** Replacement text doesn't produce valid C# syntax.

**Solution:**
1. **Read the parser's message** — the error quotes it with the line in the replacement text (`line 3: ; expected (CS1002)`)
2. **Use `roslyn_replace_in_file`** instead if you need literal text replacement; on a C# file it checks the syntax of the result too
3. **Check node kind** — ensure you're matching the right syntax node type

---

## Platform-Specific Issues

### Windows: "Access denied" errors

**Symptom:** RoslynMcp can't access certain directories.

**Cause:** Insufficient permissions or system/hidden directories.

**Solution:**
1. **Run as Administrator** (not recommended)
2. **Point to user-accessible directory** — avoid `C:\Windows`, `C:\Program Files`
3. **AdhocWorkspace auto-skips** protected directories

---

### macOS/Linux: "Permission denied" on startup

**Symptom:** Can't execute `RoslynMcp.exe`.

**Cause:** Executable bit not set after build.

**Solution:**
```bash
chmod +x /path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe
```

---

### Linux: edits made outside the server are not noticed ("File watching is off")

**Symptom:** A tool answer carries the caution *File watching is off for the workspace* (or *for part of the workspace*), or `roslyn_check_drift` lists `unwatched_roots` or `degraded_roots`. Files changed in an editor or by `git` are not picked up, and a newly created file does not appear in symbol results.

**Cause:** Every file watcher is an inotify instance on Linux, and a user has a fixed number of them (128 by default), shared by every program that watches files: other RoslynMcp servers, editors, build tools. When they run out, the server loads the workspace but cannot start its watchers.

A second limit, `fs.inotify.max_user_watches`, counts the watched directories. When that one runs out the watcher starts and goes on, without the directories it got no watch for. Such a root is listed under `degraded_roots` with what the watcher said, and the same caution is given: changes in some directories under it are not noticed.

**A server that runs for a long time can use the instances up by itself.** In .NET 10 a watcher whose directory was deleted before the watcher was stopped never gives its inotify instance back (the runtime ends a watcher by removing its watches, and a deleted directory has none left to remove). Each workspace root that is deleted while a server holds it, such as a removed worktree, costs one instance until that server exits. Restarting the server from the client frees them; `roslyn_reload` does not, since the process stays. The runtime's next version shares one instance among all watchers of a process, which ends this.

**Check:**
```bash
cat /proc/sys/fs/inotify/max_user_instances /proc/sys/fs/inotify/max_user_watches
```
`roslyn_info` lists the workspaces the server holds with `watch_roots` each: their sum is the instances this server's live watchers take. Instances lost as described above are not in that sum; count them with `ls -l /proc/<pid>/fd | grep -c inotify`.

**Solution:** Raise the limits, then call `roslyn_reload` so the watchers start:
```bash
sudo sysctl -w fs.inotify.max_user_instances=1024
sudo sysctl -w fs.inotify.max_user_watches=524288
```
To keep them across restarts, put both lines without `sudo sysctl -w` into a file under `/etc/sysctl.d/`.

Until then, existing files that changed still show as drift when `roslyn_check_drift` is called; new files do not show anywhere before a reload.

---

### macOS: "RoslynMcp.exe cannot be opened because the developer cannot be verified"

**Symptom:** macOS Gatekeeper blocks execution.

**Solution:**
```bash
xattr -c /path/to/RoslynMcp/publish/net10.0/RoslynMcp.exe
```

Or: **System Preferences → Security & Privacy → Allow**

---

## Getting Help

If none of the above solutions work:

1. **Check logs:**
   - Default location: your OS local-app-data folder under `RoslynMcp\logs\roslynmcp.{pid}.log`
   - Look for entries with `"level":"ERROR"` (log format is NDJSON; valid levels are START/STOP/TOOL/HOOK/ERROR/INFO)

2. **Enable detailed logging:**
   - Set `ROSLYNMCP_LOG_PATH` environment variable to a custom path
   - Check for additional diagnostic information

3. **File an issue:**
   - [GitHub Issues](https://github.com/MadQ/RoslynMcp/issues)
   - Include:
     - OS and .NET version
     - MCP client (GitHub Copilot, Claude, etc.)
     - Relevant log snippets
     - Steps to reproduce

4. **Check documentation:**
   - [README.md](../../README.md) — overview and quick start
   - [INSTALLATION.md](../../INSTALLATION.md) — client-specific setup
   - [AGENTS.md](../../AGENTS.md) — technical details
   - [Workspace Modes Reference](../reference/WORKSPACE_MODES.md) — MSBuildWorkspace vs AdhocWorkspace

---

**Last Updated:** 2026-11-30
