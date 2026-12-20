using System.Collections.Concurrent;
using Faro.Filtering;
using Faro.Hybrid;
using Faro.Payload;
using Faro.Persistence;

namespace Faro;

/// <summary>
/// A collection in a <see cref="FaroDb"/> keyed by <see cref="int"/>.
/// </summary>
/// <typeparam name="TPayload">The payload type.</typeparam>
public sealed class FaroDbCollection<TPayload> : FaroDbCollection<int, TPayload>
    where TPayload : class
{
    internal FaroDbCollection(
        FaroDb db,
        CollectionState state,
        CollectionDefinition definition,
        PayloadSchema<TPayload> schema,
        IPayloadSerializer<TPayload> serializer,
        CollectionOptions<TPayload> options)
        : base(db, state, definition, schema, serializer, options)
    {
    }
}

/// <summary>
/// A durable vector collection with typed payloads, generic keys, filtered and hybrid search.
/// </summary>
/// <remarks>
/// Every mutation appends a self-contained WAL record, updates the in-memory indexes and updates
/// the database's checkpoint state. Keys are mapped to stable internal ids; updating an existing
/// key replaces its vector in place, so ids survive upserts. Concurrent batch upserts are safe:
/// HNSW inserts and payload updates are already fine-grained thread-safe, and WAL appends are
/// serialized by the log itself.
/// </remarks>
/// <typeparam name="TKey">One of <see cref="int"/>, <see cref="long"/>, <see cref="Guid"/> or <see cref="string"/>.</typeparam>
/// <typeparam name="TPayload">The payload type.</typeparam>
public class FaroDbCollection<TKey, TPayload> : IPersistedCollection
    where TKey : notnull
    where TPayload : class
{
    private readonly FaroDb _db;
    private readonly CollectionState _state;
    private readonly int _collectionId;
    private readonly IPayloadSerializer<TPayload> _serializer;
    private readonly FaroCollection<TPayload> _collection;
    private readonly ConcurrentDictionary<TKey, int> _keyToId;
    private readonly ConcurrentDictionary<int, TKey> _idToKey;

    /// <summary>
    /// Striped per-key gates. Upsert's TryGetValue/Add/Replace sequence must be atomic per key or
    /// concurrent writers create orphaned live nodes; fixed stripes keep that synchronization
    /// bounded in memory regardless of how many keys the collection holds.
    /// </summary>
    private readonly object[] _keyLocks = Enumerable.Range(0, 256).Select(_ => new object()).ToArray();

    internal FaroDbCollection(
        FaroDb db,
        CollectionState state,
        CollectionDefinition definition,
        PayloadSchema<TPayload> schema,
        IPayloadSerializer<TPayload> serializer,
        CollectionOptions<TPayload> options)
    {
        _db = db;
        _state = state;
        _collectionId = definition.Id;
        _serializer = serializer;
        _keyToId = new ConcurrentDictionary<TKey, int>();
        _idToKey = new ConcurrentDictionary<int, TKey>();

        // Graph tunables are fixed when the collection is created (improvement item 7d): take them
        // from the stored definition, so a reopen without CollectionOptions.Index rebuilds the
        // graph with the values it was built with. EfSearch is a search-time knob: an explicit
        // Index may change it.
        HnswOptions indexOptions = options.BuildIndexOptions();
        indexOptions.M = definition.M;
        indexOptions.EfConstruction = definition.EfConstruction;
        indexOptions.Seed = definition.Seed;
        indexOptions.LevelMultiplier = definition.LevelMultiplier;
        indexOptions.ExtendCandidates = definition.ExtendCandidates;
        indexOptions.KeepPrunedConnections = definition.KeepPrunedConnections;
        indexOptions.Mc = definition.Mc;
        indexOptions.NormalizeOnAdd = definition.NormalizeOnAdd;
        if (options.Index is null)
        {
            indexOptions.EfSearch = definition.EfSearch;
        }

        var index = new HnswIndex(indexOptions, db.Gate);
        var bm25 = new Bm25Index(options.Bm25K1 ?? definition.Bm25K1, options.Bm25B ?? definition.Bm25B);
        _collection = new FaroCollection<TPayload>(schema, serializer, index, options, bm25);

        index.Restore(state.SnapshotNodes(), db.MappedVectors, db.VectorOffsets(definition.Id));
        foreach (PersistedRecord record in state.SnapshotRecords())
        {
            TPayload? payload = serializer.Deserialize(record.Payload);
            if (payload is null)
            {
                throw new InvalidDataException(
                    $"persisted payload for internal id {record.InternalId} deserialized to null");
            }

            _collection.ReplacePayload(record.InternalId, _collection.PreparePayload(payload, record.Payload));
            var reader = new ByteReader(record.Key);
            TKey key = KeyCodec<TKey>.Read(ref reader);
            _keyToId[key] = record.InternalId;
            _idToKey[record.InternalId] = key;
        }
    }

    private object KeyGate(TKey key) => _keyLocks[(uint)key.GetHashCode() % (uint)_keyLocks.Length];

    /// <summary>Number of live records in the collection.</summary>
    public int Count
    {
        get
        {
            _db.Gate.EnterReadLock();
            try
            {
                _db.ValidateCollection(_state);
                return _collection.Count;
            }
            finally
            {
                _db.Gate.ExitReadLock();
            }
        }
    }

    /// <summary>Name of the collection.</summary>
    public string Name => _state.Definition.Name;

    /// <summary>The underlying vector index.</summary>
    public HnswIndex Index => _collection.Index;

    /// <summary>The BM25 index backing hybrid search.</summary>
    public Bm25Index TextIndex => _collection.TextIndex;

    /// <summary>All live keys, in unspecified order.</summary>
    public IReadOnlyCollection<TKey> Keys
    {
        get
        {
            _db.Gate.EnterReadLock();
            try
            {
                _db.ValidateCollection(_state);
                return _keyToId.Keys.ToArray();
            }
            finally
            {
                _db.Gate.ExitReadLock();
            }
        }
    }

    /// <summary>The planner decision made by the most recent search.</summary>
    public SearchDecision LastDecision => _collection.LastDecision;

    int IPersistedCollection.CollectionId => _collectionId;

    int IPersistedCollection.VocabularyCount => _collection.TextIndex.VocabularyCount;

    /// <summary>Inserts or replaces one record.</summary>
    /// <param name="key">The caller's stable key.</param>
    /// <param name="vector">Vector with the collection's dimensionality.</param>
    /// <param name="payload">The typed payload to store.</param>
    public void Upsert(TKey key, ReadOnlySpan<float> vector, TPayload payload)
    {
        UpsertCore(key, vector, payload);
        _db.MaybeAutoCheckpoint();
    }

    /// <summary>
    /// Upserts many records. Payload preparation and HNSW insertion run in parallel; WAL appends
    /// are serialized by the log, so the resulting log is a valid sequence of independent records.
    /// </summary>
    /// <remarks>
    /// The batch is not atomic. Each record is committed on its own; the WAL is fsynced once when
    /// the call returns. A crash or an exception part-way through leaves the records written so
    /// far in place, and a reopen replays exactly those.
    /// </remarks>
    /// <param name="items">Keys, vectors and payloads to upsert.</param>
    public void UpsertBatch(IEnumerable<(TKey Key, float[] Vector, TPayload Payload)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        (TKey Key, float[] Vector, TPayload Payload)[] all = items.ToArray();
        foreach ((TKey key, float[] vector, TPayload payload) in all)
        {
            ValidateArguments(key, vector, payload);
        }

        // The last occurrence of a repeated key wins; parallel workers never race on one key.
        var distinct = new Dictionary<TKey, (TKey Key, float[] Vector, TPayload Payload)>();
        for (int i = 0; i < all.Length; i++)
        {
            distinct[all[i].Key] = all[i];
        }

        Parallel.ForEach(distinct.Values, item => UpsertCore(item.Key, item.Vector, item.Payload));

        // A batch is one commit group in Batched mode: fsync the WAL here so a process crash after
        // the call cannot lose records that are still sitting in the FileStream buffer.
        _db.Flush();
        _db.MaybeAutoCheckpoint();
    }

    /// <summary>
    /// Runs <see cref="Upsert"/> on the thread pool. There is no asynchronous I/O underneath: this
    /// only frees the calling thread.
    /// </summary>
    /// <param name="key">The caller's stable key.</param>
    /// <param name="vector">Vector with the collection's dimensionality.</param>
    /// <param name="payload">The typed payload to store.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task UpsertAsync(
        TKey key, float[] vector, TPayload payload, CancellationToken cancellationToken = default) =>
        Task.Run(() => Upsert(key, vector, payload), cancellationToken);

    /// <summary>Runs <see cref="UpsertBatch"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="items">Keys, vectors and payloads to upsert.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task UpsertBatchAsync(
        IEnumerable<(TKey Key, float[] Vector, TPayload Payload)> items,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => UpsertBatch(items), cancellationToken);

    /// <summary>Deletes a record by key.</summary>
    /// <param name="key">The key to remove.</param>
    /// <returns><see langword="true"/> when a live record was removed.</returns>
    public bool Delete(TKey key)
    {
        ValidateKey(key);
        bool removed;
        lock (KeyGate(key))
        {
            _db.Gate.EnterReadLock();
            try
            {
                _db.ValidateCollection(_state);
                if (!_keyToId.TryRemove(key, out int id))
                {
                    return false;
                }

                _idToKey.TryRemove(id, out _);
                _collection.Delete(id);
                _state.ApplyDelete(id);
                _db.AppendDelete(_collectionId, id);
                removed = true;
            }
            finally
            {
                _db.Gate.ExitReadLock();
            }
        }

        if (removed)
        {
            _db.MaybeAutoCheckpoint();
        }

        return removed;
    }

    /// <summary>Runs <see cref="Delete"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="key">The key to remove.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<bool> DeleteAsync(TKey key, CancellationToken cancellationToken = default) =>
        Task.Run(() => Delete(key), cancellationToken);

    /// <summary>Tries to read the current payload for a key.</summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="payload">The payload when found.</param>
    /// <returns><see langword="true"/> when the key exists.</returns>
    public bool TryGet(TKey key, out TPayload? payload)
    {
        ValidateKey(key);
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            if (!_keyToId.TryGetValue(key, out int id))
            {
                payload = null;
                return false;
            }

            return _collection.TryGetPayload(id, out payload);
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Whether the collection contains <paramref name="key"/>.</summary>
    /// <param name="key">The key to test.</param>
    public bool ContainsKey(TKey key)
    {
        ValidateKey(key);
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            return _keyToId.ContainsKey(key);
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>
    /// Retrieves records by payload filter alone, without a vector query. Uses the same payload
    /// indexes as filtered search, so the result is the exact candidate set of the filter.
    /// </summary>
    /// <param name="filter">The filter to evaluate.</param>
    /// <param name="top">Maximum number of records to return.</param>
    /// <returns>Key/payload pairs ordered by internal id for deterministic results.</returns>
    public IReadOnlyList<(TKey Key, TPayload Payload)> GetByFilter(Filter filter, int top)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(top);

        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            _collection.ValidateFilterFields(filter);
            int[] ids = _collection.EvaluateFilter(filter).ToArray();
            Array.Sort(ids);
            var results = new List<(TKey, TPayload)>(Math.Min(ids.Length, top));
            foreach (int id in ids)
            {
                if (results.Count >= top)
                {
                    break;
                }

                if (_idToKey.TryGetValue(id, out TKey? key) && _collection.TryGetPayload(id, out TPayload? payload) && payload is not null)
                {
                    results.Add((key, payload));
                }
            }

            return results;
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Searches by vector, optionally restricted by a payload filter.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Optional beam width override.</param>
    /// <returns>Best-first hits with caller keys.</returns>
    public SearchHit<TKey>[] Search(
        ReadOnlySpan<float> query, int k, Filter? filter = null, int? efSearch = null)
    {
        // A checkpoint disposes and remaps the vector pages under the write gate. Holding the read
        // gate keeps every mapped span read below valid for the whole search.
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            SearchResult[] hits = _collection.Search(query, k, filter, efSearch);
            var result = new List<SearchHit<TKey>>(hits.Length);
            foreach (SearchResult hit in hits)
            {
                if (_idToKey.TryGetValue(hit.Id, out TKey? key))
                {
                    result.Add(new SearchHit<TKey> { Key = key, Score = hit.Score });
                }
            }

            return result.ToArray();
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Runs a vector search on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Optional beam width override.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<SearchHit<TKey>[]> SearchAsync(
        float[] query,
        int k,
        Filter? filter = null,
        int? efSearch = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(query, k, filter, efSearch), cancellationToken);

    /// <summary>Searches by vector using <see cref="FaroSearchOptions"/>, including optional score thresholding.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="options">Search options (filter, beam width and optional score threshold).</param>
    /// <returns>Best-first hits with caller keys.</returns>
    public SearchHit<TKey>[] Search(ReadOnlySpan<float> query, int k, FaroSearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            return MapHits(_collection.Search(query, k, options));
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Runs <see cref="Search(ReadOnlySpan{float}, int, FaroSearchOptions)"/> on the thread pool.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="options">Search options.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<SearchHit<TKey>[]> SearchAsync(
        float[] query,
        int k,
        FaroSearchOptions options,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(query, k, options), cancellationToken);

    /// <summary>
    /// Searches multiple queries in parallel, returning one best-first hit array per query in
    /// input order.
    /// </summary>
    /// <param name="queries">The query vectors.</param>
    /// <param name="k">Maximum number of hits per query; must be positive.</param>
    /// <param name="options">Optional filter, beam width and score threshold applied to every query.</param>
    /// <returns>An array of hit arrays, one per query.</returns>
    public SearchHit<TKey>[][] SearchBatch(
        IReadOnlyList<float[]> queries,
        int k,
        FaroSearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        if (options?.EfSearch is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EfSearch must be positive.");
        }

        if (options?.ScoreThreshold is float threshold && !float.IsFinite(threshold))
        {
            throw new ArgumentOutOfRangeException(nameof(options), threshold, "ScoreThreshold must be finite.");
        }

        // Validate collection state and queries upfront on the calling thread.
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            if (options?.Filter is { IsAll: false } filter)
            {
                _collection.ValidateFilterFields(filter);
            }

            for (int i = 0; i < queries.Count; i++)
            {
                if (queries[i] is null)
                {
                    throw new ArgumentException($"query at index {i} is null.", nameof(queries));
                }

                _collection.Index.ValidateQuery(queries[i]);
            }
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }

        if (queries.Count == 0)
        {
            return [];
        }

        FaroSearchOptions effective = options ?? new FaroSearchOptions();
        if (queries.Count == 1)
        {
            return [Search(queries[0], k, effective)];
        }

        // Each worker acquires the DB read gate on its own thread (ReaderWriterLockSlim is
        // thread-affine), so a concurrent Checkpoint or Vacuum remains safe.
        var output = new SearchHit<TKey>[queries.Count][];
        Parallel.For(0, queries.Count, i => output[i] = Search(queries[i], k, effective));
        return output;
    }

    /// <summary>Runs <see cref="SearchBatch"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="queries">The query vectors.</param>
    /// <param name="k">Maximum number of hits per query.</param>
    /// <param name="options">Optional filter, beam width and score threshold.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<SearchHit<TKey>[][]> SearchBatchAsync(
        IReadOnlyList<float[]> queries,
        int k,
        FaroSearchOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SearchBatch(queries, k, options), cancellationToken);

    private SearchHit<TKey>[] MapHits(SearchResult[] hits)
    {
        var result = new List<SearchHit<TKey>>(hits.Length);
        foreach (SearchResult hit in hits)
        {
            if (_idToKey.TryGetValue(hit.Id, out TKey? key))
            {
                result.Add(new SearchHit<TKey> { Key = key, Score = hit.Score });
            }
        }

        return result.ToArray();
    }

    /// <summary>
    /// Searches by vector and reranks candidates with Maximal Marginal Relevance (MMR) to balance
    /// query relevance against diversity among selected hits.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of diversified hits.</param>
    /// <param name="lambda">Relevance-vs-diversity weight in <c>[0, 1]</c>; defaults to <c>0.5</c>.</param>
    /// <param name="fetchK">Candidate pool size retrieved before MMR selection (at least <paramref name="k"/>).</param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Optional beam width override.</param>
    /// <returns>MMR-ordered hits with caller keys and original query scores.</returns>
    public SearchHit<TKey>[] SearchMmr(
        ReadOnlySpan<float> query,
        int k,
        double lambda = 0.5,
        int? fetchK = null,
        Filter? filter = null,
        int? efSearch = null)
    {
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            SearchResult[] hits = _collection.SearchMmr(query, k, lambda, fetchK, filter, efSearch);
            var result = new List<SearchHit<TKey>>(hits.Length);
            foreach (SearchResult hit in hits)
            {
                if (_idToKey.TryGetValue(hit.Id, out TKey? key))
                {
                    result.Add(new SearchHit<TKey> { Key = key, Score = hit.Score });
                }
            }

            return result.ToArray();
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Runs <see cref="SearchMmr"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of diversified hits.</param>
    /// <param name="lambda">Relevance-vs-diversity weight in <c>[0, 1]</c>; defaults to <c>0.5</c>.</param>
    /// <param name="fetchK">Candidate pool size retrieved before MMR selection.</param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Optional beam width override.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<SearchHit<TKey>[]> SearchMmrAsync(
        float[] query,
        int k,
        double lambda = 0.5,
        int? fetchK = null,
        Filter? filter = null,
        int? efSearch = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SearchMmr(query, k, lambda, fetchK, filter, efSearch), cancellationToken);

    /// <summary>Runs a vector and BM25 search and fuses the two rankings.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="text">The full-text query.</param>
    /// <param name="k">Maximum number of fused hits.</param>
    /// <param name="fusion">Fusion strategy; defaults to RRF with k=60.</param>
    /// <param name="filter">Optional payload filter applied to both legs.</param>
    /// <param name="efSearch">Optional beam width override for the vector leg.</param>
    /// <returns>Fused hits, best first.</returns>
    public HybridHit<TKey>[] HybridSearch(
        ReadOnlySpan<float> query,
        string text,
        int k,
        Fusion? fusion = null,
        Filter? filter = null,
        int? efSearch = null)
    {
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            HybridResult[] hits = _collection.HybridSearch(query, text, k, fusion, filter, efSearch);
            var result = new List<HybridHit<TKey>>(hits.Length);
            foreach (HybridResult hit in hits)
            {
                if (_idToKey.TryGetValue(hit.Id, out TKey? key))
                {
                    result.Add(new HybridHit<TKey>
                    {
                        Key = key,
                        Score = hit.Score,
                        VectorScore = hit.VectorScore,
                        TextScore = hit.TextScore,
                        VectorRank = hit.VectorRank,
                        TextRank = hit.TextRank,
                    });
                }
            }

            return result.ToArray();
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    /// <summary>Runs a hybrid search on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="text">The full-text query.</param>
    /// <param name="k">Maximum number of fused hits.</param>
    /// <param name="fusion">Fusion strategy.</param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Optional beam width override.</param>
    /// <param name="cancellationToken">Cancels the operation before it starts.</param>
    public Task<HybridHit<TKey>[]> HybridSearchAsync(
        float[] query,
        string text,
        int k,
        Fusion? fusion = null,
        Filter? filter = null,
        int? efSearch = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => HybridSearch(query, text, k, fusion, filter, efSearch), cancellationToken);

    /// <summary>Rebuilds the graph without tombstoned nodes.</summary>
    public void Compact()
    {
        _db.Gate.EnterReadLock();
        try
        {
            _db.ValidateCollection(_state);
            _collection.Compact();
        }
        finally
        {
            _db.Gate.ExitReadLock();
        }
    }

    Bm25Snapshot IPersistedCollection.GetTextSnapshot() => _collection.TextIndex.Export();

    void IPersistedCollection.Rebind(MappedVectorRegion region, IReadOnlyDictionary<int, long> offsets) =>
        _collection.Index.RebindMappedVectors(region, offsets);

    void IPersistedCollection.DetachMappedVectors() => _collection.Index.DetachMappedVectors();

    void IPersistedCollection.Vacuum()
    {
        Dictionary<int, int> idMap = _collection.CompactDense();
        var oldIdToKey = new Dictionary<int, TKey>(_idToKey);
        _keyToId.Clear();
        _idToKey.Clear();

        var denseNodes = new PersistedNode[idMap.Count];
        var denseRecords = new PersistedRecord[idMap.Count];

        foreach ((int oldId, int newId) in idMap)
        {
            TKey key = oldIdToKey[oldId];
            _keyToId[key] = newId;
            _idToKey[newId] = key;

            denseNodes[newId] = _collection.Index.ExportNode(newId);
            byte[] serialized = _collection.GetSerializedPayload(newId)
                ?? throw new InvalidOperationException($"missing payload for dense id {newId} during vacuum");
            denseRecords[newId] = new PersistedRecord(newId, EncodeKey(key), serialized);
        }

        _state.ReplaceAll(denseNodes, denseRecords);
    }

    private void UpsertCore(TKey key, ReadOnlySpan<float> vector, TPayload payload)
    {
        ValidateArguments(key, vector, payload);
        lock (KeyGate(key))
        {
            _db.Gate.EnterReadLock();
            try
            {
                _db.ValidateCollection(_state);
                byte[] encodedKey = EncodeKey(key);
                byte[] serialized = _serializer.Serialize(payload);
                PreparedPayload<TPayload> prepared = _collection.PreparePayload(payload, serialized);
                int id;
                if (_keyToId.TryGetValue(key, out id) &&
                    _collection.Index.IsAlive(id) &&
                    _collection.Index.Replace(id, vector))
                {
                    _collection.ReplacePayload(id, prepared);
                }
                else
                {
                    id = _collection.AddCore(vector, prepared);
                    _keyToId[key] = id;
                    _idToKey[id] = key;
                }

                PersistedNode node = _collection.Index.ExportNode(id);
                var record = new PersistedRecord(id, encodedKey, serialized);
                _state.ApplyUpsert(node, record);
                _db.AppendUpsert(_collectionId, node, record);
            }
            finally
            {
                _db.Gate.ExitReadLock();
            }
        }
    }

    private byte[] EncodeKey(TKey key)
    {
        var writer = new ByteWriter();
        KeyCodec<TKey>.Write(key, writer);
        return writer.ToArray();
    }

    private static void ValidateArguments(TKey key, ReadOnlySpan<float> vector, TPayload payload)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(payload);
        if (vector.Length == 0)
        {
            throw new ArgumentException("vector must not be empty", nameof(vector));
        }
    }

    private static void ValidateKey(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
    }
}
