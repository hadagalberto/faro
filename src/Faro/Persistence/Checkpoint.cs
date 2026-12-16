using System.Buffers.Binary;
using Faro.Hybrid;

namespace Faro.Persistence;

/// <summary>Everything read from a valid checkpoint file.</summary>
internal sealed class CheckpointData
{
    internal CheckpointData(
        ulong databaseId,
        ulong generation,
        Dictionary<int, CollectionDefinition> definitions,
        Dictionary<int, PersistedNode[]> nodes,
        Dictionary<int, PersistedRecord[]> records)
    {
        DatabaseId = databaseId;
        Generation = generation;
        Definitions = definitions;
        Nodes = nodes;
        Records = records;
    }

    internal ulong DatabaseId { get; }

    /// <summary>Checkpoint generation; the WAL header must carry the same value to be replayed.</summary>
    internal ulong Generation { get; }
    internal Dictionary<int, CollectionDefinition> Definitions { get; }
    internal Dictionary<int, PersistedNode[]> Nodes { get; }
    internal Dictionary<int, PersistedRecord[]> Records { get; }
}

/// <summary>
/// Reads and writes the versioned single-file checkpoint described in <c>docs/file-format.md</c>.
/// </summary>
/// <remarks>
/// A checkpoint is always written to a temporary file, flushed, then atomically renamed over the
/// main file. The header is filled last so a partially written file is never mistaken for a
/// committed checkpoint. Every page carries its own CRC32C; a page with a bad checksum or an
/// out-of-range position is corruption and raises <see cref="FaroCorruptionException"/> unless the
/// caller explicitly opts into salvage (see <see cref="CheckpointRecovery"/>).
/// </remarks>
internal static class Checkpoint
{
    private const int HeaderSize = 128;
    private const int PageRecordSize = 32;
    private const int Alignment = 64;
    private const uint Version = 2;
    private const uint VersionWithoutTableChecksum = 1;

    /// <summary>Encrypted checkpoints (docs/design/encryption-at-rest.md); unencrypted files stay version 2.</summary>
    private const uint VersionEncrypted = 3;
    private const int EncryptionHeaderOffset = 68;
    private const int EncryptionChecksumOffset = EncryptionHeaderOffset + EncryptionHeader.Size;
    private const uint TableNonceDomain = 1;
    private const uint PageNonceDomain = 2;
    private const byte PageCollectionDef = 1;
    private const byte PageVector = 2;
    private const byte PageGraph = 3;
    private const byte PagePayload = 4;
    private const byte PageText = 5;
    private static readonly byte[] Magic = "FARO"u8.ToArray();

    /// <summary>
    /// Suffix of the name the previous checkpoint keeps while <see cref="FaroDb.Purge"/> overwrites
    /// it (docs/design/secure-delete.md). A file with this name is never needed for recovery.
    /// </summary>
    internal const string ReplacedSuffix = ".purge";

