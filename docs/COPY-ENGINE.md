# FastExplorer copy engine — design note

This document is the technical contract for the native engine. It is intentionally
more detailed than the product plan. The implementation will be benchmark-driven:
where a Windows API already does a job well, we wrap it rather than reimplement it.

---

## 1. Goals and non-goals

### Goals

| Goal | Target |
|---|---|
| Large-file throughput | Within 5% of the device's sequential write ceiling; 90–110% of FastCopy on the same hardware |
| Many small files | ≥2× Explorer on NVMe; 90–110% of FastCopy on the reference corpus |
| UI impact | <1.5 logical cores while saturating NVMe; UI stays at 60 fps |
| Memory | <256 MB for a 1M-file plan, excluding OS cache; bounded in-flight bytes |
| Safety | No partial file under the final name; failed move preserves source |
| Metadata | Timestamps, attributes, ACL/EA/ADS (opt-in), links, sparse/compressed where supported |
| Responsiveness | Pause, resume, cancel, per-item retry within 100 ms |
| Portability | Windows 11 x64 first; ARM64 later; no cross-platform abstraction tax |

### Non-goals

- Reimplementing every filesystem or providing a general-purpose backup engine.
- Bit-perfect backup semantics (that is a different product; use VSS/robocopy for
  system-state backup).
- Bypassing antivirus, EDR, or Windows security policy.
- Copying open files that deny read access without VSS. Surface a clear error.
- Resuming partial large-file copies in v1. Safe temp + retry from scratch first;
  restartable copies are a later optimization.

---

## 2. Strategy summary

```
                    ┌──────────────────────────────────────────────┐
                    │                 UI / job API                 │
                    └──────────────────────┬───────────────────────┘
                                           │ enqueue
                    ┌──────────────────────▼───────────────────────┐
                    │ Scanner: enumerate + stat + filter + plan    │
                    │  • GetFileInformationByHandleEx batches      │
                    │  • multi-threaded directory workers          │
                    │  • hardlink/reparse/cloud classification     │
                    └──────────────────────┬───────────────────────┘
                                           │ bounded work queue
                    ┌──────────────────────▼───────────────────────┐
                    │ Device classifier + scheduler                │
                    │  • same physical disk? SSD/HDD? SMB?         │
                    │  • choose small / medium / large path        │
                    │  • cap bytes + handles in flight             │
                    └───────┬──────────────┬──────────────┬────────┘
                            │              │              │
                  ┌─────────▼───┐  ┌───────▼──────┐  ┌────▼─────────┐
                  │ Small path  │  │ Medium path  │  │ Large path   │
                  │ CopyFile2   │  │ buffered     │  │ overlapped   │
                  │ workers     │  │ 1 MiB buffers│  │ direct I/O   │
                  └─────────┬───┘  └───────┬──────┘  └────┬─────────┘
                            └──────────────┴──────────────┘
                                           │
                    ┌──────────────────────▼───────────────────────┐
                    │ Finalizer: metadata + atomic publish         │
                    │  • timestamps, attributes, ACL/EA/ADS        │
                    │  • temp → final name                         │
                    └──────────────────────┬───────────────────────┘
                                           │
                    ┌──────────────────────▼───────────────────────┐
                    │ Verifier (optional) + result journal         │
                    └──────────────────────────────────────────────┘
```

The engine is **not** a single generic `read(); write();` loop. It routes each file
to the cheapest path that can preserve the required semantics.

### The pragmatic shortcut: use `CopyFile2` when it wins

Windows 8+ provides [`CopyFile2`](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-copyfile2),
which already handles:

- preallocation (unless `COPY_FILE_DISABLE_PRE_ALLOCATION`);
- copy offload (ODX/SMB) unless `COPY_FILE_NO_OFFLOAD`;
- alternate data streams, EAs, attributes, and sparse state;
- restartable copies;
- compressed SMB traffic on supported shares;
- progress callbacks.

For many small files, a pool of `CopyFile2` calls with a good scheduler may be
faster than a hand-written synchronous loop, and it is far less code to maintain.
**v1 therefore uses `CopyFile2` as the small/medium-file fast path**, wrapped by our
planner, temp-name policy, conflict handling, and metadata finalizer. The custom
overlapped path is reserved for large files and cases where measurements show a
win. This is not a compromise on the performance goal; it is how we reach it with
less risk.

