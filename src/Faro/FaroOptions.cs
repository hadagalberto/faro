using Faro.Persistence;

namespace Faro;

/// <summary>Options for opening or creating a <see cref="FaroDb"/>.</summary>
public sealed class FaroOptions
{
    /// <summary>WAL flush policy. Defaults to <see cref="Durability.Batched"/>.</summary>
    public Durability Durability { get; set; } = Durability.Batched;

    /// <summary>
    /// When <see langword="true"/> (the default), a torn WAL tail is truncated while the database
    /// opens. When <see langword="false"/>, the open leaves those bytes on disk, and they are cut
    /// just before the first new record is appended, so new records never sit behind a damaged tail.
    /// Either way the torn tail is listed on <see cref="FaroDb.RecoveryReport"/>.
    /// </summary>
    public bool TruncateTornTail { get; set; } = true;

    /// <summary>
    /// How damaged checkpoint pages and WAL headers are handled. Defaults to <see cref="CheckpointRecovery.Fail"/>:
    /// corruption raises <see cref="FaroCorruptionException"/> instead of being treated as absent data.
    /// Set to <see cref="CheckpointRecovery.Salvage"/> (or use <see cref="FaroDb.OpenWithRecovery"/>) to
    /// load everything that is still valid and inspect <see cref="FaroDb.RecoveryReport"/>.
    /// </summary>
    public CheckpointRecovery Recovery { get; set; } = CheckpointRecovery.Fail;

    /// <summary>
    /// The key for encryption at rest, or <see langword="null"/> (the default) for an unencrypted
    /// database. An encrypted database must be opened with the key it was written with; a wrong or
    /// missing key, or a key for an unencrypted file, raises <see cref="FaroEncryptionException"/>.
    /// See <c>docs/design/encryption-at-rest.md</c>.
    /// </summary>
    public FaroEncryption? Encryption { get; set; }

    /// <summary>
    /// When set to a positive byte count, <see cref="FaroDb"/> automatically runs a checkpoint
    /// after a write once the write-ahead log reaches or exceeds this size. Defaults to
    /// <see langword="null"/> (manual checkpointing only). Has no effect in in-memory mode.
    /// </summary>
    public long? AutoCheckpointWalBytes { get; set; }

    /// <summary>
    /// When set to a positive record count, <see cref="FaroDb"/> automatically runs a checkpoint
    /// after a write once this many WAL records have accumulated since the last checkpoint.
    /// Defaults to <see langword="null"/> (manual checkpointing only). Has no effect in in-memory mode.
    /// </summary>
    public int? AutoCheckpointRecords { get; set; }
}
