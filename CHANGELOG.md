# Changelog

All notable changes to Faro are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow Semantic Versioning.

## [Unreleased]

### Added

- `Filter.IsNull(field)` matches records whose keyword, numeric, bool or tag field holds no value. `FieldValue.Null(kind)` and `FieldValue.IsNull` represent that value (`FieldValue.String(null)` and `FieldValue.Tags(null)` are null too), and `PayloadSchema<T>.Numeric` and `Bool` take `double?` and `bool?` selectors. A null value is kept out of every posting list and matches no other leaf filter, so `!Filter.Eq(...)` includes it.
- `Faro.VectorData` dependency injection: `AddFaroVectorStore`, `AddKeyedFaroVectorStore`, `AddFaroCollection<TKey,TRecord>` and `AddKeyedFaroCollection<TKey,TRecord>`, over a `.faro` path (opened once per path as a singleton the service provider disposes, shared by every registration on that path) or a `FaroDb` factory, with a `ServiceLifetime` and an `IEmbeddingGenerator` resolved from the container when the options set none. The package now depends on `Microsoft.Extensions.DependencyInjection.Abstractions`. The conformance suite's `DependencyInjectionTests` run.
- `Faro.VectorData` translates comparisons with `null` (`r.Owner == null`, `!= null`, a captured null, a null in a `Contains` list) to `Filter.IsNull`. The conformance suite's null-equality filter tests and null filtering in `DataTypeTests` run.

### Fixed

- `Faro.VectorData` indexed a null `int?`/`double?`/date as `0`, a null `bool?` as `false` and a null string as `""`, so `r.Rank == 0` or `r.Pinned == false` also returned records where the value was null. Nulls now have their own marker; the index is rebuilt from the stored records when a database opens, so existing files need no migration.
- The empty string is now indexed as a keyword value: `Filter.Eq(field, "")` found nothing through the payload index while the per-record check during HNSW traversal matched it.

## [0.9.0] — 2026-12-19

### Added

- Maximal Marginal Relevance (MMR) diversified search: `FaroCollection<T>.SearchMmr(...)` and `FaroDbCollection<TKey, TPayload>.SearchMmr` / `SearchMmrAsync` rerank a candidate pool (`fetchK`) with configurable relevance-vs-diversity weight (`lambda`) across all four distance metrics, supporting payload filters and memory-mapped checkpoints.
- New payload filter operators: `Filter.Prefix(field, prefix)` (binary-searched ordinal prefix match on keyword/tag fields), `Filter.AllTags(field, params string[])` (conjunctive tag match) and `Filter.Exists(field)` (non-empty/present field match, composable with `!`).
- Production operability on `FaroDb`:
  - `FaroOptions.AutoCheckpointWalBytes` and `FaroOptions.AutoCheckpointRecords` (opt-in automatic checkpointing after writes once WAL thresholds are reached).
  - `FaroDb.GetStats()` returning `FaroDbStats` and per-collection `CollectionStats` (checkpoint/WAL sizes, WAL records since checkpoint, generation, live/slot/tombstone counts and BM25 vocabulary size, including unopened persisted collections).
  - `FaroDb.BackupTo` / `BackupToAsync` for online, crash-consistent standalone checkpoint copies (for both file-backed and in-memory databases, preserving or overriding encryption keys).
  - `FaroDb.Vacuum(erase)` / `VacuumAsync` for dense internal ID compaction: drops all tombstone slots across opened and unopened collections, rebuilds HNSW/payload/BM25 indexes and shrinks the checkpoint file on disk (optionally securely zero-erasing old blocks when `erase: true`).
- Batch vector search (`SearchBatch` / `SearchBatchAsync`) on `FlatIndex`, `HnswIndex`, `FaroCollection<T>` and `FaroDbCollection<TKey, TPayload>`, plus `FaroSearchOptions` with inclusive metric-aware `ScoreThreshold`.

### Changed

- Memory-mapped persistence no longer duplicates checkpoint vectors on the managed heap: `DatabaseState` (`PersistedNode`) now references the live `MappedVectorRegion` directly after open/checkpoint and detaches cleanly on `Rekey` to encrypted mode, while tombstones allocate zero vector bytes in memory.

