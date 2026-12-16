using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Secure delete (docs/design/secure-delete.md): once a deleted or overwritten record has been
/// checkpointed away, none of its bytes (vector, key, payload, full-text terms) may remain in any
/// file of the database. Every test first proves the scanner finds the sentinel while the record
/// is alive, so a scanner that never matches cannot make a test pass.
/// </summary>
public class SecureDeleteTests : PersistenceTestBase
{
    private const string SentinelKey = "key-sentinel-8c2b41";
    private const string SentinelTenant = "tenant-sentinel-5d1e97";
    private const string SentinelTerm = "zqxwtextsentinelterm";

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 4242.125f + i).ToArray();

    [Fact]
    public void DeletedRecord_LeavesNoBytesInAnyFile_AfterCheckpoint()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Checkpoint();
            AssertSentinelIn("db.faro");

            Assert.True(docs.Delete(SentinelKey));
            db.Checkpoint();
            AssertNoSentinel();
            Assert.Equal(8, docs.Count);
        }

        AssertNoSentinel();
        using (var reopened = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.False(docs.ContainsKey(SentinelKey));
            Assert.Equal(8, docs.Count);
            AssertLiveRecordsSearchable(docs);
            reopened.Checkpoint();
        }

        AssertNoSentinel();
    }

    [Fact]
    public void DeleteReplayedFromTheWal_LeavesNoBytes_AfterTheNextCheckpoint()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Checkpoint();
            Assert.True(docs.Delete(SentinelKey));
        }

        // Without a checkpoint the previous checkpoint still holds the record: a delete alone is
        // only a WAL record. This is the state Purge and Checkpoint exist to clean up.
        AssertSentinelIn("db.faro");

        using (var reopened = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.False(docs.ContainsKey(SentinelKey));
            reopened.Checkpoint();
            AssertNoSentinel();
            AssertLiveRecordsSearchable(docs);
        }

        AssertNoSentinel();
    }

    [Fact]
    public void OverwrittenRecord_OldVersionLeavesTheFiles_AfterCheckpoint()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Checkpoint();
            AssertSentinelIn("db.faro");

            docs.Upsert(SentinelKey, OneHot(9), MakeDoc(9));
            db.Checkpoint();
            AssertNoSentinelContent();

            // The key itself is still live, so its bytes rightly stay.
            Assert.Equal("db.faro", Assert.Single(RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelKey))));
        }

        using var reopened = FaroDb.Open(path);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
        Assert.True(loaded.TryGet(SentinelKey, out Doc? payload));
        Assert.Equal(MakeDoc(9).Year, payload!.Year);
        Assert.Equal(SentinelKey, loaded.Search(OneHot(9), 1)[0].Key);
        AssertNoSentinelContent();
    }

    [Fact]
    public void DeletedCollection_LeavesNoBytes_AfterCheckpoint()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            Populate(db);
            FaroDbCollection<string, Doc> kept = db.GetOrCreateCollection<string, Doc>("kept", Options());
            kept.Upsert("kept-1", OneHot(1), MakeDoc(1));
            db.Checkpoint();
            AssertSentinelIn("db.faro");

            Assert.True(db.DeleteCollection("docs"));
            db.Checkpoint();
            AssertNoSentinel();
        }

        using var reopened = FaroDb.Open(path);
        Assert.Equal("kept", Assert.Single(reopened.CollectionNames));
        AssertNoSentinel();
    }

    [Fact]
    public void QuantizedCollection_DeletedVectorLeavesTheFiles_AndReopenStillSearches()
    {
        string path = DbPath();
        var options = new CollectionOptions<Doc>
        {
            Dimensions = 16,
            Distance = Distance.DotProduct,
            Index = new HnswOptions { M = 8, EfConstruction = 64, EfSearch = 32, Seed = 0x5EED },
            Quantization = Faro.Quantization.Int8(rescore: 4),
            Serializer = TestFixtures.Serializer(),
            Schema = TestFixtures.Schema(),
        };
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db, options);
            db.Checkpoint();
            Assert.True(docs.Delete(SentinelKey));
            db.Checkpoint();
        }

        AssertNoSentinel();
        using var reopened = FaroDb.Open(path);
        AssertLiveRecordsSearchable(reopened.GetOrCreateCollection<string, Doc>("docs", options));
    }

    private static FaroDbCollection<string, Doc> Populate(FaroDb db, CollectionOptions<Doc>? options = null)
    {
        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", options ?? Options());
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
        for (int i = 0; i < 8; i++)
        {
            SearchHit<string> hit = Assert.Single(docs.Search(OneHot(i), 1));
            Assert.Equal($"live-{i}", hit.Key);
        }
    }

    private void AssertSentinelIn(string file)
    {
        foreach (byte[] pattern in Patterns(includeKey: true))
        {
            Assert.Contains(file, RawFileScan.FilesContaining(Root, pattern));
        }
    }

    private void AssertNoSentinel()
    {
        foreach (byte[] pattern in Patterns(includeKey: true))
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }

    private void AssertNoSentinelContent()
    {
        foreach (byte[] pattern in Patterns(includeKey: false))
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }

    private static IEnumerable<byte[]> Patterns(bool includeKey)
    {
        yield return RawFileScan.Bytes(SentinelVector);
        yield return RawFileScan.Bytes(SentinelTenant);
        yield return RawFileScan.Bytes(SentinelTerm);
        if (includeKey)
        {
            yield return RawFileScan.Bytes(SentinelKey);
        }
    }
}
