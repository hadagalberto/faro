using VectorData.ConformanceTests.Support;

namespace Faro.VectorData.ConformanceTests.Support;

public class FaroFixture : VectorStoreFixture
{
    public override TestStore TestStore => FaroTestStore.Instance;
}