- HNSW search and SIMD kernel performance:
  - Upper-layer search (`layer > 0`) now uses zero-heap, zero-visited-set greedy descent (`ef = 1`, Algorithm 5) instead of running a full `efSearch` beam on every upper layer.
  - Unquantized layer-0 search (`SearchLayer0Direct`) writes `(id, score)` results straight from the beam heap without discarding and recomputing full-precision scores for every candidate.
  - Float SIMD kernels (`VectorKernels`: `Dot`, `SumSquares`, `EuclideanSquared` across `Vector128`/`Vector256`/`Vector512`) now use 4x unrolled accumulators with hardware FMA (`Fma`/`Avx512F`/`AdvSimd`) and `Vector*.Sum`.
- `NumericIndex.Range` now uses O(log V + K) binary search over sorted distinct keys instead of scanning from the minimum value; `TermIndex` maintains sorted terms for O(log V + K) prefix lookup and intersects `AllTags` from the smallest posting list first.

## [0.8.3] — 2026-12-17

### Changed

- The `Microsoft.Extensions.VectorData` connector is published as the `FaroDb.VectorData` package. nuget.org rejected `Faro.VectorData` (0.8.0) and `Faro.Connectors.VectorData` (0.8.1, 0.8.2) because the `Faro.` ID prefix is reserved by another owner; the release logs showed it as "already exists" because `--skip-duplicate` reports every 409 that way. Its assembly and namespace stay `Faro.VectorData`: install `FaroDb.VectorData` and keep the same code. This is the first release that includes the connector. `Faro` has no code changes.

## [0.8.2] — 2026-12-17

### Changed

- Release workflow: each package is pushed with its own short-lived Trusted Publishing key and step. `Faro.Connectors.VectorData` was still rejected; see 0.8.3. No code changes.

## [0.8.1] — 2026-12-17

### Changed

- The `Microsoft.Extensions.VectorData` connector is packed as `Faro.Connectors.VectorData`, because nuget.org rejected the `Faro.VectorData` ID. That ID was rejected too; see 0.8.3. `Faro` has no code changes.

## [0.8.0] — 2026-12-17

First release published on NuGet (`Faro`). The connector could not be published under the `Faro.VectorData` ID; see 0.8.1. Earlier milestones (0.1.0 to 0.7.0) were never published as packages.

Improvement round of 2026-12; the item-by-item status is in [docs/IMPROVEMENTS-2026-12.md](docs/IMPROVEMENTS-2026-12.md).

### Added

