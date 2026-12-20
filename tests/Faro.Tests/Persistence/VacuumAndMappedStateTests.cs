using System.Text.Json.Serialization;
using Faro.Filtering;
using Faro.Payload;
using Faro.Persistence;
using Xunit;

namespace Faro.Tests.Persistence;

public sealed partial class VacuumAndMappedStateTests : IDisposable
{
    public sealed record Article(string Group, int Rank, string Text);

    [JsonSerializable(typeof(Article))]
    private sealed partial class ArticleContext : JsonSerializerContext;

    private readonly string _root;

    public VacuumAndMappedStateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "faro-vac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CollectionOptions<Article> Options(int dim = 16, QuantizationOptions? quantization = null) => new()
    {
        Dimensions = dim,
        Distance = Distance.Cosine,
        Index = new HnswOptions { Seed = 42 },
        Quantization = quantization,
        Schema = new PayloadSchema<Article>()
            .Keyword("group", a => a.Group)
            .Numeric("rank", a => a.Rank)
            .FullText("text", a => a.Text),
        TypeInfo = ArticleContext.Default.Article,
    };

    private static float[] UnitVector(int dim, int seed)
    {
        var rng = new Random(seed);
        var v = new float[dim];
        float normSq = 0;
        for (int i = 0; i < dim; i++)
        {
            v[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            normSq += v[i] * v[i];
        }

        float inv = 1f / MathF.Sqrt(Math.Max(normSq, 1e-12f));
        for (int i = 0; i < dim; i++)
        {
            v[i] *= inv;
        }

        return v;
    }

    [Fact]
    public void DatabaseState_UsesMappedVectorsAfterCheckpointAndOpen_AndDetachesOnEncryption()
    {
        string path = Path.Combine(_root, "mapped.faro");
        byte[] keyBytes = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();
        using FaroEncryption key = FaroEncryption.FromKey(keyBytes);

        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> col = db.GetOrCreateCollection<string, Article>("articles", Options(dim: 32));
            for (int i = 0; i < 20; i++)
            {
                col.Upsert($"k{i}", UnitVector(32, 100 + i), new Article("g1", i, $"article {i}"));
            }

            // Before checkpoint: nodes live in heap arrays.
            Assert.True(db.State.TryGet("articles", out CollectionState? state));
            Assert.All(state!.SnapshotNodes(), n => Assert.False(n.IsMappedVector));

            db.Checkpoint();

            // After checkpoint: live nodes in DatabaseState point straight into MappedVectorRegion.
            Assert.All(state.SnapshotNodes(), n => Assert.True(n.IsMappedVector));

            // New WAL upsert stays heap-backed until the next checkpoint.
            col.Upsert("k-wal", UnitVector(32, 999), new Article("g2", 99, "wal entry"));
            PersistedNode[] afterWal = state.SnapshotNodes();
            Assert.Equal(20, afterWal.Count(n => n.IsMappedVector));
            Assert.Equal(1, afterWal.Count(n => !n.IsMappedVector));
        }

        using (FaroDb reopened = FaroDb.Open(path))
        {
            Assert.True(reopened.State.TryGet("articles", out CollectionState? state));
            PersistedNode[] loaded = state!.SnapshotNodes();
            // 20 checkpointed nodes are mapped, 1 WAL-only node is heap-backed.
            Assert.Equal(20, loaded.Count(n => n.IsMappedVector));
            Assert.Equal(1, loaded.Count(n => !n.IsMappedVector));

            // Rekeying to encrypted detaches all mapped vectors cleanly without losing data.
            reopened.Rekey(key);
            Assert.All(state.SnapshotNodes(), n => Assert.False(n.IsMappedVector));

            FaroDbCollection<string, Article> col = reopened.GetOrCreateCollection<string, Article>("articles", Options(dim: 32));
            Assert.Equal(21, col.Count);
            Assert.Equal("k-wal", col.Search(UnitVector(32, 999), 1)[0].Key);

            // Rekeying back to plaintext re-enables mapped vectors.
            reopened.Rekey(null);
            Assert.All(state.SnapshotNodes(), n => Assert.True(n.IsMappedVector));
            Assert.Equal("k-wal", col.Search(UnitVector(32, 999), 1)[0].Key);
        }
    }