    /// <summary>Writes a new checkpoint file and atomically installs it.</summary>
    /// <param name="path">Path of the main database file.</param>
    /// <param name="databaseId">Database id stored in the header.</param>
    /// <param name="generation">Generation of the new checkpoint.</param>
    /// <param name="collections">Committed state of every collection.</param>
    /// <param name="textSnapshots">BM25 snapshots by collection id.</param>
    /// <param name="beforeRename">Runs after the new file is durable and before it is installed.</param>
    /// <param name="keepReplaced">
    /// Install with <c>File.Replace</c> so the previous checkpoint
    /// stays reachable as <c>path + <see cref="ReplacedSuffix"/></c> for <see cref="EraseReplaced"/>,
    /// and overwrite a leftover temporary file before reusing its name.
    /// </param>
    /// <param name="encryption">
    /// When set, the page table and every page are sealed with AES-256-GCM under a key derived from
    /// a fresh salt, and the file is written as format version 3.
    /// </param>
    internal static void Write(
        string path,
        ulong databaseId,
        ulong generation,
        CollectionState[] collections,
        IReadOnlyDictionary<int, Bm25Snapshot> textSnapshots,
        Action beforeRename,
        bool keepReplaced = false,
        FaroEncryption? encryption = null)
    {
        var pages = new List<(byte Kind, int CollectionId, byte[] Data)>();
        foreach (CollectionState collection in collections)
        {
            int id = collection.Definition.Id;
            var definition = new ByteWriter();
            collection.Definition.Write(definition);
            pages.Add((PageCollectionDef, id, definition.ToArray()));

            PersistedNode[] nodes = collection.SnapshotNodes();
            var vectors = new ByteWriter();
            var graph = new ByteWriter();
            int slots = nodes.Length == 0 ? 0 : checked(nodes[^1].Id + 1);
            vectors.WriteInt32(slots);
            graph.WriteInt32(slots);
            byte[]? emptyVector = null;
            int next = 0;
            for (int slot = 0; slot < slots; slot++)
            {
                // Parallel inserts can acknowledge higher ids first. A recovered prefix can
                // therefore have holes. Checkpoint them as unkeyed tombstones to preserve ids
                // and keep the existing dense checkpoint layout readable by older releases.
                PersistedNode node = next < nodes.Length && nodes[next].Id == slot
                    ? nodes[next++]
                    : new PersistedNode(slot, 0, true, emptyVector ??= new byte[checked((int)collection.Definition.VectorByteLength)], [], []);
                // Keep vector bytes and topology in separate pages so mmap reads never pull in
                // adjacency data, and page sizes stay deterministic for identical operation logs.
                vectors.WriteInt32(node.Id);
                vectors.WriteInt32(node.Level);
                vectors.WriteBool(node.Deleted);
                vectors.WriteBlob(node.Vector);

                graph.WriteInt32(node.Id);
                node.WriteLayersOnly(graph);
            }

            pages.Add((PageVector, id, vectors.ToArray()));
            pages.Add((PageGraph, id, graph.ToArray()));

            PersistedRecord[] records = collection.SnapshotRecords();
            var payload = new ByteWriter();
            payload.WriteInt32(records.Length);
            foreach (PersistedRecord record in records)
            {
                record.Write(payload);
            }

            pages.Add((PagePayload, id, payload.ToArray()));

            var text = new ByteWriter();
            Bm25Snapshot snapshot = textSnapshots.TryGetValue(id, out Bm25Snapshot? value)
                ? value
                : Bm25Snapshot.Empty;
            text.WriteInt32(snapshot.Documents.Length);
            foreach (Bm25Snapshot.DocumentSnapshot document in snapshot.Documents)
            {
                text.WriteInt32(document.DocId);
                text.WriteInt32(document.Length);
                text.WriteInt32(document.Terms.Length);
                foreach ((string term, int frequency) in document.Terms)
                {
                    text.WriteString(term);
                    text.WriteInt32(frequency);
                }
            }

            pages.Add((PageText, id, text.ToArray()));
        }

        EncryptionHeader? encryptionHeader = encryption is null ? null : EncryptionHeader.Create(encryption);
        using FileCipher? cipher = encryptionHeader?.CreateCipher(encryption!, FilePurpose.Checkpoint);
        if (cipher is not null)
        {
            // Sealed pages are 16 bytes longer; the table below records the stored length and the
            // CRC32C of the stored bytes, so damage is still found before any decryption.
            var nonce = new byte[FileCipher.NonceSize];
            for (int i = 0; i < pages.Count; i++)
            {
                (byte kind, int collectionId, byte[] data) = pages[i];
                FileCipher.CounterNonce(PageNonceDomain, (ulong)i, nonce);
                pages[i] = (kind, collectionId, cipher.Seal(nonce, data, PageAssociatedData(kind, collectionId, i, generation)));
            }
        }

        long pageTableOffset = HeaderSize;
        long storedTableLength = (long)pages.Count * PageRecordSize + (cipher is null ? 0 : FileCipher.TagSize);
        long dataOffset = Align(HeaderSize + storedTableLength);
        var table = new byte[(long)pages.Count * PageRecordSize];
        var layout = new List<(byte[] Data, long Offset, int Length)>();
        long cursor = dataOffset;
        for (int i = 0; i < pages.Count; i++)
        {
            (byte kind, int collectionId, byte[] data) = pages[i];
            int tableEntry = i * PageRecordSize;
            table[tableEntry] = kind;
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(tableEntry + 4, 4), collectionId);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(tableEntry + 8, 8), cursor);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(tableEntry + 16, 8), data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(tableEntry + 24, 4), Crc32C.Compute(data));
            layout.Add((data, cursor, data.Length));
            cursor = Align(cursor + data.Length);
        }

        string temporary = path + ".tmp";
        if (keepReplaced && File.Exists(temporary))
        {
            // A crash during an earlier checkpoint left a partial copy of the database here.
            // FileMode.Create would only truncate it and release its blocks unchanged.
            EraseFile(temporary);
        }

        using (var stream = new FileStream(
            temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.SequentialScan))
        {
            byte[] storedTable = table;
            if (cipher is not null)
            {
                var nonce = new byte[FileCipher.NonceSize];
                FileCipher.CounterNonce(TableNonceDomain, 0, nonce);
                storedTable = cipher.Seal(
                    nonce, table, TableAssociatedData(generation, (uint)pages.Count, (uint)collections.Length));
            }

            var header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), cipher is null ? Version : VersionEncrypted);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), HeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), Crc32C.Compute(storedTable));

            // The database id hashes the collection definitions (names included), so an encrypted
            // file stores zero: a guessed collection name must not be confirmable from the header.
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16, 8), cipher is null ? databaseId : 0);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24, 8), generation);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32, 8), (ulong)pageTableOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), (uint)pages.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44, 4), (uint)collections.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(64, 4), Crc32C.Compute(header.AsSpan(0, 64)));
            if (encryptionHeader is not null)
            {
                encryptionHeader.Write(header.AsSpan(EncryptionHeaderOffset));
                BinaryPrimitives.WriteUInt32LittleEndian(
                    header.AsSpan(EncryptionChecksumOffset, 4),
                    Crc32C.Compute(header.AsSpan(EncryptionHeaderOffset, EncryptionHeader.Size)));
            }

            stream.Write(header);
            stream.Write(storedTable);
            foreach ((byte[] data, long offset, int length) in layout)
            {
                stream.Seek(offset, SeekOrigin.Begin);
                stream.Write(data);
            }

            stream.SetLength(cursor);
            stream.Flush(flushToDisk: true);
        }

        beforeRename();
        string replaced = path + ReplacedSuffix;
        if (!keepReplaced || !File.Exists(path))
        {
            File.Move(temporary, path, overwrite: true);
            return;
        }

        // A replace that failed earlier in this process can leave the name behind, possibly as a
        // hard link to the live file; clear it the way open does before reusing it.
        RecoverInterruptedPurge(path);

        try
        {
            // path always names a complete checkpoint: Windows renames the old file to
            // `replaced`; .NET on Unix hard-links it there and then renames the new file over
            // path. Either way the old blocks stay reachable under `replaced` to be overwritten.
            File.Replace(temporary, path, replaced, ignoreMetadataErrors: true);
        }
        catch when (!File.Exists(path) && File.Exists(replaced))
        {
            // Windows' ReplaceFile can fail after moving the old file aside. Put it back so
            // path and the unchanged WAL still describe the database.
            File.Move(replaced, path);
            throw;
        }
    }

    /// <summary>
    /// Overwrites the checkpoint that <see cref="Write"/> replaced with zeros, flushes it and
    /// deletes it. Does nothing when there is none (no earlier checkpoint).
    /// </summary>
    internal static void EraseReplaced(string path)
    {
        string replaced = path + ReplacedSuffix;
        if (File.Exists(replaced))
        {
            EraseFile(replaced, () => FaroDb.TestHooks.AfterReplacedCheckpointOverwrite?.Invoke(path));
        }
    }

    /// <summary>
    /// Cleans up after a purge that was interrupted between installing a checkpoint and erasing
    /// the one it replaced. Runs on open, before the checkpoint is read.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>No file at <paramref name="path"/>: Windows' ReplaceFile stopped after moving the old
    /// checkpoint aside. The old checkpoint and the WAL still match, so it is moved back.</item>
    /// <item>Same header as <paramref name="path"/>: on Unix the crash came between the hard link
    /// and the rename, so both names are the live file (or an identical copy). Only the extra name
    /// is removed; writing zeros through it would destroy the live checkpoint.</item>
    /// <item>Different header: the leftover is the replaced checkpoint. It is overwritten and
    /// deleted, which is what the interrupted purge was about to do.</item>
    /// </list>
    /// </remarks>
    internal static void RecoverInterruptedPurge(string path)
    {
        string replaced = path + ReplacedSuffix;
        if (!File.Exists(replaced))
        {
            return;
        }

        if (!File.Exists(path))
        {
            File.Move(replaced, path);
            return;
        }

        if (ReadPrefix(path, HeaderSize).AsSpan().SequenceEqual(ReadPrefix(replaced, HeaderSize)))
        {
            File.Delete(replaced);
            return;
        }

        EraseFile(replaced);
    }

    /// <summary>Overwrites a whole file with zeros, flushes it to the device and deletes it.</summary>
    private static void EraseFile(string file, Action? afterOverwrite = null)
    {
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            SecureErase.Overwrite(stream, 0, stream.Length);
        }

        afterOverwrite?.Invoke();
        File.Delete(file);
    }

    private static byte[] ReadPrefix(string file, int length)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(length, stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Validated header fields, the decrypted page table and, for version 3, the file's cipher.</summary>
    private sealed class Layout : IDisposable
    {
        internal ulong DatabaseId { get; init; }
        internal ulong Generation { get; init; }
        internal int CollectionCount { get; init; }
        internal long TableOffset { get; init; }
        internal long StoredTableLength { get; init; }
        internal byte[] Table { get; init; } = [];
        internal FileCipher? Cipher { get; init; }
        internal int PageCount => Table.Length / PageRecordSize;

        public void Dispose() => Cipher?.Dispose();
    }

    /// <summary>
    /// Validates the header and loads the page table. A bad header is
    /// <see cref="InvalidDataException"/>; a page table whose checksum (format version 2) does not
    /// match is corruption: strict recovery throws, salvage reports it and continues with the
    /// structural checks of <see cref="Read"/> as the only safety net.
    /// </summary>
    /// <remarks>
    /// Version 3 (encrypted): the key is checked before anything else is read, and a key problem
    /// is <see cref="FaroEncryptionException"/> in both recovery modes. The stored table is checked
    /// against its CRC32C, then decrypted; a table that fails either check cannot locate any page,
    /// so salvage reports it and continues with an empty table.
    /// </remarks>
    private static Layout ReadLayout(
        FileStream stream, long fileLength, CheckpointRecovery recovery, CorruptionReport report,
        FaroEncryption? encryption, string path)
    {
        if (fileLength < HeaderSize)
        {
            throw new InvalidDataException("not a supported Faro checkpoint (bad header or version)");
        }

        byte[] header = ReadRange(stream, 0, HeaderSize, fileLength, "checkpoint header");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic) ||
            (version != Version && version != VersionWithoutTableChecksum && version != VersionEncrypted) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4)) != HeaderSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(64, 4)) != Crc32C.Compute(header.AsSpan(0, 64)))
        {
            throw new InvalidDataException("not a supported Faro checkpoint (bad header or version)");
        }

        bool encrypted = version == VersionEncrypted;
        EncryptionHeader? encryptionHeader = null;
        if (encrypted)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(EncryptionChecksumOffset, 4)) !=
                Crc32C.Compute(header.AsSpan(EncryptionHeaderOffset, EncryptionHeader.Size)))
            {
                throw new InvalidDataException("not a supported Faro checkpoint (bad encryption header checksum)");
            }

            encryptionHeader = EncryptionHeader.Read(header.AsSpan(EncryptionHeaderOffset));
            encryptionHeader.Verify(encryption, path);
        }
        else if (encryption is not null)
        {
            throw new FaroEncryptionException(
                FaroEncryptionError.NotEncrypted,
                $"'{path}' is not encrypted; open it without FaroOptions.Encryption, then call FaroDb.Rekey to encrypt it");
        }

        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32, 8));
        long pageCount64 = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40, 4));
        uint collectionCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44, 4));
        int tagBytes = encrypted ? FileCipher.TagSize : 0;
        if (tableOffset < HeaderSize || tableOffset > fileLength - tagBytes ||
            pageCount64 > (fileLength - tableOffset - tagBytes) / PageRecordSize ||
            pageCount64 * PageRecordSize > int.MaxValue - FileCipher.TagSize)
        {
            // A page table larger than 2 GB is reachable only from a forged header. Fail as an
            // invalid table rather than letting checked arithmetic surface as OverflowException.
            throw new InvalidDataException("invalid checkpoint page table");
        }

        int storedTableBytes = (int)(pageCount64 * PageRecordSize) + tagBytes;
        byte[] table = ReadRange(stream, tableOffset, storedTableBytes, fileLength, "page table");
        bool tableIntact = version == VersionWithoutTableChecksum ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4)) == Crc32C.Compute(table);
        if (!tableIntact)
        {
            // Improvement item 2: the page-table entries (kind, collection id, offset, length,
            // page CRC) used to be trusted blindly; one flipped kind byte dropped a collection.
            Corrupt(0, -1, tableOffset, storedTableBytes, "page table checksum mismatch", recovery, report);
        }

        ulong generation = version == VersionWithoutTableChecksum ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24, 8));
        FileCipher? cipher = null;
        if (encryptionHeader is not null)
        {
            cipher = encryptionHeader.CreateCipher(encryption!, FilePurpose.Checkpoint);
            try
            {
                var nonce = new byte[FileCipher.NonceSize];
                FileCipher.CounterNonce(TableNonceDomain, 0, nonce);
                byte[]? opened = tableIntact
                    ? cipher.TryOpen(nonce, table, TableAssociatedData(generation, (uint)pageCount64, collectionCount))
                    : null;
                if (opened is null && tableIntact)
                {
                    Corrupt(0, -1, tableOffset, storedTableBytes, "page table failed authentication", recovery, report);
                }

                table = opened ?? [];
                if (opened is null)
                {
                    // Salvage: without the table no page can be located, and the declared
                    // collection count must not be reported as a second problem.
                    collectionCount = 0;
                }
            }
            catch
            {
                cipher.Dispose();
                throw;
            }
        }

        return new Layout
        {
            DatabaseId = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16, 8)),
            Generation = generation,
            CollectionCount = (int)Math.Min(int.MaxValue, collectionCount),
            TableOffset = tableOffset,
            StoredTableLength = storedTableBytes,
            Table = table,
            Cipher = cipher,
        };
    }

    /// <summary>Associated data of the encrypted page table: generation, page count, collection count.</summary>
    private static byte[] TableAssociatedData(ulong generation, uint pageCount, uint collectionCount)
    {
        var data = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(data, generation);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), pageCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), collectionCount);
        return data;
    }

    /// <summary>Associated data of an encrypted page: kind, collection id, page index, generation.</summary>
    private static byte[] PageAssociatedData(byte kind, int collectionId, int index, ulong generation)
    {
        var data = new byte[17];
        data[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), collectionId);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(5), index);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(9), generation);
        return data;
    }

    /// <summary>Everything one collection's pages contributed while reading.</summary>
    private sealed class CollectionPages
    {
        internal CollectionDefinition? Definition { get; set; }
        internal List<PersistedNode>? Vectors { get; set; }
        internal List<(int Id, int[][] Neighbors, int[][] Backbone)>? Graph { get; set; }
        internal PersistedRecord[]? Records { get; set; }
        internal bool HasText { get; set; }
        internal bool Damaged { get; set; }
    }

    /// <summary>
    /// Reads and validates a checkpoint file. Pages are read individually with <see cref="long"/>
    /// offsets so files larger than 2 GB can be opened. A missing file yields empty state; a bad
    /// header is an <see cref="InvalidDataException"/>; anything else that is damaged or
    /// inconsistent is <see cref="FaroCorruptionException"/> unless salvage was explicitly
    /// requested, in which case the affected collection is skipped as a whole and reported.
    /// </summary>
    /// <remarks>
    /// An encrypted file (version 3) needs <paramref name="encryption"/> with the right key, and a
    /// plaintext file must not be given one; a mismatch is <see cref="FaroEncryptionException"/>.
    /// A CRC-valid page that fails authentication is corruption, like a page with a bad CRC.
    /// </remarks>
    internal static CheckpointData Read(
        string path, CheckpointRecovery recovery, CorruptionReport report, FaroEncryption? encryption = null)
    {
        if (!File.Exists(path))
        {
            return new CheckpointData(0, 0, [], [], []);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 1, FileOptions.RandomAccess);
        long fileLength = stream.Length;
        using Layout layout = ReadLayout(stream, fileLength, recovery, report, encryption, path);

        var collections = new SortedDictionary<int, CollectionPages>();
        var nonce = new byte[FileCipher.NonceSize];
        var seenPages = new HashSet<(byte Kind, int CollectionId)>();
        for (int i = 0; i < layout.PageCount; i++)
        {
            int entry = i * PageRecordSize;
            byte kind = layout.Table[entry];
            int collectionId = BinaryPrimitives.ReadInt32LittleEndian(layout.Table.AsSpan(entry + 4, 4));
            long offset = BinaryPrimitives.ReadInt64LittleEndian(layout.Table.AsSpan(entry + 8, 8));
            long length = BinaryPrimitives.ReadInt64LittleEndian(layout.Table.AsSpan(entry + 16, 8));
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(layout.Table.AsSpan(entry + 24, 4));

            if (!collections.TryGetValue(collectionId, out CollectionPages? pages))
            {
                pages = new CollectionPages();
                collections[collectionId] = pages;
            }

            if (kind is < PageCollectionDef or > PageText)
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "unknown page kind", recovery, report);
                continue;
            }

            if (!seenPages.Add((kind, collectionId)))
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "duplicate page for this collection", recovery, report);
                continue;
            }

            bool outOfBounds = length < 0 || length > int.MaxValue || offset < HeaderSize || offset > fileLength - length;
            if (outOfBounds)
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "page lies outside the checkpoint file", recovery, report);
                continue;
            }

            byte[] page;
            try
            {
                page = ReadRange(stream, offset, (int)length, fileLength, "checkpoint page");
            }
            catch (InvalidDataException error)
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "page is truncated: " + error.Message, recovery, report);
                continue;
            }

            if (Crc32C.Compute(page) != checksum)
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "bad CRC32C checksum", recovery, report);
                continue;
            }

            if (layout.Cipher is not null)
            {
                // The CRC matched, so this is not random damage: the page was altered, moved to
                // another table entry, or relabelled with another kind or collection.
                FileCipher.CounterNonce(PageNonceDomain, (ulong)i, nonce);
                byte[]? plaintext = layout.Cipher.TryOpen(
                    nonce, page, PageAssociatedData(kind, collectionId, i, layout.Generation));
                if (plaintext is null)
                {
                    pages.Damaged = true;
                    Corrupt(kind, collectionId, offset, length, "page failed authentication", recovery, report);
                    continue;
                }

                page = plaintext;
            }

            var reader = new ByteReader(page);
            try
            {
                switch (kind)
                {
                    case PageCollectionDef:
                        CollectionDefinition definition = CollectionDefinition.Read(reader);
                        if (definition.Id != collectionId)
                        {
                            throw new InvalidDataException(
                                $"definition id {definition.Id} does not match page-table collection id {collectionId}");
                        }

                        pages.Definition = definition;
                        break;

                    case PageVector:
                        pages.Vectors = ReadVectorPage(reader);
                        break;

                    case PageGraph:
                        pages.Graph = ReadGraphPage(reader);
                        break;

                    case PagePayload:
                        pages.Records = ReadPayloadPage(reader);
                        break;

                    default:
                        // Text pages are validated for integrity; BM25 itself is rebuilt from the
                        // typed payloads when a collection is materialised, keeping replay
                        // independent of a user-supplied tokenizer.
                        ValidateTextPage(reader);
                        pages.HasText = true;
                        break;
                }

                reader.RequireEnd();
            }
            catch (InvalidDataException error)
            {
                pages.Damaged = true;
                Corrupt(kind, collectionId, offset, length, "malformed page: " + error.Message, recovery, report);
            }
        }

        if (layout.CollectionCount != collections.Count)
        {
            Corrupt(0, -1, layout.TableOffset, layout.StoredTableLength,
                $"header declares {layout.CollectionCount} collection(s) but the page table references {collections.Count}",
                recovery, report);
        }

        var definitions = new Dictionary<int, CollectionDefinition>();
        var nodes = new Dictionary<int, PersistedNode[]>();
        var records = new Dictionary<int, PersistedRecord[]>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach ((int id, CollectionPages pages) in collections)
        {
            if (pages.Damaged)
            {
                continue; // already reported; salvage drops the whole collection, never part of it
            }

            string? problem = MissingPage(pages);
            byte problemKind = problem is null ? (byte)0 : FirstMissingKind(pages);
            if (problem is null && !names.Add(pages.Definition!.Name))
            {
                problem = $"duplicate collection name '{pages.Definition.Name}'";
                problemKind = PageCollectionDef;
            }

            PersistedNode[]? joined = null;
            if (problem is null)
            {
                (joined, problem) = Join(pages.Definition!, pages.Vectors!, pages.Graph!);
                problemKind = PageGraph;
            }

            if (problem is null)
            {
                problem = ValidateRecords(joined!, pages.Records!, pages.Definition!.KeyKind);
                problemKind = PagePayload;
            }

            if (problem is not null)
            {
                Corrupt(problemKind, id, 0, 0, problem, recovery, report);
                continue;
            }

            definitions[id] = pages.Definition!;
            nodes[id] = joined!;
            records[id] = pages.Records!;
        }

        return new CheckpointData(layout.DatabaseId, layout.Generation, definitions, nodes, records);
    }

    /// <summary>Improvement item 2: a collection loads only when all five of its pages are present.</summary>
    private static string? MissingPage(CollectionPages pages) =>
        pages.Definition is null ? "page table has pages for this collection but no definition page"
        : pages.Vectors is null ? "collection has no vector page"
        : pages.Graph is null ? "collection has no graph page"
        : pages.Records is null ? "collection has no payload page"
        : !pages.HasText ? "collection has no text page"
        : null;

    private static byte FirstMissingKind(CollectionPages pages) =>
        pages.Definition is null ? PageCollectionDef
        : pages.Vectors is null ? PageVector
        : pages.Graph is null ? PageGraph
        : pages.Records is null ? PagePayload
        : PageText;

    /// <summary>Joins vector and graph pages; every node must appear exactly once in both with the right vector size.</summary>
    private static (PersistedNode[]? Nodes, string? Problem) Join(
        CollectionDefinition definition,
        List<PersistedNode> vectorNodes,
        List<(int Id, int[][] Neighbors, int[][] Backbone)> graphNodes)
    {
        if (vectorNodes.Count != graphNodes.Count)
        {
            return (null, $"vector page has {vectorNodes.Count} nodes but graph page has {graphNodes.Count}");
        }

        var topology = new Dictionary<int, (int[][] Neighbors, int[][] Backbone)>(graphNodes.Count);
        foreach ((int id, int[][] neighbors, int[][] backbone) in graphNodes)
        {
            if (!topology.TryAdd(id, (neighbors, backbone)))
            {
                return (null, $"graph page lists node {id} twice");
            }
        }

        long expectedBytes = definition.VectorByteLength;
        var joined = new PersistedNode[vectorNodes.Count];
        var ids = new HashSet<int>();
        for (int i = 0; i < vectorNodes.Count; i++)
        {
            PersistedNode node = vectorNodes[i];
            if (!ids.Add(node.Id))
            {
                return (null, $"vector page lists node {node.Id} twice");
            }

            if (!topology.TryGetValue(node.Id, out (int[][] Neighbors, int[][] Backbone) links))
            {
                return (null, $"node {node.Id} has a vector but no graph entry");
            }

            if (node.Vector.Length != expectedBytes)
            {
                return (null, $"node {node.Id} vector is {node.Vector.Length} bytes, expected {expectedBytes}");
            }

            joined[i] = new PersistedNode(node.Id, node.Level, node.Deleted, node.Vector, links.Neighbors, links.Backbone);
        }

        return (joined, null);
    }

    /// <summary>Every payload record must belong to a distinct live node and carry a distinct key.</summary>
    private static string? ValidateRecords(PersistedNode[] nodes, PersistedRecord[] records, KeyKind keyKind)
    {
        var live = new HashSet<int>();
        foreach (PersistedNode node in nodes)
        {
            if (!node.Deleted)
            {
                live.Add(node.Id);
            }
        }

        var owners = new HashSet<int>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (PersistedRecord record in records)
        {
            try
            {
                record.ValidateKey(keyKind);
            }
            catch (InvalidDataException error)
            {
                return $"malformed key for node {record.InternalId}: {error.Message}";
            }

            if (!live.Contains(record.InternalId))
            {
                return $"payload record for internal id {record.InternalId} has no live node";
            }

            if (!owners.Add(record.InternalId) || !keys.Add(record.KeyToken))
            {
                return $"duplicate payload record for internal id {record.InternalId}";
            }
        }

        return owners.Count == live.Count ? null : "missing payload record for a live node";
    }

    /// <summary>
    /// Locates every stored vector blob in the checkpoint file. The returned offsets are absolute
    /// file positions and are used to index directly into the memory-mapped vector pages.
    /// Called only after <see cref="Read"/> accepted the same file. An encrypted file (version 3)
    /// is never memory-mapped, since its pages hold ciphertext, so it yields no offsets.
    /// </summary>
    internal static Dictionary<int, Dictionary<int, long>> ReadVectorOffsets(
        string path, CheckpointRecovery recovery, CorruptionReport report, IReadOnlySet<int>? collectionIds = null)
    {
        var result = new Dictionary<int, Dictionary<int, long>>();
        if (!File.Exists(path))
        {
            return result;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 1, FileOptions.RandomAccess);
        long fileLength = stream.Length;
        if (fileLength < HeaderSize)
        {
            return result;
        }

        var version = new byte[8];
        stream.ReadExactly(version);
        if (BinaryPrimitives.ReadUInt32LittleEndian(version.AsSpan(4)) == VersionEncrypted)
        {
            return result;
        }

        // Read already reported anything wrong with this file; do not report it twice.
        using Layout layout = ReadLayout(
            stream, fileLength, CheckpointRecovery.Salvage, new CorruptionReport(), encryption: null, path);
        for (int i = 0; i < layout.PageCount; i++)
        {
            int entry = i * PageRecordSize;
            if (layout.Table[entry] != PageVector)
            {
                continue;
            }

            int collectionId = BinaryPrimitives.ReadInt32LittleEndian(layout.Table.AsSpan(entry + 4, 4));
            if (collectionIds is not null && !collectionIds.Contains(collectionId))
            {
                continue; // a collection Read rejected (salvage) was already reported
            }

            long offset = BinaryPrimitives.ReadInt64LittleEndian(layout.Table.AsSpan(entry + 8, 8));
            long length = BinaryPrimitives.ReadInt64LittleEndian(layout.Table.AsSpan(entry + 16, 8));
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(layout.Table.AsSpan(entry + 24, 4));
            if (length < 0 || length > int.MaxValue || offset < HeaderSize || offset > fileLength - length)
            {
                Corrupt(PageVector, collectionId, offset, length, "page lies outside the checkpoint file", recovery, report);
                continue;
            }

            byte[] page;
            try
            {
                page = ReadRange(stream, offset, (int)length, fileLength, "vector page");
            }
            catch (InvalidDataException error)
            {
                Corrupt(PageVector, collectionId, offset, length, "page is truncated: " + error.Message, recovery, report);
                continue;
            }

            if (Crc32C.Compute(page) != checksum)
            {
                Corrupt(PageVector, collectionId, offset, length, "bad CRC32C checksum", recovery, report);
                continue;
            }

            var reader = new ByteReader(page);
            try
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > 50_000_000)
                {
                    throw new InvalidDataException("invalid vector page count");
                }

                var offsets = new Dictionary<int, long>();
                for (int node = 0; node < count; node++)
                {
                    int id = reader.ReadInt32();
                    _ = reader.ReadInt32(); // level
                    _ = reader.ReadBool();  // deleted
                    int vectorLength = reader.ReadInt32();
                    if (vectorLength < 0 || id < 0)
                    {
                        throw new InvalidDataException("invalid vector page entry");
                    }

                    offsets[id] = offset + reader.Position;
                    _ = reader.ReadRaw(vectorLength);
                }

                result[collectionId] = offsets;
            }
            catch (InvalidDataException error)
            {
                Corrupt(PageVector, collectionId, offset, length, "malformed vector page: " + error.Message, recovery, report);
            }
        }

        return result;
    }

    /// <summary>Reads an exact range using a 64-bit file position (no byte[] of the whole file).</summary>
    private static byte[] ReadRange(FileStream stream, long offset, int length, long fileLength, string what)
    {
        if (offset < 0 || length < 0 || offset > fileLength - length)
        {
            throw new InvalidDataException($"{what} lies outside the checkpoint file");
        }

        var bytes = new byte[length];
        stream.Position = offset;
        int read = 0;
        while (read < length)
        {
            int count = stream.Read(bytes, read, length - read);
            if (count == 0)
            {
                throw new InvalidDataException($"{what} is truncated");
            }

            read += count;
        }

        return bytes;
    }

    /// <summary>Fails loudly by default; in salvage mode records what was skipped and continues.</summary>
    private static void Corrupt(
        byte kind, int collectionId, long offset, long length, string reason,
        CheckpointRecovery recovery, CorruptionReport report)
    {
        report.Add(kind, collectionId, offset, length, reason);
        if (recovery == CheckpointRecovery.Fail)
        {
            string name = kind switch
            {
                PageCollectionDef => "collection-definition",
                PageVector => "vector",
                PageGraph => "graph",
                PagePayload => "payload",
                PageText => "text",
                _ => $"unknown({kind})",
            };
            throw new FaroCorruptionException(
                $"checkpoint {name} page (kind {kind}) of collection {collectionId} at offset {offset} (length {length}): {reason}");
        }
    }

    private static List<PersistedNode> ReadVectorPage(ByteReader reader)
    {
        int count = reader.ReadCount(13, 50_000_000, "node");

        var nodes = new List<PersistedNode>(count);
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            int level = reader.ReadInt32();
            bool isDeleted = reader.ReadBool();
            byte[] vector = reader.ReadBlob().ToArray();
            if (id < 0 || id >= count || level is < 0 or > 24)
            {
                throw new InvalidDataException("invalid node id or level in vector page");
            }

            nodes.Add(new PersistedNode(id, level, isDeleted, vector, [], []));
        }

        return nodes;
    }

    private static List<(int Id, int[][] Neighbors, int[][] Backbone)> ReadGraphPage(ByteReader reader)
    {
        int count = reader.ReadCount(12, 50_000_000, "graph node");

        var result = new List<(int, int[][], int[][])>(count);
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            int[][] neighbors = PersistedNode.ReadLayers(reader);
            int[][] backbone = PersistedNode.ReadLayers(reader);
            result.Add((id, neighbors, backbone));
        }

        return result;
    }

    private static PersistedRecord[] ReadPayloadPage(ByteReader reader)
    {
        int count = reader.ReadCount(12, 50_000_000, "payload record");

        var records = new PersistedRecord[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = PersistedRecord.Read(reader);
        }

        return records;
    }

    private static void ValidateTextPage(ByteReader reader)
    {
        int documents = reader.ReadCount(12, int.MaxValue, "text document");
        var ids = new HashSet<int>();
        for (int i = 0; i < documents; i++)
        {
            int id = reader.ReadInt32();
            int tokenCount = reader.ReadInt32();
            int termCount = reader.ReadCount(8, int.MaxValue, "text term");
            var terms = new HashSet<string>(StringComparer.Ordinal);
            long total = 0;
            for (int j = 0; j < termCount; j++)
            {
                string term = reader.ReadString();
                int frequency = reader.ReadInt32();
                if (term.Length == 0 || frequency <= 0 || !terms.Add(term))
                {
                    throw new InvalidDataException("invalid term in text page");
                }

                total += frequency;
            }

            if (id < 0 || !ids.Add(id) || total != tokenCount)
            {
                throw new InvalidDataException("invalid document in text page");
            }
        }
    }

    private static long Align(long value) => (value + Alignment - 1) & ~(Alignment - 1L);
}