- Encryption at rest: `FaroOptions.Encryption = FaroEncryption.FromKey(key)` (a caller-supplied 256-bit key that Faro never stores) encrypts the checkpoint and the write-ahead log with AES-256-GCM from the .NET base class library, using a separate HKDF-SHA256 key per file and authenticated data that binds each page and log record to its place. Encrypted files use format version 3; unencrypted databases keep writing version 2 unchanged. Opening an encrypted database with a wrong or missing key, or an unencrypted one with a key, throws `FaroEncryptionException` (`WrongKey`, `KeyRequired`, `NotEncrypted`), never a corruption error. A torn log tail is recovered exactly as before; a CRC-valid but altered record or page is reported as corruption. Encrypted checkpoints are not memory-mapped. `FaroDb.Rekey(newKey)` (and `RekeyAsync`) rotates the key, encrypts a plaintext database or decrypts one (`null`), erasing what the previous key protected as `Purge` does; rekeying and then destroying the old key makes copies of old blocks on SSDs, snapshots and backups unreadable. `FaroDb.IsEncrypted` reports the current state. Design, format and what still leaks (sizes, counts, timing): [docs/design/encryption-at-rest.md](docs/design/encryption-at-rest.md).
- `FaroDb.Purge()` and `PurgeAsync()` erase deleted data from the database files: a checkpoint (which no longer carries deleted records), then the previous checkpoint, a temporary checkpoint left by an earlier crash and the write-ahead log are overwritten with zeros and flushed before they are deleted or truncated, so their released blocks do not keep the deleted vectors, keys and payloads. Open finishes an interrupted purge (`<path>.purge` leftover) and overwrites a stale log before resetting it. See [docs/design/secure-delete.md](docs/design/secure-delete.md) for the contract and the storage-level limits.
- `FaroDb` takes an exclusive lock on `<path>.lock`; opening a database that is already open (in this or another process) throws `FaroDatabaseLockedException` (an `IOException`).
- `FaroDb.CollectionNames` lists every persisted collection after a reopen, including collections not yet opened with `GetOrCreateCollection`.
- Collections without a payload schema: `CollectionOptions.Schema` and `FullTextField` are optional, for vector-only use.
- `HnswIndex.M` and `HnswIndex.EfConstruction` expose the graph parameters in use (after a reopen, the stored ones).
- CI: macOS and Linux ARM64 legs, a `pack` job that checks the package contents, `dotnet format --verify-no-changes`, and a nightly job with longer crash and corruption fuzzing (`FARO_CRASH_CYCLES`, `FARO_FUZZ_MULTIPLIER`).
- Packaging: version 0.8.0, package readme, icon, symbol packages (`.snupkg`), package validation, and XML docs for `Faro.VectorData`. `global.json` pins the .NET 10 SDK band.
- `Faro.VectorData` runs Microsoft's VectorData conformance suite (`Microsoft.Extensions.VectorData.ConformanceTests` 11.1.0, new `tests/Faro.VectorData.ConformanceTests` project, net10.0). Data properties of type `Guid` (keyword), `DateTime`, `DateTimeOffset`, `DateOnly` and `TimeOnly` (numeric, as ticks or day numbers, so ranges work) are supported and filterable; `Guid` keys are generated for empty keys when auto-generation is on (the abstractions' default for `Guid`). Records no longer need a registered serializer: without one they are stored as JSON written from the record model (AOT-safe), and typed and dynamic collections of the same schema share their records. Declared unsupported through the suite's own mechanisms: multiple vectors per record, records without a vector, two full-text properties (hybrid fixture), null-equality filters, whole-array equality, `HammingDistance`/`ManhattanDistance` and DI extensions.
- Release workflow (`.github/workflows/release.yml`): a `v*` tag builds, tests, packs and publishes both packages to nuget.org with NuGet Trusted Publishing, so no API key is stored in the repository.
- `docs/IMPROVEMENTS-2026-12.md`, an independent ANN comparison harness (`benchmarks/Faro.AnnCompare`) and an ef/recall table in `docs/tuning.md`.

### Changed

- `Faro.VectorData` follows the abstractions' contract where it differed: `GetCollection` no longer creates the collection (`EnsureCollectionExistsAsync` or the first upsert does; reads of a missing collection return nothing); `IncludeVectors` defaults to `false` when retrieval or search options are omitted; reads return new record instances (they used to return, and with `IncludeVectors = false` mutate, the stored object); model errors surface as the abstractions throw them (`InvalidOperationException`/`NotSupportedException`) instead of wrapped in `VectorStoreException`, and unsupported features throw `NotSupportedException`; `HammingDistance` is rejected because Faro's Hamming metric compares sign bits rather than counting differing dimensions; only model properties are persisted. Payloads written with a registered serializer keep their format, and the collection definitions on disk are unchanged.
- `HnswIndex.Delete` visits only the nodes that link to the deleted node (a per-node reverse index) instead of sweeping the whole graph twice per layer. On 32-d data a delete took 2.9 ms at 20k nodes and 12.7 ms at 100k; it now takes 3.1 ms and 3.8 ms. The resulting graph is identical to the old sweep's.
- `FaroDb.GetCollection` throws `InvalidOperationException` when the collection exists but has not been opened in this session (or was opened with other types). It returns `null` only when no such collection exists. It used to return `null` in both cases.
- Reopening a collection with an explicit `HnswOptions` whose `M` or `EfConstruction` differ from the stored values throws. Leave `Index` unset to use the stored values. Before, the reopened index took the caller's values (or the defaults, `M = 16`, when `Index` was unset) and applied them to a graph built with other ones.
- Filter errors name the field's kind and the kind the operation needs, for example `field 'tenant' is a Keyword field; Range requires a Numeric field`.
- **File format version 2.** The checkpoint header stores a CRC32C of the page table and a generation number; the WAL header (now 32 bytes) stores the generation of the checkpoint it belongs to. Version 1 files still open (as generation 0); files written by this version do not open in older versions.
- `Durability.Batched` hands every WAL record to the operating system before the call returns (it used to keep up to 255 records in the `FileStream` buffer). Fsync timing is unchanged. Single-upsert throughput drops by about 4%.
- `CorruptionIssue` has a `Kind` (`Corruption`, `TornTail`, `StaleLog`); `CorruptionReport` has `HasCorruption`. Both have a readable `ToString()`.

