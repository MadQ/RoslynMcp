# Release Checklist

Use this checklist when preparing a new release of RoslynMcp.

---

## Pre-Release Verification

### Code Quality
- [ ] ~~All source files follow code style guidelines~~ — **style passes currently suspended; skip this step**
- [ ] No compiler errors (`roslyn_get_diagnostics` — never use `dotnet build` for this)
- [ ] Full build succeeds (`roslyn_build_project` preferred; `dotnet build src/RoslynMcp/RoslynMcp.csproj` also works)
- [ ] No Roslyn analyzer warnings
- [ ] All tests pass locally (`dotnet run --project src/TestHarness/TestHarness.csproj -f net10.0 -- --quiet`)
- [ ] The harness passes on Windows, Linux and macOS — `publish.yml` enforces this through `harness.yml` (even for a dry run); to check ahead of time, run *Test Harness* by hand on the release branch (`gh workflow run harness.yml --ref <branch>`)
- [ ] Code coverage is adequate for new features

### Documentation
- [ ] README.md is up-to-date
  - [ ] Tool table includes all tools with accurate descriptions
  - [ ] Quick Start section is current
  - [ ] Badges reflect correct versions
- [ ] INSTALLATION.md is current
  - [ ] All supported clients documented
  - [ ] Troubleshooting section covers known issues
- [ ] CHANGELOG.md updated
  - [ ] All new features listed under `[Unreleased]`
  - [ ] Breaking changes clearly marked
  - [ ] Contributors acknowledged (if applicable)
- [ ] CONTRIBUTING.md is accurate
- [ ] API documentation (XML doc comments) complete for public tools

