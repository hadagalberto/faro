using Faro.VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.Support;
using VectorData.ConformanceTests.TypeTests;
using Xunit;

namespace Faro.VectorData.ConformanceTests.TypeTests;

public class FaroDataTypeTests(FaroDataTypeTests.Fixture fixture)
    : DataTypeTests<string, DataTypeTests<string>.DefaultRecord>(fixture), IClassFixture<FaroDataTypeTests.Fixture>
{
    public new class Fixture : DataTypeTests<string, DataTypeTests<string>.DefaultRecord>.Fixture
    {
        public override TestStore TestStore => FaroTestStore.Instance;

        // string[] is stored and filtered by membership (tags), but the suite filters it by
        // whole-array equality, which Faro's tag index cannot evaluate.
        public override Type[] UnsupportedDefaultTypes { get; } = [typeof(string[])];

        // Null values are stored, but the payload index has no null marker to filter on.
        public override bool IsNullFilteringSupported => false;
    }
}
