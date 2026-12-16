using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// <see cref="FaroDb.Purge"/> (docs/design/secure-delete.md): erased records leave every file,
/// and the WAL frames that held them are overwritten with zeros before the log is truncated.
/// The block-level overwrite is observed through a test hook that reads the log just before it
/// is released. Hooks receive the database path, so other tests' databases are ignored.
/// </summary>
public class PurgeTests : PersistenceTestBase
{
    private const string SentinelKey = "purge-key-sentinel-31f0";
    private const string SentinelTenant = "purge-tenant-sentinel-a7c4";

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => -7777.375f - i).ToArray();

    [Theory]
    [InlineData(Durability.Always)]
    [InlineData(Durability.Batched)]
    [InlineData(Durability.None)]
    public void Purge_OverwritesTheLogWithZerosBeforeReleasingIt(Durability durability)
    {
        string path = DbPath();
        string walPath = path + WalFile.Suffix;
        byte[]? overwritten = null;
        FaroDb.TestHooks.AfterWalOverwrite = p =>
        {
            if (p == path)
            {
                overwritten = RawFileScan.ReadShared(walPath);
            }
        };

        try
        {
            using (var db = FaroDb.Open(path, new FaroOptions { Durability = durability }))
            {
                FaroDbCollection<string, Doc> docs = Populate(db);
                db.Flush();
                if (durability != Durability.None)
                {
                    AssertSentinelIn("db.faro.wal");
                }

                Assert.True(docs.Delete(SentinelKey));
                db.Purge();

                Assert.NotNull(overwritten);
                Assert.True(overwritten!.Length > WalFile.HeaderSize, "the log held records before the purge");
                Assert.Equal(WalFile.BuildHeader(0), overwritten.AsSpan(0, WalFile.HeaderSize).ToArray());
                Assert.True(overwritten.AsSpan(WalFile.HeaderSize).IndexOfAnyExcept((byte)0) < 0, "every record byte is zero");
                Assert.Equal(WalFile.HeaderSize, new FileInfo(walPath).Length);
                AssertNoSentinel();
                Assert.Equal(8, docs.Count);
            }

            AssertNoSentinel();
            using var reopened = FaroDb.Open(path);
            Assert.False(reopened.RecoveryReport.HasIssues);
            AssertLive(reopened.GetOrCreateCollection<string, Doc>("docs", Options()));
        }
        finally
        {
            FaroDb.TestHooks.AfterWalOverwrite = null;
        }
    }

    [Fact]
    public void Purge_AfterAnEarlierCheckpoint_ErasesFromCheckpointAndLog()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            db.Checkpoint();
            docs.Upsert("live-after", OneHot(12), MakeDoc(12));
            Assert.True(docs.Delete(SentinelKey));
            AssertSentinelIn("db.faro");

            db.Purge();
            AssertNoSentinel();
            Assert.True(docs.ContainsKey("live-after"));
        }

        using var reopened = FaroDb.Open(path);
        FaroDbCollection<string, Doc> loaded = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
        AssertLive(loaded);
        Assert.Equal("live-after", Assert.Single(loaded.Search(OneHot(12), 1)).Key);
        AssertNoSentinel();
    }

    [Fact]
    public void Purge_CrashAfterTheLogOverwrite_ReopensWithLiveRecordsAndWithoutTheErasedOnes()
    {
        string path = DbPath();
        FaroDb.TestHooks.AfterWalOverwrite = p =>
        {
            if (p == path)
            {
                throw new IOException("simulated crash after the WAL overwrite");
            }
        };

        try
        {
            using (var db = FaroDb.Open(path))
            {
                FaroDbCollection<string, Doc> docs = Populate(db);
                Assert.True(docs.Delete(SentinelKey));
                Assert.Throws<IOException>(db.Purge);
            }
        }
        finally
        {
            FaroDb.TestHooks.AfterWalOverwrite = null;
        }

        // The log kept its old header and zeroed records; its generation predates the installed
        // checkpoint, so the open ignores it as stale.
        AssertNoSentinel();
        using (var reopened = FaroDb.Open(path))
        {
            CorruptionIssue issue = Assert.Single(reopened.RecoveryReport.Issues);
            Assert.Equal(RecoveryIssueKind.StaleLog, issue.Kind);
            FaroDbCollection<string, Doc> docs = reopened.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.False(docs.ContainsKey(SentinelKey));
            AssertLive(docs);
        }

        AssertNoSentinel();
    }

    [Fact]
    public async Task PurgeAsync_ErasesDeletedRecords()
    {
        string path = DbPath();
        await using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<string, Doc> docs = Populate(db);
            Assert.True(docs.Delete(SentinelKey));
            await db.PurgeAsync(TestContext.Current.CancellationToken);
            AssertNoSentinel();
        }

        using var reopened = FaroDb.Open(path);
        AssertLive(reopened.GetOrCreateCollection<string, Doc>("docs", Options()));
    }

    [Fact]
    public void Purge_InMemory_ReturnsWithoutFiles()
    {
        using var db = FaroDb.InMemory();
        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
        docs.Upsert(SentinelKey, SentinelVector, MakeDoc(1));
        Assert.True(docs.Delete(SentinelKey));
        db.Purge();
        Assert.Equal(0, docs.Count);
    }

    [Fact]
    public void Purge_AfterDispose_Throws()
    {
        var db = FaroDb.Open(DbPath());
        db.Dispose();
        Assert.Throws<ObjectDisposedException>(db.Purge);
    }

    private static FaroDbCollection<string, Doc> Populate(FaroDb db)
    {
        FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
        for (int i = 0; i < 8; i++)
        {
            docs.Upsert($"live-{i}", OneHot(i), MakeDoc(i));
        }

        Doc sentinel = MakeDoc(5);
        sentinel.Tenant = SentinelTenant;
        docs.Upsert(SentinelKey, SentinelVector, sentinel);
        return docs;
    }

    private static void AssertLive(FaroDbCollection<string, Doc> docs)
    {
        Assert.False(docs.ContainsKey(SentinelKey));
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal($"live-{i}", Assert.Single(docs.Search(OneHot(i), 1)).Key);
        }
    }

    private void AssertSentinelIn(string file)
    {
        foreach (byte[] pattern in Patterns())
        {
            Assert.Contains(file, RawFileScan.FilesContaining(Root, pattern));
        }
    }

    private void AssertNoSentinel()
    {
        foreach (byte[] pattern in Patterns())
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }

    private static IEnumerable<byte[]> Patterns()
    {
        yield return RawFileScan.Bytes(SentinelVector);
        yield return RawFileScan.Bytes(SentinelKey);
        yield return RawFileScan.Bytes(SentinelTenant);
    }
}