This decision is backed by the first harness run (see
[`BENCHMARK-RESULTS.md`](BENCHMARK-RESULTS.md)): on a virtual SAS disk, a pool of 8
`CopyFile2` workers was the fastest strategy for 13,500 small files (13.2 s,
1,022 files/s) and for the mixed corpus, and was within noise of the best large-file
result. Unbuffered I/O roughly halved large-file throughput on that device, and 32
workers were 2.4× slower than 8 on small files. Those numbers are **machine-specific
and warm-cache**; they set the direction, not the constants.

`CopyFile2` limitations that force our wrapper:

- no control over chunk size or queue depth;
- no atomic "write to temp then publish" outside our own naming;
- security attributes (ACL/SACL) are not fully copied;
- preallocation may be suboptimal for tiny files;
- no custom handling for reparse points beyond its flags;
- little visibility into per-file scheduling.

---

## 3. Scanner and planner

### 3.1 Enumeration

Use a directory handle plus
[`GetFileInformationByHandleEx`](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getfileinformationbyhandleex)
with `FileIdBothDirectoryRestartInfo` / `FileIdBothDirectoryInfo`, reading 1–4 MiB
batches. This returns multiple entries per syscall and includes:

- name and name length;
- attributes;
- creation/access/write/change times;
- end-of-file and allocation size;
- file ID;
- short name;
- EA size.

Fallback: `FindFirstFileExW(..., FindExInfoBasic, ..., FIND_FIRST_EX_LARGE_FETCH)`
for filesystems that do not support the information class. FastCopy documents the
large-fetch flag as a directory-scan optimization; it is table stakes here.

Rules:

- Open directories with `FILE_FLAG_BACKUP_SEMANTICS` and
  `FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE`.
- Use a bounded number of directory workers (start at 4–8; tune by latency). A
  single top-level directory with 1M children should not serialize the whole plan.
- Do not follow reparse points by default. Record them as link items.
- Detect cycles by `(volume serial, file ID)` for followed links; never rely on
  path strings alone.
- Treat cloud placeholders explicitly: `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`,
  `FILE_ATTRIBUTE_RECALL_ON_OPEN`, `FILE_ATTRIBUTE_OFFLINE`, pinned/unpinned.
  Default policy: copy hydrates; warn if the estimated download is large; offer
  "skip cloud-only files." Never silently hydrate a 2 TB tree.
- Skip `.` and `..`; handle names with trailing spaces/dots via extended paths.
- Emit plan items in batches to keep memory bounded and allow the UI to show a
  plan before I/O starts.

### 3.2 Work item

```cpp
struct WorkItem {
    std::wstring source;        // extended-length path
    std::wstring destination;   // final path
    std::wstring temp;          // sibling temp path
    uint64_t size;
    uint64_t allocationSize;
    FILETIME lastWrite;
    DWORD attributes;
    FileKind kind;              // regular, directory, symlink, junction, hardlink...
    uint32_t flags;             // sparse, compressed, encrypted, cloud, reparse
    uint64_t sourceFileId;      // hardlink detection
    uint32_t volumeSerial;
    ItemAction action;          // copy, skip, delete, link, mkdir
};
```

The plan is immutable once accepted. A conflict decision rewrites only the action
and destination fields before I/O; it never mutates a running item.

### 3.3 Filters and collisions

- Include/exclude wildcard filters, size/date filters, and attribute filters.
- Collision policies: overwrite, skip, copy-if-newer, copy-if-size/date-differs,
  ask, rename (`name (1).ext`), merge directories.
- Preflight counts conflicts and groups identical decisions. Never show 10,000
  modal dialogs.
- Same-file guard: source and destination resolve to the same file ID. If so,
  skip with a clear status (or rename if the user asked for a duplicate).
- Destination-inside-source guard: refuse or require an explicit "copy into
  subfolder" confirmation. Detect with canonical handles, not string prefixes.
- Destination free-space check uses allocation size plus a safety margin; sparse
  and compressed files can use less, but do not promise it.

### 3.4 Path handling

- Convert to extended-length form:
  - local: `\\?\C:\...`
  - UNC: `\\?\UNC\server\share\...`
