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
  `tags.Any(t => values.Contains(t))`. Comparisons with `null` (`r.Owner == null`,
  `r.Rank != null`, a captured null, a null inside a `Contains` list) are supported: null values
  are indexed with a null marker, never as `0`, `false` or `""`, and as in LINQ to Objects a null
  fails every comparison except `== null`. Captured variables are inlined by the abstractions'
  preprocessing visitor. Unsupported expressions throw `NotSupportedException`.
- AOT-safe payload persistence: by default JSON written from the record model; a source-generated
  JSON context or an explicit `IPayloadSerializer<TRecord>` registration takes over for that type.
  Typed and dynamic collections with the same schema share their records.
- Collections are created by `EnsureCollectionExistsAsync` or the first upsert, not by
  `GetCollection`.
- Dependency injection: `AddFaroVectorStore`, `AddKeyedFaroVectorStore`, `AddFaroCollection` and
  `AddKeyedFaroCollection` (see below).

## Dependency injection

```csharp
builder.Services.AddFaroVectorStore("knowledge.faro");
builder.Services.AddFaroCollection<string, Article>("articles", "knowledge.faro");
```

The store is registered as `FaroVectorStore` and `VectorStore`; a collection as
`FaroVectorStoreCollection<TKey,TRecord>`, `VectorStoreCollection<TKey,TRecord>`,
`IVectorSearchable<TRecord>` and `IKeywordHybridSearchable<TRecord>`. Every method takes a
`ServiceLifetime` (singleton by default) and the keyed variants a service key.

A `.faro` file can be open only once at a time, so registrations that take a path open the file
once, as a singleton owned by the service provider, and every store and collection registered with
the same path shares it whatever its lifetime; the provider closes it when disposed. The
`FaroOptions` of the first registration for a path win. To manage the database yourself, pass a
factory instead of a path (`AddFaroVectorStore(sp => sp.GetRequiredService<FaroDb>())`); stores and
collections never dispose it. Options come from an optional `Func<IServiceProvider,
FaroVectorStoreOptions>`; when they set no `EmbeddingGenerator`, an `IEmbeddingGenerator`
registered in the container is used.

The connector runs Microsoft's conformance suite
(`Microsoft.Extensions.VectorData.ConformanceTests`) in `tests/Faro.VectorData.ConformanceTests`.
Not supported: more than one vector property per record, records without a vector, more than one
full-text property, equality of a whole `string[]` (tags are filtered by membership with
`Contains`/`Any`), and `HammingDistance` and `ManhattanDistance`.

See the root [README](../../README.md#microsoftextensionsvectordata) for a usage example and the
supported-subset notes. `GetCollection` carries the abstractions' `RequiresDynamicCode` /
`RequiresUnreferencedCode` annotations; trimmed applications should use `GetDynamicCollection` with
an explicit definition.
