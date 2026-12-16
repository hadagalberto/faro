using Microsoft.Extensions.VectorData;
using Xunit;

namespace Faro.VectorData.Tests;

public sealed class AuditVectorDataTests
{
    [Fact]
    public async Task DistanceSearchUsesEuclideanUnitsAndInclusiveMaximumThreshold()
    {
        // VectorData 11.0.0, VectorSearchOptions.ScoreThreshold and DistanceFunction.EuclideanDistance:
        // https://learn.microsoft.com/dotnet/api/microsoft.extensions.vectordata.vectorsearchoptions-1.scorethreshold
        using var store = FaroVectorStore.InMemory(Fixtures.Options());
        var definition = new VectorStoreCollectionDefinition
        {
            Properties =
            [
                new VectorStoreKeyProperty(nameof(Article.Id), typeof(string)),
                new VectorStoreVectorProperty(nameof(Article.Vector), typeof(float[]), 4)
                {
                    DistanceFunction = DistanceFunction.EuclideanDistance,
                },
            ],
        };
        var collection = store.GetCollection<string, Article>("distances", definition);
        await collection.UpsertAsync(new Article { Id = "near", Vector = [3, 4, 0, 0] });
        await collection.UpsertAsync(new Article { Id = "far", Vector = [0, 6, 0, 0] });
        var hits = new List<VectorSearchResult<Article>>();
        await foreach (var hit in collection.SearchAsync(new float[4], 2,
                           new VectorSearchOptions<Article> { ScoreThreshold = 5 }))
        {
            hits.Add(hit);
        }

        var nearest = Assert.Single(hits);
        Assert.Equal("near", nearest.Record.Id);
        Assert.Equal(5, nearest.Score); // 3–4–5 right triangle
    }

    [Fact]
    public async Task OrderByAppliesBeforeSkipAndTop()
    {
        // https://learn.microsoft.com/dotnet/ai/vector-stores/manage-data#filter-options
        using var store = FaroVectorStore.InMemory(Fixtures.Options());
        var collection = store.GetCollection<string, Article>("articles");
        await collection.UpsertAsync(new Article { Id = "old", Year = 2020, Vector = [1, 0, 0, 0] });
        await collection.UpsertAsync(new Article { Id = "older", Year = 2019, Vector = [1, 0, 0, 0] });
        await collection.UpsertAsync(new Article { Id = "second", Year = 2022, Vector = [1, 0, 0, 0] });
        await collection.UpsertAsync(new Article { Id = "first", Year = 2024, Vector = [1, 0, 0, 0] });
        var options = new FilteredRecordRetrievalOptions<Article>
        {
            OrderBy = order => order.Descending(a => a.Year),
            Skip = 1,
        };
        var results = new List<Article>();
        await foreach (Article article in collection.GetAsync(_ => true, 1, options))
        {
            results.Add(article);
        }

        Assert.Equal("second", Assert.Single(results).Id);
    }
}