- Reject `\\?\GLOBALROOT`, device paths, and paths with embedded NULs.
- Preserve trailing dots/spaces; normalize only `.`/`..` segments.
- Keep component length ≤255 UTF-16 code units; total ≤32,767.
- Use handle-based final paths (`GetFinalPathNameByHandleW`) for authorization and
  same-file checks; path strings are for display and creation only.
- Case-insensitive comparison uses `CompareStringOrdinal(..., TRUE)`. Do not use
  `ToLower()` for identity.

---

## 4. Volume and device classification

At job start, classify source and destination. Cache by volume GUID / UNC share.

| Signal | API | Use |
|---|---|---|
| Drive type | `GetDriveTypeW` | fixed, removable, network, CD |
| Filesystem | `GetVolumeInformationW` | NTFS, ReFS, exFAT, FAT32, unknown |
| Volume GUID / serial | `GetVolumeNameForVolumeMountPointW`, `GetVolumeInformationW` | identity, same-volume checks |
| Physical disk | `DeviceIoControl(IOCTL_STORAGE_GET_DEVICE_NUMBER)` | same physical device detection |
| Bus type | `IOCTL_STORAGE_QUERY_PROPERTY` (`StorageDeviceProperty`) | NVMe, SATA, USB, virtual |
| Seek penalty | `StorageDeviceSeekPenaltyProperty` | SSD vs HDD scheduling |
| Sector size | `GetDiskFreeSpaceW` / storage property | direct-I/O alignment |
| SMB share | `WNetGetConnectionW`, UNC parsing | server-side copy, compression |
| Sparse/clone support | probe `FSCTL_SET_SPARSE`, `FSCTL_DUPLICATE_EXTENTS_TO_FILE` | fast paths |
| Integrity level | token query | preallocation/ACL capability |

Scheduling consequences:

- **Same physical HDD:** serialize large read/write streams; do not create
  competing seek patterns. Small files may still use a modest worker pool, but
  cap it. FastCopy's "same HDD" mode is the right mental model.
- **SSD/NVMe:** parallel read and write pipelines, higher queue depth.
- **Network:** 2–8 overlapped requests of 1–2 MiB; respect latency; cap in-flight
  bytes; prefer server-side copy when source and destination are on the same
  server.
- **Removable/SD:** conservative queue depth, no unbuffered I/O by default; some
  card readers mis-handle overlapped I/O.
- **ReFS/Dev Drive:** probe block clone; if supported, a same-volume copy can be
  near-instant and should not read data at all.
- **Cloud-backed:** classify hydration cost before scheduling; do not run 32
  parallel downloads by accident.

---

## 5. I/O paths

### 5.1 Small files (`< 256 KiB`, tune by benchmark)

Use a pool of blocking workers calling `CopyFile2` on a temp destination:

- concurrency start: **8 workers** (measured winner in the first harness run),
  adaptive range 4–32, always capped per physical device;
- no `COPY_FILE_NO_BUFFERING` (per-file setup dominates; OS cache helps);
- `COPY_FILE_DISABLE_PRE_ALLOCATION` for files under 64 KiB, because preallocation
  is often more expensive than the write itself; measure per filesystem;
- `COPY_FILE_NO_OFFLOAD` only when offload is known to be slower or unsupported;
- one temp file per item, then finalize + atomic rename;
- batch directory creation outside the workers (one mkdir per unique parent, with a
  concurrent set to avoid races);
- never allocate a fresh 1 MiB buffer per file; `CopyFile2` manages its own buffers.

Why `CopyFile2` here: it avoids user-mode read/write transitions and handles ADS,
EAs, and attributes. The scheduler's job is to keep enough independent files in
flight to hide per-file latency, without overwhelming the filesystem.

**Contention control:** the engine caps open handles (e.g. 512) and uses a
semaphore per physical device. A single huge directory does not mean 32 workers all
creating files in the same directory at once; that serializes on the directory
lock. Interleave parent directories when possible.

### 5.2 Medium files (`256 KiB – 16 MiB`)

Two candidates, selected by benchmark per filesystem/device:

1. `CopyFile2` with preallocation enabled.
2. A pooled-buffer synchronous loop:
   - 1 MiB buffer from a global pool;
   - `CreateFileW` with `FILE_FLAG_SEQUENTIAL_SCAN`;
   - `ReadFile`/`WriteFile`, handle short reads;
   - `SetEndOfFile` before writing to reserve space;
   - 8–16 workers.

