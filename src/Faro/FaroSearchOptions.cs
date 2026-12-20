using Faro.Filtering;

namespace Faro;

/// <summary>
/// Options controlling a vector search on <see cref="FaroCollection{T}"/> or
/// <see cref="FaroDbCollection{TKey, TPayload}"/>.
/// </summary>
public sealed class FaroSearchOptions
{
    /// <summary>Optional payload filter restricting which records may be returned.</summary>
    public Filter? Filter { get; set; }

    /// <summary>Optional HNSW beam width override; must be positive when specified.</summary>
    public int? EfSearch { get; set; }

    /// <summary>
    /// Optional inclusive score cutoff. For lower-is-closer metrics
    /// (<see cref="Distance.Cosine"/>, <see cref="Distance.Euclidean"/>, <see cref="Distance.Hamming"/>),
    /// only hits with <c>Score &lt;= ScoreThreshold</c> are returned. For
    /// <see cref="Distance.DotProduct"/>, only hits with <c>Score &gt;= ScoreThreshold</c> are
    /// returned. Must be finite when specified.
    /// </summary>
    public float? ScoreThreshold { get; set; }
}
