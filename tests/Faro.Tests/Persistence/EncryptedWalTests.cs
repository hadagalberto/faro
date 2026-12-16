using System.Buffers.Binary;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Encrypted write-ahead log (docs/design/encryption-at-rest.md): version-3 header, sealed frames
/// that hide the record type, the same torn-tail recovery as a plaintext log, authentication of
/// CRC-valid edits and moved frames, and typed key errors. Frame positions come from the
/// documented layout, not from the code under test. Keys are synthetic test patterns.
/// </summary>
public class EncryptedWalTests : PersistenceTestBase
{
    private const int HeaderSize = 80;
    private const int FrameHeaderSize = 9;
    private const string SentinelTenant = "tenant-sentinel-wal-3c81";
    private const string SentinelTerm = "zqxwwalsentinelterm";

    private static readonly byte[] TestKey = Enumerable.Range(0, 32).Select(i => (byte)(0x40 + i)).ToArray();
    private static readonly byte[] OtherTestKey = Enumerable.Range(0, 32).Select(i => (byte)(0xE0 - i)).ToArray();

    private static readonly float[] SentinelVector =
        Enumerable.Range(0, 16).Select(i => 7373.625f + i).ToArray();

    [Fact]
    public void WalOnlyDatabase_HoldsNoPlaintext_AndReopens()
    {
        string path = WriteRecords();
        byte[] wal = File.ReadAllBytes(path + WalFile.Suffix);
        Assert.False(File.Exists(path), "no checkpoint was written");
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(wal.AsSpan(8, 4)));
        long[] ends = FrameEnds(wal);
        Assert.Equal(12, ends.Length);
        long start = HeaderSize;
        foreach (long end in ends)
        {
            Assert.Equal(WalFile.SealedRecordType, wal[start + 8]);
            start = end;
        }

        AssertNoSentinelInAnyFile();

