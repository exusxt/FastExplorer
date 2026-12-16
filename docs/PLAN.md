# FastExplorer — product and architecture plan

> A Windows-only file manager with a calm, translucent Fluent shell, real tabs,
> and a copy engine built for NVMe and many-small-file workloads.

**Status:** pre-alpha / architecture baseline. No application binary yet.
The visual direction is in [`design/prototype.html`](../design/prototype.html), and the
copy-strategy harness is in [`bench/`](../bench/).

![FastExplorer visual direction](../design/prototype-dark.png)

---

## 1. Why this exists

Windows Explorer is a good general-purpose shell and a poor high-throughput file
manager. Its copy path is optimized for compatibility and safety, not for saturating
an NVMe array or moving tens of thousands of small files. FastCopy proved that a
focused Windows copy engine can be several times faster than Explorer on the same
hardware, particularly with many files and high-speed SSDs.

The opportunity is not "FastCopy with a prettier window." It is a **file manager
whose everyday interactions and its bulk operations are designed together**:

- tabs that preserve place and selection, not just paths;
- a UI that stays responsive while the engine moves terabytes;
- one queue that owns copy, move, delete, verify, and conflict resolution;
- a copy engine that picks a different strategy for 4 KiB files, 8 GiB files,
  SMB shares, and same-volume moves;
- a visual language that belongs on Windows 11 instead of fighting it.

### Product principles

1. **Fast by architecture, not by micro-optimization.** Correct scheduling, I/O
   size, queue depth, and offload matter more than saving a branch.
2. **Calm surface, dense information.** The default view is quiet; power is one
   keystroke away.
3. **Never lie about progress.** No fake percentages, no vanishing errors, no
   "completed" before metadata is committed.
4. **Safe by default.** A failed copy never leaves a half-written file under the
   real name. A failed move never deletes the source.
5. **Windows-native.** Win32, COM, DWM, NTFS/ReFS semantics, long paths, ACLs,
   alternate data streams, and the Windows shell are first-class concerns.
6. **Composable, not a monolith.** The UI must be able to crash and restart
   without killing a copy job. The engine must be testable without WPF.

### Non-goals for v1

- Cross-platform support.
- Replacing the entire Windows shell (taskbar, desktop, Start) or hijacking
  Explorer's default copy/paste globally.
- Archive browsing (ZIP/7z) and cloud-provider virtual folders.
- A plugin ecosystem.
- Being a byte-for-byte clone of Explorer's UI.

---

## 2. Decisions at a glance

| Area | Decision | Why |
|---|---|---|
| OS baseline | **Windows 11 23H2+ for v1**; Windows 10 fallback can be added later | Mica, modern DWM, and current file APIs without carrying a second visual system |
| UI stack | **WPF on .NET 10 (x64)** + **WPF-UI 4.x** | Mature Win32/COM interop, excellent virtualization, native Mica/Acrylic support, MIT-licensed Fluent controls |
| UI pattern | MVVM with `CommunityToolkit.Mvvm` | Source-generated, low-ceremony, testable |
| Copy engine | **Native C++20, separate process** | Direct control of overlapped I/O, IOCP, unbuffered I/O, metadata, offload; crash isolation; optional elevation |
| Engine/UI link | Named pipe for commands/events + shared memory for progress counters | No UI marshalling in the hot path; jobs survive UI restarts |
| Default renderer | DWM **Mica Alt** system backdrop, never `AllowsTransparency` | Real system material, hardware composited, correct with high contrast and power settings |
| File model | Win32 paths first; COM shell namespace behind an interface | Ship local/UNC quickly; add This PC, Recycle Bin, and virtual folders without rewriting the UI |
| Verification | Optional xxHash3 (default) or SHA-256, off by default | Fast, strong enough for transfer verification, no cost when unused |
| License | MIT for our code; dependencies must be MIT/BSD/Apache-2.0 | Clean commercial distribution; no GPL contamination |

### Why WPF rather than WinUI 3

WinUI 3 is the natural "modern Windows" choice, and Files demonstrates that it can
produce a beautiful file manager. For this product, WPF wins on the constraints that
matter most:

- **Custom chrome and material control.** A file manager needs a dense title bar,
  tab strip, command bar, and panes that compose with DWM materials. WPF plus a
  small amount of DWM interop gives precise control and predictable behavior.
- **Mature shell interop.** Drag/drop, `IShellFolder`, context menus, icon
  extraction, and owner-drawn surfaces are well-trodden in WPF.
