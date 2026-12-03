using System.Globalization;
using Faro.Testing;

namespace Faro.AnnCompare;

/// <summary>Command-line options; every value has a default so the tool runs with no arguments.</summary>
internal sealed record Options(string Data, int Count, int Queries, int Dimensions, int K, int M, int EfConstruction, int[] EfValues)
{
    internal static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"expected an option name, got '{args[i]}'");
            }

            values[args[i][2..]] = args[i + 1];
        }

        if (args.Length % 2 != 0)
        {
            throw new ArgumentException($"option '{args[^1]}' has no value");
        }

        int Int(string name, int fallback) =>
            values.TryGetValue(name, out string? text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;

        int[] ef = values.TryGetValue("ef", out string? efText)
            ? efText.Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray()
            : [32, 64, 128, 256, 512];

        return new Options(
            values.GetValueOrDefault("data", "random"),
            Int("n", 5_000),
            Int("queries", 200),
            Int("dim", 384),
            Int("k", 10),
            Int("m", 16),
            Int("efc", 200),
            ef);
    }
}

/// <summary>Synthetic generators and readers for public dataset formats.</summary>
internal static class Datasets
{
    internal static (float[][] Data, float[][] Queries, string Description) Load(Options options)
    {
        if (options.Data == "random")
        {
            return (Random(options.Count, options.Dimensions, 0xA11CE),
                    Random(options.Queries, options.Dimensions, 0xB0B),
                    "synthetic random Gaussian");
        }

        if (options.Data == "clustered")
        {
            const int Clusters = 50;
            float[][] centroids = Random(Clusters, options.Dimensions, 0xC1u);
            return (Clustered(centroids, options.Count, 0xDA7A),
                    Clustered(centroids, options.Queries, 0x0E7),
                    $"synthetic clustered Gaussian ({Clusters} centroids)");
        }

        if (options.Data.StartsWith("fvecs:", StringComparison.Ordinal))
        {
            string[] paths = options.Data["fvecs:".Length..].Split(',');
            if (paths.Length != 2)
            {
                throw new ArgumentException("fvecs needs two files: fvecs:<base>,<queries>");
            }

            return (ReadFvecs(paths[0], options.Count), ReadFvecs(paths[1], options.Queries), $"fvecs {Path.GetFileName(paths[0])}");
        }

        if (options.Data.StartsWith("text:", StringComparison.Ordinal))
        {
            // The first --n lines are the base set; the next --queries lines are the queries.
            string path = options.Data["text:".Length..];
            float[][] all = ReadText(path, options.Count + options.Queries);
            return (all[..options.Count], all[options.Count..], $"text {Path.GetFileName(path)}");
        }

        throw new ArgumentException($"unknown --data '{options.Data}'");
    }

    internal static float[] Normalize(float[] vector)
    {
        double norm = Math.Sqrt(vector.Sum(value => (double)value * value));
        return norm == 0 ? vector : vector.Select(value => (float)(value / norm)).ToArray();
    }

    private static float[][] Random(int count, int dimensions, ulong seed) =>
        Enumerable.Range(0, count).Select(i => DeterministicRandom.GaussianVector(dimensions, DeterministicRandom.DeriveSeed(seed, i))).ToArray();

    private static float[][] Clustered(float[][] centroids, int count, ulong seed)
    {
        var result = new float[count][];
        for (int i = 0; i < count; i++)
        {
            float[] centroid = centroids[i % centroids.Length];
            float[] noise = DeterministicRandom.GaussianVector(centroid.Length, DeterministicRandom.DeriveSeed(seed, i));
            // Noise as wide as the centroid spread: clusters overlap, as real embedding topics do.
            result[i] = centroid.Zip(noise, (c, n) => c + n).ToArray();
        }

        return result;
    }

    private static float[][] ReadFvecs(string path, int limit)
    {
        // TEXMEX format: per vector, a little-endian int32 dimension followed by that many float32.
        using var reader = new BinaryReader(File.OpenRead(path));
        var vectors = new List<float[]>();
        while (vectors.Count < limit && reader.BaseStream.Position < reader.BaseStream.Length)
        {
            int dimensions = reader.ReadInt32();
            var vector = new float[dimensions];
            for (int i = 0; i < dimensions; i++)
            {
                vector[i] = reader.ReadSingle();
            }

            vectors.Add(vector);
        }

        return [.. vectors];
    }

    private static float[][] ReadText(string path, int limit)
    {
        var vectors = new List<float[]>();
        foreach (string line in File.ReadLines(path))
        {
            if (vectors.Count == limit)
            {
                break;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            vectors.Add(parts.Skip(1).Select(part => float.Parse(part, CultureInfo.InvariantCulture)).ToArray());
        }

        if (vectors.Count < limit)
        {
            throw new InvalidDataException($"{path} has {vectors.Count} vectors; {limit} needed");
        }

        return [.. vectors];
    }
}
