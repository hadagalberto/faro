using Faro.VectorData.ConformanceTests.Support;
using Microsoft.Extensions.VectorData;
using VectorData.ConformanceTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests;

public class FaroIndexKindTests(FaroIndexKindTests.Fixture fixture)
    : IndexKindTests<int>(fixture), IClassFixture<FaroIndexKindTests.Fixture>
{
    [Fact]
    public virtual Task Hnsw() => Test(IndexKind.Hnsw);

    public new class Fixture : IndexKindTests<int>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