Use the custom loop when `CopyFile2`'s per-call setup or offload probing is
measurably slower, or when we need metadata control it does not provide.

### 5.3 Large files (`> 16 MiB`)

Custom overlapped I/O with IOCP:

- Open source with `FILE_FLAG_SEQUENTIAL_SCAN | FILE_FLAG_OVERLAPPED`.
- Open destination with `FILE_FLAG_OVERLAPPED`; preallocate with
  `SetFileInformationByHandle(FileAllocationInfo)` or `SetEndOfFile`.
- Read/write in **1–4 MiB** blocks, 4–8 outstanding operations per file, 2–4 files
  in flight depending on device. Start at 2 MiB, 8 outstanding, matching FastCopy's
  documented defaults, then tune.
- Use a ring of aligned buffers; issue reads and writes on the same IOCP; keep a
  per-file state machine (`reading`, `writing`, `draining`, `finalizing`).
- `SetFileCompletionNotificationModes(handle, FILE_SKIP_COMPLETION_PORT_ON_SUCCESS)`
  to avoid a completion packet for synchronous completions.
- Batch completions with `GetQueuedCompletionStatusEx`.
- For local NVMe/SSD, test `FILE_FLAG_NO_BUFFERING` with properly aligned buffers
  and sizes. For network, USB, and small files, buffered I/O is usually better.
- Handle the tail: direct-I/O reads/writes must be sector-aligned in offset,
  length, and buffer address. Copy the final partial sector through a buffered
  handle or a padded staging buffer, then `SetEndOfFile` to the exact size.
- Do not `FlushFileBuffers` per block. Flush once at finalize if the user selected
  "safe write"; otherwise let the cache manager write back. Document the trade-off.
- Optional preallocation with `SetFileValidData` is only in the elevated helper:
  it requires `SE_MANAGE_VOLUME_NAME`, is local-volume-only, and can expose stale
  disk data if the process crashes before writing. It must never be enabled for
  sparse files or untrusted destinations, and failed jobs must truncate/delete the
  temp file. Default: **off**.

### 5.4 Same-volume copy and move

- **Move:** `MoveFileExW(MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)` is a
  metadata rename on the same volume. It is effectively instant and atomic. If the
  destination exists, resolve conflict first; do not copy data.
- **Copy:** probe block clone:
  - open source and destination handles;
  - `FSCTL_DUPLICATE_EXTENTS_TO_FILE` with the file's allocated extents;
  - only when source and destination are on the same volume and the filesystem
    supports it (probe at runtime; do not assume NTFS);
  - if it fails with `ERROR_INVALID_FUNCTION` / `ERROR_NOT_SUPPORTED`, fall back
    to the normal path and remember the result for the volume.
- **Hardlinks:** if source has multiple names and the destination is on the same
  volume, create hardlinks for subsequent names; cross-volume, copy independent
  files. Never silently turn a hardlink into a symlink.
- **Sparse:** if both filesystems support sparse files, query allocated ranges and
  write only those ranges; otherwise materialize zeros. `CopyFile2` with
  `COPY_FILE_ENABLE_SPARSE_COPY` (Windows 11 22H2+) may handle this.
- **Compressed/encrypted:** preserve when the destination filesystem supports it;
  otherwise copy the logical data and report the attribute loss. Never mark a file
  compressed/encrypted without verifying the API succeeded.

### 5.5 Network / SMB

- Detect UNC and mapped drives; resolve mapped drives to UNC for classification.
- Same-server/same-share copies: use SMB server-side copy:
  1. `FSCTL_SRV_REQUEST_RESUME_KEY` on the source;
  2. `FSCTL_SRV_COPYCHUNK` (or `FSCTL_SRV_COPYCHUNK_WRITE`) on the destination;
  3. handle partial chunk responses and fall back to normal I/O.
  This avoids pulling bytes through the client.
- For cross-server or unsupported shares, use 2 MiB blocks with 8 outstanding
  requests; cap in-flight bytes to avoid bufferbloat.
- On SMB 3.1.1+, `COPY_FILE_REQUEST_COMPRESSED_TRAFFIC` can help for compressible
  data. Do not enable it for already-compressed media; measure.
- Never send credentials in the job protocol. Rely on the user's existing SMB
  session; surface `ERROR_LOGON_FAILURE` clearly.
- Test with high-latency links; local VM numbers are not representative.

