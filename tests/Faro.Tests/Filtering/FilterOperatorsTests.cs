using System.Text.Json.Serialization;
using Faro.Filtering;
using Faro.Payload;
using Xunit;

namespace Faro.Tests.Filtering;

public sealed partial class FilterOperatorsTests
{
    public sealed record Doc(string? Tenant, string[]? Tags, double? Score, bool Active);

    [JsonSerializable(typeof(Doc))]
    private sealed partial class DocContext : JsonSerializerContext;

    private static FaroCollection<Doc> CreateCollection(int dim = 4)
    {
        var schema = new PayloadSchema<Doc>()
            .Keyword("tenant", d => d.Tenant)
            .Tags("tags", d => d.Tags)
            .Numeric("score", d => d.Score)
            .Bool("active", d => d.Active);

        return new FaroCollection<Doc>(
            schema,
            new SourceGenPayloadSerializer<Doc>(DocContext.Default.Doc),
            new HnswOptions { Dimensions = dim, Distance = Distance.Cosine, Seed = 42 });
    }

    [Fact]
    public void Prefix_MatchesKeywordAndTags_BothIndexAndTraversal()
    {
        FaroCollection<Doc> docs = CreateCollection();
        int a = docs.Add([1, 0, 0, 0], new Doc("acme-us", ["ml-rag", "prod"], 10, true));
        int b = docs.Add([0.99f, 0.1f, 0, 0], new Doc("acme-eu", ["ml-eval", "dev"], 20, true));
        int c = docs.Add([0.98f, 0.2f, 0, 0], new Doc("globex", ["infra"], 30, false));
        int d = docs.Add([0.97f, 0.3f, 0, 0], new Doc("", [], 40, false));
        int e = docs.Add([0.96f, 0.4f, 0, 0], new Doc(null, null, 50, false));

        // Force exact-candidates path and filtered-traversal path to verify index & Matches agree.
        foreach (double threshold in new[] { 1.0, 0.0001 })
        {
            docs.Planner = new SearchPlanner(threshold, 512);

            int[] acme = docs.Search([1, 0, 0, 0], 10, Filter.Prefix("tenant", "acme-"))
                .Select(h => h.Id).OrderBy(id => id).ToArray();
            Assert.Equal([a, b], acme);

            int[] ml = docs.Search([1, 0, 0, 0], 10, Filter.Prefix("tags", "ml-"))
                .Select(h => h.Id).OrderBy(id => id).ToArray();
            Assert.Equal([a, b], ml);

            // Empty prefix on keyword matches every non-null keyword (including "", excluding null).
            int[] nonNullTenant = docs.Search([1, 0, 0, 0], 10, Filter.Prefix("tenant", ""))
                .Select(h => h.Id).OrderBy(id => id).ToArray();
            Assert.Equal([a, b, c, d], nonNullTenant);

            // Prefix is ordinal (case-sensitive).
            Assert.Empty(docs.Search([1, 0, 0, 0], 10, Filter.Prefix("tenant", "ACME-")));
        }

        Assert.True(e >= 0);
    }

