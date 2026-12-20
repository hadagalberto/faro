using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace Faro.VectorData.Tests;

public sealed class DependencyInjectionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "faro-di-" + Guid.NewGuid().ToString("N"));

    public DependencyInjectionTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task StoreAndCollectionOnTheSamePath_shareOneOpenDatabase()
    {
        string path = Path.Combine(_directory, "shared.faro");
        var services = new ServiceCollection();
        services.AddFaroVectorStore(path, lifetime: ServiceLifetime.Transient);
        services.AddFaroCollection<string, Article>("articles", path, _ => Fixtures.Options(), lifetime: ServiceLifetime.Scoped);

        using (ServiceProvider provider = services.BuildServiceProvider())
        {
            using (IServiceScope scope = provider.CreateScope())
            {
                var collection = scope.ServiceProvider.GetRequiredService<VectorStoreCollection<string, Article>>();
                await Fixtures.FillAsync(collection);
            }

            // The file is opened once (its lock would reject a second open) and stays open across scopes.
            VectorStore store = provider.GetRequiredService<VectorStore>();
            Assert.True(await store.CollectionExistsAsync("articles"));
            Assert.Same(provider.GetRequiredService<FaroVectorStore>().GetService(typeof(FaroDb)),
                provider.GetRequiredService<FaroVectorStore>().GetService(typeof(FaroDb)));
        }

        // Disposing the provider closed the database, so the file can be opened again.
        using var reopened = new FaroVectorStore(path, options: Fixtures.Options());
        var articles = reopened.GetCollection<string, Article>("articles");
        Assert.NotNull(await articles.GetAsync("a"));
    }

    [Fact]
    public void DatabaseFromAFactory_isNotDisposedByTheStore()
    {
        using FaroDb database = FaroDb.InMemory();
        var services = new ServiceCollection();
        services.AddKeyedFaroVectorStore("docs", _ => database, lifetime: ServiceLifetime.Transient);

        using (ServiceProvider provider = services.BuildServiceProvider())
        {
            var store = provider.GetRequiredKeyedService<VectorStore>("docs");
            Assert.Same(database, store.GetService(typeof(FaroDb)));
            Assert.Null(provider.GetService<VectorStore>());
        }

        // Still usable after the provider (and every store it created) was disposed.
        Assert.NotNull(database.CollectionNames);
    }

    [Fact]
    public void OptionsFromTheProvider_areNotChangedByTheContainerGenerator()
    {
        var options = new FaroVectorStoreOptions();
        var services = new ServiceCollection();
        services.AddFaroVectorStore(_ => FaroDb.InMemory(), _ => options);

        using ServiceProvider provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<FaroVectorStore>();

        Assert.Null(options.EmbeddingGenerator);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Left for the OS temp cleanup.
        }
    }
}