### 5.6 HDD-specific scheduling

On a seek-penalty device:

- one large sequential stream per physical disk, not eight;
- batch small-file operations by directory to reduce seeks;
- avoid interleaving source reads and destination writes across spindles;
- use a larger buffer (4–8 MiB) and fewer outstanding requests;
- if source and destination are the same physical HDD, copy in large sequential
  chunks with a big buffer, matching FastCopy's "same HDD" behavior.

This is where a naive "parallel everything" engine loses badly. Device
classification is not optional.

---

## 6. Metadata and atomic publish

### 6.1 Finalize order

1. Write all data to the temp file.
2. Set file times (`SetFileTime`), then attributes (`SetFileAttributesW`), then
   security (`SetNamedSecurityInfoW`), then EAs/ADS, then compression/encryption.
3. Flush if "safe write" is enabled.
4. Close all handles.
5. Atomically publish: `MoveFileExW(temp, final, MOVEFILE_REPLACE_EXISTING |
   MOVEFILE_WRITE_THROUGH)`.
6. For directories, set timestamps after children are complete (creation order
   means the directory mtime changes while writing).

Set read-only/hidden/system attributes last; clear read-only on an existing
destination before replacement, then restore. Handle `ERROR_ACCESS_DENIED` with a
clear, per-item error; do not abort the whole job.

**Why temp + rename:** a crash, cancellation, or disk-full condition never leaves a
plausible-looking but truncated file at the destination name. The temp name is
sibling-scoped so the rename is same-volume and atomic. Clean stale temp files on
startup only when the job journal proves they belong to an interrupted job.

`ReplaceFileW` is an alternative when replacing an existing file and preserving its
ACL is more important than the source ACL. Evaluate per policy; do not mix the two
silently.

### 6.2 ACL / EA / ADS policy

- **ACL/SACL:** opt-in ("Preserve security"). Requires `READ_CONTROL`,
  `WRITE_DAC`, and often `WRITE_OWNER` / `ACCESS_SYSTEM_SECURITY`. Use
  `GetNamedSecurityInfoW` / `SetNamedSecurityInfoW`; preserve owner/group and DACL;
  SACL only when elevated and explicitly requested. Failures are reported, not
  fatal for data.
- **EAs:** `GetFileInformationByHandleEx(FileFullEaInformation)` /
  `SetFileInformationByHandle(FileFullEaInformation)`. Copy all EAs, including
  `$KERNEL` EAs where permitted.
- **ADS:** enumerate with `FindFirstStreamW` / `FindNextStreamW` or
  `GetFileInformationByHandleEx(FileStreamInfo)`, copy each named stream. Skip
  `:$DATA` (the default stream is the main file). Preserve stream sizes and
  timestamps. `CopyFile2` handles ADS by default; verify with tests.
- **Reparse points:** default preserve the link itself. Open with
  `FILE_FLAG_OPEN_REPARSE_POINT`, read with `FSCTL_GET_REPARSE_POINT`, write with
  `FSCTL_SET_REPARSE_POINT`. Creating symlinks may require privilege; junctions
  do not. Never follow a link unless the user opts in, and then use cycle detection.
- **Hardlinks:** use file IDs from the scanner. Create `CreateHardLinkW` for
  additional names. Only within the same volume. Report cross-volume degradation.
- **Sparse:** `FSCTL_SET_SPARSE` + allocated-range copy. Preserve logical size.
- **Compression:** `FSCTL_GET_COMPRESSION` / `FSCTL_SET_COMPRESSION`; only on
  supporting filesystems. Do not compress already-compressed formats.
- **Encryption (EFS):** preserve when the destination supports it; `CopyFile2`'s
  `COPY_FILE_ALLOW_DECRYPTED_DESTINATION` is a deliberate opt-in, not a default.
- **Cloud attributes:** preserve recall/pin flags where meaningful; do not copy
  "locally available" state as if it were data.

### 6.3 Directory metadata

Create directories before children, but apply their final timestamps after all
children are done. Preserve attributes and ACLs. If a directory is empty and the
filter excluded everything, honor "don't create empty directories."

### 6.4 Verification

Optional and off by default:

- Default hash: xxHash3 128-bit (fast, suitable for corruption detection, not a
  cryptographic authenticity claim).
