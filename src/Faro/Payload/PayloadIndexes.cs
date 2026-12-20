namespace Faro.Payload;

/// <summary>An inverted index over one payload field.</summary>
internal interface IPayloadIndex
{
    /// <summary>Records that <paramref name="id"/> holds a null value for this field.</summary>
    void AddNull(int id);

    /// <summary>Forgets a null value recorded by <see cref="AddNull"/>.</summary>
    void RemoveNull(int id);

    /// <summary>The ids whose value for this field is null (a copy).</summary>
    HashSet<int> GetNulls();

    /// <summary>All ids carrying an indexed non-null value for this field (a copy).</summary>
    HashSet<int> AllIds();
}

/// <summary>Null tracking shared by the payload indexes: a null value is in no posting list.</summary>
internal abstract class PayloadIndexBase : IPayloadIndex
{
    private readonly HashSet<int> _nulls = [];

    public void AddNull(int id) => _nulls.Add(id);

    public void RemoveNull(int id) => _nulls.Remove(id);

    public HashSet<int> GetNulls() => new(_nulls);

    public abstract HashSet<int> AllIds();
}

/// <summary>
/// Inverted index for keyword and tag fields: value to the set of vector ids carrying it.
/// </summary>
internal sealed class TermIndex : PayloadIndexBase
{
    private readonly Dictionary<string, HashSet<int>> _postings = new(StringComparer.Ordinal);
    private readonly List<string> _sortedTerms = [];

    internal void Add(int id, FieldValue value)
    {
        if (value.IsNull)
        {
            AddNull(id);
        }
        else if (value.Kind == FieldKind.Tag)
        {
            foreach (string tag in value.AsTags())
            {
                AddValue(tag, id);
            }
        }
        else if (value.Kind == FieldKind.Keyword)
        {
            // The empty string is a value like any other; only null is left out of the postings.
            AddValue(value.AsString(), id);
        }
    }

    internal void Remove(int id, FieldValue value)
    {
        if (value.IsNull)
        {
            RemoveNull(id);
        }
        else if (value.Kind == FieldKind.Tag)
        {
            foreach (string tag in value.AsTags())
            {
                RemoveValue(tag, id);
            }
        }
        else if (value.Kind == FieldKind.Keyword)
        {
            RemoveValue(value.AsString(), id);
        }
    }

    internal HashSet<int> Get(string value) =>
        _postings.TryGetValue(value, out HashSet<int>? ids) ? new HashSet<int>(ids) : [];

    internal HashSet<int> GetAny(IEnumerable<string> values)
    {
        var result = new HashSet<int>();
        foreach (string value in values)
        {
            if (_postings.TryGetValue(value, out HashSet<int>? ids))
            {
                result.UnionWith(ids);
            }
        }

        return result;
    }

    internal HashSet<int> GetAll(string[] values)
    {
        if (values.Length == 0)
        {
            return [];
        }

        var sets = new HashSet<int>[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (!_postings.TryGetValue(values[i], out HashSet<int>? ids) || ids.Count == 0)
            {
                return [];
            }

            sets[i] = ids;
        }

        // Start from the smallest posting list to minimize intersection work.
        int smallest = 0;
        for (int i = 1; i < sets.Length; i++)
        {
            if (sets[i].Count < sets[smallest].Count)
            {
                smallest = i;
            }
        }

        var result = new HashSet<int>(sets[smallest]);
        for (int i = 0; i < sets.Length; i++)
        {
            if (i == smallest)
            {
                continue;
            }

            result.IntersectWith(sets[i]);
            if (result.Count == 0)
            {
                break;
            }
        }

        return result;
    }

    internal HashSet<int> GetPrefix(string prefix)
    {
        if (prefix.Length == 0)
        {
            return AllIds();
        }

        int index = _sortedTerms.BinarySearch(prefix, StringComparer.Ordinal);
        if (index < 0)
        {
            index = ~index;
        }

        var result = new HashSet<int>();
        for (int i = index; i < _sortedTerms.Count; i++)
        {
            string term = _sortedTerms[i];
            if (!term.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }

            result.UnionWith(_postings[term]);
        }

        return result;
    }

    public override HashSet<int> AllIds()
    {
        var result = new HashSet<int>();
        foreach (HashSet<int> ids in _postings.Values)
        {
            result.UnionWith(ids);
        }

        return result;
    }

    private void AddValue(string value, int id)
    {
        if (!_postings.TryGetValue(value, out HashSet<int>? ids))
        {
            ids = [];
            _postings.Add(value, ids);
            int insertAt = _sortedTerms.BinarySearch(value, StringComparer.Ordinal);
            if (insertAt < 0)
            {
                _sortedTerms.Insert(~insertAt, value);
            }
        }

        ids.Add(id);
    }

    private void RemoveValue(string value, int id)
    {
        if (_postings.TryGetValue(value, out HashSet<int>? ids))
        {
            ids.Remove(id);
            if (ids.Count == 0)
            {
                _postings.Remove(value);
                int removeAt = _sortedTerms.BinarySearch(value, StringComparer.Ordinal);
                if (removeAt >= 0)
                {
                    _sortedTerms.RemoveAt(removeAt);
                }
            }
        }
    }
}

