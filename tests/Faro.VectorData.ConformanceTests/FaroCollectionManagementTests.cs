using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests;
using Xunit;

namespace Faro.VectorData.ConformanceTests;

public class FaroCollectionManagementTests(FaroFixture fixture)
    : CollectionManagementTests<string>(fixture), IClassFixture<FaroFixture>
{
}
