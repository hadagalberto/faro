using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Faro.Payload;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>
/// The connector's default payload serializer: a JSON object of the stored values keyed by storage
/// name, written and read with <see cref="Utf8JsonWriter"/> / <see cref="Utf8JsonReader"/> from the
/// record model alone, so it needs no reflection, no source-generated context and works under
/// Native AOT.
/// </summary>
/// <remarks>
/// Values are read back as the CLR type their property declares (dates, Guids and numbers keep
/// their exact type). Names are matched by storage name first and model name second, so payloads
/// written by a <c>System.Text.Json</c> serializer of the same record (property names as keys) read
/// back too. Unknown names are skipped.
/// </remarks>
internal sealed class FaroRecordJsonSerializer : IPayloadSerializer<FaroStoredRecord>
{
    private const string DateOnlyFormat = "yyyy-MM-dd";
    private const string TimeOnlyFormat = "HH:mm:ss.fffffff";

    private readonly Dictionary<string, PropertyModel> _properties = new(StringComparer.Ordinal);

    public FaroRecordJsonSerializer(CollectionModel model)
    {
        foreach (PropertyModel property in model.Properties)
        {
            _properties[FaroVectorDataMapping.FieldName(property)] = property;
        }

        foreach (PropertyModel property in model.Properties)
        {
            _properties.TryAdd(property.ModelName, property);
        }
    }

    public byte[] Serialize(FaroStoredRecord value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach ((string name, object? item) in value.Values)
            {
                writer.WritePropertyName(name);
                WriteValue(writer, item);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public FaroStoredRecord? Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json);
        if (!reader.Read() || reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("a Faro.VectorData payload must be a JSON object");
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string name = reader.GetString()!;
            reader.Read();
            if (!_properties.TryGetValue(name, out PropertyModel? property))
            {
                reader.Skip();
                continue;
            }

            values[FaroVectorDataMapping.FieldName(property)] = property is VectorPropertyModel
                ? ReadVector(ref reader)
                : ReadValue(ref reader, property.Type);
        }

        return new FaroStoredRecord(values);
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case byte number:
                writer.WriteNumberValue(number);
                break;
            case sbyte number:
                writer.WriteNumberValue(number);
                break;
            case short number:
                writer.WriteNumberValue(number);
                break;
            case ushort number:
                writer.WriteNumberValue(number);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case uint number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case Guid guid:
                writer.WriteStringValue(guid);
                break;
            case DateTime dateTime:
                writer.WriteStringValue(dateTime);
                break;
            case DateTimeOffset dateTimeOffset:
                writer.WriteStringValue(dateTimeOffset);
                break;
            case DateOnly date:
                writer.WriteStringValue(date.ToString(DateOnlyFormat, CultureInfo.InvariantCulture));
                break;
            case TimeOnly time:
                writer.WriteStringValue(time.ToString(TimeOnlyFormat, CultureInfo.InvariantCulture));
                break;
            case float[] vector:
                writer.WriteStartArray();
                foreach (float component in vector)
                {
                    writer.WriteNumberValue(component);
                }

                writer.WriteEndArray();
                break;
            case IEnumerable<string?> strings:
                writer.WriteStartArray();
                foreach (string? item in strings)
                {
                    writer.WriteStringValue(item);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new NotSupportedException($"Faro.VectorData cannot store a value of type '{value.GetType()}'");
        }
    }

    private static float[]? ReadVector(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            // null, or a non-vector value such as embedding generator input written by an older
            // serializer: the vector itself lives in the index.
            reader.Skip();
            return null;
        }

        var vector = new List<float>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            vector.Add(reader.GetSingle());
        }

        return vector.ToArray();
    }

    private static object? ReadValue(ref Utf8JsonReader reader, Type declaredType)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        Type t = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (t == typeof(string))
        {
            return reader.GetString();
        }

        if (t == typeof(bool))
        {
            return reader.GetBoolean();
        }

        if (t == typeof(int))
        {
            return reader.GetInt32();
        }

        if (t == typeof(long))
        {
            return reader.GetInt64();
        }

        if (t == typeof(double))
        {
            return reader.GetDouble();
        }

        if (t == typeof(float))
        {
            return reader.GetSingle();
        }

        if (t == typeof(decimal))
        {
            return reader.GetDecimal();
        }

        if (t == typeof(short))
        {
            return reader.GetInt16();
        }

        if (t == typeof(byte))
        {
            return reader.GetByte();
        }

        if (t == typeof(sbyte))
        {
            return reader.GetSByte();
        }

        if (t == typeof(ushort))
        {
            return reader.GetUInt16();
        }

        if (t == typeof(uint))
        {
            return reader.GetUInt32();
        }

        if (t == typeof(ulong))
        {
            return reader.GetUInt64();
        }

        if (t == typeof(Guid))
        {
            return reader.GetGuid();
        }

        if (t == typeof(DateTime))
        {
            return reader.GetDateTime();
        }

        if (t == typeof(DateTimeOffset))
        {
            return reader.GetDateTimeOffset();
        }

        if (t == typeof(DateOnly))
        {
            return DateOnly.ParseExact(reader.GetString()!, DateOnlyFormat, CultureInfo.InvariantCulture);
        }

        if (t == typeof(TimeOnly))
        {
            return TimeOnly.ParseExact(reader.GetString()!, TimeOnlyFormat, CultureInfo.InvariantCulture);
        }

        if (FaroModelBuilder.IsStringCollection(t))
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException($"expected a JSON array for a value of type '{t}'");
            }

            var strings = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                strings.Add(reader.GetString()!);
            }

            return strings.ToArray();
        }

        throw new NotSupportedException($"Faro.VectorData cannot read a value of type '{t}'");
    }
}
