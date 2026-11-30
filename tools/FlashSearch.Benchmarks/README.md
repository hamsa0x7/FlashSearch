# FlashSearch search benchmark

This dependency-free harness measures the production file-system indexer and
search engine against a generated, disposable dataset. It disables Windows
Search, MFT enumeration, persisted roots, and watchers so runs measure the same
directory-walk fallback and query implementation on every machine.

From the repository root, run:

```powershell
dotnet run -c Release -f net10.0-windows --project tools/FlashSearch.Benchmarks/FlashSearch.Benchmarks.csproj -- --files 10000
```

Pass `--windows-search` to include the Windows Search provider. The report marks
the provider as enabled, measures total search latency, and records per-query
provider completion, timeout, cancellation, result-count, and median elapsed
time data. A generated dataset may not be present in the Windows Search catalog,
so a zero result count does not by itself prove the provider is unavailable.

Use `--dataset <path> --files <known count>` to reuse an existing generated
fixture. This skips dataset creation and leaves the fixture untouched.
Use `--mft` to attempt read-only NTFS enumeration. Check both
`MftRequested` and `DirectoryWalkObserved` before treating a run as an MFT
measurement.

Use `--snapshot` to include the first snapshot write in the indexing time and
time five new engine instances from construction through the first broad query.
The harness checks that each reopen returns the expected counts without a
filesystem scan. These are in-process engine timings on a warm OS cache.
They exclude process launch, WPF rendering and watcher startup.

Use `--files 1000 --content` to test the production content query against
approximately 4 KB per file. The fixture mixes TXT, Markdown, C# and JSON
extensions and places one case-insensitive match in the dataset. The harness
reports warm content-query timing and checks that it finds exactly one file.

Use `--files 10000 --filesystem-checks` for a disposable fixture with live
watchers. It measures 1,000 creates and 1,000 renames, checks visible and stale
paths, and records whether a full-root walk occurred. It times the production
preview reader and verifies an exclusive open after each read. The timing
excludes image decoding and WPF presentation.

Use `--worker FlashSearch-Portable/FlashSearch.exe` to run five rejected
archive requests followed by successful archives in isolated workers. It
records startup-to-pipe-connection and startup-to-archive separately. A sandbox
that blocks current-user named pipes reports the error in JSON.

`ArenaCapacityBytes` includes the filename pool, records and filename-filter
capacity. It excludes managed lookup tables and the rest of the process.

The default dataset contains 10,000 empty files. `--files` accepts 1 through
2,000,000 files. Every run writes a unique dataset and `benchmark.json` under
`.benchmarks/`; the harness never deletes prior runs. The report includes index
duration, indexed item count, working set and managed heap immediately after
indexing and again after queries, and 12 warm-query samples with
min/median/P95/max timings and result counts. Run the
same command on the same machine and storage for before/after comparisons.

The harness does not measure rendered WPF scrolling; that remains a separate
interactive UI measurement.
