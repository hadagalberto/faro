using System.Diagnostics;
using Faro;
using Faro.Testing;
using Xunit;

namespace Faro.RecallTests;

/// <summary>
/// Recall gates for the HNSW index. Flat (the exact index from milestone 1) is the ground truth:
/// recall@10 is the fraction of the exact top-10 that HNSW returns at efSearch=64.
/// </summary>
public class HnswRecallTests
{
    private const int Queries = 25;
    private const int K = 10;
    private const int EfSearch = 64;

    private readonly ITestOutputHelper _output;

    public HnswRecallTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Hnsw_Clustered50k128d_RecallAt10_AtLeast095()
    {
        const int count = 50_000;
        const int dimensions = 128;
        const int clusters = 500;
        const int members = count / clusters;

        var (data, queries) = BuildClusteredData(count, dimensions, clusters, members);

        var flat = new FlatIndex(new FlatOptions { Dimensions = dimensions, Distance = Distance.Cosine });
        var buildWatch = Stopwatch.StartNew();
        foreach (var vector in data)
        {
            flat.Add(vector);
        }

        var hnsw = new HnswIndex(new HnswOptions
        {
            Dimensions = dimensions,
            Distance = Distance.Cosine,
            M = 16,
            EfConstruction = 200,
            EfSearch = EfSearch,
            Seed = 0x5eed_1234_5678,
        });
        foreach (var vector in data)
        {
            hnsw.Add(vector);
        }
        buildWatch.Stop();

        _output.WriteLine($"built {count:N0} x {dimensions} vectors: flat + hnsw in {buildWatch.Elapsed.TotalSeconds:F1}s (hnsw max level {hnsw.MaxLevel})");
        _output.WriteLine("| dataset                     | N     | d   | ef  | recall@10 | us/query |");
        _output.WriteLine("|-----------------------------|-------|-----|-----|-----------|----------|");

        double sumRecall = 0;
        double minRecall = 1;
        double totalLookup = 0;
        int strongQueries = 0;

        foreach (var query in queries)
        {
            var truth = flat.Search(query, K).Select(hit => hit.Id).ToHashSet();
            var watch = Stopwatch.StartNew();
            var hits = hnsw.Search(query, K, efSearch: EfSearch);
            watch.Stop();

            double recall = hits.Count(hit => truth.Contains(hit.Id)) / (double)K;
            sumRecall += recall;
            minRecall = Math.Min(minRecall, recall);
            totalLookup += watch.Elapsed.TotalMilliseconds * 1000;
            if (recall >= 0.9)
            {
                strongQueries++;
            }
        }

        double meanRecall = sumRecall / Queries;
        double usPerQuery = totalLookup / Queries;
        _output.WriteLine($"| clustered-gaussian-50k-128d | {count,5} | {dimensions,3} | {EfSearch,3} | {meanRecall,9:F3} | {usPerQuery,8:F1} |");
        _output.WriteLine($"mean recall@10 = {meanRecall:F3}, min = {minRecall:F3}, queries with recall >= 0.9 = {strongQueries}/{Queries}");

        // recall@k is conventionally the mean over the query set. The second gate keeps the
        // per-query tail honest: no more than one in ten queries may fall below 0.9.
        Assert.True(
            meanRecall >= 0.95,
            $"HNSW mean recall@10 at efSearch={EfSearch} was {meanRecall:F3}, below the 0.95 gate.");
        Assert.True(
            strongQueries >= Queries * 0.9,
            $"only {strongQueries}/{Queries} queries reached recall@10 >= 0.9.");
    }

    [Fact]
    public void Hnsw_Clustered50k128d_RecallAfterDeleting10Percent_AtLeast090()
    {
        // Improvement item 6: recall must survive deletes. Same fixture and options as the 50k
        // gate above; 10% of the nodes, chosen by a fixed hash, are deleted. Ground truth is the
        // exact top-10 over the remaining vectors from the double-precision BruteForceOracle,
        // which shares no code with the index.
        const int count = 50_000;
        const int dimensions = 128;
        const int clusters = 500;

        var (data, queries) = BuildClusteredData(count, dimensions, clusters, count / clusters);
        var hnsw = new HnswIndex(new HnswOptions
        {
            Dimensions = dimensions,
            Distance = Distance.Cosine,
            M = 16,
            EfConstruction = 200,
            EfSearch = EfSearch,
            Seed = 0x5eed_1234_5678,
        });
        foreach (var vector in data)
        {
            hnsw.Add(vector);
        }

        var remaining = new float[]?[count];
        var deleteWatch = new Stopwatch();
        int deleted = 0;
        for (int id = 0; id < count; id++)
        {
            remaining[id] = data[id];
            if (DeterministicRandom.DeriveSeed(0xDE1E7E, id) % 10 == 0)
            {
                deleteWatch.Start();
                Assert.True(hnsw.Delete(id));
                deleteWatch.Stop();
                remaining[id] = null;
                deleted++;
            }
        }

        double sumRecall = 0;
        int strongQueries = 0;
        foreach (var query in queries)
        {
            var truth = BruteForceOracle.TopK(remaining, query, K, BruteForceOracle.Metric.Cosine).ToHashSet();
            var hits = hnsw.Search(query, K, efSearch: EfSearch);
            Assert.All(hits, hit => Assert.NotNull(remaining[hit.Id]));
            double recall = hits.Count(hit => truth.Contains(hit.Id)) / (double)K;
            sumRecall += recall;
            if (recall >= 0.9)
            {
                strongQueries++;
            }
        }

        double meanRecall = sumRecall / Queries;
        _output.WriteLine(
            $"deleted {deleted:N0} of {count:N0} in {deleteWatch.Elapsed.TotalSeconds:F2}s " +
            $"({deleteWatch.Elapsed.TotalMilliseconds * 1000 / deleted:F0} us/delete); " +
            $"recall@10 at ef={EfSearch} = {meanRecall:F3}, queries >= 0.9: {strongQueries}/{Queries}");
        Assert.True(meanRecall >= 0.90, $"recall@10 after deleting 10% was {meanRecall:F3}, below the 0.90 gate.");
    }

