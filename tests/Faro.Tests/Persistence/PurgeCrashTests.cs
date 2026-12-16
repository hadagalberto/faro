using System.Globalization;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// A real process crash at each step of <see cref="FaroDb.Purge"/> (docs/design/secure-delete.md):
/// the child process checkpoints a sentinel record, deletes it, and dies with
/// <see cref="Environment.FailFast(string)"/> inside the purge. Reopening must yield the committed
/// live records, never the deleted one, and must finish erasing what the purge left behind.
/// </summary>
public class PurgeCrashTests : PersistenceTestBase
{
    // Mirrors WorkerOptions in tests/Faro.CrashWorker/Program.cs.
    private const string SentinelKey = "worker-key-sentinel-9e4d";
    private const string SentinelTenant = "worker-tenant-sentinel-0b6f";

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 31337.5f + i).ToArray();

    [Theory]
    [InlineData(0, new[] { "child.faro.purge", "child.faro.wal" })] // new checkpoint installed, nothing erased yet
    [InlineData(1, new[] { "child.faro.wal" })]                     // replaced checkpoint zeroed, not deleted
    [InlineData(2, new string[0])]                                  // WAL zeroed, not reset
    public void CrashInsidePurge_InChildProcess_ReopensWithoutTheDeletedRecord(int stage, string[] holdingSentinel)
    {
        string path = DbPath("child.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(
            path, ((int)Durability.Always).ToString(CultureInfo.InvariantCulture),
            stage.ToString(CultureInfo.InvariantCulture), "purge-crash");
        Assert.NotEqual(0, exitCode);
        Assert.Contains($"faro-crash-purge-stage-{stage}", output);
        Assert.Equal(holdingSentinel, RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelTenant)));

        using (var db = FaroDb.Open(path))
        {
            // The log still carries the generation of the checkpoint the purge replaced.
            Assert.Equal(RecoveryIssueKind.StaleLog, Assert.Single(db.RecoveryReport.Issues).Kind);
            FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.Equal(8, docs.Count);
            Assert.False(docs.ContainsKey(SentinelKey));
            for (int i = 0; i < 8; i++)
            {
                Assert.Equal($"live-{i}", Assert.Single(docs.Search(OneHot(i), 1)).Key);
            }
        }

        Assert.False(File.Exists(path + Checkpoint.ReplacedSuffix));
        Assert.Equal(WalFile.HeaderSize, new FileInfo(path + WalFile.Suffix).Length);
        foreach (byte[] pattern in new[]
        {
            RawFileScan.Bytes(SentinelKey), RawFileScan.Bytes(SentinelTenant), RawFileScan.Bytes(SentinelVector),
        })
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }
}