/// <summary>
/// Ordered index for numeric fields. Distinct keys are kept in a sorted list so range queries
/// jump directly to the lower bound with binary search in O(log V + K) time.
/// </summary>
internal sealed class NumericIndex : PayloadIndexBase
{
    private readonly Dictionary<double, HashSet<int>> _values = new();
    private readonly List<double> _sortedKeys = [];

    internal void Add(int id, double value)
    {
        // NaN is never equal to or ordered against anything, so it cannot answer a filter.
        if (double.IsNaN(value))
        {
            return;
        }

        // Normalize -0.0 to +0.0 so dictionary lookup and BinarySearch always agree.
        if (value == 0.0)
        {
            value = 0.0;
        }

        if (!_values.TryGetValue(value, out HashSet<int>? ids))
        {
            ids = [];
            _values.Add(value, ids);
            int insertAt = _sortedKeys.BinarySearch(value);
            if (insertAt < 0)
            {
                _sortedKeys.Insert(~insertAt, value);
            }
        }

        ids.Add(id);
    }

    internal void Remove(int id, double value)
    {
        if (double.IsNaN(value))
        {
            return;
        }

        if (value == 0.0)
        {
            value = 0.0;
        }

        if (!_values.TryGetValue(value, out HashSet<int>? ids))
        {
            return;
        }

        ids.Remove(id);
        if (ids.Count == 0)
        {
            _values.Remove(value);
            int removeAt = _sortedKeys.BinarySearch(value);
            if (removeAt >= 0)
            {
                _sortedKeys.RemoveAt(removeAt);
            }
        }
    }

    internal HashSet<int> Get(double value)
    {
        if (double.IsNaN(value))
        {
            return [];
        }

        if (value == 0.0)
        {
            value = 0.0;
        }

        return _values.TryGetValue(value, out HashSet<int>? ids) ? new HashSet<int>(ids) : [];
    }

    internal HashSet<int> Range(double min, double max, bool includeMin, bool includeMax)
    {
        if (_sortedKeys.Count == 0)
        {
            return [];
        }

        int i = _sortedKeys.BinarySearch(min);
        if (i < 0)
        {
            i = ~i;
        }
        else if (!includeMin)
        {
            i++;
        }

        var result = new HashSet<int>();
        for (; i < _sortedKeys.Count; i++)
        {
            double value = _sortedKeys[i];
            bool belowMax = includeMax ? value <= max : value < max;
            if (!belowMax)
            {
                break;
            }

            result.UnionWith(_values[value]);
        }

        return result;
    }

    public override HashSet<int> AllIds()
    {
        var result = new HashSet<int>();
        foreach (HashSet<int> ids in _values.Values)
        {
            result.UnionWith(ids);
        }

        return result;
    }
}

/// <summary>Inverted index for boolean fields.</summary>
internal sealed class BoolIndex : PayloadIndexBase
{
    private readonly HashSet<int> _true = [];
    private readonly HashSet<int> _false = [];

    internal void Add(int id, bool value) => (value ? _true : _false).Add(id);

    internal void Remove(int id, bool value) => (value ? _true : _false).Remove(id);

    internal HashSet<int> Get(bool value) => new(value ? _true : _false);

    public override HashSet<int> AllIds()
    {
        var result = new HashSet<int>(_true.Count + _false.Count);
        result.UnionWith(_true);
        result.UnionWith(_false);
        return result;
    }
}

/// <summary>
/// Snapshot of the payload indexes handed to a filter for candidate-set evaluation.
/// </summary>
internal sealed class FilterIndexView
{
    private readonly Dictionary<string, IPayloadIndex> _indexes = new(StringComparer.Ordinal);

    internal FilterIndexView(HashSet<int> allIds)
    {
        AllIds = allIds;
    }

    internal HashSet<int> AllIds { get; }

    internal void Add(string field, IPayloadIndex index) => _indexes.Add(field, index);

    internal IPayloadIndex Any(string field)
    {
        if (!_indexes.TryGetValue(field, out IPayloadIndex? index))
        {
            throw new ArgumentException($"payload field '{field}' is not declared in this schema", nameof(field));
        }

        return index;
    }

    internal TermIndex Term(string field) => Get<TermIndex>(field, FieldKind.Keyword);

    internal NumericIndex Numeric(string field) => Get<NumericIndex>(field, FieldKind.Numeric);

    internal BoolIndex Bool(string field) => Get<BoolIndex>(field, FieldKind.Bool);

    /// <summary>The ids whose value for <paramref name="field"/> is null, whatever its kind.</summary>
    internal HashSet<int> Nulls(string field)
    {
        if (!_indexes.TryGetValue(field, out IPayloadIndex? index))
        {
            throw new ArgumentException($"payload field '{field}' is not declared in this schema", nameof(field));
        }

        return index.GetNulls();
    }

    private TIndex Get<TIndex>(string field, FieldKind expected)
        where TIndex : IPayloadIndex
    {
        if (!_indexes.TryGetValue(field, out IPayloadIndex? index))
        {
            throw new ArgumentException($"payload field '{field}' is not declared in this schema", nameof(field));
        }

        if (index is not TIndex typed)
        {
            throw new ArgumentException(
                $"payload field '{field}' has kind {index.GetType().Name}; expected {expected} for this filter",
                nameof(field));
        }

        return typed;
    }
}
