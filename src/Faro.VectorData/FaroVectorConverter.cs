using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>Converts the native vector shapes of the abstractions into Faro's float spans.</summary>
internal static class FaroVectorConverter
{
    public const string SupportedVectorTypes =
        "float[], ReadOnlyMemory<float>, Memory<float>, IEnumerable<float>, IReadOnlyList<float>, IList<float> and Embedding<float>";

    /// <summary>
    /// The vector to search with: a native vector as is, anything else through the property's
    /// embedding generator.
    /// </summary>
    public static async ValueTask<float[]> ToSearchVectorAsync<TInput>(
        TInput value,
        VectorPropertyModel property,
        string collectionName,
        CancellationToken cancellationToken)
    {
        if (TryGetNativeVector(value, out float[]? native))
        {
            return native;
        }

        if (property.EmbeddingGenerationDispatcher is null)
        {
            throw new NotSupportedException(VectorDataStrings.InvalidSearchInputAndNoEmbeddingGeneratorWasConfigured(
                ((object?)value)?.GetType() ?? typeof(TInput), SupportedVectorTypes));
        }

        return await GenerateAsync(value, property, collectionName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The vector to index for a record's vector property value.</summary>
    public static async ValueTask<float[]> ToStorageVectorAsync(
        object? value,
        VectorPropertyModel property,
        string collectionName,
        CancellationToken cancellationToken)
    {
        if (value is null)
        {
            throw FaroVectorDataMapping.Unsupported(collectionName, $"a null value for vector property '{property.ModelName}'");
        }

        if (TryGetNativeVector(value, out float[]? native))
        {
            return native;
        }

        if (property.EmbeddingGenerationDispatcher is null)
        {
            throw FaroVectorDataMapping.Unsupported(
                collectionName, $"vector value of type '{value.GetType()}' (expected {SupportedVectorTypes})");
        }

        return await GenerateAsync(value, property, collectionName, cancellationToken).ConfigureAwait(false);
    }

    public static bool TryGetNativeVector(object? value, [NotNullWhen(true)] out float[]? vector)
    {
        switch (value)
        {
            case float[] array:
                vector = array;
                return true;
            case ReadOnlyMemory<float> readOnly:
                vector = readOnly.ToArray();
                return true;
            case Memory<float> memory:
                vector = memory.ToArray();
                return true;
            case Embedding<float> embedding:
                vector = embedding.Vector.ToArray();
                return true;
            case IReadOnlyList<float> list:
                vector = ToArray(list);
                return true;
            case IEnumerable<float> enumerable:
                vector = [.. enumerable];
                return true;
            default:
                vector = null;
                return false;
        }
    }

    /// <summary>
    /// Shapes a stored vector as the CLR type of a vector property, or returns
    /// <see langword="false"/> when that type is not a vector (an embedding generator input).
    /// The result never aliases <paramref name="stored"/>.
    /// </summary>
    public static bool TryShapeVector(float[] stored, Type propertyType, out object? shaped)
    {
        Type t = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        float[] copy = (float[])stored.Clone();
        if (t == typeof(float[]) || t == typeof(IEnumerable<float>) || t == typeof(IReadOnlyList<float>) ||
            t == typeof(IList<float>))
        {
            shaped = copy;
            return true;
        }

        if (t == typeof(ReadOnlyMemory<float>))
        {
            shaped = new ReadOnlyMemory<float>(copy);
            return true;
        }

        if (t == typeof(Memory<float>))
        {
            shaped = new Memory<float>(copy);
            return true;
        }

        if (t == typeof(Embedding<float>) || t == typeof(Microsoft.Extensions.AI.Embedding))
        {
            shaped = new Embedding<float>(copy);
            return true;
        }

        shaped = null;
        return false;
    }

    private static async ValueTask<float[]> GenerateAsync(
        object? value,
        VectorPropertyModel property,
        string collectionName,
        CancellationToken cancellationToken)
    {
        Microsoft.Extensions.AI.Embedding embedding =
            await property.GenerateEmbeddingAsync(value, cancellationToken).ConfigureAwait(false);
        if (TryGetNativeVector(embedding, out float[]? generated))
        {
            return generated;
        }

        throw FaroVectorDataMapping.Unsupported(
            collectionName, $"generated embeddings of type '{embedding.GetType()}' (expected Embedding<float>)");
    }

    private static float[] ToArray(IReadOnlyList<float> list)
    {
        var result = new float[list.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = list[i];
        }

        return result;
    }
}
