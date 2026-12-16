using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.ModelTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests.ModelTests;

public class FaroNoDataModelTests(FaroNoDataModelTests.Fixture fixture)
    : NoDataModelTests<long>(fixture), IClassFixture<FaroNoDataModelTests.Fixture>
{
    public new class Fixture : NoDataModelTests<long>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
