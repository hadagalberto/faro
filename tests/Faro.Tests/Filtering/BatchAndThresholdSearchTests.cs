using System.Text.Json.Serialization;
using Faro.Filtering;
using Faro.Payload;
using Xunit;

namespace Faro.Tests.Filtering;

public sealed partial class BatchAndThresholdSearchTests
{
    public sealed record Note(string Category, int Priority);

    [JsonSerializable(typeof(Note))]
    private sealed partial class NoteContext : JsonSerializerContext;

    private static PayloadSchema<Note> Schema() =>
        new PayloadSchema<Note>()
            .Keyword("category", n => n.Category)
            .Numeric("priority", n => n.Priority);

    [Fact]
    public void FlatIndex_And_HnswIndex_SearchBatch_MatchSingleQueryResults()
    {
        var flat = new FlatIndex(new FlatOptions { Dimensions = 8, Distance = Distance.Cosine });
        var hnsw = new HnswIndex(new HnswOptions { Dimensions = 8, Distance = Distance.Cosine, Seed = 17 });
        var rng = new Random(17);

        for (int i = 0; i < 60; i++)
        {
            var v = Enumerable.Range(0, 8).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray();
            flat.Add(v);
            hnsw.Add(v);
        }

        float[][] queries = Enumerable.Range(0, 16)
            .Select(_ => Enumerable.Range(0, 8).Select(__ => (float)(rng.NextDouble() * 2 - 1)).ToArray())
            .ToArray();

        Assert.Empty(flat.SearchBatch([], 5));
        Assert.Empty(hnsw.SearchBatch([], 5));

        SearchResult[][] flatBatch = flat.SearchBatch(queries, k: 5);
        SearchResult[][] hnswBatch = hnsw.SearchBatch(queries, k: 5, efSearch: 64);

        Assert.Equal(queries.Length, flatBatch.Length);
        Assert.Equal(queries.Length, hnswBatch.Length);
        for (int i = 0; i < queries.Length; i++)
        {
            Assert.Equal(flat.Search(queries[i], 5), flatBatch[i]);
            Assert.Equal(hnsw.Search(queries[i], 5, efSearch: 64), hnswBatch[i]);
        }
    }

    [Theory]
    [InlineData(Distance.Cosine)]
    [InlineData(Distance.Euclidean)]
    [InlineData(Distance.Hamming)]
    [InlineData(Distance.DotProduct)]
    public void ScoreThreshold_AppliesDirectionCorrectlyForEveryMetric(Distance distance)
    {
        var col = new FaroCollection<Note>(
            Schema(),
            new SourceGenPayloadSerializer<Note>(NoteContext.Default.Note),
            new HnswOptions { Dimensions = 4, Distance = distance, Seed = 5 });

        int exact = col.Add([1, 1, 1, 1], new Note("a", 1));
        int close = col.Add([1, 1, 1, -1], new Note("a", 2));
        int far = col.Add([-1, -1, -1, -1], new Note("a", 3));

        float[] query = [1, 1, 1, 1];
        SearchResult[] all = col.Search(query, k: 3);
        Assert.Equal(3, all.Length);
        Assert.Equal(exact, all[0].Id);

        // Use the middle hit's score as inclusive cutoff: must keep first 2 hits and exclude far.
        float cutoff = all[1].Score;
        SearchResult[] filtered = col.Search(query, k: 3, new FaroSearchOptions { ScoreThreshold = cutoff });
        Assert.Equal(2, filtered.Length);
        Assert.Equal(exact, filtered[0].Id);
        Assert.Equal(close, filtered[1].Id);
        Assert.DoesNotContain(filtered, h => h.Id == far);

        // Very strict cutoff excludes everything except exact match.
        SearchResult[] onlyExact = col.Search(query, k: 3, new FaroSearchOptions { ScoreThreshold = all[0].Score });
        Assert.Equal([exact], onlyExact.Select(h => h.Id).ToArray());
    }

    [Fact]
    public async Task FaroCollection_And_FaroDbCollection_SearchBatch_SupportFiltersAndThresholds()
    {
        using FaroDb db = FaroDb.InMemory();
        FaroDbCollection<string, Note> col = db.GetOrCreateCollection<string, Note>("notes", new CollectionOptions<Note>
        {
            Dimensions = 4,
            Distance = Distance.Cosine,
            Index = new HnswOptions { Seed = 23 },
            Schema = Schema(),
            TypeInfo = NoteContext.Default.Note,
        });

        col.Upsert("n1", [1, 0, 0, 0], new Note("work", 1));
        col.Upsert("n2", [0, 1, 0, 0], new Note("work", 2));
        col.Upsert("n3", [0.99f, 0.1f, 0, 0], new Note("personal", 3));
        col.Upsert("n4", [0, 0, 1, 0], new Note("work", 4));

        var options = new FaroSearchOptions
        {
            Filter = Filter.Eq("category", "work"),
            ScoreThreshold = 0.25f,
            EfSearch = 32,
        };

        float[][] queries =
        [
            [1, 0, 0, 0],
            [0, 1, 0, 0],
            [0, 0, 0, 1], // orthogonal to all work items -> threshold filters all out
        ];

        SearchHit<string>[][] batch = await col.SearchBatchAsync(
            queries, k: 3, options, TestContext.Current.CancellationToken);

        Assert.Equal(3, batch.Length);
        Assert.Equal(["n1"], batch[0].Select(h => h.Key).ToArray());
        Assert.Equal(["n2"], batch[1].Select(h => h.Key).ToArray());
        Assert.Empty(batch[2]);

        SearchHit<string>[] single = await col.SearchAsync(
            queries[0], k: 3, options, TestContext.Current.CancellationToken);
        Assert.Equal(batch[0], single);
    }

    [Fact]
    public void SearchBatch_And_ScoreThreshold_ValidateInputs()
    {
        var col = new FaroCollection<Note>(
            Schema(),
            new SourceGenPayloadSerializer<Note>(NoteContext.Default.Note),
            new HnswOptions { Dimensions = 4, Distance = Distance.Cosine });

        Assert.Throws<ArgumentNullException>(() => col.Search([1, 0, 0, 0], 1, (FaroSearchOptions)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            col.Search([1, 0, 0, 0], 1, new FaroSearchOptions { ScoreThreshold = float.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            col.Search([1, 0, 0, 0], 1, new FaroSearchOptions { ScoreThreshold = float.PositiveInfinity }));
        Assert.Throws<ArgumentNullException>(() => col.SearchBatch(null!, 1));
        Assert.Throws<ArgumentException>(() => col.SearchBatch([null!], 1));
        Assert.Throws<ArgumentException>(() => col.SearchBatch([[1, 0]], 1));
    }
}
