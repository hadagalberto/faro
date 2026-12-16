using System.Globalization;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>
/// Maps records of one view (a POCO type or dynamic dictionaries) to and from
/// <see cref="FaroStoredRecord"/>, using the abstractions' property accessors.
/// </summary>
internal sealed class FaroRecordMapper
{
    private readonly CollectionModel _model;

    public FaroRecordMapper(CollectionModel model) => _model = model;

    /// <summary>
    /// Builds the stored form of <paramref name="record"/>. <paramref name="vectors"/> holds one entry
    /// per vector property of the model (in model order); a <see langword="null"/> entry is not stored.
    /// </summary>
    public FaroStoredRecord ToStored(object record, float[]?[] vectors)
    {
        var values = new Dictionary<string, object?>(_model.Properties.Count, StringComparer.Ordinal);
        foreach (KeyPropertyModel property in _model.KeyProperties)
        {
            values[FaroVectorDataMapping.FieldName(property)] = property.GetValueAsObject(record);
        }

        foreach (DataPropertyModel property in _model.DataProperties)
        {
            values[FaroVectorDataMapping.FieldName(property)] = NormalizeData(property.GetValueAsObject(record));
        }

        for (int i = 0; i < _model.VectorProperties.Count; i++)
        {
            if (vectors[i] is { } vector)
            {
                values[FaroVectorDataMapping.FieldName(_model.VectorProperties[i])] = vector;
            }
        }

        return new FaroStoredRecord(values);
    }

    /// <summary>The native vectors of <paramref name="record"/> (copied), one entry per vector property.</summary>
    public float[]?[] ReadNativeVectors(object record)
    {
        var vectors = new float[]?[_model.VectorProperties.Count];
        for (int i = 0; i < vectors.Length; i++)
        {
            if (FaroVectorConverter.TryGetNativeVector(_model.VectorProperties[i].GetValueAsObject(record), out float[]? vector))
            {
                vectors[i] = (float[])vector.Clone();
            }
        }

        return vectors;
    }

    /// <summary>
    /// Builds a new record from its stored form. Vectors are set only when
    /// <paramref name="includeVectors"/> is set and the property's type is a vector type (a property
    /// that holds embedding generator input is left unset).
    /// </summary>
    public TRecord ToRecord<TRecord>(FaroStoredRecord stored, bool includeVectors)
        where TRecord : class
    {
        TRecord record = _model.CreateRecord<TRecord>();
        foreach (KeyPropertyModel property in _model.KeyProperties)
        {
            property.SetValueAsObject(record, ConvertData(stored.Get(FaroVectorDataMapping.FieldName(property)), property.Type));
        }

        foreach (DataPropertyModel property in _model.DataProperties)
        {
            property.SetValueAsObject(record, ConvertData(stored.Get(FaroVectorDataMapping.FieldName(property)), property.Type));
        }

        if (includeVectors)
        {
            foreach (VectorPropertyModel property in _model.VectorProperties)
            {
                if (stored.Get(FaroVectorDataMapping.FieldName(property)) is float[] vector &&
                    FaroVectorConverter.TryShapeVector(vector, property.Type, out object? shaped))
                {
                    property.SetValueAsObject(record, shaped);
                }
            }
        }

        return record;
    }

    /// <summary>Copies string collections into a <c>string[]</c>; other values are immutable.</summary>
    private static object? NormalizeData(object? value) => value switch
    {
        null or string => value,
        IEnumerable<string> strings => strings.ToArray(),
        _ => value,
    };

    /// <summary>Converts a stored value to the declared CLR type of the reading view's property.</summary>
    private static object? ConvertData(object? value, Type declaredType)
    {
        if (value is null)
        {
            return null;
        }

        Type t = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (value is string[] strings && t != typeof(string))
        {
            return t == typeof(List<string>) ? new List<string>(strings) : strings.Clone();
        }

        if (value.GetType() == t)
        {
            return value;
        }

        if (FaroModelBuilder.IsNumeric(t) && value is IConvertible)
        {
            return Convert.ChangeType(value, t, CultureInfo.InvariantCulture);
        }

        if (t == typeof(Guid) && value is string text)
        {
            return Guid.Parse(text, CultureInfo.InvariantCulture);
        }

        return value;
    }
}
