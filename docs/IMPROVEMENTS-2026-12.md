# Improvements, December 2026

This round worked through the review plan of 2026-12-03 (score before: 5/10). Durability and
corruption items came first. Every fix has a test that fails on the previous code; the
"evidence on the old code" column says how that was checked. Expected values in the tests come
from the operations the test performed, from the file-format specification or from an exact
brute-force oracle (`tests/Shared/BruteForceOracle.cs`, double precision, independent of the
library's distance kernels), never from Faro's own output.

| # | Item | Status | Tests | Evidence on the old code |
| --- | --- | --- | --- | --- |
| 1 | P1: deleting the HNSW entry point strands later inserts | DONE | `HnswDeleteTests` (8 tests: only node, entry reassignment rule, delete-all, 5 000-operation random churn against the oracle, compact/restore, concurrent add + delete of the entry point, `FaroDb` churn with checkpoint and reopen), `HnswInvariantTests.DeleteEntryPoint_ThenAdd_KeepsEveryLiveNodeReachableOnEveryLayer` | All 9 failed before the fix (searches returned 0 hits; 214 to 1 175 of ~2 800 live nodes unreachable under concurrency without the topology lock). |
| 2 | P1: unchecksummed checkpoint page table | DONE | `CheckpointCorruptionTests.EveryPageTableBitFlip_ThrowsOrYieldsExactData` (every bit of a 10-entry table), `DefinitionWithoutVectorPage_Throws`, `RecoveryReport_ToString_ListsIssues`; `RealisticPersistenceTests` fuzz now also flips table bytes | Probe against the previous commit: 249 of 2 560 single-bit table flips opened without error but with a wrong collection (for example `docs` with 0 records). |
| 3 | P1: mid-log WAL corruption treated as a torn tail | DONE | `WalDurabilityTests.MidLogBitFlip_WithValidRecordsAfter_ThrowsAndKeepsFile`, `MidLogBitFlip_Salvage_ReportsAndPreservesCopy`, `TornLastRecord_IsTruncatedAndReported`, `StructurallyInvalidRecord_StopsReplayAtLastValidPrefix` (corrected), `CrashSimulationTests.CorruptRecordChecksum_WithValidRecordsAfter_IsCorruptionNotATornTail` (corrected) | Probe: a flipped byte in record 11 of 50 opened in strict mode with 10 records, an empty report, and the WAL truncated from 8 157 to 1 709 bytes. |
| 4 | P1: crash between checkpoint rename and WAL reset | DONE | `CheckpointCrashWindowTests` (stale log ignored, stale log with deletes and re-upserts, real crash in a child process through an internal hook, older checkpoint with newer log is corruption) | Probe: drop + re-create of a collection, then the crash window, made open throw `InvalidOperationException: collection 'x' already exists`. |
| 5 | P1: `Durability.Batched` loses acknowledged single upserts on a process kill | DONE | `WalDurabilityTests.BatchedSingleUpserts_SurviveProcessKill` (1 000 upserts then `FailFast` in a child process), `KillDuringSingleUpserts_EveryAcknowledgedKeySurvives` (repeated hard kills; `FARO_CRASH_CYCLES` raises the count) | Probe: 767 of 1 000 acknowledged upserts survived, three runs out of three. |
| 6 | P2: `Delete` is O(total nodes) | DONE | `HnswDeleteCostTests` (reverse index covers every in-edge under churn, replace, compact, restore and concurrent inserts, checked against a full-sweep oracle; nodes examined per delete do not grow from 2k to 20k; Perf trait: median delete at 100k within 3x of 10k), `HnswRecallTests.Hnsw_Clustered50k128d_RecallAfterDeleting10Percent_AtLeast090` (0.988 against the oracle) | Same harness on both trees (32-d, M=16, efC=100, 1 000 deletes): before, 2.9 ms per delete at 20k nodes and 12.7 ms at 100k (4.4x for 5x the nodes); after, 3.1 ms and 3.8 ms (1.2x). BenchmarkDotNet (`IndexDeleteBenchmarks`) on the new code: 2.34 ms and 3.42 ms. At 20k the two are within noise: the remaining cost is re-linking the in-neighbours, which does not depend on the index size. The graph after a fixed delete sequence is identical to the old sweep's (same search fingerprint). |
| 7 | P2: collection lifecycle ergonomics | DONE | `FaroDbTests.CollectionNames_AfterReopen_ListsPersistedCollections`, `GetCollection_AfterReopen_IsNotSilentlyNull`, `VectorOnlyCollection_WithoutSchema_UpsertsSearchesAndReopens`, `ReopenWithDifferentM_ThrowsOrExposesStoredValue` | Probe against the previous commit: (a) `CollectionNames` was `[]` after reopen; (b) `GetCollection("docs")` returned `null` for a stored collection; (c) no `Schema` and no `FullTextField` threw `ArgumentException`; (d) reopening a collection built with `M = 8` accepted `M = 48`, and without `Index` the restored index used the default `M = 16`: the caller's or default tunables were applied to a graph built with other ones. |
| 8 | P2: CI matrix and packaging pipeline | DONE | CI: Ubuntu x64, Windows, macOS and Ubuntu ARM64 legs; `dotnet format --verify-no-changes`; `pack` job that checks the `.nupkg`/`.snupkg` contents; nightly job (`FARO_CRASH_CYCLES=10000`, `FARO_FUZZ_MULTIPLIER=10`). New fuzz: `WalDurabilityTests.RandomWalBitFlips_NeverSilentlyDropCommittedRecords`; `CrashSimulationTests` and the kill loop scale with the multiplier | The old CI ran only Ubuntu and Windows and never packed. |
| 9 | P2: packaging | DONE | `PackagingTests.VersionPrefix_MatchesTopChangelogVersion`, `PackableProjects_ShipReadmeIconDocsAndSymbols` (both packable projects), `Readme_HasAnInstallSection`; the CI `pack` job lists the package contents | The old package held only `lib/*/Faro.dll` and `.xml`, version 0.1.0 against a changelog at 0.7.0. Now 0.8.0-preview with readme, icon, symbols and package validation. Nothing is published. |
| 10 | P2: independent ANN benchmark, ef/recall documentation | PARTIAL (public-dataset run not executed: it needs an 822 MB download, which was not run unattended; the harness and `download-glove.sh` support it) | `HnswRecallTests.Hnsw_Random384d_RecallImprovesWithEf` (5k x 384 random, ef=256 >= 0.95 against the oracle); `benchmarks/Faro.AnnCompare` (Faro vs HNSW.Net vs exact oracle); ef/recall table in `docs/tuning.md` | 5k x 384 random, M=16, efC=200: recall@10 Faro / HNSW.Net = 0.662 / 0.642 at ef=64 and 0.967 / 0.960 at ef=256; HNSW.Net search is 1.5-1.9x faster at equal ef, Faro builds 2.4x faster. Before, the README compared Faro only with itself and did not say how recall depends on ef. |
| 11 | P3: documentation contradictions | DONE | (a) `Checkpoint` XML doc and `docs/tuning.md`; (b) README, README.pt-BR and `docs/file-format.md` now say reopen completes reciprocal links and re-links unreachable nodes, so results can differ slightly from before the reopen; `UpsertBatch` documented as not atomic; `*Async` documented as thread-pool wrappers. Documentation only; README samples stay compiled by the Roslyn README test | Making restore reproduce the in-memory graph exactly was not attempted: completing links is what repairs one-sided WAL edges. |
| 12 | P3: error messages and diagnostics | DONE | (a) `CheckpointCorruptionTests.RecoveryReport_ToString_ListsIssues`; (b) `FaroCollectionTests.RangeOnKeywordField_MessageNamesFieldKind`; (c) `FaroDbTests.OpenTwice_ThrowsLockedException`, `OpenWhileAnotherProcessHoldsIt_ThrowsLockedException` (child process through `Faro.CrashWorker hold-open`); (d) `HnswIndex.Count` doc says it includes deleted nodes and points to `LiveCount` (doc only, no rename) | Probe against the previous commit: (b) the message named the internal index type (`payload field 'tenant' has kind TermIndex; expected Numeric for this filter`), not the schema kind and the operation; (c) a second open in the same process threw a raw sharing-violation `IOException` on the `.wal` file (Windows). On Linux and macOS .NET emulates the share mode with an advisory lock, so the same behaviour is expected there; that case was not run. |

## Notes

- **Format version 2.** Items 2 and 4 needed new header fields, so the checkpoint and WAL
  formats moved to version 2 (see `docs/file-format.md`). Version 1 files still open.
- **Power-loss caveat for item 3.** A crash during an append can only damage the last record, so
  "a bad frame followed by a valid frame" means damage, not a crash. On a power loss, a file
  system without ordered writes could in principle persist a later block before an earlier one;
  that case is reported as corruption (strict mode refuses to open; salvage keeps the prefix and
  a `.wal.corrupt` copy) rather than silently dropped.
- **Directory fsync (known limitation, not fixed).** .NET has no portable way to fsync a
  directory, so on Linux a power loss right after a checkpoint can lose the rename while the WAL
  reset survives. The generation check then sees a log newer than the checkpoint and reports
  corruption instead of replaying it onto the wrong base; it does not recover the lost records.
  Fixing this needs a native `fsync` of the directory handle.
- **Flaky test observed in the baseline run.** `ConcurrentUpsert_SameKey_IsAtomic` failed once
  in the first full run on the previous code and passed 12 times in isolation. The topology lock
  added for item 1 serialises `Replace` against inserts, which removes the most likely race.
- **Single-writer lock on Linux and macOS.** .NET implements `FileShare.None` there with an
  advisory `flock`, so the `.lock` file stops other Faro processes, not arbitrary tools that
  write the files directly.
- **ANN comparison on a public dataset not run.** `benchmarks/Faro.AnnCompare` reads GloVe text
  and TEXMEX `.fvecs`, and `download-glove.sh` fetches GloVe 6B (about 822 MB). That download
  was not run in this round, so the published table covers synthetic 384-d data only.
- **HNSW.Net searches faster.** At equal ef it answers 1.5 to 1.9 times more queries per
  second; Faro's recall is equal or slightly higher and it builds faster. Search speed was not
  part of this round.
- **Nightly job validated locally at reduced size only.** Pushes do not trigger it. The same
  command with `FARO_CRASH_CYCLES=30` and `FARO_FUZZ_MULTIPLIER=10` passed (25 tests, 32 s). One
  kill/reopen cycle took about 0.53 s locally, so 10 000 cycles take about 90 minutes there,
  inside the job's 330-minute limit with room for a slower runner. Wall-clock timing tests
  (`Category=Perf`) run only in that job.

## Independent review follow-up

| Finding | Status | Test |
|---------|--------|------|
| `README.md:5` said "Status — Milestone 7" (and README.pt-BR "Marco 7") while `Directory.Build.props` builds 0.8.0 | DONE | `PackagingTests.Readme_StatusLineNamesTheCurrentVersion` (both READMEs): the status line must contain the `VersionPrefix` and no milestone number. It failed on the old READMEs. |
