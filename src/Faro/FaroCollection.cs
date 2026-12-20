using System.Buffers;
using Faro.Filtering;
using Faro.Hybrid;
using Faro.Internal;
using Faro.Payload;

namespace Faro;

/// <summary>
/// A vector collection with typed payloads, payload indexes, filtered search and hybrid search.
/// </summary>
/// <remarks>
/// <para>
/// The collection owns an <see cref="HnswIndex"/> plus the payload index set and BM25 inverted
/// index. Vector ids are the stable integers returned by <see cref="Add"/> and are shared by all
/// three structures, so a hit can be resolved back to its typed payload with
/// <see cref="TryGetPayload"/>.
/// </para>
/// <para>
/// Filtered searches are planned from payload-index selectivity: a very selective filter is scored
/// exactly over its candidate ids, while a broad filter traverses the graph with the predicate
/// applied at visit time and an adaptively widened beam. The decision for the last search is
/// exposed through <see cref="LastDecision"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The payload type.</typeparam>
public sealed class FaroCollection<T>
    where T : class
{
    private readonly HnswIndex _index;
    private readonly PayloadStore<T> _payloads;
    private SearchPlanner _planner;
    private readonly Tokenizer _tokenizer;
    private readonly int _defaultEf;
    private readonly int _hybridMultiplier;
    private readonly int _minHybridCandidates;

    /// <summary>Creates a collection over a new HNSW index.</summary>
    /// <param name="schema">The declared payload fields.</param>
    /// <param name="serializer">The AOT-safe payload serializer.</param>
    /// <param name="indexOptions">Options for the owned HNSW index.</param>
    /// <param name="options">Optional collection tuning.</param>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    public FaroCollection(
        PayloadSchema<T> schema,
        IPayloadSerializer<T> serializer,
        HnswOptions indexOptions,
        CollectionOptions? options = null)
        : this(schema, serializer, new HnswIndex(indexOptions), options)
    {
        // HnswIndex validates indexOptions (including null) before this body runs.
    }

    /// <summary>Creates a collection over an existing HNSW index.</summary>
    /// <param name="schema">The declared payload fields.</param>
    /// <param name="serializer">The AOT-safe payload serializer.</param>
    /// <param name="index">The vector index to own.</param>
    /// <param name="options">Optional collection tuning.</param>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The schema declares no fields or no full-text field is available for hybrid search.</exception>
    public FaroCollection(
        PayloadSchema<T> schema,
        IPayloadSerializer<T> serializer,
        HnswIndex index,
        CollectionOptions? options = null)
        : this(schema, serializer, index, options, bm25: null)
    {
    }

    internal FaroCollection(
        PayloadSchema<T> schema,
        IPayloadSerializer<T> serializer,
        HnswIndex index,
        CollectionOptions? options,
        Bm25Index? bm25)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(index);

        options ??= new CollectionOptions();
        if (options.HybridCandidateMultiplier < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HybridCandidateMultiplier must be at least 1.");
        }

        if (options.MinHybridCandidates < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MinHybridCandidates must be at least 1.");
        }

        if (options.DefaultEfSearch is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DefaultEfSearch must be positive when supplied.");
        }

        _index = index;
        _planner = options.Planner ?? new SearchPlanner();
        _tokenizer = options.Tokenizer ?? Tokenizer.Default;
        _defaultEf = options.DefaultEfSearch ?? index.DefaultEfSearch;
        _hybridMultiplier = options.HybridCandidateMultiplier;
        _minHybridCandidates = options.MinHybridCandidates;

        _payloads = new PayloadStore<T>(schema, serializer, _tokenizer,
            bm25 ?? new Bm25Index(options.Bm25K1 ?? 1.5, options.Bm25B ?? 0.75));
        LastDecision = new SearchDecision(
            SearchStrategy.FilteredTraversal,
            0,
            0,
            0,
            _defaultEf);
    }

    /// <summary>Number of live vectors in the collection.</summary>
    public int Count => _index.LiveCount;

    /// <summary>The underlying vector index.</summary>
    public HnswIndex Index => _index;

    /// <summary>The selectivity planner used by filtered searches. May be swapped for tuning.</summary>
    public SearchPlanner Planner
    {
        get => _planner;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _planner = value;
        }
    }

    /// <summary>The BM25 index backing hybrid search.</summary>
    public Bm25Index TextIndex => _payloads.TextIndex;

    /// <summary>The tokenizer used for the full-text field and hybrid queries.</summary>
    public Tokenizer Tokenizer => _tokenizer;

    /// <summary>Name of the declared full-text field, when the schema has one.</summary>
    internal string? FullTextFieldName => _payloads.FullTextFieldName;

    /// <summary>The planner decision made by the most recent search.</summary>
    public SearchDecision LastDecision { get; private set; }

    /// <summary>Adds a vector and its typed payload, returning the new stable id.</summary>
    /// <param name="vector">The vector to add.</param>
    /// <param name="payload">The payload to index and serialize.</param>
    /// <returns>The id assigned to the new vector.</returns>
    public int Add(ReadOnlySpan<float> vector, T payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        // Serialize before touching the graph: a serializer failure must not leave an orphan
        // vector with no payload behind.
        return AddCore(vector, PreparePayload(payload, _payloads.Serialize(payload)));
    }

    internal PreparedPayload<T> PreparePayload(T payload, byte[] serialized) => _payloads.Prepare(payload, serialized);

    /// <summary>Adds a vector using a payload whose selectors and tokenizer have already run.</summary>
    internal int AddCore(ReadOnlySpan<float> vector, PreparedPayload<T> payload)
    {
        int id = _index.Add(vector);
        _payloads.Upsert(id, payload);
        return id;
    }

    /// <summary>Replaces the payload of an existing id without touching its vector or graph links.</summary>
    internal void ReplacePayload(int id, PreparedPayload<T> payload) => _payloads.Upsert(id, payload);

    /// <summary>Removes a vector and all its payload/text index entries.</summary>
    /// <param name="id">The id returned by <see cref="Add"/>.</param>
    /// <returns><see langword="true"/> when an existing live vector was removed.</returns>
    public bool Delete(int id)
    {
        bool removedPayload = _payloads.Delete(id);
        bool removedVector = _index.Delete(id);
        return removedPayload || removedVector;
    }

    /// <summary>Rebuilds the graph without tombstoned nodes.</summary>
    public void Compact() => _index.Compact();

    /// <summary>
    /// Rebuilds the graph, payload indexes and BM25 index densely over <c>0..liveCount-1</c>,
    /// dropping all tombstone slots. Returns the <c>oldId -&gt; newId</c> mapping.
    /// </summary>
    internal Dictionary<int, int> CompactDense()
    {
        Dictionary<int, int> idMap = _index.CompactDense();
        _payloads.ReindexDense(idMap);
        return idMap;
    }

    internal byte[]? GetSerializedPayload(int id) => _payloads.GetSerialized(id);

    /// <summary>Deserializes the payload stored for an id.</summary>
    /// <param name="id">The vector id.</param>
    /// <param name="payload">The deserialized payload when found.</param>
    /// <returns><see langword="true"/> when the id has a payload.</returns>
    public bool TryGetPayload(int id, out T? payload) => _payloads.TryGetPayload(id, out payload);

    /// <summary>Validates that every field referenced by a filter is declared in this schema.</summary>
    internal void ValidateFilterFields(Filter filter) => _payloads.ValidateFields(filter);

    /// <summary>Returns the exact candidate id set of a filter, using the payload indexes.</summary>
    internal HashSet<int> EvaluateFilter(Filter filter) => _payloads.Evaluate(filter);

    /// <summary>Searches by vector, optionally restricted by a payload filter.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="filter">The payload filter, or <see langword="null"/> for unfiltered search.</param>
    /// <param name="efSearch">Beam width override, or <see langword="null"/> for the default.</param>
    /// <returns>Best-first hits.</returns>
    /// <exception cref="ArgumentException">The filter references a field that is not indexed in this schema.</exception>
    public SearchResult[] Search(
        ReadOnlySpan<float> query,
        int k,
        Filter? filter = null,
        int? efSearch = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        int ef = efSearch ?? _defaultEf;
        if (ef <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(efSearch), "efSearch must be positive.");
        }

        if (filter is null || filter.IsAll)
        {
            int live = _index.LiveCount;
            LastDecision = new SearchDecision(SearchStrategy.FilteredTraversal, live, live, live == 0 ? 0 : 1, ef);
            return _index.Search(query, k, ef);
        }

        _index.ValidateQuery(query);
        _payloads.ValidateFields(filter);
        HashSet<int> candidates = _payloads.Evaluate(filter);
        // A concurrent delete can lower LiveCount after the candidate snapshot was captured.
        SearchDecision decision = _planner.Plan(candidates.Count, Math.Max(candidates.Count, _index.LiveCount), ef);
        LastDecision = decision;

        if (candidates.Count == 0)
        {
            return [];
        }

        if (decision.Strategy == SearchStrategy.ExactCandidates)
        {
            return SearchExactCandidates(query, k, candidates);
        }

        return _index.SearchFiltered(
            query,
            k,
            id => _payloads.Matches(id, filter),
            decision.EffectiveEf,
            candidates);
    }

    /// <summary>Searches by vector using <see cref="FaroSearchOptions"/>, including optional score thresholding.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="options">Search options (filter, beam width and optional score threshold).</param>
    /// <returns>Best-first hits satisfying any configured threshold.</returns>
    public SearchResult[] Search(ReadOnlySpan<float> query, int k, FaroSearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateThreshold(options.ScoreThreshold);

        SearchResult[] hits = Search(query, k, options.Filter, options.EfSearch);
        return ApplyThreshold(hits, options.ScoreThreshold);
    }

    /// <summary>
    /// Searches multiple queries in parallel, sharing a single payload-filter evaluation across
    /// the batch when a filter is supplied.
    /// </summary>
    /// <param name="queries">The query vectors.</param>
    /// <param name="k">Maximum number of hits per query; must be positive.</param>
    /// <param name="options">Optional filter, beam width and score threshold applied to every query.</param>
    /// <returns>An array of best-first hit arrays in the same order as <paramref name="queries"/>.</returns>
    public SearchResult[][] SearchBatch(
        IReadOnlyList<float[]> queries,
        int k,
        FaroSearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        int ef = options?.EfSearch ?? _defaultEf;
        if (ef <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EfSearch must be positive.");
        }

        float? threshold = options?.ScoreThreshold;
        ValidateThreshold(threshold);

        Filter? filter = options?.Filter;
        if (filter is not null && !filter.IsAll)
        {
            _payloads.ValidateFields(filter);
        }

        if (queries.Count == 0)
        {
            return [];
        }

        for (int i = 0; i < queries.Count; i++)
        {
            if (queries[i] is null)
            {
                throw new ArgumentException($"query at index {i} is null.", nameof(queries));
            }

            _index.ValidateQuery(queries[i]);
        }

        if (queries.Count == 1)
        {
            return [ApplyThreshold(Search(queries[0], k, filter, ef), threshold)];
        }

        if (filter is null || filter.IsAll)
        {
            int live = _index.LiveCount;
            LastDecision = new SearchDecision(SearchStrategy.FilteredTraversal, live, live, live == 0 ? 0 : 1, ef);
            SearchResult[][] raw = _index.SearchBatch(queries, k, ef);
            if (threshold is not null)
            {
                for (int i = 0; i < raw.Length; i++)
                {
                    raw[i] = ApplyThreshold(raw[i], threshold);
                }
            }

            return raw;
        }

        HashSet<int> candidates = _payloads.Evaluate(filter);
        SearchDecision decision = _planner.Plan(candidates.Count, Math.Max(candidates.Count, _index.LiveCount), ef);
        LastDecision = decision;

        var results = new SearchResult[queries.Count][];
        if (candidates.Count == 0)
        {
            for (int i = 0; i < results.Length; i++)
            {
                results[i] = [];
            }

            return results;
        }

        if (decision.Strategy == SearchStrategy.ExactCandidates)
        {
            Parallel.For(0, queries.Count, i =>
                results[i] = ApplyThreshold(SearchExactCandidates(queries[i], k, candidates), threshold));
        }
        else
        {
            Parallel.For(0, queries.Count, i =>
                results[i] = ApplyThreshold(
                    _index.SearchFiltered(queries[i], k, candidates.Contains, decision.EffectiveEf, candidates),
                    threshold));
        }

        return results;
    }

    private static void ValidateThreshold(float? threshold)
    {
        if (threshold is float value && !float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), value, "ScoreThreshold must be finite.");
        }
    }

    private SearchResult[] ApplyThreshold(SearchResult[] hits, float? threshold)
    {
        if (threshold is not float cutoff || hits.Length == 0)
        {
            return hits;
        }

        bool lowerIsCloser = Distances.LowerIsCloser(_index.Distance);
        // Hits are already ordered best-first, so all passing hits form a contiguous prefix.
        int keep = 0;
        while (keep < hits.Length &&
               (lowerIsCloser ? hits[keep].Score <= cutoff : hits[keep].Score >= cutoff))
        {
            keep++;
        }

        return keep == hits.Length ? hits : keep == 0 ? [] : hits.AsSpan(0, keep).ToArray();
    }

    /// <summary>
    /// Searches by vector and reranks candidates with Maximal Marginal Relevance (MMR,
    /// Carbonell &amp; Goldstein 1998) to balance query relevance against diversity among selected
    /// results. Useful in RAG pipelines to avoid returning near-duplicate chunks.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of diversified hits to return; must be positive.</param>
    /// <param name="lambda">
    /// Relevance-vs-diversity weight in <c>[0, 1]</c>. <c>1.0</c> is pure relevance (same ranking
    /// as <see cref="Search(ReadOnlySpan{float}, int, Filter?, int?)"/>); <c>0.0</c> maximizes diversity after picking the closest hit.
    /// Defaults to <c>0.5</c>.
    /// </param>
    /// <param name="fetchK">
    /// Candidate pool size retrieved before MMR selection. Must be at least <paramref name="k"/>
    /// when supplied; defaults to <c>max(4 * k, 20)</c>.
    /// </param>
    /// <param name="filter">Optional payload filter.</param>
    /// <param name="efSearch">Beam width override, or <see langword="null"/> for the default.</param>
    /// <returns>
    /// Up to <paramref name="k"/> hits ordered by MMR selection step, each carrying its original
    /// query <see cref="SearchResult.Score"/>.
    /// </returns>
    public SearchResult[] SearchMmr(
        ReadOnlySpan<float> query,
        int k,
        double lambda = 0.5,
        int? fetchK = null,
        Filter? filter = null,
        int? efSearch = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        if (double.IsNaN(lambda) || lambda < 0.0 || lambda > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lambda), lambda, "lambda must be in [0, 1].");
        }

        int poolSize = fetchK ?? (int)Math.Min(int.MaxValue, Math.Max((long)k * 4, 20L));
        if (poolSize < k)
        {
            throw new ArgumentOutOfRangeException(nameof(fetchK), fetchK, "fetchK must be at least k.");
        }

        SearchResult[] candidates = Search(query, poolSize, filter, efSearch);
        int limit = Math.Min(k, candidates.Length);
        if (limit <= 1 || lambda == 1.0)
        {
            return limit == candidates.Length ? candidates : candidates.AsSpan(0, limit).ToArray();
        }

        return SelectMmr(candidates, limit, lambda);
    }

    private SearchResult[] SelectMmr(SearchResult[] candidates, int limit, double lambda)
    {
        int n = candidates.Length;
        int dimensions = _index.Dimensions;
        Distance metric = _index.Distance;
        bool normalizedCosine = _index.NormalizesOnAdd;
        bool hamming = metric == Distance.Hamming;

        // Materialize candidate vectors once so pairwise similarity stays O(k * fetchK) without
        // repeated index lookups.
        var vectors = new float[n][];
        ulong[][]? packed = hamming ? new ulong[n][] : null;
        int words = hamming ? BitVectors.WordsFor(dimensions) : 0;
        var hasVector = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var buf = new float[dimensions];
            if (_index.TryGetVector(candidates[i].Id, buf))
            {
                vectors[i] = buf;
                hasVector[i] = true;
                if (hamming)
                {
                    var bits = new ulong[words];
                    BitVectors.PackSignBits(buf, bits);
                    packed![i] = bits;
                }
            }
            else
            {
                vectors[i] = [];
            }
        }

        var querySim = new double[n];
        for (int i = 0; i < n; i++)
        {
            querySim[i] = ToSimilarity(metric, dimensions, candidates[i].Score);
        }

        var selected = new SearchResult[limit];
        var used = new bool[n];
        var maxSimToSelected = new double[n];
        Array.Fill(maxSimToSelected, double.NegativeInfinity);

        // Step 0: always pick the single most relevant candidate (candidates[0] is best-first).
        selected[0] = candidates[0];
        used[0] = true;
        int lastPicked = 0;

        for (int step = 1; step < limit; step++)
        {
            int bestIndex = -1;
            double bestMmr = double.NegativeInfinity;

            for (int i = 0; i < n; i++)
            {
                if (used[i])
                {
                    continue;
                }

                if (hasVector[lastPicked] && hasVector[i])
                {
                    float pairDistance = hamming
                        ? BitKernels.Hamming(packed![lastPicked], packed[i])
                        : PairDistance(metric, normalizedCosine, vectors[lastPicked], vectors[i]);
                    double pairSim = ToSimilarity(metric, dimensions, pairDistance);
                    if (pairSim > maxSimToSelected[i])
                    {
                        maxSimToSelected[i] = pairSim;
                    }
                }

                double redundancy = double.IsNegativeInfinity(maxSimToSelected[i]) ? 0.0 : maxSimToSelected[i];
                double mmr = (lambda * querySim[i]) - ((1.0 - lambda) * redundancy);
                if (bestIndex < 0 ||
                    mmr > bestMmr ||
                    (mmr == bestMmr && (querySim[i] > querySim[bestIndex] ||
                        (querySim[i] == querySim[bestIndex] && candidates[i].Id < candidates[bestIndex].Id))))
                {
                    bestMmr = mmr;
                    bestIndex = i;
                }
            }

            selected[step] = candidates[bestIndex];
            used[bestIndex] = true;
            lastPicked = bestIndex;
        }

        return selected;
    }

    private static float PairDistance(Distance metric, bool normalizedCosine, ReadOnlySpan<float> a, ReadOnlySpan<float> b) =>
        metric switch
        {
            Distance.Cosine => normalizedCosine ? 1f - VectorKernels.Dot(a, b) : VectorKernels.Cosine(a, b),
            Distance.DotProduct => VectorKernels.Dot(a, b),
            Distance.Euclidean => VectorKernels.EuclideanSquared(a, b),
            _ => throw new InvalidOperationException($"Unknown distance metric '{metric}'."),
        };

    private static double ToSimilarity(Distance metric, int dimensions, float score) => metric switch
    {
        Distance.Cosine => 1.0 - score,
        Distance.DotProduct => score,
        Distance.Euclidean => 1.0 / (1.0 + Math.Sqrt(Math.Max(0.0, score))),
        Distance.Hamming => 1.0 - (score / Math.Max(1, dimensions)),
        _ => throw new InvalidOperationException($"Unknown distance metric '{metric}'."),
    };

    /// <summary>Runs a vector and BM25 search and merges the two rankings.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="text">The full-text query.</param>
    /// <param name="k">Maximum number of fused hits.</param>
    /// <param name="fusion">Fusion strategy; defaults to reciprocal rank fusion with k=60.</param>
    /// <param name="filter">Optional payload filter applied to both legs.</param>
    /// <param name="efSearch">Beam width override for the vector leg.</param>
    /// <returns>Fused hits, best first.</returns>
    /// <exception cref="InvalidOperationException">The schema has no full-text field.</exception>
    public HybridResult[] HybridSearch(
        ReadOnlySpan<float> query,
        string text,
        int k,
        Fusion? fusion = null,
        Filter? filter = null,
        int? efSearch = null)
    {
        if (_payloads.FullTextFieldName is null)
        {
            throw new InvalidOperationException("hybrid search requires a full-text field in the payload schema");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        ArgumentNullException.ThrowIfNull(text);
        _index.ValidateQuery(query);
        if (efSearch is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(efSearch), "efSearch must be positive.");
        }

        fusion ??= Fusion.Rrf();
        int candidateLimit = (int)Math.Min(int.MaxValue, Math.Max((long)k * _hybridMultiplier, _minHybridCandidates));

        HashSet<int> allowed;
        if (filter is null || filter.IsAll)
        {
            allowed = _payloads.AllIds();
        }
        else
        {
            _payloads.ValidateFields(filter);
            allowed = _payloads.Evaluate(filter);
        }

        if (allowed.Count == 0)
        {
            return [];
        }

        SearchResult[] vectorHits = Search(query, candidateLimit, filter, efSearch);
        var vectorLeg = new List<SearchResult>(vectorHits.Length);
        foreach (SearchResult hit in vectorHits)
        {
            if (allowed.Contains(hit.Id))
            {
                vectorLeg.Add(hit);
            }
        }

        (int DocId, double Score)[] textLeg = TextIndex.Search(
            text,
            _tokenizer,
            candidateLimit,
            allowed.Contains);

        return fusion.Fuse(vectorLeg, textLeg, Distances.LowerIsCloser(_index.Distance), k);
    }

    private SearchResult[] SearchExactCandidates(ReadOnlySpan<float> query, int k, IReadOnlyCollection<int> ids)
    {
        int limit = Math.Min(k, ids.Count);
        if (limit == 0)
        {
            return [];
        }

        var results = new SearchResult[limit];
        int dimensions = _index.Dimensions;
        bool hamming = _index.Distance == Distance.Hamming;

        float[]? normalized = null;
        ReadOnlySpan<float> prepared = query;
        if (_index.NormalizesOnAdd)
        {
            normalized = FaroPool<float>.Instance.Rent(dimensions);
            Distances.CopyNormalized(query, normalized.AsSpan(0, dimensions));
            prepared = normalized.AsSpan(0, dimensions);
        }

        ulong[]? packedQuery = null;
        ulong[]? scratch = null;
        if (hamming)
        {
            int words = BitVectors.WordsFor(dimensions);
            packedQuery = FaroPool<ulong>.Instance.Rent(words);
            scratch = FaroPool<ulong>.Instance.Rent(words);
            BitVectors.PackSignBits(query, packedQuery.AsSpan(0, words));
        }

        float[] stored = FaroPool<float>.Instance.Rent(dimensions);
        try
        {
            HeapOrder order = Distances.LowerIsCloser(_index.Distance)
                ? HeapOrder.MaxIdDescending
                : HeapOrder.MinIdDescending;
            using var heap = DistanceHeap.Rent(order, limit);

            foreach (int id in ids)
            {
                Span<float> destination = stored.AsSpan(0, dimensions);
                if (!_index.TryGetVector(id, destination))
                {
                    continue;
                }

                float score = VectorScoreHelper.Score(
                    _index.Distance,
                    _index.NormalizesOnAdd,
                    prepared,
                    packedQuery is null ? default : packedQuery.AsSpan(0, BitVectors.WordsFor(dimensions)),
                    destination,
                    scratch is null ? default : scratch.AsSpan(0, BitVectors.WordsFor(dimensions)));
                heap.PushBounded(limit, score, id);
            }

            int written = heap.Count;
            int index = written;
            while (heap.TryPop(out float score, out int id))
            {
                results[--index] = new SearchResult(id, score);
            }

            return written == results.Length ? results : results.AsSpan(0, written).ToArray();
        }
        finally
        {
            if (normalized is not null)
            {
                FaroPool<float>.Instance.Return(normalized);
            }

            if (packedQuery is not null)
            {
                FaroPool<ulong>.Instance.Return(packedQuery);
            }

            if (scratch is not null)
            {
                FaroPool<ulong>.Instance.Return(scratch);
            }

            FaroPool<float>.Instance.Return(stored);
        }
    }
}