### Fixed

- A deleted record's vector stayed in the checkpoint file for good: deletes only flagged the node, every later checkpoint rewrote its vector and graph links, and `Compact()` changed only the in-memory graph. Checkpoints now write deleted nodes as data-free tombstones (zero vector bytes, no links; the file format is unchanged), so after `Delete` (or an overwriting `Upsert`, or `DeleteCollection`) followed by `Checkpoint`, none of the record's vector, key, payload or full-text bytes remain in the database files. Design and remaining work: [docs/design/secure-delete.md](docs/design/secure-delete.md).
- Deleting the HNSW entry point no longer strands the graph: the entry moves to the highest live node, an emptied graph starts fresh, `Restore` never picks a tombstone and re-links nodes that became unreachable, and deletes are serialised against inserts so a concurrent insert cannot attach to a node being deleted.
- A damaged checkpoint page table (one flipped kind or collection-id byte) used to open as a silently empty or missing collection. It is now detected by the table checksum and by structural checks (unknown or duplicate pages, missing pages, id mismatches, records pointing at missing nodes).
- A damaged WAL frame followed by valid frames is reported as corruption instead of being treated as a torn tail. Strict open throws and leaves the log untouched; salvage keeps a `.wal.corrupt` copy. The old behaviour truncated the log and dropped every later committed record without a report.
- A crash between installing a checkpoint and resetting the WAL no longer replays the old log on top of the new checkpoint (after a collection drop and re-create this made the database impossible to open).
- `Durability.Batched` no longer loses acknowledged single `Upsert` calls when the process is killed.
- Documentation: the `Checkpoint` XML doc and the tuning guide no longer claim searches are unsafe during a checkpoint.
- Documentation: the README status line said "Milestone 7" while the package is 0.8.0; README.md and README.pt-BR.md now name the 0.8.0 preview, and `PackagingTests.Readme_StatusLineNamesTheCurrentVersion` checks it against `Directory.Build.props`.
- Documentation: `UpsertBatch` is documented as not atomic; `*Async` methods are documented as thread-pool wrappers; reopen is documented as completing links and re-linking nodes (results can differ slightly from before the reopen); `HnswIndex.Count` is documented as including deleted nodes.

- Checkpoint pages with a failed CRC32C, an out-of-range position or a malformed body now raise `FaroCorruptionException` instead of being treated as absent; `FaroDb.OpenWithRecovery` / `FaroOptions.Recovery` opt into salvaging valid data with a per-region `RecoveryReport`. Checkpoint reads use 64-bit offsets, so files over 2 GB open.
- Same-key upserts are serialized by striped per-key gates, so concurrent batches no longer leave orphaned live nodes; `UpsertBatch` fsyncs at the batch boundary and Batched WAL appends flush every 256 records.
- Searches and other reads hold the database read gate, making concurrent search + checkpoint safe. Malformed WAL records stop replay at the last valid prefix, and a corrupt WAL header no longer wipes the log silently.
- `Restore` loads the persisted graph directly (completing asymmetric WAL links) instead of rebuilding it, and `Replace` relinks moved nodes. SIMD kernels validate lengths at runtime in Release.
- README samples use the string-keyed collection overload and are compiled by a Roslyn regression test. See `docs/REVIEW-FIXES.md`.
- Audit follow-up: corruption-fuzz truncations now genuinely truncate (the earlier `Array.Resize` mutation was a no-op), a sparse > 2 GiB checkpoint regression proves long-offset opens, and an oversized forged page table is reported as invalid instead of overflowing checked arithmetic.

