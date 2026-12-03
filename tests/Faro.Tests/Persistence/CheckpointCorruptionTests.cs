using System.Buffers.Binary;
using Faro.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// The original defect: a page with a bad CRC (or an out-of-range page-table offset) was treated
/// as if it were absent, so a single flipped byte opened an apparently empty database and the next
/// checkpoint made the loss permanent. Expected values below are derived from the file format and
/// the number of records written, never from the recovery code.
/// </summary>
public class CheckpointCorruptionTests : PersistenceTestBase
{
    [Fact]
    public void CorruptVectorPage_DefaultOpen_ThrowsAndNeverMutatesTheFile()
    {
        const int Records = 1000;
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            for (int i = 0; i < Records; i++)
            {
                docs.Upsert(i, OneHot(i % 16), MakeDoc(i));
            }

            db.Checkpoint();
        }

        byte[] original = File.ReadAllBytes(path);
        CheckpointPage vectorPage = CheckpointLayout.Pages(original).Single(p => p.Kind == 2);
        byte[] corrupt = (byte[])original.Clone();
        corrupt[checked((int)(vectorPage.Offset + vectorPage.Length / 2))] ^= 0x01;
        File.WriteAllBytes(path, corrupt);

        // Hand-derived: kind 2 is the vector page, so corruption must be reported as vector damage.
        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Contains("vector", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(corrupt, File.ReadAllBytes(path)); // a failed open must not rewrite the file

        using var salvaged = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report);
        Assert.True(report.HasIssues);
        Assert.Contains(report.Issues, issue => issue.PageKind == 2 && issue.Reason.Contains("checksum", StringComparison.OrdinalIgnoreCase));
        // Hand-derived: a collection without a valid vector page cannot yield any nodes.
        Assert.Equal(0, salvaged.GetOrCreateCollection("docs", Options()).Count);
    }

    [Fact]
    public void OutOfBoundsPageOffset_ThrowsCorruptionException()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
            for (int i = 0; i < 32; i++)
            {
                docs.Upsert(i, OneHot(i % 16), MakeDoc(i));
            }

            db.Checkpoint();
        }

        byte[] file = File.ReadAllBytes(path);
        CheckpointPage[] pages = CheckpointLayout.Pages(file);
        int vectorIndex = Array.FindIndex(pages, p => p.Kind == 2);
        Assert.True(vectorIndex >= 0);

        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32, 8));
        int entry = checked((int)tableOffset) + vectorIndex * CheckpointLayout.PageRecordSize;
        // Hand-derived: an offset one byte past EOF can never contain a valid page.
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(entry + 8, 8), file.Length + 1L);
        File.WriteAllBytes(path, file);

        Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
    }

    [Fact]
    public void CorruptHeader_StillReportsInvalidData()
    {
        string path = DbPath();
        using (var db = FaroDb.Open(path))
        {
            db.GetOrCreateCollection("docs", Options()).Upsert(1, OneHot(1), MakeDoc(1));
            db.Checkpoint();
        }

        byte[] file = File.ReadAllBytes(path);
        file[64] ^= 0xFF; // breaks the header checksum
        File.WriteAllBytes(path, file);

        // Hand-derived: the header covers bytes [0,64); a 64-byte CRC failure is not a valid file.
        Assert.Throws<InvalidDataException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
    }

    [Fact]
    public void EveryPageTableBitFlip_ThrowsOrYieldsExactData()
    {
        // Improvement item 2: the page-table entries (kind, collection id) had no checksum. A flip
        // of entry 0's kind byte opened an empty database, and flips of later kind or collection
        // id bytes silently dropped every checkpointed record, with an empty RecoveryReport.
        string source = DbPath("source.faro");
        var expected = WriteTwoCollections(source);
        byte[] good = File.ReadAllBytes(source);
        CheckpointPage[] pages = CheckpointLayout.Pages(good);
        Assert.Equal(10, pages.Length); // five page kinds per collection
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, pages.Where(p => p.CollectionId == pages[0].CollectionId).Select(p => p.Kind).Order());

        int tableStart = checked((int)BinaryPrimitives.ReadInt64LittleEndian(good.AsSpan(32, 8)));
        int tableEnd = tableStart + pages.Length * CheckpointLayout.PageRecordSize;
        string path = DbPath("flipped.faro");
        int opened = 0;
        for (int position = tableStart; position < tableEnd; position++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                byte[] damaged = (byte[])good.Clone();
                damaged[position] ^= (byte)(1 << bit);
                File.WriteAllBytes(path, damaged);
                File.Delete(path + WalFile.Suffix);

                try
                {
                    using var db = FaroDb.Open(path);
                    AssertExact(db, expected, $"byte {position} bit {bit}");
                    opened++;
                }
                catch (Exception error) when (error is FaroCorruptionException or InvalidDataException)
                {
                    // The only other allowed outcome is a loud failure.
                }

                // Salvage must report the damage and may only drop whole collections: anything it
                // does load must equal the original data exactly.
                File.WriteAllBytes(path, damaged);
                File.Delete(path + WalFile.Suffix);
                using (var salvaged = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report))
                {
                    Assert.True(report.HasCorruption, $"byte {position} bit {bit}: salvage reported nothing");
                    AssertExactOrAbsent(salvaged, expected, $"salvage byte {position} bit {bit}");
                }
            }
        }

        // Hand-derived: every page-table byte, reserved bytes included, is covered by the table CRC.
        Assert.Equal(0, opened);
    }

    [Fact]
    public void DefinitionWithoutVectorPage_Throws()
    {
        string path = DbPath();
        var expected = WriteTwoCollections(path);
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage[] pages = CheckpointLayout.Pages(file);
        int vectorIndex = Array.FindIndex(pages, p => p.Kind == 2 && p.CollectionId == pages[0].CollectionId);

        // Hand-craft a well-sealed file whose page table simply has no vector page for the first
        // collection: shift the later entries up, decrement the page count, recompute both CRCs.
        int tableStart = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32, 8)));
        int entry = tableStart + vectorIndex * CheckpointLayout.PageRecordSize;
        int tableEnd = tableStart + pages.Length * CheckpointLayout.PageRecordSize;
        Array.Copy(file, entry + CheckpointLayout.PageRecordSize, file, entry, tableEnd - entry - CheckpointLayout.PageRecordSize);
        Array.Clear(file, tableEnd - CheckpointLayout.PageRecordSize, CheckpointLayout.PageRecordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(40, 4), (uint)(pages.Length - 1));
        CheckpointLayout.Reseal(file);
        File.WriteAllBytes(path, file);
        File.Delete(path + WalFile.Suffix);

        FaroCorruptionException error = Assert.Throws<FaroCorruptionException>(() =>
        {
            using var _ = FaroDb.Open(path);
        });
        Assert.Contains("vector", error.Message, StringComparison.OrdinalIgnoreCase);

        using var salvaged = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report);
        Assert.Contains(report.Issues, issue =>
            issue.Kind == RecoveryIssueKind.Corruption && issue.CollectionId == pages[0].CollectionId &&
            issue.Reason.Contains("vector", StringComparison.OrdinalIgnoreCase));
        Assert.False(salvaged.State.TryGet("docs", out _)); // the damaged collection is not half-loaded
        AssertExactOrAbsent(salvaged, expected, "salvage");
        Assert.True(salvaged.State.TryGet("other", out _)); // the undamaged one is intact
    }

    [Fact]
    public void RecoveryReport_ToString_ListsIssues()
    {
        string path = DbPath();
        WriteTwoCollections(path);
        byte[] file = File.ReadAllBytes(path);
        CheckpointPage vector = CheckpointLayout.Pages(file).First(p => p.Kind == 2);
        file[checked((int)(vector.Offset + 4))] ^= 0x01;
        File.WriteAllBytes(path, file);

        using var _ = FaroDb.OpenWithRecovery(path, null, out CorruptionReport report);
        string text = report.ToString();
        Assert.StartsWith($"recovery report: {report.Issues.Count} issue(s)", text);
        Assert.Contains($"Corruption: page kind 2, collection {vector.CollectionId}, offset {vector.Offset}, length {vector.Length}: bad CRC32C checksum", text);
        Assert.Equal("recovery report: no issues", new CorruptionReport().ToString());
    }

    /// <summary>Two collections ("docs" with a tombstone, "other"); returns key -> (vector, year) per collection.</summary>
    private static Dictionary<string, Dictionary<int, (float[] Vector, int Year)>> WriteTwoCollections(string path)
    {
        var expected = new Dictionary<string, Dictionary<int, (float[], int)>>
        {
            ["docs"] = [],
            ["other"] = [],
        };
        using var db = FaroDb.Open(path);
        FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options());
        FaroDbCollection<Doc> other = db.GetOrCreateCollection("other", Options());
        for (int key = 0; key < 8; key++)
        {
            docs.Upsert(key, OneHot(key), MakeDoc(key));
            expected["docs"][key] = (OneHot(key), MakeDoc(key).Year);
        }

        Assert.True(docs.Delete(3));
        expected["docs"].Remove(3);
        for (int key = 0; key < 4; key++)
        {
            other.Upsert(key, OneHot(15 - key), MakeDoc(100 + key));
            expected["other"][key] = (OneHot(15 - key), MakeDoc(100 + key).Year);
        }

        db.Checkpoint();
        return expected;
    }

    private static void AssertExact(FaroDb db, Dictionary<string, Dictionary<int, (float[] Vector, int Year)>> expected, string context)
    {
        foreach ((string name, Dictionary<int, (float[] Vector, int Year)> records) in expected)
        {
            AssertCollection(db, name, records, context);
        }
    }

    private static void AssertExactOrAbsent(FaroDb db, Dictionary<string, Dictionary<int, (float[] Vector, int Year)>> expected, string context)
    {
        foreach ((string name, Dictionary<int, (float[] Vector, int Year)> records) in expected)
        {
            if (db.State.TryGet(name, out _))
            {
                AssertCollection(db, name, records, context);
            }
        }
    }

    private static void AssertCollection(FaroDb db, string name, Dictionary<int, (float[] Vector, int Year)> records, string context)
    {
        FaroDbCollection<Doc> collection = db.GetOrCreateCollection(name, Options());
        Assert.True(records.Count == collection.Count, $"{context}: '{name}' has {collection.Count} records, expected {records.Count}");
        var actual = new float[16];
        foreach ((int key, (float[] vector, int year)) in records)
        {
            Assert.True(collection.TryGet(key, out Doc? doc), $"{context}: '{name}' lost key {key}");
            Assert.Equal(year, doc!.Year);
            // Each collection received its keys in order 0..n, and HNSW ids are sequential from 0,
            // so the internal id of key k is k.
            Assert.True(collection.Index.TryGetVector(key, actual));
            Assert.Equal(vector, actual);
        }
    }
}
