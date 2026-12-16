using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.ModelTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests.ModelTests;

public class FaroBasicModelTests(FaroBasicModelTests.Fixture fixture)
    : BasicModelTests<string>(fixture), IClassFixture<FaroBasicModelTests.Fixture>
{
    public new class Fixture : BasicModelTests<string>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
