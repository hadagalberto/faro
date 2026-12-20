namespace Faro.Persistence;

/// <summary>
/// A checkpoint/WAL snapshot of one HNSW node: stored vector, level and topology.
/// </summary>
/// <remarks>
/// Vector bytes live in one of three forms to avoid duplicating memory-mapped checkpoint data on
/// the managed heap:
/// <list type="bullet">
/// <item>An owned <c>byte[]</c> (newly upserted nodes, encrypted databases, in-memory mode).</item>
/// <item>A slice of the live <see cref="MappedVectorRegion"/> (unencrypted checkpoints after open or checkpoint).</item>
/// <item>A zero-allocation tombstone storing only <see cref="VectorLength"/> (written as zero bytes).</item>
/// </list>
/// </remarks>
internal sealed class PersistedNode
{
    private readonly byte[]? _vector;
    private readonly MappedVectorRegion? _mappedRegion;
    private readonly long _mappedOffset;

    internal PersistedNode(int id, int level, bool deleted, byte[] vector, int[][] neighbors, int[][] backbone)
    {
        Id = id;
        Level = level;
        Deleted = deleted;
        _vector = vector;
        VectorLength = vector.Length;
        Neighbors = neighbors;
        Backbone = backbone;
    }

    private PersistedNode(
        int id,
        int level,
        bool deleted,
        int vectorLength,
        MappedVectorRegion? mappedRegion,
        long mappedOffset,
        int[][] neighbors,
        int[][] backbone)
    {
        Id = id;
        Level = level;
        Deleted = deleted;
        _vector = null;
        _mappedRegion = mappedRegion;
        _mappedOffset = mappedOffset;
        VectorLength = vectorLength;
        Neighbors = neighbors;
        Backbone = backbone;
    }

    internal int Id { get; }
    internal int Level { get; }
    internal bool Deleted { get; }
    internal int VectorLength { get; }
    internal bool IsMappedVector => _mappedRegion is not null;
    internal int[][] Neighbors { get; }
    internal int[][] Backbone { get; }

    /// <summary>
    /// Returns the vector bytes as a span (zero-copy when backed by a heap array or a memory-mapped
    /// checkpoint region; allocates zeros only if inspected on a zero-allocation tombstone).
    /// </summary>
    internal ReadOnlySpan<byte> VectorSpan => _vector is not null
        ? _vector
        : _mappedRegion is not null
            ? _mappedRegion.Bytes(_mappedOffset, VectorLength)
            : new byte[VectorLength];

    /// <summary>Creates a zero-allocation tombstone placeholder of the given vector byte length.</summary>
    internal static PersistedNode CreateTombstone(int id, int vectorLength) =>
        new(id, 0, deleted: true, vectorLength, mappedRegion: null, mappedOffset: 0, [], []);

    /// <summary>
    /// Drops the owned heap vector copy and points this node at its slice in the active memory map.
    /// Tombstones stay zero-backed (no mapping reference needed).
    /// </summary>
    internal PersistedNode BindToMapping(MappedVectorRegion region, long offset) => Deleted
        ? new(Id, Level, deleted: true, VectorLength, mappedRegion: null, mappedOffset: 0, [], [])
        : new(Id, Level, deleted: false, VectorLength, region, offset, Neighbors, Backbone);

    /// <summary>Materializes a mapped vector back into an owned heap array before releasing the map.</summary>
    internal PersistedNode DetachFromMapping() => _mappedRegion is null
        ? this
        : new(Id, Level, Deleted, _mappedRegion.Bytes(_mappedOffset, VectorLength).ToArray(), Neighbors, Backbone);

    /// <summary>Writes the vector length prefix and raw vector bytes without intermediate copies.</summary>
    internal void WriteVectorBlob(ByteWriter writer)
    {
        if (_vector is not null)
        {
            writer.WriteBlob(_vector);
        }
        else if (_mappedRegion is not null)
        {
            writer.WriteBlob(_mappedRegion.Bytes(_mappedOffset, VectorLength));
        }
        else
        {
            writer.WriteZeroBlob(VectorLength);
        }
    }

    internal void Write(ByteWriter writer)
    {
        writer.WriteInt32(Id);
        writer.WriteInt32(Level);
        writer.WriteBool(Deleted);
        WriteVectorBlob(writer);
        WriteLayers(writer, Neighbors);
        WriteLayers(writer, Backbone);
    }

    internal static PersistedNode Read(ByteReader reader)
    {
        int id = reader.ReadInt32();
        int level = reader.ReadInt32();
        bool deleted = reader.ReadBool();
        byte[] vector = reader.ReadBlob().ToArray();
        int[][] neighbors = ReadLayers(reader);
        int[][] backbone = ReadLayers(reader);
        if (id < 0 || id == int.MaxValue || level < 0 || level > 24 || vector.Length == 0)
        {
            throw new InvalidDataException("invalid persisted node");
        }

        return new PersistedNode(id, level, deleted, vector, neighbors, backbone);
    }

    /// <summary>
    /// The tombstone that replaces this node once it is deleted: id, level and the deleted flag
    /// only. No vector bytes are retained in memory; checkpoints write zero bytes of the same
    /// length and empty adjacency lists, so no checkpoint written afterwards carries the deleted
    /// vector or the links derived from it (docs/design/secure-delete.md).
    /// </summary>
    internal PersistedNode ToTombstone() =>
        new(Id, Level, deleted: true, VectorLength, mappedRegion: null, mappedOffset: 0, [], []);

    /// <summary>Writes one node's topology arrays without the vector blob (graph page layout).</summary>
    internal void WriteLayersOnly(ByteWriter writer)
    {
        WriteLayers(writer, Neighbors);
        WriteLayers(writer, Backbone);
    }

    private static void WriteLayers(ByteWriter writer, int[][] layers)
    {
        writer.WriteInt32(layers.Length);
        foreach (int[] layer in layers)
        {
            writer.WriteInt32(layer.Length);
            foreach (int id in layer)
            {
                writer.WriteInt32(id);
            }
        }
    }

    internal static int[][] ReadLayers(ByteReader reader)
    {
        int count = reader.ReadCount(sizeof(int), 25, "layer");

        var layers = new int[count][];
        for (int i = 0; i < count; i++)
        {
            int size = reader.ReadCount(sizeof(int), 1_000_000, "adjacency list");

            layers[i] = new int[size];
            for (int j = 0; j < size; j++)
            {
                layers[i][j] = reader.ReadInt32();
            }
        }

        return layers;
    }
}
