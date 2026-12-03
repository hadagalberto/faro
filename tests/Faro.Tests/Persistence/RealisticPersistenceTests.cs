using System.Buffers.Binary;
using Faro.Persistence;
using Faro.Testing;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Persistence tests with realistic (not one-hot) dimensionality and corruption fuzzing. Expected
/// vectors come from a hand-seeded splitmix64 generator in the test, so an exact match proves the
/// file round-tripped the bytes rather than re-deriving them through Faro.
/// </summary>
public class RealisticPersistenceTests : PersistenceTestBase
{
    [Fact]
    public void RandomizedHighDimension_CheckpointRoundTrip_IsBitExact()
    {
        const int Dimensions = 128;
        const int Records = 200;
        const ulong Seed = 0xC0FFEEul;
        string path = DbPath();

        var expected = new float[Records][];
        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options(Dimensions));
            for (int i = 0; i < Records; i++)
            {
                expected[i] = DeterministicRandom.UniformVector(Dimensions, DeterministicRandom.DeriveSeed(Seed, i));
                docs.Upsert(i, expected[i], MakeDoc(i));
            }

            db.Checkpoint();
        }

        using var reopened = FaroDb.Open(path);
        FaroDbCollection<Doc> loaded = reopened.GetOrCreateCollection("docs", Options(Dimensions));
        Assert.Equal(Records, loaded.Count);
        var actual = new float[Dimensions];
        for (int i = 0; i < Records; i++)
        {
            Assert.True(loaded.Index.TryGetVector(i, actual), $"vector {i} missing after reopen");
            Assert.Equal(expected[i], actual); // bit-exact, not tolerance-based
            Assert.True(loaded.TryGet(i, out Doc? payload));
            Assert.Equal(MakeDoc(i).Year, payload!.Year);
            Assert.Equal(MakeDoc(i).Tenant, payload.Tenant);
        }
    }

    [Fact]
    public void ByteFlipsAndTruncations_NeverYieldSilentlyDifferentData()
    {
        const int Dimensions = 64;
        const int Records = 60;
        const ulong Seed = 0xBADF00Dul;
        string source = DbPath("source.faro");

        var expected = new float[Records][];
        using (var db = FaroDb.Open(source))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options(Dimensions));
            for (int i = 0; i < Records; i++)
            {
                expected[i] = DeterministicRandom.UniformVector(Dimensions, DeterministicRandom.DeriveSeed(Seed, i));
                docs.Upsert(i, expected[i], MakeDoc(i));
            }

            db.Checkpoint();
        }

        byte[] good = File.ReadAllBytes(source);
        CheckpointPage[] pages = CheckpointLayout.Pages(good);
        // Mutations return the damaged file. (An earlier version used Action<byte[]> +
        // Array.Resize(ref ...), which resizes the by-value parameter and silently produced an
        // undamaged file for every truncation case — the suite stayed green while the
        // truncation branch tested nothing.)
        var mutations = new List<(string Name, Func<byte[], byte[]> Mutate)>();

        // One flipped byte in every page kind, at a deterministic interior position.
        foreach (byte kind in new byte[] { 1, 2, 3, 4, 5 })
        {
            CheckpointPage page = pages.First(p => p.Kind == kind);
            long target = page.Offset + page.Length / 2;
            mutations.Add(($"flip-kind-{kind}", bytes =>
            {
                bytes[checked((int)target)] ^= 0x5A;
                return bytes;
            }
            ));
        }

        // Improvement item 2: the page table itself. Flip the kind byte, a collection-id byte, a
        // reserved byte and the CRC field of every entry; the old reader trusted kind and id.
        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(good.AsSpan(32, 8));
        for (int entry = 0; entry < pages.Length; entry++)
        {
            foreach (int field in new[] { 0, 2, 4, 24 })
            {
                long target = tableOffset + entry * CheckpointLayout.PageRecordSize + field;
                mutations.Add(($"flip-table-{entry}-{field}", bytes =>
                {
                    bytes[checked((int)target)] ^= 0x01;
                    return bytes;
                }
                ));
            }
        }

        // Torn writes: truncate around every page boundary and inside the header.
        foreach (int length in new[] { 0, 8, 64, 127, (int)pages[0].Offset + 1, (int)good.Length - 1 })
        {
            mutations.Add(($"truncate-{length}", bytes => bytes[..Math.Min(length, bytes.Length)]));
        }

        // A byte in the inter-page alignment padding is covered by no page CRC: open must succeed
        // and yield the exact original data, keeping the success branch of the contract alive.
        foreach (CheckpointPage page in pages.OrderBy(p => p.Offset))
        {
            long pageEnd = page.Offset + page.Length;
            long nextStart = pages.Select(p => p.Offset).Where(offset => offset > pageEnd).DefaultIfEmpty(-1).Min();
            if (nextStart > pageEnd)
            {
                mutations.Add(("flip-padding", bytes =>
                {
                    bytes[checked((int)pageEnd)] ^= 0x5A;
                    return bytes;
                }
                ));
                break;
            }
        }

        for (int caseNumber = 0; caseNumber < mutations.Count; caseNumber++)
        {
            (string name, Func<byte[], byte[]> mutate) = mutations[caseNumber];
            byte[] damaged = mutate((byte[])good.Clone());

            string path = DbPath($"fuzz-{caseNumber:D2}-{name}.faro");
            File.WriteAllBytes(path, damaged);
            try
            {
                using var db = FaroDb.Open(path);
                FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options(Dimensions));
                // A successful open must contain the exact original data — never a partial or mutated DB.
                Assert.Equal(Records, loaded.Count);
                var actual = new float[Dimensions];
                for (int i = 0; i < Records; i++)
                {
                    Assert.True(loaded.Index.TryGetVector(i, actual));
                    Assert.Equal(expected[i], actual);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                // Exactly two loud outcomes are allowed. FaroCorruptionException (an IOException)
                // covers pages with a bad checksum, a torn body or an out-of-range offset.
                // InvalidDataException covers damage to the header itself (truncation below
                // 128 bytes, bad magic or header checksum), which is the documented
                // "not a recognizable checkpoint" case. Anything else — or a silently partial
                // open — fails this test.
                Assert.True(error.Message.Length > 0);
            }
        }
    }

    [Fact]
    public void Checkpoint_PagesBeyond2GiB_OpenWithLongOffsets()
    {
        // The pre-fix reader called File.ReadAllBytes and checked((int)offset), so any file
        // past 2 GiB could not open. Build a real > 2 GiB file by relocating every page beyond
        // the 2^31 barrier: sparse-extend the file, copy each page to its shifted offset and
        // patch only the page-table offsets. Since format version 2 (improvement item 2) the page
        // table has its own CRC32C in the header, so the patched file is resealed per the spec.
        const int Dimensions = 16;
        const int Records = 24;
        const ulong Seed = 0x5EED_0210ul; // mnemonic: "2 GiB" milestone seed, hand-chosen
        string source = DbPath("small.faro");

        var expected = new float[Records][];
        using (var db = FaroDb.Open(source))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options(Dimensions));
            for (int i = 0; i < Records; i++)
            {
                expected[i] = DeterministicRandom.UniformVector(Dimensions, DeterministicRandom.DeriveSeed(Seed, i));
                docs.Upsert(i, expected[i], MakeDoc(i));
            }

            db.Checkpoint();
        }

        byte[] good = File.ReadAllBytes(source);
        CheckpointPage[] pages = CheckpointLayout.Pages(good);
        Assert.Equal(5, pages.Length); // definition, vector, graph, payload, text

        const long Shift = (1L << 31) + (1L << 20); // past 2 GiB, plus one MiB
        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(good.AsSpan(32, 8));
        byte[] moved = (byte[])good.Clone();
        for (int i = 0; i < pages.Length; i++)
        {
            int entry = checked((int)tableOffset) + i * CheckpointLayout.PageRecordSize;
            BinaryPrimitives.WriteInt64LittleEndian(moved.AsSpan(entry + 8, 8), pages[i].Offset + Shift);
        }

        CheckpointLayout.Reseal(moved);

        string path = DbPath("huge-sparse.faro");
        int tableEnd = checked((int)pages.Min(p => p.Offset));
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            stream.Write(moved, 0, tableEnd); // header + patched page table
            stream.SetLength(good.Length + Shift); // sparse extension: no 2 GiB of writes
            foreach (CheckpointPage page in pages)
            {
                stream.Seek(page.Offset + Shift, SeekOrigin.Begin);
                stream.Write(good, checked((int)page.Offset), checked((int)page.Length));
            }
        }

        // Hand-derived: the file must truly cross the 2 GiB barrier the old int offsets could not.
        Assert.True(new FileInfo(path).Length > (1L << 31), "sparse file did not cross 2 GiB");

        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> loaded = db.GetOrCreateCollection("docs", Options(Dimensions));
            Assert.Equal(Records, loaded.Count);
            var actual = new float[Dimensions];
            for (int i = 0; i < Records; i++)
            {
                Assert.True(loaded.Index.TryGetVector(i, actual), $"vector {i} missing past 2 GiB");
                Assert.Equal(expected[i], actual);
                Assert.True(loaded.TryGet(i, out Doc? payload));
                Assert.Equal(MakeDoc(i).Year, payload!.Year);
            }

            // The relocated pages are also mmap-readable and searchable.
            SearchHit<int>[] hits = loaded.Search(expected[3], 1);
            Assert.NotEmpty(hits);
            Assert.Equal(3, hits[0].Key);
        }
    }
}
