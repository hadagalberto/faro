using System.Buffers.Binary;
using System.Diagnostics;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Batched durability used to leave records inside the 64 KB FileStream buffer; a FailFast crash
/// lost them. Also covers a corrupt WAL header wiping the whole log and structurally invalid
/// records being skipped instead of stopping replay at the last valid prefix.
/// </summary>
public class WalDurabilityTests : PersistenceTestBase
{
    [Fact]
    public void BatchedBatch_SurvivesFailFastCrash()
    {
        const int Count = 520;
        string path = DbPath("crash.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(path, ((int)Durability.Batched).ToString(), Count.ToString());
        Assert.NotEqual(0, exitCode); // FailFast must terminate the process abnormally
        // A startup failure also exits non-zero; require a WAL with real frames so that cannot pass.
        Assert.True(File.Exists(path + WalFile.Suffix) &&
                    new FileInfo(path + WalFile.Suffix).Length > WalFile.HeaderSize,
            "crash worker produced no WAL records: " + output);

        // Hand-derived: every record of a completed batch was fsynced before the crash.
        using var db = FaroDb.Open(path);
        FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options());
        Assert.Equal(Count, loaded.Count);
        for (int i = 0; i < Count; i++)
        {
            Assert.True(loaded.ContainsKey(i), $"key {i} lost across FailFast crash");
        }
    }

