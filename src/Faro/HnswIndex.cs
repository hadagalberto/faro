using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Faro.Internal;
using Faro.Persistence;

namespace Faro;

/// <summary>
/// Hierarchical Navigable Small World graph index (Malkov &amp; Yashunin, 2016/2018).
/// </summary>
/// <remarks>
/// <para>
/// Nodes are assigned an exponentially distributed level and linked on every layer from their
/// level down to 0. Searches enter at the highest node and greedily descend, then run a
/// best-first beam search on layer 0. Construction uses Algorithm 4's heuristic neighbour
/// selection so the graph stays diverse rather than degenerating into a nearest-neighbour chain.
/// </para>
/// <para>
/// Concurrency: each node has its own gate; inserts only lock the few nodes they link, so many
/// inserts proceed in parallel. Adjacency lists are copy-on-write, so searches traverse them
/// without locks and run concurrently with inserts and deletes. Topology snapshots are captured
/// under a short state lock; the expensive distance work happens outside it. Deletes are
/// tombstones with neighbour repair, and <see cref="Compact"/> rebuilds a graph free of deleted
/// nodes while preserving stable ids.
/// </para>
/// <para>
/// The <see cref="Search(ReadOnlySpan{float},int,Span{SearchResult})"/> overload is allocation-free
/// in steady state: heaps, visited stamps and candidate buffers are pooled.
/// </para>
/// </remarks>
public sealed class HnswIndex
{
    // Levels beyond this are astronomically unlikely for the paper's mL = 1/ln(M); the cap keeps
    // per-node layer arrays bounded even for adversarial seeds and small M.
    private const int MaxSupportedLevel = 24;

    private readonly int _dimensions;
    private readonly Distance _distance;
    private readonly bool _normalize;
    private readonly bool _lowerIsCloser;
    private readonly int _wordsPerVector;
    private readonly int _m;
    private readonly int _m0;
    private readonly int _efConstruction;
    private readonly int _efSearch;
    private readonly double _levelMultiplier;
    private readonly ulong? _seed;
    private readonly bool _extendCandidates;
    private readonly bool _keepPruned;
    private readonly double _mc;

    private readonly QuantizationOptions? _quantization;
    private readonly int _codeLength;
    private readonly object _quantLock = new();
    private readonly List<float[]> _trainingSample = new();
    private byte[]? _codes;
    private Quantizer? _quantizer;

    private readonly object _stateLock = new();
    private readonly ReaderWriterLockSlim? _persistenceGate;
    // Structural writers (Delete, Replace, Compact, Restore) repair or rewire neighbourhoods that
    // concurrent inserts would otherwise link into half-way through, stranding whole groups of
    // nodes (improvement item 1's concurrent probe). Inserts share the read side, so parallel
    // builds keep their throughput; searches never take this lock (adjacency is copy-on-write).
    private readonly ReaderWriterLockSlim _topologyLock = new(LockRecursionPolicy.NoRecursion);
    private long _incomingExamined;
    private HnswNode?[] _nodes;
    private int _count;
    private int _entryPointId = -1;
    private int _maxLevel = -1;
    private int _liveCount;

    /// <summary>Creates an HNSW index with the given options.</summary>
    /// <param name="options">The index configuration.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its valid range.</exception>
    /// <exception cref="ArgumentException"><see cref="HnswOptions.NormalizeOnAdd"/> is set for a non-cosine metric.</exception>
    public HnswIndex(HnswOptions options)
        : this(options, null)
    {
    }

    internal HnswIndex(HnswOptions options, ReaderWriterLockSlim? persistenceGate)
    {
        ArgumentNullException.ThrowIfNull(options);
        _persistenceGate = persistenceGate;

        if (options.Dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Dimensions, "Dimensions must be positive.");
        }