- Strong mode: SHA-256.
- Re-read the destination with `FILE_FLAG_NO_BUFFERING` where possible to avoid
  verifying the cache instead of the disk; handle alignment. On network shares,
  cache bypass may not be available; document that verification is best-effort.
- Hash while writing is cheaper but cannot detect a source read error that returns
  bad data; "perfect verify" re-reads both source and destination.
- Write the hash and result to the job journal, not an ADS by default (ADS is
  surprising to users). Offer `:fc_verify`-style metadata only as an option.
- On mismatch: keep the temp file, mark the item failed, and offer retry; never
  publish the corrupt file.

### 6.5 Durability

Default behavior is "OS-managed write-back" for speed. "Safe write" flushes file
data before publish and uses `MOVEFILE_WRITE_THROUGH`; it is substantially slower.
Make the choice explicit, persist it, and never claim power-loss durability when
the fast mode is selected.

For move: delete the source only after the destination is published and, if
enabled, verified. For directory moves across volumes, delete source directories
bottom-up only after all children succeeded; leave failed subtrees intact.

---

## 7. Scheduling and concurrency

### 7.1 Queues

- One global planner queue, one ready queue per physical device, one completion
  queue.
- Work stealing within a device, not across devices with different characteristics.
- Bounded queues apply backpressure to the scanner. Do not build a 1M-item plan in
  memory before copying starts unless the user explicitly asks to preview it; stream
  the plan in batches.
- A job has a priority (interactive, background) and an I/O priority hint
  (`FILE_IO_PRIORITY_HINT` via `SetFileInformationByHandle(FileIoPriorityHintInfo)`)
  for background copies.
- The UI can lower priority to "Background" without pausing; this reduces worker
  concurrency and sets low I/O priority.

### 7.2 Concurrency policy

Start conservative and adapt:

```
workers = clamp(4, logicalCores, 16)          // small-file pool
largeInflightBytes = 64 MiB local SSD, 32 MiB network, 8 MiB HDD
largeOutstandingPerFile = 8
openHandleCap = 512
```

Adjust:

- increase small-file workers while p95 per-file latency is below target and the
  device queue is not saturated;
- decrease on `ERROR_TOO_MANY_OPEN_FILES`, sharing violations, or rising latency;
- never exceed the device's in-flight byte cap;
- if the source and destination are the same physical HDD, use one large stream;
- if the destination is a slow USB device, do not let 32 workers queue writes.

Expose a simple "Full speed / Balanced / Background" control. Do not expose 12
knobs in the main UI; put them in advanced settings and persist measured defaults
per volume.

### 7.3 Cancellation and pause

- Job-level atomic cancel flag; per-item cancel token.
- `CancelIoEx` on all outstanding handles for the job; wait for completions; close
  handles; delete temp files (unless "keep partial for resume" is enabled later).
- Pause stops issuing new reads/writes and lets in-flight operations drain; the UI
  shows "Pausing…" until drained, then "Paused."
- Resume restarts from the current item boundary, not mid-block in v1.
- Cancellation must not leave a final-name partial file. Temp files are cleaned up
  or clearly marked.

### 7.4 Progress

- Counters: bytes planned, bytes read, bytes written, files completed, files
  skipped, files failed, current items, elapsed, instantaneous and EMA speed.
- Shared-memory layout: a header with a seqlock/version, per-job counter blocks,
  and a small ring for the last N item errors. The UI reads a consistent snapshot;
  it never calls into the engine for each block.
- Update at 4–10 Hz, not per I/O. Smooth speed over 1–2 seconds; show ETA only
  after enough samples and label it as an estimate.
- For many small files, "files/s" is as important as "MB/s"; show both.
- If verification is enabled, show copy and verify phases separately; do not hide
  verify time inside the headline transfer rate.

---

## 8. Error model

```cpp
enum class ErrorKind {
    None,
    AccessDenied,
    NotFound,
    SharingViolation,
    DiskFull,
    PathTooLong,
    InvalidName,
    ReparsePoint,
    CloudRecall,
    Network,
    IoDevice,
    Cancelled,
    VerifyMismatch,
    Internal,
};
```

Rules:

- Per-item errors never abort the job by default; collect and continue
  ("non-stop" is the default for bulk operations, with a visible error count).
- Retry transient errors (`ERROR_SHARING_VIOLATION`, `ERROR_LOCK_VIOLATION`,
  network timeouts) with exponential backoff, max 3 attempts, jitter.
