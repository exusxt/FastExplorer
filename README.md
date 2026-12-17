# FastExplorer

[![build](https://github.com/exusxt/FastExplorer/actions/workflows/build.yml/badge.svg)](https://github.com/exusxt/FastExplorer/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/exusxt/FastExplorer?include_prereleases)](https://github.com/exusxt/FastExplorer/releases)
[![license](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

**A Windows-only file manager with a translucent Fluent shell, real tabs, and a
copy engine built for NVMe and many-small-file workloads.**

![FastExplorer (light)](docs/screenshots/app-light.png)

![FastExplorer (dark)](docs/screenshots/app-dark.png)

> **Status:** `0.1.0` is available as a **pre-release** (Beta channel). The app
> runs, copies with the native engine, and updates itself — see below.

## Download

Two packages per release:

- **Setup** — `FastExplorer-Setup-x.y.z.exe`, per-user install (no admin
  rights), Start Menu entry and a normal "Uninstall" entry in Apps &
  features. Recommended.
- **Portable** — `FastExplorer-x.y.z-win-x64.zip`, unpack it anywhere and run
  `FastExplorer.exe`; no installer, no traces outside its own folder.

Both are on the [releases page](https://github.com/exusxt/FastExplorer/releases)
and `SHA256SUMS.txt` covers them.

The landing page on [GitHub Pages](https://exusxt.github.io/FastExplorer/) always
links the current package.

### Channels & the updater

Settings → **Updates** manages versions:

| Channel | What you get |
|---|---|
| **Stable** | Only releases marked as normal releases on GitHub |
| **Beta** | The newest build of the project — pre-releases included (a superset of stable) |

- **Switching a channel** immediately fetches the newest release of that
  channel and offers it for install.
- **Install** downloads the release zip, verifies it against the published
  `SHA256SUMS.txt`, then restarts into the new version (a staged script swaps
  the files after the app exits — settings and files are untouched).
- **All versions…** lists every release of the channel, older ones included —
  pick any of them to **downgrade**.
- An optional startup check only hints in the status bar when your channel has
  something newer; nothing downloads without you asking.

The release's *pre-release* flag on GitHub is the single source of truth for the
channels: tick/untick it on the releases page to move a release between them.

## The bet

Explorer is optimized for compatibility, not throughput. FastCopy proved that a
focused Windows copy engine can be several times faster on the same hardware,
especially with many small files and fast SSDs. But FastCopy is a copy utility with
a 2005-era interface, and modern file managers such as Files are beautiful but do
not treat the copy engine as the product's core.

FastExplorer combines the two: a calm, keyboard-first **WPF + Fluent** shell with
**Mica Alt** transparency and real navigation tabs, and a **native C++20 copy
engine** in its own process (named pipe control/events + shared-memory progress).

## What works today

- **Tabs** with breadcrumbs, back/forward history, navigation rail with pinned
  folders, "This PC" with drive sizes, tiles/details views with sortable columns.
- **Glass shell**: Mica Alt backdrop, light/dark palette that follows Windows.
- **Transfers**: the native engine (C++20, worker pool, `CopyFile2` fast path)
  behind a transfer shelf with per-job progress, pause/resume/cancel, and a
  **conflict dialog** — nothing is overwritten by default; "Replace all" /
  "Skip all" / "Cancel", and skipped files are counted in the result line.
- **Search**: instant filter of the current folder as you type, wildcards
  (`*.ps1`, `report?.txt`), an optional **search subfolders** walk, and a banner
  that makes it visible when the rows are search results.
- **Settings**, clipboard copy/move (drag & drop, Ctrl+C/X/V), context menus,
  keyboard-first navigation (Alt+←/→, Ctrl+L to type a path, F5).
- **Self-updating** with stable/beta channels and downgrades, as described above.

## Build from source

Prerequisites: **.NET 10 SDK** and **CMake** with a C++ compiler
(Visual Studio 2022 Build Tools on CI; MinGW-w64 + Ninja also works).

```powershell
# 1. native engine -> out/engine/bin/FastExplorer.Engine.exe
cmake -S src/FastExplorer.Engine.Native -B out/engine
cmake --build out/engine --config Release

# 2. the app (stages the engine next to the exe automatically)
dotnet build src/FastExplorer.App/FastExplorer.csproj -c Release
dotnet run --project src/FastExplorer.App/FastExplorer.csproj -c Release
```

UI regression probe (headless-friendly, asserts the shell, search, transfer and
updater flows; renders PNGs into the given folder):

```powershell
dotnet run --project tools/UiProbe/UiProbe.csproj -c Release -- artifacts/probe light
```

## Releases & CI

Full release notes live in [`CHANGELOG.md`](CHANGELOG.md) — the release
workflow copies the matching `## [x.y.z]` section into the GitHub release
description, so that file is the single source of truth for what changed.

| Workflow | Trigger | What it does |
|---|---|---|
| [`build.yml`](.github/workflows/build.yml) | push / PR to `main` | engine + app + runnable `FastExplorer-ci-win-x64.zip` + Windows setup installer artifact |
| [`release.yml`](.github/workflows/release.yml) | tag `v*` | self-contained zip + Windows setup installer + `SHA256SUMS.txt`, published as a GitHub release (0.x and `-beta` tags are marked *pre-release* → Beta channel) |
| [`pages.yml`](.github/workflows/pages.yml) | push to `main` (docs), release published | deploys [`docs/`](docs/) to GitHub Pages with the current download link |

To cut a release:

```powershell
# 1. move the [Unreleased] items into a new "## [x.y.z] - date" section
#    in CHANGELOG.md and commit
# 2. tag - the workflow builds and publishes, using that section as the
#    release description
git tag v0.1.0
git push origin v0.1.0
```

The build's release channel is baked in via `FastExplorerChannel` in
[`Directory.Build.props`](Directory.Build.props) (`beta` for 0.x): the app
defaults the updater channel to it on first run, so a beta install offers
beta releases without any manual switch. Flip it to `stable` when cutting
the first stable release.

## Design decisions

| Area | Choice |
|---|---|
| OS | Windows 11 23H2+ first (Mica, modern DWM); Windows 10 fallback later |
| UI | WPF on .NET 10 x64, WPF-UI 4.x (MIT), CommunityToolkit.Mvvm |
| Engine | C++20, separate process, IOCP + overlapped/direct I/O + `CopyFile2` fast path |
| UI ↔ engine | Named pipe (control/events) + shared memory (progress counters) |
| Material | DWM Mica Alt; no `AllowsTransparency`; solid fallback |
| License | MIT for our code; permissive dependencies only |

Read the full reasoning in [`docs/PLAN.md`](docs/PLAN.md) and the engine contract
in [`docs/COPY-ENGINE.md`](docs/COPY-ENGINE.md).

## Benchmarks

The strategy harness behind the engine:

```powershell
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick
```

**First findings** (warm cache, one VM — see
[`docs/BENCHMARK-RESULTS.md`](docs/BENCHMARK-RESULTS.md)):

- `CopyFile2` with **8 workers** won both small and mixed corpora (13,500 small
  files in 13.2 s ≈ 1,022 files/s; 2.6× faster than sequential).
- **32 workers** was 2.4× slower than 8 — concurrency must be measured and capped.
- `COPY_FILE_NO_BUFFERING` roughly **halved** large-file throughput on this device.

> Benchmark numbers are machine-specific; these are from a Windows VM and are
> suitable for **relative** strategy comparison, not marketing claims.

## Repository map

```
src/
  FastExplorer.App/        WPF shell (views, view models, themes, updater UI)
  FastExplorer.Core/       file system, clipboard, settings, update service
  FastExplorer.Engine.Native/  C++20 copy engine (CMake)
tools/
  UiProbe/                 UI regression probe (assertions + PNG renders)
bench/                     copy-strategy benchmark harness
docs/                      plan, engine contract, benchmarks, GitHub Pages site
installer/                 Windows setup (Inno Setup 6)
design/                    interactive visual prototype (design/prototype.html)
```

## Reuse policy

- **Adopt:** WPF-UI (MIT), CommunityToolkit.Mvvm (MIT), selective Vanara (MIT),
  xxHash (BSD) for optional verification.
- **Reference, do not vendor:** Files (MIT) for UX/architecture patterns; its
  WinUI 3 surface is too coupled for wholesale reuse.
- **Do not reuse:** FastCopy is proprietary and its EULA prohibits reverse
  engineering. We learn only from its public documentation and black-box
  benchmarks. TeraCopy is proprietary. Robocopy is a Windows component, not an
  embeddable library.

## License

MIT. See [`LICENSE`](LICENSE).
