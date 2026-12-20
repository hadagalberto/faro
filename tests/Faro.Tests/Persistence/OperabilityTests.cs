using System.Text.Json.Serialization;
using Faro.Filtering;
using Faro.Payload;
using Xunit;

namespace Faro.Tests.Persistence;

public sealed partial class OperabilityTests : IDisposable
{
    public sealed record Item(string Tag, string Text);

    [JsonSerializable(typeof(Item))]
    private sealed partial class ItemContext : JsonSerializerContext;

    private readonly string _root;

    public OperabilityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "faro-ops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CollectionOptions<Item> Options(int dim = 4) => new()
    {
        Dimensions = dim,
        Distance = Distance.Cosine,
        Index = new HnswOptions { Seed = 42 },
        Schema = new PayloadSchema<Item>()
            .Keyword("tag", i => i.Tag)
            .FullText("text", i => i.Text),
        TypeInfo = ItemContext.Default.Item,
    };

    [Fact]
    public void GetStats_ReportsWalCheckpointAndCollectionCounts_IncludingUnopened()
    {
        string path = Path.Combine(_root, "stats.faro");
        using (FaroDb db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Item> col = db.GetOrCreateCollection<string, Item>("items", Options());
            col.Upsert("a", [1, 0, 0, 0], new Item("t1", "hello world"));
            col.Upsert("b", [0, 1, 0, 0], new Item("t1", "hello faro"));
            col.Upsert("c", [0, 0, 1, 0], new Item("t2", "vector database"));
            Assert.True(col.Delete("b"));

            FaroDbStats beforeCheckpoint = db.GetStats();
            Assert.False(beforeCheckpoint.IsInMemory);
            Assert.False(beforeCheckpoint.IsEncrypted);
            Assert.Equal(0UL, beforeCheckpoint.Generation);
            Assert.Equal(0L, beforeCheckpoint.CheckpointBytes);
            Assert.True(beforeCheckpoint.WalBytes > 0);
            Assert.Equal(5L, beforeCheckpoint.WalRecordsSinceCheckpoint); // create + 3 upserts + 1 delete

            CollectionStats cStats = Assert.Single(beforeCheckpoint.Collections);
            Assert.Equal("items", cStats.Name);
            Assert.Equal(4, cStats.Dimensions);
            Assert.Equal(Distance.Cosine, cStats.Distance);
            Assert.Equal(2, cStats.LiveCount);
            Assert.Equal(3, cStats.TotalSlotCount);
            Assert.Equal(1, cStats.TombstoneCount);
            Assert.True(cStats.IsOpen);
            Assert.True(cStats.VocabularyCount > 0);

            db.Checkpoint();

            FaroDbStats afterCheckpoint = db.GetStats();
            Assert.Equal(1UL, afterCheckpoint.Generation);
            Assert.True(afterCheckpoint.CheckpointBytes > 0);
            Assert.Equal(0L, afterCheckpoint.WalRecordsSinceCheckpoint);
        }

        using (FaroDb reopened = FaroDb.Open(path))
        {
            FaroDbStats unopened = reopened.GetStats();
            CollectionStats cStats = Assert.Single(unopened.Collections);
            Assert.Equal("items", cStats.Name);
            Assert.Equal(2, cStats.LiveCount);
            Assert.Equal(1, cStats.TombstoneCount);
            Assert.False(cStats.IsOpen);
            Assert.Null(cStats.VocabularyCount);
        }
    }

    [Fact]
    public void AutoCheckpointRecords_TriggersAutomaticallyOnWritesAndBatch()
    {
        string path = Path.Combine(_root, "autockpt-records.faro");
        using (FaroDb db = FaroDb.Open(path, new FaroOptions { AutoCheckpointRecords = 5 }))
        {
            FaroDbCollection<string, Item> col = db.GetOrCreateCollection<string, Item>("items", Options());
            // 1 create + 4 upserts = 5 WAL records -> triggers checkpoint #1.
            for (int i = 0; i < 4; i++)
            {
                col.Upsert($"k{i}", [1, i * 0.1f, 0, 0], new Item("a", $"doc {i}"));
            }

            FaroDbStats stats1 = db.GetStats();
            Assert.Equal(1UL, stats1.Generation);
            Assert.Equal(0L, stats1.WalRecordsSinceCheckpoint);
            Assert.True(stats1.CheckpointBytes > 0);

            // UpsertBatch of 6 items should complete cleanly and checkpoint once at the end.
            col.UpsertBatch(Enumerable.Range(10, 6).Select(i => ($"k{i}", new[] { 0f, 1f, i * 0.1f, 0f }, new Item("b", $"batch {i}"))));

            FaroDbStats stats2 = db.GetStats();
            Assert.Equal(2UL, stats2.Generation);
            Assert.Equal(0L, stats2.WalRecordsSinceCheckpoint);
        }

        using (FaroDb reopened = FaroDb.Open(path))
        {
            FaroDbCollection<string, Item> col = reopened.GetOrCreateCollection<string, Item>("items", Options());
            Assert.Equal(10, col.Count);
        }
    }

