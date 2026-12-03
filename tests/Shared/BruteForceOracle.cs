namespace Faro.Testing;

/// <summary>
/// Exact k-nearest-neighbour ground truth computed in double precision, independently of every
/// index in the library (it does not call <c>FlatIndex</c>, <c>Distances</c> or the SIMD kernels).
/// Recall gates compare an approximate index against this oracle.
/// </summary>
/// <remarks>
/// Metric definitions follow the textbook formulas: Euclidean ranks by the L2 distance
/// <c>sqrt(sum (a_i - b_i)^2)</c> (ranking by its square is equivalent), cosine ranks by
/// <c>dot(a, b) / (|a| |b|)</c> (higher is closer), and dot product ranks by <c>dot(a, b)</c>
/// (higher is closer). Ties are broken by the lower id so the oracle is deterministic.
/// </remarks>
internal static class BruteForceOracle
{
    /// <summary>The metric used to rank candidates.</summary>
    internal enum Metric
    {
        Euclidean,
        Cosine,
        DotProduct,
    }

    /// <summary>Returns the ids of the <paramref name="k"/> nearest live vectors, best first.</summary>
    /// <param name="vectors">Stored vectors indexed by id; <see langword="null"/> entries are skipped (deleted).</param>
    /// <param name="query">The query vector.</param>
    /// <param name="k">Number of neighbours to return.</param>
    /// <param name="metric">Ranking metric.</param>
    internal static int[] TopK(IReadOnlyList<float[]?> vectors, ReadOnlySpan<float> query, int k, Metric metric)
    {
        double queryNorm = 0;
        for (int i = 0; i < query.Length; i++)
        {
            queryNorm += (double)query[i] * query[i];
        }

        queryNorm = Math.Sqrt(queryNorm);
        var scored = new List<(double Closeness, int Id)>(vectors.Count);
        for (int id = 0; id < vectors.Count; id++)
        {
            float[]? vector = vectors[id];
            if (vector is null)
            {
                continue;
            }

            double dot = 0;
            double squaredDistance = 0;
            double norm = 0;
            for (int i = 0; i < query.Length; i++)
            {
                double a = query[i];
                double b = vector[i];
                dot += a * b;
                norm += b * b;
                squaredDistance += (a - b) * (a - b);
            }

            // Larger "closeness" is better for every metric so one sort order serves all three.
            double closeness = metric switch
            {
                Metric.Euclidean => -squaredDistance,
                Metric.Cosine => norm == 0 || queryNorm == 0 ? double.NegativeInfinity : dot / (Math.Sqrt(norm) * queryNorm),
                _ => dot,
            };
            scored.Add((closeness, id));
        }

        scored.Sort(static (x, y) =>
        {
            int byCloseness = y.Closeness.CompareTo(x.Closeness);
            return byCloseness != 0 ? byCloseness : x.Id.CompareTo(y.Id);
        });

        int count = Math.Min(k, scored.Count);
        var result = new int[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = scored[i].Id;
        }

        return result;
    }

    /// <summary>Fraction of <paramref name="truth"/> present in <paramref name="found"/> (recall@|truth|).</summary>
    internal static double Recall(IReadOnlyCollection<int> truth, IEnumerable<int> found)
    {
        if (truth.Count == 0)
        {
            return 1.0;
        }

        var expected = new HashSet<int>(truth);
        int hits = found.Count(expected.Contains);
        return (double)hits / truth.Count;
    }
}