        if (options.InitialCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.InitialCapacity, "InitialCapacity must be positive.");
        }

        if (options.M < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.M, "M must be at least 2.");
        }

        if (options.EfConstruction < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.EfConstruction, "EfConstruction must be positive.");
        }

        if (options.EfSearch < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.EfSearch, "EfSearch must be positive.");
        }

        if (options.Mc < 1.0 || double.IsNaN(options.Mc) || double.IsInfinity(options.Mc))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Mc, "Mc must be a finite value >= 1.");
        }

        double multiplier = options.LevelMultiplier ?? (1.0 / Math.Log(options.M));
        if (multiplier <= 0 || double.IsNaN(multiplier) || double.IsInfinity(multiplier))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.LevelMultiplier, "LevelMultiplier must be a finite positive value.");
        }

        _dimensions = options.Dimensions;
        _distance = options.Distance;
        _normalize = options.NormalizeOnAdd ?? (options.Distance == Distance.Cosine);
        if (_normalize && _distance != Distance.Cosine)
        {
            throw new ArgumentException("NormalizeOnAdd is only supported for Distance.Cosine.", nameof(options));
        }

        _lowerIsCloser = Distances.LowerIsCloser(_distance);
        _wordsPerVector = BitVectors.WordsFor(_dimensions);
        _m = options.M;
        _m0 = 2 * options.M;
        _efConstruction = options.EfConstruction;
        _efSearch = options.EfSearch;
        _levelMultiplier = multiplier;
        _seed = options.Seed is null ? null : unchecked((ulong)options.Seed.Value);
        _extendCandidates = options.ExtendCandidates;
        _keepPruned = options.KeepPrunedConnections;
        _mc = options.Mc;
        _nodes = new HnswNode?[options.InitialCapacity];

        _quantization = options.Quantization;
        if (_quantization is not null)
        {
            _quantization.ValidateCompatibility(_dimensions, _distance);
            _codeLength = _quantization.CodeLengthFor(_dimensions, _distance);
            if ((long)options.InitialCapacity * _codeLength > Array.MaxLength)
            {
                throw new ArgumentOutOfRangeException(nameof(options), options.InitialCapacity, "InitialCapacity exceeds the maximum code array size.");
            }

            _codes = new byte[options.InitialCapacity * _codeLength];
            _quantizer = _quantization.PreTrained;
        }
    }

    /// <summary>
    /// Number of node ids allocated so far, <b>including deleted nodes</b>. Ids are never reused,
    /// and <see cref="Compact"/> keeps them, so this value only grows. It is the exclusive upper
    /// bound of the ids in use, not the number of searchable vectors: use <see cref="LiveCount"/>.
    /// </summary>
    public int Count
    {
        get { lock (_stateLock) { return _count; } }
    }

    /// <summary>Number of live (non-deleted) nodes: the number of vectors a search can return.</summary>
    public int LiveCount => Volatile.Read(ref _liveCount);

    /// <summary>
    /// Whether the most recent <see cref="Restore"/> used the persisted adjacency pages as-is
    /// instead of rebuilding the graph from vectors. Rebuilds are O(n·log n); a stored-graph load
    /// is linear in the number of edges.
    /// </summary>
    internal bool RestoredFromStoredTopology { get; private set; }

    /// <summary>Number of dimensions of stored vectors.</summary>
    public int Dimensions => _dimensions;

    /// <summary>The distance metric of this index.</summary>
    public Distance Distance => _distance;

    /// <summary>
    /// Maximum links per node on layers above 0 (layer 0 allows twice as many). For a collection
    /// reopened from disk this is the value stored at creation.
    /// </summary>
    public int M => _m;

    /// <summary>Candidate list size used while inserting. For a reopened collection, the stored value.</summary>
    public int EfConstruction => _efConstruction;

    /// <summary>Whether vectors are normalized on insertion (relevant for cosine scoring).</summary>
    internal bool NormalizesOnAdd => _normalize;

    /// <summary>The configured default search beam.</summary>
    internal int DefaultEfSearch => _efSearch;

    /// <summary>Highest layer currently present in the graph (-1 when empty).</summary>
    public int MaxLevel
    {
        get { lock (_stateLock) { return _maxLevel; } }
    }

    /// <summary>Id of the current entry point (-1 when empty). Internal for invariant tests.</summary>
    internal int EntryPointId
    {
        get { lock (_stateLock) { return _entryPointId; } }
    }

    /// <summary>Captures a consistent topology snapshot. Internal for invariant tests.</summary>
    internal HnswGraphView CurrentView => CaptureView();

    /// <summary>
    /// Inserts a vector and returns its stable internal id (sequential from 0). Ids are never
    /// reused, including after deletes and <see cref="Compact"/>.
    /// </summary>
    /// <param name="vector">The vector to store; its length must equal <see cref="Dimensions"/>.</param>
    /// <returns>The internal id of the inserted node.</returns>
    /// <exception cref="ArgumentException"><paramref name="vector"/> has the wrong length or a non-finite value.</exception>
    /// <remarks>Many inserts may run concurrently; each only locks the nodes it links.</remarks>
    public int Add(ReadOnlySpan<float> vector)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ValidateVector(vector);

        float[] stored;
        ulong[]? bits = null;
        if (_distance == Distance.Hamming)
        {
            bits = new ulong[_wordsPerVector];
            BitVectors.PackSignBits(vector, bits);
            stored = [];
        }
        else
        {
            stored = new float[_dimensions];
            if (_normalize)
            {
                Distances.CopyNormalized(vector, stored);
            }
            else
            {
                vector.CopyTo(stored);
            }
        }

        int id;
        int oldEntry;
        int oldMax;
        HnswNode node;
        HnswGraphView view;
        _topologyLock.EnterReadLock();
        try
        {
            lock (_stateLock)
            {
                id = _count;
                oldEntry = _entryPointId;
                oldMax = _maxLevel;

                int level = AssignLevel(id);
                EnsureCapacity(id + 1);
                node = new HnswNode(
                    id,
                    level,
                    VectorData.FromFloats(stored),
                    bits is null ? null : VectorData.FromBits(bits),
                    level);
                _nodes[id] = node;
                _count = id + 1;
                if (_maxLevel < level)
                {
                    _maxLevel = level;
                    _entryPointId = id;
                }

                view = new HnswGraphView(_nodes, _count, _entryPointId, _maxLevel);
            }

            if (_quantization is not null)
            {
                ReadOnlySpan<float> encodeSource = _distance == Distance.Hamming ? vector : node.Vector.Floats;
                lock (_quantLock)
                {
                    Quantizer? quantizer = Volatile.Read(ref _quantizer);
                    if (quantizer is null)
                    {
                        if (_trainingSample.Count < QuantizationRuntime.TrainingSampleSize)
                        {
                            _trainingSample.Add(encodeSource.ToArray());
                        }
                    }
                    else if (_distance == Distance.Hamming)
                    {
                        quantizer.EncodePacked(node.Bits!.Bits, _codes!.AsSpan(id * _codeLength, _codeLength));
                    }
                    else
                    {
                        quantizer.Encode(encodeSource, _codes!.AsSpan(id * _codeLength, _codeLength));
                    }
                }
            }

            InsertNode(node, view, oldEntry, oldMax);
            Interlocked.Increment(ref _liveCount);
            return id;
        }
        finally
        {
            _topologyLock.ExitReadLock();
        }
    }

    /// <summary>
    /// The live node with the highest level, lowest id on ties, or -1 when there is none. This is
    /// the entry-point rule (improvement item 1): the entry point must never be a tombstone,
    /// because nothing links back to a deleted node and every later insert would be unreachable.
    /// </summary>
    private static int HighestLiveNode(HnswGraphView view, int excludedId = -1)
    {
        int entry = -1;
        int level = -1;
        for (int id = 0; id < view.Count; id++)
        {
            if (id != excludedId && view.Nodes[id] is { Deleted: false } candidate && candidate.Level > level)
            {
                entry = id;
                level = candidate.Level;
            }
        }

        return entry;
    }

    /// <summary>Searches for the <paramref name="k"/> nearest live nodes using the configured efSearch.</summary>
    /// <param name="query">The query vector; its length must equal <see cref="Dimensions"/>.</param>
    /// <param name="k">Maximum number of hits; must be positive.</param>
    /// <returns>Best-first hits in a freshly allocated array of at most min(k, live count).</returns>
    public SearchResult[] Search(ReadOnlySpan<float> query, int k) => Search(query, k, _efSearch);

    /// <summary>Searches for the <paramref name="k"/> nearest live nodes with an explicit beam width.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits; must be positive.</param>
    /// <param name="efSearch">Beam width; at least <paramref name="k"/> is used.</param>
    /// <returns>Best-first hits in a freshly allocated array.</returns>
    public SearchResult[] Search(ReadOnlySpan<float> query, int k, int efSearch)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ValidateEf(efSearch);
        int capacity = EstimateResultCapacity(k);
        var results = new SearchResult[capacity];
        int written = SearchCore(query, k, results, efSearch);
        return written == results.Length ? results : results.AsSpan(0, written).ToArray();
    }

    /// <summary>
    /// Searches into <paramref name="results"/> with the configured efSearch. Allocation-free in
    /// steady state; returns the number of hits written (at most min(k, results.Length, live count)).
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits; must be positive.</param>
    /// <param name="results">Destination buffer.</param>
    public int Search(ReadOnlySpan<float> query, int k, Span<SearchResult> results) =>
        Search(query, k, results, _efSearch);

    /// <summary>Searches into <paramref name="results"/> with an explicit beam width.</summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits; must be positive.</param>
    /// <param name="results">Destination buffer.</param>
    /// <param name="efSearch">Beam width; at least <paramref name="k"/> is used.</param>
    public int Search(ReadOnlySpan<float> query, int k, Span<SearchResult> results, int efSearch)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ValidateEf(efSearch);
        return SearchCore(query, k, results, efSearch);
    }

    /// <summary>
    /// Searches multiple queries in parallel using the configured efSearch, returning one
    /// best-first result array per query in input order.
    /// </summary>
    /// <param name="queries">The query vectors.</param>
    /// <param name="k">Maximum number of hits per query; must be positive.</param>
    /// <returns>An array of result arrays, one per query.</returns>
    public SearchResult[][] SearchBatch(IReadOnlyList<float[]> queries, int k) =>
        SearchBatch(queries, k, _efSearch);

    /// <summary>
    /// Searches multiple queries in parallel with an explicit beam width, returning one best-first
    /// result array per query in input order.
    /// </summary>
    /// <param name="queries">The query vectors.</param>
    /// <param name="k">Maximum number of hits per query; must be positive.</param>
    /// <param name="efSearch">Beam width; at least <paramref name="k"/> is used.</param>
    /// <returns>An array of result arrays, one per query.</returns>
    public SearchResult[][] SearchBatch(IReadOnlyList<float[]> queries, int k, int efSearch)
    {
        ArgumentNullException.ThrowIfNull(queries);
        ValidateK(k);
        ValidateEf(efSearch);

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

            ValidateQuery(queries[i]);
        }

        if (queries.Count == 1)
        {
            return [Search(queries[0], k, efSearch)];
        }

        var output = new SearchResult[queries.Count][];
        Parallel.For(0, queries.Count, i => output[i] = Search(queries[i], k, efSearch));
        return output;
    }

    /// <summary>
    /// Marks a node deleted (tombstone), removes all links pointing to it and reconnects its
    /// neighbours so the live graph stays traversable. The node id is never reused.
    /// </summary>
    /// <param name="id">The internal id to delete.</param>
    /// <returns><see langword="true"/> when a live node was deleted; <see langword="false"/> when the id is unknown or already deleted.</returns>
    public bool Delete(int id)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ArgumentOutOfRangeException.ThrowIfNegative(id);

        _topologyLock.EnterWriteLock();
        try
        {
            HnswGraphView view = CaptureView();
            if (id >= view.Count)
            {
                return false;
            }

            HnswNode? node = view.Nodes[id];
            if (node is null || node.Deleted)
            {
                return false;
            }

            lock (_stateLock)
            {
                node.Deleted = true;
                if (_entryPointId == id)
                {
                    // Improvement item 1: never leave a tombstone as the entry point. Pick the
                    // highest live node (lowest id on ties); an empty graph resets to -1 so the
                    // next Add becomes the entry point.
                    HnswGraphView current = new(_nodes, _count, _entryPointId, _maxLevel);
                    int entry = HighestLiveNode(current);
                    _entryPointId = entry;
                    _maxLevel = entry < 0 ? -1 : _nodes[entry]!.Level;
                }
            }

            Interlocked.Decrement(ref _liveCount);

            for (int layer = 0; layer <= node.Level; layer++)
            {
                // Pruning can leave links asymmetric: a live node may hold a link to the victim
                // even when the victim no longer links back to it. The reverse index lists every
                // such node (improvement item 6), so only those are visited instead of the whole
                // graph, in the same ascending order the full sweep used.
                int[] sources = IncomingSources(node, layer, view);
                var repair = new List<int>();
                foreach (int otherId in sources)
                {
                    HnswNode? other = view.Nodes[otherId];
                    if (other is null || layer > other.Level)
                    {
                        continue;
                    }

                    if (Array.IndexOf(other.GetLinks(layer), id) >= 0)
                    {
                        other.RemoveLinks(layer, id);
                        if (!other.Deleted)
                        {
                            repair.Add(otherId);
                        }
                    }
                }

                // Repair the connectivity spine: drop every reference to the tombstone and
                // re-link the nodes it used to connect so the spanning structure stays whole.
                var spineAffected = new List<int>();
                foreach (int spineId in node.GetBackbone(layer))
                {
                    if ((uint)spineId < (uint)view.Count && view.Nodes[spineId] is { Deleted: false })
                    {
                        spineAffected.Add(spineId);
                    }
                }

                foreach (int otherId in sources)
                {
                    HnswNode? other = view.Nodes[otherId];
                    if (other is null || layer > other.Level)
                    {
                        continue;
                    }

                    if (Array.IndexOf(other.GetBackbone(layer), id) >= 0)
                    {
                        other.RemoveBackbone(layer, id);
                        if (!other.Deleted)
                        {
                            spineAffected.Add(otherId);
                        }
                    }
                }

                if (spineAffected.Count >= 2)
                {
                    HnswNode? hub = view.Nodes[spineAffected[0]];
                    if (hub is not null)
                    {
                        for (int i = 1; i < spineAffected.Count; i++)
                        {
                            HnswNode? leaf = view.Nodes[spineAffected[i]];
                            if (leaf is not null && !leaf.Deleted)
                            {
                                AddBackboneEdge(hub, leaf, layer, view);
                            }
                        }
                    }
                }

                if (repair.Count < 2)
                {
                    continue;
                }

                int maxDegree = layer == 0 ? _m0 : _m;
                foreach (int a in repair)
                {
                    HnswNode? aNode = view.Nodes[a];
                    if (aNode is null || aNode.Deleted)
                    {
                        continue;
                    }

                    // Simple distance-ranked repair: much cheaper than re-running the full
                    // Algorithm 4 heuristic for every survivor of a tombstone.
                    int[] chosen = SelectClosest(aNode, repair, layer, maxDegree, view);
                    foreach (int b in chosen)
                    {
                        HnswNode? bNode = view.Nodes[b];
                        if (bNode is not null && !bNode.Deleted && b != a)
                        {
                            LinkWithDegreeCap(aNode, bNode, layer, maxDegree, view);
                        }
                    }
                }
            }

            // Nothing links to a tombstone any more and nothing new ever will.
            node.ClearIncoming();
            return true;
        }
        finally
        {
            _topologyLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Rebuilds the graph from the live nodes, dropping every tombstone and every link to one.
    /// Node ids and levels are preserved. Searches that started before the call keep using the
    /// previous snapshot; new searches see the compacted graph.
    /// </summary>
    public void Compact()
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        _topologyLock.EnterWriteLock();
        try
        {
            lock (_stateLock)
            {
                HnswGraphView oldView = new(_nodes, _count, _entryPointId, _maxLevel);
                var newNodes = new HnswNode?[_nodes.Length];
                int live = 0;

                for (int id = 0; id < oldView.Count; id++)
                {
                    HnswNode? old = oldView.Nodes[id];
                    if (old is null || old.Deleted)
                    {
                        continue;
                    }

                    // Vector descriptors are immutable (updates swap the descriptor), so they can
                    // be shared with the old snapshot — including mapped checkpoint slices.
                    newNodes[id] = new HnswNode(id, old.Level, old.Vector, old.Bits, old.Level);
                    live++;
                }

                int maxLevel = -1;
                int entry = -1;
                for (int id = 0; id < oldView.Count; id++)
                {
                    HnswNode? node = newNodes[id];
                    if (node is null)
                    {
                        continue;
                    }

                    int previousEntry = entry;
                    int previousMax = maxLevel;
                    if (maxLevel < node.Level)
                    {
                        maxLevel = node.Level;
                        entry = id;
                    }

                    var partial = new HnswGraphView(newNodes, id + 1, entry, maxLevel);
                    InsertNode(node, partial, previousEntry, previousMax);
                }

                Volatile.Write(ref _liveCount, live);
                _nodes = newNodes;
                _count = oldView.Count;
                _entryPointId = entry;
                _maxLevel = maxLevel;
            }
        }
        finally
        {
            _topologyLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Rebuilds the graph densely with live nodes renumbered <c>0..liveCount-1</c>, dropping all
    /// tombstone slots, detaching mapped vector slices into owned arrays and remapping quantization
    /// codes. Returns the <c>oldId -&gt; newId</c> mapping used by <see cref="FaroDb.Vacuum"/>.
    /// </summary>
    internal Dictionary<int, int> CompactDense()
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        _topologyLock.EnterWriteLock();
        try
        {
            lock (_stateLock)
            {
                HnswGraphView oldView = new(_nodes, _count, _entryPointId, _maxLevel);
                var idMap = new Dictionary<int, int>();
                for (int oldId = 0; oldId < oldView.Count; oldId++)
                {
                    if (oldView.Nodes[oldId] is { Deleted: false })
                    {
                        idMap.Add(oldId, idMap.Count);
                    }
                }

                int live = idMap.Count;
                int newCapacity = Math.Max(live, 16);
                var newNodes = new HnswNode?[newCapacity];

                foreach ((int oldId, int newId) in idMap)
                {
                    HnswNode old = oldView.Nodes[oldId]!;
                    // Materialize owned copies so the dense nodes never hold offsets from a
                    // pre-vacuum checkpoint mapping.
                    VectorData vector = _distance == Distance.Hamming
                        ? VectorData.Empty
                        : VectorData.FromFloats(old.Vector.Floats.ToArray());
                    VectorData? bits = _distance == Distance.Hamming
                        ? VectorData.FromBits(old.Bits!.Bits.ToArray())
                        : null;
                    newNodes[newId] = new HnswNode(newId, old.Level, vector, bits, old.Level);
                }

                if (_quantization is not null && _codes is not null)
                {
                    lock (_quantLock)
                    {
                        var newCodes = new byte[newCapacity * _codeLength];
                        if (Volatile.Read(ref _quantizer) is not null)
                        {
                            foreach ((int oldId, int newId) in idMap)
                            {
                                Buffer.BlockCopy(
                                    _codes,
                                    oldId * _codeLength,
                                    newCodes,
                                    newId * _codeLength,
                                    _codeLength);
                            }
                        }

                        _codes = newCodes;
                    }
                }

                int maxLevel = -1;
                int entry = -1;
                for (int newId = 0; newId < live; newId++)
                {
                    HnswNode node = newNodes[newId]!;
                    int previousEntry = entry;
                    int previousMax = maxLevel;
                    if (maxLevel < node.Level)
                    {
                        maxLevel = node.Level;
                        entry = newId;
                    }

                    var partial = new HnswGraphView(newNodes, newId + 1, entry, maxLevel);
                    InsertNode(node, partial, previousEntry, previousMax);
                }

                Volatile.Write(ref _liveCount, live);
                _nodes = newNodes;
                _count = live;
                _entryPointId = entry;
                _maxLevel = maxLevel;
                return idMap;
            }
        }
        finally
        {
            _topologyLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Copies the stored form of the vector with the given id into <paramref name="destination"/>
    /// (normalized for cosine-with-normalization, sign-reconstructed ±1 values for Hamming).
    /// Deleted nodes still expose their vector until compaction.
    /// </summary>
    /// <param name="id">The internal node id.</param>
    /// <param name="destination">Destination span of <see cref="Dimensions"/> floats.</param>
    /// <returns><see langword="false"/> if the id is unknown.</returns>
    public bool TryGetVector(int id, Span<float> destination)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        if (destination.Length != _dimensions)
        {
            throw new ArgumentException($"destination must have {_dimensions} entries, got {destination.Length}.", nameof(destination));
        }

        HnswGraphView view = CaptureView();
        if (id >= view.Count)
        {
            return false;
        }

        HnswNode? node = view.Nodes[id];
        if (node is null)
        {
            return false;
        }

        if (_distance == Distance.Hamming)
        {
            BitVectors.UnpackSignBits(node.Bits!.Bits, _dimensions, destination);
        }
        else
        {
            node.Vector.Floats.CopyTo(destination);
        }

        return true;
    }

    // -------------------------------------------------------------------------------------
    // Construction
    // -------------------------------------------------------------------------------------

    private void InsertNode(HnswNode node, HnswGraphView view, int entryId, int maxLevelBefore)
    {
        if (entryId < 0 || entryId == node.Id)
        {
            return; // first node in the graph (or sole node at a new top layer)
        }

        ConnectNode(node, view, entryId, maxLevelBefore);
    }

    /// <summary>Searches from <paramref name="entryId"/> and links <paramref name="node"/> at every layer.</summary>
    private void ConnectNode(HnswNode node, HnswGraphView view, int entryId, int maxLevelBefore)
    {
        var scorer = new QueryScorer(this, node.Vector.Floats, (node.Bits is null ? default : node.Bits.Bits));
        int beam = Math.Min(view.Count, _efConstruction);
        int[] buffer = FaroPool<int>.Instance.Rent(beam);
        try
        {
            int entry = entryId;
            for (int layer = maxLevelBefore; layer > node.Level; layer--)
            {
                entry = SearchLayerGreedy(view, scorer, entry, layer);
            }

            int firstLayer = Math.Min(node.Level, maxLevelBefore);
            for (int layer = firstLayer; layer >= 0; layer--)
            {
                int found = SearchLayer(view, scorer, entry, beam, layer, buffer);
                int maxDegree = layer == 0 ? _m0 : _m;
                int[] selected = SelectNeighbors(
                    node, buffer.AsSpan(0, found), layer, maxDegree, scorer, view, extend: _extendCandidates);

                foreach (int neighborId in selected)
                {
                    HnswNode? neighbor = view.Nodes[neighborId];
                    if (neighbor is null || neighbor.Deleted)
                    {
                        continue;
                    }

                    Connect(node, neighbor, layer, maxDegree, view);
                }

                // The nearest selected neighbour becomes this node's spine edge on this layer.
                // It is reciprocal and immune to Algorithm 4 pruning, keeping the layer connected.
                if (selected.Length > 0)
                {
                    HnswNode? parent = view.Nodes[selected[0]];
                    if (parent is not null && !parent.Deleted)
                    {
                        AddBackboneEdge(node, parent, layer, view);
                    }
                }

                if (found > 0)
                {
                    entry = buffer[0];
                }
            }
        }
        finally
        {
            FaroPool<int>.Instance.Return(buffer);
        }
    }

    /// <summary>Links two nodes bidirectionally and prunes the neighbour when over its degree bound.</summary>
    private void Connect(HnswNode a, HnswNode b, int layer, int maxDegree, HnswGraphView view)
    {
        int lo = Math.Min(a.Id, b.Id);
        int hi = Math.Max(a.Id, b.Id);
        HnswNode? loNode = view.Nodes[lo];
        HnswNode? hiNode = view.Nodes[hi];
        if (loNode is null || hiNode is null)
        {
            return;
        }

        // Consistent lock order prevents deadlock between concurrent inserters.
        lock (loNode.Gate)
        {
            lock (hiNode.Gate)
            {
                a.AddLink(layer, b.Id);
                b.AddLink(layer, a.Id);
                NoteEdges(a, b, layer, view);

                int[] links = b.GetLinks(layer);
                if (links.Length > maxDegree)
                {
                    // Pruning an existing node only considers its own links: re-expanding every
                    // candidate's neighbourhood here would make each insert O(M * ef * degree).
                    int[] pruned = SelectNeighbors(
                        b, links, layer, maxDegree,
                        new QueryScorer(this, b.Vector.Floats, b.Bits is null ? default : b.Bits.Bits), view, extend: false, protectedId: a.Id);
                    b.SetLinks(layer, pruned);
                }
            }
        }
    }

    /// <summary>Returns the closest live candidates to a node, used by the cheap delete repair.</summary>
    private int[] SelectClosest(HnswNode query, IReadOnlyList<int> candidates, int layer, int limit, HnswGraphView view)
    {
        var scorer = new QueryScorer(this, query.Vector.Floats, query.Bits is null ? default : query.Bits.Bits);
        var scored = new List<(float Score, int Id)>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            int id = candidates[i];
            // A concurrent insert may have added a link to an id newer than this snapshot.
            if (id == query.Id || (uint)id >= (uint)view.Count
                || view.Nodes[id] is not { Deleted: false })
            {
                continue;
            }

            scored.Add((scorer.Score(view.Nodes[id]!), id));
        }

        scored.Sort((x, y) =>
        {
            int byScore = x.Item1.CompareTo(y.Item1);
            if (!_lowerIsCloser)
            {
                byScore = -byScore;
            }

            return byScore != 0 ? byScore : x.Item2.CompareTo(y.Item2);
        });

        int count = Math.Min(limit, scored.Count);
        var result = new int[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = scored[i].Item2;
        }

        return result;
    }

    /// <summary>Reciprocal repair link capped to the Algorithm 4 degree bound.</summary>
    private void LinkWithDegreeCap(HnswNode a, HnswNode b, int layer, int maxDegree, HnswGraphView view)
    {
        int lo = Math.Min(a.Id, b.Id);
        int hi = Math.Max(a.Id, b.Id);
        HnswNode? loNode = view.Nodes[lo];
        HnswNode? hiNode = view.Nodes[hi];
        if (loNode is null || hiNode is null)
        {
            return;
        }

        lock (loNode.Gate)
        {
            lock (hiNode.Gate)
            {
                a.AddLink(layer, b.Id);
                b.AddLink(layer, a.Id);
                NoteEdges(a, b, layer, view);
                TrimLinks(a, layer, maxDegree, view);
                TrimLinks(b, layer, maxDegree, view);
            }
        }
    }

    private void TrimLinks(HnswNode node, int layer, int maxDegree, HnswGraphView view)
    {
        int[] links = node.GetLinks(layer);
        if (links.Length <= maxDegree)
        {
            return;
        }

        node.SetLinks(layer, SelectClosest(node, links, layer, maxDegree, view));
    }

    /// <summary>Adds a reciprocal spine edge. Lock order by id keeps concurrent inserts deadlock-free.</summary>
    private void AddBackboneEdge(HnswNode a, HnswNode b, int layer, HnswGraphView view)
    {
        int lo = Math.Min(a.Id, b.Id);
        int hi = Math.Max(a.Id, b.Id);
        HnswNode? loNode = view.Nodes[lo];
        HnswNode? hiNode = view.Nodes[hi];
        if (loNode is null || hiNode is null)
        {
            return;
        }

        lock (loNode.Gate)
        {
            lock (hiNode.Gate)
            {
                a.AddBackbone(layer, b.Id);
                b.AddBackbone(layer, a.Id);
                NoteEdges(a, b, layer, view);
            }
        }
    }

    /// <summary>
    /// Records a new reciprocal edge in both nodes' reverse indexes (improvement item 6). Called
    /// after the adjacency arrays changed; pruning never needs a matching call because the
    /// reverse index is a superset that tolerates stale entries.
    /// </summary>
    private void NoteEdges(HnswNode a, HnswNode b, int layer, HnswGraphView view)
    {
        int floor = IncomingCompactFloor;
        b.AddIncoming(layer, a.Id, view.Nodes, view.Count, floor);
        a.AddIncoming(layer, b.Id, view.Nodes, view.Count, floor);
    }

    private int IncomingCompactFloor => 2 * _m0;

    /// <summary>
    /// Ids that may hold an edge to <paramref name="node"/> on <paramref name="layer"/>, ascending.
    /// Ascending order makes delete repair visit nodes in the same order as the full sweep it
    /// replaces, so the resulting graph is identical.
    /// </summary>
    private int[] IncomingSources(HnswNode node, int layer, HnswGraphView view)
    {
        int[] incoming = node.IncomingSnapshot(layer);
        int kept = 0;
        for (int i = 0; i < incoming.Length; i++)
        {
            int id = incoming[i];
            if (id != node.Id && (uint)id < (uint)view.Count)
            {
                incoming[kept++] = id;
            }
        }

        Array.Sort(incoming, 0, kept);
        Interlocked.Add(ref _incomingExamined, kept);
        return kept == incoming.Length ? incoming : incoming[..kept];
    }

    /// <summary>Rebuilds every reverse index from the adjacency lists (after a restore).</summary>
    private void RebuildIncoming(HnswNode?[] nodes, int count)
    {
        for (int id = 0; id < count; id++)
        {
            nodes[id]?.ClearIncoming();
        }

        int floor = IncomingCompactFloor;
        for (int id = 0; id < count; id++)
        {
            HnswNode? source = nodes[id];
            if (source is null)
            {
                continue;
            }

            int[][] links = source.Neighbors;
            int[][] backbone = source.Backbone;
            for (int layer = 0; layer <= source.Level; layer++)
            {
                foreach (int target in links[layer])
                {
                    if ((uint)target < (uint)count && nodes[target] is { } node)
                    {
                        node.AddIncoming(layer, id, nodes, count, floor);
                    }
                }

                foreach (int target in backbone[layer])
                {
                    if ((uint)target < (uint)count && nodes[target] is { } node)
                    {
                        node.AddIncoming(layer, id, nodes, count, floor);
                    }
                }
            }
        }
    }

    /// <summary>Test hook: the reverse-index entry list of a node on one layer.</summary>
    internal int[] IncomingOf(int id, int layer)
    {
        HnswGraphView view = CaptureView();
        return (uint)id < (uint)view.Count && view.Nodes[id] is { } node ? node.IncomingSnapshot(layer) : [];
    }

    /// <summary>Test hook: total candidate in-neighbours examined by delete and relink so far.</summary>
    internal long IncomingExamined => Interlocked.Read(ref _incomingExamined);

    /// <summary>
    /// Algorithm 4. Returns at most <paramref name="maxDegree"/> diverse neighbours of
    /// <paramref name="query"/> chosen from <paramref name="candidates"/>, with the optional
    /// candidate extension and pruned-connection fallback from the options.
    /// </summary>
    private int[] SelectNeighbors(
        HnswNode query,
        ReadOnlySpan<int> candidates,
        int layer,
        int maxDegree,
        QueryScorer scorer,
        HnswGraphView view,
        bool extend = true,
        int protectedId = -1)
    {
        var working = new List<int>(candidates.Length);
        var seen = new HashSet<int>();
        for (int i = 0; i < candidates.Length; i++)
        {
            AddCandidate(candidates[i], query.Id, view, seen, working);
        }

        if (extend)
        {
            int initial = working.Count;
            for (int i = 0; i < initial; i++)
            {
                HnswNode? node = view.Nodes[working[i]];
                if (node is null)
                {
                    continue;
                }

                int[] adjacent = node.GetLinks(layer);
                for (int j = 0; j < adjacent.Length; j++)
                {
                    AddCandidate(adjacent[j], query.Id, view, seen, working);
                }
            }
        }

        // Score and sort once (as in hnswlib), then walk the ranked list applying the diversity
        // test. Re-scanning the whole working set for each of M slots is quadratic and dominates
        // build time once extendCandidates has grown the candidate set.
        var ranked = new List<(float Score, int Id)>(working.Count);
        foreach (int id in working)
        {
            ranked.Add((ScoreId(id, scorer, view), id));
        }

        ranked.Sort(CompareByMetric);

        var selected = new List<int>(maxDegree);
        var pruned = new List<(float Score, int Id)>();
        for (int i = 0; i < ranked.Count; i++)
        {
            (float score, int id) = ranked[i];
            bool keep = true;
            if (selected.Count > 0)
            {
                HnswNode chosenNode = view.Nodes[id]!;
                for (int j = 0; j < selected.Count; j++)
                {
                    HnswNode? other = view.Nodes[selected[j]];
                    if (other is not null && !Diverse(score, ScoreNodeToNode(chosenNode, other)))
                    {
                        keep = false;
                        break;
                    }
                }
            }

            if (keep && selected.Count < maxDegree)
            {
                selected.Add(id);
            }
            else
            {
                pruned.Add((score, id));
            }
        }

        if (_keepPruned && selected.Count < maxDegree)
        {
            int slots = maxDegree - selected.Count;
            for (int i = 0; i < slots && i < pruned.Count; i++)
            {
                selected.Add(pruned[i].Id);
            }
        }

        // The just-linked node must stay reachable from the entry point. Without this guard,
        // pruning an older neighbour could drop the only reverse link to the new node and
        // strand it in the graph (its own outgoing links cannot be used to reach it).
        if (protectedId >= 0 && seen.Contains(protectedId) && !selected.Contains(protectedId))
        {
            if (selected.Count < maxDegree)
            {
                selected.Add(protectedId);
            }
            else
            {
                selected[selected.Count - 1] = protectedId;
            }
        }

        return selected.ToArray();
    }

    private static void AddCandidate(int id, int excluded, HnswGraphView view, HashSet<int> seen, List<int> result)
    {
        if (id == excluded || (uint)id >= (uint)view.Count
            || view.Nodes[id] is not { Deleted: false })
        {
            return;
        }

        if (seen.Add(id))
        {
            result.Add(id);
        }
    }

    // -------------------------------------------------------------------------------------
    // Search
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// Algorithm 5 upper-layer greedy descent (<c>ef = 1</c>). Requires no heaps or visited set
    /// because every step moves to a strictly better (score, id) pair under a total order.
    /// </summary>
    private int SearchLayerGreedy(
        HnswGraphView view,
        QueryScorer scorer,
        int entryId,
        int layer)
    {
        HnswNode?[] nodes = view.Nodes;
        int nodeCount = view.Count;
        int currentId = entryId;
        if ((uint)currentId >= (uint)nodeCount)
        {
            return currentId;
        }

        HnswNode? current = nodes[currentId];
        if (current is null)
        {
            return currentId;
        }

        float bestScore = scorer.Score(current);
        bool bestLive = !current.Deleted;

        while (true)
        {
            int nextId = currentId;
            float nextScore = bestScore;
            bool nextLive = bestLive;

            int[] links = current.GetLinks(layer);
            for (int i = 0; i < links.Length; i++)
            {
                int id = links[i];
                if ((uint)id >= (uint)nodeCount)
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (!nextLive || IsStrictlyBetter(score, id, nextScore, nextId))
                {
                    nextScore = score;
                    nextId = id;
                    nextLive = true;
                }
            }

            int[] backbone = current.GetBackbone(layer);
            for (int i = 0; i < backbone.Length; i++)
            {
                int id = backbone[i];
                if ((uint)id >= (uint)nodeCount)
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (!nextLive || IsStrictlyBetter(score, id, nextScore, nextId))
                {
                    nextScore = score;
                    nextId = id;
                    nextLive = true;
                }
            }

            if (nextId == currentId)
            {
                return currentId;
            }

            currentId = nextId;
            bestScore = nextScore;
            bestLive = nextLive;
            current = nodes[currentId];
            if (current is null)
            {
                return currentId;
            }
        }
    }

    /// <summary>Algorithm 5: best-first layer search. Fills <paramref name="destination"/> best-first.</summary>
    private int SearchLayer(
        HnswGraphView view,
        QueryScorer scorer,
        int entryId,
        int ef,
        int layer,
        Span<int> destination)
    {
        (HeapOrder bestFirst, HeapOrder worstKept) = Heaps;
        using var candidates = DistanceHeap.Rent(bestFirst, ef);
        using var top = DistanceHeap.Rent(worstKept, ef);
        using var visited = VisitedSet.Rent(Math.Max(view.Count, 1));

        HnswNode?[] nodes = view.Nodes;
        int nodeCount = view.Count;

        float entryScore = scorer.Score(nodes[entryId]!);
        candidates.Push(entryScore, entryId);
        top.PushBounded(ef, entryScore, entryId);
        visited.Add(entryId);
        float worstScore = entryScore;

        while (candidates.Count > 0)
        {
            candidates.TryPeekRoot(out float candidateScore, out _);
            if (top.Count == ef && !Closer(candidateScore, worstScore))
            {
                break;
            }

            candidates.TryPop(out candidateScore, out int currentId);
            HnswNode? current = nodes[currentId];
            if (current is null)
            {
                continue;
            }

            // Traverse both the pruned Algorithm 4 links and the unpruned connectivity spine.
            int[] links = current.GetLinks(layer);
            for (int i = 0; i < links.Length; i++)
            {
                int id = links[i];
                if ((uint)id >= (uint)nodeCount || !visited.Add(id))
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (top.Count < ef || Closer(score, worstScore))
                {
                    candidates.Push(score, id);
                    if (top.PushBounded(ef, score, id))
                    {
                        top.TryPeekRoot(out worstScore, out _);
                    }
                }
            }

            int[] backbone = current.GetBackbone(layer);
            for (int i = 0; i < backbone.Length; i++)
            {
                int id = backbone[i];
                if ((uint)id >= (uint)nodeCount || !visited.Add(id))
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (top.Count < ef || Closer(score, worstScore))
                {
                    candidates.Push(score, id);
                    if (top.PushBounded(ef, score, id))
                    {
                        top.TryPeekRoot(out worstScore, out _);
                    }
                }
            }
        }

        int count = top.Count;
        int index = count;
        while (top.TryPop(out _, out int id))
        {
            destination[--index] = id;
        }

        return count;
    }

    /// <summary>
    /// Layer-0 beam search for unquantized queries: writes the best <paramref name="limit"/>
    /// (id, score) pairs directly into <paramref name="results"/> without re-scoring survivors.
    /// </summary>
    private int SearchLayer0Direct(
        HnswGraphView view,
        QueryScorer scorer,
        int entryId,
        int ef,
        int limit,
        Span<SearchResult> results)
    {
        (HeapOrder bestFirst, HeapOrder worstKept) = Heaps;
        using var candidates = DistanceHeap.Rent(bestFirst, ef);
        using var top = DistanceHeap.Rent(worstKept, ef);
        using var visited = VisitedSet.Rent(Math.Max(view.Count, 1));

        HnswNode?[] nodes = view.Nodes;
        int nodeCount = view.Count;
        float worstScore = 0;
        bool hasWorst = false;

        if ((uint)entryId < (uint)nodeCount && nodes[entryId] is { } entryNode)
        {
            float entryScore = scorer.Score(entryNode);
            candidates.Push(entryScore, entryId);
            visited.Add(entryId);
            if (!entryNode.Deleted)
            {
                top.PushBounded(ef, entryScore, entryId);
                worstScore = entryScore;
                hasWorst = true;
            }
        }

        while (candidates.Count > 0)
        {
            candidates.TryPeekRoot(out float candidateScore, out _);
            if (hasWorst && top.Count == ef && !Closer(candidateScore, worstScore))
            {
                break;
            }

            candidates.TryPop(out candidateScore, out int currentId);
            HnswNode? current = nodes[currentId];
            if (current is null)
            {
                continue;
            }

            int[] links = current.GetLinks(0);
            for (int i = 0; i < links.Length; i++)
            {
                int id = links[i];
                if ((uint)id >= (uint)nodeCount || !visited.Add(id))
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (!hasWorst || top.Count < ef || Closer(score, worstScore))
                {
                    candidates.Push(score, id);
                    if (top.PushBounded(ef, score, id))
                    {
                        top.TryPeekRoot(out worstScore, out _);
                        hasWorst = true;
                    }
                }
            }

            int[] backbone = current.GetBackbone(0);
            for (int i = 0; i < backbone.Length; i++)
            {
                int id = backbone[i];
                if ((uint)id >= (uint)nodeCount || !visited.Add(id))
                {
                    continue;
                }

                HnswNode? neighbor = nodes[id];
                if (neighbor is null || neighbor.Deleted)
                {
                    continue;
                }

                float score = scorer.Score(neighbor);
                if (!hasWorst || top.Count < ef || Closer(score, worstScore))
                {
                    candidates.Push(score, id);
                    if (top.PushBounded(ef, score, id))
                    {
                        top.TryPeekRoot(out worstScore, out _);
                        hasWorst = true;
                    }
                }
            }
        }

        while (top.Count > limit)
        {
            top.TryPop(out _, out _);
        }

        int written = top.Count;
        int index = written;
        while (top.TryPop(out float score, out int id))
        {
            results[--index] = new SearchResult(id, score);
        }

        return written;
    }

    /// <summary>Trains the codec (when lazy) and encodes every node exactly once, on first search.</summary>
    private void EnsureQuantized()
    {
        QuantizationOptions options = _quantization!;
        if (Volatile.Read(ref _quantizer) is not null)
        {
            return;
        }

        lock (_quantLock)
        {
            if (Volatile.Read(ref _quantizer) is not null)
            {
                return;
            }

            Quantizer quantizer = QuantizationRuntime.Train(options, _trainingSample, _dimensions, _distance);
            HnswGraphView view = CaptureView();
            for (int id = 0; id < view.Count; id++)
            {
                HnswNode? node = view.Nodes[id];
                if (node is null)
                {
                    continue;
                }

                Span<byte> code = _codes!.AsSpan(id * _codeLength, _codeLength);
                if (_distance == Distance.Hamming)
                {
                    quantizer.EncodePacked(node.Bits!.Bits, code);
                }
                else
                {
                    quantizer.Encode(node.Vector.Floats, code);
                }
            }

            _trainingSample.Clear();
            Volatile.Write(ref _quantizer, quantizer);
        }
    }

    private int SearchCore(ReadOnlySpan<float> query, int k, Span<SearchResult> results, int efSearch)
    {
        ValidateQuery(query);
        ValidateK(k);

        HnswGraphView view = CaptureView();
        if (view.EntryPointId < 0 || view.Count == 0 || results.Length == 0)
        {
            return 0;
        }

        int limit = Math.Min(k, results.Length);
        int beam = Math.Min(view.Count, Math.Max(efSearch, limit));
        bool quantized = false;
        if (_quantization is not null)
        {
            EnsureQuantized();
            quantized = Volatile.Read(ref _quantizer) is not null;
            if (quantized)
            {
                // Oversampling: widen the beam so the rescoring pass sees k * factor candidates.
                beam = Math.Max(beam, (int)Math.Min(view.Count, (long)limit * _quantization.RescoreFactor));
            }
        }

        float[]? normalized = null;
        ReadOnlySpan<float> effective = query;
        ulong[]? packed = null;
        if (_normalize)
        {
            normalized = FaroPool<float>.Instance.Rent(_dimensions);
            Distances.CopyNormalized(query, normalized.AsSpan(0, _dimensions));
            effective = normalized.AsSpan(0, _dimensions);
        }

        if (_distance == Distance.Hamming)
        {
            packed = FaroPool<ulong>.Instance.Rent(_wordsPerVector);
            BitVectors.PackSignBits(query, packed.AsSpan(0, _wordsPerVector));
        }

        byte[]? queryCode = null;
        Quantizer? activeQuantizer = null;
        if (quantized)
        {
            activeQuantizer = Volatile.Read(ref _quantizer)!;
            queryCode = FaroPool<byte>.Instance.Rent(_codeLength);
            Span<byte> querySpan = queryCode.AsSpan(0, _codeLength);
            if (_distance == Distance.Hamming)
            {
                activeQuantizer.EncodePacked(packed!.AsSpan(0, _wordsPerVector), querySpan);
            }
            else
            {
                activeQuantizer.Encode(effective, querySpan);
            }
        }

        int[]? candidates = quantized ? FaroPool<int>.Instance.Rent(beam) : null;
        try
        {
            ReadOnlySpan<ulong> packedQuery = packed is null ? default : packed.AsSpan(0, _wordsPerVector);
            QueryScorer scorer = quantized
                ? new QueryScorer(this, activeQuantizer!, queryCode!.AsSpan(0, _codeLength), _codes!.AsSpan())
                : new QueryScorer(this, effective, packedQuery);

            // Algorithm 5: greedy descent (ef = 1) on upper layers, then full beam search on layer 0.
            int entry = view.EntryPointId;
            for (int layer = view.MaxLevel; layer > 0; layer--)
            {
                entry = SearchLayerGreedy(view, scorer, entry, layer);
            }

            if (!quantized)
            {
                return SearchLayer0Direct(view, scorer, entry, beam, limit, results);
            }

            int found = SearchLayer(view, scorer, entry, beam, 0, candidates!);

            using var resultHeap = DistanceHeap.Rent(Heaps.WorstKept, limit);
            for (int i = 0; i < found; i++)
            {
                int id = candidates![i];
                HnswNode? node = view.Nodes[id];
                if (node is null || node.Deleted)
                {
                    continue;
                }

                // Quantization only steers traversal; the returned score and ordering always
                // come from the stored full-precision vector.
                float score = ScoreQueryNode(effective, packedQuery, node);
                resultHeap.PushBounded(limit, score, id);
            }

            int written = resultHeap.Count;
            int index = written;
            while (resultHeap.TryPop(out float score, out int id))
            {
                results[--index] = new SearchResult(id, score);
            }

            return written;
        }
        finally
        {
            if (normalized is not null)
            {
                FaroPool<float>.Instance.Return(normalized);
            }

            if (packed is not null)
            {
                FaroPool<ulong>.Instance.Return(packed);
            }

            if (queryCode is not null)
            {
                FaroPool<byte>.Instance.Return(queryCode);
            }

            if (candidates is not null)
            {
                FaroPool<int>.Instance.Return(candidates);
            }
        }
    }

    // -------------------------------------------------------------------------------------
    // Filtered search
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// Searches the graph for the <paramref name="k"/> nearest vectors that satisfy
    /// <paramref name="isMatch"/>, using the configured beam width.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="isMatch">Predicate evaluated on internal ids during traversal.</param>
    /// <param name="efSearch">Beam width; at least <paramref name="k"/> is used.</param>
    /// <returns>Best-first hits in a freshly allocated array.</returns>
    public SearchResult[] SearchFiltered(
        ReadOnlySpan<float> query,
        int k,
        Func<int, bool> isMatch,
        int efSearch) =>
        SearchFiltered(query, k, isMatch, efSearch, null);

    /// <summary>
    /// Searches the graph for matching vectors, seeding the beam with ids from the payload index
    /// so sparse filters still reach their matching regions.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <param name="isMatch">Predicate evaluated on internal ids during traversal.</param>
    /// <param name="efSearch">Beam width; at least <paramref name="k"/> is used.</param>
    /// <param name="seedIds">
    /// Ids known to satisfy the filter from the payload indexes. They are inserted into the beam
    /// (at most <paramref name="efSearch"/> of them) to jump directly into matching regions.
    /// </param>
    /// <returns>Best-first hits in a freshly allocated array.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="isMatch"/> is <see langword="null"/>.</exception>
    public SearchResult[] SearchFiltered(
        ReadOnlySpan<float> query,
        int k,
        Func<int, bool> isMatch,
        int efSearch,
        IReadOnlyCollection<int>? seedIds)
    {
        using var mapping = new MappingReadScope(_persistenceGate);
        ArgumentNullException.ThrowIfNull(isMatch);
        ValidateEf(efSearch);
        int capacity = EstimateResultCapacity(k);
        if (capacity == 0)
        {
            ValidateQuery(query);
            return [];
        }

        var results = new SearchResult[capacity];
        int written = SearchFilteredCore(query, k, results, efSearch, isMatch, seedIds);
        return written == results.Length ? results : results.AsSpan(0, written).ToArray();
    }

    private int SearchFilteredCore(
        ReadOnlySpan<float> query,
        int k,
        Span<SearchResult> results,
        int efSearch,
        Func<int, bool> isMatch,
        IReadOnlyCollection<int>? seedIds)
    {
        ValidateQuery(query);
        ValidateK(k);

        HnswGraphView view = CaptureView();
        if (view.EntryPointId < 0 || view.Count == 0 || results.Length == 0)
        {
            return 0;
        }

        int limit = Math.Min(k, results.Length);
        int beam = Math.Min(view.Count, Math.Max(efSearch, limit));
        bool quantized = false;
        if (_quantization is not null)
        {
            EnsureQuantized();
            quantized = Volatile.Read(ref _quantizer) is not null;
            if (quantized)
            {
                beam = Math.Max(beam, (int)Math.Min(view.Count, (long)limit * _quantization.RescoreFactor));
            }
        }

        float[]? normalized = null;
        ReadOnlySpan<float> effective = query;
        ulong[]? packed = null;
        if (_normalize)
        {
            normalized = FaroPool<float>.Instance.Rent(_dimensions);
            Distances.CopyNormalized(query, normalized.AsSpan(0, _dimensions));
            effective = normalized.AsSpan(0, _dimensions);
        }

        if (_distance == Distance.Hamming)
        {
            packed = FaroPool<ulong>.Instance.Rent(_wordsPerVector);
            BitVectors.PackSignBits(query, packed.AsSpan(0, _wordsPerVector));
        }

        byte[]? queryCode = null;
        Quantizer? activeQuantizer = null;
        if (quantized)
        {
            activeQuantizer = Volatile.Read(ref _quantizer)!;
            queryCode = FaroPool<byte>.Instance.Rent(_codeLength);
            Span<byte> querySpan = queryCode.AsSpan(0, _codeLength);
            if (_distance == Distance.Hamming)
            {
                activeQuantizer.EncodePacked(packed!.AsSpan(0, _wordsPerVector), querySpan);
            }
            else
            {
                activeQuantizer.Encode(effective, querySpan);
            }
        }

        int[] candidates = FaroPool<int>.Instance.Rent(beam);
        try
        {
            ReadOnlySpan<ulong> packedQuery = packed is null ? default : packed.AsSpan(0, _wordsPerVector);
            QueryScorer scorer = quantized
                ? new QueryScorer(this, activeQuantizer!, queryCode!.AsSpan(0, _codeLength), _codes!.AsSpan())
                : new QueryScorer(this, effective, packedQuery);

            int entry = view.EntryPointId;

            // Upper layers are traversed greedily without the filter: they only choose a good entry
            // point for the layer-0 filtered beam, and filtering them could strand the search far
            // from any matching region.
            for (int layer = view.MaxLevel; layer > 0; layer--)
            {
                entry = SearchLayerGreedy(view, scorer, entry, layer);
            }

            int found = SearchLayerFiltered(view, scorer, entry, beam, candidates, isMatch, seedIds);

            using var resultHeap = DistanceHeap.Rent(Heaps.WorstKept, limit);
            for (int i = 0; i < found; i++)
            {
                int id = candidates[i];
                if (!isMatch(id))
                {
                    continue;
                }

                HnswNode? node = view.Nodes[id];
                if (node is null || node.Deleted)
                {
                    continue;
                }

                float score = quantized
                    ? ScoreQueryNode(effective, packedQuery, node)
                    : scorer.Score(node);
                resultHeap.PushBounded(limit, score, id);
            }

            int written = resultHeap.Count;
            int index = written;
            while (resultHeap.TryPop(out float score, out int id))
            {
                results[--index] = new SearchResult(id, score);
            }

            return written;
        }
        finally
        {
            if (normalized is not null)
            {
                FaroPool<float>.Instance.Return(normalized);
            }

            if (packed is not null)
            {
                FaroPool<ulong>.Instance.Return(packed);
            }

            if (queryCode is not null)
            {
                FaroPool<byte>.Instance.Return(queryCode);
            }

            FaroPool<int>.Instance.Return(candidates);
        }
    }

    /// <summary>
    /// Algorithm 5 restricted to layer 0 by a predicate. Non-matching nodes can still be visited
    /// (they are pushed to the exploration heap but never kept as results), which lets the beam
    /// walk through filtered-out regions to reach matching ones.
    /// </summary>
    private int SearchLayerFiltered(
        HnswGraphView view,
        QueryScorer scorer,
        int entryId,
        int ef,
        Span<int> destination,
        Func<int, bool> isMatch,
        IReadOnlyCollection<int>? seedIds)
    {
        (HeapOrder bestFirst, HeapOrder worstKept) = Heaps;
        using var candidates = DistanceHeap.Rent(bestFirst, ef);
        using var top = DistanceHeap.Rent(worstKept, ef);
        using var visited = VisitedSet.Rent(Math.Max(view.Count, 1));

        if (seedIds is not null)
        {
            int seeded = 0;
            foreach (int id in seedIds)
            {
                if (seeded >= ef)
                {
                    break;
                }

                if ((uint)id >= (uint)view.Count || !visited.Add(id))
                {
                    continue;
                }

                HnswNode? seed = view.Nodes[id];
                if (seed is null || seed.Deleted || !isMatch(id))
                {
                    continue;
                }

                float seedScore = scorer.Score(seed);
                candidates.Push(seedScore, id);
                top.PushBounded(ef, seedScore, id);
                seeded++;
            }
        }

        float worstScore = 0;
        bool hasWorst = top.TryPeekRoot(out worstScore, out _);
        if ((uint)entryId < (uint)view.Count && visited.Add(entryId))
        {
            HnswNode? entry = view.Nodes[entryId];
            if (entry is not null)
            {
                float entryScore = scorer.Score(entry);
                candidates.Push(entryScore, entryId);
                if (isMatch(entryId))
                {
                    top.PushBounded(ef, entryScore, entryId);
                    hasWorst = top.TryPeekRoot(out worstScore, out _);
                }
            }
        }

        while (candidates.Count > 0)
        {
            candidates.TryPeekRoot(out float candidateScore, out _);
            if (hasWorst && top.Count == ef && !Closer(candidateScore, worstScore))
            {
                break;
            }

            candidates.TryPop(out candidateScore, out int currentId);
            HnswNode? current = view.Nodes[currentId];
            if (current is null)
            {
                continue;
            }

            for (int source = 0; source < 2; source++)
            {
                int[] adjacent = source == 0 ? current.GetLinks(0) : current.GetBackbone(0);
                for (int i = 0; i < adjacent.Length; i++)
                {
                    int id = adjacent[i];
                    if ((uint)id >= (uint)view.Count || !visited.Add(id))
                    {
                        continue;
                    }

                    HnswNode? neighbor = view.Nodes[id];
                    if (neighbor is null || neighbor.Deleted)
                    {
                        continue;
                    }

                    float score = scorer.Score(neighbor);
                    if (isMatch(id))
                    {
                        if (!hasWorst || top.Count < ef || Closer(score, worstScore))
                        {
                            candidates.Push(score, id);
                            top.PushBounded(ef, score, id);
                            hasWorst = top.TryPeekRoot(out worstScore, out _);
                        }
                    }
                    else if (!hasWorst || Closer(score, worstScore))
                    {
                        // Filtered node: traverse it but never keep it as a hit.
                        candidates.Push(score, id);
                    }
                }
            }
        }

        int count = top.Count;
        int index = count;
        while (top.TryPop(out _, out int id))
        {
            destination[--index] = id;
        }

        return count;
    }

    private int EstimateResultCapacity(int k)
    {
        ValidateK(k);
        int live = LiveCount;
        return live == 0 ? 0 : Math.Min(k, live);
    }

    // -------------------------------------------------------------------------------------
    // Scoring / ordering helpers
    // -------------------------------------------------------------------------------------

    private (HeapOrder BestFirst, HeapOrder WorstKept) Heaps => _lowerIsCloser
        ? (HeapOrder.MinIdAscending, HeapOrder.MaxIdDescending)
        : (HeapOrder.MaxIdAscending, HeapOrder.MinIdDescending);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Closer(float candidate, float incumbent) =>
        _lowerIsCloser ? candidate < incumbent : candidate > incumbent;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsStrictlyBetter(float candidateScore, int candidateId, float incumbentScore, int incumbentId) =>
        _lowerIsCloser
            ? candidateScore < incumbentScore || (candidateScore == incumbentScore && candidateId < incumbentId)
            : candidateScore > incumbentScore || (candidateScore == incumbentScore && candidateId < incumbentId);

    private int CompareByMetric((float Score, int Id) x, (float Score, int Id) y)
    {
        int byScore = _lowerIsCloser
            ? x.Item1.CompareTo(y.Item1)
            : y.Item1.CompareTo(x.Item1);
        return byScore != 0 ? byScore : x.Item2.CompareTo(y.Item2);
    }

    private bool Diverse(float distanceToQuery, float distanceToNeighbor) =>
        _lowerIsCloser
            ? distanceToQuery < _mc * distanceToNeighbor
            : distanceToQuery > distanceToNeighbor / _mc;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ScoreId(int id, QueryScorer scorer, HnswGraphView view) =>
        scorer.Score(view.Nodes[id]!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ScoreQueryNode(ReadOnlySpan<float> query, ReadOnlySpan<ulong> packed, HnswNode node) => _distance switch
    {
        Distance.Cosine => _normalize
            ? 1f - VectorKernels.Dot(query, node.Vector.Floats)
            : VectorKernels.Cosine(query, node.Vector.Floats),
        Distance.DotProduct => VectorKernels.Dot(query, node.Vector.Floats),
        Distance.Euclidean => VectorKernels.EuclideanSquared(query, node.Vector.Floats),
        Distance.Hamming => BitKernels.Hamming(packed!, node.Bits!.Bits),
        _ => throw new InvalidOperationException($"Unknown distance metric '{_distance}'."),
    };

    private float ScoreNodeToNode(HnswNode a, HnswNode b) => _distance switch
    {
        Distance.Cosine => _normalize
            ? 1f - VectorKernels.Dot(a.Vector.Floats, b.Vector.Floats)
            : VectorKernels.Cosine(a.Vector.Floats, b.Vector.Floats),
        Distance.DotProduct => VectorKernels.Dot(a.Vector.Floats, b.Vector.Floats),
        Distance.Euclidean => VectorKernels.EuclideanSquared(a.Vector.Floats, b.Vector.Floats),
        Distance.Hamming => BitKernels.Hamming(a.Bits!.Bits, b.Bits!.Bits),
        _ => throw new InvalidOperationException($"Unknown distance metric '{_distance}'."),
    };

    private int AssignLevel(int id)
    {
        // 1 - U[0,1) maps to (0,1]; -ln(u) * 1/ln(M) is exponential with mean 1/(mL+1).
        double u = _seed.HasValue
            ? SeededUniform.Unit(_seed.Value, id)
            : 1.0 - Random.Shared.NextDouble();
        int level = (int)Math.Floor(-Math.Log(u) * _levelMultiplier);
        return Math.Clamp(level, 0, MaxSupportedLevel);
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _nodes.Length)
        {
            return;
        }

        int newCapacity = (int)Math.Min(Math.Max((long)required, (long)_nodes.Length * 2), Array.MaxLength);
        if (_codes is not null && (long)newCapacity * _codeLength > Array.MaxLength)
        {
            throw new OutOfMemoryException($"HnswIndex cannot grow beyond {newCapacity} nodes for {_codeLength}-byte codes.");
        }

        var grown = new HnswNode?[newCapacity];
        Array.Copy(_nodes, grown, _count);
        _nodes = grown;

        if (_codes is not null)
        {
            var grownCodes = new byte[newCapacity * _codeLength];
            Array.Copy(_codes, grownCodes, (long)_count * _codeLength);
            _codes = grownCodes;
        }
    }

    private HnswGraphView CaptureView()
    {
        lock (_stateLock)
        {
            return new HnswGraphView(_nodes, _count, _entryPointId, _maxLevel);
        }
    }

    // -------------------------------------------------------------------------------------
    // Persistence support
    // -------------------------------------------------------------------------------------

    /// <summary>Whether the given id refers to a live (non-tombstoned) node.</summary>
    internal bool IsAlive(int id)
    {
        HnswGraphView view = CaptureView();
        return (uint)id < (uint)view.Count && view.Nodes[id] is { Deleted: false };
    }

    /// <summary>Whether any stored vector currently comes from a memory-mapped checkpoint page.</summary>
    internal bool UsesMappedVectors
    {
        get
        {
            HnswGraphView view = CaptureView();
            for (int id = 0; id < view.Count; id++)
            {
                HnswNode? node = view.Nodes[id];
                if (node is null)
                {
                    continue;
                }

                if (node.Vector.IsMapped || (node.Bits is { IsMapped: true }))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Captures one node's stored vector and topology for a WAL record or checkpoint page.</summary>
    internal PersistedNode ExportNode(int id)
    {
        HnswGraphView view = CaptureView();
        if ((uint)id >= (uint)view.Count || view.Nodes[id] is not { } node)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "unknown vector id");
        }

        byte[] vector = _distance == Distance.Hamming
            ? MemoryMarshal.AsBytes(node.Bits!.Bits).ToArray()
            : MemoryMarshal.AsBytes(node.Vector.Floats).ToArray();
        return new PersistedNode(
            id, node.Level, node.Deleted, vector,
            CloneTopology(node.Neighbors, node.Level),
            CloneTopology(node.Backbone, node.Level));
    }

    /// <summary>
    /// Replaces the whole index with a checkpoint/WAL snapshot. Vectors whose ids appear in
    /// <paramref name="vectorOffsets"/> are read directly from <paramref name="region"/>; all other
    /// nodes keep their own arrays.
    /// </summary>
    internal void Restore(
        IReadOnlyList<PersistedNode> nodes,
        MappedVectorRegion? region,
        IReadOnlyDictionary<int, long>? vectorOffsets)
    {
        _topologyLock.EnterWriteLock();
        try
        {
            HnswNode?[] restored;
            int count;
            lock (_stateLock)
            {
                int maxId = -1;
                foreach (PersistedNode node in nodes)
                {
                    maxId = Math.Max(maxId, node.Id);
                }

                EnsureCapacity(maxId + 1);
                lock (_quantLock)
                {
                    _trainingSample.Clear();
                }

                restored = new HnswNode?[_nodes.Length];
                int live = 0;
                int maxLevel = -1;
                int entry = -1;
                count = maxId + 1;

                foreach (PersistedNode node in nodes)
                {
                    int level = Math.Clamp(node.Level, 0, MaxSupportedLevel);
                    VectorData vector;
                    VectorData? bits = null;
                    bool mapped = region is not null && vectorOffsets is not null &&
                                  vectorOffsets.TryGetValue(node.Id, out _);
                    long offset = mapped ? vectorOffsets![node.Id] : 0;

                    if (_distance == Distance.Hamming)
                    {
                        int words = _wordsPerVector;
                        if (node.VectorLength != words * sizeof(ulong))
                        {
                            throw new InvalidDataException($"node {node.Id} has an invalid Hamming vector length");
                        }

                        bits = mapped && region is not null
                            ? VectorData.MappedBits(region, offset, words)
                            : VectorData.FromBits(MemoryMarshal.Cast<byte, ulong>(node.VectorSpan).ToArray());
                        vector = VectorData.Empty;
                    }
                    else
                    {
                        if (node.VectorLength != _dimensions * sizeof(float))
                        {
                            throw new InvalidDataException($"node {node.Id} has an invalid vector length");
                        }

                        vector = mapped && region is not null
                            ? VectorData.MappedFloats(region, offset, _dimensions)
                            : VectorData.FromFloats(MemoryMarshal.Cast<byte, float>(node.VectorSpan).ToArray());
                    }

                    int[][] neighbors = NormalizeTopology(node.Neighbors, level, count);
                    int[][] backbone = NormalizeTopology(node.Backbone, level, count);
                    var restoredNode = new HnswNode(node.Id, level, vector, bits, level)
                    {
                        Deleted = node.Deleted,
                    };
                    restoredNode.SetTopology(neighbors, backbone);
                    restored[node.Id] = restoredNode;

                    if (!node.Deleted)
                    {
                        live++;

                        // Improvement item 1: a tombstone is never the entry point. Persisted
                        // nodes arrive in id order, so ">" keeps the lowest id on level ties.
                        if (level > maxLevel || (level == maxLevel && node.Id < entry))
                        {
                            maxLevel = level;
                            entry = node.Id;
                        }
                    }

                    if (_quantization is not null)
                    {
                        lock (_quantLock)
                        {
                            Quantizer? quantizer = Volatile.Read(ref _quantizer);
                            if (quantizer is null)
                            {
                                // A persisted tombstone holds zero bytes, not the deleted vector
                                // (docs/design/secure-delete.md); training on it would widen
                                // the int8 ranges toward zero.
                                if (!node.Deleted && _trainingSample.Count < QuantizationRuntime.TrainingSampleSize)
                                {
                                    _trainingSample.Add(TrainingVector(node));
                                }
                            }
                            else if (_distance == Distance.Hamming)
                            {
                                quantizer.EncodePacked(bits!.Bits, _codes!.AsSpan(node.Id * _codeLength, _codeLength));
                            }
                            else
                            {
                                quantizer.Encode(vector.Floats, _codes!.AsSpan(node.Id * _codeLength, _codeLength));
                            }
                        }
                    }
                }

                _nodes = restored;
                _count = count;
                _entryPointId = entry;
                _maxLevel = maxLevel;
                Volatile.Write(ref _liveCount, live);
            }

            // The checkpoint graph page stores every node's complete adjacency. A WAL upsert only
            // records the links chosen when that one node was inserted, so the reciprocal half of
            // those edges is missing on older nodes. Restore that half instead of rebuilding the
            // whole graph from vectors: O(edges) rather than O(n·log n), which used to take 82 s
            // to reopen 20k x 128 versus 0.14 s to write the checkpoint.
            RestoreReciprocalLinks(restored, count);
            RebuildIncoming(restored, count);
            RepairUnreachableNodes();
            RestoredFromStoredTopology = true;
        }
        finally
        {
            _topologyLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Re-links every live node that cannot be reached from the entry point on one of its layers.
    /// </summary>
    /// <remarks>
    /// Delete repairs (and the links other nodes gain when a neighbour is inserted later) live
    /// only in memory: the WAL and checkpoint store each node's insert-time adjacency. After a
    /// reopen, a node whose only path went through a since-deleted node can therefore be an
    /// island. This pass costs one breadth-first walk per layer (linear in the number of edges)
    /// plus one regular insert-style connection per stranded node, and it also heals files
    /// written by versions that left a tombstone as the entry point.
    /// </remarks>
    /// <returns>The number of nodes that had to be re-linked.</returns>
    internal int RepairUnreachableNodes()
    {
        HnswGraphView view = CaptureView();
        if (view.EntryPointId < 0)
        {
            return 0;
        }

        int maxLevel = view.MaxLevel;
        var reachable = new bool[maxLevel + 1][];
        for (int layer = 0; layer <= maxLevel; layer++)
        {
            reachable[layer] = new bool[view.Count];
            MarkReachable(view, layer, view.EntryPointId, reachable[layer]);
        }

        int repaired = 0;
        for (int id = 0; id < view.Count; id++)
        {
            if (view.Nodes[id] is not { Deleted: false } node || id == view.EntryPointId)
            {
                continue;
            }

            int top = Math.Min(node.Level, maxLevel);
            bool stranded = false;
            for (int layer = 0; layer <= top && !stranded; layer++)
            {
                stranded = !reachable[layer][id];
            }

            if (!stranded)
            {
                continue;
            }

            ConnectNode(node, view, view.EntryPointId, maxLevel);
            repaired++;
            for (int layer = 0; layer <= top; layer++)
            {
                MarkReachable(view, layer, id, reachable[layer]);
            }
        }

        return repaired;
    }

    /// <summary>Breadth-first walk over live nodes of one layer, marking everything reachable from <paramref name="start"/>.</summary>
    private static void MarkReachable(HnswGraphView view, int layer, int start, bool[] marked)
    {
        if (marked[start])
        {
            return;
        }

        var queue = new Queue<int>();
        marked[start] = true;
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            HnswNode current = view.Nodes[queue.Dequeue()]!;
            for (int source = 0; source < 2; source++)
            {
                int[] adjacent = source == 0 ? current.GetLinks(layer) : current.GetBackbone(layer);
                foreach (int next in adjacent)
                {
                    if ((uint)next < (uint)view.Count && !marked[next] &&
                        view.Nodes[next] is { Deleted: false } neighbor && neighbor.Level >= layer)
                    {
                        marked[next] = true;
                        queue.Enqueue(next);
                    }
                }
            }
        }
    }

    /// <summary>Completes asymmetric stored edges without discarding the persisted topology.</summary>
    private static void RestoreReciprocalLinks(HnswNode?[] nodes, int count)
    {
        for (int id = 0; id < count; id++)
        {
            HnswNode? node = nodes[id];
            if (node is null || node.Deleted)
            {
                continue;
            }

            int[][] links = node.Neighbors;
            for (int layer = 0; layer < links.Length; layer++)
            {
                foreach (int otherId in links[layer])
                {
                    AddReciprocal(nodes, count, otherId, layer, id, backbone: false);
                }
            }

            int[][] backbone = node.Backbone;
            for (int layer = 0; layer < backbone.Length; layer++)
            {
                foreach (int otherId in backbone[layer])
                {
                    AddReciprocal(nodes, count, otherId, layer, id, backbone: true);
                }
            }
        }
    }

    private static void AddReciprocal(
        HnswNode?[] nodes, int count, int otherId, int layer, int sourceId, bool backbone)
    {
        if ((uint)otherId >= (uint)count)
        {
            return;
        }

        HnswNode? other = nodes[otherId];
        if (other is null || other.Deleted || layer > other.Level)
        {
            return;
        }

        if (backbone)
        {
            other.AddBackbone(layer, sourceId);
        }
        else
        {
            other.AddLink(layer, sourceId);
        }
    }

    /// <summary>Updates a vector in place, preserving its id and graph topology.</summary>
    internal bool Replace(int id, ReadOnlySpan<float> vector)
    {
        ValidateVector(vector);
        _topologyLock.EnterWriteLock();
        try
        {
            return ReplaceCore(id, vector);
        }
        finally
        {
            _topologyLock.ExitWriteLock();
        }
    }

    private bool ReplaceCore(int id, ReadOnlySpan<float> vector)
    {
        HnswGraphView view = CaptureView();
        if ((uint)id >= (uint)view.Count || view.Nodes[id] is not { } node)
        {
            return false;
        }

        VectorData stored;
        VectorData? bits = null;
        if (_distance == Distance.Hamming)
        {
            var packed = new ulong[_wordsPerVector];
            BitVectors.PackSignBits(vector, packed);
            bits = VectorData.FromBits(packed);
            stored = VectorData.Empty;
        }
        else
        {
            var values = new float[_dimensions];
            if (_normalize)
            {
                Distances.CopyNormalized(vector, values);
            }
            else
            {
                vector.CopyTo(values);
            }

            stored = VectorData.FromFloats(values);
        }

        node.SetVector(stored, bits);
        // The graph was built for the old position. Detach and re-select this node's links for
        // the new vector, otherwise searches cannot reach it once it moves away from its old
        // neighbourhood (the persisted topology then quietly degrades recall).
        RelinkNode(node, view);
        if (_quantization is not null)
        {
            lock (_quantLock)
            {
                Quantizer? quantizer = Volatile.Read(ref _quantizer);
                if (quantizer is null)
                {
                    if (_trainingSample.Count < QuantizationRuntime.TrainingSampleSize)
                    {
                        _trainingSample.Add(_distance == Distance.Hamming ? vector.ToArray() : stored.Floats.ToArray());
                    }
                }
                else if (_distance == Distance.Hamming)
                {
                    quantizer.EncodePacked(bits!.Bits, _codes!.AsSpan(id * _codeLength, _codeLength));
                }
                else
                {
                    quantizer.Encode(stored.Floats, _codes!.AsSpan(id * _codeLength, _codeLength));
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Detaches a node whose vector changed from its old neighbourhood and reconnects it using
    /// the same layered search and Algorithm 4 selection as a fresh insert. Node id and level are
    /// preserved, and the old spine neighbours are re-linked in a star so the layer stays connected.
    /// </summary>
    private void RelinkNode(HnswNode node, HnswGraphView view)
    {
        var detachedSpine = new List<int>[Math.Min(node.Level, view.MaxLevel) + 1];
        for (int i = 0; i < detachedSpine.Length; i++)
        {
            detachedSpine[i] = [];
        }

        for (int layer = 0; layer <= node.Level; layer++)
        {
            if (layer < detachedSpine.Length)
            {
                foreach (int spineId in node.GetBackbone(layer))
                {
                    if ((uint)spineId < (uint)view.Count && view.Nodes[spineId] is { Deleted: false })
                    {
                        detachedSpine[layer].Add(spineId);
                    }
                }
            }

            foreach (int otherId in IncomingSources(node, layer, view))
            {
                HnswNode? other = view.Nodes[otherId];
                if (other is null || layer > other.Level)
                {
                    continue;
                }

                other.RemoveLinks(layer, node.Id);
                other.RemoveBackbone(layer, node.Id);
            }

            node.SetLinks(layer, []);
            node.SetBackbone(layer, []);
        }

        // No edge points at the node any more; ConnectNode below records the new ones.
        node.ClearIncoming();

        int entryId = view.EntryPointId;
        if (entryId < 0 || entryId == node.Id)
        {
            // The entry point itself moved: pick the highest live node instead. The descent in
            // ConnectNode must start at a layer the entry actually has, otherwise GetLinks(layer)
            // would index past its per-layer adjacency arrays.
            entryId = -1;
            int entryLevel = -1;
            for (int id = 0; id < view.Count; id++)
            {
                if (id != node.Id && view.Nodes[id] is { Deleted: false } candidate &&
                    candidate.Level > entryLevel)
                {
                    entryId = id;
                    entryLevel = candidate.Level;
                }
            }
        }

        if (entryId < 0 || view.MaxLevel < 0)
        {
            return; // the node was the only one in the graph
        }

        int startLayer = Math.Min(view.MaxLevel, view.Nodes[entryId]!.Level);
        ConnectNode(node, view, entryId, startLayer);

        for (int layer = 0; layer < detachedSpine.Length; layer++)
        {
            List<int> spine = detachedSpine[layer];
            if (spine.Count < 2)
            {
                continue;
            }

            HnswNode? hub = view.Nodes[spine[0]];
            if (hub is null || hub.Deleted)
            {
                continue;
            }

            for (int i = 1; i < spine.Count; i++)
            {
                HnswNode? leaf = view.Nodes[spine[i]];
                if (leaf is not null && !leaf.Deleted)
                {
                    AddBackboneEdge(hub, leaf, layer, view);
                }
            }
        }
    }

    /// <summary>
    /// Copies every memory-mapped vector into an owned array, before a mapping is released without
    /// a successor (a database that becomes encrypted is never mapped again).
    /// </summary>
    internal void DetachMappedVectors()
    {
        HnswGraphView view = CaptureView();
        for (int id = 0; id < view.Count; id++)
        {
            view.Nodes[id]?.Detach();
        }
    }

    /// <summary>Rebinds all mapped vector slices after a checkpoint replaces the backing file.</summary>
    internal void RebindMappedVectors(MappedVectorRegion region, IReadOnlyDictionary<int, long> offsets)
    {
        HnswGraphView view = CaptureView();
        for (int id = 0; id < view.Count; id++)
        {
            if (offsets.TryGetValue(id, out long offset))
            {
                view.Nodes[id]?.Rebind(region, offset);
            }
        }
    }

    private float[] TrainingVector(PersistedNode node)
    {
        if (_distance != Distance.Hamming)
        {
            return MemoryMarshal.Cast<byte, float>(node.VectorSpan).ToArray();
        }

        var values = new float[_dimensions];
        BitVectors.UnpackSignBits(MemoryMarshal.Cast<byte, ulong>(node.VectorSpan), _dimensions, values);
        return values;
    }

    private int[][] CloneTopology(int[][] source, int level)
    {
        var copy = new int[level + 1][];
        for (int i = 0; i <= level; i++)
        {
            copy[i] = i < source.Length ? (int[])source[i].Clone() : [];
        }

        return copy;
    }

    private static int[][] NormalizeTopology(int[][] source, int level, int count)
    {
        var result = new int[level + 1][];
        for (int i = 0; i <= level; i++)
        {
            int[] links = i < source.Length ? source[i] : [];
            var valid = new List<int>(links.Length);
            foreach (int id in links)
            {
                if ((uint)id < (uint)count && !valid.Contains(id))
                {
                    valid.Add(id);
                }
            }

            result[i] = valid.ToArray();
        }

        return result;
    }

    // -------------------------------------------------------------------------------------
    // Validation
    // -------------------------------------------------------------------------------------

    private static void ValidateK(int k)
    {
        if (k <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");
        }
    }

    private static void ValidateEf(int ef)
    {
        if (ef <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ef), ef, "efSearch must be positive.");
        }
    }

    internal void ValidateQuery(ReadOnlySpan<float> query)
    {
        if (query.Length != _dimensions)
        {
            throw new ArgumentException($"query must have {_dimensions} dimensions, got {query.Length}.", nameof(query));
        }

        for (int i = 0; i < query.Length; i++)
        {
            if (!float.IsFinite(query[i]))
            {
                throw new ArgumentException($"query contains a non-finite value at index {i}.", nameof(query));
            }
        }
    }

    private void ValidateVector(ReadOnlySpan<float> vector)
    {
        if (vector.Length != _dimensions)
        {
            throw new ArgumentException($"vector must have {_dimensions} dimensions, got {vector.Length}.", nameof(vector));
        }

        for (int i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
            {
                throw new ArgumentException($"vector contains a non-finite value at index {i}.", nameof(vector));
            }
        }
    }

    private readonly struct MappingReadScope : IDisposable
    {
        private readonly ReaderWriterLockSlim? _gate;

        internal MappingReadScope(ReaderWriterLockSlim? gate)
        {
            _gate = gate;
            gate?.EnterReadLock();
        }

        public void Dispose() => _gate?.ExitReadLock();
    }

    /// <summary>
    /// Small stack-only wrapper that scores graph nodes against one query, either with full
    /// precision (construction and unquantized search) or via compact codes (quantized routing).
    /// </summary>
    private ref struct QueryScorer
    {
        private readonly HnswIndex _index;
        private readonly Quantizer? _quantizer;
        private readonly ReadOnlySpan<float> _query;
        private readonly ReadOnlySpan<ulong> _packed;
        private readonly ReadOnlySpan<byte> _code;
        private readonly ReadOnlySpan<byte> _codes;

        internal QueryScorer(HnswIndex index, ReadOnlySpan<float> query, ReadOnlySpan<ulong> packed)
        {
            _index = index;
            _quantizer = null;
            _query = query;
            _packed = packed;
            _code = default;
            _codes = default;
        }

        internal QueryScorer(HnswIndex index, Quantizer quantizer, ReadOnlySpan<byte> code, ReadOnlySpan<byte> codes)
        {
            _index = index;
            _quantizer = quantizer;
            _query = default;
            _packed = default;
            _code = code;
            _codes = codes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float Score(HnswNode node) => _quantizer is not null
            ? _quantizer.Distance(_code, _codes.Slice(node.Id * _index._codeLength, _index._codeLength))
            : _index.ScoreQueryNode(_query, _packed, node);
    }
}
