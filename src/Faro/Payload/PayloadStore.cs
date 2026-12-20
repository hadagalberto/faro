using Faro.Filtering;
using Faro.Hybrid;

namespace Faro.Payload;

/// <summary>
/// In-memory payload records and their inverted indexes, keyed by the vector index's ids.
/// </summary>
internal sealed class PayloadStore<T>
    where T : class
{
    private readonly PayloadSchema<T> _schema;
    private readonly IPayloadSerializer<T> _serializer;
    private readonly Tokenizer _tokenizer;
    private readonly object _gate = new();
    private readonly Dictionary<string, IPayloadIndex> _indexes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, PayloadRecord<T>> _records = new();
    private readonly HashSet<int> _allIds = [];

    internal PayloadStore(
        PayloadSchema<T> schema,
        IPayloadSerializer<T> serializer,
        Tokenizer tokenizer,
        Bm25Index textIndex)
    {
        _schema = schema;
        _serializer = serializer;
        _tokenizer = tokenizer;
        TextIndex = textIndex;

        foreach ((string name, PayloadSchema<T>.FieldDefinition definition) in schema.Fields)
        {
            IPayloadIndex? index = definition.Kind switch
            {
                FieldKind.Keyword or FieldKind.Tag => new TermIndex(),
                FieldKind.Numeric => new NumericIndex(),
                FieldKind.Bool => new BoolIndex(),
                FieldKind.Text => null, // text lives in the BM25 index, not in the filter indexes
                _ => throw new InvalidOperationException($"unsupported field kind {definition.Kind}"),
            };

            if (index is not null)
            {
                _indexes.Add(name, index);
            }
        }
    }

    internal Bm25Index TextIndex { get; }

    internal string? FullTextFieldName => _schema.FullTextFieldName;

    internal int Count
    {
        get { lock (_gate) { return _allIds.Count; } }
    }

    internal byte[] Serialize(T payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return _serializer.Serialize(payload);
    }

    internal PreparedPayload<T> Prepare(T payload, byte[] serialized)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(serialized);

        var values = new Dictionary<string, FieldValue>(_schema.Fields.Count, StringComparer.Ordinal);
        foreach ((string name, PayloadSchema<T>.FieldDefinition definition) in _schema.Fields)
        {
            values.Add(name, definition.Extractor(payload));
        }

        string[]? tokens = FullTextFieldName is { } field ? _tokenizer.Tokenize(values[field].AsString()) : null;
        return new PreparedPayload<T>(payload, serialized, values, tokens);
    }

    internal void Upsert(int id, PreparedPayload<T> prepared)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out PayloadRecord<T>? previous))
            {
                RemoveFromIndexesLocked(id, previous.Values);
                TextIndex.Remove(id);
            }

            foreach ((string name, FieldValue value) in prepared.Values)
            {
                if (_indexes.TryGetValue(name, out IPayloadIndex? index))
                {
                    switch (index)
                    {
                        case TermIndex term:
                            term.Add(id, value);
                            break;
                        case not null when value.IsNull:
                            index.AddNull(id);
                            break;
                        case NumericIndex numeric:
                            numeric.Add(id, value.AsNumber());
                            break;
                        case BoolIndex boolean:
                            boolean.Add(id, value.AsBool());
                            break;
                    }
                }
            }

            if (prepared.Tokens is not null)
            {
                TextIndex.AddOrReplaceTokens(id, prepared.Tokens);
            }

            _records[id] = new PayloadRecord<T>(id, prepared.Payload, prepared.Serialized, prepared.Values);
            _allIds.Add(id);
        }
    }

    internal bool Delete(int id)
    {
        lock (_gate)
        {
            if (!_records.Remove(id, out PayloadRecord<T>? record))
            {
                return false;
            }

            RemoveFromIndexesLocked(id, record.Values);
            TextIndex.Remove(id);
            return _allIds.Remove(id);
        }
    }

    /// <summary>
    /// Rebuilds all payload indexes, record storage and the BM25 index under dense renumbered ids.
    /// </summary>
    internal void ReindexDense(IReadOnlyDictionary<int, int> idMap)
    {
        lock (_gate)
        {
            var oldRecords = new Dictionary<int, PayloadRecord<T>>(_records);
            _records.Clear();
            _allIds.Clear();
            _indexes.Clear();

            foreach ((string name, PayloadSchema<T>.FieldDefinition definition) in _schema.Fields)
            {
                IPayloadIndex? index = definition.Kind switch
                {
                    FieldKind.Keyword or FieldKind.Tag => new TermIndex(),
                    FieldKind.Numeric => new NumericIndex(),
                    FieldKind.Bool => new BoolIndex(),
                    FieldKind.Text => null,
                    _ => throw new InvalidOperationException($"unsupported field kind {definition.Kind}"),
                };

                if (index is not null)
                {
                    _indexes.Add(name, index);
                }
            }

            foreach ((int oldId, int newId) in idMap)
            {
                if (!oldRecords.TryGetValue(oldId, out PayloadRecord<T>? old))
                {
                    continue;
                }

                var remapped = new PayloadRecord<T>(newId, old.Payload, old.Serialized, (Dictionary<string, FieldValue>)old.Values);
                _records[newId] = remapped;
                _allIds.Add(newId);

                foreach ((string name, FieldValue value) in remapped.Values)
                {
                    if (_indexes.TryGetValue(name, out IPayloadIndex? index))
                    {
                        switch (index)
                        {
                            case TermIndex term:
                                term.Add(newId, value);
                                break;
                            case not null when value.IsNull:
                                index.AddNull(newId);
                                break;
                            case NumericIndex numeric:
                                numeric.Add(newId, value.AsNumber());
                                break;
                            case BoolIndex boolean:
                                boolean.Add(newId, value.AsBool());
                                break;
                        }
                    }
                }
            }

            TextIndex.RemapDocumentIds(idMap);
        }
    }

    internal bool TryGetPayload(int id, out T? payload)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out PayloadRecord<T>? record))
            {
                payload = record.Payload;
                return true;
            }
        }

        payload = null;
        return false;
    }

    internal byte[]? GetSerialized(int id)
    {
        lock (_gate)
        {
            return _records.TryGetValue(id, out PayloadRecord<T>? record) ? record.Serialized : null;
        }
    }

    internal HashSet<int> Evaluate(Filter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (_gate)
        {
            return filter.Evaluate(CreateViewLocked());
        }
    }

    internal HashSet<int> AllIds()
    {
        lock (_gate)
        {
            return new HashSet<int>(_allIds);
        }
    }

    internal bool Matches(int id, Filter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (_gate)
        {
            return _records.TryGetValue(id, out PayloadRecord<T>? record) && filter.Matches(record);
        }
    }

    internal void ValidateFields(Filter filter)
    {
        var uses = new List<FieldUse>();
        filter.CollectUses(uses);
        foreach ((string field, string operation, FieldKind[] allowed) in uses)
        {
            if (!_schema.TryGetKind(field, out FieldKind kind))
            {
                throw new ArgumentException(
                    $"filter field '{field}' is not declared in this collection's payload schema",
                    nameof(filter));
            }

            if (kind == FieldKind.Text)
            {
                throw new ArgumentException(
                    $"field '{field}' is a full-text field: it feeds BM25 (HybridSearch) and cannot be filtered on; " +
                    "declare a Keyword or Tags field for exact matches",
                    nameof(filter));
            }

            if (Array.IndexOf(allowed, kind) < 0)
            {
                // Improvement item 12b: name the field's kind and the kind the operation needs.
                throw new ArgumentException(
                    $"field '{field}' is a {kind} field; {operation} requires a {string.Join(" or ", allowed)} field",
                    nameof(filter));
            }
        }
    }

    private void RemoveFromIndexesLocked(int id, IReadOnlyDictionary<string, FieldValue> values)
    {
        foreach ((string name, FieldValue value) in values)
        {
            if (_indexes.TryGetValue(name, out IPayloadIndex? index) && index is not null)
            {
                switch (index)
                {
                    case TermIndex term:
                        term.Remove(id, value);
                        break;
                    case not null when value.IsNull:
                        index.RemoveNull(id);
                        break;
                    case NumericIndex numeric:
                        numeric.Remove(id, value.AsNumber());
                        break;
                    case BoolIndex boolean:
                        boolean.Remove(id, value.AsBool());
                        break;
                }
            }
        }
    }

    private FilterIndexView CreateViewLocked()
    {
        var view = new FilterIndexView(new HashSet<int>(_allIds));
        foreach ((string name, IPayloadIndex index) in _indexes)
        {
            view.Add(name, index);
        }

        return view;
    }

    private sealed class PayloadRecord<TValue>(int id, TValue payload, byte[] serialized, Dictionary<string, FieldValue> values)
        : IFieldValueLookup
        where TValue : class
    {
        internal int Id { get; } = id;

        internal TValue Payload { get; } = payload;

        internal byte[] Serialized { get; } = serialized;

        internal IReadOnlyDictionary<string, FieldValue> Values { get; } = values;

        public bool TryGet(string field, out FieldValue value) => Values.TryGetValue(field, out value);
    }
}

internal readonly record struct PreparedPayload<T>(
    T Payload, byte[] Serialized, Dictionary<string, FieldValue> Values, string[]? Tokens) where T : class;
