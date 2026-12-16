using VectorData.ConformanceTests;
using VectorData.ConformanceTests.ModelTests;

namespace Faro.VectorData.ConformanceTests;

public class FaroTestSuiteImplementationTests : TestSuiteImplementationTests
{
    protected override ICollection<Type> IgnoredTestBases { get; } =
    [
        // Faro.VectorData has no dependency injection extensions.
        typeof(DependencyInjectionTests<,,,>),
        typeof(DependencyInjectionTests<>),

        // Faro keeps one BM25 index per collection, so a record has at most one full-text
        // property; the suite's hybrid fixture declares two.
        typeof(HybridSearchTests<>),

        // A Faro collection indexes one vector per record.
        typeof(MultiVectorModelTests<>),

        // A Faro collection is a vector index: records need a vector property.
        typeof(NoVectorModelTests<>),
    ];
}
