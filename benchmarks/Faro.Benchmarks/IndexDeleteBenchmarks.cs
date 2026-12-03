using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Faro;
using Faro.Testing;

namespace Faro.Benchmarks;

/// <summary>
/// HNSW delete cost at two index sizes (improvement item 6). Before the reverse index, a delete
/// swept every node, so the time per delete grew linearly with the index; it should now be about
/// the same at 20k and 100k nodes. Each iteration builds a fresh index (outside the measurement)
/// and then times <see cref="DeletesPerIteration"/> deletes spread evenly over the ids.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 1, iterationCount: 3, invocationCount: 1)]
public class IndexDeleteBenchmarks
{
    private const int Dimensions = 32;
    private const int DeletesPerIteration = 1_000;

    private float[][] _data = null!;
    private HnswIndex _index = null!;

    [Params(20_000, 100_000)]
    public int Count { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _data = new float[Count][];
        for (int i = 0; i < Count; i++)
        {
            _data[i] = DeterministicRandom.UnitVector(Dimensions, DeterministicRandom.DeriveSeed(0x5eed_de1e, i));
        }
    }

    [IterationSetup]
    public void BuildIndex()
    {
        _index = new HnswIndex(new HnswOptions
        {
            Dimensions = Dimensions,
            Distance = Distance.Cosine,
            M = 16,
            EfConstruction = 100,
            Seed = 0x5eed_de1e,
            InitialCapacity = Count,
        });

        foreach (float[] vector in _data)
        {
            _index.Add(vector);
        }
    }

    [Benchmark(OperationsPerInvoke = DeletesPerIteration)]
    public int HnswDelete()
    {
        int deleted = 0;
        int stride = Count / DeletesPerIteration;
        for (int i = 0; i < DeletesPerIteration; i++)
        {
            if (_index.Delete(i * stride))
            {
                deleted++;
            }
        }

        return deleted;
    }
}
