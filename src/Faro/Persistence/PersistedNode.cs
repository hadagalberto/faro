namespace Faro.Persistence;

/// <summary>A checkpoint/WAL snapshot of one HNSW node: stored vector, level and topology.</summary>
internal sealed class PersistedNode
{
    internal PersistedNode(int id, int level, bool deleted, byte[] vector, int[][] neighbors, int[][] backbone)
    {
        Id = id;
        Level = level;
        Deleted = deleted;
        Vector = vector;
        Neighbors = neighbors;
        Backbone = backbone;
    }

    internal int Id { get; }
    internal int Level { get; }
    internal bool Deleted { get; }
    internal byte[] Vector { get; }
    internal int[][] Neighbors { get; }
    internal int[][] Backbone { get; }

    internal void Write(ByteWriter writer)
    {
        writer.WriteInt32(Id);
        writer.WriteInt32(Level);
        writer.WriteBool(Deleted);
        writer.WriteBlob(Vector);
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
    /// only. The vector becomes zero bytes of the same length and the adjacency lists are dropped,
    /// so no checkpoint written afterwards carries the deleted vector or the links derived from it
    /// (docs/design/secure-delete.md). The layout matches the hole tombstones checkpoints already
    /// write, so every reader accepts it.
    /// </summary>
    internal PersistedNode ToTombstone() =>
        new(Id, Level, deleted: true, new byte[Vector.Length], [], []);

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
