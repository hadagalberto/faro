using Microsoft.Extensions.VectorData;
using Xunit;

namespace Faro.VectorData.Tests;

public sealed class StoredRecordTests
{
    private static readonly Guid PatientA = new("603840bf-cf91-4521-8b8e-8b6a2e75910a");
    private static readonly Guid PatientB = new("e9a97807-8cf0-4741-8ce3-82df676ca0f0");

    [Fact]
    public async Task DateTimeGuidAndDecimalFields_roundTripThroughReopenWithoutARegisteredSerializer()
    {
        string directory = Path.Combine(Path.GetTempPath(), "faro-vd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "appointments.faro");
        Appointment first = Appointment.Create(1, PatientA, new DateTime(2020, 1, 1, 12, 30, 45), TimeSpan.FromHours(2));
        Appointment second = Appointment.Create(2, PatientB, new DateTime(2021, 2, 3, 13, 40, 55, DateTimeKind.Utc), TimeSpan.FromHours(-3));
        try
        {
            using (var store = new FaroVectorStore(path))
            {
                var collection = store.GetCollection<Guid, Appointment>("appointments");
                await collection.UpsertAsync([first, second]);
            }

            using var reopened = new FaroVectorStore(path);
            var loaded = reopened.GetCollection<Guid, Appointment>("appointments");

            Appointment? record = await loaded.GetAsync(first.Id, new RecordRetrievalOptions { IncludeVectors = true });
            Assert.NotNull(record);
            first.AssertEqual(record);
            Assert.Equal(DateTimeKind.Unspecified, record.StartsAt.Kind);
            Assert.Equal(DateTimeKind.Utc, (await loaded.GetAsync(second.Id))!.StartsAt.Kind);

            Assert.Equal([first.Id], await KeysAsync(loaded, a => a.PatientId == PatientA));
            Assert.Equal([second.Id], await KeysAsync(loaded, a => a.StartsAt > new DateTime(2020, 6, 1)));
            Assert.Equal([first.Id], await KeysAsync(loaded, a => a.BookedAt == first.BookedAt));
            Assert.Equal([second.Id], await KeysAsync(loaded, a => a.Day >= new DateOnly(2021, 1, 1)));
            Assert.Equal([first.Id], await KeysAsync(loaded, a => a.Time < new TimeOnly(13, 0)));
            Assert.Equal([second.Id], await KeysAsync(loaded, a => a.Price == 20.25m));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TypedAndDynamicCollections_shareRecordsWithDeclaredTypes()
    {
        using var store = FaroVectorStore.InMemory();
        var typed = store.GetCollection<Guid, Appointment>("appointments");
        Appointment appointment = Appointment.Create(1, PatientA, new DateTime(2020, 1, 1, 12, 30, 45), TimeSpan.FromHours(2));
        await typed.UpsertAsync(appointment);

        var dynamicCollection = store.GetDynamicCollection("appointments", Appointment.Definition());
        Dictionary<string, object?>? record = await dynamicCollection.GetAsync(appointment.Id);

        Assert.NotNull(record);
        Assert.Equal(appointment.Id, Assert.IsType<Guid>(record[nameof(Appointment.Id)]));
        Assert.Equal(appointment.StartsAt, Assert.IsType<DateTime>(record[nameof(Appointment.StartsAt)]));
        Assert.Equal(appointment.Price, Assert.IsType<decimal>(record[nameof(Appointment.Price)]));
        Assert.False(record.ContainsKey(nameof(Appointment.Vector)));

        var hits = new List<VectorSearchResult<Dictionary<string, object?>>>();
        await foreach (var hit in dynamicCollection.SearchAsync(
                           new ReadOnlyMemory<float>([1, 0]), 1,
                           new VectorSearchOptions<Dictionary<string, object?>>
                           {
                               Filter = r => (Guid)r[nameof(Appointment.PatientId)]! == PatientA,
                           }))
        {
            hits.Add(hit);
        }

        Assert.Equal(appointment.Id, Assert.Single(hits).Record[nameof(Appointment.Id)]);
    }

    [Fact]
    public async Task ReturnedRecords_areCopiesOfTheStoredRecord()
    {
        using var store = FaroVectorStore.InMemory();
        var collection = store.GetCollection<string, Article>("articles");
        Article article = Fixtures.Article("a", "acme", 2020, true, ["ai"], "text", [1, 0, 0, 0]);
        await collection.UpsertAsync(article);

        Article? withoutVectors = await collection.GetAsync("a");
        Assert.NotNull(withoutVectors);
        Assert.Empty(withoutVectors.Vector);
        Assert.Equal([1f, 0f, 0f, 0f], article.Vector);

        withoutVectors.Tenant = "changed";
        withoutVectors.Tags[0] = "changed";
        Article? reloaded = await collection.GetAsync("a", new RecordRetrievalOptions { IncludeVectors = true });
        Assert.NotNull(reloaded);
        Assert.Equal("acme", reloaded.Tenant);
        Assert.Equal(["ai"], reloaded.Tags);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vector);
    }

    [Fact]
    public async Task Collections_areCreatedByEnsureOrByTheFirstUpsert()
    {
        using var store = FaroVectorStore.InMemory();
        var collection = store.GetCollection<string, Article>("articles");

        Assert.False(await collection.CollectionExistsAsync());
        Assert.Null(await collection.GetAsync("missing"));
        Assert.False(await collection.CollectionExistsAsync());

        await collection.UpsertAsync(Fixtures.Article("a", "acme", 2020, true, [], "text", [1, 0, 0, 0]));
        Assert.True(await collection.CollectionExistsAsync());
    }

    [Fact]
    public async Task GuidKeys_areGeneratedForEmptyKeys()
    {
        using var store = FaroVectorStore.InMemory();
        var collection = store.GetCollection<Guid, Appointment>("appointments");
        Appointment appointment = Appointment.Create(1, PatientA, new DateTime(2020, 1, 1), TimeSpan.Zero);
        appointment.Id = Guid.Empty;

        await collection.UpsertAsync(appointment);

        Assert.NotEqual(Guid.Empty, appointment.Id);
        Assert.NotNull(await collection.GetAsync(appointment.Id));
    }

    private static async Task<Guid[]> KeysAsync(
        VectorStoreCollection<Guid, Appointment> collection,
        System.Linq.Expressions.Expression<Func<Appointment, bool>> filter)
    {
        var keys = new List<Guid>();
        await foreach (Appointment appointment in collection.GetAsync(filter, 10))
        {
            keys.Add(appointment.Id);
        }

        return keys.ToArray();
    }
}

public sealed class Appointment
{
    [VectorStoreKey]
    public Guid Id { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public Guid PatientId { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public DateTime StartsAt { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public DateTimeOffset BookedAt { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public DateOnly Day { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public TimeOnly Time { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public decimal Price { get; set; }

    [VectorStoreVector(2)]
    public ReadOnlyMemory<float> Vector { get; set; }

    public static Appointment Create(int number, Guid patient, DateTime startsAt, TimeSpan offset) =>
        new()
        {
            Id = new Guid($"00000000-0000-0000-0000-{number:000000000000}"),
            PatientId = patient,
            StartsAt = startsAt,
            BookedAt = new DateTimeOffset(startsAt.Ticks - TimeSpan.TicksPerDay, offset),
            Day = DateOnly.FromDateTime(startsAt),
            Time = TimeOnly.FromDateTime(startsAt),
            Price = 10.5m * number - 0.75m * (number - 1),
            Vector = new ReadOnlyMemory<float>([1, number]),
        };

    public static VectorStoreCollectionDefinition Definition() =>
        new()
        {
            Properties =
            [
                new VectorStoreKeyProperty(nameof(Id), typeof(Guid)),
                new VectorStoreDataProperty(nameof(PatientId), typeof(Guid)) { IsIndexed = true },
                new VectorStoreDataProperty(nameof(StartsAt), typeof(DateTime)) { IsIndexed = true },
                new VectorStoreDataProperty(nameof(BookedAt), typeof(DateTimeOffset)) { IsIndexed = true },
                new VectorStoreDataProperty(nameof(Day), typeof(DateOnly)) { IsIndexed = true },
                new VectorStoreDataProperty(nameof(Time), typeof(TimeOnly)) { IsIndexed = true },
                new VectorStoreDataProperty(nameof(Price), typeof(decimal)) { IsIndexed = true },
                new VectorStoreVectorProperty(nameof(Vector), typeof(ReadOnlyMemory<float>), 2),
            ],
        };

    public void AssertEqual(Appointment other)
    {
        Assert.Equal(Id, other.Id);
        Assert.Equal(PatientId, other.PatientId);
        Assert.Equal(StartsAt, other.StartsAt);
        Assert.Equal(BookedAt, other.BookedAt);
        Assert.Equal(BookedAt.Offset, other.BookedAt.Offset);
        Assert.Equal(Day, other.Day);
        Assert.Equal(Time, other.Time);
        Assert.Equal(Price, other.Price);
        Assert.Equal(Vector.ToArray(), other.Vector.ToArray());
    }
}
