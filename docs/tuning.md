# Tuning

## Choosing a metric

| Situation | Recommended metric |
| --- | --- |
| Embeddings from a model that already returns unit vectors | `Distance.DotProduct` or `Distance.Cosine` |
| Raw embeddings of varying magnitude where direction matters | `Distance.Cosine` (normalization on by default) |
| Geometry matters, e.g. image features with meaningful magnitude | `Distance.Euclidean` (squared L2) |
| Binary/sign embeddings | `Distance.Hamming` (1 bit per dimension, popcount) |

Cosine with `NormalizeOnAdd = true` (the default) stores unit vectors and scores queries as `1 - dot`, the cheapest exact cosine path. Set `NormalizeOnAdd = false` only when you need the stored vector verbatim via `TryGetVector`.

## FlatOptions

| Option | Default | Guidance |
| --- | --- | --- |
| `Dimensions` | required | Must match every vector added; validation throws on mismatch. |
| `Distance` | `Cosine` | See the table above. |
| `NormalizeOnAdd` | `null` → true for Cosine | Disable only for verbatim storage. Throws if set to true for a non-Cosine metric. |
| `InitialCapacity` | 1024 | Raise it when bulk-loading to avoid array-copy growth pauses. |
| `ParallelThreshold` | 4096 | Collections at/above this size use `Parallel.For`. Set to `int.MaxValue` to force sequential (useful for deterministic latency or benchmarking). Set to `1` to force parallel in tests. |

## Allocations

The span overload `Search(ReadOnlySpan<float>, int, Span<SearchResult>)` reuses a caller-owned result buffer and rents its heap/query scratch from Faro's private, non-trimming `FaroPool<T>` (built on `ArrayPool<T>.Create()`). Its steady-state allocation is zero for all four metrics, on both Flat and HNSW, with or without quantization. The allocating overload differs only by the returned result array. A gen2 collection does not change this: the private pool is never trimmed by the runtime.

## Determinism and tie-breaks

Both search paths use a total order on `(score, id)`, so sequential and parallel searches return identical sequences and repeated searches are byte-for-byte stable. When comparing against a naive reference, use the same metric convention (`Distances.LowerIsCloser`) and break ties by ascending id.

## Measuring

```bash
dotnet run -c Release -f net10.0 --project benchmarks/Faro.Benchmarks -- --filter '*DistanceKernels*'
dotnet run -c Release -f net10.0 --project benchmarks/Faro.Benchmarks -- --filter '*FlatSearch*'
```

BenchmarkDotNet pinning and hardware reporting make these numbers machine-specific; always state the CPU and runtime version when sharing results. Recall gates live in `tests/Faro.RecallTests` and print their own table.

## Quantization knobs

`Quantization.Int8(rescore, quantile)` trains per-dimension ranges; `quantile` (e.g. 0.995) clips outliers so the byte is spent on the bulk of the distribution. `Quantization.Binary(rescore)` trades one bit per dimension for a popcount first pass. `rescore` is the oversampling factor: larger values recover more full-precision recall at the cost of rescoring more candidates. On 768-d normalized data, `rescore = 4` for int8 and `rescore = 8` for binary clear the SPEC gates; raise them if your data is less clustered. Supply a pretrained `ScalarQuantizer`/`BinaryQuantizer` for reproducible ranges, otherwise the index trains once from the first vectors added.

## HNSWOptions

| Option | Default | Guidance |
| --- | --- | --- |
| `M` | 16 | Layer-0 degree bound is `2 * M`. Higher builds slower but improves recall on difficult data. |
| `EfConstruction` | 200 | Larger builds slower and more connected; 128–400 is typical. |
| `EfSearch` | 64 | The main recall/latency dial. Raise until recall stops improving; see "Recall versus EfSearch" below for how far that is on hard data. |
| `Seed` | `null` | Set for reproducible levels and graphs; leave unset for randomized builds. |
| `ExtendCandidates` / `KeepPrunedConnections` / `Mc` | `true` / `false` / 1.0 | Algorithm 4 knobs: candidate expansion, pruned fallback and diversity relaxation. Tests in `HnswAlgorithm4OptionsTests` prove each toggle changes the graph. |
| `InitialCapacity` | 1024 | Pre-size for bulk loads to avoid node-array copies. |

## Recall versus EfSearch

How much `EfSearch` a target recall needs depends on the intrinsic dimension of the data, not on the vector length. Clustered data (real embeddings, where documents group into topics) reaches recall@10 near 1.0 at the default of 64. Isotropic random vectors are the worst case: every point is almost equidistant from every other, and the graph needs a much wider beam. Measure on your own data before lowering `EfSearch` for speed.

