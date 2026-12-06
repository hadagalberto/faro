using System.Buffers.Binary;
using Faro.Payload;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

public sealed class AuditPersistenceTests : PersistenceTestBase
{
    [Fact]
    public void VersionOneCheckpointAndWalStillReplay()
    {
        // docs/file-format.md: v1 bodies match v2; v1 has no table CRC or checkpoint generation,
        // and the 16-byte WAL header checksums the first 12 bytes.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            var docs = db.GetOrCreateCollection("docs", Options());
            docs.Upsert(4, OneHot(1), MakeDoc(4));
            db.Checkpoint();
            docs.Upsert(8, OneHot(2), MakeDoc(8));
        }

        byte[] checkpoint = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(4), 1);
        checkpoint.AsSpan(12, 4).Clear();
        checkpoint.AsSpan(24, 8).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(64), Crc32C.Compute(checkpoint.AsSpan(0, 64)));
        File.WriteAllBytes(path, checkpoint);

        string walPath = path + ".wal";
        byte[] currentWal = File.ReadAllBytes(walPath);
        byte[] legacyWal = new byte[currentWal.Length - 16];
        "FAROWAL1"u8.CopyTo(legacyWal);
        BinaryPrimitives.WriteUInt32LittleEndian(legacyWal.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(legacyWal.AsSpan(12), Crc32C.Compute(legacyWal.AsSpan(0, 12)));
        currentWal.AsSpan(32).CopyTo(legacyWal.AsSpan(16));
        File.WriteAllBytes(walPath, legacyWal);

        using var reopened = FaroDb.Open(path);
        var loaded = reopened.GetOrCreateCollection("docs", Options());
        Assert.Equal(new[] { 4, 8 }, loaded.Keys.Order());
        Assert.Equal(new SearchHit<int> { Key = 8, Score = 1f }, Assert.Single(loaded.Search(OneHot(2), 1)));
        Assert.False(reopened.RecoveryReport.HasIssues);
    }

    [Fact]
    public void ChecksumValidMalformedTextPageIsCorruption()
    {
        // docs/file-format.md §Page contents: one document needs a complete id/length/term header.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options());
            db.Checkpoint();
        }

        byte[] bytes = File.ReadAllBytes(path);
        CheckpointPage[] pages = CheckpointLayout.Pages(bytes);
        int index = Array.FindIndex(pages, page => page.Kind == 5);
        CheckpointPage textPage = pages[index];
        Assert.Equal(4, textPage.Length); // the empty document count is the only field
        Span<byte> body = bytes.AsSpan((int)textPage.Offset, (int)textPage.Length);
        BinaryPrimitives.WriteInt32LittleEndian(body, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(128 + index * 32 + 24), Crc32C.Compute(body));
        CheckpointLayout.Reseal(bytes);
        File.WriteAllBytes(path, bytes);

        Assert.Throws<FaroCorruptionException>(() => FaroDb.Open(path));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void CheckpointRebindsMappedVectorsWhenPagesMove()
    {
        // docs/file-format.md: page offsets depend on the number of page-table entries.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("original", Options()).Upsert(7, OneHot(3), MakeDoc(7));
            db.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        var original = reopened.GetOrCreateCollection("original", Options());
        Assert.True(original.Index.UsesMappedVectors);
        reopened.GetOrCreateCollection("another", Options());
        reopened.Checkpoint();

        SearchHit<int> hit = Assert.Single(original.Search(OneHot(3), 1));
        Assert.Equal(7, hit.Key);
        Assert.Equal(1f, hit.Score); // one-hot self dot product
    }

    [Fact]
    public void ExposedIndexSearchHoldsTheDatabaseReadGate()
    {
        // docs/file-format.md: a search over checkpoint vectors must pin the current mapping by
        // holding the database's read gate throughout traversal.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(1, OneHot(0), MakeDoc(1));
            db.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        var docs = reopened.GetOrCreateCollection("docs", Options());
        Assert.True(docs.Index.UsesMappedVectors);
        Assert.Single(docs.Index.SearchFiltered(OneHot(0), 1, _ => reopened.Gate.IsReadLockHeld, 16));
        Assert.False(reopened.Gate.IsReadLockHeld);
    }

    [Fact]
    public void CheckpointWriteFailureKeepsPreviousMappingUsable()
    {
        // docs/file-format.md: the temporary file is built before replacing the live checkpoint.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(5, OneHot(4), MakeDoc(5));
            db.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        var docs = reopened.GetOrCreateCollection("docs", Options());
        Directory.CreateDirectory(path + ".tmp");
        Exception? failure = Record.Exception(reopened.Checkpoint);
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal(1f, Assert.Single(docs.Search(OneHot(4), 1)).Score);
        Directory.Delete(path + ".tmp");
        reopened.Checkpoint();
        Assert.Equal(1f, Assert.Single(docs.Search(OneHot(4), 1)).Score);
    }

    [Fact]
    public void FailedCreationDoesNotReserveNameOrPersistDefinition()
    {
        // SPEC §6: reopening replays committed operations. Invalid BM25 options never create a collection.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            var invalid = new CollectionOptions<Doc>
            {
                Dimensions = 16,
                Bm25K1 = 0,
                Serializer = TestFixtures.Serializer(),
            };
            Assert.Throws<ArgumentOutOfRangeException>(() => db.GetOrCreateCollection("docs", invalid));
            Assert.Empty(db.CollectionNames);
        }

        using var reopened = FaroDb.Open(path);
        Assert.Empty(reopened.CollectionNames);
        Assert.Equal(8, reopened.GetOrCreateCollection("docs", Options()).Index.M);
    }

    [Fact]
    public void OmittedBm25OptionsOnReopenUseStoredTuning()
    {
        // Robertson and Zaragoza, The Probabilistic Relevance Framework (2009), BM25.
        // With N=df=1, tf=2 and b=0, idf=ln(4/3) and the tf factor at k1=4 is 10/6.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            CollectionOptions<Doc> tuned = Options();
            tuned.Bm25K1 = 4;
            tuned.Bm25B = 0;
            db.GetOrCreateCollection("docs", tuned).Upsert(1, OneHot(0), new Doc { Text = "vector vector" });
            db.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        var docs = reopened.GetOrCreateCollection("docs", Options());
        Assert.Equal(Math.Log(4.0 / 3) * (10.0 / 6), Assert.Single(docs.HybridSearch(OneHot(0), "vector", 1)).TextScore!.Value, 12);
    }

    [Fact]
    public void RejectedReplacementKeepsPreviousVectorAndPayload()
    {
        // A failed upsert cannot pair the uncommitted vector with the previous payload.
        using var db = FaroDb.InMemory();
        var options = new CollectionOptions<Doc>
        {
            Dimensions = 16,
            Distance = Distance.DotProduct,
            Serializer = TestFixtures.Serializer(),
            Schema = new PayloadSchema<Doc>().Keyword("tenant", doc => doc.Active
                ? doc.Tenant : throw new InvalidOperationException("inactive fixture")),
        };
        var docs = db.GetOrCreateCollection("docs", options);
        docs.Upsert(1, OneHot(0), new Doc { Active = true, Tenant = "original" });
        Assert.Throws<InvalidOperationException>(() => docs.Upsert(1, OneHot(1), new Doc()));
        Assert.Equal(1f, Assert.Single(docs.Search(OneHot(0), 1)).Score);
        Assert.True(docs.TryGet(1, out Doc? payload));
        Assert.Equal("original", payload!.Tenant);
    }

    [Fact]
    public void DroppedAndDisposedCollectionsCannotAcknowledgeWrites()
    {
        using var db = FaroDb.Open(DbPath());
        var old = db.GetOrCreateCollection("docs", Options());
        Assert.True(db.DeleteCollection("docs"));
        var current = db.GetOrCreateCollection("docs", Options());
        // SPEC §6: an acknowledged upsert must have a live collection to replay into.
        Assert.Throws<InvalidOperationException>(() => old.Upsert(1, OneHot(0), MakeDoc(1)));
        Assert.Empty(current.Keys);
        db.Dispose();
        Assert.Throws<ObjectDisposedException>(() => current.Upsert(1, OneHot(0), MakeDoc(1)));
    }

    [Fact]
    public void StringKeysCannotSilentlyCollapseWhenEncodedAsUtf8()
    {
        // RFC 3629 §3 excludes isolated surrogates. U+FFFD itself is valid and a different key.
        // https://www.rfc-editor.org/rfc/rfc3629#section-3
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            var docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
            docs.Upsert("\uFFFD", OneHot(0), MakeDoc(0));
            Assert.ThrowsAny<ArgumentException>(() => docs.Upsert("\uD800", OneHot(1), MakeDoc(1)));
            Assert.Equal(1, docs.Count);
        }

        using var reopened = FaroDb.Open(path);
        Assert.Equal("\uFFFD", Assert.Single(reopened.GetOrCreateCollection<string, Doc>("docs", Options()).Keys));
    }
}
