# FastExplorer copy benchmark

Self-contained Windows benchmark that compares in-process file-copy strategies on
the current machine. It has no NuGet dependencies and is intentionally isolated in
`bench/` so experimental copy-engine work does not touch the application.

The numbers produced by this harness are **machine-specific**. They depend on the
CPU, virtual SAS disk, filesystem, Windows build, filter drivers/antivirus, free
space, and current cache state. Do not treat one machine's ranking as universal.
The checked-in `FastExplorer.Bench/results/results.json` (when present) is the
output of one local run, not a specification.

## Requirements

- Windows 10/11 or Windows Server with CopyFile2 support
- .NET 10 SDK
- Enough free space for the generated corpus plus the largest single-suite
  destination (the harness preflights free space and warns when it is low)

## Build

```powershell
dotnet build bench/FastExplorer.Bench -c Release
```

## Run

Quick profile (default strategy subset, one repetition):

```powershell
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick
```

Full profile (all strategies, two repetitions, larger small/mixed corpora):

```powershell
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile full
```

Useful options:

```text
--profile quick|full    Corpus/profile (default: quick)
--strategies a,b,c      Run only the named strategies
--root <dir>            Parent directory for the unique benchmark temp root
--keep                  Keep corpus and per-run destinations, print temp path
--list                  List profiles, strategies, flags, and quick defaults
--flush-cache           Attempt SetSystemFileCacheSize flush before each repetition
--settle-seconds <s>    Idle time after a cache flush request (default 10)
--help                  Show usage
```

`--flush-cache` normally fails with Win32 error 5 because
`SetSystemFileCacheSize` requires `SeIncreaseQuotaPrivilege` (an elevated
process); the harness prints the resolved state and then records warm-cache runs
with that caveat in `results.json`. Run the benchmark from an elevated shell if
you want the flush to take effect; even then, standby memory and device caches
are not reset.

Examples:

```powershell
dotnet run --project bench/FastExplorer.Bench -c Release -- --list
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick --strategies copyfile2-par-16,stream-par-16
dotnet run --project bench/FastExplorer.Bench -c Release -- --profile quick --keep --root D:\bench-temp
```

The benchmark creates a unique temp directory under `%TEMP%` (or under `--root`),
generates the corpus once, and deletes each fresh destination after its run. On
exit all temp data is deleted unless `--keep` is specified; the kept path is
printed. Source data for all baselines is retained until the suite finishes.
Cleanup time is not included in any timing.

## Corpus

| Suite | Quick corpus | Full corpus |
| --- | --- | --- |
| small | 12,000 x 4 KiB + 1,500 x 64 KiB in ~60 dirs, ~141 MiB | 2x file counts, ~281 MiB |
| mixed | 4,000 files 4-96 KiB + 24 x 8 MiB, nested dirs, ~390 MiB | 2x file counts, ~780 MiB |
| large | 4 x 256 MiB, 1,024 MiB | unchanged, 1,024 MiB |

The full profile generates about 2.0 GiB of source data, under the 2.5 GB safety
limit. Memory stays small on RAM-constrained VMs: the corpus lives on disk, the
generator streams from one shared 1 MiB pseudo-random block, and each stream
worker holds a single 1 MiB pooled buffer (peak working set stays below ~80 MiB
for 16 workers). File contents come from a fixed pseudo-random block and deterministic
per-file offsets. File sizes and mixed-suite directory assignments are drawn
from a fixed-seed generator, so repeated runs use the same corpus shape.

The source corpus is enumerated before each run with a separate stopwatch. That
**discovery time** is reported but is not part of **copy wall time**. Copy wall
time includes creation of the destination root/directories, all file copies, and
worker startup. Verification and destination deletion happen after the copy
stopwatch is stopped.

## Strategies

Full profile runs all 17 strategies. Quick profile runs the following 14 and
leaves out `filecopy-par-8`, `copyfileex-par-8`, and
`copyfile2-noprealloc-nooffload-16` as redundant for a first pass; they remain
available through `--strategies`.

