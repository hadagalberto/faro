using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests;

public class FaroDistanceFunctionTests(FaroDistanceFunctionTests.Fixture fixture)
    : DistanceFunctionTests<int>(fixture), IClassFixture<FaroDistanceFunctionTests.Fixture>
{
    // Faro's Hamming metric compares the sign bits of float vectors, not the number of differing
    // dimensions the abstractions define, so the connector rejects HammingDistance.
    public override Task HammingDistance() => Assert.ThrowsAsync<NotSupportedException>(base.HammingDistance);

    // Faro has no L1 metric.
    public override Task ManhattanDistance() => Assert.ThrowsAsync<NotSupportedException>(base.ManhattanDistance);

    public new class Fixture : DistanceFunctionTests<int>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
