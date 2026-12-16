using System.Buffers.Binary;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Encrypted checkpoints (docs/design/encryption-at-rest.md): format version 3, no plaintext in
/// the file, a typed error for a missing, wrong or unexpected key, and authentication that
/// rejects CRC-valid edits. Keys are synthetic test patterns.
/// </summary>
public class EncryptedCheckpointTests : PersistenceTestBase
{
    private const string SentinelKey = "key-sentinel-e41c07";
    private const string SentinelTenant = "tenant-sentinel-9b3f22";
    private const string SentinelTerm = "zqxwcryptsentinelterm";
    private const string CollectionName = "collection-sentinel-7a5d";

    private static readonly byte[] TestKey = Enumerable.Range(0, 32).Select(i => (byte)(0x10 + i)).ToArray();
    private static readonly byte[] OtherTestKey = Enumerable.Range(0, 32).Select(i => (byte)(0xC0 + i)).ToArray();

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 9191.375f + i).ToArray();

    [Fact]
    public void EncryptedCheckpoint_RoundTrips_AndHoldsNoPlaintext()
    {
        string path = DbPath();
        using (FaroDb db = Open(path, TestKey))
        {
            Populate(db);
            db.Checkpoint();
            Assert.Null(db.MappedVectors);
        }

        byte[] file = File.ReadAllBytes(path);
        Assert.Equal(3u, EncryptedCheckpointLayout.Version(file));
        Assert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(16, 8)));
        AssertNoSentinelInAnyFile();

        using (FaroDb reopened = Open(path, TestKey))
        {
            Assert.Null(reopened.MappedVectors);
            Assert.Equal(CollectionName, Assert.Single(reopened.CollectionNames));
            FaroDbCollection<string, Doc> docs = reopened.GetOrCreateCollection<string, Doc>(CollectionName, Options());
            Assert.Equal(9, docs.Count);
            AssertLiveRecordsSearchable(docs);
            Assert.True(docs.TryGet(SentinelKey, out Doc? payload));
            Assert.Equal(SentinelTenant, payload!.Tenant);
            Assert.Equal(SentinelKey, docs.Search(SentinelVector, 1)[0].Key);

            // Records written after the encrypted checkpoint replay on top of it.
            docs.Upsert("after-checkpoint", OneHot(12), MakeDoc(12));
        }

        using (FaroDb again = Open(path, TestKey))
        {
            FaroDbCollection<string, Doc> docs = again.GetOrCreateCollection<string, Doc>(CollectionName, Options());
            Assert.Equal(10, docs.Count);
            Assert.True(docs.ContainsKey("after-checkpoint"));
            Assert.Contains(docs.Search(OneHot(12), 2), hit => hit.Key == "after-checkpoint");
            again.Checkpoint();
        }

        AssertNoSentinelInAnyFile();
    }

    [Fact]
    public void EncryptedCheckpoints_UseAFreshSaltEachTime()
    {
        string path = DbPath();
        using FaroDb db = Open(path, TestKey);
        Populate(db);
        db.Checkpoint();
        byte[] first = File.ReadAllBytes(path);
        db.Checkpoint();
        byte[] second = File.ReadAllBytes(path);

        Assert.Equal(first.Length, second.Length);
        Assert.False(
            first.AsSpan(EncryptedCheckpointLayout.EncryptionHeaderOffset + 4, 32)
                .SequenceEqual(second.AsSpan(EncryptedCheckpointLayout.EncryptionHeaderOffset + 4, 32)),
            "two checkpoints shared a salt");
        Assert.False(first.AsSpan(256).SequenceEqual(second.AsSpan(256)), "two checkpoints shared their ciphertext");
    }

    [Fact]
    public void WrongMissingOrUnexpectedKey_FailsWithATypedError()
    {
        string encrypted = DbPath("encrypted.faro");
        using (FaroDb db = Open(encrypted, TestKey))
        {
            Populate(db);
            db.Checkpoint();
        }

        string plain = DbPath("plain.faro");
        using (FaroDb db = FaroDb.Open(plain))
        {
            Populate(db);
            db.Checkpoint();
        }

        byte[] encryptedBefore = File.ReadAllBytes(encrypted);
        Assert.Equal(FaroEncryptionError.WrongKey, OpenError(encrypted, OtherTestKey));
        Assert.Equal(FaroEncryptionError.KeyRequired, OpenError(encrypted, null));
        Assert.Equal(FaroEncryptionError.NotEncrypted, OpenError(plain, TestKey));

        // Salvage never turns a key problem into an empty database.
        using (FaroEncryption other = FaroEncryption.FromKey(OtherTestKey))
        {
            FaroEncryptionException error = Assert.Throws<FaroEncryptionException>(
                () => FaroDb.OpenWithRecovery(encrypted, new FaroOptions { Encryption = other }, out _));
            Assert.Equal(FaroEncryptionError.WrongKey, error.Error);
        }

        Assert.IsNotType<FaroCorruptionException>(
            Assert.Throws<FaroEncryptionException>(() => FaroDb.OpenWithRecovery(encrypted, null, out _)));
        Assert.Equal(encryptedBefore, File.ReadAllBytes(encrypted));

        // The failed opens released the lock and left both databases usable.
        using (FaroDb db = Open(encrypted, TestKey))
        {
            Assert.Equal(9, db.GetOrCreateCollection<string, Doc>(CollectionName, Options()).Count);
        }

        using (FaroDb db = FaroDb.Open(plain))
        {
            Assert.Equal(9, db.GetOrCreateCollection<string, Doc>(CollectionName, Options()).Count);
        }
    }

    [Fact]
    public void UnencryptedCheckpoint_StaysVersion2()
    {
        string path = DbPath();
        using (FaroDb db = FaroDb.Open(path))
        {
            Populate(db);
            db.Checkpoint();
        }

        Assert.Equal(2u, EncryptedCheckpointLayout.Version(File.ReadAllBytes(path)));
        Assert.NotEmpty(RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelTenant)));
    }

    [Fact]
    public void DamagedPage_IsReportedByItsChecksum_BeforeDecryption()
    {
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage vectors = EncryptedCheckpointLayout.Pages(file, TestKey).Single(page => page.Kind == 2);
        file[vectors.Offset + 5] ^= 0x40;
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("bad CRC32C checksum", error.Message, StringComparison.Ordinal);
        AssertSalvageDropsTheCollection(path, "bad CRC32C checksum");
    }

    [Fact]
    public void CrcValidEditOfAPage_FailsAuthentication()
    {
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage[] pages = EncryptedCheckpointLayout.Pages(file, TestKey);
        int index = Array.FindIndex(pages, page => page.Kind == 4);
        file[pages[index].Offset + 3] ^= 0x01;
        pages[index] = EncryptedCheckpointLayout.Recrc(file, pages[index]);
        EncryptedCheckpointLayout.WritePages(file, TestKey, pages);
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
        AssertSalvageDropsTheCollection(path, "failed authentication");
    }

    [Fact]
    public void SwappedPages_FailAuthentication()
    {
        // Two pages of the same collection exchange their table entries, CRCs included: every
        // CRC still matches, but each page is bound to its kind and position.
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage[] pages = EncryptedCheckpointLayout.Pages(file, TestKey);
        int graph = Array.FindIndex(pages, page => page.Kind == 3);
        int text = Array.FindIndex(pages, page => page.Kind == 5);
        CheckpointPage graphPage = pages[graph];
        CheckpointPage textPage = pages[text];
        pages[graph] = graphPage with { Offset = textPage.Offset, Length = textPage.Length, Crc = textPage.Crc };
        pages[text] = textPage with { Offset = graphPage.Offset, Length = graphPage.Length, Crc = graphPage.Crc };
        EncryptedCheckpointLayout.WritePages(file, TestKey, pages);
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RelabelledPage_FailsAuthentication()
    {
        // The table swaps the kinds of the payload and text pages; offsets and CRCs stay right.
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage[] pages = EncryptedCheckpointLayout.Pages(file, TestKey);
        int index = Array.FindIndex(pages, page => page.Kind == 4);
        CheckpointPage original = pages[index];
        pages[index] = original with { Kind = 5 };
        int text = Array.FindIndex(pages, page => page.Kind == 5 && page.Offset != original.Offset);
        pages[text] = pages[text] with { Kind = 4 };
        EncryptedCheckpointLayout.WritePages(file, TestKey, pages);
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DamagedPageTable_IsCorruption_AndSalvageOpensEmpty()
    {
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        file[CheckpointLayout.HeaderSize + 7] ^= 0x10;
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("page table checksum mismatch", error.Message, StringComparison.Ordinal);

        using FaroEncryption encryption = FaroEncryption.FromKey(TestKey);
        using FaroDb salvaged = FaroDb.OpenWithRecovery(path, new FaroOptions { Encryption = encryption }, out CorruptionReport report);
        Assert.Empty(salvaged.CollectionNames);
        Assert.Contains(report.Issues, issue => issue.Reason.Contains("page table checksum mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void CrcValidEditOfThePageTable_FailsAuthentication()
    {
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        int tableBytes = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(40, 4)) * CheckpointLayout.PageRecordSize + FileCipher.TagSize;
        file[CheckpointLayout.HeaderSize + 7] ^= 0x10;
        BinaryPrimitives.WriteUInt32LittleEndian(
            file.AsSpan(12, 4), Crc32C.Compute(file.AsSpan(CheckpointLayout.HeaderSize, tableBytes)));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64, 4), Crc32C.Compute(file.AsSpan(0, 64)));
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("page table failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangedGeneration_FailsAuthentication()
    {
        // The generation is plaintext but bound to the table: a CRC-valid edit cannot pair an
        // encrypted checkpoint with another log generation.
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(24, 8), BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(24, 8)) + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64, 4), Crc32C.Compute(file.AsSpan(0, 64)));
        File.WriteAllBytes(path, file);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("page table failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DamagedEncryptionHeader_IsAnInvalidHeader()
    {
        string path = CheckpointedDatabase();
        byte[] file = File.ReadAllBytes(path);
        file[EncryptedCheckpointLayout.EncryptionHeaderOffset + 10] ^= 0x01;
        File.WriteAllBytes(path, file);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("encryption header", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Purge_OnAnEncryptedDatabase_LeavesNoTraceOfTheDeletedRecord()
    {
        string path = DbPath();
        using (FaroDb db = Open(path, TestKey))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Checkpoint();
            Assert.True(docs.Delete(SentinelKey));
            db.Purge();
            Assert.Equal(8, docs.Count);
        }

        AssertNoSentinelInAnyFile();
        Assert.Empty(RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelKey)));
        using FaroDb reopened = Open(path, TestKey);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>(CollectionName, Options());
        Assert.False(loaded.ContainsKey(SentinelKey));
        AssertLiveRecordsSearchable(loaded);
    }

    private string CheckpointedDatabase()
    {
        string path = DbPath();
        using FaroDb db = Open(path, TestKey);
        Populate(db);
        db.Checkpoint();
        return path;
    }

    private void AssertSalvageDropsTheCollection(string path, string reason)
    {
        using FaroEncryption encryption = FaroEncryption.FromKey(TestKey);
        using FaroDb salvaged = FaroDb.OpenWithRecovery(path, new FaroOptions { Encryption = encryption }, out CorruptionReport report);
        Assert.Empty(salvaged.CollectionNames);
        Assert.Contains(report.Issues, issue => issue.Reason.Contains(reason, StringComparison.Ordinal));
    }

    /// <summary>Opens with a copy of <paramref name="key"/>; the encryption settings stay alive with the database.</summary>
    private static FaroDb Open(string path, byte[] key) =>
        FaroDb.Open(path, new FaroOptions { Encryption = FaroEncryption.FromKey(key) });

    private static FaroEncryptionError OpenError(string path, byte[]? key)
    {
        FaroEncryption? encryption = key is null ? null : FaroEncryption.FromKey(key);
        try
        {
            return Assert.Throws<FaroEncryptionException>(
                () => FaroDb.Open(path, new FaroOptions { Encryption = encryption }).Dispose()).Error;
        }
        finally
        {
            encryption?.Dispose();
        }
    }

    private static FaroDbCollection<string, Doc> Populate(FaroDb db)
    {
        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>(CollectionName, Options());
        for (int i = 0; i < 8; i++)
        {
            docs.Upsert($"live-{i}", OneHot(i), MakeDoc(i));
        }

        Doc sentinel = MakeDoc(3);
        sentinel.Tenant = SentinelTenant;
        sentinel.Text = "registro " + SentinelTerm;
        docs.Upsert(SentinelKey, SentinelVector, sentinel);
        return docs;
    }

    private static void AssertLiveRecordsSearchable(FaroDbCollection<string, Doc> docs)
    {
        // Under the dot product the live sentinel (large components) outranks every one-hot
        // record, so the record itself is the best of the rest.
        for (int i = 0; i < 8; i++)
        {
            Assert.Contains(docs.Search(OneHot(i), 2), hit => hit.Key == $"live-{i}");
        }
    }

    private void AssertNoSentinelInAnyFile()
    {
        foreach (byte[] pattern in new[]
        {
            RawFileScan.Bytes(SentinelVector),
            RawFileScan.Bytes(SentinelTenant),
            RawFileScan.Bytes(SentinelTerm),
            RawFileScan.Bytes(CollectionName),
            RawFileScan.Bytes("live-3"),
        })
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }
}
