# Faro independent audit, December 2026

Reviewed [SPEC.md](../SPEC.md), both root READMEs, the connector README, the architecture, tuning, and file-format guides, the previous review reports, and the CI workflow. The earlier fixes served as context. The regressions below use hand-derived arithmetic, the documented binary layouts, Unicode data, the VectorData contract, and synthetic inputs. Checks against the original tree reproduced the initial set of failures, including wrong checkpoint scores, silent lost writes, incorrect paging, and rejected or mis-scored valid inputs.

## Findings

| ID | Severity | Location | Description | Fix | Regression |
| --- | --- | --- | --- | --- | --- |
| F01 | High | `FaroDb.Checkpoint`, `HnswIndex.RebindMappedVectors` | A reopened collection retained old vector offsets when checkpoint pages moved. An unchanged one-hot vector returned an unrelated score after adding a collection and checkpointing. | Rebind mapped nodes by id using the newly installed page offsets. | `CheckpointRebindsMappedVectorsWhenPagesMove` |
| F02 | High | `FaroDb.Checkpoint` | Failure to create the temporary checkpoint left live readers pointing at a disposed mapping. | Keep the old map until replacement begins. Reopen the old map if the rename fails. | `CheckpointWriteFailureKeepsPreviousMappingUsable` |
| F03 | High | `FaroDbCollection.Index` | A search through the exposed HNSW index bypassed the checkpoint read gate. | Back database-owned indexes with the database gate for operations that read mapped vectors. | `ExposedIndexSearchHoldsTheDatabaseReadGate` |
| F04 | High | `WalFile.Scan` | Recovery missed a complete frame between mid-log damage and a torn final frame. Strict open discarded the complete frame. Recovery also buffered the whole log and cloned each frame. | Stream records with 64-bit offsets. Search for complete frames through subsequent damage and bound checksum work. Strict recovery preserves uncertain logs. | `ValidFrameBetweenDamageAndTornTailPreventsTruncation`, existing crash and WAL fuzz tests |
| F05 | High | `FaroDb.Replay`, `Checkpoint.Read`, `ByteReader` | A valid checksum concealed malformed bodies, including a WAL record owned by the wrong node and an incomplete BM25 page. Some counts were used for allocation before checking remaining bytes. | Validate frame ownership, key encoding, trailing bytes, page structure, and count bounds before using them. | `ChecksumValidUpsertWithMismatchedOwnerFailsDuringOpen`, `ChecksumValidMalformedTextPageIsCorruption`, existing checkpoint corruption tests |
| F06 | High | `Checkpoint.Write` | A valid WAL prefix from concurrent inserts could have missing lower ids. A checkpoint written from that prefix could fail on its next open. | Write missing slots as unkeyed tombstones and preserve surviving ids. | `CheckpointCanPersistAWalPrefixWithOutOfOrderInsertIds` |
| F07 | High | `FaroDbCollection`, `FaroDb.GetOrCreateCollection` | A dropped or disposed collection could acknowledge a write. Rejected creation could reserve and log a name. Ill-formed UTF-16 string keys could collide with valid keys after UTF-8 encoding. | Validate live handles under the DB gate, create before registering or logging, and encode with strict UTF-8 before mutation. | `DroppedAndDisposedCollectionsCannotAcknowledgeWrites`, `FailedCreationDoesNotReserveNameOrPersistDefinition`, `StringKeysCannotSilentlyCollapseWhenEncodedAsUtf8` |
| F08 | High | `FaroCollection`, `PayloadStore` | A failing selector left an orphaned vector on insert or paired the old payload with a new vector on replacement. | Run selectors and tokenize prepared fields before modifying the vector or payload indexes. | `RejectedPayloadLeavesNoOrphanedVector`, `RejectedReplacementKeepsPreviousVectorAndPayload` |
| F09 | Medium | `Distances`, `VectorKernels`, `BitVectors` | Cosine and normalization failed at finite float extremes. SIMD dot products could lose a finite result to intermediate overflow. Packed-word counts overflowed near `int.MaxValue`. | Keep the SIMD fast paths and use double arithmetic for exceptional intermediates. Widen bit-count rounding. | `CosineAndNormalizationAreInvariantToFiniteMagnitude`, `DotRetainsFiniteResultAfterCancellationOfLargeProducts`, `MaximumBitDimensionRoundsUpWithoutOverflow` |
| F10 | Medium | `ScalarQuantizer` | Small nonzero ranges could yield a zero scale, and sums of valid int8 distances could wrap through a negative value. | Compute tiny scales in double for encoding and decoding. Combine bounded SIMD sums in a wide accumulator. | `Int8CanRepresentTinyTrainingExtrema`, `Int8ScoresAccumulateBeyondInt32Range` |
| F11 | Medium | `FaroCollection.Search`, `SearchPlanner`, `HnswIndex` | Exact and empty filtered searches bypassed validation. An adaptive base above the cap threw. Extreme beams could allocate based on the requested width even on a two-node graph. | Validate queries before empty returns, apply the cap to the widened beam, and size traversal buffers by the graph. | `FilteredSearchValidatesQueryRegardlessOfCandidateSet`, `AdaptiveBeamHonorsConfiguredCapEvenWhenBaseExceedsIt`, `SearchBeamMayExceedTheNumberOfAvailableNodes` |
| F12 | Medium | `Tokenizer`, `Fusion`, `Bm25Index` | UTF-16 iteration dropped supplementary letters. RRF could overflow its rank denominator. BM25 and weighted fusion accepted infinite parameters, and finite BM25 extremes could return non-finite scores. | Tokenize Unicode runes, widen the rank denominator, and validate or rescale numeric intermediates. | `TokenizerLowercasesSupplementaryLettersWithoutSplittingThem`, `RrfAcceptsMaximumRankConstant`, `HybridParametersAvoidUndefinedAndOverflowedScores` |
| F13 | Medium | `FaroDbCollection` | Reopening with omitted BM25 options ignored the stored tuning. | Use persisted tuning when the caller omits it. | `OmittedBm25OptionsOnReopenUseStoredTuning` |
| F14 | Medium | `FaroVectorStoreCollection`, `FaroVectorDataMapping` | Ordered retrieval paged before sorting. Euclidean scores used squared units and the threshold was applied in the similarity direction. | Sort before taking the page. Return L2 for `EuclideanDistance` and apply distance thresholds as upper bounds. | `OrderByAppliesBeforeSkipAndTop`, `DistanceSearchUsesEuclideanUnitsAndInclusiveMaximumThreshold` |
| F15 | Medium | Root READMEs, `SPEC.md`, `docs/file-format.md` | C# examples had invalid declaration order, missing context declarations, and an obsolete API shape. The old test only compiled the English persistence snippet with stub JSON metadata. The file-format guide misstated the text layout. | Run all C# fences against the real assemblies and SDK JSON generator. Exercise benchmark filters, synthetic ANN examples, download staging through fakes, and local package consumption. Correct the format and architecture descriptions. | `ReadmeSampleTests`, `DocumentationCommandTests`, `VersionOneCheckpointAndWalStillReplay`, CI local package smoke |
| F16 | Medium | `ci.yml`, HNSW timing tests, crash worker harness | Push CI ran only on main, had no dependency cache, and asserted a wall-clock limit by default. Crash probes included unbounded waits and output reads. | Enable all-branch push CI, update official actions, cache NuGet, gate timing assertions by environment, and bound crash worker waits and diagnostics. | Warnings-as-errors build, format verification, both framework test suites, existing crash and lock probes |

