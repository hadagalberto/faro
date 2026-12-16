using Faro.Filtering;

namespace Faro.VectorData;

/// <summary>Key-shape-independent view over a Faro collection used by the connector.</summary>
internal interface IFaroKeyedCollection<TKey>
    where TKey : notnull
{
    /// <summary>Whether this is still the collection <paramref name="db"/> has open under its name.</summary>
    bool IsCurrent(FaroDb db);

    bool TryGet(TKey key, out FaroStoredRecord? record);

    IReadOnlyList<(TKey Key, FaroStoredRecord Record)> GetByFilter(Filter filter, int top);

    bool Delete(TKey key);

    void Upsert(TKey key, float[] vector, FaroStoredRecord record);

    void UpsertBatch(IEnumerable<(TKey Key, float[] Vector, FaroStoredRecord Record)> items);

    SearchHit<TKey>[] Search(float[] query, int top, Filter? filter);

    HybridHit<TKey>[] HybridSearch(float[] query, string text, int top, Filter? filter);
}
