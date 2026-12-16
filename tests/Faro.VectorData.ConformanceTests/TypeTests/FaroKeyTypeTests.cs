using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.TypeTests;
using Xunit;

namespace Faro.VectorData.ConformanceTests.TypeTests;

public class FaroKeyTypeTests(FaroKeyTypeTests.Fixture fixture)
    : KeyTypeTests(fixture), IClassFixture<FaroKeyTypeTests.Fixture>
{
    // Guid is covered by the base class; these are Faro's other key types.
    [Fact]
    public virtual Task Int() => Test(8, 9, supportsAutoGeneration: false);

    [Fact]
    public virtual Task Long() => Test(8L, 9L, supportsAutoGeneration: false);

    [Fact]
    public virtual Task String() => Test("foo", "bar", supportsAutoGeneration: false);

    public new class Fixture : KeyTypeTests.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;
    }
}
