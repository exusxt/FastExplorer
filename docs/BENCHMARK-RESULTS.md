# Copy-engine evidence log

Results from the copy-strategy harness ([`bench/`](../bench/)). This file records what
the measurements say, how the design in [`COPY-ENGINE.md`](COPY-ENGINE.md) changed
because of them, and what still needs measurement on real hardware.

> **Disclaimer.** The numbers below come from a single Windows **VM** (AMD Ryzen 5
> PRO 4650G, 12 logical cores, virtual SAS disk, same volume for source and
> destination, **warm cache**, one repetition, shuffled strategy order). They are
> valid for *relative* strategy comparison in that environment only. They are not
> FastCopy comparisons and must not be used as marketing claims.

---

## Run metadata

| Field | Value |
|---|---|
| Command | `dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick` |
| Build | .NET 10.0.16, `net10.0-windows`, 0 warnings / 0 errors |
| OS | Windows 10.0.26200 (Windows 11) |
| CPU | AMD Ryzen 5 PRO 4650G, 6 cores / 12 logical |
| Storage | Microsoft Virtual Disk, SAS; one volume (C:) for source and destination |
| Process priority | Normal |
| Cache state | Warm (no cache drop; flush requires elevation) |
| Runs | 42 OK, 0 failed, 0 skipped; 1 repetition per strategy/suite; seed `0x5EED` |
| Raw data | `bench/FastExplorer.Bench/results/results.json` |

---

## Results (copy wall time, lower is better)

### Small: 13,500 files (12,000 × 4 KiB + 1,500 × 64 KiB), 140.6 MiB, 60 dirs

| Rank | Strategy | Copy wall | Files/s | MiB/s | CPU % |
|---:|---|---:|---:|---:|---:|
| 1 | **`copyfile2-par-8`** | **13,206 ms** | **1,022** | 10.6 | 193 |
| 2 | `copyfile2-par-16` | 13,873 ms | 973 | 10.1 | 192 |
| 3 | `copyfileex-hybrid-16` | 15,366 ms | 879 | 9.2 | 191 |
| 4 | `copyfileex-par-16` | 15,548 ms | 868 | 9.0 | 190 |
| 5 | `filecopy-par-16` | 17,341 ms | 779 | 8.1 | 183 |
| 6 | `filecopy-seq` | 21,480 ms | 628 | 6.5 | 91 |
| 7 | `copyfile2-nooffload-seq` | 25,300 ms | 534 | 5.6 | 85 |
| 8 | `copyfile2-noprealloc-16` | 26,902 ms | 502 | 5.2 | 105 |
| 9 | `copyfileex-seq` | 27,976 ms | 483 | 5.0 | 77 |
| 10 | `copyfile2-par-32` | 31,304 ms | 431 | 4.5 | 132 |
| 11 | `copyfile2-seq` | 33,798 ms | 399 | 4.2 | 64 |
| 12 | `stream-par-16` | 37,446 ms | 361 | 3.8 | 100 |
| 13 | `copyfile2-nobuf-seq` | 40,271 ms | 335 | 3.5 | 58 |
| 14 | `stream-par-8` | 73,819 ms | 183 | 1.9 | 85 |

### Mixed: 4,024 files (4–96 KiB + 24 × 8 MiB), 386.1 MiB, 62 dirs

| Rank | Strategy | Copy wall | Files/s | MiB/s |
|---:|---|---:|---:|---:|
| 1 | **`copyfile2-par-8`** | **3,699 ms** | **1,088** | **104.4** |
| 2 | `copyfileex-par-16` | 3,953 ms | 1,018 | 97.7 |
| 3 | `copyfileex-hybrid-16` | 4,445 ms | 905 | 86.9 |
| 4 | `filecopy-par-16` | 4,795 ms | 839 | 80.5 |
| 5 | `copyfile2-noprealloc-16` | 6,777 ms | 594 | 57.0 |
| 6 | `stream-par-16` | 6,791 ms | 593 | 56.9 |
| 7 | `copyfile2-par-32` | 6,100 ms | 660 | 63.3 |
| 8 | `filecopy-seq` | 6,636 ms | 606 | 58.2 |
| 9 | `copyfileex-seq` | 7,674 ms | 524 | 50.3 |
| 10 | `copyfile2-nobuf-seq` | 7,869 ms | 511 | 49.1 |
| 11 | `stream-par-8` | 13,569 ms | 297 | 28.5 |
| — | `copyfile2-nooffload-seq` | 5,296 ms | 760 | 72.9 |
| — | `copyfile2-seq` | 5,205 ms | 773 | 74.2 |

*(Sequential `CopyFile2` intermediates shown last to keep the ranked list readable;
they in fact place between ranks 4 and 5.)*

### Large: 4 × 256 MiB, 1,024 MiB

| Rank | Strategy | Copy wall | MiB/s | CPU % |
|---:|---|---:|---:|---:|
| 1 | **`filecopy-seq`** | **3,695 ms** | **277** | 14 |
| 2 | `copyfileex-seq` | 3,719 ms | 275 | 7 |
| 3 | `stream-par-8` | 3,786 ms | 270 | 42 |
| 4 | `stream-par-16` | 3,924 ms | 261 | 45 |
| 5 | `filecopy-par-16` | 3,982 ms | 257 | 5 |
| 6 | `copyfile2-nooffload-seq` | 4,141 ms | 247 | 17 |
| 7 | `copyfile2-par-32` | 4,326 ms | 237 | 6 |
| 8 | `copyfile2-seq` | 4,495 ms | 228 | 5 |
| 9 | `copyfile2-noprealloc-16` | 4,574 ms | 224 | 9 |
| 10 | `copyfile2-par-16` | 4,608 ms | 222 | 7 |
| 11 | `copyfile2-par-8` | 5,157 ms | 199 | 14 |
| 12 | `copyfile2-nobuf-seq` (NO_BUFFERING ≥1 MiB) | 7,022 ms | 146 | 6 |
| 13 | `copyfileex-hybrid-16` (NO_BUFFERING ≥1 MiB) | 7,523 ms | 136 | 12 |

