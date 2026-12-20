namespace Faro;

/// <summary>
/// Point-in-time operational statistics for a <see cref="FaroDb"/> instance, including file sizes,
/// write-ahead log growth and per-collection live/tombstone counts.
/// </summary>
/// <param name="Path">Full path of the main checkpoint file, or <see langword="null"/> in in-memory mode.</param>
/// <param name="IsInMemory">Whether the database runs in memory with no backing files.</param>
/// <param name="IsEncrypted">Whether the database files are encrypted at rest.</param>
/// <param name="Generation">Current checkpoint generation.</param>
/// <param name="CheckpointBytes">Size of the checkpoint file in bytes, or 0 when none has been written yet.</param>
/// <param name="WalBytes">Current size of the write-ahead log in bytes, or 0 in in-memory mode.</param>
/// <param name="WalRecordsSinceCheckpoint">Number of WAL records accumulated since the last checkpoint.</param>
/// <param name="Collections">Per-collection statistics, sorted by collection name.</param>
public sealed record FaroDbStats(
    string? Path,
    bool IsInMemory,
    bool IsEncrypted,
    ulong Generation,
    long CheckpointBytes,
    long WalBytes,
    long WalRecordsSinceCheckpoint,
    IReadOnlyList<CollectionStats> Collections);

/// <summary>
/// Operational statistics for one collection in a <see cref="FaroDb"/>.
/// </summary>
/// <param name="Name">Collection name.</param>
/// <param name="Dimensions">Vector dimensionality.</param>
/// <param name="Distance">Distance metric.</param>
/// <param name="LiveCount">Number of live searchable records.</param>
/// <param name="TotalSlotCount">Total internal node slots allocated (including tombstones).</param>
/// <param name="TombstoneCount">Number of deleted node slots awaiting compaction or vacuuming.</param>
/// <param name="IsOpen">Whether the collection has been opened in the current session.</param>
/// <param name="VocabularyCount">Distinct BM25 terms indexed when the collection is open, or <see langword="null"/> when not yet opened.</param>
public sealed record CollectionStats(
    string Name,
    int Dimensions,
    Distance Distance,
    int LiveCount,
    int TotalSlotCount,
    int TombstoneCount,
    bool IsOpen,
    int? VocabularyCount);
