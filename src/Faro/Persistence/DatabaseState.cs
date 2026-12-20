namespace Faro.Persistence;

/// <summary>
/// Payload-agnostic in-memory mirror of everything that has been committed. The WAL appends
/// changes to this state; checkpoints serialize it to the main file.
/// </summary>
internal sealed class CollectionState
{
    private readonly object _gate = new();
    private readonly Dictionary<int, PersistedNode> _nodes = [];
    private readonly Dictionary<int, PersistedRecord> _records = [];
    private readonly Dictionary<string, int> _keyToId = new(StringComparer.Ordinal);

    internal CollectionState(CollectionDefinition definition)
    {
        Definition = definition;
    }

    internal CollectionDefinition Definition { get; }

    internal int NextId { get; private set; }

    internal (int LiveCount, int TotalSlots, int TombstoneCount) GetCounts()
    {
        lock (_gate)
        {
            int live = _records.Count;
            int totalSlots = NextId;
            int tombstones = 0;
            foreach (PersistedNode node in _nodes.Values)
            {
                if (node.Deleted)
                {
                    tombstones++;
                }
            }

            // Include hole slots (ids below totalSlots not present in _nodes) in tombstone count.
            tombstones += Math.Max(0, totalSlots - _nodes.Count);
            return (live, totalSlots, tombstones);
        }
    }

    internal PersistedNode[] SnapshotNodes()
    {
        lock (_gate)
        {
            var result = new PersistedNode[_nodes.Count];
            int i = 0;
            foreach (PersistedNode node in _nodes.Values)
            {
                result[i++] = node;
            }

            Array.Sort(result, static (a, b) => a.Id.CompareTo(b.Id));
            return result;
        }
    }

    internal PersistedRecord[] SnapshotRecords()
    {
        lock (_gate)
        {
            var result = new PersistedRecord[_records.Count];
            int i = 0;
            foreach (PersistedRecord record in _records.Values)
            {
                result[i++] = record;
            }

            Array.Sort(result, static (a, b) => a.InternalId.CompareTo(b.InternalId));
            return result;
        }
    }

    internal void ApplyUpsert(PersistedNode node, PersistedRecord record, bool validateIdentity = false)
    {
        lock (_gate)
        {
            string key = record.KeyToken;
            if (validateIdentity &&
                ((_records.TryGetValue(record.InternalId, out PersistedRecord? prior) && !prior.Key.AsSpan().SequenceEqual(record.Key)) ||
                 (_keyToId.TryGetValue(key, out int owner) && owner != record.InternalId)))
            {
                throw new InvalidDataException("upsert conflicts with the existing key-to-node mapping");
            }

            _nodes[node.Id] = node;
            _records[record.InternalId] = record;
            _keyToId[key] = record.InternalId;
            NextId = Math.Max(NextId, node.Id + 1);
        }
    }