## SPEC coverage

| Requirement | Implementation and evidence |
| --- | --- |
| 1. Metrics and SIMD | The distance equivalence suites cover scalar and explicit SIMD widths. F09 covers finite arithmetic boundaries and packed lengths. |
| 2. Indexes | Flat exactness and parallel merge are compared with the independent oracle. HNSW tests cover Algorithm 4 tunables, deterministic levels, concurrent inserts and searches, deletes, compaction, and reachability. F03 and F11 cover persisted read gates and beam bounds. |
| 3. Quantization | The int8 and binary suites cover training, clipping, encoding, popcount and rescoring. The recall suite compares rescored hits to exact scores. F10 covers tiny scales and wide sums. |
| 4. Filters | Payload and planner tests cover equality, numeric ranges, bool, tags, composition, exact candidates, and adaptive traversal. The recall suite exercises the 1% filter gate. F08 and F11 cover failed extraction and invalid searches. |
| 5. Hybrid | BM25 tests derive scores from the published formula. Tokenizer and fusion tests cover accent folding, stopword sets, RRF, and weighted fusion. F12 and F13 cover Unicode, arithmetic boundaries, and persisted tuning. |
| 6. Persistence | The existing crash worker, checkpoint generation, concurrent checkpoint, and corruption suites cover process kills, torn writes, salvage, and mappings. F01–F07 add adversarial edge cases and version 1 read coverage. |
| 7. API | The executable SPEC and README examples cover keys, typed source-generation metadata, single and batch upserts, thread-pool async, filters, hybrid search, checkpoint, and reopen. Existing persistence tests cover the other supported key types. |
| 8. VectorData | Connector tests cover CRUD, attributes, explicit/dynamic definitions, supported LINQ filters, hybrid search, and file reopen. F14 corrects paging and distance semantics. The 11.0.0 dependency is one patch behind the published 11.0.1. This audit retained dependency versions as requested. |
| Quality gates | Release build, formatting, dual-target tests, the independent recall oracle, allocation gates, in-CI packaging checks, and Native AOT smoke remain the verification paths. The existing benchmark tables are historical measurements. |

