using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests;
using VectorData.ConformanceTests.Support;
using Xunit;

namespace Faro.VectorData.ConformanceTests;

public class FaroFilterTests(FaroFilterTests.Fixture fixture)
    : FilterTests<int>(fixture), IClassFixture<FaroFilterTests.Fixture>
{
    // Faro's payload index has no null marker (a null string is indexed as an empty keyword), so a
    // comparison of a nullable field with null cannot be evaluated and is rejected.
    public override Task Equal_with_null_reference_type() =>
        Assert.ThrowsAsync<NotSupportedException>(base.Equal_with_null_reference_type);

    public override Task Equal_with_null_captured() =>
        Assert.ThrowsAsync<NotSupportedException>(base.Equal_with_null_captured);

    public override Task NotEqual_with_null_reference_type() =>
        Assert.ThrowsAsync<NotSupportedException>(base.NotEqual_with_null_reference_type);

    public override Task NotEqual_with_null_captured() =>
        Assert.ThrowsAsync<NotSupportedException>(base.NotEqual_with_null_captured);

    public new class Fixture : FilterTests<int>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
