# Changelog

Notable changes to FastExplorer are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and releases follow
[Semantic Versioning](https://semver.org/). The release workflow copies the
section matching the tag into the GitHub release description, so keep the
entry for a version complete **before** tagging it.

## [Unreleased]

## [0.2.3] - 2026-12-17

### Fixed

- **Update installation no longer fails with a SHA256 error** — the
  verifier looked the checksum up under the local staged file name
  (`FastExplorer-0.2.3.zip`) while SHA256SUMS.txt lists the release asset
  name (`FastExplorer-0.2.3-win-x64.zip`), so every update died with
  "no entry" before installing. Verification now keys on the asset name.
  (The updater downloads the zip and applies it silently through the
  staged swap script; the Setup exe is for manual installs.)
- **MTP devices and storage volumes get proper icons** — the shell cannot
  resolve `\\?\` device-interface chains to an icon, so both rows showed
  a folder. Device rows now draw the CellPhone glyph, storage volumes the
  HardDrive glyph from the system icon font, chosen by path shape at
  listing time (only direct children of a device are its storages;
  deeper MTP folders keep the folder icon).

## [0.2.2] - 2026-12-17

### Fixed

- **MTP devices and storage volumes show their real icon** — shell paths
  (`::{CLSID}` chains) have no extension and no directory on disk, so the
  icon lookup failed and cached an empty image under the shared folder key
  (blank icons for every folder afterwards). Shell paths now get per-path
  cache keys and resolve through the shell's path parser, with the generic
  folder/file icon as a guaranteed fallback — never an empty one.
- **The address bar shows the device and storage names again** — breadcrumb
  chains were rebuilt with collapsed separators, so `\\?\` device paths no
  longer matched the item paths the shell reports and the device segment
  resolved to nothing. Chains are now rebuilt as raw prefixes of the
  original path: `This PC \ Device Name \ Internal Storage \ DCIM \ ...`.
- **Long paths get Explorer's overflow treatment** — the address bar keeps
  the first crumb and as many end-of-path crumbs as fit and collapses the
  middle into a "…" popup listing the hidden segments (click one to
  navigate there), instead of running off-screen.

## [0.2.1] - 2026-12-17

### Fixed

- **MTP storage volumes are reachable** — "Internal storage" / "SD card"
  rows could be listed but not opened: deep device chains
  (`::{CLSID}\\\?\usb#...`) do not parse as a `NameSpace()` argument.
  Folder resolution now climbs the parent recorded while listing and picks
  the child out of its items (with a walk down from This PC for a cold
  start), the same approach every working shell script uses.
- **Address bar on device paths** — raw `::{GUID}` / `\\\?\usb#...` text
  is gone: segments resolve to the shell's title, a registry CLSID name, or
  "Internal Storage" extracted from device SIDs; purely technical levels
  (usb ids, bare GUIDs) are dropped instead of shown.
- **Updater download failure (setup installs)** — the HTTP client's 30 s
  timeout covered the *whole* package body, so the 66 MB zip died on any
  connection slower than ~17 Mbps. Each request now sets its own budget
  (API/text 30 s, package 30 minutes, user cancel still immediate).
- **Updater channel on beta installs** — the build now carries its channel
  (`FastExplorerChannel` in Directory.Build.props, baked in as assembly
  metadata): on first run the updater channel follows the installed
  release's nature instead of defaulting to Stable, migrated once for
  existing settings; an explicit user choice still wins.

### Added

- **Drive check on window activation** — the This PC view re-diffes its
  drive signature whenever the window regains focus, so a change missed by
  a device message or poll tick is caught as soon as the user comes back.

## [0.2.0] - 2026-12-17

### Added

- **Live drive watching** — USB and network drives appear in *This PC* the
  moment they are connected and disappear when they are pulled; the view
  refreshes itself (no restart, no manual F5).
- **Portable devices (MTP/PTP)** — phones, cameras and other devices now show
  up on *This PC* and are fully usable: browse, copy, move, delete, rename,
  create folders, search, and open files (opened files are downloaded to a
  local cache first).
- **Shell transfers** — copies to and from device and namespace folders run
  through the shell's own transfer machinery with the same shelf, pause,
  cancel and skip reporting as engine jobs; the engine keeps its fast path
  for file-system copies.

### Fixed

- Shell folder attributes were parsed as hex, so items could vanish from
  device and namespace listings; they are parsed as the letter flags the
  shell actually reports ("A"rchive, "H"idden, "S"ystem, ...).

## [0.1.1] - 2026-12-16

### Added

- **Windows setup** — `FastExplorer-Setup-0.1.1.exe` installs per-user (no
  admin rights, Start Menu entry, optional desktop icon, standard entry in
  Apps & features) and ships beside the portable zip on every release; the
  archive stays the option for installs without a setup.

## [0.1.0] - 2026-12-16

First public pre-release. Ships on the **Beta** channel; the Stable channel
stays empty until a release is published without the *pre-release* flag.

### Added

- **Shell** — navigation tabs with per-tab history, breadcrumbs plus Ctrl+L
  path entry, navigation rail with pinned folders, This PC with drive sizes,
  tiles and details views with sortable columns, inspector sidebar, light and
  dark Mica Alt themes.
- **Copy engine** — C++20 engine in its own process (named-pipe control,
  shared-memory progress) with a worker pool and the `CopyFile2` fast path;
  staged next to the app in local builds and released packages alike.
- **Transfers** — shelf with per-job progress, pause/resume/cancel, and a
  conflict dialog: nothing is overwritten by default — Replace all / Skip all /
  Cancel, with skipped files counted in the finished message.
- **Search** — instant filter while typing, wildcards (`*.ps1`,
  `report?.txt`), optional subfolder walk with cancellation, and a banner that
  marks the rows as search results.
- **Settings** — grouped dialog for files, transfers and updates; persisted to
  `%LOCALAPPDATA%\FastExplorer\settings.json`.
- **Self-updater** — stable/beta channels fed by GitHub Releases, install with
  SHA256 verification and a staged restart, downgrade through the version
  list, quiet startup hint.
- **Quality** — UiProbe regression suite (light and dark themes), GitHub
  Actions for build artifacts, tag-driven releases with `SHA256SUMS.txt`, and
  a GitHub Pages landing page.

### Fixed

- Palette swap no longer leaves stale colors behind (invisible "This PC"
  label, toolbar buttons that looked inactive).
- Engine move path honours the overwrite flag instead of replacing
  unconditionally; the single-instance listener backs off instead of spinning
  at 100 % CPU; late progress events can no longer overwrite a finished
  transfer's state.

## [0.1.0-beta] - 2026-12-13

Internal spike: engine smoke test, copy-strategy benchmark harness and the
visual prototype this shell was built from. Not published as a release.

[Unreleased]: https://github.com/exusxt/FastExplorer/compare/v0.1.1...HEAD
[0.1.1]: https://github.com/exusxt/FastExplorer/releases/tag/v0.1.1
[0.1.0]: https://github.com/exusxt/FastExplorer/releases/tag/v0.1.0
