namespace Faro;

/// <summary>Controls when committed WAL records reach the operating system and stable storage.</summary>
public enum Durability
{
    /// <summary>
    /// Fsync after every WAL record. Every acknowledged write survives a process crash and a power
    /// loss. Slowest, strongest guarantee.
    /// </summary>
    Always = 0,

    /// <summary>
    /// Default. Every WAL record is handed to the operating system before the call returns, so
    /// every acknowledged write survives a process crash (<c>kill -9</c>, <c>Environment.FailFast</c>,
    /// an out-of-memory kill or an unhandled exception elsewhere in the process). Fsync runs once per
    /// commit group (end of <c>UpsertBatch</c>, explicit <see cref="FaroDb.Flush"/>, checkpoint or
    /// dispose) and at least every 256 records, so a power loss or OS crash can lose records written
    /// since the last fsync. This is the guarantee of SQLite's <c>synchronous=NORMAL</c>.
    /// </summary>
    Batched = 1,

    /// <summary>
    /// No guarantee. No fsync at all, and records stay in the 64 KB <c>FileStream</c> buffer until it
    /// fills, so a process crash as well as a power failure can lose recent commits. Use only for
    /// data that can be rebuilt from another source.
    /// </summary>
    None = 2,
}
