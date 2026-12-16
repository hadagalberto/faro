using System.Buffers.Binary;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// <see cref="FaroDb.Rekey"/> (docs/design/encryption-at-rest.md, "Key change"): rotating a key,
/// encrypting a plaintext database and decrypting one keep every record, leave no plaintext and
/// nothing readable under the previous key, and survive a crash between installing the new
/// checkpoint and restarting the log. Keys are synthetic test patterns.
/// </summary>
public class RekeyTests : PersistenceTestBase
{
    private const string SentinelKey = "key-sentinel-rk-61d0";
    private const string SentinelTenant = "tenant-sentinel-rk-28af";
    private const string WalTenant = "tenant-sentinel-rk-wal-c3e9";

    private static readonly byte[] KeyA = Enumerable.Range(0, 32).Select(i => (byte)(0x01 + i)).ToArray();
    private static readonly byte[] KeyB = Enumerable.Range(0, 32).Select(i => (byte)(0x81 + i)).ToArray();

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 5151.25f + i).ToArray();

    [Fact]
    public void Rotate_KeepsEveryRecord_AndOnlyTheNewKeyOpens()
    {
        string path = DbPath();
        using (FaroDb db = Open(path, KeyA))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            using FaroEncryption keyB = FaroEncryption.FromKey(KeyB);
            db.Rekey(keyB);
            Assert.True(db.IsEncrypted);
            AssertEveryRecord(docs);
            docs.Upsert("after-rekey", OneHot(13), MakeDoc(13));
        }

        AssertKeyCheck(path, KeyB);
        AssertNoSentinelInAnyFile();
        Assert.Equal(FaroEncryptionError.WrongKey, OpenError(path, KeyA));

        using FaroDb reopened = Open(path, KeyB);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
        AssertEveryRecord(loaded);
        Assert.True(loaded.ContainsKey("after-rekey"));
    }

    [Fact]
    public void EncryptAPlaintextDatabase_ErasesThePlaintextAndKeepsSearching()
    {
        string path = DbPath();
        using (FaroDb db = FaroDb.Open(path))
        {
            Populate(db);
        }

        // Reopened, the checkpointed vectors are read through the memory map.
        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.True(docs.Index.UsesMappedVectors);
            Assert.NotEmpty(RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelTenant)));
            Assert.NotEmpty(RawFileScan.FilesContaining(Root, RawFileScan.Bytes(WalTenant)));

            using FaroEncryption keyA = FaroEncryption.FromKey(KeyA);
            db.Rekey(keyA);
            Assert.True(db.IsEncrypted);
            Assert.Null(db.MappedVectors);
            Assert.False(docs.Index.UsesMappedVectors);
            AssertNoSentinelInAnyFile();

            // Vectors that were read from the released mapping still serve searches and writes.
            AssertEveryRecord(docs);
            docs.Upsert("after-rekey", OneHot(14), MakeDoc(14));
            Assert.Contains(docs.Search(OneHot(14), 2), hit => hit.Key == "after-rekey");
        }

        AssertNoSentinelInAnyFile();
        AssertKeyCheck(path, KeyA);
        Assert.Equal(FaroEncryptionError.KeyRequired, OpenError(path, null));

        using FaroDb reopened = Open(path, KeyA);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
        AssertEveryRecord(loaded);
        Assert.True(loaded.ContainsKey("after-rekey"));
    }

    [Fact]
    public void Decrypt_WritesPlaintextFilesThatOpenWithoutAKey()
    {
        string path = DbPath();
        using (FaroDb db = Open(path, KeyA))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Rekey(null);
            Assert.False(db.IsEncrypted);
            Assert.NotNull(db.MappedVectors);
            AssertEveryRecord(docs);
            docs.Upsert("after-rekey", OneHot(15), MakeDoc(15));
        }

        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(path).AsSpan(4, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(path + WalFile.Suffix).AsSpan(8, 4)));
        Assert.Equal(FaroEncryptionError.NotEncrypted, OpenError(path, KeyA));

        using FaroDb reopened = FaroDb.Open(path);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
        Assert.True(loaded.Index.UsesMappedVectors);
        AssertEveryRecord(loaded);
        Assert.True(loaded.ContainsKey("after-rekey"));
    }

    [Fact]
    public void CrashAfterTheNewCheckpoint_LeavesAStaleLogUnderTheOldKey_ThatTheNewKeyIgnores()
    {
        // The state a process death between installing the rekeyed checkpoint and restarting the
        // log leaves: a checkpoint under the new key next to the old log under the old key.
        string path = DbPath();
        string walPath = path + WalFile.Suffix;
        using (FaroDb db = Open(path, KeyA))
        {
            Populate(db);
        }

        byte[] oldLog = File.ReadAllBytes(walPath);
        Assert.True(oldLog.Length > WalFile.EncryptedHeaderSize, "the old log holds records");
        using (FaroDb db = Open(path, KeyA))
        {
            using FaroEncryption keyB = FaroEncryption.FromKey(KeyB);
            db.Rekey(keyB);
        }

        File.WriteAllBytes(walPath, oldLog);
        using (FaroDb db = Open(path, KeyB))
        {
            Assert.Contains(db.RecoveryReport.Issues, issue => issue.Kind == RecoveryIssueKind.StaleLog);
            Assert.False(db.RecoveryReport.HasCorruption);
            AssertEveryRecord(db.GetOrCreateCollection<string, Doc>("docs", Options()));
        }

        Assert.Equal(WalFile.EncryptedHeaderSize, new FileInfo(walPath).Length);
        AssertKeyCheck(path, KeyB);
    }

    [Fact]
    public void Rekey_WithADisposedKey_ThrowsAndChangesNothing()
    {
        string path = DbPath();
        using FaroDb db = Open(path, KeyA);
        Populate(db);
        byte[] checkpoint = File.ReadAllBytes(path);
        FaroEncryption disposed = FaroEncryption.FromKey(KeyB);
        disposed.Dispose();

        Assert.Throws<ObjectDisposedException>(() => db.Rekey(disposed));
        Assert.True(db.IsEncrypted);
        Assert.Equal(checkpoint, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Rekey_InMemory_DoesNothing()
    {
        using FaroDb db = FaroDb.InMemory();
        using FaroEncryption key = FaroEncryption.FromKey(KeyA);
        db.Rekey(key);
        await db.RekeyAsync(null, TestContext.Current.CancellationToken);
        Assert.False(db.IsEncrypted);
    }

    [Fact]
    public void EncryptMappedHammingAndQuantizedCollections_KeepsTheirVectors()
    {
        // Packed sign bits and int8-quantized collections also leave the memory map when the
        // database becomes encrypted, and both reopen from the encrypted checkpoint.
        string path = DbPath();
        var hammingOptions = new CollectionOptions<Doc>
        {
            Dimensions = 64,
            Distance = Distance.Hamming,
            Index = new HnswOptions { M = 8, EfConstruction = 64, EfSearch = 32, Seed = 7 },
            Serializer = TestFixtures.Serializer(),
            Schema = TestFixtures.Schema(),
        };
        var quantizedOptions = new CollectionOptions<Doc>
        {
            Dimensions = 16,
            Distance = Distance.DotProduct,
            Index = new HnswOptions { M = 8, EfConstruction = 64, EfSearch = 32, Seed = 11 },
            Quantization = global::Faro.Quantization.Int8(rescore: 4),
            Serializer = TestFixtures.Serializer(),
            Schema = TestFixtures.Schema(),
        };

        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> binary = db.GetOrCreateCollection("binary", hammingOptions);
            FaroDbCollection<Doc> quantized = db.GetOrCreateCollection("quantized", quantizedOptions);
            for (int i = 0; i < 12; i++)
            {
                binary.Upsert(i, Signs(i), MakeDoc(i));
                quantized.Upsert(i, OneHot(i), MakeDoc(i));
            }

            db.Checkpoint();
        }

        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> binary = db.GetOrCreateCollection("binary", hammingOptions);
            FaroDbCollection<Doc> quantized = db.GetOrCreateCollection("quantized", quantizedOptions);
            Assert.True(binary.Index.UsesMappedVectors);
            Assert.True(quantized.Index.UsesMappedVectors);

            using FaroEncryption key = FaroEncryption.FromKey(KeyA);
            db.Rekey(key);
            Assert.False(binary.Index.UsesMappedVectors);
            Assert.False(quantized.Index.UsesMappedVectors);
            AssertHammingAndQuantized(binary, quantized);
        }

        using (FaroDb reopened = Open(path, KeyA))
        {
            AssertHammingAndQuantized(
                reopened.GetOrCreateCollection("binary", hammingOptions),
                reopened.GetOrCreateCollection("quantized", quantizedOptions));
        }

        static void AssertHammingAndQuantized(FaroDbCollection<Doc> binary, FaroDbCollection<Doc> quantized)
        {
            Assert.Equal(12, binary.Count);
            Assert.Equal(12, quantized.Count);
            var unpacked = new float[64];
            Assert.True(binary.Index.TryGetVector(3, unpacked));
            Assert.Equal(Signs(3), unpacked);
            Assert.Equal(3, binary.Search(Signs(3), 1)[0].Key);
            Assert.Equal(4, quantized.Search(OneHot(4), 1)[0].Key);
        }
    }

    private static float[] Signs(int seed, int dimensions = 64)
    {
        // Same deterministic sign pattern as FaroDbTests.
        var vector = new float[dimensions];
        for (int i = 0; i < dimensions; i++)
        {
            uint hash = unchecked((uint)seed * 2654435761u) ^ unchecked((uint)i * 2246822519u);
            hash ^= hash >> 13;
            hash *= 1274126177u;
            hash ^= hash >> 16;
            vector[i] = (hash & 1) == 0 ? 1f : -1f;
        }

        return vector;
    }

    /// <summary>A checkpointed collection with the sentinels, plus records only in the log.</summary>
    private static FaroDbCollection<string, Doc> Populate(FaroDb db)
    {
        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
        for (int i = 0; i < 8; i++)
        {
            docs.Upsert($"live-{i}", OneHot(i), MakeDoc(i));
        }

        Doc sentinel = MakeDoc(3);
        sentinel.Tenant = SentinelTenant;
        docs.Upsert(SentinelKey, SentinelVector, sentinel);
        db.Checkpoint();

        Doc walOnly = MakeDoc(9);
        walOnly.Tenant = WalTenant;
        docs.Upsert("wal-only", OneHot(9), walOnly);
        db.Flush();
        return docs;
    }

    private static void AssertEveryRecord(FaroDbCollection<string, Doc> docs)
    {
        Assert.True(docs.TryGet(SentinelKey, out Doc? sentinel));
        Assert.Equal(SentinelTenant, sentinel!.Tenant);
        Assert.True(docs.TryGet("wal-only", out Doc? walOnly));
        Assert.Equal(WalTenant, walOnly!.Tenant);
        Assert.Equal(SentinelKey, docs.Search(SentinelVector, 1)[0].Key);
        for (int i = 0; i < 8; i++)
        {
            // The sentinel's large components outrank every one-hot record under the dot product.
            Assert.Contains(docs.Search(OneHot(i), 2), hit => hit.Key == $"live-{i}");
        }
    }

    /// <summary>Both files carry a key check that matches <paramref name="key"/> (documented header offsets).</summary>
    private static void AssertKeyCheck(string path, byte[] key)
    {
        byte[] checkpoint = File.ReadAllBytes(path);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(checkpoint.AsSpan(4, 4)));
        Assert.True(FileCipher.KeyCheckMatches(key, checkpoint.AsSpan(72, 32), checkpoint.AsSpan(104, 16)));

        byte[] wal = File.ReadAllBytes(path + WalFile.Suffix);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wal.AsSpan(8, 4)));
        Assert.True(FileCipher.KeyCheckMatches(key, wal.AsSpan(28, 32), wal.AsSpan(60, 16)));
    }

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

    private void AssertNoSentinelInAnyFile()
    {
        foreach (byte[] pattern in new[]
        {
            RawFileScan.Bytes(SentinelVector),
            RawFileScan.Bytes(SentinelKey),
            RawFileScan.Bytes(SentinelTenant),
            RawFileScan.Bytes(WalTenant),
            RawFileScan.Bytes("live-5"),
            KeyA,
            KeyB,
        })
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }
}
