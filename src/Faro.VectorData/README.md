# Faro.VectorData

Connector for [`Microsoft.Extensions.VectorData.Abstractions`](https://www.nuget.org/packages/Microsoft.Extensions.VectorData.Abstractions)
11.0.0. It maps the abstractions' record model onto Faro collections so Faro can
be used from Semantic Kernel / Microsoft.Extensions.AI pipelines.

## What is implemented

- `FaroVectorStore` over an existing `FaroDb`, a `.faro` file, or an in-memory database.
- `FaroVectorStoreCollection<TKey,TRecord>` with CRUD, batch upsert, filtered retrieval, vector
  search (`SearchAsync`) and keyword hybrid search (`IKeywordHybridSearchable<TRecord>`).
- Schemas from `[VectorStoreKey]` / `[VectorStoreData]` / `[VectorStoreVector]` attributes or from
  an explicit `VectorStoreCollectionDefinition`; dynamic dictionary records are supported too.
- Data properties of type string, bool, the numeric types, `Guid`, `DateTime`, `DateTimeOffset`,
  `DateOnly`, `TimeOnly` and string collections; keys of type `int`, `long`, `Guid` (generated when
  empty) and `string`.
- LINQ filter translation for `&&`, `||`, `!`, equality/inequality, ranges on numeric and date/time
  fields, bare bool fields, `Contains` on tag/keyword fields (both directions) and
  `tags.Any(t => values.Contains(t))`. Captured variables are inlined by the abstractions'
  preprocessing visitor. Unsupported expressions (including null comparisons of nullable fields)
  throw `NotSupportedException`.
- AOT-safe payload persistence: by default JSON written from the record model; a source-generated
  JSON context or an explicit `IPayloadSerializer<TRecord>` registration takes over for that type.
  Typed and dynamic collections with the same schema share their records.
- Collections are created by `EnsureCollectionExistsAsync` or the first upsert, not by
  `GetCollection`.

The connector runs Microsoft's conformance suite
(`Microsoft.Extensions.VectorData.ConformanceTests`) in `tests/Faro.VectorData.ConformanceTests`.
Not supported: more than one vector property per record, records without a vector, more than one
full-text property, `HammingDistance` and `ManhattanDistance`, and dependency injection extensions.

See the root [README](../../README.md#microsoftextensionsvectordata) for a usage example and the
supported-subset notes. `GetCollection` carries the abstractions' `RequiresDynamicCode` /
`RequiresUnreferencedCode` annotations; trimmed applications should use `GetDynamicCollection` with
an explicit definition.