- Do not retry access denied, disk full, invalid name, or verify mismatch
  indefinitely.
- If the destination runs out of space, stop the job cleanly, keep completed
  items, and report the remaining plan. Do not spin.
- Surface the Win32 error code and a human-readable message; include the path,
  operation, and whether the source was modified.
- If a source file changes during copy (size/time/file ID), mark it "changed during
  copy" and offer retry; do not silently publish a torn snapshot. Open source with
  `FILE_SHARE_READ` and record the initial file ID/size/time; compare at finalize.
- If the destination is on a removable device that disappears, stop the job and
  mark the device offline; preserve the source.

---

## 9. Security model

- Engine runs as the current user, medium integrity by default.
- Named pipe DACL: current user + SYSTEM + Administrators; reject remote clients.
- Validate the client SID and process ID; do not accept arbitrary command lines.
- Optional elevated helper:
  - launched only for preallocation, ACL/SACL, or protected-folder access;
  - narrow, auditable operations; no general "run this copy as admin" pipe;
  - never auto-elevate on startup;
  - separate pipe with a stricter DACL and a one-job lifetime.
- Treat all paths as untrusted:
  - canonicalize with handles;
  - reject device paths and NTFS alternate-data-stream syntax in user-supplied
    destinations unless explicitly supported;
  - do not follow reparse points by default;
  - protect against symlink/junction TOCTOU by opening parent directories with
    `FILE_FLAG_OPEN_REPARSE_POINT` and using handle-relative operations
    (`NtCreateFile` with `RootDirectory`) where needed;
  - verify that the destination is not inside the source after canonicalization.
- `SetFileValidData` is a privileged, stale-data-risk optimization. Off by default;
  only on local volumes; only after full write; delete/truncate on failure.
- Do not log file contents, credentials, or full UNC paths with embedded
  credentials. Redact user names in diagnostics if requested.
- Code signing for the app, engine, and updater. Verify update signatures before
  execution. No auto-update over plain HTTP.
- Fuzz the scanner, path parser, IPC decoder, and metadata parsers (reparse/EAs).

---

## 10. Testing

### Unit / native

- Path normalization: drive, UNC, extended prefix, trailing dots/spaces, Unicode,
  reserved names, >260 chars, embedded NUL rejection.
- Planner: filters, conflicts, same-file guard, destination-inside-source,
  hardlink grouping, reparse handling, cloud policy.
- Scheduler: byte caps, handle caps, same-device serialization, pause/cancel.
- Metadata: timestamps, attributes, ACL, EA, ADS, sparse, compressed, links.
- Error mapping and retry classification.
- Protocol decoder fuzzing.

### Integration (VHD/VHDX test volumes)

Create and mount test VHDs for NTFS, exFAT, and ReFS (where available). Test:

- 10k × 4 KiB, 2k × 64 KiB, 16 × 1 GiB, mixed tree.
- Cross-volume and same-volume; source/destination on same physical disk.
- Long paths, deep nesting, Unicode names, empty files, 0-byte files.
- Read-only/hidden/system files; ACL deny; open/locked files.
- Disk full, unplug during copy, permission change mid-job, path deleted mid-job.
- Symlink loops, junctions, mount points; hardlink sets; ADS/EAs; sparse and
  compressed files; EFS if available.
- UNC/SMB local share with latency/bandwidth shaping; server-side copy path.
- OneDrive/cloud placeholder behavior if a test tenant is available (otherwise
  simulate attributes).

### Performance

- Fixed bare-metal machine (not a shared VM) for release gates.
- Cold cache between runs; document the method. On Windows, dropping the standby
  list requires a privileged tool; otherwise report warm-cache results and label
  them. Never compare a cold run to a warm run.
- Defender on (default) and off (diagnostic only). Report both; do not ship a
  "disable Defender" feature.
- Median of 3–5 runs; report p50/p95 and variance. A single fast run is noise.
- A/B against FastCopy only with a user-supplied licensed copy; never bundle it.
- CI gate: no >10% regression on the reference corpus; alert on >5% for large-file
  throughput.

### Soak / fault injection

- 1M files, 24 hours, repeated pause/resume/cancel.
- Randomly fail allocations, I/O, metadata calls; assert no final-name corruption.
- Kill the engine mid-copy; restart; verify journal recovery and temp cleanup.
- Kill the UI mid-copy; engine continues; new UI reattaches.

