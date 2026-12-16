using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>
/// Builds the abstractions' provider-side record model, using the type validation rules of Faro's
/// payload schema and vector index.
/// </summary>
internal sealed class FaroModelBuilder : CollectionModelBuilder
{
    private const string SupportedKeyTypes = "int, long, Guid and string";

    private const string SupportedDataTypes =
        "string, bool, byte, sbyte, short, ushort, int, uint, long, ulong, float, double, decimal, Guid, " +
        "DateTime, DateTimeOffset, DateOnly, TimeOnly and collections of string";

    public FaroModelBuilder()
        : base(new CollectionModelBuildingOptions
        {
            SupportsMultipleVectors = false,
            RequiresAtLeastOneVector = true,
            UsesExternalSerializer = true,
        })
    {
    }

    protected override bool IsDataPropertyTypeValid(Type type, out string supportedTypes)
    {
        supportedTypes = SupportedDataTypes;
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        return IsNumeric(t) ||
               t == typeof(string) ||
               t == typeof(bool) ||
               t == typeof(Guid) ||
               t == typeof(DateTime) ||
               t == typeof(DateTimeOffset) ||
               t == typeof(DateOnly) ||
               t == typeof(TimeOnly) ||
               IsStringCollection(t);
    }

    protected override bool IsVectorPropertyTypeValid(Type type, out string supportedTypes)
    {
        supportedTypes = FaroVectorConverter.SupportedVectorTypes;
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(float[]) || t == typeof(ReadOnlyMemory<float>) || t == typeof(Memory<float>) ||
            t == typeof(IEnumerable<float>) || t == typeof(IReadOnlyList<float>) || t == typeof(IList<float>))
        {
            return true;
        }

        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Embedding<>))
        {
            return t.GetGenericArguments()[0] == typeof(float);
        }

        return t == typeof(Microsoft.Extensions.AI.Embedding);
    }

    protected override void ValidateKeyProperty(KeyPropertyModel keyProperty)
    {
        base.ValidateKeyProperty(keyProperty);
        Type t = keyProperty.Type;
        if (t != typeof(int) && t != typeof(long) && t != typeof(Guid) && t != typeof(string))
        {
            throw new NotSupportedException(
                $"Property '{keyProperty.ModelName}' has unsupported key type '{t.Name}'. Faro keys must be one of: {SupportedKeyTypes}.");
        }
    }

    internal static bool IsNumeric(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        return t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) ||
               t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) ||
               t == typeof(float) || t == typeof(double) || t == typeof(decimal);
    }

    internal static bool IsStringCollection(Type type)
    {
        if (type == typeof(string))
        {
            return false;
        }

        if (type == typeof(string[]) || type == typeof(IEnumerable<string>) ||
            type == typeof(IReadOnlyList<string>) || type == typeof(IList<string>) ||
            type == typeof(List<string>))
        {
            return true;
        }

        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) &&
               type.GetGenericArguments()[0] == typeof(string);
    }
}
