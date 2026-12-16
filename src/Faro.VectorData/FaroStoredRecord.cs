namespace Faro.VectorData;

/// <summary>
/// The connector's storage form of a record: the key, data and vector properties of the record
/// model keyed by storage name. Data values keep their declared CLR type, string collections are
/// stored as <c>string[]</c> and vectors as <c>float[]</c>.
/// </summary>
/// <remarks>
/// Every view of a collection (an attribute-annotated POCO, a POCO with an explicit definition or
/// a dynamic dictionary) maps onto this one payload type, so views with the same schema share the
/// same Faro collection. Instances are never handed to callers; reads build a new record.
/// </remarks>
internal sealed class FaroStoredRecord
{
    public FaroStoredRecord(Dictionary<string, object?> values) => Values = values;

    /// <summary>The stored values keyed by storage name.</summary>
    public Dictionary<string, object?> Values { get; }

    /// <summary>The value stored under <paramref name="storageName"/>, or <see langword="null"/>.</summary>
    public object? Get(string storageName) =>
        Values.TryGetValue(storageName, out object? value) ? value : null;
}