Measured with `benchmarks/Faro.AnnCompare` on 5 000 vectors of 384 dimensions, 200 queries, cosine distance, `M = 16`, `EfConstruction = 200` (the defaults), single-threaded build and search, on an AMD Ryzen 9 7900X3D with .NET 10. Ground truth is an exact double-precision brute force that shares no code with either library. HNSW.Net is the `HNSW` NuGet package 26.11.7916 with the same `M`, construction beam, heuristic neighbour selection and candidate extension.

| ef | Faro recall@10, random | HNSW.Net recall@10, random | Faro QPS, random | HNSW.Net QPS, random |
| ---: | ---: | ---: | ---: | ---: |
| 32 | 0.449 | 0.422 | 6 581 | 10 221 |
| 64 | 0.662 | 0.642 | 4 170 | 6 688 |
| 128 | 0.859 | 0.850 | 2 449 | 3 386 |
| 256 | 0.967 | 0.960 | 1 336 | 2 238 |
| 512 | 0.998 | 0.997 | 880 | 1 641 |

On the clustered set (50 overlapping Gaussian clusters, same size and dimension) both libraries reach recall@10 = 0.998 at ef = 32 and 1.000 from ef = 64. Build time on the random set: Faro 9.7 s, HNSW.Net 22.9 s.

What the numbers say: Faro's graph is at least as good as the reference at every ef (recall equal or slightly higher), and it builds faster. HNSW.Net answers queries 1.5 to 1.9 times faster at the same ef, so at equal recall the two are closer than the QPS columns suggest but HNSW.Net is still ahead on raw search speed. For high-intrinsic-dimension data, set `EfSearch` to 256 or more if you need recall@10 above 0.95; `tests/Faro.RecallTests` gates that point (`Hnsw_Random384d_RecallImprovesWithEf`).

Reproduce, or run on a public dataset (GloVe 100-d, downloaded by the script and never committed):

```bash
dotnet run -c Release --project benchmarks/Faro.AnnCompare -- --data random
dotnet run -c Release --project benchmarks/Faro.AnnCompare -- --data clustered
sh benchmarks/Faro.AnnCompare/download-glove.sh
dotnet run -c Release --project benchmarks/Faro.AnnCompare -- --data text:benchmarks/Faro.AnnCompare/data/glove.6B.100d.txt --n 100000 --queries 1000
```

## Delete cost

`HnswIndex.Delete` keeps a reverse index of incoming links, so a delete visits only the nodes that link to the deleted one and re-links them. Measured with one stopwatch harness on the code before and after the change (32-d unit vectors, `M = 16`, `EfConstruction = 100`, 1 000 deletes spread over the ids, mean of three builds): before, 2.9 ms per delete at 20 000 nodes and 12.7 ms at 100 000; after, 3.1 ms and 3.8 ms. At 20 000 nodes the two are within noise, because most of the remaining cost is re-linking the in-neighbours, which does not depend on the index size. `benchmarks/Faro.Benchmarks` has the same workload as `IndexDeleteBenchmarks` (2.3 ms and 3.4 ms on the new code).

## Durability

`FaroOptions.Durability` selects how far an acknowledged write has travelled when the call returns:

- `Always`: fsync after every WAL record. Survives process crash and power loss for every acknowledged write.
- `Batched` (default): every record is handed to the OS before the call returns, so every acknowledged write survives a process crash. Fsync runs at the end of `UpsertBatch`, on `db.Flush()`, checkpoint and dispose, and at least every 256 records; a power loss or OS crash can lose records written since the last fsync. This is SQLite's `synchronous=NORMAL` contract.
- `None`: no fsync and no per-record OS write. Records can sit in the 64 KB `FileStream` buffer, so even a process crash can lose them.

Single-upsert throughput (one `Upsert` call per record, no batching), measured on Windows 11, NVMe SSD, .NET 10, default HNSW options (`M = 16`), random vectors, 2 000 records per run (500 for `Always`, which favours it slightly because the graph stays smaller):

| Mode | 384 dimensions | 32 dimensions |
| --- | --- | --- |
| `None` | ~1 080 / s | ~2 480 / s |
| `Batched` | ~1 040 / s | ~2 400 / s |
| `Always` | ~960 / s | ~1 010 / s |

The per-record OS write that makes `Batched` crash-safe costs about 4%; HNSW insertion dominates. Use `UpsertBatch` for bulk loads: it parallelises insertion and fsyncs once per batch in every mode except `None`.

`db.Checkpoint()` writes a fresh checkpoint to a temporary file, fsyncs it, renames it over the old one and then resets the WAL. A checkpoint takes the database write lock, so searches and writes on the same instance are safe during it: they wait until it finishes.