- **Virtualization and startup.** WPF's virtualized list is proven at 100k+ rows;
  startup is fast and deployment is simple (unpackaged or MSIX).
- **WPF-UI closes the design gap.** It provides Fluent controls, Mica/Acrylic
  backdrops, Snackbar, dialogs, and navigation without us rebuilding a design
  system. It is MIT licensed.

The trade-off: WPF does not give WinUI's automatic Fluent motion or the newest
controls. We will build the few custom controls we need (tab strip, breadcrumb,
transfer shelf, file grid) and keep animation purposeful. The **copy engine is
independent of this choice**, so a later UI migration is possible without touching
the fast path.

### Why a separate native engine process

An in-process C++ DLL called via P/Invoke is simpler for a prototype, but it couples
the fast path to the UI's lifetime and address space. The production shape should be:

```
FastExplorer.exe (WPF, .NET 10, x64)
   │  named pipe: commands + events (JSON, length-prefixed)
   │  shared memory: lock-free progress counters
   ▼
FastExplorer.Engine.exe (C++20, no UI, per-user)
   ├─ scanner / planner
   ├─ volume + filesystem classifier
   ├─ scheduler + IOCP I/O workers
   ├─ metadata finalizer
   ├─ verifier
   └─ optional elevated helper for preallocation/ACL operations
```

Benefits: a native crash cannot take down the browser; closing the window does not
cancel a job; the engine can run at a different integrity level; native code can be
fuzzed and benchmarked headlessly; and the IPC contract is small enough to version.
The cost is a process boundary and a protocol, both contained in
`FastExplorer.Engine.Client`.

---

## 3. User experience

### 3.1 Shell layout

```
┌─────────────────────────────────────────────────────────────────────────────┐
│ brand   [ Projects × ] [ Downloads × ] [ Design refs × ]  +      Mica  ─ □ × │
├───────────────┬───────────────────────────────────────────────┬─────────────┤
│ Jump to…      │  ← → ↑   This PC / Studio / Northstar   Search │  Inspector  │
│               ├───────────────────────────────────────────────┤             │
│ Workspace     │  Northstar   12 items · 2.41 GB       Modified↓│  preview    │
│  Home         │  ───────────────────────────────────────────  │  metadata   │
│  Desktop      │  Name              Modified      Type    Size  │  actions    │
│  Documents    │  ▸ 01 — Brand…     Today 09:42   Folder    —   │             │
│  Downloads    │  ▸ 02 — Product    Today 09:41   Folder    —   │             │
│  Pictures     │  ▪ hero@2x.png     Today 09:40   PNG    18.7MB│             │
│               │  ▪ launch-plan.md  Today 09:38   MD      24KB │             │
│ Pinned        │  …                                            │             │
│  Northstar    │                                               │             │
│  Archive 2025 │  ┌─────────────────────────────────────────┐  │             │
│               │  │ ↓ Copying to Studio (D:)          68%  │  │             │
│ Local disk C: │  │ 3,842 files · 18.4 / 27.1 GB           │  │             │
│ Studio D:     │  │ 3.42 GB/s · 12,486 files/s · 00:04     │  │             │
│               │  └─────────────────────────────────────────┘  │             │
├───────────────┴───────────────────────────────────────────────┴─────────────┤
│ 12 items · 1 selected        Engine: Direct I/O · 8 streams     Mica Alt     │
└─────────────────────────────────────────────────────────────────────────────┘
```

The transfer shelf floats above the file list and collapses to a single status
chip. It is not a modal dialog: browsing and queueing must continue during a copy.
The inspector is optional and remembers its width per tab. The navigation rail can
collapse to icons for narrow windows.

### 3.2 Tabs

Each tab is a **navigation session**, not a `TabItem` wrapping a path:

```csharp
sealed class TabSession
{
    public string Id { get; }
    public NavigationHistory History { get; }
    public SortDescription Sort { get; }
    public ViewMode ViewMode { get; }
    public IReadOnlySet<string> Selection { get; }
    public double ScrollOffset { get; }
    public bool IsPinned { get; }
}
```

- New tab: `Ctrl+T`; close: `Ctrl+W`; reopen: `Ctrl+Shift+T`.
- Switch: `Ctrl+Tab` / `Ctrl+Shift+Tab`, plus direct `Ctrl+1…8`, `Ctrl+9` last.
- Drag to reorder. Tear-off into a new window is phase 3.
- Right-click tab: duplicate, pin, close others, close to the right, copy path.
- Each tab preserves back/forward history, sort, filter, view mode, selection, and
  scroll position.
