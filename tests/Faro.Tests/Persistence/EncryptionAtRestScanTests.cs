using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// The encryption-at-rest contract (docs/design/encryption-at-rest.md, "Goals"), checked the way
/// someone holding a copy of the files would: after every step of a database's life, no file in
/// the directory contains a vector, a key, a payload string, a full-text term, a collection name
/// or the caller's key. The same workload without encryption first proves that each sentinel
/// does reach the disk, so a scanner that never matches cannot make the test pass.
/// </summary>
public class EncryptionAtRestScanTests : PersistenceTestBase
{
    private const string Collection = "collection-sentinel-scan-0f2e";
    private const string DroppedCollection = "collection-sentinel-dropped-91aa";
    private const string KeySentinel = "key-sentinel-scan-5b7c";
    private const string LateKeySentinel = "key-sentinel-scan-late-d402";
    private const string TenantSentinel = "tenant-sentinel-scan-a6e1";
    private const string TermSentinel = "zqxwscansentinelterm";

    private static readonly byte[] TestKey = Enumerable.Range(0, 32).Select(i => (byte)(0x33 ^ (i * 7))).ToArray();

    private static readonly float[] VectorSentinel =
        Enumerable.Range(0, 16).Select(i => 6262.875f + i).ToArray();

    private static readonly float[] LateVectorSentinel =
        Enumerable.Range(0, 16).Select(i => -4848.5f - i).ToArray();

    [Fact]
    public void WithoutEncryption_EverySentinelReachesTheDisk()
    {
        string path = DbPath();
        using FaroDb db = FaroDb.Open(path, new FaroOptions { Durability = Durability.Always });
        Write(db);
        foreach ((string name, byte[] pattern) in Sentinels(includeKey: false))
        {
            Assert.True(RawFileScan.FilesContaining(Root, pattern).Length > 0, $"{name} never reached the disk");
        }

        db.Checkpoint();
        foreach ((string name, byte[] pattern) in Sentinels(includeKey: false))
        {
            // The dropped collection only ever lived in the log, which the checkpoint cleared.
            bool expected = !pattern.AsSpan().SequenceEqual(RawFileScan.Bytes(DroppedCollection));
            Assert.Equal(expected, RawFileScan.FilesContaining(Root, pattern).Length > 0);
        }
    }

    [Fact]
    public void WithEncryption_NoSentinelReachesTheDisk_AtAnyStep()
    {
        string path = DbPath();
        using (var encryption = FaroEncryption.FromKey(TestKey))
        {
            var options = new FaroOptions { Durability = Durability.Always, Encryption = encryption };
            using (FaroDb db = FaroDb.Open(path, options))
            {
                FaroDbCollection<string, Doc> docs = Write(db);
                AssertClean("log only");

                db.Checkpoint();
                AssertClean("after a checkpoint");

                Doc late = MakeDoc(11);
                late.Tenant = TenantSentinel;
                docs.Upsert(LateKeySentinel, LateVectorSentinel, late);
                Assert.True(docs.Delete(KeySentinel));
                AssertClean("log on top of a checkpoint");

                db.Purge();
                AssertClean("after a purge");
                Assert.False(docs.ContainsKey(KeySentinel));
                Assert.True(docs.ContainsKey(LateKeySentinel));
            }

            AssertClean("after dispose");

            using (FaroDb reopened = FaroDb.Open(path, options))
            {
                FaroDbCollection<string, Doc> docs = reopened.GetOrCreateCollection<string, Doc>(Collection, Options());
                Assert.True(docs.TryGet(LateKeySentinel, out Doc? late));
                Assert.Equal(TenantSentinel, late!.Tenant);
                Assert.Equal(LateKeySentinel, docs.Search(LateVectorSentinel, 1)[0].Key);
                Assert.DoesNotContain(DroppedCollection, reopened.CollectionNames);
                AssertClean("after reopen");
            }
        }

        // A salvage copy of a damaged log is ciphertext too.
        string walPath = path + WalFile.Suffix;
        using (var encryption = FaroEncryption.FromKey(TestKey))
        {
            using (FaroDb db = FaroDb.Open(path, new FaroOptions { Encryption = encryption }))
            {
                db.GetOrCreateCollection<string, Doc>(Collection, Options()).Upsert(KeySentinel, VectorSentinel, Sentinel());
            }

            // Damage the only frame, then append an intact copy behind it: mid-log damage.
            byte[] wal = File.ReadAllBytes(walPath);
            byte[] frames = wal.AsSpan(WalFile.EncryptedHeaderSize).ToArray();
            wal[WalFile.EncryptedHeaderSize + 20] ^= 0x01;
            File.WriteAllBytes(walPath, wal.Concat(frames).ToArray());
            using FaroDb salvaged = FaroDb.OpenWithRecovery(path, new FaroOptions { Encryption = encryption }, out CorruptionReport report);
            Assert.True(report.HasCorruption);
            Assert.True(File.Exists(walPath + ".corrupt"));
        }

        AssertClean("after salvage");
    }

    private FaroDbCollection<string, Doc> Write(FaroDb db)
    {
        FaroDbCollection<string, Doc> dropped = db.GetOrCreateCollection<string, Doc>(DroppedCollection, Options());
        dropped.Upsert("dropped-1", OneHot(1), MakeDoc(1));
        Assert.True(db.DeleteCollection(DroppedCollection));

        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>(Collection, Options());
        for (int i = 0; i < 6; i++)
        {
            docs.Upsert($"live-{i}", OneHot(i), MakeDoc(i));
        }

        docs.Upsert(KeySentinel, VectorSentinel, Sentinel());
        return docs;
    }

    private static Doc Sentinel()
    {
        Doc doc = MakeDoc(3);
        doc.Tenant = TenantSentinel;
        doc.Text = "registro " + TermSentinel;
        return doc;
    }

    private void AssertClean(string step)
    {
        foreach ((string name, byte[] pattern) in Sentinels(includeKey: true))
        {
            string[] files = RawFileScan.FilesContaining(Root, pattern);
            Assert.True(files.Length == 0, $"{step}: {name} found in {string.Join(", ", files)}");
        }
    }

    private static IEnumerable<(string Name, byte[] Pattern)> Sentinels(bool includeKey)
    {
        yield return ("vector", RawFileScan.Bytes(VectorSentinel));
        yield return ("record key", RawFileScan.Bytes(KeySentinel));
        yield return ("payload string", RawFileScan.Bytes(TenantSentinel));
        yield return ("full-text term", RawFileScan.Bytes(TermSentinel));
        yield return ("collection name", RawFileScan.Bytes(Collection));
        yield return ("dropped collection name", RawFileScan.Bytes(DroppedCollection));
        yield return ("one-hot record key", RawFileScan.Bytes("live-4"));
        if (includeKey)
        {
            yield return ("late vector", RawFileScan.Bytes(LateVectorSentinel));
            yield return ("late record key", RawFileScan.Bytes(LateKeySentinel));
            yield return ("encryption key", TestKey);
        }
    }
}
