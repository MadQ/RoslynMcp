# Workspace Sync — FSW/Roslyn Write Path Architecture

> ⚠️ **DO NOT CHANGE THE CODE THIS DOCUMENT DESCRIBES WITHOUT READING IT FIRST.**
>
> The logic in `WorkspaceManager.Instance.Writes.cs`, `.Instance.Watcher.cs` and
> `.Instance.Links.cs` (parts of the nested `WorkspaceInstance` class; one file,
> `WorkspaceManager.Instance.cs`, until it was split) around FSW suppression, `InvalidateFile`,
> and `WriteAndInvalidate` is the result of a 5-stage disciplined analysis (Stages 1–5 of
> the FSW sync investigation, issues #179). The code is subtle, counter-intuitive in places,
> and was arrived at by carefully tracing every write path and every FSW trigger. Casual
> edits have a high probability of re-introducing the race conditions described below.
>
> If you need to change it, read this document completely, re-read
> those files, and consider opening a discussion issue first.

---

## Background

The Roslyn workspace (`WorkspaceInstance`) holds an in-memory view of the project. Changes
to `.cs` files on disk are detected by a `FileSystemWatcher` (FSW) and trigger a workspace
reload. Tools that *write* `.cs` files also need the workspace to reflect the new content.

The challenge: when a tool writes a file, the FSW fires for that same write. If not
suppressed, the FSW will trigger an extra reload — potentially discarding in-memory edits
that were already applied (by `TryApplyChanges`) but not yet observed by the next tool call.

---

## A file saved without a change (#522)

The watcher flush reads a reported file and leaves the workspace alone when the document
already holds that text. Applying it anyway moves the solution on: the compilations go, and
the change counter that ties a kept page to its workspace (#435) moves, for a change that was
none. The comparison asks the document for its text also when the text is not at hand
(`HeldText`). Roslyn holds a text weakly once it was read and not at all before, and the
comparison used to be made only when `TryGetText` had it, so a file nobody had read, or one
whose text the garbage collector had taken, was applied again: after every load, whose
catch-up scan hands the flush the files written shortly before it, and at every save that
changed nothing. A text that was let go comes back from Roslyn's own store and not from the
file (checked against Roslyn 5.9.0: a loader that counts its loads is not asked again, and with
`FileTextLoader` a text taken by the collector reads as it was after the file changed), so it is still what
the workspace last answered from; a text never read comes from the file. `HasCurrentText`,
which keeps a file written through a link from being applied a second time, compares only
while the text is at hand, on purpose: it runs inside a tool's write, which can hold the
manager's cache lock, and a wait for Roslyn under a lock that pool threads queue on may not
end on a starved pool. A flush that takes a text in logs `Sync — Took in N file(s) changed on disk: …`.

---

## Source drift after owned writes (#299)

`roslyn_check_drift` uses the last workspace sync plus a two-second tolerance as a cheap
mtime filter, then compares each newer source file with its document in the non-reloading
solution snapshot. A newer timestamp alone does not mean stale source: an owned write has
already updated that document, even before its watcher event is flushed. A timestamp-only
touch is likewise not drift. Missing files still count as drift; an unreadable candidate
returns an explicit comparison error rather than an all-clear.

The probe deliberately does **not** call `MarkSynced()` after a successful owned apply.
That clock belongs to the whole workspace, and advancing it for one document could hide
an unrelated external write that the watcher missed. Comparing the candidate's text fixes
the false positive without acknowledging any other file.

The original issue also identified the window where `ApplyChangesWithFswSuppressed`
disabled every watcher. #358 already removed that window: `ApplyChangesToDisk` keeps
watchers live, holds reports for files being applied, and compares their content afterwards.
This fix preserves that behavior rather than reintroducing per-write watcher suppression.

The existing probe limits remain: files whose mtimes do not exceed the global cutoff are
not compared, and brand-new files are not in the snapshot. `reload_pending` is the signal
for an addition awaiting reload. A file that no longer decodes with its document's encoding
counts as drift, not as a failure of the probe. The *Source Drift* harness group explicitly
compiles its temporary fixture files under `obj` and lists `obj` under `"ignore"` in the
fixture's `.madq_roslynmcp.json`, so no watcher covers them; that verifies both owned edits and
genuinely missed external edits without relying on the debounce race. `obj` alone would not:
it is watched, and a tracked document under it is flushed like any other.

---

## The Six Write Paths

Every mutation of a `.cs` file in the workspace flows through one of these paths:

| # | Path | Tool | Mechanism |
|---|------|------|-----------|
| 1 | Roslyn-managed write | `ApplyRenameTool`, `ApplySignatureChangeTool` | `workspace.ApplyChanges()` → in-memory first, then `WriteAndInvalidate` for disk sync |
| 2 | Text replacement | `ReplaceInFileTool`, `MultiEditTool` | `ApplyTextChange()` for every file: an FSW-suppressed Roslyn write for a document an MSBuildWorkspace tracks, else (an untracked file, or any file of an AdhocWorkspace) the `WriteAndInvalidate` fallback |
| 3 | Code node replacement | `ReplaceInCodeTool` | Tracked `.cs`: `workspace.ApplyChanges()` (same as Path 1). Untracked `.cs`: `WriteAndInvalidate` + `FileWriter.WriteAllTextAsync` |
| 4 | Line insertion | `InsertLinesTool` | `ApplyTextChange()` for every file (same as Path 2) |
| 5 | Full file write | `WriteFileTool` | `WriteAndInvalidate` around the atomic `FileWriter.ReplaceAtomicAsync`, for every file |
| 6 | External writes | User, git, IDE | FSW fires → `ScheduleDebounced` → reload |

Paths 1–5 are **owned writes**: the tool knows it is writing. For a loaded workspace, every one of them,
whatever the file's extension, suppresses the watcher's report of its own write with the `ignoredPaths`
counter (directly via `WriteAndInvalidate` or `ApplyChangesToDisk`). A file the workspace does
not track as a source document is then classified by `InvalidateFile` (see
[`InvalidateFile` Contract](#invalidatefile-contract)): a tracked `AdditionalFiles` item (e.g. a
`.txt` declared as one) applies incrementally via `WithAdditionalDocumentText` (#276); otherwise
`RequiresReload` decides (see [What flags a reload](#what-flags-a-reload)) — an evaluation input
such as a `.csproj`, `Directory.Build.props`, or a tracked `.editorconfig` flags a full reload;
anything else — `CHANGELOG.md`, an undeclared `.txt`, an unrelated `.json` — is a no-op for the
workspace, and only the pagination cache is cleared.
The watchers report every file, not only `.cs` (#276), so an external write to such a file is
classified the same way.
Path 6 is an **external write**: the FSW fires normally and triggers a reload.

---

## Suppression Mechanism — `ignoredPaths`

`ignoredPaths` is a `ConcurrentDictionary<string, int>` that tracks in-flight owned writes.

```
ignoredPaths[path]++      // before write starts
...write file to disk...
ignoredPaths[path]--      // in finally (always runs)
```

`ScheduleDebounced` checks `ignoredPaths[path] > 0` before scheduling a reload. If the
count is positive, the FSW event is ignored.

**Why a counter, not a flag?** Two concurrent writes to the same file would incorrectly
clear a boolean. The counter ensures both writes must complete before the path is no longer
suppressed.

---

## Bug #2 — Unsuppressed FSW Deleted Event During File Rename

**Symptom:** `ApplyRenameTool` renames `A.cs` → `B.cs`. The OS fires:
1. FSW `Changed`/`Created` on `B.cs` — suppressed via `ignoredPaths[B]`
2. FSW `Deleted` on `A.cs` — **not suppressed**, because `ignoredPaths[A]` was never set

The unsuppressed Deleted event caused an extra full workspace reload cycle after every
file rename.

**Fix:** `WriteAndInvalidate(newPath, oldPath, write)` accepts an optional `movedFromPath`.
When provided, it adds `movedFromPath` to `ownedDeletePaths` before the write. The later
FSW `Deleted(oldPath)` callback consumes that entry inside `ScheduleDebounced` and returns
without scheduling a reload.

See `WorkspaceManager.Instance.Writes.cs` — `WriteAndInvalidate` overloads — and `ownedDeletePaths`.

---

## Bug #3 — Timing Race Between `ignoredPaths` Decrement and `InvalidateFile`

**Symptom (before fix):**

```
try { await write(); }
finally { ignoredPaths[path]-- }   // ← suppression window ends here
InvalidateFile(path);               // ← FSW can fire here, before InvalidateFile runs
```

If the FSW fires in the window between `ignoredPaths--` (in `finally`) and `InvalidateFile`,
it lands as an unsuppressed event. This triggers a reload from a potentially inconsistent
on-disk state (write partially flushed).

**Fix:** Move `InvalidateFile` inside the `try` block, before `finally`:

```
try {
    await write();
    InvalidateFile(path);           // ← runs while ignoredPaths[path] > 0 (suppressed)
}
finally { ignoredPaths[path]-- }   // ← suppression window ends after InvalidateFile
```

This ensures `InvalidateFile` always executes while the path is still suppressed.

---

## Bug #1 — Disproven: `CurrentSolution` Divergence After Truncation

**Hypothesis (before Stage 4 analysis):** If disk write truncates (partial write), Roslyn's
`CurrentSolution` might hold the pre-write in-memory tree, diverging permanently from disk.

**Finding (Stage 4):** `workspace.ApplyChanges()` (MSBuildWorkspace) always updates
`CurrentSolution` synchronously, even when the subsequent disk write truncates. The
in-memory tree always reflects the intended edit. The truncation recovery path does **not**
re-read `CurrentSolution`; it rewrites the caller-supplied intended bytes through
`workspace.WriteAndInvalidate(...)`.

**Conclusion:** No permanent `CurrentSolution` divergence exists. The workspace self-heals.

---

## `TryRecoverTruncation` — The Self-Healing Path

After a write, tools call `TryRecoverTruncation(...)` when the resulting file is empty.
That helper:

1. Verifies the target file exists but has length `0`
2. Rewrites the intended `contentBytes` through `workspace.WriteAndInvalidate(...)`
3. Returns an error only if the recovery attempt also leaves the file empty or fails with I/O

This corrects the zero-byte truncation case without requiring a full workspace rebuild.

---

## `WriteAndInvalidate` Contract

`WriteAndInvalidate(fullPath, movedFromPath, write)` is the authoritative write entry point
for all rename/refactoring operations. It:

1. Adds `fullPath` (and optionally `movedFromPath`) to `ignoredPaths`
2. Adds `movedFromPath` to `ownedDeletePaths` when present
3. Calls `write()` (which writes to disk and calls `workspace.ApplyChanges`)
4. Calls `InvalidateFile(fullPath)` inside `try` (Bug #3 fix)
5. Decrements `ignoredPaths[fullPath]` in `finally`

All `ApplyRenameTool` and `ApplySignatureChangeTool` write calls go through this method.

### A write through a symbolic link (#338)

When the written path is a symbolic link, or lies under a linked directory, the write lands in
another file, and the file system reports the change at **that** path. The caller only knows
the path it wrote, so the workspace works the second path out itself, before the write (a
write may replace the link, and then there is nothing left to follow):

1. `LinkResolver.TargetOf(path)` first asks the cheap question — is there any link below the workspace
   root on the way to `path`? — and stops there for the usual answer, no. It is asked for
   every document of every change the workspace applies. Only otherwise does it resolve the
   links, and it spells the result the way watcher events and
   document paths are spelled: the resolved location is re-spelled through the workspace
   root, or the nearest directory above the root that contains it. The fully resolved form
   differs whenever a directory above sits under a link (on macOS `/var` is `/private/var`).
   A link at or above the root is where the user put the workspace and stays as written; a
   link below it is the one being followed. (Anchoring at the written path's own directory
   instead finds a linked directory first and spells the target straight back as the path
   that was written.) For a path with no link below the anchor this gives the path back, and
   there is no second path.
2. The target is added to `ignoredPaths` for the same window as the write, and released in the
   same `finally`.
3. After the write, still inside the window, `SyncLinkTarget` brings the target up to date —
   if the write landed there. A write can also replace the link where it sits; then the path
   no longer leads to the target and nothing is done. Otherwise `InvalidateLinkTarget`:
   - a tracked document gets its new text, whether or not a watcher covers it (skipped when it
     already has that text);
   - an evaluation input flags its reload;
   - a file the write created is treated as new, and stamped like the next case, so the
     watcher's own report of it does not flag a second reload after the first has finished;
   - a `.cs` file that existed before and that no project compiles is **left alone**. To
     `InvalidateFile` it would be a new document and cost a full reload. Its size and write
     time are recorded in `ownedLinkTargets`. The watcher reports such a write on its own
     schedule — after the window has closed, and on Windows more than once for a replaced
     file — and `FlushPendingChanges` drops every report for the path while the file still has
     that stamp, or while another write to it is in flight. The entry is forgotten as soon as
     the stamp no longer matches: someone else has written the file. A one-shot record would
     be used up by the first report and leave a second one to be taken for a new document.

4. `SyncAliases` then refreshes every **other** tracked document that is the same file on
   disk: a second link to it, a link earlier in a chain. This is a lookup in the index
   described below, not a look at the file system.

#### One file, several documents: the index (#341)

One file on disk can be several documents: the file under its own name, a link to it, a second
link, the same file under a linked directory. `PhysicalFileIndex` holds the documents that are
another file's name, keyed by the file they lead to, in the spelling `LinkResolver.TargetOf` gives. A
workspace without links has an empty index and every lookup in it returns at once.

- **Built** from the solution when the workspace loads and again on every reload, on the
  loading thread, before the watcher starts. The cost is one look at the file system per
  directory that holds a document and one per document; a path is resolved only when one of
  those found a link. A directory outside the workspace root is resolved in full, once. The time is
  logged as `Links — N of M document path(s) lead to another file (X ms)`.
- **An MSBuild workspace never changes its index in place.** The index is built by a load and
  swapped in together with the solution it was built from, under the workspace write lock, so
  the two cannot disagree and nothing has to be kept in step while a reload is under way.
  A new link is a new document and reloads anyway.
- **A link that changes flags a reload** (#343). When a tracked path leads somewhere else
  than the index says, `FlagLinkChanged` flags a reload, logged as
  `Reload — Flagged (link changed): <path>`, and the reload builds the next index. Each flag
  moves the generation, also while a reload is pending: a reload already running may have
  built its index before the change. Two things find such a path:
  - `SyncReplacedLink`, after a write by the server replaced a tracked link with a file;
  - `FindChangedLinks`, in the watcher flush, for a path someone else changed: a link
    repointed, a link replaced by a file, a file of its own turned into a link.

  In both cases the documents that shared the path's old file, or lead through the path,
  are read again at once, each through its own path — the reload only comes with the next
  call that needs the workspace.

  This is the third version. The first updated the index in place and carried updates over
  a reload; it raced the swap in several ways. The second flagged a reload on every flush
  that saw the mismatch, resolved every changed document, and took a failed resolution for
  a change. Three rules came out of that, and `FindChangedLinks` keeps all three:
  1. **Once per change, not once per flush.** A flush keeps seeing a changed link until the
     reload has finished, because until then the index is the old one — and a reload whose
     generation moves is thrown away. `ObserveLink` records where each such path was last
     seen to lead, for the index the workspace holds, and reports news only when that
     differs. So the same mismatch seen again is not news; a link repointed a second time
     before the reload is done is, and so is one pointed back where the index says — the
     reload under way may have read the state in between. The record starts over when the
     index is another one. The comparison is always with the index the workspace holds at
     that moment, looked up under the lock — a flush may still hold the one from before a
     swap, and what that said settles nothing about the new one.
  2. **A path that cannot be examined has not changed.** `LinkResolver.TryTargetOf` reports
     "could not be worked out" apart from "leads nowhere else", and such a path is skipped.
  3. **No cost outside the root.** Only a reported path that is an indexed name, or a
     tracked document under the root, is looked at, with one memo of directories for the
     batch (`LinkResolver.MayLeadElsewhere`, the same the index build uses): a directory is
     asked about once, and after that a document in it costs one look. A document elsewhere
     is not resolved, so a file outside the root that becomes a link is not noticed.
- **An AdhocWorkspace updates its index in place**, under `indexLock`, because it never
  reloads and so has no swap to race: `SyncAdhocDocument` and `RemoveDocument` enter and drop
  names as documents come and go, the watcher flush looks again at changed names and the
  names that shared their file (`RelinkAdhoc`), and `SyncReplacedLink` does the same after a
  write. `SyncAdhocDocument` runs under a lock of its own (`adhocSyncLock`): it looks whether
  a file is already a document and then adds one, from both a tool's write and the flush.
- **Used in three places**, so that a change to a file refreshes every document that is that
  file, whoever made the change and under whichever name:
  - `WriteAndInvalidate` and `ApplyChangesToDisk`: a write through a link (step 4
    above), and a write **straight to a file that has links to it**, which nothing about the
    written path gives away.
  - `FlushPendingChanges`: the watcher reports a change under the file's own name only. The
    documents at its other names are added to the batch, and both flushes compare their text
    like any other. The index and the solution are read together under the workspace read
    lock. The added names are passed on as `unreported`: one that is no document of the
    solution the flush works on is skipped, never taken for a new source file. The whole pass
    is fenced off, so a failure in it costs the added names and not the batch.
- **The index is never used to decide which file a text belongs to.** Every document is read
  through its own path and gets the text read through that path, also when a batch holds
  several names of one file. An index that is behind can therefore only cost a refresh.
  Sharing one read between the names of a file was tried: it has to know which file a path
  leads to, and when that answer is out of date, one file's text is written into another.
- **Not covered:** a linked *directory* that is repointed while the server runs, in either
  kind of workspace. The watcher reports the directory, if anything — a path that is neither
  a document nor an indexed name — and a linked directory is not watched, so the documents
  under it stay indexed under the old target until the next reload (an AdhocWorkspace: until
  the server restarts or `roslyn_reload` unloads it). Changes to the files they lead to now do not reach them. Also not
  covered: a document outside the workspace root that becomes a link (rule 3 above), and a
  link that is repointed in the moment between a workspace's load and its watchers going live
  (the catch-up pass finds files that were created, deleted or written in that moment, not
  links that lead elsewhere).
- **A deleted file takes the documents at its links with it** (#343). The watcher reports
  the delete under the file's own name; the links are still there and nobody reports them.
  `FlushPendingChanges` adds the indexed names of a deleted file to the deleted set, and the
  existing handling does the rest: an MSBuild workspace flags a reload ("tracked document
  deleted"), an AdhocWorkspace removes the documents and drops the names. A delete
  report is taken at its word once the flush runs and the file is not there: a tool that
  rewrites the file by deleting it and creating it again, with a pause longer than the
  debounce in between, gets the same treatment as a real delete. For a project that is what
  happens to any tracked file rewritten that way. In an AdhocWorkspace the link's document
  is removed and does not come back when the file does — the new file is reported under its
  own path, and the link is no longer in the index — until the server restarts or
  `roslyn_reload` unloads the workspace.
- **Considered and rejected: one apply for all names of a file** (#343). After a write to a
  file with links, each linked document is refreshed by an apply of its own. (Until #403
  `MSBuildWorkspace` also wrote the same content to the same file once per name; a refresh
  no longer writes.) Putting the texts of all names into one apply would save the extra
  applies — and it would hand a text to documents on the word of the index. That is the rule
  above, broken. The cost is paid only by a file that has links.
- **Considered and rejected: an index that changes without copying** (#343).
  `PhysicalFileIndex.With` copies the name table on every change. Only an AdhocWorkspace
  changes its index in place, and its index holds only links to files that are not documents
  themselves (see below) — a handful of entries. A persistent collection would make every
  lookup slower to make that copy cheaper.

**One document per file in an AdhocWorkspace.** An AdhocWorkspace takes every `.cs` it finds
for a document, and a link to a source file is the same file again: loading both compiles it
twice, with every type declared twice. So a file is represented once — by its own path when
that is among the files found, otherwise by the first link to it. `LoadAllFiles` decides that
at load, from the same look at the paths that builds the index (#343). `SyncAdhocDocument`
applies the same rule to a path that is written or reported later: the walk does not enter a
linked directory, so a file written under one is not a document under that name, and the
document the file already is gets the new text instead (#341). The same holds the other way
round: when the file itself is reported — it lies under `obj`, say, which the walk stays out
of and the watcher covers — and its documents are links to it, those documents get the new
text and the file's own path does not become one. A link is therefore treated alike before
and after a restart, with one exception: when the link that represents a file goes away, a
second link to that file which the load left out is not taken in its place. The file is
then missing from the compilation until the server restarts or `roslyn_reload` unloads the
workspace.

A stamp in `ownedLinkTargets` also lapses on its own after 30 seconds, so it cannot go on
vouching for a file that someone has since rewritten to the same length and write time.

There are **two** places a tool's write goes through, and both do this:

- `WriteAndInvalidate` — whole-file writes (`roslyn_write_file`, untracked files, the apply
  step, the local-history restore).
- `ApplyChangesToDisk` — edits handed to the workspace as text or as a solution
  (`roslyn_replace_in_file`, `roslyn_insert_lines`, `roslyn_replace_in_code` on a tracked
  document). `TryApplyChanges` writes each changed document at its own path, so a document
  that is a link is written into the file behind it. The file behind a link is counted in
  `ignoredPaths` while it is synced, as in `WriteAndInvalidate`; the write itself is covered by
  `applyingPaths` (see *The watchers are never switched off* below). Without the sync nothing
  would ever tell the workspace about that file.

The ordering rules above are unchanged: suppress before the write, invalidate inside the
window, release in `finally`.

---

## Read from disk, never written back (#403)

The workspace takes a new text in two situations, and they must not be confused:

- **An edit.** A tool hands the workspace a text that is not on disk yet
  (`roslyn_replace_in_file`, `roslyn_insert_lines`, `roslyn_replace_in_code` on a tracked
  document, the rename apply). `ApplyChangesToDisk` → `TryApplyChanges`, and the
  `MSBuildWorkspace` writes the file. That write is the edit.
- **A text that was read from the file.** The watcher flush read a file someone changed, or
  `InvalidateFile` reads one the server has just written. The file already holds the text.
  `ApplyTextsInMemory` moves the workspace's solution on and writes nothing.

Until #403 both went through `TryApplyChanges`, so every outside save, and every write of the
server's own, was followed by a second write of the same text by the workspace. That write

- put the text the flush had read back over whatever was saved between the read and the write
  (the loss the issue describes; the window is the read, the apply and the write);
- was refused whenever the file was still open somewhere, which the workspace reports as a
  failure of its own: `WorkspaceFailed — [ERROR] The process cannot access the file … because it
  is being used by another process`, once per write of a tracked file (#433).

How it works:

- `WorkspaceTextSetter` calls `Workspace.OnDocumentTextChanged` /
  `OnAdditionalDocumentTextChanged`. These are what a workspace host calls for a file that
  changed outside; they are `protected internal` and `MSBuildWorkspace` is sealed, so they are
  bound with an `UnsafeAccessor`. Should a Roslyn version not have them under that name and
  signature, the first call says so, it is remembered, and `Apply` goes back to
  `TryApplyChanges`: the behaviour before #403, not a broken sync.
- `Apply(…, persist)` is the one method behind both entry points. Everything around the core
  call is the same for both: the staleness check, the link target sync, `applyingPaths`, the
  refresh of the documents at other names of a changed file.
- **The solution must not have moved on.** `TryApplyChanges` refuses a solution that is not
  based on the current one, and the flush relies on that to put its batch back
  (see *The watchers are never switched off*). The non-writing apply checks the same thing
  itself (`ReferenceEquals(ws.CurrentSolution, baseSolution)`), and `applyGate` makes the check
  and the change one step: every change to the solution, writing or not, holds it. It is never
  taken under the workspace lock.
- An `AdhocWorkspace` is not affected: its `TryApplyChanges` never wrote.
- Analyzer-config documents have the same non-writing method in Roslyn and still reload. Making
  `.editorconfig` edits incremental is a change of its own.

**A changed file that cannot be read is read again.** Reads keep writers out
(`FileReader.ReadSharing`), so a file another program still has open for writing is refused. The
flush used to drop the report there, and when the writer closed the file without a further
event the workspace kept the old text for good. `RetryUnreadable` puts the path back for the
next flush, at most `MaxUnreadableRetries` (100) times in a row, which is about half a minute
of debounce periods, and logs the first failure and the giving up
(`Watch — Changed file could not be read, will be read again …`). While the retries last the
flush reports the workspace as behind disk, so the sync clock does not advance and
`roslyn_check_drift` sees the file. Once it has given up, the next clean flush moves the clock
on and the file is no longer reported: the log entry is then the only word of it, until the
file changes again. For a name the index added to the batch, the file it leads to is put back, not
the name: that file is a path like any the watcher reports, and the next flush adds its names
from the index again. (Putting the name itself back was tried, with a note of which names were
retried; a name that is no document any more looks like a new source file, and the note had to
be kept right across every way a path can leave a batch.) The failed reads are counted under
the path that is put back, once per flush, so a file and all its names share one count and one
giving up: with a count each, one's giving up was undone by the other, and a file held for good
was read again without end. A path that is in that count and has names in the index is back in
a batch only to have them read; when it is itself a `.cs` no project compiles, it looked like a
new document at its first report and had its reload then, and is not flagged again at every
retry. `InvalidateFile` hands a read it was refused to the same retry. A
file that is gone is not retried; its delete has a report of its own.

**The non-writing apply leaves link targets alone.** An apply that writes brings the file
behind a written link up to date, and for that drops the target's watcher reports and may
stamp it as the server's own write. An apply that does not write has written nothing there, so
it does neither: the server's real writes do it in `WriteAndInvalidate`, and a file changed
from outside is reported under its own path. `WriteAndInvalidate` therefore always syncs the
file behind a written link itself, once; the `syncedByApply` marker that let it skip the sync
when its `InvalidateFile` had written through the link is gone with that write. Where the
fallback to `TryApplyChanges` is in use, the apply does write, and gets the bookkeeping of one.

---

## `InvalidateFile` Contract

`InvalidateFile(projectPath, fullPath)` syncs the workspace with a file RoslynMcp has just
written. It classifies the path (issue #273):

1. **Tracked source or additional document** (`EditClassifier.Classify` answers `Incremental`:
   `WorkspaceTextDocumentInfo.Resolve` found a source or additional document at the path) → the new text is applied incrementally
   via `WithDocumentText` (source) or `WithAdditionalDocumentText` (additional, #276) +
   `ApplyTextsInMemory`, which does not write the file again (#403, see
   [Read from disk, never written back](#read-from-disk-never-written-back-403)). No reload. If the apply fails, a reload is flagged (logged
   `Reload — Flagged (incremental apply failed): <path>`). A defensive `catch(InvalidOperationException)`
   also flags a reload instead of propagating, for the theoretical case where a path's ids span
   mixed kinds across projects.
2. **Tracked analyzer-config document** (`WorkspaceTextDocumentInfo` classifies it `AnalyzerConfig`, a kind `SupportsIncrementalTextChange` excludes) — always
   falls through to reload (case 3 below), even though it already has a `DocumentId`.
   `MSBuildWorkspace.CanApplyChange(ApplyChangesKind.ChangeAnalyzerConfigDocument)` is `false` as of
   Roslyn 5.3.0 and 5.9.0 (verified), so `TryApplyChanges` throws `NotSupportedException` for an
   `.editorconfig`/`.globalconfig` edit — there is no incremental path for this kind (#276).
3. **Otherwise `RequiresReload(solution, path)`** decides — see [What flags a reload](#what-flags-a-reload).
   A compilation or evaluation input bumps `reloadVersion` (logged with path and reason) and the
   next compilation-needing call reloads from disk.
4. **Anything else** (`CHANGELOG.md`, a `.txt` not declared as an `AdditionalFiles` item, an
   unrelated `.json`) is a no-op for the workspace. `WorkspaceResolver.InvalidateFile` still clears
   the pagination cache, since search/list pages may have changed.

**Always call after writing to disk** from any path not going through `WriteAndInvalidate`.
It is cheap for irrelevant files, and it brings a new `.cs` or a changed `.csproj` written by
RoslynMcp itself into the workspace at once, without waiting for the watcher's report after the
debounce. *External* edits to evaluation inputs reach the same classification through the watcher
flush: the watchers report every file, not only `.cs` (#276).

---

## What flags a reload

`RequiresReload` is consulted only for paths that are **not already applied incrementally** —
i.e. not a tracked source or additional document (see [`InvalidateFile` Contract](#invalidatefile-contract))
— by both `InvalidateFile` (RM-owned writes) and `FlushMSBuild` (watcher batches). First hit wins:

| # | Test | Result |
|---|------|--------|
| 1 | under `bin`/`obj`/`.git`/`.vs`/`node_modules`/`packages` or a configured ignore name (`EditClassifier.IsUnderExcludedDirectory`) | no-op — runs first because `obj/` holds NuGet's generated `*.nuget.g.props` and `*.GeneratedMSBuildEditorConfig.editorconfig`. The names count below the workspace root and, for a path outside it, below the directory of a loaded project that contains it (#548) |
| 2 | file name ends in `.GeneratedMSBuildEditorConfig.editorconfig` | no-op — the analyzer config the SDK generates, by its name wherever it lies, since a project's intermediate directory need not be below its own (#548) |
| 3 | inside a linked git worktree below the root (`GitWorktrees`) from which the loaded solution has no project file or document | no-op — another checkout, usually another session's (#511) |
| 4 | extension `.cs` | reload — `new document` |
| 5 | extension `.csproj` `.props` `.targets` `.sln` `.slnx` `.slnf` `.editorconfig` `.globalconfig` `.ruleset` `.resx`, or file name `global.json` `nuget.config` `packages.lock.json` `packages.config` | reload — `evaluation input` |
| 6 | path in any `Project.AdditionalDocuments` | reload — `additional document`. Reachable only for a brand-new `AdditionalFiles` match the workspace has not loaded yet (no `DocumentId` yet, so it is never classified as incremental) — an *already-tracked* additional document is routed incrementally before this predicate runs (#276) |
| 7 | path in any `Project.AnalyzerConfigDocuments` | reload — `analyzer config document`. This one *does* fire for an already-tracked `.editorconfig`/`.globalconfig`, since `InvalidateFile`/`FlushMSBuild` route `AnalyzerConfig`-classified paths here deliberately — `MSBuildWorkspace` has no incremental apply for that kind (#276) |
| 8 | path matched by an `<AdditionalFiles Include="..." />` item of a project file, even one that did not exist when the workspace loaded | reload — `additional document` |
| 9 | everything else | **no-op** |

Extensions and file names are compared without regard to case, paths with
`SecurityBoundary.PathComparer`. Paths outside the workspace root are still classified
(`Directory.Build.props` above a csproj-mode root is a legitimate input); the
excluded-directory walk is root-relative, except for a path outside the root (row 1). Adhoc workspaces need no predicate —
`AddOrUpdateDocument` already ignores non-`.cs` paths, and `ReloadIfNeeded` clears any flag
without loading.

**Known limitation:** MSBuild `EmbeddedResource` items are not exposed by Roslyn's `Project`, and
`MSBuildWorkspace` discards the project instance after the design-time build, so a resource of
arbitrary type cannot be recognized. Resources do not affect any Roslyn-served result — only
`dotnet build`, which reads disk. `.resx` is matched by extension as the common case. A `.cs`
excluded via `<Compile Remove>` still flags a reload (it is an unknown document) — pre-existing.

Every flag is logged once under the `Reload` category as `Flagged (<reason>): <path>`, so a log
always shows which file caused a reload, not just that one happened.

---

## FSW Event Flow

```
FSW fires (Changed/Created/Deleted/Renamed)
  │
  ├─ under a never-input directory (node_modules, .git, .vs, packages, configured names)? → dropped
  │
  ├─ path in ignoredPaths[path] > 0?  → suppress (owned write, in progress)
  │
  └─ otherwise → ScheduleDebounced(300ms)
       │
       └─ on debounce timer fire (FlushPendingChanges → FlushMSBuild):
            ├─ reported deleted, but the file is there under that exact name
            │     → it was replaced, not removed: handled as changed (below)
            ├─ deleted tracked document      → FlagReload("tracked document deleted")
            ├─ changed tracked source doc     → WithDocumentText, incremental — no reload
            ├─ changed tracked additional doc → WithAdditionalDocumentText, incremental — no reload (#276)
            ├─ changed tracked analyzer-config doc → RequiresReload? (always reloads — no incremental apply for this kind, #276)
            └─ changed unknown path          → RequiresReload?
                 ├─ yes (new .cs, evaluation input, new additional/analyzer-config doc)
                 │     → FlagReload(reason, path)   [logged: Reload — Flagged (<reason>): <path>]
                 └─ no (build output, anything non-compilation) → dropped
            → any flag: lazy reload on next GetCompilation() call
```

The watchers report every file, not only `.cs` (#276), so a project file, a props file, an
additional or analyzer-config document reaches this flow like a source file. The classifier
(`EditClassifier.Classify`, over `WorkspaceTextDocumentInfo` and `RequiresReload`) is shared with
`InvalidateFile`.

The debounce window (300ms) prevents rapid successive FSW events from triggering multiple
reloads during a batch write operation.

**A delete report for a file that exists.** Every atomic write ends by replacing the file,
and on Windows the watcher sometimes reports the old file's removal as `Deleted`. Deletes are
not covered by `ignoredPaths`, so that report used to reach the flush as "tracked document
deleted" and cost a full reload after one of the server's own writes — and after an editor's
atomic save. `FlushPendingChanges` now checks each deleted path before dispatching: a file that
is there under exactly that name was replaced, and is handled as changed (text compared,
applied incrementally if it differs). The name is compared exactly (`ExistsAsNamed`) because a
case-only rename, `Foo.cs` → `foo.cs`, is reported as a delete of the old name on a file system
that ignores case, and that one must still reload. `File.Exists` is asked first: it settles
a file that is simply gone without listing the directory, and it says no to a symbolic link
whose target is missing, which could not be read as a change. On Windows the file system is
then asked for the one entry; elsewhere the directory is read once per flush. Linux gets no
shortcut for being case-sensitive: a mounted Windows drive or a casefold directory is not.

A delete report for a path that is in `ignoredPaths` at that moment is put back for the next
flush before any of this: it is the server's own replace in progress, and the write syncs the
path itself when it is done. It is not dropped, because if the write fails and leaves the file
gone, the report is the only word of that.

---

## Key Invariants

1. **`ignoredPaths[path]` is always decremented** — the decrement is always in a `finally` block, so it runs even if the write throws.
2. **`InvalidateFile` runs before `ignoredPaths--`** — so the FSW can never see an unsuppressed event between the write completion and the invalidation.
3. **`ownedDeletePaths` is consumed by `ScheduleDebounced` for rename old-path deletes** — it is not cleared in `WriteAndInvalidate`'s `finally` block.
4. **`CurrentSolution` is always consistent** — Roslyn's `ApplyChanges` is synchronous; the in-memory tree is never stale after a successful apply.
5. **`TryRecoverTruncation` rewrites the intended bytes supplied by the caller** — not disk, and not by re-reading `CurrentSolution`.
6. **A reload is flagged only when incremental apply is unsupported or unavailable** — for a path `RequiresReload` classifies as a compilation or evaluation input, or for a tracked analyzer-config document (`MSBuildWorkspace` has no incremental apply for that kind). `InvalidateFile` and `FlushMSBuild` share the same classification (`EditClassifier.Classify`: `WorkspaceTextDocumentInfo` + `RequiresReload`), and every flag is logged with path and reason (#273, #276).

---

## Watch roots (#309)

A workspace no longer holds one recursive `FileSystemWatcher` on its root. A watcher cannot
exclude a directory, and on Linux a recursive one registers an inotify watch per directory below
it, so a root watcher walked all of `node_modules` and `.git` on the first load — and again on
every `TryApplyChanges`, which then toggled `EnableRaisingEvents` (it no longer does, #358).

`WatchPlanner` picks the roots, in order of coverage:

1. **`root`** — the whole workspace root, split around the never-input directories
   (`IgnoreRules.IsNeverInput`: `node_modules`, `.git`, `.vs`, `packages`, configured names). A
   directory with such a directory somewhere below it is watched non-recursively; every other child
   is watched recursively. Coverage is what the single watcher had, minus the trees whose events
   `ScheduleDebounced` dropped anyway. With nothing to skip this is one recursive root, as before.
2. **`projects`** — when that needs more than 32 watchers: project directories only (split the same
   way), plus their ancestors up to the root and the directories of documents linked from
   elsewhere, non-recursively. An imported `.props`/`.targets` outside those is not watched.
3. **`fallback`** — a single recursive watcher on the root.

`WorkspaceWatchSet` starts the planned watchers on a background thread and funnels every event into
`ScheduleDebounced`, so nothing downstream changed. Three things follow from that:

- **Tool calls do not wait for the watchers.** Once they are live, `ReconcileMissedChanges`
  catches up on what was changed during the load and the watcher start, when nothing was there
  to report it. The window is a few milliseconds on Windows and Linux and noticeably longer on
  macOS. Three kinds of change (#348):
  - **A document that was written.** Every tracked document (outside `bin`/`obj`, also those of a project outside the root, #548) whose mtime
    is later than the start of construction, less a two-second margin for coarse timestamps,
    is queued; the flush drops the ones whose content is unchanged.
  - **A file that was deleted.** A tracked file that is not on disk — a document, or a file
    that only links represent — is queued as deleted. In an AdhocWorkspace that is all it
    takes: it only holds files it found. In a project the nearest existing directory above
    the file must also have been written since construction began. Removing an entry writes
    the directory; without that condition, a source file a project lists but that never
    existed would look deleted on every start, flag a reload, and look deleted again after it.
  - **A file that was created.** Directories under the root, and under project directories
    outside it, are walked, and only one written since construction began is looked into.
    There an AdhocWorkspace queues every `.cs` it has no document for, in that directory and
    below it, because a directory moved in keeps its own time; a project queues an untracked
    file only if the file itself was created since then, because a project may leave sources
    out on purpose (`Compile Remove`). The flush decides what a queued file means.

  In an AdhocWorkspace a directory's time gets the same two-second margin, since a `.cs` it
  finds that way is always right. In a project the times get no margin: a project written just
  before it was opened would look new, and a delete or create that is wrongly assumed costs a
  reload. What that leaves:

  - Not found in a project: a change whose time a coarse file system rounds down to before
    construction began.
  - Not found in a project: a file or directory **moved** in with its old timestamps, and on
    Windows a file deleted and created again under one name within 15 seconds, which keeps the
    old file's creation time.
  - Not found anywhere: a change on a file system that does not write a directory when its
    entries change; a new file the flush does not recognise as an input; the delete of a link's
    target under a never-input directory (`node_modules`), which is never watched, so the
    link's document stays then as it does at any other time.
  - One reload too many in a project: a listed source file that never existed looks deleted if
    something else wrote its directory during the load. The two cannot be told apart. It
    happens once, not on every start.
- **The watchers are never switched off (#358).** Until #358, `TryApplyChanges` was wrapped in
  `Suspend`/`Resume`, which disabled every watcher and enabled it again. Whatever anyone else
  changed in between went unseen, with nothing to catch up on it, and enabling a watcher is not
  instant: on macOS it starts a new event stream, on Linux it adds an inotify watch per directory
  again. Now RM's own writes are reported like any other, and no report is dropped for them.
  `ApplyChangesToDisk` counts the files it writes, and the files behind links, in
  `applyingPaths` while the apply runs, and `FlushPendingChanges` puts a report for such a file
  back for the next flush instead of handling it: in the middle of an apply it would be compared
  with the solution from before it and start a stale second apply. Once the apply is over the
  flush recognises RM's own write — the document already holds the file's text, or the file
  still has the stamp in `ownedLinkTargets` — and applies nothing, while a save someone else made
  to that file in the meantime differs and is applied. An apply can still finish between the
  moment a flush takes its solution and the moment it reads the files; the flush's own apply then
  fails on the moved-on solution, and `FlushMSBuild` puts its reported changes back for the next
  flush instead of flagging a reload — which it still does for a replaced workspace, or a failure
  on a solution nobody moved. The flush used to skip a
  file whose size matched the one recorded at RM's last write, without looking at its text. That
  record was only cleared by a report of that write, and a report arriving during the write never
  got that far; the record stayed and swallowed the next outside edit of the same length. It is
  gone: a recorded size cannot tell RM's text from someone else's.
- **Non-recursive roots adopt new directories.** A directory created or moved under one gets a
  recursive watcher, and the files already in it are reported — `mkdir` and the first write into it
  are milliseconds apart.
- **A never-input directory that appears later splits the watchers (#312).** `npm install`,
  `git init` or a restore into `packages` makes one below a recursive root, where on Linux every
  directory in it would get a watch, for events that are dropped. A second after the first sign
  of one (`SplitSoon`; an install raises thousands of events, and the plan never enters the
  directory, so there is no need to wait for its end) the watchers are planned again, and
  `ReconcileMissedChanges` covers the moment in which the old ones are gone and the new ones not
  yet live, with the limits listed above. The split saves watches and must not cost coverage: it
  is not made when the planner would change to another shape (then not tried again before the
  next reload), and it is taken back when one of its watchers cannot start.
- **A directory that moves is one event.** Nothing is raised for the files in it, so recursive
  roots ask for directory events too. One that arrives has its files reported, as above. One
  that leaves is reported as a delete of its own path, and the flush adds the tracked files below
  that path that went with it (`FilesGoneWith`) — documents, and files only links represent, so
  the documents at those links go too. A file counts as gone when it cannot be found, or when the
  directory no longer exists under exactly the reported name: after a case-only rename on Windows
  or macOS the file still opens under the old spelling. Both halves are needed: a rename inside
  the workspace is one of each, and reporting only the arrival would leave every document of the
  directory there twice. On macOS a case-only rename leaves the document under the old spelling:
  there is one document, and the file opens under that name. The `projects` shape of
  non-recursive roots has no directory events, so a directory moved in or out under it goes
  unnoticed.

A workspace never holds more than 32 watchers: when adopting a directory would pass that, the
watch set plans again instead, which moves it to the `projects` or `fallback` shape.

The plan is recomputed after a reload only when the project or document directories changed, and
edits made while watchers are being replaced are reconciled by timestamp the same way as after
the initial load. A `node_modules` created under a recursive root after the plan was made is still
watched until the next re-plan; its events are dropped as before.

---

*Investigation notes: `files/stage1-findings.md` through `files/stage5-findings.md` in the
session state contain the full per-stage analysis. This document distills the architectural
conclusions.*