    [Fact]
    public void Hnsw_RecallImprovesWithEfSearch()
    {
        const int count = 8_000;
        const int dimensions = 64;
        const int clusters = 160;
        const int members = count / clusters;

        var (data, queries) = BuildClusteredData(count, dimensions, clusters, members);
        var flat = new FlatIndex(new FlatOptions { Dimensions = dimensions, Distance = Distance.Cosine });
        var hnsw = new HnswIndex(new HnswOptions
        {
            Dimensions = dimensions,
            Distance = Distance.Cosine,
            M = 12,
            EfConstruction = 120,
            EfSearch = 16,
            Seed = 0x5eed_4321,
        });

        foreach (var vector in data)
        {
            flat.Add(vector);
            hnsw.Add(vector);
        }

        var truths = queries.Select(q => flat.Search(q, K).Select(h => h.Id).ToHashSet()).ToArray();

        var low = MeasureRecall(hnsw, queries, truths, ef: 16);
        var high = MeasureRecall(hnsw, queries, truths, ef: 128);

        _output.WriteLine($"| ef=16  | 8k x 64 clustered | recall@10 = {low:F3} |");
        _output.WriteLine($"| ef=128 | 8k x 64 clustered | recall@10 = {high:F3} |");

        Assert.True(high >= low - 1e-9, $"larger ef must not reduce mean recall ({low:F3} -> {high:F3})");
        Assert.True(high >= 0.95, $"recall at ef=128 was {high:F3}");
    }

    [Fact]
    public void Hnsw_Random384d_RecallImprovesWithEf()
    {
        // Improvement item 10: isotropic Gaussian data in 384 dimensions has a high intrinsic
        // dimension, the hard case for any HNSW (the review measured recall@10 = 0.67 at ef=64 and
        // 0.98 at ef=256 for Faro, and 0.66 at ef=64 for HNSW.Net). The gate documents that ef is
        // the knob and holds the ef=256 point. Ground truth: the double-precision BruteForceOracle.
        const int count = 5_000;
        const int dimensions = 384;
        const int queryCount = 100;

        var data = new float[]?[count];
        for (int i = 0; i < count; i++)
        {
            data[i] = DeterministicRandom.GaussianVector(dimensions, DeterministicRandom.DeriveSeed(0xA11CE, i));
        }

        var queries = new List<float[]>(queryCount);
        for (int i = 0; i < queryCount; i++)
        {
            queries.Add(DeterministicRandom.GaussianVector(dimensions, DeterministicRandom.DeriveSeed(0xB0B, i)));
        }

        // Default HNSW tunables (M=16, EfConstruction=200), as a user who changes nothing gets.
        var hnsw = new HnswIndex(new HnswOptions { Dimensions = dimensions, Distance = Distance.Cosine, Seed = 42 });
        for (int i = 0; i < count; i++)
        {
            hnsw.Add(data[i]!);
        }

        HashSet<int>[] truths = queries
            .AsParallel().AsOrdered()
            .Select(q => BruteForceOracle.TopK(data, q, K, BruteForceOracle.Metric.Cosine).ToHashSet())
            .ToArray();

        double previous = 0;
        foreach (int ef in new[] { 64, 128, 256 })
        {
            double recall = MeasureRecall(hnsw, queries, truths, ef);
            _output.WriteLine($"| ef={ef,-3} | 5k x 384 random Gaussian | recall@10 = {recall:F3} |");
            Assert.True(recall >= previous - 0.01, $"recall fell from {previous:F3} to {recall:F3} when ef grew to {ef}");
            previous = recall;
        }

        Assert.True(previous >= 0.95, $"recall@10 at ef=256 was {previous:F3}, below the 0.95 gate");
    }

    private static double MeasureRecall(HnswIndex index, List<float[]> queries, HashSet<int>[] truths, int ef)
    {
        double sum = 0;
        for (int i = 0; i < queries.Count; i++)
        {
            var hits = index.Search(queries[i], K, efSearch: ef);
            sum += hits.Count(hit => truths[i].Contains(hit.Id)) / (double)K;
        }

        return sum / queries.Count;
    }

    private static (List<float[]> Data, List<float[]> Queries) BuildClusteredData(
        int count, int dimensions, int clusters, int members)
    {
        var centroids = new float[clusters][];
        for (int c = 0; c < clusters; c++)
        {
            centroids[c] = DeterministicRandom.GaussianVector(
                dimensions, DeterministicRandom.DeriveSeed(0x5eed_c100, c));
        }

        var data = new List<float[]>(count);
        ulong noise = 0x5eed_c101;
        for (int c = 0; c < clusters; c++)
        {
            for (int m = 0; m < members && data.Count < count; m++)
            {
                var point = new float[dimensions];
                for (int d = 0; d < dimensions; d++)
                {
                    point[d] = centroids[c][d] + 0.05f * DeterministicRandom.NextFloat(ref noise);
                }

                data.Add(point);
            }
        }

        var queries = new List<float[]>(Queries);
        ulong queryNoise = 0x5eed_c102;
        for (int q = 0; q < Queries; q++)
        {
            int cluster = (int)((long)q * clusters / Queries);
            var query = new float[dimensions];
            for (int d = 0; d < dimensions; d++)
            {
                query[d] = centroids[cluster][d] + 0.02f * DeterministicRandom.NextFloat(ref queryNoise);
            }

            queries.Add(query);
        }

        return (data, queries);
    }
}