- A tab never owns a copy job; the global operation queue does. Closing a tab cannot
  cancel a transfer.

### 3.3 Views and interactions

- **Details**, **compact list**, **grid**, and **gallery** (preview-forward).
- Column header sort, resize, reorder, and hide; "group by" kind/date/size.
- Type-ahead selection, incremental search, and `Ctrl+F` find-in-folder.
- Inline rename (`F2`), new folder (`Ctrl+Shift+N`), properties (`Alt+Enter`).
- Rubber-band selection, `Shift` range, `Ctrl` toggle, `Ctrl+A`, invert.
- Keyboard-first command palette (`Ctrl+K`) for commands, paths, and recent folders.
- Quick Look-style preview on `Space`; do not block the UI while decoding.
- Drag/drop with `CF_HDROP` and `Preferred DropEffect`; right-drag gives
  copy/move/link choices; dropping onto a tab activates the tab.
- Context menu is the real Windows shell menu (extended verbs included) plus a
  FastExplorer section for queue actions.
- Breadcrumb segments accept drops and show sibling folders on click.

### 3.4 Visual system: "Graphite glass"

- **Material:** Mica Alt as the window backdrop; content surfaces use a low-opacity
  tint and 1px hairline. Acrylic only for flyouts and the transfer shelf. No blur
  on scrolling content and no nested blur.
- **Palette:** graphite/smoke neutrals, one cool mint accent (`#79E6D6` in dark),
  amber for caution/progress fan-out. Color is information, not decoration.
- **Type:** Segoe UI Variable; 12 px base UI, 11.5 px file rows, 13 px section
  titles. Tabular figures for sizes, speeds, and counts.
- **Shape:** 7–11 px radii, 1 px borders, restrained shadows. The active row uses a
  2 px accent rule and a 10% tint, not a saturated fill.
- **Density:** comfortable (36 px rows) and compact (28 px); persisted per view.
- **Motion:** 120–180 ms for selection/pane transitions; no animation when
  "Animation effects" is off or the window is not foreground. Progress uses a
  steady bar, not a shimmer.
- **Accessibility:** full keyboard paths, visible focus, 4.5:1 text contrast,
  high-contrast theme, reduced transparency, and screen-reader names for rows,
  tabs, and progress.

**Transparency rule:** Mica is a system backdrop, not an alpha-blended WPF window.
`AllowsTransparency="True"` is forbidden: it forces software rendering, breaks
airspace, and destroys text clarity. On Windows 11, use
`DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_MAINWINDOW)` through
WPF-UI's `FluentWindow`. On unsupported systems or when transparency is disabled,
fall back to a solid graphite surface. Never fake blur with a screenshot.

### 3.5 First-run and trust

- No account, no telemetry by default. Optional local diagnostics export.
- Explain elevated mode once: preallocation, ACL/SACL copying, and access to
  protected folders. Never auto-elevate for ordinary copies.
- Show what will happen before a destructive sync/move; default is merge with
  conflict prompts, not silent overwrite.
- The operation log is human-readable and exportable.

---

## 4. Architecture

### 4.1 Projects

```
FastExplorer.sln
src/
  FastExplorer.App/              WPF views, styles, composition root
  FastExplorer.Core/             domain models, tabs, queue, settings, commands
  FastExplorer.Engine.Client/    IPC client, progress aggregation, job facade
  FastExplorer.Shell/            Win32/COM shell interop, icons, context menus
  FastExplorer.Engine/           C++20 engine executable (no UI)
tests/
  FastExplorer.Core.Tests/
  FastExplorer.Engine.Tests/     native unit/integration tests
  FastExplorer.Bench/            copy-strategy harness (see bench/)
docs/
design/
```

### 4.2 UI composition

- `AppHost` builds services (settings, engine client, shell service, icon cache,
  operation queue).
- `MainWindow` owns the tab host, navigation rail, command bar, transfer shelf.
- `TabHostViewModel` owns `TabSession`s and the active session. Tabs are rendered by
  an `ItemsControl` with a custom virtualizing panel; do not use `TabControl` for
  the main surface because it keeps every tab's visual tree alive.
- `FileListViewModel` exposes a data-virtualized collection. Metadata and icons are
  loaded in batches off the UI thread; the row template binds to immutable
  `FileItemViewModel`s.