## Suspected but unconfirmed

- A second I/O fault while reopening the mapping after a failed rename may still leave the instance unusable. The regression isolates a temporary-file failure and successful retry.
- Disk-full and device-level errors during a WAL append may leave memory ahead of the last durable prefix. The process-kill tests exercise abrupt interruption, and disk-error injection would require a separate filesystem fault harness.
- The connector maps numeric payload fields onto `double`. Very large integers and high-precision decimal predicates warrant separate LINQ equivalence coverage.

## Verification

- The original tree failed 28 of the new behavioral regression cases. The version 1 compatibility fixture also passed against the original tree.
- Windows x64 passed the Release build with warnings as errors, format verification, and all 1,490 test cases across .NET 8 and .NET 10. The test run had zero failures and zero skips.
- The Windows x64 Native AOT RAG executable published with no warnings and ran successfully. Both local packages were packed and installed into a fresh consumer using an offline feed.
- The GitHub Actions matrix remains the verification path for Ubuntu x64, Ubuntu ARM64, and macOS.

## Remaining limitations

- CRC32C detects accidental damage, with no authenticity guarantee. Checkpoint pages and tables are still materialized individually, and restore is memory-proportional to the live graph and its id space.
- WAL generations detect checkpoint/WAL ordering. A WAL from an unrelated database with the same generation has no independent identity to check in the current format.
- Directory sync and power-loss durability after rename remain platform-dependent. The crash tests verify process interruption and recovery from synthetic corruption. They do not simulate loss of filesystem metadata.
- ANN command tests use synthetic text and validate the GloVe staging script with fake download and extraction commands. Package consumption uses only the local package folder and dependency cache. The actual remote checkout and vendor download depend on external infrastructure.

## Sources

- [Faro specification](../SPEC.md) and [Faro file format](file-format.md)
- [Malkov and Yashunin, HNSW](https://arxiv.org/abs/1603.09320)
- [Cormack, Clarke, and Büttcher, Reciprocal Rank Fusion](https://cormack.uwaterloo.ca/cormack/cormacksigir09-rrf.pdf)
- [Unicode normalization](https://www.unicode.org/reports/tr15/) and [Deseret case mappings](https://www.unicode.org/charts/nameslist/n_10400.html)
- [RFC 3629 UTF-8 scalar encoding](https://www.rfc-editor.org/rfc/rfc3629#section-3)
- [VectorData paging and sorting](https://learn.microsoft.com/dotnet/ai/vector-stores/manage-data#filter-options) and [Microsoft’s current package listing](https://www.nuget.org/packages/Microsoft.Extensions.VectorData.Abstractions)
