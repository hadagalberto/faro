using System.Globalization;
using Faro.Payload;
using Microsoft.Extensions.VectorData;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>Maps abstractions distance/index names and CLR property types onto Faro concepts.</summary>
internal static class FaroVectorDataMapping
{
    public static Distance ToDistance(string? distanceFunction, string collectionName)
    {
        // HammingDistance is not mapped: the abstractions define it as the number of differing
        // dimensions, while Faro's Hamming metric compares the sign bits of float vectors.
        return distanceFunction switch
        {
            null or "" or DistanceFunction.CosineSimilarity or DistanceFunction.CosineDistance => Distance.Cosine,
            DistanceFunction.DotProductSimilarity or DistanceFunction.NegativeDotProductSimilarity => Distance.DotProduct,
            DistanceFunction.EuclideanDistance or DistanceFunction.EuclideanSquaredDistance => Distance.Euclidean,
            _ => throw Unsupported(collectionName, $"distance function '{distanceFunction}'"),
        };
    }

    public static string DefaultDistanceFunction(Distance distance, string collectionName) => distance switch
    {
        Distance.Cosine => DistanceFunction.CosineSimilarity,
        Distance.DotProduct => DistanceFunction.DotProductSimilarity,
        Distance.Euclidean => DistanceFunction.EuclideanDistance,
        _ => throw Unsupported(collectionName, $"distance '{distance}' through Microsoft.Extensions.VectorData"),
    };

    /// <summary>Whether a score coming from Faro grows with relevance for the declared metric.</summary>
    public static bool HigherIsBetter(string? distanceFunction, Distance distance)
    {
        if (distanceFunction is DistanceFunction.CosineSimilarity or DistanceFunction.DotProductSimilarity)
        {
            return true;
        }

        return distance switch
        {
            Distance.Cosine => distanceFunction is null or "",
            Distance.DotProduct => false,
            _ => false,
        };
    }

    /// <summary>Converts a Faro distance value into the score exposed by the abstractions.</summary>
    public static double ToScore(float raw, string? distanceFunction, Distance distance)
    {
        return (distance, distanceFunction) switch
        {
            (Distance.Cosine, null or "" or DistanceFunction.CosineSimilarity) => 1.0 - raw,
            (Distance.Cosine, DistanceFunction.CosineDistance) => raw,
            (Distance.DotProduct, DistanceFunction.DotProductSimilarity) => raw,
            (Distance.DotProduct, DistanceFunction.NegativeDotProductSimilarity) => -raw,
            (Distance.DotProduct, null or "") => raw,
            (Distance.Euclidean, DistanceFunction.EuclideanDistance) => Math.Sqrt(raw),
            _ => raw,
        };
    }

    public static void ValidateIndexKind(string? indexKind, string collectionName)
    {
        if (indexKind is null or "" or IndexKind.Hnsw or IndexKind.Flat or IndexKind.QuantizedFlat or IndexKind.Dynamic)
        {
            return;
        }

        throw Unsupported(collectionName, $"index kind '{indexKind}'");
    }

    public static FieldKind FieldKindFor(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string) || t == typeof(Guid))
        {
            return FieldKind.Keyword;
        }

        if (t == typeof(bool))
        {
            return FieldKind.Bool;
        }

        if (IsNumericLike(t))
        {
            return FieldKind.Numeric;
        }

        if (FaroModelBuilder.IsStringCollection(t))
        {
            return FieldKind.Tag;
        }

        throw new NotSupportedException($"payload field type '{type}' has no Faro field kind");
    }

    /// <summary>
    /// Whether values of <paramref name="type"/> are indexed as numbers: the numeric types, plus
    /// dates and times as their tick or day counts so that ranges keep their order.
    /// </summary>
    public static bool IsNumericLike(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        return FaroModelBuilder.IsNumeric(t) ||
               t == typeof(DateTime) || t == typeof(DateTimeOffset) ||
               t == typeof(DateOnly) || t == typeof(TimeOnly);
    }

    /// <summary>
    /// The numeric index value of a stored or filter value. <see cref="DateTime"/> and
    /// <see cref="TimeOnly"/> map to their ticks, <see cref="DateTimeOffset"/> to its UTC ticks and
    /// <see cref="DateOnly"/> to its day number. Numeric fields are doubles, so ticks are exact to
    /// about 13 microseconds for present-day dates.
    /// </summary>
    public static double ToNumber(object? value) => value switch
    {
        null => 0d,
        DateTime dateTime => dateTime.Ticks,
        DateTimeOffset dateTimeOffset => dateTimeOffset.UtcTicks,
        DateOnly date => date.DayNumber,
        TimeOnly time => time.Ticks,
        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
    };

    /// <summary>The keyword index value of a stored or filter value (strings, Guids and keys).</summary>
    public static string ToKeyword(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        Guid guid => guid.ToString("D", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    public static string FieldName(PropertyModel property) =>
        string.IsNullOrWhiteSpace(property.StorageName) ? property.ModelName : property.StorageName;

    public static NotSupportedException Unsupported(string collectionName, string detail) =>
        new($"Faro does not support {detail} (collection '{collectionName}')");
}
