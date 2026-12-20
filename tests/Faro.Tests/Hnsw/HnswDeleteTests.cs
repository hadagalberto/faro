using Faro.Internal;
using Faro.Testing;
using Faro.Tests.Persistence;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Hnsw;

/// <summary>
/// Improvement item 1: deleting the entry point used to leave it as the search entry. New nodes
/// only link to live nodes, so nothing linked back to the tombstone and every later insert was
/// unreachable — searches returned zero hits while <c>LiveCount</c> was positive.
/// Expected counts here are arithmetic (min(k, live)); expected neighbours come from
/// <see cref="BruteForceOracle"/>, never from the index under test.
/// </summary>
public class HnswDeleteTests : PersistenceTestBase
{
    private const int Dim = 16;

    private static HnswIndex NewIndex(int dimensions = 3) => new(new HnswOptions
    {
        Dimensions = dimensions,
        Distance = Distance.Euclidean,
        M = 8,
        EfConstruction = 64,
        EfSearch = 32,
        Seed = 0x1DE1,
    });

    [Fact]
    public void DeleteOnlyNode_ThenAdd_IsSearchable()
    {
        // The exact repro from the plan, with default options.
        var index = new HnswIndex(new HnswOptions { Dimensions = 3 });
        int a = index.Add([1, 0, 0]);
        Assert.True(index.Delete(a));
        int b = index.Add([0, 1, 0]);

        SearchResult[] hits = index.Search([0, 1, 0], 1);
        Assert.Single(hits);
        Assert.Equal(b, hits[0].Id);
        Assert.Equal(b, index.EntryPointId);
    }

