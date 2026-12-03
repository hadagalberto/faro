using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Improvement item 4: <see cref="FaroDb.Checkpoint"/> renames the new checkpoint into place and
/// only then resets the WAL. A crash between the two used to replay the whole old log on top of a
/// checkpoint that already contained it; collection drop + re-create then made the database
/// impossible to open ("collection 'x' already exists"). The crash window is simulated by putting
/// a copy of the pre-checkpoint log back, and also exercised for real in a child process.
/// Expected state always comes from the operations the test performed.
/// </summary>
public class CheckpointCrashWindowTests : PersistenceTestBase
{
    [Fact]
    public void StaleWalAfterCheckpoint_IsIgnored()
    {
        string path = DbPath();
        string walPath = path + WalFile.Suffix;
        using (var db = FaroDb.Open(path, new FaroOptions { Durability = Durability.Always }))
        {
            FaroDbCollection<Doc> first = db.GetOrCreateCollection("x", Options());
            first.Upsert(1, OneHot(1), MakeDoc(1));
            first.Upsert(2, OneHot(2), MakeDoc(2));
            Assert.True(db.DeleteCollection("x"));
            db.GetOrCreateCollection("x", Options()).Upsert(1, OneHot(11), MakeDoc(11));
            db.Flush();
            File.Copy(walPath, walPath + "copy");
            db.Checkpoint();
        }

        File.Copy(walPath + "copy", walPath, overwrite: true); // crash after rename, before WAL reset

        using (var reopened = FaroDb.Open(path))
        {
            AssertOnlyKeyOneWithYear(reopened, MakeDoc(11).Year);
            CorruptionIssue issue = Assert.Single(reopened.RecoveryReport.Issues);
            Assert.Equal(RecoveryIssueKind.StaleLog, issue.Kind);
            Assert.False(reopened.RecoveryReport.HasCorruption);
        }

        // The stale log was reset to the checkpoint's generation: a second open is clean and new
        // writes are replayed.
        using (var again = FaroDb.Open(path))
        {
            Assert.False(again.RecoveryReport.HasIssues);
            AssertOnlyKeyOneWithYear(again, MakeDoc(11).Year);
            again.GetOrCreateCollection("x", Options()).Upsert(3, OneHot(3), MakeDoc(3));
        }

        using var final = FaroDb.Open(path);
        Assert.Equal(2, final.GetOrCreateCollection("x", Options()).Count);
    }

    [Fact]
    public void StaleWalWithUpsertsAndDeletes_YieldsTheCleanState()
    {
        string path = DbPath();
        string walPath = path + WalFile.Suffix;
        var expected = new Dictionary<int, int>(); // key -> vector index
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            for (int key = 0; key < 12; key++)
            {
                docs.Upsert(key, OneHot(key), MakeDoc(key));
                expected[key] = key;
            }

            db.Checkpoint(); // generation 1
            foreach (int key in new[] { 3, 5, 7 })
            {
                Assert.True(docs.Delete(key));
                expected.Remove(key);
            }

            docs.Upsert(5, OneHot(15), MakeDoc(55));
            expected[5] = 15;
            db.Flush();
            File.Copy(walPath, walPath + "copy");
            db.Checkpoint(); // generation 2
        }

        File.Copy(walPath + "copy", walPath, overwrite: true);

        using var reopened = FaroDb.Open(path);
        Assert.Equal(RecoveryIssueKind.StaleLog, Assert.Single(reopened.RecoveryReport.Issues).Kind);
        FaroDbCollection<Doc> loaded = reopened.GetOrCreateCollection("docs", Options());
        Assert.Equal(expected.Keys.Order(), loaded.Keys.Order());
        foreach ((int key, int hot) in expected)
        {
            Assert.True(loaded.TryGet(key, out Doc? doc));
            Assert.Equal(key == 5 ? MakeDoc(55).Year : MakeDoc(key).Year, doc!.Year);
            SearchHit<int>[] hit = loaded.Search(OneHot(hot), 1, efSearch: 64);
            Assert.Equal(key, hit[0].Key);
        }
    }

    [Fact]
    public void CrashAfterCheckpointRename_InChildProcess_ReopensToTheCheckpointedState()
    {
        string path = DbPath("child.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(
            path, ((int)Durability.Always).ToString(), "0", "checkpoint-crash");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("faro-crash-after-checkpoint-rename", output);
        Assert.True(new FileInfo(path + WalFile.Suffix).Length > WalFile.HeaderSize,
            "the WAL must still hold the pre-checkpoint records (the crash precedes the reset)");

        using var db = FaroDb.Open(path);
        Assert.Equal(RecoveryIssueKind.StaleLog, Assert.Single(db.RecoveryReport.Issues).Kind);
        // Worker payload: Year = 2020 + i, so the re-created collection holds key 1 -> 2031.
        AssertOnlyKeyOneWithYear(db, 2031);
    }

    [Fact]
    public void OlderCheckpointWithNewerWal_IsCorruption()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            docs.Upsert(1, OneHot(1), MakeDoc(1));
            db.Checkpoint(); // generation 1
            File.Copy(path, path + ".gen1");
            docs.Upsert(2, OneHot(2), MakeDoc(2));
            db.Checkpoint(); // generation 2; the WAL now belongs to generation 2
            docs.Upsert(3, OneHot(3), MakeDoc(3));
        }

        // Restoring an old checkpoint next to a newer log would apply records to the wrong base.
        File.Copy(path + ".gen1", path, overwrite: true);
        byte[] wal = File.ReadAllBytes(path + WalFile.Suffix);
        Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Equal(wal, File.ReadAllBytes(path + WalFile.Suffix));

        using var salvaged = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report);
        Assert.True(report.HasCorruption);
        Assert.Equal(wal, File.ReadAllBytes(path + WalFile.Suffix + ".corrupt"));
        Assert.Equal([1], salvaged.GetOrCreateCollection("docs", Options()).Keys);
    }

    private static void AssertOnlyKeyOneWithYear(FaroDb db, int year)
    {
        FaroDbCollection<Doc> collection = db.GetOrCreateCollection("x", Options());
        Assert.Equal(1, collection.Count);
        Assert.True(collection.TryGet(1, out Doc? doc));
        Assert.Equal(year, doc!.Year);
        Assert.False(collection.ContainsKey(2));
    }
}