### Security

- `Faro.VectorData` depends on `Microsoft.Extensions.VectorData.Abstractions` 11.1.0 (was 11.0.0). On `net8.0` the old version brought in `System.Text.Json` 10.0.15, which has two high-severity advisories (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89); 11.1.0 brings in the patched 10.0.16. With NuGet audit warnings treated as errors, the old version also broke every restore, including the nightly job.

## [0.7.0] — Milestone 7

### Added

- BenchmarkDotNet suites for insert and search throughput/latency across Flat, HNSW, int8 and binary (with `MemoryDiagnoser`), plus a scoped build configuration so BenchmarkDotNet's generated project builds on the net10.0-only benchmark project.
- Recorded real measurements on an AMD Ryzen 9 7900X3D / Windows 11 / .NET 10.0.14 machine in both READMEs.
- `ZeroAllocationAssert`: a shared allocation harness that warms every path with the measurement parameters and forces a gen2 collection before measuring; allocation tests share the non-parallel `ZeroAllocation` collection.
- `FaroPoolTests` and `HnswAlgorithm4OptionsTests`, covering the private-pool invariant and the behavioural effect of every Algorithm 4 toggle.

### Changed

- Searches now rent scratch buffers from private, non-trimming `ArrayPool<T>.Create()` pools instead of `ArrayPool<T>.Shared`. The shared pool's gen2 trim callback was the root cause of intermittent steady-state allocation failures.
- `MarkdownChunker` normalizes CRLF input so the RAG sample behaves identically on Windows and Linux checkouts; added a regression test.
- Added `.gitattributes` (`* text=auto eol=lf`, byte-exact files `-text`) and cross-platform guidance in `CONTRIBUTING.md`.
- Completed `README.pt-BR.md`, `docs/architecture.md`, `docs/tuning.md` and `docs/file-format.md` (WAL delete record and checkpoint header order) against SPEC.

## [0.6.0] — Milestone 6

### Added

- `Faro.VectorData`: `FaroVectorStore` / `FaroVectorStoreCollection<TKey,TRecord>` against `Microsoft.Extensions.VectorData.Abstractions` 11.0.0, with attribute-based and explicit record definitions, generic keys, dynamic collections, embedding-generation support, record retrieval, vector search and `IKeywordHybridSearchable<TRecord>`.
- LINQ filter translation for the supported subset (and/or/not, equality, numeric ranges, bool fields, tag/keyword `Contains`, captured variables); unsupported expressions throw instead of being ignored.
- `FaroDb.DeleteCollection` plus WAL replay support so connector collection lifecycle operations survive reopen.
- `FaroDbCollection<TKey,TPayload>.GetByFilter` for payload-only filtered retrieval.
- `Faro.Samples.Rag`: offline RAG pipeline with deterministic hashing embedder, markdown chunking (including oversized-block splitting), Faro hybrid search and a source-generated payload serializer.
- End-to-end test projects for the connector and the RAG sample.
- Native AOT smoke publish of the RAG sample with zero trim/AOT warnings on Linux and Windows in CI.

### Changed

- RAG sample now uses durable collection APIs and BM25 hybrid fusion instead of a bare flat index.

## [0.5.0] — Milestone 5

### Added

- `FaroDb` / `FaroDbCollection<TKey,TPayload>`: open or create a single-file database, `InMemory()` mode, generic keys (`int`, `long`, `Guid`, `string`), batch upsert, sync and async APIs with `CancellationToken`, `Flush`/`Checkpoint` and their async variants.
- Versioned `.faro` checkpoint format with header/page checksums and 64-byte-aligned pages; deterministic bytes for identical operation logs. See `docs/file-format.md`.
- CRC32C (Castagnoli) write-ahead log with per-record checksums and `Always` / `Batched` / `None` durability modes.
- Recovery on open: replay valid records in order, ignore and truncate a torn tail, and rebuild a connected HNSW graph from the stored vectors and levels.
- Checkpointing through a temporary file, fsync and atomic rename; WAL reset only after the rename is durable.
- Read-only memory mapping of checkpoint vector pages (float vectors and packed Hamming bits), with rebinding after a checkpoint.
- Persistence tests: CRC32C known vectors, byte/key codecs, checkpoint round-trips (all metrics, quantization, filters, hybrid), WAL-only replay, durability modes, in-memory mode, generic keys, async contracts, deterministic bytes and crash simulation at random truncation offsets proving prefix consistency.

