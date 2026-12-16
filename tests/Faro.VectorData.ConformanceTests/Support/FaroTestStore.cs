using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using VectorData.ConformanceTests.Support;

namespace Faro.VectorData.ConformanceTests.Support;

/// <summary>
/// One in-memory <see cref="FaroVectorStore"/> shared by the fixtures, as the suite expects. No
/// payload serializer is registered: records use the connector's model-driven JSON.
/// </summary>
internal sealed class FaroTestStore : TestStore
{
    private FaroTestStore()
    {
    }

    public static FaroTestStore Instance { get; } = new();

    /// <summary>A second store over the same database, with a store-level embedding generator.</summary>
    public VectorStore CreateVectorStore(IEmbeddingGenerator? embeddingGenerator) =>
        new FaroVectorStore(
            (FaroDb)DefaultVectorStore.GetService(typeof(FaroDb))!,
            new FaroVectorStoreOptions { EmbeddingGenerator = embeddingGenerator });

    protected override Task StartAsync()
    {
        DefaultVectorStore = FaroVectorStore.InMemory();
        return Task.CompletedTask;
    }
}
