using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests;

public class FaroFilterTests(FaroFilterTests.Fixture fixture)
    : FilterTests<int>(fixture), IClassFixture<FaroFilterTests.Fixture>
{
    public new class Fixture : FilterTests<int>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
