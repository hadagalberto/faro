using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VectorData.ConformanceTests;

namespace Faro.VectorData.ConformanceTests;

public sealed class FaroDependencyInjectionTests
    : DependencyInjectionTests<FaroVectorStore, FaroVectorStoreCollection<string, DependencyInjectionTests<string>.Record>, string, DependencyInjectionTests<string>.Record>,
      IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "faro-di-" + Guid.NewGuid().ToString("N"));

    public FaroDependencyInjectionTests() => Directory.CreateDirectory(_directory);

    public override IEnumerable<Func<IServiceCollection, object?, ServiceLifetime, IServiceCollection>> StoreDelegates =>
    [
        // A .faro file opened once by the container and shared by every store instance.
        (services, serviceKey, lifetime) => serviceKey is null
            ? services.AddFaroVectorStore(NewPath(), lifetime: lifetime)
            : services.AddKeyedFaroVectorStore(serviceKey, NewPath(), lifetime: lifetime),

        // A database supplied by the application.
        (services, serviceKey, lifetime) => serviceKey is null
            ? services.AddFaroVectorStore(_ => SharedInMemoryDatabase, lifetime: lifetime)
            : services.AddKeyedFaroVectorStore(serviceKey, _ => SharedInMemoryDatabase, lifetime: lifetime),
    ];

    public override IEnumerable<Func<IServiceCollection, object?, string, ServiceLifetime, IServiceCollection>> CollectionDelegates =>
    [
        (services, serviceKey, name, lifetime) => serviceKey is null
            ? services.AddFaroCollection<string, Record>(name, NewPath(), lifetime: lifetime)
            : services.AddKeyedFaroCollection<string, Record>(serviceKey, name, NewPath(), lifetime: lifetime),

        (services, serviceKey, name, lifetime) => serviceKey is null
            ? services.AddFaroCollection<string, Record>(name, _ => SharedInMemoryDatabase, lifetime: lifetime)
            : services.AddKeyedFaroCollection<string, Record>(serviceKey, name, _ => SharedInMemoryDatabase, lifetime: lifetime),
    ];

    private static FaroDb SharedInMemoryDatabase { get; } = FaroDb.InMemory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A database still open on some platform; the temp directory is cleaned up later.
        }
    }

    // The registrations take their settings as arguments, not from configuration.
    protected override void PopulateConfiguration(ConfigurationManager configuration, object? serviceKey = null)
    {
    }

    private string NewPath() => Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".faro");
}