---

## 11. Performance budget and tuning order

Do not tune by guesswork. The order that matters:

1. **Correct device classification** (same disk, HDD vs SSD, network).
2. **Concurrency and queue depth** (the largest wins on NVMe and SMB).
3. **I/O size** (1–4 MiB; 2 MiB default for network, 4 MiB for large local).
4. **Avoiding per-file setup** for small files (CopyFile2, batching, directory
   creation outside workers).
5. **Preallocation** for large files on fast local storage.
6. **Offload** (block clone, SMB server-side copy).
7. **Cache policy** (buffered for small, unbuffered for large local).
8. **CPU affinity** (optional; only if measurements show a win; modern schedulers
   usually do fine).
9. **Micro-optimizations** (avoiding allocations, batching completions).

FastCopy's public documentation is a useful sanity check: 2 MiB I/O unit, 8
overlapped requests, OS cache for files under 64 KiB on NTFS / 128 KiB on FAT,
`FIND_FIRST_EX_LARGE_FETCH`, preallocation when elevated, and separate read/write
threads on different physical devices. These are hypotheses to validate on our
target hardware, not commandments.

### Back-of-envelope model

```
time ≈ max(totalBytes / readBandwidth, totalBytes / writeBandwidth)
       + (fileCount × perFileOverhead) / effectiveConcurrency
       + metadataTime
```

For 20,000 × 4 KiB (80 MiB), the transfer itself is trivial; per-file overhead and
directory operations dominate. For 16 × 1 GiB, queue depth and write bandwidth
dominate. The scheduler must recognize the difference.

---

## 12. Public engine API (internal)

```cpp
// Stable, versioned, UI-agnostic. All paths are UTF-16 extended-length.
struct EngineConfig {
    uint32_t abiVersion;
    uint32_t workerLimit;
    uint64_t maxInflightBytes;
    bool verify;
    bool preserveAcl;
    bool preserveEa;
    bool preserveAds;
    bool followReparse;
    bool safeWrite;
    bool elevatedPreallocate;
};

struct JobOptions {
    Operation operation;       // Copy, Move, Delete, Verify
    ConflictPolicy conflict;
    Filter filter;
    uint32_t flags;
};

struct JobSnapshot {
    JobState state;
    uint64_t bytesPlanned;
    uint64_t bytesRead;
    uint64_t bytesWritten;
    uint64_t filesDone;
    uint64_t filesFailed;
    uint64_t filesSkipped;
    double bytesPerSecond;
    double filesPerSecond;
    uint64_t etaSeconds;       // 0 when unknown
};
```

C ABI variant (for an in-process fallback or tests):

```c
typedef struct FeJob* FeJobHandle;
FeJobHandle fe_job_create(const FeJobRequest* request, FeEventSink sink, void* ctx);
void fe_job_pause(FeJobHandle);
void fe_job_resume(FeJobHandle);
void fe_job_cancel(FeJobHandle);
FeJobState fe_job_snapshot(FeJobHandle, FeJobSnapshot* out);
void fe_job_destroy(FeJobHandle);
```

The production UI uses the process boundary; the C ABI exists for native tests and
an emergency in-process mode, not as a second public API.

---

## 13. Open engineering questions

1. Does `CopyFile2` with default preallocation beat our custom preallocation for
   files in the 64 KiB–16 MiB range on the target NVMe? (Benchmark.)
2. On NTFS, is block cloning available through `FSCTL_DUPLICATE_EXTENTS_TO_FILE`
   on the target Windows build? (Probe; do not assume.)
3. What is the actual crossover point where unbuffered I/O beats buffered I/O on
   the target hardware? (Benchmark 1–64 MiB.)
4. Does `SetFileValidData` preallocation produce a measurable win on the target
   device, and can we make its failure mode safe enough? (Elevated spike.)
5. Which metadata order avoids breaking file association/AV scanners? (Test with
   signed/unsigned binaries, Office documents, Git worktrees.)
6. Is a per-user engine process sufficient, or do we need a Windows service for
   protected folders? (Prefer per-user; use an elevated helper only.)
7. How much of Explorer's shell namespace do we need for v1? (Start with Win32
   paths + known folders; measure demand.)