    [Fact]
    public void BatchedSingleUpserts_SurviveProcessKill()
    {
        // Improvement item 5: with the default Batched mode, single Upsert calls stayed in the
        // 64 KB FileStream buffer until the 256th append, so a crash lost up to 255 acknowledged
        // records (1000 = 3 x 256 + 232 here). Every returned Upsert must now be in the OS.
        const int Count = 1000;
        string path = DbPath("single.faro");
        (int exitCode, string output) = CrashWorkerProcess.Run(
            path, ((int)Durability.Batched).ToString(), Count.ToString(), "single");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("faro-crash-probe", output);

        using var db = FaroDb.Open(path);
        FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options());
        var missing = Enumerable.Range(0, Count).Where(key => !loaded.ContainsKey(key)).ToArray();
        Assert.True(missing.Length == 0, $"{missing.Length} acknowledged upserts lost, first {missing.FirstOrDefault()}");
        Assert.Equal(Count, loaded.Count);
    }

    [Fact]
    public async Task KillDuringSingleUpserts_EveryAcknowledgedKeySurvives()
    {
        // A plain kill (TerminateProcess / SIGKILL) in the middle of writes, repeated. The worker
        // prints each key after Upsert returns; every printed key must be there after reopen.
        // The nightly workflow raises the cycle count through FARO_CRASH_CYCLES.
        int cycles = int.TryParse(Environment.GetEnvironmentVariable("FARO_CRASH_CYCLES"), out int configured) ? configured : 3;
        string path = DbPath("kill.faro");
        int nextKey = 0;
        for (int cycle = 0; cycle < cycles; cycle++)
        {
            if (cycle > 0 && cycle % 50 == 0)
            {
                // Long nightly runs start a fresh database every 50 cycles so reopen time (and
                // the log) stays bounded; every cycle still kills a writer mid-stream.
                path = DbPath($"kill-{cycle}.faro");
                nextKey = 0;
            }

            int lastAcknowledged = nextKey - 1;
            int target = nextKey + 40 + (cycle * 37 % 60);
            using (Process child = Process.Start(CrashWorkerProcess.StartInfo(
                path, ((int)Durability.Batched).ToString(), nextKey.ToString(), "upsert-forever"))!)
            {
                using CancellationTokenSource deadline = CrashWorkerProcess.Deadline();
                Task<string> errors = CrashWorkerProcess.Capture(child.StandardError, deadline.Token);
                try
                {
                    string? line;
                    while ((line = await CrashWorkerProcess.ReadStatus(child.StandardOutput, deadline.Token)) is not null)
                    {
                        lastAcknowledged = int.Parse(line);
                        if (lastAcknowledged >= target)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    CrashWorkerProcess.KillIfRunning(child);
                }

                Assert.True(lastAcknowledged >= target, "worker exited before reaching the target: " + await errors);
            }

            using (var db = FaroDb.Open(path))
            {
                FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options());
                for (int key = 0; key <= lastAcknowledged; key++)
                {
                    Assert.True(loaded.ContainsKey(key), $"cycle {cycle}: acknowledged key {key} lost (last ack {lastAcknowledged})");
                }

                // Keys past the last acknowledgement may or may not have reached the log.
                nextKey = loaded.Keys.Max() + 1;
            }
        }
    }

    [Fact]
    public void MidLogBitFlip_WithValidRecordsAfter_ThrowsAndKeepsFile()
    {
        // Improvement item 3: a damaged frame followed by valid frames used to be treated as a
        // torn tail: the 40 later fsynced records were dropped and the file was truncated.
        string path = WriteFiftyRecords();
        string walPath = path + WalFile.Suffix;
        byte[] damaged = FlipInsideRecord(walPath, key: 10);

        Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Equal(damaged, File.ReadAllBytes(walPath));
        Assert.False(File.Exists(walPath + ".corrupt"));
    }

    [Fact]
    public void MidLogBitFlip_Salvage_ReportsAndPreservesCopy()
    {
        string path = WriteFiftyRecords();
        string walPath = path + WalFile.Suffix;
        byte[] damaged = FlipInsideRecord(walPath, key: 10);

        using (var db = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report))
        {
            CorruptionIssue issue = Assert.Single(report.Issues);
            Assert.Equal(RecoveryIssueKind.Corruption, issue.Kind);
            Assert.Equal(WalFrames(damaged)[11].Start, issue.Offset); // frame 0 is the create record
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            Assert.Equal(10, docs.Count);
            for (int key = 0; key < 10; key++)
            {
                Assert.True(docs.ContainsKey(key));
            }

            Assert.Equal(damaged, File.ReadAllBytes(walPath + ".corrupt"));
            docs.Upsert(100, OneHot(4), MakeDoc(100));
        }

        // The log was cut at the damage, so the record written after salvage is replayable.
        using var reopened = FaroDb.Open(path);
        FaroDbCollection<Doc> final = reopened.GetOrCreateCollection("docs", Options());
        Assert.Equal(11, final.Count);
        Assert.True(final.ContainsKey(100));
        Assert.False(reopened.RecoveryReport.HasIssues);
    }

    [Fact]
    public void ValidFrameBetweenDamageAndTornTailPreventsTruncation()
    {
        // docs/file-format.md: a valid frame anywhere after damage makes it mid-log damage.
        string path = WriteFiftyRecords();
        string walPath = path + WalFile.Suffix;
        byte[] damaged = FlipInsideRecord(walPath, key: 47);
        int lastStart = WalFrames(damaged)[^1].Start;
        byte[] torn = damaged[..(lastStart + 3)];
        File.WriteAllBytes(walPath, torn);

        Assert.Throws<FaroCorruptionException>(() => FaroDb.Open(path));
        Assert.Equal(torn, File.ReadAllBytes(walPath));
    }

    [Fact]
    public void CheckpointCanPersistAWalPrefixWithOutOfOrderInsertIds()
    {
        // SPEC §6: a completed parallel insert may reach the WAL while a lower-id writer is
        // still in progress. This fixture keeps only the create and the higher-id upsert.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            var docs = db.GetOrCreateCollection("docs", Options());
            docs.Upsert(7, OneHot(0), MakeDoc(7));
            docs.Upsert(8, OneHot(1), MakeDoc(8));
        }

        string walPath = path + ".wal";
        byte[] wal = File.ReadAllBytes(walPath);
        var frames = WalFrames(wal);
        using (FileStream file = File.Create(walPath))
        {
            file.Write(wal.AsSpan(0, frames[1].Start));
            file.Write(wal.AsSpan(frames[2].Start));
        }

        using (var replayed = FaroDb.Open(path))
        {
            Assert.Equal(8, Assert.Single(replayed.GetOrCreateCollection("docs", Options()).Keys));
            replayed.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        var loaded = reopened.GetOrCreateCollection("docs", Options());
        Assert.Equal(8, Assert.Single(loaded.Keys));
        Assert.Equal(1, Assert.Single(loaded.Index.Search(OneHot(1), 1)).Id);
    }

    [Fact]
    public void ChecksumValidUpsertWithMismatchedOwnerFailsDuringOpen()
    {
        // docs/file-format.md: each upsert carries a complete node and that node's record.
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(7, OneHot(4), MakeDoc(7));
        }

        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        (int start, int length) = WalFrames(wal)[1];
        Span<byte> payload = wal.AsSpan(start + 9, length);
        // Changing only the node id leaves its serialized record's internal id at zero.
        BinaryPrimitives.WriteInt32LittleEndian(payload[4..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wal.AsSpan(start + 4), Crc32C.Compute(wal.AsSpan(start + 8, length + 1)));
        File.WriteAllBytes(walPath, wal);

        Assert.Throws<FaroCorruptionException>(() => FaroDb.Open(path));
        Assert.Equal(wal, File.ReadAllBytes(walPath));
    }

    [Fact]
    public void TornLastRecord_IsTruncatedAndReported()
    {
        string path = WriteFiftyRecords();
        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        (int lastStart, int lastLength) = WalFrames(wal)[^1];
        int cut = lastStart + 9 + lastLength / 2; // inside the last frame's payload
        File.WriteAllBytes(walPath, wal.AsSpan(0, cut).ToArray());

        using var db = FaroDb.Open(path);
        CorruptionIssue issue = Assert.Single(db.RecoveryReport.Issues);
        Assert.Equal(RecoveryIssueKind.TornTail, issue.Kind);
        Assert.Equal(lastStart, issue.Offset);
        Assert.Equal(cut - lastStart, issue.Length); // bytes dropped
        Assert.False(db.RecoveryReport.HasCorruption);
        Assert.Equal(lastStart, new FileInfo(walPath).Length);
        Assert.Equal(49, db.GetOrCreateCollection("docs", Options()).Count);
    }

    [Fact]
    public void RandomWalBitFlips_NeverSilentlyDropCommittedRecords()
    {
        // Improvement item 3, fuzzed: one random bit flip anywhere in a 50-record log. Allowed
        // outcomes, derived from the format: damage before the last frame must make strict open
        // throw and leave the file alone; damage inside the last frame is indistinguishable from
        // a torn append and drops exactly that record (reported as TornTail); a flip in the
        // unchecksummed reserved header bytes [28, 32) changes nothing.
        string path = WriteFiftyRecords();
        string walPath = path + WalFile.Suffix;
        byte[] good = File.ReadAllBytes(walPath);
        int lastStart = WalFrames(good)[^1].Start;
        var random = new Random(0xF1A9);
        int cases = 64 * FuzzSettings.Multiplier;
        for (int caseNumber = 0; caseNumber < cases; caseNumber++)
        {
            int offset = random.Next(0, good.Length);
            byte[] bad = (byte[])good.Clone();
            bad[offset] ^= (byte)(1 << random.Next(8));
            File.WriteAllBytes(walPath, bad);
            string where = $"case {caseNumber}: bit flip at offset {offset} of {good.Length} (last frame at {lastStart})";

            if (offset >= 28 && offset < WalFile.HeaderSize)
            {
                using var db = FaroDb.Open(path);
                Assert.Equal(50, db.GetOrCreateCollection("docs", Options()).Count);
                Assert.False(db.RecoveryReport.HasIssues, where);
            }
            else if (offset < lastStart)
            {
                Assert.Throws<FaroCorruptionException>(() =>
                {
                    using var _ = FaroDb.Open(path);
                });
                Assert.Equal(bad, File.ReadAllBytes(walPath));
            }
            else
            {
                using var db = FaroDb.Open(path);
                FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
                Assert.Equal(49, docs.Count);
                Assert.False(docs.ContainsKey(49), where);
                Assert.Equal(RecoveryIssueKind.TornTail, Assert.Single(db.RecoveryReport.Issues).Kind);
            }
        }
    }

    private string WriteFiftyRecords()
    {
        string path = DbPath();
        using var db = FaroDb.Open(path, new FaroOptions { Durability = Durability.Always });
        FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
        for (int key = 0; key < 50; key++)
        {
            docs.Upsert(key, OneHot(key % 16), MakeDoc(key));
        }

        return path;
    }

    /// <summary>Flips one payload byte of the upsert for <paramref name="key"/> (frame key + 1).</summary>
    private static byte[] FlipInsideRecord(string walPath, int key)
    {
        byte[] wal = File.ReadAllBytes(walPath);
        (int start, int length) = WalFrames(wal)[key + 1];
        wal[start + 9 + length / 2] ^= 0x10;
        File.WriteAllBytes(walPath, wal);
        return wal;
    }

    [Fact]
    public void CorruptWalHeader_ThrowsByDefaultAndSalvageKeepsOriginalBytes()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(1, OneHot(1), MakeDoc(1));
        }

        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        byte[] corrupt = (byte[])wal.Clone();
        corrupt[0] ^= 0xFF; // break the WAL magic; header CRC now fails
        File.WriteAllBytes(walPath, corrupt);

        Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Equal(corrupt, File.ReadAllBytes(walPath)); // default open never destroys the log

        using var salvaged = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report);
        Assert.Contains(report.Issues, issue => issue.Reason.Contains("WAL header", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(walPath + ".corrupt"));
        Assert.Equal(corrupt, File.ReadAllBytes(walPath + ".corrupt"));
        Assert.Equal(0, salvaged.GetOrCreateCollection("docs", Options()).Count);
    }

    [Fact]
    public void StructurallyInvalidRecord_StopsReplayAtLastValidPrefix()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            for (int i = 0; i < 4; i++)
            {
                docs.Upsert(i, OneHot(i), MakeDoc(i));
            }
        }

        string walPath = path + WalFile.Suffix;
        byte[] wal = File.ReadAllBytes(walPath);
        (int Start, int Length)[] frames = WalFrames(wal);
        Assert.Equal(5, frames.Length); // create + 4 upserts

        (int start, int length) = frames[2]; // the upsert for key 1
        int payloadStart = start + 9;
        // Payload layout: collectionId(4), id(4), level(4), deleted(1), vector blob length(4) ...
        const int VectorLengthOffset = 4 + 4 + 4 + 1;
        BinaryPrimitives.WriteInt32LittleEndian(wal.AsSpan(payloadStart + VectorLengthOffset, 4), -1);
        byte type = wal[start + 8];
        ReadOnlySpan<byte> payload = wal.AsSpan(payloadStart, length);
        BinaryPrimitives.WriteUInt32LittleEndian(
            wal.AsSpan(start + 4, 4), Crc32C.Compute([type], payload)); // keep the frame CRC valid
        File.WriteAllBytes(walPath, wal);

        // Improvement item 3: strict open used to stop at the malformed record without a word,
        // and later appends landed behind it where no replay could reach them. Strict now refuses
        // and leaves the file alone; salvage keeps the prefix, preserves a copy and cuts the log.
        Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Equal(wal, File.ReadAllBytes(walPath));

        using (var reopened = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report))
        {
            FaroDbCollection<Doc> recovered = reopened.GetOrCreateCollection("docs", Options());
            // Hand-derived: frames 0 and 1 are valid (create + key 0). Frame 2 is malformed and
            // frames 3 and 4 must NOT be applied even though their CRCs are fine.
            Assert.Equal(1, recovered.Count);
            Assert.True(recovered.ContainsKey(0));
            Assert.False(recovered.ContainsKey(1));
            Assert.False(recovered.ContainsKey(2));
            Assert.False(recovered.ContainsKey(3));
            Assert.Contains(report.Issues, issue => issue.Kind == RecoveryIssueKind.Corruption && issue.Offset == start);
            Assert.Equal(wal, File.ReadAllBytes(walPath + ".corrupt"));
            recovered.Upsert(7, OneHot(7), MakeDoc(7));
        }

        // The record written after salvage must survive the next strict open.
        using var final = FaroDb.Open(path);
        FaroDbCollection<Doc> finalDocs = final.GetOrCreateCollection("docs", Options());
        Assert.Equal(2, finalDocs.Count);
        Assert.True(finalDocs.ContainsKey(0) && finalDocs.ContainsKey(7));
    }

    private static (int Start, int Length)[] WalFrames(byte[] wal)
    {
        Assert.Equal("FAROWAL1"u8.ToArray(), wal.AsSpan(0, 8).ToArray());
        var result = new List<(int, int)>();
        int offset = 32; // format version 2 header (improvement item 4)
        while (offset < wal.Length)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(wal.AsSpan(offset, 4));
            Assert.True(length > 0);
            result.Add((offset, length));
            offset += 9 + length;
        }

        return result.ToArray();
    }
}