- `OperationQueueViewModel` mirrors engine jobs. It is the single source of truth
  for progress and errors; views never poll the engine directly.
- `ShellService` wraps `IShellItemImageFactory`, `SHGetFileInfo`, `IShellFolder`,
  and context-menu COM objects. It must never run on the UI thread for large
  folders.

### 4.3 Engine client contract

Transport: one named pipe per user session,
`\\.\pipe\FastExplorer.Engine.{userSid}` with a DACL limited to the current user and
admins. Messages are length-prefixed UTF-8 JSON for control (low frequency) and a
shared-memory block for counters (high frequency).

```text
UI → engine
  hello            { protocolVersion, clientId }
  enqueue          { jobId, op, sources[], destination, options }
  pause/resume     { jobId }
  cancel           { jobId }
  retry            { jobId, itemIds[] }
  query            { jobId }
  subscribe        { jobId }

engine → UI
  accepted         { jobId }
  planReady        { jobId, files, directories, bytes, conflicts }
  progress         (shared memory, 4–10 Hz)
  itemError        { jobId, path, code, message, retryable }
  conflict         { jobId, path, kind, options[] }
  completed        { jobId, copied, skipped, failed, bytes, elapsed }
  engineState      { version, elevated, volumes[] }
```

Protocol rules: versioned from day one; unknown fields ignored; every job has a
stable ID; no path is ever logged with credentials; the engine validates all paths
and never trusts the UI for authorization.

### 4.4 Threading and lifetime

- UI thread: composition, input, virtualization, animations.
- UI background: shell metadata, icon decoding, thumbnail cache, search.
- Engine: scanner threads, a scheduler, IOCP workers, a finalizer pool, and a
  verifier. No UI callbacks in the hot path.
- Progress counters are atomics in shared memory; the UI samples them on a timer.
- The engine stays alive for a grace period after the last window closes if jobs
  are active, then exits. A tray icon indicates background work.
- A single engine instance per user serializes jobs that contend for the same
  physical device, while allowing independent devices to run in parallel.

### 4.5 Storage and settings

- Settings in `%LocalAppData%\FastExplorer\settings.json`, schema-versioned,
  atomic writes, no secrets.
- Operation history in a small SQLite database (WAL) for restart/reattach and
  recent destinations. SQLite is optional for v1; JSONL is enough until history
  grows.
- Thumbnail/icon cache under `%LocalAppData%\FastExplorer\Cache`, size-capped and
  safe to delete.
- Logs rotate; never log file contents, only paths and error codes.

---

## 5. Copy-engine strategy

The full design is in [`COPY-ENGINE.md`](COPY-ENGINE.md). The short version:

1. **Scan** the tree with large directory buffers and multiple directory workers.
2. **Classify** source and destination: volume, filesystem, physical device, bus,
   network share, reparse/cloud state.
3. **Plan** a bounded work queue with collision policy, filters, and metadata.
4. **Schedule** by size and device:
   - small files: many lightweight workers, OS cache, no preallocation;
   - medium files: buffered copy with pooled 1 MiB buffers;
   - large files: overlapped/direct I/O, several in-flight blocks per file;
   - same volume: rename or block clone where supported;
   - SMB: server-side copy offload where supported.
5. **Finalize** timestamps, attributes, ACLs, EAs, ADS, links, and then atomically
   publish the destination name.
6. **Verify** optionally with xxHash3, re-reading from disk with cache bypass.
7. **Report** per-file results and a resumable operation record.

**Evidence so far:** the first benchmark run (warm cache, Windows VM) made
`CopyFile2` with 8 workers the clear winner for small and mixed corpora, showed that
32 workers are far worse than 8, and showed that unbuffered I/O halves large-file
throughput on that device. These results shaped the v1 plan: `CopyFile2` is the
small/medium fast path, concurrency is capped and measured, and unbuffered I/O is
never global. Full numbers and caveats: [`BENCHMARK-RESULTS.md`](BENCHMARK-RESULTS.md).

The engine's public performance target is not "faster than Explorer in a demo." It
is a reproducible matrix: 90–110% of FastCopy's throughput on the same machine for
the reference corpora, with lower UI impact and stronger crash safety.

---

## 6. Reuse assessment

### Adopt

