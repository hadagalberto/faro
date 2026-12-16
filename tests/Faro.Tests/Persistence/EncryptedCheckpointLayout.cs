using System.Buffers.Binary;
using Faro.Persistence;

namespace Faro.Tests.Persistence;

/// <summary>
/// Reads and rewrites the page table of an encrypted (version 3) checkpoint from the documented
/// layout (docs/design/encryption-at-rest.md, "File format"), so tests can forge CRC-valid but
/// altered files and check that authentication, not the CRC, rejects them.
/// </summary>
internal static class EncryptedCheckpointLayout
{
    internal const int EncryptionHeaderOffset = 68;
    private const int SaltOffset = EncryptionHeaderOffset + 4;

    internal static uint Version(byte[] file) => BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4, 4));

    internal static CheckpointPage[] Pages(byte[] file, byte[] key)
    {
        using FileCipher cipher = Cipher(file, key);
        byte[] table = cipher.TryOpen(TableNonce(), StoredTable(file), TableAad(file))
            ?? throw new InvalidDataException("page table does not authenticate");
        var pages = new CheckpointPage[table.Length / CheckpointLayout.PageRecordSize];
        for (int i = 0; i < pages.Length; i++)
        {
            int entry = i * CheckpointLayout.PageRecordSize;
            pages[i] = new CheckpointPage(
                table[entry],
                BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(entry + 4, 4)),
                BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(entry + 8, 8)),
                BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(entry + 16, 8)),
                BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(entry + 24, 4)));
        }

        return pages;
    }

    /// <summary>Seals <paramref name="pages"/> as the page table and recomputes the header checksums.</summary>
    internal static void WritePages(byte[] file, byte[] key, CheckpointPage[] pages)
    {
        var table = new byte[pages.Length * CheckpointLayout.PageRecordSize];
        for (int i = 0; i < pages.Length; i++)
        {
            int entry = i * CheckpointLayout.PageRecordSize;
            table[entry] = pages[i].Kind;
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(entry + 4, 4), pages[i].CollectionId);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(entry + 8, 8), pages[i].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(entry + 16, 8), pages[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(entry + 24, 4), pages[i].Crc);
        }

        using FileCipher cipher = Cipher(file, key);
        byte[] storedTable = cipher.Seal(TableNonce(), table, TableAad(file));
        storedTable.CopyTo(file, CheckpointLayout.HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12, 4), Crc32C.Compute(storedTable));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64, 4), Crc32C.Compute(file.AsSpan(0, 64)));
    }

    /// <summary>The stored bytes of a page, with its table entry's CRC32C recomputed after an edit.</summary>
    internal static CheckpointPage Recrc(byte[] file, CheckpointPage page) => page with
    {
        Crc = Crc32C.Compute(file.AsSpan(checked((int)page.Offset), checked((int)page.Length))),
    };

    private static FileCipher Cipher(byte[] file, byte[] key) =>
        FileCipher.Create(key, file.AsSpan(SaltOffset, FileCipher.SaltSize), FilePurpose.Checkpoint);

    private static byte[] StoredTable(byte[] file)
    {
        int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(40, 4)));
        return file.AsSpan(CheckpointLayout.HeaderSize, count * CheckpointLayout.PageRecordSize + FileCipher.TagSize).ToArray();
    }

    private static byte[] TableNonce()
    {
        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.CounterNonce(1, 0, nonce);
        return nonce;
    }

    private static byte[] TableAad(byte[] file)
    {
        // generation (8) || page count (4) || collection count (4), as documented.
        var aad = new byte[16];
        file.AsSpan(24, 8).CopyTo(aad);
        file.AsSpan(40, 8).CopyTo(aad.AsSpan(8));
        return aad;
    }
}
