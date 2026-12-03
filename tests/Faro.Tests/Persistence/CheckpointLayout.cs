using System.Buffers.Binary;

namespace Faro.Tests.Persistence;

/// <summary>
/// Independent reader for the documented checkpoint page table (docs/file-format.md). Used by
/// corruption tests so expected page locations never come from the library under test.
/// </summary>
internal readonly record struct CheckpointPage(byte Kind, int CollectionId, long Offset, long Length, uint Crc);

internal static class CheckpointLayout
{
    internal const int HeaderSize = 128;
    internal const int PageRecordSize = 32;

    /// <summary>
    /// Recomputes the documented checksums after a test edits the page table on purpose: the
    /// page-table CRC32C at header offset 12 (format version 2) and the header CRC32C at offset 64
    /// over bytes [0,64).
    /// </summary>
    internal static void Reseal(byte[] file)
    {
        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32, 8));
        int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(40, 4)));
        ReadOnlySpan<byte> table = file.AsSpan(checked((int)tableOffset), count * PageRecordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12, 4), Faro.Persistence.Crc32C.Compute(table));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64, 4), Faro.Persistence.Crc32C.Compute(file.AsSpan(0, 64)));
    }

    internal static CheckpointPage[] Pages(byte[] file)
    {
        if (file.Length < HeaderSize)
        {
            throw new InvalidDataException("file shorter than the checkpoint header");
        }

        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32, 8));
        int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(40, 4)));
        var result = new CheckpointPage[count];
        for (int i = 0; i < count; i++)
        {
            int entry = checked((int)tableOffset) + i * PageRecordSize;
            result[i] = new CheckpointPage(
                file[entry],
                BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(entry + 4, 4)),
                BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(entry + 8, 8)),
                BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(entry + 16, 8)),
                BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(entry + 24, 4)));
        }

        return result;
    }
}
