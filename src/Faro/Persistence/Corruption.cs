using System.Globalization;
using System.Text;

namespace Faro.Persistence;

/// <summary>How <see cref="FaroDb"/> reacts to damaged data in a checkpoint or WAL.</summary>
public enum CheckpointRecovery
{
    /// <summary>Default. Raise <see cref="FaroCorruptionException"/> instead of silently dropping data.</summary>
    Fail = 0,

    /// <summary>Opt in to salvaging undamaged data. Everything skipped is reported on <see cref="FaroDb.RecoveryReport"/>.</summary>
    Salvage = 1,
}

/// <summary>What kind of event a <see cref="CorruptionIssue"/> records.</summary>
public enum RecoveryIssueKind
{
    /// <summary>Damaged data. In <see cref="CheckpointRecovery.Fail"/> mode the open throws; in salvage mode the region was skipped.</summary>
    Corruption = 0,

    /// <summary>
    /// The WAL ended inside a record, the expected result of a crash during an append. The
    /// incomplete record was never acknowledged as durable and was dropped. Not an error.
    /// </summary>
    TornTail = 1,

    /// <summary>
    /// The WAL predates the checkpoint (a crash between installing a checkpoint and resetting the
    /// log). Its records are already in the checkpoint, so it was ignored. Not an error.
    /// </summary>
    StaleLog = 2,
}

/// <summary>One damaged region or recovery decision.</summary>
/// <param name="PageKind">Checkpoint page kind byte, or <c>0</c> for a WAL/header problem.</param>
/// <param name="CollectionId">Owning collection id, or <c>-1</c> when unknown.</param>
/// <param name="Offset">Absolute file offset of the region.</param>
/// <param name="Length">Length of the region in bytes.</param>
/// <param name="Reason">Human-readable cause (bad checksum, out of bounds, malformed page, ...).</param>
public sealed record CorruptionIssue(byte PageKind, int CollectionId, long Offset, long Length, string Reason)
{
    /// <summary>Whether this entry is damage or an expected crash-recovery decision.</summary>
    public RecoveryIssueKind Kind { get; init; } = RecoveryIssueKind.Corruption;

    /// <summary>One line: kind, page kind, collection, offset, length and reason.</summary>
    public override string ToString() => string.Format(
        CultureInfo.InvariantCulture,
        "{0}: page kind {1}, collection {2}, offset {3}, length {4}: {5}",
        Kind, PageKind, CollectionId, Offset, Length, Reason);
}

/// <summary>Everything recovery skipped or decided while a database was opened.</summary>
public sealed class CorruptionReport
{
    private readonly List<CorruptionIssue> _issues = [];

    internal void Add(
        byte pageKind, int collectionId, long offset, long length, string reason,
        RecoveryIssueKind kind = RecoveryIssueKind.Corruption) =>
        _issues.Add(new CorruptionIssue(pageKind, collectionId, offset, length, reason) { Kind = kind });

    internal void Add(CorruptionIssue issue) => _issues.Add(issue);

    /// <summary>Damaged regions and recovery decisions, in the order they were encountered.</summary>
    public IReadOnlyList<CorruptionIssue> Issues => _issues;

    /// <summary>Whether recovery recorded anything at all, including torn tails and stale logs.</summary>
    public bool HasIssues => _issues.Count > 0;

    /// <summary>Whether any entry is <see cref="RecoveryIssueKind.Corruption"/> (data was damaged, not just cut by a crash).</summary>
    public bool HasCorruption => _issues.Exists(static issue => issue.Kind == RecoveryIssueKind.Corruption);

    /// <summary>A readable summary: the entry count, then one line per entry.</summary>
    public override string ToString()
    {
        if (_issues.Count == 0)
        {
            return "recovery report: no issues";
        }

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"recovery report: {_issues.Count} issue(s)");
        foreach (CorruptionIssue issue in _issues)
        {
            text.AppendLine().Append("  ").Append(issue);
        }

        return text.ToString();
    }
}

/// <summary>
/// Raised when a checkpoint page or WAL structure fails validation. Derives from
/// <see cref="IOException"/> (the file is unreadable as a database), while callers that care can
/// distinguish corruption explicitly.
/// </summary>
public sealed class FaroCorruptionException : IOException
{
    /// <summary>Creates a corruption error with a diagnostic message.</summary>
    public FaroCorruptionException(string message) : base(message) { }

    /// <summary>Creates a corruption error with a diagnostic message and underlying cause.</summary>
    public FaroCorruptionException(string message, Exception innerException) : base(message, innerException) { }
}