    [Fact]
    public void AutoCheckpointWalBytes_TriggersAutomaticallyWhenWalGrows()
    {
        string path = Path.Combine(_root, "autockpt-bytes.faro");
        using (FaroDb db = FaroDb.Open(path, new FaroOptions { AutoCheckpointWalBytes = 512 }))
        {
            FaroDbCollection<string, Item> col = db.GetOrCreateCollection<string, Item>("items", Options());
            for (int i = 0; i < 15; i++)
            {
                col.Upsert($"k{i}", [1, i * 0.05f, 0, 0], new Item("tag", $"document payload {i}"));
            }

            FaroDbStats stats = db.GetStats();
            Assert.True(stats.Generation >= 1UL, "expected at least one automatic checkpoint");
            Assert.True(stats.CheckpointBytes > 0);
        }

        using (FaroDb reopened = FaroDb.Open(path))
        {
            FaroDbCollection<string, Item> col = reopened.GetOrCreateCollection<string, Item>("items", Options());
            Assert.Equal(15, col.Count);
        }
    }

    [Fact]
    public void AutoCheckpoint_RejectsNonPositiveThresholds()
    {
        string path = Path.Combine(_root, "invalid.faro");
        Assert.Throws<ArgumentOutOfRangeException>(() => FaroDb.Open(path, new FaroOptions { AutoCheckpointRecords = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => FaroDb.Open(path, new FaroOptions { AutoCheckpointRecords = -5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => FaroDb.Open(path, new FaroOptions { AutoCheckpointWalBytes = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => FaroDb.Open(path, new FaroOptions { AutoCheckpointWalBytes = -1 }));
    }

    [Fact]
    public async Task BackupTo_CreatesConsistentOnlineCopy_ForFileBackedInMemoryAndEncrypted()
    {
        string livePath = Path.Combine(_root, "live.faro");
        string backupPath = Path.Combine(_root, "backups", "copy.faro");
        string encryptedBackupPath = Path.Combine(_root, "backups", "copy-enc.faro");
        string memoryBackupPath = Path.Combine(_root, "backups", "from-mem.faro");

        byte[] keyBytes = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        using FaroEncryption key = FaroEncryption.FromKey(keyBytes);

        // 1. Live file-backed DB with uncheckpointed WAL records.
        using (FaroDb db = FaroDb.Open(livePath))
        {
            FaroDbCollection<string, Item> col = db.GetOrCreateCollection<string, Item>("items", Options());
            col.Upsert("one", [1, 0, 0, 0], new Item("alpha", "ação rápida"));
            col.Upsert("two", [0, 1, 0, 0], new Item("beta", "busca vetorial"));

            // Self-overwrite must be rejected.
            Assert.Throws<ArgumentException>(() => db.BackupTo(livePath));

            // Plaintext online backup while WAL is still dirty.
            db.BackupTo(backupPath);
            // Encrypted backup from a plaintext database.
            await db.BackupToAsync(encryptedBackupPath, key, TestContext.Current.CancellationToken);

            // Live DB remains unaffected and usable.
            Assert.Equal(0UL, db.GetStats().Generation);
            Assert.Equal(2, col.Count);
        }

        using (FaroDb restored = FaroDb.Open(backupPath))
        {
            FaroDbCollection<string, Item> col = restored.GetOrCreateCollection<string, Item>("items", Options());
            Assert.Equal(2, col.Count);
            Assert.Equal("one", col.Search([1, 0, 0, 0], 1, Filter.Eq("tag", "alpha"))[0].Key);
            Assert.Equal("one", col.HybridSearch([1, 0, 0, 0], "acao", 1)[0].Key);
        }

        // Encrypted backup requires the key and opens cleanly with it.
        Assert.Throws<FaroEncryptionException>(() => FaroDb.Open(encryptedBackupPath).Dispose());
        using (FaroDb restoredEnc = FaroDb.Open(encryptedBackupPath, new FaroOptions { Encryption = key }))
        {
            Assert.True(restoredEnc.IsEncrypted);
            FaroDbCollection<string, Item> col = restoredEnc.GetOrCreateCollection<string, Item>("items", Options());
            Assert.Equal(2, col.Count);
        }

        // 2. InMemory database can be exported to disk via BackupTo.
        using (FaroDb mem = FaroDb.InMemory())
        {
            FaroDbCollection<string, Item> col = mem.GetOrCreateCollection<string, Item>("items", Options());
            col.Upsert("m1", [0, 0, 1, 0], new Item("mem", "in memory record"));
            mem.BackupTo(memoryBackupPath);
        }

        using (FaroDb fromMem = FaroDb.Open(memoryBackupPath))
        {
            FaroDbCollection<string, Item> col = fromMem.GetOrCreateCollection<string, Item>("items", Options());
            Assert.Equal(1, col.Count);
            Assert.True(col.TryGet("m1", out Item? item));
            Assert.Equal("in memory record", item!.Text);
        }
    }
}