## [0.3.0] — Milestone 3

### Added

- `ScalarQuantizer`: symmetric per-dimension int8 trained on a sample, with optional quantile clipping, encode/decode, and int8 SIMD dot/squared-distance kernels (`Vector512`/`Vector256`/`Vector128` + scalar reference).
- `BinaryQuantizer`: 1-bit sign codes packed 64 per word with popcount Hamming distances; shared with the existing `BitVectors`/`BitKernels` helpers.
- `Quantization` factory with configurable oversampling/rescore factor, pretrained codecs and lazy training from the vectors added before the first search.
- Quantization integrated into `FlatIndex` and `HnswIndex`: codes steer the first candidate pass, oversampled survivors are rescored against full-precision vectors, and returned scores are always full precision. Graph construction stays full precision.
- Quantizer unit tests (trained ranges, quantile clipping, encode/decode extremes, hand-computed Hamming/bit codes, SIMD path equivalence, invalid-input contracts), quantized index integration/zero-allocation tests, and recall gates: int8 + rescore(4) ≥ 0.95 and binary + rescore(8) ≥ 0.85 on 768-d normalized data for both Flat and HNSW.

## [0.2.0] — Milestone 2

### Added

- `HnswIndex` / `HnswOptions`: layered navigable small-world graph with configurable `M` (`M0 = 2*M`), `EfConstruction`, `EfSearch`, level multiplier `1/ln(M)`, deterministic seed and Algorithm 4 neighbour selection with `ExtendCandidates`, `KeepPrunedConnections` and diversity factor `Mc`.
- Fine-grained per-node locking for concurrent inserts concurrent with lock-free searches over copy-on-write adjacency snapshots; pooled heaps, visited stamps and candidate buffers keep the span search overload allocation-free.
- Tombstone deletes with neighbour repair, plus `Compact()` that rebuilds the graph without deleted nodes while preserving ids and levels. A reciprocal spine keeps every layer reachable from the entry point even where heuristic pruning would otherwise strand a node.
- Invariant, delete/compaction, degree/reachability, concurrency-stress, zero-allocation and deterministic-build tests; recall suite gate for HNSW at mean recall@10 >= 0.95 with efSearch=64 on 50k x 128-d clustered data against Flat ground truth.

## [0.1.0] — Milestone 1

### Added

- Solution scaffold: `src/Faro`, `src/Faro.VectorData`, `tests/Faro.Tests`, `tests/Faro.RecallTests`, `benchmarks/Faro.Benchmarks`, `samples/Faro.Samples.Rag`, `Directory.Build.props`, `.editorconfig`, MIT `LICENSE`, GitHub Actions CI.
- Distance API: `Cosine`, `Dot`, squared `Euclidean` and `Hamming`, each with a SIMD dispatcher (`Vector512`/`Vector256`/`Vector128`), explicit per-width kernels, and double-precision scalar reference implementations.
- Bit-vector sign packing/unpacking helpers (`BitVectors`).
- Pooled `DistanceHeap` (four deterministic total orders, bounded top-k insertion) and generation-stamped `VisitedSet`.
- `FlatIndex`: exact search with SIMD scoring, deterministic parallel search, zero-allocation span overload, concurrent searches with a single writer, and input/option validation.
- 762 test cases per target framework (net8.0 + net10.0) covering kernel equivalence, heap/set invariants, exactness against naive brute force, parallel determinism, concurrency and steady-state allocations.
- Documentation: `README.md`, `README.pt-BR.md`, architecture, file-format design, tuning guide and contributing guide.

### Fixed

- Small-dimension cosine searches no longer pass oversized pooled buffers to `CopyNormalized`.
- `VisitedSet.Dispose` no longer returns caller-owned arrays to `ArrayPool<T>`.