    internal void ApplyDelete(int id)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(id, out PersistedNode? node))
            {
                _nodes[id] = node.ToTombstone();
            }

            if (_records.Remove(id, out PersistedRecord? record))
            {
                _keyToId.Remove(record.KeyToken);
            }
        }
    }

    internal int? FindId(string keyToken)
    {
        lock (_gate)
        {
            return _keyToId.TryGetValue(keyToken, out int id) ? id : null;
        }
    }

    internal void ReplaceAll(PersistedNode[] nodes, PersistedRecord[] records)
    {
        lock (_gate)
        {
            _nodes.Clear();
            _records.Clear();
            _keyToId.Clear();
            NextId = 0;
            foreach (PersistedNode node in nodes)
            {
                _nodes[node.Id] = node;
                NextId = Math.Max(NextId, node.Id + 1);
            }

            foreach (PersistedRecord record in records)
            {
                _records[record.InternalId] = record;
                _keyToId[record.KeyToken] = record.InternalId;
            }
        }
    }

    /// <summary>
    /// Drops duplicate heap vector copies for nodes present in the memory-mapped checkpoint.
    /// </summary>
    internal void BindMappedVectors(MappedVectorRegion region, IReadOnlyDictionary<int, long> offsets)
    {
        lock (_gate)
        {
            foreach ((int id, long offset) in offsets)
            {
                if (_nodes.TryGetValue(id, out PersistedNode? node))
                {
                    _nodes[id] = node.BindToMapping(region, offset);
                }
            }
        }
    }

    /// <summary>
    /// Materializes every mapped vector back into a heap array before the memory map is released
    /// (for example when switching to encryption via <see cref="FaroDb.Rekey"/>).
    /// </summary>
    internal void DetachMappedVectors()
    {
        lock (_gate)
        {
            foreach (int id in _nodes.Keys.ToArray())
            {
                PersistedNode node = _nodes[id];
                if (node.IsMappedVector)
                {
                    _nodes[id] = node.DetachFromMapping();
                }
            }
        }
    }

    /// <summary>
    /// Compacts an unopened collection in place by renumbering live records densely from 0 and
    /// remapping surviving graph links. Tombstones are dropped and vector bytes are detached so a
    /// subsequent checkpoint write can shrink the file safely.
    /// </summary>
    internal void VacuumUnopened()
    {
        lock (_gate)
        {
            PersistedRecord[] liveRecords = new PersistedRecord[_records.Count];
            int idx = 0;
            foreach (PersistedRecord record in _records.Values)
            {
                liveRecords[idx++] = record;
            }

            Array.Sort(liveRecords, static (a, b) => a.InternalId.CompareTo(b.InternalId));

            var idMap = new Dictionary<int, int>(liveRecords.Length);
            for (int newId = 0; newId < liveRecords.Length; newId++)
            {
                idMap[liveRecords[newId].InternalId] = newId;
            }

            var denseNodes = new PersistedNode[liveRecords.Length];
            var denseRecords = new PersistedRecord[liveRecords.Length];
            for (int newId = 0; newId < liveRecords.Length; newId++)
            {
                PersistedRecord oldRecord = liveRecords[newId];
                PersistedNode oldNode = _nodes[oldRecord.InternalId];
                denseNodes[newId] = new PersistedNode(
                    newId,
                    oldNode.Level,
                    deleted: false,
                    oldNode.VectorSpan.ToArray(),
                    RemapLayers(oldNode.Neighbors, idMap),
                    RemapLayers(oldNode.Backbone, idMap));
                denseRecords[newId] = new PersistedRecord(newId, oldRecord.Key, oldRecord.Payload);
            }

            _nodes.Clear();
            _records.Clear();
            _keyToId.Clear();
            NextId = denseNodes.Length;
            foreach (PersistedNode node in denseNodes)
            {
                _nodes[node.Id] = node;
            }

            foreach (PersistedRecord record in denseRecords)
            {
                _records[record.InternalId] = record;
                _keyToId[record.KeyToken] = record.InternalId;
            }
        }
    }

    private static int[][] RemapLayers(int[][] layers, Dictionary<int, int> idMap)
    {
        var remapped = new int[layers.Length][];
        for (int i = 0; i < layers.Length; i++)
        {
            int[] source = layers[i];
            var kept = new List<int>(source.Length);
            for (int j = 0; j < source.Length; j++)
            {
                if (idMap.TryGetValue(source[j], out int target))
                {
                    kept.Add(target);
                }
            }

            remapped[i] = kept.ToArray();
        }

        return remapped;
    }
}

/// <summary>Thread-safe set of collections in one database.</summary>
internal sealed class DatabaseState
{
    private readonly object _gate = new();
    private readonly Dictionary<int, CollectionState> _byId = [];
    private readonly Dictionary<string, CollectionState> _byName = new(StringComparer.Ordinal);
    private int _nextCollectionId;

    internal int NextCollectionId
    {
        get { lock (_gate) { return _nextCollectionId; } }
    }

    internal CollectionState[] Snapshot()
    {
        lock (_gate)
        {
            var result = new CollectionState[_byId.Count];
            int i = 0;
            foreach (CollectionState collection in _byId.Values)
            {
                result[i++] = collection;
            }

            Array.Sort(result, static (a, b) => a.Definition.Id.CompareTo(b.Definition.Id));
            return result;
        }
    }

    internal CollectionState Add(CollectionDefinition definition)
    {
        var state = new CollectionState(definition);
        Add(state);
        return state;
    }

    internal void Add(CollectionState state)
    {
        CollectionDefinition definition = state.Definition;
        lock (_gate)
        {
            if (_byName.ContainsKey(definition.Name))
            {
                throw new InvalidOperationException($"collection '{definition.Name}' already exists");
            }

            _byId.Add(definition.Id, state);
            _byName.Add(definition.Name, state);
            _nextCollectionId = Math.Max(_nextCollectionId, definition.Id + 1);
        }
    }

    /// <summary>Names of every collection in the database (checkpoint, WAL and this session), sorted by ordinal.</summary>
    internal string[] Names()
    {
        lock (_gate)
        {
            string[] names = [.. _byName.Keys];
            Array.Sort(names, StringComparer.Ordinal);
            return names;
        }
    }

    internal bool TryGet(string name, out CollectionState? state)
    {
        lock (_gate)
        {
            return _byName.TryGetValue(name, out state);
        }
    }

    /// <summary>Removes a collection by id, returning its definition when it existed.</summary>
    internal CollectionDefinition? Remove(int id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out CollectionState? state))
            {
                return null;
            }

            _byId.Remove(id);
            _byName.Remove(state.Definition.Name);
            return state.Definition;
        }
    }

    internal bool TryGet(int id, out CollectionState? state)
    {
        lock (_gate)
        {
            return _byId.TryGetValue(id, out state);
        }
    }

    /// <summary>Deterministic 64-bit FNV-1a over all collection definitions, stored in the header.</summary>
    internal ulong ComputeDatabaseId()
    {
        ulong hash = 14695981039346656037UL;
        foreach (CollectionState collection in Snapshot())
        {
            var writer = new ByteWriter();
            collection.Definition.Write(writer);
            foreach (byte value in writer.Span)
            {
                hash ^= value;
                hash *= 1099511628211UL;
            }
        }

        return hash;
    }
}
