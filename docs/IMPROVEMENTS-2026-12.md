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
| 6 | P2: `Delete` is O(total nodes) | IN PROGRESS | | |
| 7 | P2: collection lifecycle ergonomics | IN PROGRESS | | |
| 8 | P2: CI matrix and packaging pipeline | IN PROGRESS | | |
| 9 | P2: packaging | IN PROGRESS | | |
| 10 | P2: independent ANN benchmark, ef/recall documentation | IN PROGRESS | | |
| 11 | P3: documentation contradictions | PARTIAL | (a) done: `Checkpoint` XML doc and `docs/tuning.md` | |
| 12 | P3: error messages and diagnostics | PARTIAL | (a) done: `CheckpointCorruptionTests.RecoveryReport_ToString_ListsIssues` | |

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
