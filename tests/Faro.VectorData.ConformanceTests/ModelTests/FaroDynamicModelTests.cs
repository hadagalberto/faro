using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.ModelTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests.ModelTests;

public class FaroDynamicModelTests(FaroDynamicModelTests.Fixture fixture)
    : DynamicModelTests<string>(fixture), IClassFixture<FaroDynamicModelTests.Fixture>
{
    public new class Fixture : DynamicModelTests<string>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