    [Fact]
    public void AllTags_RequiresEveryTag_AndRejectsWrongFieldKind()
    {
        FaroCollection<Doc> docs = CreateCollection();
        int a = docs.Add([1, 0, 0, 0], new Doc("t", ["rag", "dotnet", "aot"], 1, true));
        int b = docs.Add([0.99f, 0.1f, 0, 0], new Doc("t", ["rag", "dotnet"], 2, true));
        int c = docs.Add([0.98f, 0.2f, 0, 0], new Doc("t", ["rag"], 3, true));

        foreach (double threshold in new[] { 1.0, 0.0001 })
        {
            docs.Planner = new SearchPlanner(threshold, 512);

            int[] ragAndDotnet = docs.Search([1, 0, 0, 0], 10, Filter.AllTags("tags", "rag", "dotnet", "rag"))
                .Select(h => h.Id).OrderBy(id => id).ToArray();
            Assert.Equal([a, b], ragAndDotnet);

            int[] allThree = docs.Search([1, 0, 0, 0], 10, Filter.AllTags("tags", "aot", "rag", "dotnet"))
                .Select(h => h.Id).OrderBy(id => id).ToArray();
            Assert.Equal([a], allThree);

            Assert.Empty(docs.Search([1, 0, 0, 0], 10, Filter.AllTags("tags", "rag", "missing")));
        }

        Assert.True(c >= 0);

        ArgumentException wrongKind = Assert.Throws<ArgumentException>(() =>
            docs.Search([1, 0, 0, 0], 5, Filter.AllTags("tenant", "t")));
        Assert.Contains("Tag", wrongKind.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exists_DistinguishesPresentFromNullOrEmpty_AndSupportsNegation()
    {
        FaroCollection<Doc> docs = CreateCollection();
        int full = docs.Add([1, 0, 0, 0], new Doc("acme", ["ai"], 42.0, true));
        int nullFields = docs.Add([0.99f, 0.1f, 0, 0], new Doc(null, ["ai"], null, false));
        int emptyKeyword = docs.Add([0.98f, 0.2f, 0, 0], new Doc("", null, 7.5, false));

        foreach (double threshold in new[] { 1.0, 0.0001 })
        {
            docs.Planner = new SearchPlanner(threshold, 512);

            Assert.Equal(
                [full, emptyKeyword],
                docs.Search([1, 0, 0, 0], 10, Filter.Exists("tenant")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [nullFields],
                docs.Search([1, 0, 0, 0], 10, !Filter.Exists("tenant")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [nullFields],
                docs.Search([1, 0, 0, 0], 10, Filter.IsNull("tenant")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [full, nullFields],
                docs.Search([1, 0, 0, 0], 10, Filter.Exists("tags")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [full, emptyKeyword],
                docs.Search([1, 0, 0, 0], 10, Filter.Exists("score")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [nullFields],
                docs.Search([1, 0, 0, 0], 10, Filter.IsNull("score")).Select(h => h.Id).OrderBy(id => id).ToArray());

            Assert.Equal(
                [full, nullFields, emptyKeyword],
                docs.Search([1, 0, 0, 0], 10, Filter.Exists("active")).Select(h => h.Id).OrderBy(id => id).ToArray());
        }
    }

    [Fact]
    public void Vacuum_PreservesNullPayloadIndexes()
    {
        using FaroDb db = FaroDb.InMemory();
        FaroDbCollection<string, Doc> col = db.GetOrCreateCollection<string, Doc>("docs", new CollectionOptions<Doc>
        {
            Dimensions = 4,
            Distance = Distance.Cosine,
            Index = new HnswOptions { Seed = 42 },
            Schema = new PayloadSchema<Doc>()
                .Keyword("tenant", d => d.Tenant)
                .Numeric("score", d => d.Score)
                .Bool("active", d => d.Active),
            TypeInfo = DocContext.Default.Doc,
        });

        col.Upsert("drop", [1, 0, 0, 0], new Doc("a", null, 1.0, true));
        col.Upsert("null-doc", [0, 1, 0, 0], new Doc(null, null, null, false));
        col.Upsert("live-doc", [0, 0, 1, 0], new Doc("acme", null, 2.0, true));
        Assert.True(col.Delete("drop"));

        db.Vacuum();

        Assert.Equal(["null-doc"], col.GetByFilter(Filter.IsNull("tenant"), 10).Select(x => x.Key).ToArray());
        Assert.Equal(["null-doc"], col.GetByFilter(Filter.IsNull("score"), 10).Select(x => x.Key).ToArray());
        Assert.Equal(["live-doc"], col.GetByFilter(Filter.Exists("tenant"), 10).Select(x => x.Key).ToArray());
    }

    [Fact]
    public void NumericIndex_BinarySearchRange_MatchesBruteForceAcrossUpdatesAndRemovals()
    {
        var index = new NumericIndex();
        var truth = new Dictionary<int, double>();
        var rng = new Random(12345);

        for (int id = 0; id < 1500; id++)
        {
            double value = id == 10 ? -0.0 : Math.Round((rng.NextDouble() - 0.5) * 1000.0, 2);
            index.Add(id, value);
            truth[id] = value == 0.0 ? 0.0 : value;
        }

        // Remove every third entry to exercise key cleanup in _sortedKeys.
        for (int id = 0; id < 1500; id += 3)
        {
            index.Remove(id, truth[id]);
            truth.Remove(id);
        }

        // Verify -0.0 and +0.0 collapse cleanly.
        Assert.Equal(
            truth.Where(kv => kv.Value == 0.0).Select(kv => kv.Key).OrderBy(x => x).ToArray(),
            index.Get(-0.0).OrderBy(x => x).ToArray());

        (double Min, double Max, bool IncMin, bool IncMax)[] queries =
        [
            (-250.0, 250.0, true, true),
            (-250.0, 250.0, false, false),
            (0.0, 100.0, true, false),
            (450.0, 600.0, true, true),
            (-999.0, -600.0, true, true),
            (10.0, 10.0, true, true),
            (10.0, 10.0, false, true),
        ];

        foreach ((double min, double max, bool incMin, bool incMax) in queries)
        {
            int[] expected = truth
                .Where(kv => (incMin ? kv.Value >= min : kv.Value > min) &&
                             (incMax ? kv.Value <= max : kv.Value < max))
                .Select(kv => kv.Key)
                .OrderBy(x => x)
                .ToArray();

            int[] actual = index.Range(min, max, incMin, incMax).OrderBy(x => x).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void NewOperators_RejectInvalidArguments()
    {
        Assert.Throws<ArgumentException>(() => Filter.Prefix("", "a"));
        Assert.Throws<ArgumentNullException>(() => Filter.Prefix("tenant", null!));
        Assert.Throws<ArgumentException>(() => Filter.AllTags("tags"));
        Assert.Throws<ArgumentException>(() => Filter.AllTags("tags", "ok", null!));
        Assert.Throws<ArgumentException>(() => Filter.Exists(" "));
    }
}
