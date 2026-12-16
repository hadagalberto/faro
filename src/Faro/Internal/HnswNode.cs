using Faro.Persistence;

namespace Faro.Internal;

/// <summary>
/// A single node in the HNSW graph. Each node owns its stored vector, its assigned layer, an
/// immutable-snapshot per-layer adjacency list and a fine-grained gate used to serialise
/// structural updates to that node only.
/// </summary>
/// <remarks>
/// <para>
/// Both adjacency arrays are copy-on-write: they are only ever replaced with a new array under
/// <see cref="Gate"/>, never mutated in place. A reader that grabs a snapshot once therefore
/// observes a fully consistent view of every layer without taking a lock, which is what lets
/// searches run concurrently with inserts and deletes.
/// </para>
/// <para>
/// <see cref="Neighbors"/> holds the Algorithm 4 links (bounded by M / M0). <see cref="Backbone"/>
/// is a separate connectivity spine: the nearest neighbour chosen when a node joins a layer is
/// linked bidirectionally, and those edges are exempt from heuristic pruning. This guarantees
/// the live graph stays reachable from the entry point even where the diversity heuristic would
/// otherwise strip a node's last reverse link.
/// </para>
/// <para>
/// <see cref="IncomingSnapshot"/> is a reverse index used by delete (improvement item 6): for each
/// layer, a superset of the nodes that hold a link or backbone edge to this node. It may contain
/// stale ids (a neighbour that later pruned the link), never misses a live edge, and is compacted
/// when it grows past twice its last compacted size. It is rebuilt from the adjacency lists after a
/// restore and is not persisted.
/// </para>
/// <para>
/// <see cref="Deleted"/> is a tombstone flag: a deleted node keeps its own adjacency lists so it
/// can still act as a traversal entry point, but searches never return it and never expand
/// through a deleted neighbour. Links <em>to</em> deleted nodes are removed by neighbour repair
/// and vanish entirely after <c>Compact()</c>.
/// </para>
/// </remarks>
internal sealed class HnswNode
{
    internal readonly int Id;
    internal readonly int Level;
    internal readonly object Gate = new();

    private VectorData _vector;
    private VectorData? _bits;
    private int[][] _neighbors;
    private int[][] _backbone;
    private int _deleted;

    // Reverse index (see remarks). Guarded by _incomingGate, a leaf lock: no other lock is ever
    // taken while it is held, so it can be acquired under any combination of node gates.
    private readonly object _incomingGate = new();
    private List<int>?[]? _incoming;
    private int[]? _incomingCompactAt;

    internal HnswNode(int id, int level, VectorData vector, VectorData? bits, int layers)
    {
        Id = id;
        Level = level;
        _vector = vector;
        _bits = bits;
        _neighbors = CreateEmpty(layers);
        _backbone = CreateEmpty(layers);
    }

    private static int[][] CreateEmpty(int layers)
    {
        var store = new int[layers + 1][];
        for (int i = 0; i <= layers; i++)
        {
            store[i] = [];
        }

        return store;
    }

    internal bool Deleted
    {
        get => Volatile.Read(ref _deleted) != 0;
        set => Volatile.Write(ref _deleted, value ? 1 : 0);
    }

    /// <summary>Returns the immutable vector descriptor, possibly backed by a memory-mapped page.</summary>
    internal VectorData Vector => Volatile.Read(ref _vector);

    /// <summary>Returns the packed sign bits for Hamming collections, or <see langword="null"/>.</summary>
    internal VectorData? Bits => Volatile.Read(ref _bits);

    internal void SetVector(VectorData vector, VectorData? bits)
    {
        lock (Gate)
        {
            Volatile.Write(ref _vector, vector);
            Volatile.Write(ref _bits, bits);
        }
    }

    /// <summary>Replaces the entire topology with a checkpoint snapshot.</summary>
    internal void SetTopology(int[][] neighbors, int[][] backbone)
    {
        lock (Gate)
        {
            Volatile.Write(ref _neighbors, neighbors);
            Volatile.Write(ref _backbone, backbone);
        }
    }

    /// <summary>Points mapped vector slices at the newest checkpoint mapping.</summary>
    internal void Rebind(MappedVectorRegion region, long offset)
    {
        VectorData vector = Vector;
        VectorData? bits = Bits;
        if (vector.IsMapped)
        {
            Volatile.Write(ref _vector, vector.Remap(region, offset));
        }

        if (bits is { IsMapped: true })
        {
            Volatile.Write(ref _bits, bits.Remap(region, offset));
        }
    }

    /// <summary>Replaces mapped vector slices with owned copies, so the mapping can be released.</summary>
    internal void Detach()
    {
        VectorData vector = Vector;
        VectorData? bits = Bits;
        if (vector.IsMapped)
        {
            Volatile.Write(ref _vector, VectorData.FromFloats(vector.Floats.ToArray()));
        }

        if (bits is { IsMapped: true })
        {
            Volatile.Write(ref _bits, VectorData.FromBits(bits.Bits.ToArray()));
        }
    }

    /// <summary>Returns a consistent snapshot of all per-layer Algorithm 4 adjacency arrays.</summary>
    internal int[][] Neighbors => Volatile.Read(ref _neighbors);

    /// <summary>Returns a consistent snapshot of all per-layer backbone adjacency arrays.</summary>
    internal int[][] Backbone => Volatile.Read(ref _backbone);