        using FaroDb db = Open(path, TestKey);
        Assert.False(db.RecoveryReport.HasIssues);
        FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
        Assert.Equal(9, docs.Count);
        Assert.False(docs.ContainsKey(4));
        Assert.True(docs.TryGet(7, out Doc? sentinel));
        Assert.Equal(SentinelTenant, sentinel!.Tenant);
        Assert.Equal(7, docs.Search(SentinelVector, 1)[0].Key);
    }

    [Fact]
    public void AppendsAfterReopen_StayEncrypted_AndCheckpointStartsANewSalt()
    {
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] salt = File.ReadAllBytes(walPath).AsSpan(28, 32).ToArray();
        using (FaroDb db = Open(path, TestKey))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            docs.Upsert(20, OneHot(5), MakeDoc(20));
        }

        byte[] wal = File.ReadAllBytes(walPath);
        Assert.Equal(salt, wal.AsSpan(28, 32).ToArray());
        Assert.Equal(13, FrameEnds(wal).Length);

        using (FaroDb db = Open(path, TestKey))
        {
            Assert.Equal(10, db.GetOrCreateCollection("docs", Options()).Count);
            db.Checkpoint();
        }

        wal = File.ReadAllBytes(walPath);
        Assert.Equal(HeaderSize, wal.Length);
        Assert.NotEqual(salt, wal.AsSpan(28, 32).ToArray());
        Assert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(wal.AsSpan(16, 8)));
        AssertNoSentinelInAnyFile();
    }

    [Fact]
    public void WrongMissingOrUnexpectedKey_OnTheLog_FailsWithATypedError()
    {
        string path = WriteRecords();
        byte[] wal = File.ReadAllBytes(path + WalFile.Suffix);
        Assert.Equal(FaroEncryptionError.WrongKey, OpenError(path, OtherTestKey));
        Assert.Equal(FaroEncryptionError.KeyRequired, OpenError(path, null));
        Assert.Equal(wal, File.ReadAllBytes(path + WalFile.Suffix));
        Assert.Equal(FaroEncryptionError.KeyRequired,
            Assert.Throws<FaroEncryptionException>(() => FaroDb.OpenWithRecovery(path, null, out _)).Error);

        string plain = DbPath("plain.faro");
        using (FaroDb db = FaroDb.Open(plain))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(1, OneHot(1), MakeDoc(1));
        }

        Assert.Equal(FaroEncryptionError.NotEncrypted, OpenError(plain, TestKey));
    }

    [Fact]
    public void PlaintextLogNextToAnEncryptedCheckpoint_IsRejected()
    {
        string path = WriteRecords();
        using (FaroDb db = Open(path, TestKey))
        {
            db.Checkpoint();
        }

        File.WriteAllBytes(path + WalFile.Suffix, WalFile.BuildHeader(1));
        Assert.Equal(FaroEncryptionError.NotEncrypted, OpenError(path, TestKey));
    }

    [Fact]
    public void TruncationAtAnyOffset_RecoversTheCommittedPrefix()
    {
        string source = WriteRecords();
        byte[] wal = File.ReadAllBytes(source + WalFile.Suffix);
        long[] ends = FrameEnds(wal);

        var offsets = new List<int> { 0, 8, 12, 16, 40, 79, HeaderSize, HeaderSize + 1, HeaderSize + 8, wal.Length - 1 };
        foreach (long end in ends)
        {
            offsets.Add(checked((int)end));
            offsets.Add(checked((int)end) - 1);
            offsets.Add(checked((int)end) - FileCipher.TagSize);
        }

        var random = new Random(0xC0DE);
        for (int i = 0; i < 24 * FuzzSettings.Multiplier; i++)
        {
            offsets.Add(random.Next(0, wal.Length + 1));
        }

        for (int caseNumber = 0; caseNumber < offsets.Count; caseNumber++)
        {
            int offset = offsets[caseNumber];
            string directory = System.IO.Path.Combine(Root, $"cut-{caseNumber:D3}");
            Directory.CreateDirectory(directory);
            string path = System.IO.Path.Combine(directory, "db.faro");
            File.WriteAllBytes(path + WalFile.Suffix, wal.AsSpan(0, offset).ToArray());

            int complete = ends.Count(end => end <= offset);
            using FaroDb db = Open(path, TestKey);
            Assert.False(db.RecoveryReport.HasCorruption, $"offset {offset}: {db.RecoveryReport}");
            bool torn = offset > 0 && !ends.Contains((long)offset) && offset != HeaderSize;
            Assert.Equal(torn, db.RecoveryReport.Issues.Any(issue => issue.Kind == RecoveryIssueKind.TornTail));

            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            HashSet<int> expected = ExpectedKeys(complete);
            Assert.Equal(expected.Count, docs.Count);
            foreach (int key in expected)
            {
                Assert.True(docs.TryGet(key, out Doc? doc), $"offset {offset}: key {key} lost");
                Assert.Equal(MakeDoc(key).Year, doc!.Year);
            }

            // The recovered log takes new records behind the kept prefix.
            docs.Upsert(50, OneHot(2), MakeDoc(50));
        }
    }

    [Fact]
    public void GarbageAfterTheLastFrame_IsATornTail()
    {
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        var garbage = new byte[300];
        new Random(7).NextBytes(garbage);
        File.WriteAllBytes(walPath, wal.Concat(garbage).ToArray());

        using FaroDb db = Open(path, TestKey);
        CorruptionIssue issue = Assert.Single(db.RecoveryReport.Issues);
        Assert.Equal(RecoveryIssueKind.TornTail, issue.Kind);
        Assert.Equal(9, db.GetOrCreateCollection("docs", Options()).Count);
        Assert.Equal(wal.Length, new FileInfo(walPath).Length);
    }

    [Fact]
    public void CrcValidEditOfAFrame_FailsAuthentication_StrictAndSalvage()
    {
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        long[] ends = FrameEnds(wal);
        int frameStart = checked((int)ends[2]); // frame 3: the upsert of key 2
        wal[frameStart + FrameHeaderSize + FileCipher.NonceSize + 4] ^= 0x01;
        Recrc(wal, frameStart);
        File.WriteAllBytes(walPath, wal);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
        Assert.Equal(wal, File.ReadAllBytes(walPath));

        using FaroEncryption encryption = FaroEncryption.FromKey(TestKey);
        using FaroDb salvaged = FaroDb.OpenWithRecovery(path, new FaroOptions { Encryption = encryption }, out CorruptionReport report);
        Assert.True(report.HasCorruption);
        FaroDbCollection<Doc> docs = salvaged.GetOrCreateCollection("docs", Options());
        Assert.Equal(2, docs.Count);
        Assert.True(File.Exists(walPath + ".corrupt"));
        AssertNoSentinelInAnyFile();
    }

    [Fact]
    public void FrameCopiedToAnotherOffset_FailsAuthentication()
    {
        // A replayed frame: byte-for-byte copy of the first upsert appended at the end. Its CRC is
        // valid, but the frame is bound to the offset it was written at.
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        long[] ends = FrameEnds(wal);
        byte[] copy = wal.AsSpan(checked((int)ends[0]), checked((int)(ends[1] - ends[0]))).ToArray();
        File.WriteAllBytes(walPath, wal.Concat(copy).ToArray());

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameFromAnotherLogInstance_FailsAuthentication()
    {
        // Each log instance has its own salt and key: a frame lifted from an older copy of the
        // log, written at the same offset, does not decrypt in the new one.
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] old = File.ReadAllBytes(walPath);
        using (FaroDb db = Open(path, TestKey))
        {
            db.Checkpoint();
            db.GetOrCreateCollection("docs", Options()).Upsert(30, OneHot(3), MakeDoc(30));
        }

        byte[] current = File.ReadAllBytes(walPath);
        long[] oldEnds = FrameEnds(old);
        byte[] frame = old.AsSpan(checked((int)oldEnds[0]), checked((int)(oldEnds[1] - oldEnds[0]))).ToArray();
        byte[] forged = current.AsSpan(0, HeaderSize).ToArray().Concat(frame).ToArray();
        File.WriteAllBytes(walPath, forged);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("failed authentication", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StaleEncryptedLog_IsIgnoredAndOverwritten()
    {
        // The state a crash between installing a checkpoint and resetting the log leaves behind.
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] stale = File.ReadAllBytes(walPath);
        using (FaroDb db = Open(path, TestKey))
        {
            db.Checkpoint();
        }

        File.WriteAllBytes(walPath, stale);
        using (FaroDb db = Open(path, TestKey))
        {
            Assert.Contains(db.RecoveryReport.Issues, issue => issue.Kind == RecoveryIssueKind.StaleLog);
            Assert.False(db.RecoveryReport.HasCorruption);
            Assert.Equal(9, db.GetOrCreateCollection("docs", Options()).Count);
        }

        byte[] wal = File.ReadAllBytes(walPath);
        Assert.Equal(HeaderSize, wal.Length);
        Assert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(wal.AsSpan(16, 8)));
    }

    [Fact]
    public void DamagedEncryptedLogHeader_IsCorruption()
    {
        string path = WriteRecords();
        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        wal[40] ^= 0x02; // inside the salt
        File.WriteAllBytes(walPath, wal);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() => Open(path, TestKey).Dispose());
        Assert.Contains("WAL header is invalid", error.Message, StringComparison.Ordinal);
        Assert.Equal(wal, File.ReadAllBytes(walPath));
    }

    [Fact]
    public void CrashDuringSingleUpserts_EncryptedLogKeepsEveryAcknowledgedRecord()
    {
        const int Count = 300;
        string path = DbPath("crash.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(
            path, ((int)Durability.Batched).ToString(), Count.ToString(), "single", "encrypted");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("faro-crash-probe", output);

        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(path + WalFile.Suffix).AsSpan(8, 4)));
        using FaroDb db = Open(path, CrashWorkerKey());
        FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options());
        Assert.Equal(Count, loaded.Count);
    }

    /// <summary>The worker's synthetic key, as documented in tests/Faro.CrashWorker/Program.cs.</summary>
    private static byte[] CrashWorkerKey() => Enumerable.Range(0, 32).Select(i => (byte)(0x5A ^ i)).ToArray();

    /// <summary>
    /// One create, ten upserts (key 7 carries the sentinels) and a delete of key 4: twelve frames,
    /// written without a checkpoint.
    /// </summary>
    private string WriteRecords()
    {
        string path = DbPath();
        using FaroDb db = Open(path, TestKey);
        FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
        for (int i = 0; i < 10; i++)
        {
            if (i == 7)
            {
                Doc sentinel = MakeDoc(7);
                sentinel.Tenant = SentinelTenant;
                sentinel.Text = "registro " + SentinelTerm;
                docs.Upsert(7, SentinelVector, sentinel);
            }
            else
            {
                docs.Upsert(i, OneHot(i), MakeDoc(i));
            }
        }

        Assert.True(docs.Delete(4));
        return path;
    }

    /// <summary>Keys alive after the first <paramref name="frames"/> frames of <see cref="WriteRecords"/>.</summary>
    private static HashSet<int> ExpectedKeys(int frames)
    {
        var keys = new HashSet<int>();
        for (int i = 0; i < 10 && i + 2 <= frames; i++)
        {
            keys.Add(i);
        }

        if (frames >= 12)
        {
            keys.Remove(4);
        }

        return keys;
    }

    /// <summary>Frame end offsets from the documented layout: 80-byte header, then 9-byte frame headers.</summary>
    private static long[] FrameEnds(byte[] wal)
    {
        var ends = new List<long>();
        long offset = HeaderSize;
        while (offset + FrameHeaderSize <= wal.Length)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(wal.AsSpan(checked((int)offset), 4));
            offset += FrameHeaderSize + length;
            ends.Add(offset);
        }

        Assert.Equal(wal.Length, offset);
        return ends.ToArray();
    }

    private static void Recrc(byte[] wal, int frameStart)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(wal.AsSpan(frameStart, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(
            wal.AsSpan(frameStart + 4, 4), Crc32C.Compute(wal.AsSpan(frameStart + 8, length + 1)));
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
            RawFileScan.Bytes(SentinelTenant),
            RawFileScan.Bytes(SentinelTerm),
            RawFileScan.Bytes("acme"),
            RawFileScan.Bytes("cachorro"),
        })
        {
            Assert.Empty(RawFileScan.FilesContaining(Root, pattern));
        }
    }
}
