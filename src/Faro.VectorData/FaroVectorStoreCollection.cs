using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Faro.Filtering;
using Faro.Hybrid;
using Faro.Payload;
using Microsoft.Extensions.VectorData;
using Microsoft.Extensions.VectorData.ProviderServices;
using FaroFilter = Faro.Filtering.Filter;

namespace Faro.VectorData;

/// <summary>
/// A <see cref="VectorStoreCollection{TKey,TRecord}"/> backed by a Faro collection, including
/// <see cref="IKeywordHybridSearchable{TRecord}"/> for vector + BM25 retrieval.
/// </summary>
/// <remarks>
/// Getting a collection object does not create the collection: <see cref="EnsureCollectionExistsAsync"/>
/// or the first upsert does. Reads of a collection that does not exist return no records. Typed and
/// dynamic collection objects with the same schema share the same stored records.
/// </remarks>
public sealed class FaroVectorStoreCollection<TKey, TRecord> :
    VectorStoreCollection<TKey, TRecord>, IKeywordHybridSearchable<TRecord>
    where TKey : notnull
    where TRecord : class
{
    private readonly FaroVectorStore _store;
    private readonly string _name;
    private readonly CollectionModel _model;
    private readonly KeyPropertyModel _keyProperty;
    private readonly VectorPropertyModel _vectorProperty;
    private readonly DataPropertyModel? _textProperty;
    private readonly FaroRecordMapper _mapper;
    private readonly IReadOnlyDictionary<string, FieldKind> _fields;
    private readonly Distance _distance;
    private readonly string _distanceFunction;
    private readonly CollectionOptions<FaroStoredRecord> _faroOptions;

    private IFaroKeyedCollection<TKey>? _collection;
    private bool _deleted;

    internal FaroVectorStoreCollection(
        FaroVectorStore store,
        string name,
        CollectionModel model,
        FaroRecordMapper mapper,
        IPayloadSerializer<FaroStoredRecord> serializer,
        FaroVectorStoreOptions options)
    {
        _store = store;
        _name = name;
        _model = model;
        _mapper = mapper;
        _keyProperty = model.KeyProperty;
        _vectorProperty = model.VectorProperty;
        _textProperty = model.DataProperties.FirstOrDefault(property => property.IsFullTextIndexed);

        _distanceFunction = string.IsNullOrWhiteSpace(_vectorProperty.DistanceFunction)
            ? FaroVectorDataMapping.DefaultDistanceFunction(options.Index?.Distance ?? Distance.Cosine, name)
            : _vectorProperty.DistanceFunction!;
        FaroVectorDataMapping.ValidateIndexKind(_vectorProperty.IndexKind, name);
        _distance = FaroVectorDataMapping.ToDistance(_distanceFunction, name);

        PayloadSchema<FaroStoredRecord> schema = FaroSchemaFactory.Create(model, name);
        _fields = schema.FieldNames.ToDictionary(
            field => field,
            schema.KindOf,
            StringComparer.Ordinal);

        _faroOptions = new CollectionOptions<FaroStoredRecord>
        {
            Dimensions = _vectorProperty.Dimensions,
            Distance = _distance,
            Index = options.Index,
            Quantization = options.Quantization,
            Schema = schema,
            Serializer = serializer,
            DefaultEfSearch = options.DefaultEfSearch,
        };
    }

    /// <inheritdoc />
    public override string Name => _name;

    /// <inheritdoc />
    public override Task<bool> CollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_store.Database.CollectionNames.Contains(_name));
    }

    /// <inheritdoc />
    public override Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _deleted = false;
        _ = RequireCollection();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task EnsureCollectionDeletedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _store.Database.DeleteCollection(_name);
        _collection = null;
        _deleted = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task<TRecord?> GetAsync(
        TKey key, RecordRetrievalOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        bool includeVectors = IncludeVectors(options?.IncludeVectors ?? false);
        IFaroKeyedCollection<TKey>? collection = TryGetCollection();
        if (collection is null || !collection.TryGet(key, out FaroStoredRecord? stored) || stored is null)
        {
            return Task.FromResult<TRecord?>(null);
        }

        return Task.FromResult<TRecord?>(_mapper.ToRecord<TRecord>(stored, includeVectors));
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<TRecord> GetAsync(
        Expression<Func<TRecord, bool>> filter,
        int top,
        FilteredRecordRetrievalOptions<TRecord>? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(top);
        if (options?.Skip is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Skip must not be negative.");
        }

        bool includeVectors = IncludeVectors(options?.IncludeVectors ?? false);
        FaroFilter faroFilter = Translate(filter);
        int skip = options?.Skip ?? 0;
        cancellationToken.ThrowIfCancellationRequested();
        IFaroKeyedCollection<TKey>? collection = TryGetCollection();
        if (collection is null)
        {
            return ToAsyncEnumerable(Enumerable.Empty<TRecord>(), cancellationToken);
        }

        var rows = new List<(TKey Key, FaroStoredRecord Record)>(
            collection.GetByFilter(faroFilter, options?.OrderBy is not null ? int.MaxValue : AddSkip(top, skip)));

        if (options?.OrderBy is { } orderBy)
        {
            SortRows(rows, orderBy(new FilteredRecordRetrievalOptions<TRecord>.OrderByDefinition()).Values);
        }

        return ToAsyncEnumerable(
            rows.Skip(skip).Take(top).Select(row => _mapper.ToRecord<TRecord>(row.Record, includeVectors)),
            cancellationToken);
    }

    /// <inheritdoc />
    public override Task DeleteAsync(TKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        TryGetCollection()?.Delete(key);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task UpsertAsync(TRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        (TKey key, float[] vector, FaroStoredRecord stored) =
            await PrepareAsync(record, cancellationToken).ConfigureAwait(false);
        RequireCollection().Upsert(key, vector, stored);
    }

    /// <inheritdoc />
    public override async Task UpsertAsync(
        IEnumerable<TRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        var prepared = new List<(TKey Key, float[] Vector, FaroStoredRecord Record)>();
        foreach (TRecord record in records)
        {
            if (record is null)
            {
                throw new VectorStoreException("a batch cannot contain null records")
                {
                    VectorStoreSystemName = "faro",
                    CollectionName = _name,
                };
            }

            prepared.Add(await PrepareAsync(record, cancellationToken).ConfigureAwait(false));
        }

        if (prepared.Count > 0)
        {
            RequireCollection().UpsertBatch(prepared);
        }
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<VectorSearchResult<TRecord>> SearchAsync<TInput>(
        TInput searchValue,
        int top,
        VectorSearchOptions<TRecord>? options = null,
        CancellationToken cancellationToken = default) =>
        SearchCoreAsync(searchValue, top, options, cancellationToken);

    IAsyncEnumerable<VectorSearchResult<TRecord>> IKeywordHybridSearchable<TRecord>.HybridSearchAsync<TInput>(
        TInput searchValue,
        ICollection<string> keywords,
        int top,
        HybridSearchOptions<TRecord>? options,
        CancellationToken cancellationToken) =>
        HybridSearchCoreAsync(searchValue, keywords, top, options, cancellationToken);

    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(VectorStoreCollectionMetadata))
        {
            return new VectorStoreCollectionMetadata
            {
                VectorStoreSystemName = "faro",
                VectorStoreName = _store.Database.Path ?? "in-memory",
                CollectionName = _name,
            };
        }

        if (serviceType == typeof(VectorStoreMetadata))
        {
            return _store.GetService(serviceType, serviceKey);
        }

        return null;
    }

    private async IAsyncEnumerable<VectorSearchResult<TRecord>> SearchCoreAsync<TInput>(
        TInput searchValue,
        int top,
        VectorSearchOptions<TRecord>? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(top);
        if (options?.Skip is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Skip must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        VectorPropertyModel vectorProperty = _model.GetVectorPropertyOrSingle(
            options ?? new VectorSearchOptions<TRecord>());
        EnsureKnownVectorProperty(vectorProperty);
        bool includeVectors = IncludeVectors(options?.IncludeVectors ?? false);

        float[] vector = await FaroVectorConverter.ToSearchVectorAsync(
            searchValue, vectorProperty, _name, cancellationToken).ConfigureAwait(false);
        FaroFilter filter = options?.Filter is null ? FaroFilter.All : Translate(options.Filter);
        IFaroKeyedCollection<TKey>? collection = TryGetCollection();
        if (collection is null)
        {
            yield break;
        }

        SearchHit<TKey>[] hits = collection.Search(vector, AddSkip(top, options?.Skip ?? 0), filter);

        foreach (VectorSearchResult<TRecord> result in Materialize(
                     collection, hits, options?.ScoreThreshold, options?.Skip ?? 0, top, includeVectors,
                     FaroVectorDataMapping.HigherIsBetter(_distanceFunction, _distance)))
        {
            yield return result;
        }
    }

    private async IAsyncEnumerable<VectorSearchResult<TRecord>> HybridSearchCoreAsync<TInput>(
        TInput searchValue,
        ICollection<string> keywords,
        int top,
        HybridSearchOptions<TRecord>? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(top);
        if (keywords.Count == 0)
        {
            throw new ArgumentException("hybrid search needs at least one keyword", nameof(keywords));
        }

        if (options?.Skip is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Skip must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_textProperty is null)
        {
            throw FaroVectorDataMapping.Unsupported(_name, "hybrid search without a full-text indexed field");
        }

        if (options?.AdditionalProperty is { } textSelector)
        {
            DataPropertyModel selected = _model.GetFullTextDataPropertyOrSingle(textSelector);
            if (!selected.IsFullTextIndexed || FaroVectorDataMapping.FieldName(selected) != FaroVectorDataMapping.FieldName(_textProperty))
            {
                throw FaroVectorDataMapping.Unsupported(_name, "a full-text property other than the schema's full-text field");
            }
        }

        VectorPropertyModel vectorProperty = _model.GetVectorPropertyOrSingle(
            new VectorSearchOptions<TRecord> { VectorProperty = options?.VectorProperty });
        EnsureKnownVectorProperty(vectorProperty);
        bool includeVectors = IncludeVectors(options?.IncludeVectors ?? false);

        float[] vector = await FaroVectorConverter.ToSearchVectorAsync(
            searchValue, vectorProperty, _name, cancellationToken).ConfigureAwait(false);
        FaroFilter filter = options?.Filter is null ? FaroFilter.All : Translate(options.Filter);
        IFaroKeyedCollection<TKey>? collection = TryGetCollection();
        if (collection is null)
        {
            yield break;
        }

        string text = string.Join(' ', keywords);
        HybridHit<TKey>[] hits = collection.HybridSearch(vector, text, AddSkip(top, options?.Skip ?? 0), filter);

        foreach (VectorSearchResult<TRecord> result in MaterializeHybrid(
                     collection, hits, options?.ScoreThreshold, options?.Skip ?? 0, top, includeVectors))
        {
            yield return result;
        }
    }

    private IEnumerable<VectorSearchResult<TRecord>> Materialize(
        IFaroKeyedCollection<TKey> collection,
        SearchHit<TKey>[] hits,
        double? threshold,
        int skip,
        int top,
        bool includeVectors,
        bool higherIsBetter)
    {
        int emitted = 0;
        foreach (SearchHit<TKey> hit in hits)
        {
            double score = FaroVectorDataMapping.ToScore(hit.Score, _distanceFunction, _distance);
            if (threshold is { } limit && (higherIsBetter ? score < limit : score > limit))
            {
                continue;
            }

            if (emitted++ < skip)
            {
                continue;
            }

            if (!TryMaterialize(collection, hit.Key, includeVectors, out TRecord? record))
            {
                continue;
            }

            yield return new VectorSearchResult<TRecord>(record!, score);
            if (emitted - skip >= top)
            {
                yield break;
            }
        }
    }

    private IEnumerable<VectorSearchResult<TRecord>> MaterializeHybrid(
        IFaroKeyedCollection<TKey> collection,
        HybridHit<TKey>[] hits,
        double? threshold,
        int skip,
        int top,
        bool includeVectors)
    {
        int emitted = 0;
        foreach (HybridHit<TKey> hit in hits)
        {
            if (threshold is { } limit && hit.Score < limit)
            {
                continue;
            }

            if (emitted++ < skip)
            {
                continue;
            }

            if (!TryMaterialize(collection, hit.Key, includeVectors, out TRecord? record))
            {
                continue;
            }

            yield return new VectorSearchResult<TRecord>(record!, hit.Score);
            if (emitted - skip >= top)
            {
                yield break;
            }
        }
    }

    private bool TryMaterialize(IFaroKeyedCollection<TKey> collection, TKey key, bool includeVectors, out TRecord? record)
    {
        if (!collection.TryGet(key, out FaroStoredRecord? stored) || stored is null)
        {
            record = null;
            return false;
        }

        record = _mapper.ToRecord<TRecord>(stored, includeVectors);
        return true;
    }

    private async ValueTask<(TKey Key, float[] Vector, FaroStoredRecord Record)> PrepareAsync(
        TRecord record, CancellationToken cancellationToken)
    {
        TKey key = ReadKey(record);
        float[] vector = await FaroVectorConverter.ToStorageVectorAsync(
            _vectorProperty.GetValueAsObject(record), _vectorProperty, _name, cancellationToken).ConfigureAwait(false);
        FaroStoredRecord stored = _mapper.ToStored(record, [(float[])vector.Clone()]);
        return (key, vector, stored);
    }

    private TKey ReadKey(TRecord record)
    {
        object? value = _keyProperty.GetValueAsObject(record);
        if (_keyProperty.IsAutoGenerated && value is Guid guid && guid == Guid.Empty)
        {
            value = Guid.NewGuid();
            _keyProperty.SetValueAsObject(record, value);
        }

        if (value is not TKey key)
        {
            throw new VectorStoreException($"record key property '{_keyProperty.ModelName}' is missing or has the wrong type")
            {
                VectorStoreSystemName = "faro",
                CollectionName = _name,
                OperationName = "Upsert",
            };
        }

        return key;
    }

    private bool IncludeVectors(bool requested)
    {
        if (requested && _model.EmbeddingGenerationRequired)
        {
            throw new NotSupportedException(VectorDataStrings.IncludeVectorsNotSupportedWithEmbeddingGeneration);
        }

        return requested;
    }

    private FaroFilter Translate(Expression<Func<TRecord, bool>> filter) =>
        new FaroFilterTranslator<TRecord>(_fields, _name).Translate(filter, _model);

    private void EnsureKnownVectorProperty(VectorPropertyModel property)
    {
        if (!ReferenceEquals(property, _vectorProperty) && property.ModelName != _vectorProperty.ModelName)
        {
            throw FaroVectorDataMapping.Unsupported(_name, $"vector property '{property.ModelName}'");
        }
    }

    private void SortRows(List<(TKey Key, FaroStoredRecord Record)> rows, IReadOnlyList<FilteredRecordRetrievalOptions<TRecord>.OrderByDefinition.SortInfo> sortings)
    {
        if (sortings.Count == 0)
        {
            return;
        }

        var keys = sortings
            .Select(sort => (Field: FaroVectorDataMapping.FieldName(_model.GetDataOrKeyProperty(sort.PropertySelector)), sort.Ascending))
            .ToArray();

        rows.Sort((left, right) =>
        {
            foreach ((string field, bool ascending) in keys)
            {
                object? a = left.Record.Get(field);
                object? b = right.Record.Get(field);
                int comparison = a is null ? (b is null ? 0 : -1) : b is null ? 1 : Comparer<object>.Default.Compare(a, b);
                if (comparison != 0)
                {
                    return ascending ? comparison : -comparison;
                }
            }

            return 0;
        });
    }

    private IFaroKeyedCollection<TKey>? TryGetCollection() => Resolve(create: false);

    private IFaroKeyedCollection<TKey> RequireCollection() => Resolve(create: true)!;

    /// <summary>
    /// The Faro collection behind this object, opened on first use. A collection that does not
    /// exist is created only when <paramref name="create"/> is set; after this object deleted it,
    /// every operation but <see cref="EnsureCollectionExistsAsync"/> throws until it exists again.
    /// </summary>
    private IFaroKeyedCollection<TKey>? Resolve(bool create)
    {
        FaroDb db = _store.Database;
        IFaroKeyedCollection<TKey>? current = _collection;
        if (current is not null && current.IsCurrent(db))
        {
            return current;
        }

        if (!db.CollectionNames.Contains(_name))
        {
            if (_deleted)
            {
                throw new VectorStoreException($"collection '{_name}' has been deleted")
                {
                    VectorStoreSystemName = "faro",
                    CollectionName = _name,
                };
            }

            if (!create)
            {
                return null;
            }
        }

        current = Open(db);
        _collection = current;
        _deleted = false;
        return current;
    }

    private IFaroKeyedCollection<TKey> Open(FaroDb db)
    {
        try
        {
            Type keyType = _keyProperty.Type;
            if (keyType == typeof(string))
            {
                return new FaroKeyedCollection<TKey, string>(db.GetOrCreateCollection<string, FaroStoredRecord>(_name, _faroOptions));
            }

            if (keyType == typeof(int))
            {
                return new FaroKeyedCollection<TKey, int>(db.GetOrCreateCollection<int, FaroStoredRecord>(_name, _faroOptions));
            }

            if (keyType == typeof(long))
            {
                return new FaroKeyedCollection<TKey, long>(db.GetOrCreateCollection<long, FaroStoredRecord>(_name, _faroOptions));
            }

            if (keyType == typeof(Guid))
            {
                return new FaroKeyedCollection<TKey, Guid>(db.GetOrCreateCollection<Guid, FaroStoredRecord>(_name, _faroOptions));
            }

            throw FaroVectorDataMapping.Unsupported(_name, $"key type '{keyType}'");
        }
        catch (InvalidOperationException exception)
        {
            throw new VectorStoreException(exception.Message, exception)
            {
                VectorStoreSystemName = "faro",
                CollectionName = _name,
            };
        }
    }

    private static int AddSkip(int top, int skip) =>
        top > int.MaxValue - skip ? int.MaxValue : top + skip;

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(
        IEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (T item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }
}