    /// <summary>Returns the main adjacency snapshot for one layer (never mutated in place).</summary>
    internal int[] GetLinks(int layer) => Neighbors[layer];

    /// <summary>Returns the backbone adjacency snapshot for one layer (never mutated in place).</summary>
    internal int[] GetBackbone(int layer) => Backbone[layer];

    internal void SetLinks(int layer, int[] ids)
    {
        lock (Gate)
        {
            Replace(ref _neighbors, layer, ids);
        }
    }

    internal void SetBackbone(int layer, int[] ids)
    {
        lock (Gate)
        {
            Replace(ref _backbone, layer, ids);
        }
    }

    internal void AddLink(int layer, int id)
    {
        lock (Gate)
        {
            if (Array.IndexOf(_neighbors[layer], id) < 0)
            {
                Replace(ref _neighbors, layer, Append(_neighbors[layer], id));
            }
        }
    }

    internal void RemoveLinks(int layer, int id) => Remove(ref _neighbors, layer, id);

    internal void AddBackbone(int layer, int id)
    {
        lock (Gate)
        {
            if (Array.IndexOf(_backbone[layer], id) < 0)
            {
                Replace(ref _backbone, layer, Append(_backbone[layer], id));
            }
        }
    }

    internal void RemoveBackbone(int layer, int id) => Remove(ref _backbone, layer, id);

    private void Remove(ref int[][] store, int layer, int id)
    {
        lock (Gate)
        {
            int[] current = store[layer];
            int found = 0;
            for (int i = 0; i < current.Length; i++)
            {
                if (current[i] == id)
                {
                    found++;
                }
            }

            if (found == 0)
            {
                return;
            }

            var updated = new int[current.Length - found];
            int next = 0;
            for (int i = 0; i < current.Length; i++)
            {
                if (current[i] != id)
                {
                    updated[next++] = current[i];
                }
            }

            Replace(ref store, layer, updated);
        }
    }

    /// <summary>
    /// Records that <paramref name="sourceId"/> now has an edge (link or backbone) to this node on
    /// <paramref name="layer"/>. Call it after the source's adjacency array has been updated.
    /// </summary>
    /// <param name="layer">Layer of the edge.</param>
    /// <param name="sourceId">Id of the node that links here.</param>
    /// <param name="nodes">Node table used to drop stale entries when the list is compacted.</param>
    /// <param name="count">Number of valid entries in <paramref name="nodes"/>.</param>
    /// <param name="compactFloor">Smallest list length that triggers a compaction.</param>
    internal void AddIncoming(int layer, int sourceId, HnswNode?[] nodes, int count, int compactFloor)
    {
        if (layer > Level)
        {
            return;
        }

        lock (_incomingGate)
        {
            _incoming ??= new List<int>?[Level + 1];
            _incomingCompactAt ??= new int[Level + 1];
            List<int> list = _incoming[layer] ??= new List<int>(4);
            if (list.Contains(sourceId))
            {
                return;
            }

            list.Add(sourceId);
            int threshold = Math.Max(_incomingCompactAt[layer], compactFloor);
            if (list.Count > threshold)
            {
                // Drop sources that no longer hold an edge here. Adjacency arrays are
                // copy-on-write snapshots, so reading them needs no lock. A source that adds an
                // edge after this read calls AddIncoming afterwards and re-inserts itself, so the
                // superset property holds. Ids outside the table are kept (they are newer than it).
                list.RemoveAll(id =>
                    (uint)id < (uint)count && nodes[id] is { } source &&
                    (layer > source.Level ||
                     (Array.IndexOf(source.GetLinks(layer), Id) < 0 &&
                      Array.IndexOf(source.GetBackbone(layer), Id) < 0)));
                _incomingCompactAt[layer] = 2 * list.Count;
            }
        }
    }

    /// <summary>Returns a copy of the reverse index for one layer (a superset of the true in-edges).</summary>
    internal int[] IncomingSnapshot(int layer)
    {
        lock (_incomingGate)
        {
            return _incoming is not null && layer < _incoming.Length && _incoming[layer] is { } list
                ? list.ToArray()
                : [];
        }
    }

    /// <summary>Forgets the reverse index (before a rebuild, or once the node is a tombstone).</summary>
    internal void ClearIncoming()
    {
        lock (_incomingGate)
        {
            _incoming = null;
            _incomingCompactAt = null;
        }
    }

    // Called with Gate held. ref to the field keeps both stores on one implementation.
    private static void Replace(ref int[][] store, int layer, int[] links)
    {
        var snapshot = (int[][])store.Clone();
        snapshot[layer] = links;
        Volatile.Write(ref store, snapshot);
    }

    private static int[] Append(int[] current, int id)
    {
        var updated = new int[current.Length + 1];
        Array.Copy(current, updated, current.Length);
        updated[current.Length] = id;
        return updated;
    }
}

/// <summary>
/// An immutable snapshot of the graph topology captured at the start of an operation. Holding
/// the array reference and the entry-point metadata together keeps searches consistent with
/// inserts that grow the backing array.
/// </summary>
internal readonly struct HnswGraphView
{
    internal readonly HnswNode?[] Nodes;
    internal readonly int Count;
    internal readonly int EntryPointId;
    internal readonly int MaxLevel;

    internal HnswGraphView(HnswNode?[] nodes, int count, int entryPointId, int maxLevel)
    {
        Nodes = nodes;
        Count = count;
        EntryPointId = entryPointId;
        MaxLevel = maxLevel;
    }
}