| Component | License | Use |
|---|---|---|
| **WPF-UI 4.x** | MIT | Fluent controls, Mica/Acrylic window, dialogs, Snackbar, navigation |
| **CommunityToolkit.Mvvm 8.x** | MIT | Observable properties, commands, messaging |
| **Microsoft.Extensions.DependencyInjection / Hosting** | MIT | Composition, configuration, logging |
| **Vanara.PInvoke** (selective) | MIT | Shell/Win32 wrappers where they save risky interop; keep the I/O hot path native |
| **xxHash** | BSD-2-Clause | Optional verification hashing |
| **SQLite** (if history DB) | Public domain | Operation history, only if needed |

### Reference, do not fork

| Project | License | Verdict |
|---|---|---|
| **Files** | MIT | Excellent UX/architecture reference for tabs and operations, but WinUI 3 + large coupled surface. Do not vendor wholesale; reuse ideas with attribution. |
| **WPF-UI Gallery** | MIT | Patterns and control usage, not application code. |
| **FastCopy** | Proprietary EULA | **No code reuse.** EULA prohibits reverse engineering; source is not published. Use only public documentation and black-box benchmarking. |
| **TeraCopy** | Proprietary | No reuse. |
| **Robocopy** | Windows component | Do not embed or redistribute; invoking it as an external process is a compatibility fallback at best, not the engine. |

### Rejected for v1

- **WinUI 3**: viable alternative, but custom chrome, material composition, and
  shell interop cost more for this specific app. Revisit after v1 if the team
  standardizes on Windows App SDK.
- **Avalonia**: cross-platform abstraction is unnecessary weight for a
  Windows-only shell replacement.
- **Electron/WebView UI**: memory, startup, and native drag/drop/file-list
  performance are the wrong trade-offs.
- **libuv / generic async runtimes**: Windows IOCP and file semantics are the
  product; use them directly.

---

## 7. Delivery plan

Effort assumes one experienced Windows developer with design support. Multiply
calendar time for a smaller/part-time team; do not compress the test phases.

### Phase 0 — Decisions and de-risking (1–2 weeks)

- Confirm OS baseline, distribution, license, and whether default-handler
  integration is in scope.
- Run the benchmark harness on target hardware, including an optional local
  FastCopy A/B (user-supplied binary).
- Build a throwaway WPF Mica/tab/file-list shell and measure 10k-row scrolling.
- Prototype the engine IPC and a 10k-small-file copy.
- **Exit criteria:** Mica works with custom chrome; 10k rows scroll at 60 fps;
  engine can saturate the test NVMe on large files; no architectural blocker.

### Phase 1 — Browsable shell (3–4 weeks)

- Tab host, navigation history, breadcrumb, command bar, details/list/grid.
- Local drives, known folders, UNC paths, long paths.
- File operations through a C# baseline engine (`CopyFile2`/`CopyFileEx` worker
  pool) so UX can be tested before the native engine lands.
- Selection, rename, new folder, delete-to-recycle-bin, drag/drop, context menu.
- Settings, themes, high contrast, keyboard map.

### Phase 2 — Native engine v1 (4–6 weeks)

- Scanner, planner, volume classifier, scheduler.
- Small-file and large-file paths, same-volume rename, safe temp + atomic publish.
- Metadata: timestamps, attributes, ACL/EA/ADS (opt-in), reparse points.
- Pause/resume/cancel, conflicts, retries, per-item errors, operation history.
- Shared-memory progress and named-pipe protocol.
- Test matrix: NTFS, exFAT, ReFS/Dev Drive, UNC/SMB, USB, VHD.

### Phase 3 — Performance and shell depth (4–6 weeks)

- Direct I/O tuning, preallocation, SMB server-side copy, block clone where
  available, optional elevated mode.
- Search (indexed and fallback), preview pane, thumbnail cache, archive read-only.
- Shell namespace: This PC, Recycle Bin, Libraries, Network.
- Tab tear-off, dual pane, saved layouts.
- Installer, code signing, auto-update, crash reporting (opt-in).

### Phase 4 — Hardening (continuous)

- 1M-file and 24-hour soak tests; fault injection (disk full, unplug, access
  denied, path too long, symlink loops).
- Accessibility audit; localization scaffolding.
- Security review of named pipe ACLs, path canonicalization, update signing.
- Performance regression gate in CI on a fixed VM.

---

## 8. Acceptance criteria

### UX

- Cold start to interactive under 400 ms on a modern SSD (unpackaged, warm OS).
- 10,000-row folder: first paint under 150 ms; scroll at 60 fps at 1440p.
- Every command reachable by keyboard; focus never trapped.
- Mica and high-contrast modes both legible; transparency can be disabled.
- No UI thread I/O; no blocking dialog during a transfer.

