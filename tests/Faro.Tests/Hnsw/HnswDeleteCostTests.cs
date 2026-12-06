using System.Diagnostics;
using Faro.Internal;
using Faro.Testing;
using Xunit;

namespace Faro.Tests.Hnsw;

/// <summary>
/// Improvement item 6: <c>Delete</c> used to sweep every node twice per layer to find the edges
/// that point at the victim, so its cost grew with the index (about 3 ms per delete at 50k nodes).
/// It now visits only the nodes in the victim's reverse index. The oracle for "which nodes link
/// to X" is that same full sweep, written here over the graph snapshot.
/// </summary>
public class HnswDeleteCostTests
{
    private static HnswIndex NewIndex(int dimensions, int efConstruction = 64, ulong seed = 0xC057) => new(new HnswOptions
    {
        Dimensions = dimensions,
        Distance = Distance.Euclidean,
        M = 8,
        EfConstruction = efConstruction,
        EfSearch = 32,
        Seed = (long)seed,
    });

    [Fact]
    public void ReverseIndex_CoversEveryInEdge_UnderChurnReplaceCompactAndRestore()
    {
        const int Dim = 8;
        HnswIndex index = NewIndex(Dim);
        var live = new List<int>();
        ulong state = 0x5EED_0006;
        for (int step = 0; step < 1500; step++)
        {
            int roll = DeterministicRandom.NextInt(ref state, 100);
            if (roll < 55 || live.Count < 10)
            {
                live.Add(index.Add(DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0x0006, step))));
            }
            else if (roll < 90)
            {
                int victim = live[DeterministicRandom.NextInt(ref state, live.Count)];
                AssertReverseIndexCovers(index, victim, $"step {step}");
                Assert.True(index.Delete(victim));
                live.Remove(victim);
                AssertNothingLinksTo(index, victim, $"step {step}");
            }
            else if (roll < 97)
            {
                int target = live[DeterministicRandom.NextInt(ref state, live.Count)];
                Assert.True(index.Replace(target, DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0x0060, step))));
            }
            else if (roll < 99)
            {
                index.Compact();
            }
            else
            {
                // Round-trip through export/restore, as a reopen does.
                // Compact drops tombstones entirely, so export only the ids that still exist.
                HnswGraphView before = index.CurrentView;
                var exported = Enumerable.Range(0, before.Count)
                    .Where(id => before.Nodes[id] is not null)
                    .Select(index.ExportNode)
                    .ToArray();
                HnswIndex restored = NewIndex(Dim);
                restored.Restore(exported, null, null);
                index = restored;
            }
        }

        foreach (int id in live)
        {
            AssertReverseIndexCovers(index, id, "end");
        }
    }

    [Fact]
    public async Task ReverseIndex_CoversEveryInEdge_AfterConcurrentInserts()
    {
        const int Dim = 8;
        const int Count = 4000;
        HnswIndex index = NewIndex(Dim);
        CancellationToken cancel = TestContext.Current.CancellationToken;
        int next = -1;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < Count)
            {
                index.Add(DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0x0C0C, i)));
            }
        }, cancel)));

        for (int id = 0; id < Count; id++)
        {
            AssertReverseIndexCovers(index, id, "after concurrent inserts");
        }
    }

    [Fact]
    public void Delete_ExaminesOnlyInNeighbours_NotTheWholeGraph()
    {
        // Deterministic cost measure: candidate nodes examined per delete. The old sweep examined
        // every node on every layer of the victim (>= 20 000 per delete here); the reverse index
        // examines the victim's in-neighbours, whose number depends on M, not on the index size.
        double small = MeanExaminedPerDelete(2_000);
        double large = MeanExaminedPerDelete(20_000);
        Assert.True(large <= 3 * small, $"examined per delete grew from {small:F1} (2k) to {large:F1} (20k)");
        Assert.True(large < 200, $"examined per delete at 20k nodes was {large:F1}; M = 8 bounds the in-degree near 2*M0 = 32");
    }

    [Fact]
    [Trait("Category", "Perf")]
    public void DeleteCost_DoesNotScaleWithIndexSize()
    {
        // The plan's acceptance criterion: deleting at 100k nodes costs at most 3x deleting at
        // 10k. Medians of 200 deletes, low dimension and a small EfConstruction because the
        // delete cost does not depend on them and the build must stay fast on CI.
        if (Environment.GetEnvironmentVariable("FARO_TIMING_TESTS") == "1")
        {
            double small = MedianDeleteMicroseconds(10_000);
            double large = MedianDeleteMicroseconds(100_000);
            Assert.True(large <= 3 * Math.Max(small, 1), $"median delete took {small:F1} us at 10k and {large:F1} us at 100k");
        }
        else
        {
            // The reverse index limits work to incoming edges, so visits scale with degree.
            Assert.True(MeanExaminedPerDelete(1_000) < 200);
        }
    }

    private static double MeanExaminedPerDelete(int count)
    {
        HnswIndex index = Build(count, efConstruction: 32);
        long before = index.IncomingExamined;
        const int Deletes = 200;
        for (int i = 0; i < Deletes; i++)
        {
            Assert.True(index.Delete(i * (count / Deletes)));
        }

        return (index.IncomingExamined - before) / (double)Deletes;
    }

    private static double MedianDeleteMicroseconds(int count)
    {
        HnswIndex index = Build(count, efConstruction: 32);
        const int Deletes = 200;
        var micros = new double[Deletes];
        index.Delete(count - 1); // warm-up: JIT the delete path
        for (int i = 0; i < Deletes; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Assert.True(index.Delete(i * (count / Deletes)));
            micros[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }

        Array.Sort(micros);
        return micros[Deletes / 2];
    }

    private static HnswIndex Build(int count, int efConstruction)
    {
        const int Dim = 8;
        HnswIndex index = NewIndex(Dim, efConstruction);
        var vectors = new float[count][];
        for (int i = 0; i < count; i++)
        {
            vectors[i] = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0xB11D, i));
        }

        // Insert one by one: ids then equal the vector index, and the build is deterministic.
        foreach (float[] vector in vectors)
        {
            index.Add(vector);
        }

        return index;
    }

    /// <summary>Full-sweep oracle: every node holding a link or backbone edge to <paramref name="target"/> must be in its reverse index.</summary>
    private static void AssertReverseIndexCovers(HnswIndex index, int target, string when)
    {
        HnswGraphView view = index.CurrentView;
        HnswNode node = view.Nodes[target]!;
        for (int layer = 0; layer <= node.Level; layer++)
        {
            var incoming = index.IncomingOf(target, layer).ToHashSet();
            for (int other = 0; other < view.Count; other++)
            {
                if (other == target || view.Nodes[other] is not { } source || layer > source.Level)
                {
                    continue;
                }

                bool links = Array.IndexOf(source.GetLinks(layer), target) >= 0 ||
                             Array.IndexOf(source.GetBackbone(layer), target) >= 0;
                Assert.False(links && !incoming.Contains(other),
                    $"{when}: node {other} links to {target} on layer {layer} but is missing from its reverse index");
            }
        }
    }

    private static void AssertNothingLinksTo(HnswIndex index, int victim, string when)
    {
        HnswGraphView view = index.CurrentView;
        for (int other = 0; other < view.Count; other++)
        {
            if (other == victim || view.Nodes[other] is not { } source)
            {
                continue;
            }

            for (int layer = 0; layer <= source.Level; layer++)
            {
                Assert.False(
                    Array.IndexOf(source.GetLinks(layer), victim) >= 0 || Array.IndexOf(source.GetBackbone(layer), victim) >= 0,
                    $"{when}: node {other} still links to deleted node {victim} on layer {layer}");
            }
        }
    }
}
