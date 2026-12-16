using Faro.Filtering;

namespace Faro.VectorData;

/// <summary>
/// Adapter from the collection's key type to the Faro storage key type. For typed collections both
/// are the same; dynamic collections use <see cref="object"/> keys, which are checked against the
/// key property's type at the boundary.
/// </summary>
internal sealed class FaroKeyedCollection<TKey, TStorageKey> : IFaroKeyedCollection<TKey>
    where TKey : notnull
    where TStorageKey : notnull
{
    private static readonly bool SameKeyType = typeof(TKey) == typeof(TStorageKey);

    private readonly FaroDbCollection<TStorageKey, FaroStoredRecord> _inner;

    public FaroKeyedCollection(FaroDbCollection<TStorageKey, FaroStoredRecord> inner) => _inner = inner;

    public bool IsCurrent(FaroDb db)
    {
        try
        {
            return ReferenceEquals(db.GetCollection<TStorageKey, FaroStoredRecord>(_inner.Name), _inner);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public bool TryGet(TKey key, out FaroStoredRecord? record) => _inner.TryGet(ToStorage(key), out record);

    public IReadOnlyList<(TKey Key, FaroStoredRecord Record)> GetByFilter(Filter filter, int top)
    {
        IReadOnlyList<(TStorageKey Key, FaroStoredRecord Payload)> rows = _inner.GetByFilter(filter, top);
        var result = new (TKey Key, FaroStoredRecord Record)[rows.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = (FromStorage(rows[i].Key), rows[i].Payload);
        }

        return result;
    }

    public bool Delete(TKey key) => _inner.Delete(ToStorage(key));

    public void Upsert(TKey key, float[] vector, FaroStoredRecord record) =>
        _inner.Upsert(ToStorage(key), vector, record);

    public void UpsertBatch(IEnumerable<(TKey Key, float[] Vector, FaroStoredRecord Record)> items) =>
        _inner.UpsertBatch(items.Select(item => (ToStorage(item.Key), item.Vector, item.Record)));

    public SearchHit<TKey>[] Search(float[] query, int top, Filter? filter)
    {
        SearchHit<TStorageKey>[] hits = _inner.Search(query, top, filter);
        if (SameKeyType)
        {
            return (SearchHit<TKey>[])(object)hits;
        }

        return hits.Select(hit => new SearchHit<TKey> { Key = FromStorage(hit.Key), Score = hit.Score }).ToArray();
    }

    public HybridHit<TKey>[] HybridSearch(float[] query, string text, int top, Filter? filter)
    {
        HybridHit<TStorageKey>[] hits = _inner.HybridSearch(query, text, top, filter: filter);
        if (SameKeyType)
        {
            return (HybridHit<TKey>[])(object)hits;
        }

        return hits
            .Select(hit => new HybridHit<TKey>
            {
                Key = FromStorage(hit.Key),
                Score = hit.Score,
                VectorScore = hit.VectorScore,
                TextScore = hit.TextScore,
                VectorRank = hit.VectorRank,
                TextRank = hit.TextRank,
            })
            .ToArray();
    }

    private static TStorageKey ToStorage(TKey key) => key is TStorageKey storageKey
        ? storageKey
        : throw new ArgumentException(
            $"key of type '{key.GetType()}' does not match the collection's key type '{typeof(TStorageKey)}'",
            nameof(key));

    private static TKey FromStorage(TStorageKey key) => (TKey)(object)key;
}