### Copy engine

- Reference corpora: 10k × 4 KiB, 2k × 64 KiB, 16 × 1 GiB, mixed 100 GB.
- Target: **90–110% of FastCopy throughput** on the same hardware and filesystem,
  measured cold-cache, Defender on, median of 3 runs. This is a goal, not a
  guarantee; publish the actual matrix.
- Large-file throughput within 5% of the device's sequential write ceiling.
- Many-small-file throughput at least 2× Explorer on NVMe; ideally 3×+.
- CPU below 1.5 logical cores while saturating NVMe; UI remains responsive.
- Memory bounded: <256 MB for a 1M-file plan, excluding file cache.
- Zero data-loss bugs in fault injection. A cancelled copy leaves no final-name
  partial file. A failed move leaves the source intact.
- Metadata parity tests pass for timestamps, attributes, ACLs, ADS, EAs, links,
  sparse/compressed files, and long paths.

### Reliability

- Engine crash does not lose the operation record; UI can restart and reattach.
- Power loss during copy leaves either the old destination or a clearly named
  temp file, never a corrupt file under the destination name.
- Update package is signed; engine binary is signed; pipe ACL is current-user only.

---

## 9. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| "FastCopy parity" is hardware- and filesystem-dependent | Wrong expectations | Publish a benchmark matrix; define target corpora; A/B on user hardware |
| Native engine doubles the code surface | Slower delivery, more bugs | Small IPC contract, native unit tests, fuzzing, C# baseline fallback |
| Windows shell namespace is deep | Scope creep | v1 = Win32 paths + known folders; COM namespace behind an interface |
| Antivirus scans dominate small-file copies | Cannot hit targets on some machines | Measure with Defender on; surface the cost; document exclusions; never bypass AV |
| Cloud placeholders trigger downloads | Surprising network/disk use | Detect recall attributes; warn/skip/recall policy |
| WPF material limitations | Visual compromise | Mica via DWM, no per-pixel window alpha, test high contrast and RDP |
| Elevation prompts erode trust | Users disable the app | Ordinary copies never elevate; explain the optional turbo mode |
| Symlink/junction traversal | Data copied outside the selected tree | Default: preserve links, never follow; explicit "follow links" option with cycle detection |
| Named pipe impersonation | Local privilege issue | Current-user DACL, validate client PID/SID, no arbitrary command execution |

---

## 10. Open decisions

These need an owner before Phase 1:

1. **Minimum OS:** Windows 11 23H2+ only, or Windows 10 22H2 too?
   Recommendation: Windows 11 first; add a solid fallback only if the audience
   demands it.
2. **Distribution:** unpackaged signed installer (simplest, full shell access) vs
   MSIX (clean update/uninstall, more shell restrictions). Recommendation:
   unpackaged x64 installer for v1, MSIX later if Store distribution matters.
3. **Default-handler ambition:** in-app file manager only, Explorer context-menu
   integration, or attempting to become the default folder handler? Recommendation:
   ship the app + "Open in FastExplorer" first; do not hijack system copy/paste.
4. **Elevated turbo mode:** include preallocation/ACL operations behind an explicit
   opt-in? Recommendation: yes, but separate process and clearly labelled.
5. **Commercial model:** MIT open source, open-core, or paid? This determines
   dependency and signing choices.
6. **Team language:** is C++20 acceptable for the engine, or should the first
   engine be C# to ship faster? Recommendation: C# baseline in Phase 1, native
   engine in Phase 2; keep the contract identical.

---

## 11. References

- FastCopy product and documented I/O behavior: <https://fastcopy.jp/>
- FastCopy help (I/O units, overlapped I/O, preallocation, caching thresholds):
  <https://fastcopy.jp/help/fastcopy_eng.htm>
- FastCopy EULA (proprietary; reverse engineering prohibited):
  <https://fastcopy.jp/help/fastcopy_eng.htm#license>
- `CopyFile2` and `COPYFILE2_EXTENDED_PARAMETERS`:
  <https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-copyfile2>
- `CopyFileExW`:
  <https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-copyfileexw>
- WPF-UI (MIT): <https://github.com/lepoco/wpfui>
- Files (MIT): <https://github.com/files-community/Files>
- Vanara (MIT): <https://github.com/dahall/Vanara>