### Security & Privacy
- [ ] No API keys, secrets, or credentials in source
- [ ] No local file paths (except in .gitignore'd files)
- [ ] No personal information (beyond intentional LICENSE/AUTHORS)
- [ ] All placeholders (YOUR_USERNAME, etc.) replaced with actual values
- [ ] Dependencies audited for known vulnerabilities (`dotnet list package --vulnerable`)

### GitHub Preparation
- [ ] Issue templates tested
- [ ] PR template tested
- [ ] CI workflow runs successfully (if configured)
- [ ] Repository description set
- [ ] Topics/tags added (mcp, roslyn, csharp, ai-coding-assistant, etc.)
- [ ] LICENSE file present and correct
- [ ] .gitignore covers all necessary patterns
- [ ] .gitattributes configured for consistent line endings

---

## Release Process

### 1. Version Bump
- [ ] Update `<VersionPrefix>` in `Directory.Build.props`. From `0.9.0` on, a release has no `<VersionSuffix>`
- [ ] **`0.9.0` only: the preview wording that had to wait for the release.** In this same commit: remove `<VersionSuffix>beta</VersionSuffix>` from `Directory.Build.props`; take `--prerelease` out of the install and update commands in `README.md` and `INSTALLATION.md`, with the `README.md` note that says it is required; remove the beta badge from `README.md`; take `--prerelease` out of the install hint in `scripts/Start-RoslynMcp.ps1`. These could not change earlier: `dev` is the default branch, and without `--prerelease` an install fails until a version without a suffix is on NuGet. In `<PackageReleaseNotes>` and the GitHub release, carry the changelog's *Upgrading* note: a Claude Code hook installed before `0.9.0` keeps a matcher without `Bash|PowerShell` until `madq-roslynmcp setup` runs again, and nothing else tells the user. Then delete this item
- [ ] What names the version outside `Directory.Build.props`, in the same commit: `<PackageReleaseNotes>` in `src/RoslynMcp/RoslynMcp.csproj` (the version, its tag link and what it brings); the `--version` of the build-from-source install (Option C in `README.md` and `INSTALLATION.md`), which a clone of `dev` fails with after the bump; the latest tagged version in `ROADMAP.md`; and the benchmarks' `packages.lock.json`, refreshed by a restore of `benchmarks/RoslynMcp.Benchmarks` (CI never restores it, so nothing else notices)
- [ ] `NUGET.md` links name this release's tag (`blob/vX.Y.Z/…`): it is the package's readme, and a link to `dev` would show docs of a later version
- [ ] Confirm the GitHub milestone `vX.Y.Z` exists
- [ ] Update CHANGELOG.md
  - [ ] Move `[Unreleased]` items to new version section
  - [ ] Add release date
  - [ ] Add link to GitHub release
- [ ] Commit version bump: `git commit -m "chore: bump version to v0.X.Y"`

### 2. Tag Release

> **Always create the GitHub release as a draft first** — draft releases are fully mutable (assets, notes, tag all editable). Only publish when everything is verified. Once published, the release is immutable.
>
> **Tag name blacklisting:** Once a tag name has been used by *any* published release (even a deleted one), GitHub permanently blacklists it — it cannot be recreated. If you must re-release, bump to the next version instead.

- [ ] Confirm HEAD is the final commit before tagging

```bash
git tag -a vX.Y.Z -m "Release vX.Y.Z"
git push && git push origin vX.Y.Z
# then immediately proceed to Create GitHub Release (as draft) — no commits in between
```

### 3. Build Release Artifacts

> **Important:** Do NOT use `--self-contained` for the MCP server. Roslyn resolves external assemblies from the SDK installation at runtime; self-contained binaries break this. The log viewer has no such constraint but framework-dependent is fine since users already have .NET installed.

```powershell
# MCP server — framework-dependent, net10.0
dotnet publish src/RoslynMcp/RoslynMcp.csproj -c Release -f net10.0 -o ./publish/net10.0

# Log viewer — framework-dependent, net10.0 only (no Roslyn deps, ASP.NET Core web app)
dotnet publish src/RoslynMcp.LogViewer/RoslynMcp.LogViewer.csproj -c Release -f net10.0 -o ./publish/logviewer

# Verify MCP server zip contents BEFORE creating the release — check for unexpected executables
# RoslynMcpA.exe is a local dev copy created by pub.ps1 and must NOT be included in releases
Get-ChildItem ./publish/net10.0/*.exe | Select-Object Name
# Expected: only RoslynMcp.exe. If RoslynMcpA.exe appears, exclude it explicitly.

# Zip MCP server target (excluding local dev copy)
$exc = @("RoslynMcpA.exe")
Compress-Archive -Path (Get-ChildItem ./publish/net10.0 | Where-Object { $_.Name -notin $exc }) -DestinationPath ./artifacts/RoslynMcp-vX.Y.Z-net10.0.zip

# Zip log viewer
Compress-Archive -Path ./publish/logviewer/* -DestinationPath ./artifacts/RoslynMcp-LogViewer-vX.Y.Z-net10.0.zip
```

### 4. Create GitHub Release

> **Always create as a draft first.** Draft releases are fully mutable — you can upload, remove, or replace assets freely, and the tag is not locked until you publish. Only publish when everything is verified.
>
> ⚠️ **PUBLISH POLICY: NEVER publish a release without TWO explicit user confirmations.** Always create as `--draft`. Never run `gh release edit --draft=false` unilaterally — ask the user to confirm, wait for acknowledgement, then ask again. Only run the publish command after both confirmations.

```powershell
# Step 1: create as DRAFT — tag is not locked yet
# (an -rc.N build only: add --prerelease; a release has none from 0.9.0 on)
gh release create vX.Y.Z --draft `
  --title "RoslynMcp vX.Y.Z" `
  --notes-file "$env:TEMP\release-notes.md" `
  ./artifacts/RoslynMcp-vX.Y.Z-net10.0.zip `
  ./artifacts/RoslynMcp-LogViewer-vX.Y.Z-net10.0.zip

# Step 2: verify assets on the release page, test the zips

# Step 3: NEVER run this unilaterally — requires TWO explicit user confirmations.
# Ask the user to confirm, wait for acknowledgement, then confirm again before running:
# gh release edit vX.Y.Z --draft=false
```

- [ ] Create draft release with both zip artifacts
- [ ] Verify zip contents and release page look correct
- [ ] Publish (un-draft) — ⚠️ requires TWO explicit user confirmations; never publish unilaterally

### 5. Publish to NuGet (Trusted Publishing / OIDC)

> **Package identity:** the package ships as **`MadQ.RoslynMcp`** with tool command
> **`madq-roslynmcp`** — the plain `RoslynMcp` / `roslynmcp` names are taken by an unrelated
> package on NuGet (chrismo80).
>
> **Trusted Publishing (OIDC) — no API key.** Publishing runs through the `publish.yml`
> workflow, which uses NuGet Trusted Publishing: the `NuGet/login@v1` step exchanges the
> GitHub OIDC token for a short-lived key. There is **no `NUGET_API_KEY` secret** to store or
> rotate. The workflow is gated on the `release` GitHub environment — add a required-reviewer
> protection rule there for a manual approval gate before any token is minted.
>
> **`--prerelease` is required only for a version with a suffix** (e.g. `0.8.1-beta`). From
> `0.9.0` on, releases carry none: `dotnet tool install --global MadQ.RoslynMcp`.
>
> **Optional dress rehearsal:** before publishing to prod, push the package to
> <https://int.nugettest.org> — a throwaway test gallery (uploads may not be preserved) that
> renders the real nuget.org gallery page and README (Markdig) exactly. Best way to preview the
> icon, tags, and README before the irreversible prod push. See
> <https://learn.microsoft.com/nuget/nuget-org/publish-a-package>.

```powershell
# 1. (optional) build the package locally to inspect the nuspec/icon/readme
dotnet pack src/RoslynMcp/RoslynMcp.csproj -c Pack -o artifacts

# 2. Dry run — build + OIDC login + pack, but skip the push. Proves the Trusted
#    Publishing policy (repo + workflow + environment) is configured correctly.
gh workflow run publish.yml --ref vX.Y.Z -f dry_run=true

# 3. Real publish — pushes to nuget.org. The dispatched ref must be the release tag,
#    and the tag must point at the exact commit the package is built from.
gh workflow run publish.yml --ref vX.Y.Z -f dry_run=false
```

> ⚠️ **Order matters:** publish to NuGet **before** un-drafting the GitHub release — the
> release notes tell users to `dotnet tool install`, which 404s until NuGet has the package.
>
> ⚠️ **Point of no return:** once NuGet accepts a version it is **permanent** — it can never be
> re-pushed (even after unlisting), so the tag can no longer be force-moved. Do all csproj-level
> polish (icon, README, tags, release notes) and move the tag *before* the real push, while the
> GitHub release is still a draft.

- [ ] (optional) Dress-rehearse the gallery page + README render on int.nugettest.org
- [ ] Dry run green (OIDC login + pack succeed)
- [ ] Real publish — version accepted; tag now frozen
- [ ] Verify install from prod: `dotnet tool install --global MadQ.RoslynMcp`

### 6. Announce Release
- [ ] Update README.md with new installation instructions (if NuGet published)
- [ ] Post announcement (Twitter, Reddit /r/dotnet, etc.)
- [ ] Update MCP directory listing (if applicable)

---

## Post-Release

- [ ] Monitor GitHub issues for bug reports
- [ ] Update milestone/project board
- [ ] Create next version milestone (if using milestones)
- [ ] Start `[Unreleased]` section in CHANGELOG.md for next version

---

## Hotfix Process

If a critical bug is found post-release:

1. Create hotfix branch from release tag:
   ```bash
   git checkout -b hotfix/v0.X.Y+1 v0.X.Y
   ```

2. Fix the bug with minimal changes

3. Follow release process above with incremented patch version

4. Merge hotfix back to main and dev branches

---

## Version Numbering (Semantic Versioning)

- **Major (X.0.0)**: Breaking changes, major feature additions
- **Minor (0.X.0)**: New features, backward-compatible
- **Patch (0.0.X)**: Bug fixes, backward-compatible

**Pre-release suffixes:** releases up to `0.8.1` carried `-alpha` or `-beta`. From `0.9.0` on, a release has no suffix: still `0.x`, but no preview, so it installs without `--prerelease`. A suffix (`-rc.N`) is for a build published to be tried before its release, never for the release itself.

**Pre-1.0 conventions (current):**

From `0.9.0` on, what [*Stability before 1.0*](../../README.md#stability-before-10) in `README.md` lists breaks only after a deprecation: never in a PATCH release, and in a MINOR release only when the previous MINOR release listed it under *Deprecated* in the changelog. Before cutting a release, check the *Removed* and *Changed* entries against that list; the one exception is a fix to the security boundary that nothing else could make, and its entry says so. Everything else may change in any release. Use MINOR bumps (`0.X`) for anything notable enough to call out in release notes; use PATCH (`0.0.X`) for bug fixes and small enhancements.

Guidelines for what gets which bump:
- New tools or significant new surface area → MINOR (`0.X.0`)
- Logging rework, protocol changes, major internal rewrites → MINOR
- Description rewrites, attribute metadata, polish → PATCH
- Bug fixes, correctness corrections → PATCH

**Milestone naming:** `vX.Y.Z`, never with a suffix.

**Tags and releases:** the tag is the version, `vX.Y.Z` (a suffix only where the version has one). A GitHub release is not marked pre-release from `0.9.0` on; an `-rc.N` build is the one exception: its release is marked pre-release (`gh release create --prerelease`), and it installs with `--prerelease`.

---

## First Public Release (v1.0.0) Criteria

Before declaring v1.0.0, ensure:
- [ ] All public tools stable and well-tested (every tool but the debug-only `roslyn_debug_attach`; count them with `roslyn_search_files` and the pattern `McpServerTool\(Name = "roslyn_\w+"`)
- [ ] Comprehensive test coverage (>80%)
- [ ] Documentation complete and polished
- [ ] CI/CD pipeline operational
- [ ] Published to NuGet
- [ ] No known critical bugs
- [ ] API is stable (no breaking changes planned)
- [ ] At least 3 MCP clients verified working
- [ ] Community feedback incorporated (if any)

---

## Notes

- Keep release notes user-focused (features, not commits)
- Acknowledge contributors in release notes
- Include upgrade instructions for breaking changes
- Link to relevant issues/PRs in CHANGELOG