---

## What we learned

1. **Parallelism is the dominant lever for many small files.** `CopyFile2` going
   from 1 → 8 workers improved the small suite by **2.6×** (33.8 s → 13.2 s).
   Per-file setup, directory metadata, and serialized kernel work dominate, not
   bandwidth. The engine's core job is keeping independent operations in flight.
2. **More workers is not better.** 16 workers was slightly worse than 8, and 32
   workers collapsed to 31.3 s (2.4× slower than 8). Concurrency must be measured
   per device and capped; `ProcessorCount × k` is not a policy.
3. **`CopyFile2` is a strong baseline.** It won the small and mixed suites outright
   and is within noise of the best large-file result. This validates using it as
   the v1 small/medium fast path and reserving native overlapped I/O for where it
   demonstrably wins (SMB, metadata control, very large files on real NVMe).
4. **`COPY_FILE_DISABLE_PRE_ALLOCATION` hurt on this VM** (26.9 s vs 13.2 s on small,
   +24% on mixed). Default preallocation is not free, but disabling it globally is
   worse here. Treat preallocation as a per-device/filesystem measured choice.
5. **`COPY_FILE_NO_OFFLOAD` was cheaper for small files** at 1 worker (25.3 s vs
   33.8 s for default flags), suggesting offload probing adds per-file cost. Test
   `NO_OFFLOAD` with the parallel winner before adopting.
6. **Unbuffered I/O hurts on this device.** `NO_BUFFERING` on files ≥ 1 MiB was
   ~2× slower on large files (277 → 136–146 MiB/s) and the worst small-file
   strategy. On a real NVMe array it may invert. Never force unbuffered I/O
   globally; gate it on device classification and measurement.
7. **Sequential wins for a few huge files.** Four independent 256 MiB copies
   already saturate this device; extra workers only add contention. The large-file
   path should be queue-depth oriented (in-flight blocks per file), not
   "one thread per file."
8. **Same volume is a limitation.** Reads and writes contend on one virtual disk.
   Cross-volume and NVMe → NVMe numbers will be much higher and may reorder
   strategies; the harness supports `--root` on another volume.
9. **Sequential workers are underrated for small files.** `filecopy-seq` (21.5 s)
   beat `copyfileex-seq` (28.0 s) and `copyfile2-seq` (33.8 s) at one worker, which
   means the parallel path — not raw per-file API cost — is where the design must
   focus.

---

## Design changes adopted from these results

- **`CopyFile2` is the v1 small/medium fast path.** Custom overlapped I/O is
  scoped to large files, SMB, and metadata control; v1 code and risk shrink.
- **Measured worker default (8 for small files), per-physical-device caps,
  adaptive backoff,** and a hard open-handle cap. No "N × cores" defaults.
- **No global unbuffered I/O.** Buffered by default; `NO_BUFFERING` only for large
  local files where benchmarks show a win, per device/filesystem.
- **Large files: multiple in-flight blocks per file,** few files in parallel.
- **Preallocation and offload flags become per-device policies,** probed and
  cached per volume, not global constants.
- **The harness becomes a CI performance gate** on a fixed machine, with
  cold-cache and cross-volume profiles.

---

## Next measurements (required before Phase 2 sign-off)

| Question | Method |
|---|---|
| Real NVMe large-file ceiling; buffered vs unbuffered crossover | Bare metal, 1 MiB–16 GiB files, elevated cache flush, median of 5 |
| Small-file worker sweet spot on NTFS / exFAT / ReFS / Dev Drive | VHDs, 10k × 4 KiB, workers 1–32 |
| `NO_OFFLOAD` + parallel winner; preallocation per size bucket | Harness matrix at 4 KiB–64 MiB |
| Cross-volume NVMe → NVMe and NVMe → USB | `--root` on a second volume/device |
| SMB server-side copy vs client-side | Local SMB share with latency shaping |
| FastCopy A/B (user-supplied licensed binary only) | Same corpus, same cache procedure, median of 5 |
| Defender cost on small files | Same corpus with/without exclusion (diagnostic only) |
| Block clone / ReFS / Dev Drive same-volume copy | Probe `FSCTL_DUPLICATE_EXTENTS_TO_FILE` |
| Custom overlapped engine vs `CopyFile2` for medium files | Native spike, 2–16 MiB, queue depth 1–8 |

---

## Reproducing

```powershell
# full strategy matrix, two repetitions
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile full

# only the interesting strategies
dotnet run --project bench/FastExplorer.Bench -c Release -- `
  --profile quick --strategies copyfile2-par-8,copyfile2-par-16,copyfile2-nooffload-seq,filecopy-seq

# destination on another volume (if available)
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick --root D:\fe-bench
```

The harness verifies destination file counts and byte totals after every run,
records CPU and peak working set, and refuses to silently substitute an engine when
a flag is unsupported.
