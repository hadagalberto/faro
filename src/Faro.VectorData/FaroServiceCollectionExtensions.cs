using System.Diagnostics.CodeAnalysis;
using Faro;
using Faro.VectorData;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.VectorData;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers a <see cref="FaroVectorStore"/> or a <see cref="FaroVectorStoreCollection{TKey,TRecord}"/>
/// in an <see cref="IServiceCollection"/>.
/// </summary>
/// <remarks>
/// <para>
/// A Faro database file can be open only once at a time (it holds an exclusive lock), so the
/// overloads that take a path open the file once, as a singleton owned by the service provider,
/// and every store or collection registered with the same path shares it whatever its lifetime.
/// The <see cref="FaroOptions"/> of the first registration for a path are the ones used. Stores
/// and collections never dispose the database: the service provider closes it when it is disposed.
/// </para>
/// <para>
/// The overloads that take a database factory leave the database's lifetime to the caller,
/// typically a <see cref="FaroDb"/> registered as a singleton.
/// </para>
/// <para>
/// When the options carry no <see cref="FaroVectorStoreOptions.EmbeddingGenerator"/>, an
/// <see cref="IEmbeddingGenerator"/> registered in the container is used, resolved once per store
/// or collection instance.
/// </para>
/// </remarks>
public static class FaroServiceCollectionExtensions
{
    /// <summary>Registers a <see cref="FaroVectorStore"/> over a <c>.faro</c> file as <see cref="VectorStore"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="path">Path to the <c>.faro</c> file, opened (or created) on first use.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="databaseOptions">Faro database options for the file.</param>
    /// <param name="lifetime">The lifetime of the store.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddFaroVectorStore(
        this IServiceCollection services,
        string path,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        FaroOptions? databaseOptions = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton) =>
        AddKeyedFaroVectorStore(services, serviceKey: null, path, optionsProvider, databaseOptions, lifetime);

    /// <summary>Registers a keyed <see cref="FaroVectorStore"/> over a <c>.faro</c> file as <see cref="VectorStore"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The service key, or <see langword="null"/> for an unkeyed registration.</param>
    /// <param name="path">Path to the <c>.faro</c> file, opened (or created) on first use.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="databaseOptions">Faro database options for the file.</param>
    /// <param name="lifetime">The lifetime of the store.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddKeyedFaroVectorStore(
        this IServiceCollection services,
        object? serviceKey,
        string path,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        FaroOptions? databaseOptions = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
    {
        ArgumentNullException.ThrowIfNull(services);
        Func<IServiceProvider, FaroDb> database = RegisterDatabaseFile(services, path, databaseOptions);
        return AddKeyedFaroVectorStore(services, serviceKey, database, optionsProvider, lifetime);
    }

    /// <summary>Registers a <see cref="FaroVectorStore"/> over a database supplied by a factory as <see cref="VectorStore"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="databaseProvider">Returns the database; the store does not dispose it.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="lifetime">The lifetime of the store.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddFaroVectorStore(
        this IServiceCollection services,
        Func<IServiceProvider, FaroDb> databaseProvider,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton) =>
        AddKeyedFaroVectorStore(services, serviceKey: null, databaseProvider, optionsProvider, lifetime);

    /// <summary>Registers a keyed <see cref="FaroVectorStore"/> over a database supplied by a factory as <see cref="VectorStore"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The service key, or <see langword="null"/> for an unkeyed registration.</param>
    /// <param name="databaseProvider">Returns the database; the store does not dispose it.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="lifetime">The lifetime of the store.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddKeyedFaroVectorStore(
        this IServiceCollection services,
        object? serviceKey,
        Func<IServiceProvider, FaroDb> databaseProvider,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(databaseProvider);

        services.Add(new ServiceDescriptor(
            typeof(FaroVectorStore),
            serviceKey,
            (sp, _) => CreateStore(sp, databaseProvider, optionsProvider),
            lifetime));
        services.TryAdd(new ServiceDescriptor(
            typeof(VectorStore),
            serviceKey,
            static (sp, key) => sp.GetRequiredKeyedService<FaroVectorStore>(key),
            lifetime));
        return services;
    }

    /// <summary>
    /// Registers a <see cref="FaroVectorStoreCollection{TKey,TRecord}"/> over a <c>.faro</c> file, also
    /// as <see cref="VectorStoreCollection{TKey,TRecord}"/>, <see cref="IVectorSearchable{TRecord}"/> and
    /// <see cref="IKeywordHybridSearchable{TRecord}"/>.
    /// </summary>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The collection name.</param>
    /// <param name="path">Path to the <c>.faro</c> file, opened (or created) on first use.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="databaseOptions">Faro database options for the file.</param>
    /// <param name="lifetime">The lifetime of the collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    [RequiresDynamicCode("Attribute-based record models are built with reflection; the matching annotations are required by VectorData.Abstractions.")]
    [RequiresUnreferencedCode("Attribute-based record models are built with reflection; use GetDynamicCollection with an explicit definition for trimming.")]
    public static IServiceCollection AddFaroCollection<TKey, TRecord>(
        this IServiceCollection services,
        string name,
        string path,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        FaroOptions? databaseOptions = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TKey : notnull
        where TRecord : class =>
        AddKeyedFaroCollection<TKey, TRecord>(services, serviceKey: null, name, path, optionsProvider, databaseOptions, lifetime);

    /// <summary>
    /// Registers a keyed <see cref="FaroVectorStoreCollection{TKey,TRecord}"/> over a <c>.faro</c> file,
    /// also as <see cref="VectorStoreCollection{TKey,TRecord}"/>, <see cref="IVectorSearchable{TRecord}"/>
    /// and <see cref="IKeywordHybridSearchable{TRecord}"/>.
    /// </summary>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The service key, or <see langword="null"/> for an unkeyed registration.</param>
    /// <param name="name">The collection name.</param>
    /// <param name="path">Path to the <c>.faro</c> file, opened (or created) on first use.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="databaseOptions">Faro database options for the file.</param>
    /// <param name="lifetime">The lifetime of the collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    [RequiresDynamicCode("Attribute-based record models are built with reflection; the matching annotations are required by VectorData.Abstractions.")]
    [RequiresUnreferencedCode("Attribute-based record models are built with reflection; use GetDynamicCollection with an explicit definition for trimming.")]
    public static IServiceCollection AddKeyedFaroCollection<TKey, TRecord>(
        this IServiceCollection services,
        object? serviceKey,
        string name,
        string path,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        FaroOptions? databaseOptions = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TKey : notnull
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Func<IServiceProvider, FaroDb> database = RegisterDatabaseFile(services, path, databaseOptions);
        return AddKeyedFaroCollection<TKey, TRecord>(services, serviceKey, name, database, optionsProvider, lifetime);
    }

    /// <summary>
    /// Registers a <see cref="FaroVectorStoreCollection{TKey,TRecord}"/> over a database supplied by a
    /// factory, also as <see cref="VectorStoreCollection{TKey,TRecord}"/>,
    /// <see cref="IVectorSearchable{TRecord}"/> and <see cref="IKeywordHybridSearchable{TRecord}"/>.
    /// </summary>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The collection name.</param>
    /// <param name="databaseProvider">Returns the database; the collection does not dispose it.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="lifetime">The lifetime of the collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    [RequiresDynamicCode("Attribute-based record models are built with reflection; the matching annotations are required by VectorData.Abstractions.")]
    [RequiresUnreferencedCode("Attribute-based record models are built with reflection; use GetDynamicCollection with an explicit definition for trimming.")]
    public static IServiceCollection AddFaroCollection<TKey, TRecord>(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, FaroDb> databaseProvider,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TKey : notnull
        where TRecord : class =>
        AddKeyedFaroCollection<TKey, TRecord>(services, serviceKey: null, name, databaseProvider, optionsProvider, lifetime);

    /// <summary>
    /// Registers a keyed <see cref="FaroVectorStoreCollection{TKey,TRecord}"/> over a database supplied by
    /// a factory, also as <see cref="VectorStoreCollection{TKey,TRecord}"/>,
    /// <see cref="IVectorSearchable{TRecord}"/> and <see cref="IKeywordHybridSearchable{TRecord}"/>.
    /// </summary>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <typeparam name="TRecord">The record type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">The service key, or <see langword="null"/> for an unkeyed registration.</param>
    /// <param name="name">The collection name.</param>
    /// <param name="databaseProvider">Returns the database; the collection does not dispose it.</param>
    /// <param name="optionsProvider">Creates the store options; <see langword="null"/> for the defaults.</param>
    /// <param name="lifetime">The lifetime of the collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    [RequiresDynamicCode("Attribute-based record models are built with reflection; the matching annotations are required by VectorData.Abstractions.")]
    [RequiresUnreferencedCode("Attribute-based record models are built with reflection; use GetDynamicCollection with an explicit definition for trimming.")]
    public static IServiceCollection AddKeyedFaroCollection<TKey, TRecord>(
        this IServiceCollection services,
        object? serviceKey,
        string name,
        Func<IServiceProvider, FaroDb> databaseProvider,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TKey : notnull
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(databaseProvider);

        services.Add(new ServiceDescriptor(
            typeof(FaroVectorStoreCollection<TKey, TRecord>),
            serviceKey,
            (sp, _) => (FaroVectorStoreCollection<TKey, TRecord>)CreateStore(sp, databaseProvider, optionsProvider)
                .GetCollection<TKey, TRecord>(name),
            lifetime));
        services.TryAdd(new ServiceDescriptor(
            typeof(VectorStoreCollection<TKey, TRecord>),
            serviceKey,
            static (sp, key) => sp.GetRequiredKeyedService<FaroVectorStoreCollection<TKey, TRecord>>(key),
            lifetime));
        services.TryAdd(new ServiceDescriptor(
            typeof(IVectorSearchable<TRecord>),
            serviceKey,
            static (sp, key) => sp.GetRequiredKeyedService<FaroVectorStoreCollection<TKey, TRecord>>(key),
            lifetime));
        services.TryAdd(new ServiceDescriptor(
            typeof(IKeywordHybridSearchable<TRecord>),
            serviceKey,
            static (sp, key) => sp.GetRequiredKeyedService<FaroVectorStoreCollection<TKey, TRecord>>(key),
            lifetime));
        return services;
    }

    /// <summary>
    /// Registers the database file once per full path (a singleton the provider disposes) and returns
    /// a factory resolving it.
    /// </summary>
    private static Func<IServiceProvider, FaroDb> RegisterDatabaseFile(
        IServiceCollection services, string path, FaroOptions? databaseOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var key = new DatabaseFileKey(Path.GetFullPath(path));
        services.TryAddKeyedSingleton(key, (_, _) => FaroDb.Open(key.FullPath, databaseOptions));
        return sp => sp.GetRequiredKeyedService<FaroDb>(key);
    }

    private static FaroVectorStore CreateStore(
        IServiceProvider sp,
        Func<IServiceProvider, FaroDb> databaseProvider,
        Func<IServiceProvider, FaroVectorStoreOptions>? optionsProvider)
    {
        FaroDb database = databaseProvider(sp) ??
            throw new InvalidOperationException("The Faro database factory returned null.");

        // Clone so that resolving a generator from the container never changes options shared by
        // other registrations.
        FaroVectorStoreOptions options = optionsProvider?.Invoke(sp)?.Clone() ?? new FaroVectorStoreOptions();
        options.EmbeddingGenerator ??= sp.GetService<IEmbeddingGenerator>();
        return new FaroVectorStore(database, options, ownsDb: false);
    }

    /// <summary>Private key type, so the shared database never collides with the application's own registrations.</summary>
    private sealed record DatabaseFileKey(string FullPath);
}