    [Fact]
    public async Task Vacuum_DropsTombstonesShrinksFileAndPreservesSearchFilterAndHybrid()
    {
        string path = Path.Combine(_root, "vacuum.faro");
        long fullCheckpointBytes;

        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> col = db.GetOrCreateCollection<string, Article>("articles", Options(dim: 128));
            for (int i = 0; i < 150; i++)
            {
                col.Upsert($"doc-{i:D3}", UnitVector(128, 1000 + i), new Article(i % 2 == 0 ? "even" : "odd", i, $"document número {i}"));
            }

            db.Checkpoint();
            fullCheckpointBytes = db.GetStats().CheckpointBytes;

            // Delete 130 of 150 records (leaving doc-000 .. doc-019).
            for (int i = 20; i < 150; i++)
            {
                Assert.True(col.Delete($"doc-{i:D3}"));
            }

            db.Checkpoint();
            CollectionStats preVacuum = Assert.Single(db.GetStats().Collections);
            Assert.Equal(20, preVacuum.LiveCount);
            Assert.Equal(150, preVacuum.TotalSlotCount);
            Assert.Equal(130, preVacuum.TombstoneCount);

            await db.VacuumAsync(erase: false, TestContext.Current.CancellationToken);

            FaroDbStats postStats = db.GetStats();
            CollectionStats postVacuum = Assert.Single(postStats.Collections);
            Assert.Equal(20, postVacuum.LiveCount);
            Assert.Equal(20, postVacuum.TotalSlotCount);
            Assert.Equal(0, postVacuum.TombstoneCount);
            Assert.Equal(0L, postStats.WalRecordsSinceCheckpoint);
            Assert.True(
                postStats.CheckpointBytes < fullCheckpointBytes / 2,
                $"expected vacuumed file ({postStats.CheckpointBytes} B) to be less than half of original ({fullCheckpointBytes} B)");

            // Verify search, filter, hybrid search and TryGet after in-session vacuum.
            Assert.Equal("doc-007", col.Search(UnitVector(128, 1007), 1)[0].Key);
            Assert.Equal(10, col.GetByFilter(Filter.Eq("group", "even"), 50).Count);
            Assert.Equal("doc-014", col.HybridSearch(UnitVector(128, 1014), "numero 14", 1)[0].Key);
            Assert.True(col.TryGet("doc-000", out Article? first));
            Assert.Equal(0, first!.Rank);
            Assert.False(col.ContainsKey("doc-149"));
        }

