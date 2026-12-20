using System.Text.Json.Serialization;
using Faro.Filtering;
using Faro.Payload;
using Xunit;

namespace Faro.Tests.Filtering;

public sealed partial class MmrSearchTests
{
    public sealed record Chunk(string Topic, string Text);

    [JsonSerializable(typeof(Chunk))]
    private sealed partial class ChunkContext : JsonSerializerContext;

    private static PayloadSchema<Chunk> Schema() =>
        new PayloadSchema<Chunk>()
            .Keyword("topic", c => c.Topic)
            .FullText("text", c => c.Text);

    [Fact]
    public void SearchMmr_PromotesDiverseResultOverNearDuplicates()
    {
        var collection = new FaroCollection<Chunk>(
            Schema(),
            new SourceGenPayloadSerializer<Chunk>(ChunkContext.Default.Chunk),
            new HnswOptions { Dimensions = 4, Distance = Distance.Cosine, Seed = 7 });

        // Query sits between a cluster of near-duplicate vectors and a distinct relevant vector.
        // Plain search returns two near-duplicates; MMR at lambda=0.5 picks the closest hit first
        // and promotes the diverse vector second.
        float[] query = [0.85f, 0.5268f, 0.0f, 0.0f];
        int dup1 = collection.Add([0.93f, 0.3676f, 0.0f, 0.0f], new Chunk("a", "dup1"));
        int dup2 = collection.Add([0.94f, 0.3412f, 0.0f, 0.0f], new Chunk("a", "dup2"));
        int dup3 = collection.Add([0.95f, 0.3122f, 0.0f, 0.0f], new Chunk("a", "dup3"));
        int diverse = collection.Add([0.50f, 0.8660f, 0.0f, 0.0f], new Chunk("b", "diverse"));

        SearchResult[] plain = collection.Search(query, k: 2);
        Assert.Equal([dup1, dup2], plain.Select(h => h.Id).ToArray());

        SearchResult[] mmr = collection.SearchMmr(query, k: 2, lambda: 0.5, fetchK: 4);
        Assert.Equal(2, mmr.Length);
        Assert.Equal(dup1, mmr[0].Id);
        Assert.Equal(diverse, mmr[1].Id);

        // Lambda = 1.0 degenerates to standard relevance ranking.
        SearchResult[] pureRelevance = collection.SearchMmr(query, k: 3, lambda: 1.0, fetchK: 4);
        Assert.Equal([dup1, dup2, dup3], pureRelevance.Select(h => h.Id).ToArray());
    }

    [Theory]
    [InlineData(Distance.Cosine)]
    [InlineData(Distance.DotProduct)]
    [InlineData(Distance.Euclidean)]
    [InlineData(Distance.Hamming)]
    public void SearchMmr_SupportsAllDistanceMetrics(Distance distance)
    {
        var collection = new FaroCollection<Chunk>(
            Schema(),
            new SourceGenPayloadSerializer<Chunk>(ChunkContext.Default.Chunk),
            new HnswOptions { Dimensions = 8, Distance = distance, Seed = 11 });

        int a = collection.Add([1, 1, 1, 1, 1, 1, 1, 1], new Chunk("t1", "a"));
        int b = collection.Add([1, 1, 1, 1, 1, 1, 1, 0.99f], new Chunk("t1", "b"));
        int c = collection.Add([1, 1, 1, 1, -1, -1, -1, -1], new Chunk("t2", "c"));

        SearchResult[] hits = collection.SearchMmr([1, 1, 1, 1, 1, 1, 1, 1], k: 2, lambda: 0.3, fetchK: 3);
        Assert.Equal(2, hits.Length);
        Assert.Equal(a, hits[0].Id);
        Assert.Equal(c, hits[1].Id);
        Assert.NotEqual(b, hits[1].Id);
    }

    [Fact]
    public async Task FaroDbCollection_SearchMmr_WorksWithFiltersCheckpointAndReopen()
    {
        string root = Path.Combine(Path.GetTempPath(), "faro-mmr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string dbPath = Path.Combine(root, "mmr.faro");
            var options = new CollectionOptions<Chunk>
            {
                Dimensions = 4,
                Distance = Distance.Cosine,
                Index = new HnswOptions { Seed = 19 },
                Schema = Schema(),
                TypeInfo = ChunkContext.Default.Chunk,
            };

            using (FaroDb db = FaroDb.Open(dbPath))
            {
                FaroDbCollection<string, Chunk> docs = db.GetOrCreateCollection<string, Chunk>("chunks", options);
                docs.Upsert("dup-1", [0.93f, 0.3676f, 0.0f, 0.0f], new Chunk("rag", "first"));
                docs.Upsert("dup-2", [0.94f, 0.3412f, 0.0f, 0.0f], new Chunk("rag", "second"));
                docs.Upsert("diverse", [0.50f, 0.8660f, 0.0f, 0.0f], new Chunk("rag", "third"));
                docs.Upsert("other-topic", [0.85f, 0.5268f, 0.0f, 0.0f], new Chunk("other", "excluded"));
                db.Checkpoint();
            }

            using (FaroDb reopened = FaroDb.Open(dbPath))
            {
                FaroDbCollection<string, Chunk> docs = reopened.GetOrCreateCollection<string, Chunk>("chunks", new CollectionOptions<Chunk>
                {
                    Dimensions = 4,
                    Distance = Distance.Cosine,
                    Schema = Schema(),
                    TypeInfo = ChunkContext.Default.Chunk,
                });

                SearchHit<string>[] hits = await docs.SearchMmrAsync(
                    [0.85f, 0.5268f, 0.0f, 0.0f],
                    k: 2,
                    lambda: 0.5,
                    fetchK: 4,
                    filter: Filter.Eq("topic", "rag"),
                    cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(["dup-1", "diverse"], hits.Select(h => h.Key).ToArray());
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SearchMmr_ValidatesArguments()
    {
        var collection = new FaroCollection<Chunk>(
            Schema(),
            new SourceGenPayloadSerializer<Chunk>(ChunkContext.Default.Chunk),
            new HnswOptions { Dimensions = 4, Distance = Distance.Cosine });

        Assert.Throws<ArgumentOutOfRangeException>(() => collection.SearchMmr([1, 0, 0, 0], k: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => collection.SearchMmr([1, 0, 0, 0], k: 2, lambda: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => collection.SearchMmr([1, 0, 0, 0], k: 2, lambda: 1.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => collection.SearchMmr([1, 0, 0, 0], k: 2, lambda: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => collection.SearchMmr([1, 0, 0, 0], k: 5, fetchK: 3));
    }
}