| Strategy | Engine | Workers / flags |
| --- | --- | --- |
| filecopy-seq | `System.IO.File.Copy` | 1, no flags |
| filecopy-par-8 / par-16 | `System.IO.File.Copy` | 8 / 16 |
| copyfileex-seq | `CopyFileExW` | 1, flags 0 |
| copyfileex-par-8 / par-16 | `CopyFileExW` | 8 / 16, flags 0 |
| copyfileex-hybrid-16 | `CopyFileExW` | 16, `COPY_FILE_NO_BUFFERING` only for files >= 1 MiB |
| copyfile2-seq | `CopyFile2` | 1, flags 0 |
| copyfile2-par-8 / par-16 / par-32 | `CopyFile2` | 8 / 16 / 32, flags 0 |
| copyfile2-noprealloc-16 | `CopyFile2` | 16, `COPY_FILE_DISABLE_PRE_ALLOCATION` |
| copyfile2-nooffload-seq | `CopyFile2` | 1, `COPY_FILE_NO_OFFLOAD` |
| copyfile2-nobuf-seq | `CopyFile2` | 1, `COPY_FILE_NO_BUFFERING` only for files >= 1 MiB |
| copyfile2-noprealloc-nooffload-16 | `CopyFile2` | 16, disable-preallocation + no-offload |
| stream-par-8 / par-16 | custom `FileStream` copy | 8 / 16, 1 MiB pooled buffer, `SequentialScan` |

`COPY_FILE_NO_BUFFERING` is never applied to files below 1 MiB. For the two
"nobuf"/hybrid strategies those small files are copied with flags 0. Worker pools
are dedicated threads; each file is copied exactly once with no progress callback.
Destination directories are created once each during the measured copy phase.

CopyFile2 uses the five-field `COPYFILE2_EXTENDED_PARAMETERS` layout (including
`dwSize`) and checks the returned HRESULT. Failures are reported with the HRESULT
and Win32 message. If a flag or API is unsupported during warmup, the strategy is
skipped with a visible reason instead of hanging or silently substituting a
different engine. No fallback is performed silently.

## Measurement details

For each run the harness records:

- discovery time in milliseconds
- copy wall time in milliseconds
- files/s and MiB/s (copy wall time basis)
- process CPU % (100% = one full logical core; can exceed 100%)
- peak working set sampled approximately every 20 ms during the copy
- bytes and file count copied
- destination file-count/total-byte verification result
- strategy parameters, repetition number, and randomized order position

The strategy order is shuffled within each suite (and repetition) using fixed seed
`0x5EED`. Tables are printed grouped by suite in execution order. The output also
contains machine info, free space, OS/runtime, process priority, whether source and
destination are on the same volume, and a warm/cold-cache warning.

All runs are **warm-cache**. This harness does not drop the Windows file cache or
the volume cache. Source files are read repeatedly from the same disk while
destinations are created on the same volume, so reads and writes contend and
small-file runs are strongly affected by filesystem metadata caching. Use a
cache-dropping or separate-volume design before making cold-cache claims.

## Results

JSON results are written atomically to a stable path:

```text
bench/FastExplorer.Bench/results/results.json
```

The file includes profile, seed, machine snapshot, selected strategy parameters,
corpus descriptions, every run (timings, order, repetition, CPU, working set,
verification, destination path, note), skipped strategies with reasons, and a
per-suite ranking. It is suitable for diffing or loading with a script.

Console output includes one table per suite and a winners summary. "Winner" means
lowest mean copy wall time across successful repetitions; throughput is derived
from copy wall time and is not directly comparable across suites of different
file-size profiles.

## Exit codes

- `0`: benchmark completed; all recorded runs were successful (skips for
  unsupported flags/APIs may still be present and are listed)
- `1`: one or more copy/verification runs failed, or the benchmark aborted
- `2`: invalid command-line arguments

Verification compares destination file count and total byte size after every run
and prints a loud `VERIFY FAILURE` if either differs from the discovery plan.
