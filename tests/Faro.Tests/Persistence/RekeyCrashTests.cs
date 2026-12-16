using System.Globalization;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// A real process crash at each step of <see cref="FaroDb.Rekey"/> while a plaintext database is
/// being encrypted (docs/design/encryption-at-rest.md, "Key change"). Once the new checkpoint is
/// installed, the database opens with the new key, keeps every committed record, recognises the
/// plaintext log as stale, and the open finishes erasing every plaintext copy.
/// </summary>
public class RekeyCrashTests : PersistenceTestBase
{
    // Mirrors WorkerOptions in tests/Faro.CrashWorker/Program.cs.
    private const string SentinelKey = "worker-key-sentinel-9e4d";
    private const string SentinelTenant = "worker-tenant-sentinel-0b6f";

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 31337.5f + i).ToArray();

    [Theory]
    [InlineData(0, new[] { "child.faro.purge", "child.faro.wal" })] // new checkpoint installed, nothing erased yet
    [InlineData(1, new[] { "child.faro.wal" })]                     // replaced checkpoint zeroed, not deleted
    [InlineData(2, new string[0])]                                  // WAL zeroed, not restarted
    public void CrashInsideRekey_InChildProcess_OpensWithTheNewKeyAndNoPlaintext(int stage, string[] holdingSentinel)
    {
        string path = DbPath("child.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(
            path, ((int)Durability.Always).ToString(CultureInfo.InvariantCulture),
            stage.ToString(CultureInfo.InvariantCulture), "rekey-crash");
        Assert.NotEqual(0, exitCode);
        Assert.Contains($"faro-crash-rekey-stage-{stage}", output);
        Assert.Equal(holdingSentinel, RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelTenant)));

        // The checkpoint is already under the new key, so opening without a key is refused. (That
        // open may already erase the replaced checkpoint, which needs no key.)
        Assert.Equal(FaroEncryptionError.KeyRequired,
            Assert.Throws<FaroEncryptionException>(() => FaroDb.Open(path).Dispose()).Error);
        Assert.DoesNotContain("child.faro", RawFileScan.FilesContaining(Root, RawFileScan.Bytes(SentinelTenant)));

        using (var key = FaroEncryption.FromKey(WorkerKey()))
        using (var db = FaroDb.Open(path, new FaroOptions { Encryption = key }))
        {
            // The log still carries the generation (and the plaintext) of the replaced checkpoint.
            Assert.Equal(RecoveryIssueKind.StaleLog, Assert.Single(db.RecoveryReport.Issues).Kind);
            FaroDbCollection<string, Doc> docs = db.GetOrCreateCollection<string, Doc>("docs", Options());
            Assert.Equal(10, docs.Count);
            Assert.True(docs.ContainsKey(SentinelKey));
            Assert.True(docs.TryGet("wal-only", out Doc? walOnly));
            Assert.Equal(SentinelTenant, walOnly!.Tenant);
            Assert.Equal(SentinelKey, docs.Search(SentinelVector, 1)[0].Key);
        }

        Assert.False(File.Exists(path + Checkpoint.ReplacedSuffix));
        Assert.Equal(WalFile.EncryptedHeaderSize, new FileInfo(path + WalFile.Suffix).Length);
        foreach (byte[] pattern in new[]
        {
            RawFileScan.Bytes(SentinelKey), RawFileScan.Bytes(SentinelTenant), RawFileScan.Bytes(SentinelVector),
            RawFileScan.Bytes("live-3"), RawFileScan.Bytes("wal-only"), WorkerKey(),
        })
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }

    /// <summary>The worker's synthetic key, as documented in tests/Faro.CrashWorker/Program.cs.</summary>
    private static byte[] WorkerKey() => Enumerable.Range(0, 32).Select(i => (byte)(0x5A ^ i)).ToArray();
}