    [Fact]
    public void DeleteEntryPoint_ReassignsToHighestLiveNode_LowestIdOnTies()
    {
        var index = NewIndex(Dim);
        for (int i = 0; i < 300; i++)
        {
            index.Add(DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0xE7, i)));
        }

        // Delete the entry point repeatedly; after each delete the entry must be live and must
        // be the lowest id among the live nodes with the highest level (hand-checked rule).
        for (int round = 0; round < 40; round++)
        {
            int entry = index.EntryPointId;
            Assert.True(index.Delete(entry));

            HnswGraphView view = index.CurrentView;
            int expectedLevel = -1;
            int expectedEntry = -1;
            for (int id = 0; id < view.Count; id++)
            {
                if (view.Nodes[id] is { Deleted: false } node && node.Level > expectedLevel)
                {
                    expectedLevel = node.Level;
                    expectedEntry = id;
                }
            }

            Assert.Equal(expectedEntry, index.EntryPointId);
            Assert.Equal(expectedLevel, index.MaxLevel);
        }
    }

    [Fact]
    public void DeleteAll_ThenAdd_StartsAFreshGraph()
    {
        var index = NewIndex();
        int[] ids = [index.Add([1, 0, 0]), index.Add([0, 1, 0]), index.Add([0, 0, 1])];
        foreach (int id in ids)
        {
            Assert.True(index.Delete(id));
        }

        Assert.Equal(-1, index.EntryPointId);
        Assert.Equal(-1, index.MaxLevel);
        Assert.Empty(index.Search([1, 0, 0], 3));

        int fresh = index.Add([1, 1, 0]);
        Assert.Equal(fresh, index.EntryPointId);
        Assert.Equal(fresh, Assert.Single(index.Search([1, 0, 0], 3)).Id);
    }

    [Fact]
    public void RandomChurn_EveryLiveNodeStaysReachable()
    {
        const int Operations = 5000;
        const int K = 10;
        var index = NewIndex(Dim);
        var vectors = new List<float[]?>();
        var live = new List<int>();
        ulong state = 0xC4u;

        for (int op = 0; op < Operations; op++)
        {
            // 40% deletes keep the live set small enough that the exhaustive check stays cheap
            // while the entry point is deleted many times over the run.
            if (live.Count > 0 && DeterministicRandom.NextInt(ref state, 10) < 4)
            {
                int slot = DeterministicRandom.NextInt(ref state, live.Count);
                int victim = live[slot];
                live[slot] = live[^1];
                live.RemoveAt(live.Count - 1);
                Assert.True(index.Delete(victim));
                vectors[victim] = null;
            }
            else
            {
                float[] vector = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.Next(ref state));
                int id = index.Add(vector);
                Assert.Equal(vectors.Count, id); // ids are sequential and never reused
                vectors.Add(vector);
                live.Add(id);
            }

            Assert.Equal(live.Count, index.LiveCount);
            float[] query = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.Next(ref state));
            SearchResult[] hits = index.Search(query, K);
            Assert.True(
                hits.Length == Math.Min(K, live.Count),
                $"op {op}: {hits.Length} hits for {live.Count} live nodes (entry {index.EntryPointId})");

            if (op % 100 == 99)
            {
                AssertEveryLiveNodeFindsItself(index, vectors, live, $"op {op}");
            }
        }

        // The graph must also give correct neighbours, not just the right count: compare with
        // the double-precision oracle on 50 fresh queries at an exhaustive beam.
        for (int q = 0; q < 50; q++)
        {
            float[] query = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0x0AC1E, q));
            int[] truth = BruteForceOracle.TopK(vectors, query, K, BruteForceOracle.Metric.Euclidean);
            int[] found = index.Search(query, K, efSearch: Math.Max(K, live.Count)).Select(h => h.Id).ToArray();
            Assert.Equal(truth, found);
        }
    }

    [Fact]
    public void CompactAndRestore_NeverPickADeletedEntryPoint()
    {
        var index = NewIndex(Dim);
        for (int i = 0; i < 200; i++)
        {
            index.Add(DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0xAB, i)));
        }

        index.Delete(index.EntryPointId);
        index.Delete(index.EntryPointId);

        // Restore from an export that still carries the tombstones, as WAL replay does.
        var exported = Enumerable.Range(0, index.Count).Select(index.ExportNode).ToArray();
        var restored = NewIndex(Dim);
        restored.Restore(exported, null, null);
        Assert.True(restored.IsAlive(restored.EntryPointId), "restored entry point is a tombstone");

        // A tombstoned node at the highest level must not become the restored entry point.
        var forged = exported.Select(n => n.Id == 0
            ? new Faro.Persistence.PersistedNode(n.Id, 20, true, n.VectorSpan.ToArray(), NewLayers(21), NewLayers(21))
            : n).ToArray();
        var restoredForged = NewIndex(Dim);
        restoredForged.Restore(forged, null, null);
        Assert.NotEqual(0, restoredForged.EntryPointId);
        Assert.True(restoredForged.IsAlive(restoredForged.EntryPointId));
        int expectedLive = exported.Count(n => !n.Deleted && n.Id != 0);
        Assert.Equal(expectedLive, restoredForged.LiveCount);
        Assert.Equal(expectedLive, restoredForged.Search(new float[Dim], 500, 500).Length);

        index.Compact();
        Assert.True(index.IsAlive(index.EntryPointId));
    }

    [Fact]
    public async Task ConcurrentAddAndDeleteOfEntryPoint_KeepsAllLiveNodesSearchable()
    {
        var index = NewIndex(Dim);
        var vectors = new float[3000][];
        for (int i = 0; i < vectors.Length; i++)
        {
            vectors[i] = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.DeriveSeed(0xC0C, i));
        }

        // Ids are assigned in arrival order, so record which vector each id received.
        var vectorOfId = new float[vectors.Length][];
        int next = -1;
        int inserted = 0;
        int deleteAttempts = 0;
        var deleted = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        CancellationToken cancel = TestContext.Current.CancellationToken;
        var adders = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < vectors.Length)
            {
                // Never run more than ~40 inserts ahead of the deleter, so deletes really
                // interleave with inserts however the scheduler runs the tasks (a slow CI runner
                // used to finish every insert before the deleter got going).
                while (Volatile.Read(ref inserted) - (10 * Volatile.Read(ref deleteAttempts)) > 40)
                {
                    Thread.Yield();
                }

                vectorOfId[index.Add(vectors[i])] = vectors[i];
                Interlocked.Increment(ref inserted);
            }
        }, cancel)).ToArray();
        var deleter = Task.Run(() =>
        {
            // Delete the current entry point once per 10 inserts while inserts race with it.
            // Pacing on the attempt count (not on the insert count seen last time) keeps the
            // two loops from waiting on each other.
            while (!adders.All(t => t.IsCompleted))
            {
                if (Volatile.Read(ref inserted) < 10 * (Volatile.Read(ref deleteAttempts) + 1))
                {
                    Thread.Yield();
                    continue;
                }

                Interlocked.Increment(ref deleteAttempts);
                int entry = index.EntryPointId;
                if (entry >= 0 && index.Delete(entry))
                {
                    deleted[entry] = true;
                }
            }
        }, cancel);
        await Task.WhenAll([.. adders, deleter]);

        Assert.True(deleted.Count > 20, $"only {deleted.Count} concurrent entry-point deletes happened");
        Assert.True(index.IsAlive(index.EntryPointId));
        int liveCount = index.LiveCount;
        Assert.Equal(vectors.Length - deleted.Count, liveCount);
        var missing = new List<int>();
        for (int id = 0; id < vectors.Length; id++)
        {
            if (!deleted.ContainsKey(id) &&
                !index.Search(vectorOfId[id], 1, efSearch: liveCount).Select(h => h.Id).Contains(id))
            {
                missing.Add(id);
            }
        }

        Assert.True(missing.Count == 0, $"{missing.Count} of {liveCount} live nodes unreachable: {string.Join(",", missing.Take(10))}");
    }

    [Fact]
    public void FaroDbChurn_WithKeyReuse_CheckpointAndReopen_EveryLiveKeyFindsItself()
    {
        const int Keys = 48;
        const int Operations = 1500;
        string path = DbPath();
        var current = new Dictionary<int, float[]>();
        ulong state = 0xFA20;

        using (var db = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = db.GetOrCreateCollection("docs", Options(Dim));
            for (int op = 0; op < Operations; op++)
            {
                int key = DeterministicRandom.NextInt(ref state, Keys);
                if (DeterministicRandom.NextInt(ref state, 4) == 0)
                {
                    Assert.Equal(current.Remove(key), docs.Delete(key));
                }
                else
                {
                    float[] vector = DeterministicRandom.GaussianVector(Dim, DeterministicRandom.Next(ref state));
                    docs.Upsert(key, vector, MakeDoc(key));
                    current[key] = vector;
                }

                Assert.Equal(current.Count, docs.Count);
                SearchHit<int>[] hits = docs.Search(DeterministicRandom.GaussianVector(Dim, DeterministicRandom.Next(ref state)), 5);
                Assert.True(hits.Length == Math.Min(5, current.Count), $"op {op}: {hits.Length} hits, {current.Count} live");

                if (op % 500 == 499)
                {
                    db.Checkpoint();
                }
            }

            AssertKeysFindThemselves(docs, current, "before reopen");
        }

        // WAL-only tail plus checkpoint: the restored graph must still reach every live key.
        using (var reopened = FaroDb.Open(path))
        {
            FaroDbCollection<Doc> docs = reopened.GetOrCreateCollection("docs", Options(Dim));
            Assert.Equal(current.Count, docs.Count);
            Assert.True(docs.Index.IsAlive(docs.Index.EntryPointId));
            AssertKeysFindThemselves(docs, current, "after reopen");
        }
    }

    private static int[][] NewLayers(int count) => Enumerable.Range(0, count).Select(_ => Array.Empty<int>()).ToArray();

    private static void AssertKeysFindThemselves(FaroDbCollection<Doc> docs, Dictionary<int, float[]> current, string when)
    {
        foreach ((int key, float[] vector) in current)
        {
            // DotProduct collection: an exhaustive beam must rank the stored vector by the oracle.
            int expected = OracleBestKey(current, vector);
            SearchHit<int>[] hits = docs.Search(vector, 1, efSearch: Math.Max(1, current.Count));
            Assert.True(hits.Length == 1 && hits[0].Key == expected,
                $"{when}: key {key} search returned [{string.Join(",", hits.Select(h => h.Key))}], oracle {expected}");
        }
    }

    private static int OracleBestKey(Dictionary<int, float[]> current, float[] query)
    {
        int[] keys = current.Keys.Order().ToArray();
        float[]?[] vectors = keys.Select(k => current[k]).ToArray();
        int best = BruteForceOracle.TopK(vectors, query, 1, BruteForceOracle.Metric.DotProduct)[0];
        return keys[best];
    }

    private static void AssertEveryLiveNodeFindsItself(HnswIndex index, List<float[]?> vectors, List<int> live, string when)
    {
        foreach (int id in live)
        {
            int[] found = index.Search(vectors[id]!, Math.Min(10, live.Count), efSearch: live.Count).Select(h => h.Id).ToArray();
            Assert.True(found.Contains(id), $"{when}: live node {id} unreachable (entry {index.EntryPointId}, live {live.Count})");
        }
    }
}
