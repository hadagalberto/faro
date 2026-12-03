using System.Diagnostics;
using System.Globalization;
using Faro;
using Faro.AnnCompare;
using Faro.Testing;
using HNSW.Net;

// Independent ANN comparison (improvement item 10): recall@k against an exact double-precision
// brute-force oracle, query throughput and build time for Faro's HnswIndex and the HNSW.Net
// reference implementation (NuGet "HNSW"), at matched parameters.
//
//   dotnet run -c Release --project benchmarks/Faro.AnnCompare -- [options]
//
//   --data random|clustered|fvecs:<base>,<queries>|text:<path>   (default random)
//   --n 5000 --queries 200 --dim 384 --k 10 --m 16 --efc 200 --ef 32,64,128,256,512
//
// "random" draws isotropic Gaussian vectors (high intrinsic dimension: the hard case for HNSW);
// "clustered" draws Gaussian blobs around 50 centroids. "fvecs:" reads the TEXMEX .fvecs format
// and "text:" reads GloVe-style lines ("token v1 v2 ..."); see download-glove.sh. Datasets are
// never committed. Every query uses a single thread so the QPS columns are comparable.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Options options = Options.Parse(args);
(float[][] data, float[][] queries, string description) = Datasets.Load(options);
int dimensions = data[0].Length;
Console.WriteLine($"# {description}: {data.Length} vectors x {dimensions} dims, {queries.Length} queries, k = {options.K}");
Console.WriteLine($"# M = {options.M}, efConstruction = {options.EfConstruction}, cosine distance, single-threaded build and search");
Console.WriteLine();

// Cosine is scale-invariant, and HNSW.Net's fast cosine kernel expects unit vectors, so both
// libraries index the same normalised copies; the oracle ranks the same vectors.
float[][] unitData = data.Select(Datasets.Normalize).ToArray();
float[][] unitQueries = queries.Select(Datasets.Normalize).ToArray();

var stopwatch = Stopwatch.StartNew();
int[][] truth = unitQueries
    .AsParallel().AsOrdered()
    .Select(query => BruteForceOracle.TopK(unitData, query, options.K, BruteForceOracle.Metric.Cosine))
    .ToArray();
Console.WriteLine($"# ground truth: {stopwatch.Elapsed.TotalSeconds:F1} s (exact, double precision, independent of both libraries)");

stopwatch.Restart();
var faro = new HnswIndex(new HnswOptions
{
    Dimensions = dimensions,
    Distance = Distance.Cosine,
    M = options.M,
    EfConstruction = options.EfConstruction,
    ExtendCandidates = true,
    KeepPrunedConnections = false,
    Seed = 42,
    InitialCapacity = unitData.Length,
});
foreach (float[] vector in unitData)
{
    faro.Add(vector);
}

double faroBuild = stopwatch.Elapsed.TotalSeconds;

stopwatch.Restart();
var parameters = new SmallWorldParameters
{
    M = options.M,
    LevelLambda = 1 / Math.Log(options.M),
    NeighbourHeuristic = NeighbourSelectionHeuristic.SelectHeuristic,
    ConstructionPruning = options.EfConstruction,
    ExpandBestSelection = true,
    KeepPrunedConnections = false,
    EfSearch = options.EfValues[0],
};
var reference = new SmallWorld<float[], float>(CosineDistance.SIMDForUnits, DefaultRandomGenerator.Instance, parameters, false);
reference.AddItems(unitData);
double referenceBuild = stopwatch.Elapsed.TotalSeconds;

Console.WriteLine($"# build: Faro {faroBuild:F1} s, HNSW.Net {referenceBuild:F1} s");
Console.WriteLine();
Console.WriteLine($"| ef | Faro recall@{options.K} | HNSW.Net recall@{options.K} | Faro QPS | HNSW.Net QPS |");
Console.WriteLine("| ---: | ---: | ---: | ---: | ---: |");
foreach (int ef in options.EfValues)
{
    (double faroRecall, double faroQps) = Measure(query => faro.Search(query, options.K, Math.Max(ef, options.K)).Select(hit => hit.Id));

    parameters.EfSearch = Math.Max(ef, options.K);
    (double referenceRecall, double referenceQps) = Measure(query => reference.KNNSearch(query, options.K, null, default).Select(hit => hit.Id));

    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"| {ef} | {faroRecall:F3} | {referenceRecall:F3} | {faroQps:F0} | {referenceQps:F0} |"));
}

(double Recall, double Qps) Measure(Func<float[], IEnumerable<int>> search)
{
    // One untimed pass warms the JIT and caches; the timed pass collects the results.
    foreach (float[] query in unitQueries.Take(10))
    {
        _ = search(query).ToArray();
    }

    var found = new int[unitQueries.Length][];
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < unitQueries.Length; i++)
    {
        found[i] = search(unitQueries[i]).ToArray();
    }

    double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
    int hits = 0;
    for (int i = 0; i < unitQueries.Length; i++)
    {
        hits += found[i].Intersect(truth[i]).Count();
    }

    return (hits / (double)(unitQueries.Length * options.K), unitQueries.Length / seconds);
}
