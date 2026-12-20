using System.Linq.Expressions;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace Faro.VectorData.Tests;

public sealed class NullFilterTests
{
    [Fact]
    public async Task NullComparisons_selectRecordsWhoseValueIsNull()
    {
        using var store = FaroVectorStore.InMemory();
        VectorStoreCollection<string, Note> collection = await FillAsync(store);

        Assert.Equal(["n"], await IdsAsync(collection, note => note.Owner == null));
        Assert.Equal(["a", "e"], await IdsAsync(collection, note => note.Owner != null));
        Assert.Equal(["n"], await IdsAsync(collection, note => note.Rank == null));
        Assert.Equal(["n"], await IdsAsync(collection, note => note.Pinned == null));
        Assert.Equal(["n"], await IdsAsync(collection, note => note.Labels == null));

        string? owner = null;
        Assert.Equal(["n"], await IdsAsync(collection, note => note.Owner == owner));
    }

    [Fact]
    public async Task NullValues_neverEqualTheTypeDefault()
    {
        using var store = FaroVectorStore.InMemory();
        VectorStoreCollection<string, Note> collection = await FillAsync(store);

        // Before null markers, a null int? was indexed as 0, a null bool? as false and a null
        // string as "", so these comparisons also returned the record with nulls.
        Assert.Equal(["e"], await IdsAsync(collection, note => note.Rank == 0));
        Assert.Equal(["e"], await IdsAsync(collection, note => note.Pinned == false));
        Assert.Equal(["e"], await IdsAsync(collection, note => note.Owner == ""));
        Assert.Equal(["a"], await IdsAsync(collection, note => note.Rank > 0));

        // As in LINQ to Objects, a negated comparison includes the null.
        Assert.Equal(["a", "n"], await IdsAsync(collection, note => note.Rank != 0));
        Assert.Equal(["e", "n"], await IdsAsync(collection, note => !(note.Rank > 0)));
    }

    [Fact]
    public async Task ContainsWithNull_includesRecordsWhoseValueIsNull()
    {
        using var store = FaroVectorStore.InMemory();
        VectorStoreCollection<string, Note> collection = await FillAsync(store);

        string?[] owners = ["ana", null];
        Assert.Equal(["a", "n"], await IdsAsync(collection, note => owners.Contains(note.Owner)));

        int?[] ranks = [null];
        Assert.Equal(["n"], await IdsAsync(collection, note => ranks.Contains(note.Rank)));
    }

    [Fact]
    public async Task NullMarkers_areRebuiltWhenTheFileIsReopened()
    {
        string path = Path.Combine(Path.GetTempPath(), "faro-null-" + Guid.NewGuid().ToString("N") + ".faro");
        try
        {
            using (var store = new FaroVectorStore(path))
            {
                await FillAsync(store);
            }

            using (var reopened = new FaroVectorStore(path))
            {
                VectorStoreCollection<string, Note> collection = reopened.GetCollection<string, Note>("notes");
                Assert.Equal(["n"], await IdsAsync(collection, note => note.Rank == null));
                Assert.Equal(["e"], await IdsAsync(collection, note => note.Rank == 0));
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
            {
                File.Delete(file);
            }
        }
    }

    private static async Task<VectorStoreCollection<string, Note>> FillAsync(FaroVectorStore store)
    {
        VectorStoreCollection<string, Note> collection = store.GetCollection<string, Note>("notes");
        await collection.UpsertAsync(
        [
            new Note { Id = "a", Owner = "ana", Rank = 3, Pinned = true, Labels = ["x"], Vector = [1, 0, 0, 0] },
            new Note { Id = "e", Owner = "", Rank = 0, Pinned = false, Labels = [], Vector = [0, 1, 0, 0] },
            new Note { Id = "n", Owner = null, Rank = null, Pinned = null, Labels = null, Vector = [0, 0, 1, 0] },
        ]);
        return collection;
    }

    private static async Task<string[]> IdsAsync(
        VectorStoreCollection<string, Note> collection, Expression<Func<Note, bool>> filter)
    {
        var ids = new List<string>();
        await foreach (Note note in collection.GetAsync(filter, 10))
        {
            ids.Add(note.Id);
        }

        ids.Sort(StringComparer.Ordinal);
        return ids.ToArray();
    }

    public sealed class Note
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsIndexed = true)]
        public string? Owner { get; set; }

        [VectorStoreData(IsIndexed = true)]
        public int? Rank { get; set; }

        [VectorStoreData(IsIndexed = true)]
        public bool? Pinned { get; set; }

        [VectorStoreData(IsIndexed = true)]
        public string[]? Labels { get; set; }

        [VectorStoreVector(4)]
        public float[] Vector { get; set; } = [];
    }
}