        // Reopen and verify everything survived dense compaction cleanly.
        using (FaroDb reopened = FaroDb.Open(path))
        {
            CollectionStats stats = Assert.Single(reopened.GetStats().Collections);
            Assert.Equal(20, stats.LiveCount);
            Assert.Equal(20, stats.TotalSlotCount);
            Assert.Equal(0, stats.TombstoneCount);

            FaroDbCollection<string, Article> col = reopened.GetOrCreateCollection<string, Article>("articles", Options(dim: 128));
            Assert.Equal(20, col.Count);
            Assert.Equal("doc-019", col.Search(UnitVector(128, 1019), 1)[0].Key);
            Assert.Equal(10, col.GetByFilter(Filter.Eq("group", "odd"), 50).Count);
            Assert.Equal("doc-005", col.HybridSearch(UnitVector(128, 1005), "numero 5", 1)[0].Key);
        }
    }

    [Fact]
    public void Vacuum_CompactsUnopenedCollectionsAndQuantizedCollections()
    {
        string path = Path.Combine(_root, "vacuum-unopened.faro");

        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> openCol = db.GetOrCreateCollection<string, Article>(
                "quantized", Options(dim: 16, quantization: Faro.Quantization.Int8(rescore: 4)));
            FaroDbCollection<string, Article> laterCol = db.GetOrCreateCollection<string, Article>(
                "unopened", Options(dim: 16));

            for (int i = 0; i < 30; i++)
            {
                openCol.Upsert($"q{i}", UnitVector(16, 2000 + i), new Article("q", i, $"quant {i}"));
                laterCol.Upsert($"u{i}", UnitVector(16, 3000 + i), new Article("u", i, $"unopen {i}"));
            }

            // Trigger lazy quantizer training before deletes.
            _ = openCol.Search(UnitVector(16, 2000), 3);

            for (int i = 10; i < 30; i++)
            {
                openCol.Delete($"q{i}");
                laterCol.Delete($"u{i}");
            }

            db.Checkpoint();
        }

        // Reopen, open ONLY "quantized", leave "unopened" closed, and run Vacuum.
        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> q = db.GetOrCreateCollection<string, Article>(
                "quantized", Options(dim: 16, quantization: Faro.Quantization.Int8(rescore: 4)));
            db.Vacuum();

            FaroDbStats stats = db.GetStats();
            Assert.All(stats.Collections, c =>
            {
                Assert.Equal(10, c.LiveCount);
                Assert.Equal(10, c.TotalSlotCount);
                Assert.Equal(0, c.TombstoneCount);
            });

            Assert.Equal("q3", q.Search(UnitVector(16, 2003), 1)[0].Key);
        }

        // Reopen and verify the previously-unopened collection is dense and searchable.
        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> u = db.GetOrCreateCollection<string, Article>("unopened", Options(dim: 16));
            Assert.Equal(10, u.Count);
            Assert.Equal("u7", u.Search(UnitVector(16, 3007), 1)[0].Key);
        }
    }

    [Fact]
    public void Vacuum_WithEraseTrue_SecurelyErasesDeletedData_AndHandlesEmptyAndInMemory()
    {
        string path = Path.Combine(_root, "vacuum-erase.faro");
        const string sentinel = "SENTINEL_PII_TO_ERASE_987654";

        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Article> col = db.GetOrCreateCollection<string, Article>("docs", Options(dim: 8));
            col.Upsert("secret", UnitVector(8, 1), new Article("pii", 1, sentinel));
            col.Upsert("keep", UnitVector(8, 2), new Article("public", 2, "safe content"));
            db.Checkpoint();

            Assert.True(col.Delete("secret"));
            db.Vacuum(erase: true);

            CollectionStats stats = Assert.Single(db.GetStats().Collections);
            Assert.Equal(1, stats.LiveCount);
            Assert.Equal(1, stats.TotalSlotCount);
            Assert.Equal(0, stats.TombstoneCount);
        }

        Assert.Empty(RawFileScan.FilesContaining(_root, RawFileScan.Bytes(sentinel)));

        // Vacuum on InMemory database and after deleting every single record.
        using FaroDb mem = FaroDb.InMemory();
        FaroDbCollection<string, Article> memCol = mem.GetOrCreateCollection<string, Article>("m", Options(dim: 4));
        memCol.Upsert("a", [1, 0, 0, 0], new Article("g", 1, "one"));
        memCol.Upsert("b", [0, 1, 0, 0], new Article("g", 2, "two"));
        memCol.Delete("a");
        memCol.Delete("b");
        mem.Vacuum();

        CollectionStats emptyStats = Assert.Single(mem.GetStats().Collections);
        Assert.Equal(0, emptyStats.LiveCount);
        Assert.Equal(0, emptyStats.TotalSlotCount);
        Assert.Equal(0, emptyStats.TombstoneCount);

        memCol.Upsert("fresh", [0, 0, 1, 0], new Article("g", 3, "three"));
        Assert.Equal(1, memCol.Count);
        Assert.Equal("fresh", memCol.Search([0, 0, 1, 0], 1)[0].Key);
    }
}
