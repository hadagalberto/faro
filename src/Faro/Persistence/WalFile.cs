using System.Buffers.Binary;

namespace Faro.Persistence;

/// <summary>One decoded WAL record and the file offset of its frame. The payload is parsed by <see cref="FaroDb"/> replay.</summary>
internal readonly record struct WalRecord(byte Type, ReadOnlyMemory<byte> Payload, long Offset);

/// <summary>Result of scanning a write-ahead log.</summary>
internal sealed class WalReplay
{
    internal WalReplay(List<WalRecord> records, long validLength, bool resetRequired)
    {
        Records = records;
        ValidLength = validLength;
        ResetRequired = resetRequired;
    }

    /// <summary>Well-formed records, in log order, that belong on top of the checkpoint.</summary>
    internal List<WalRecord> Records { get; }

    /// <summary>End of the last record that may be kept; new frames are appended here.</summary>
    internal long ValidLength { get; set; }

    /// <summary>The log must be replaced by an empty one before any append (stale, damaged or missing header).</summary>
    internal bool ResetRequired { get; }
}

/// <summary>
/// Append-only write-ahead log with a CRC32C per record (Castagnoli) and a checkpoint generation
/// in its header (see <c>docs/file-format.md</c>).
/// </summary>
/// <remarks>
/// <para>
/// A damaged frame is a <em>torn tail</em> only when no CRC-valid frame follows it: a crash can
/// only cut the end of the log. When a valid frame does follow, the log was damaged in the
/// middle; recovery then refuses to open (strict) or keeps the prefix and preserves a copy
/// (salvage) instead of silently discarding committed records.
/// </para>
/// <para>
/// The header carries the generation of the checkpoint the records apply to. A log whose
/// generation is older than the checkpoint's is the leftover of a crash between installing a new
/// checkpoint and resetting the log; its records are already in the checkpoint, so it is ignored.
/// </para>
/// </remarks>
internal sealed class WalFile : IDisposable
{
    internal const string Suffix = ".wal";
    internal const int HeaderSizeV1 = 16;
    internal const int HeaderSize = 32;
    private const int FrameHeaderSize = 9;
    private const int MaxRecordBytes = 256 * 1024 * 1024;
    private const uint CurrentVersion = 2;

    /// <summary>Records appended between two fsyncs in Batched mode (they still reach the OS on every append).</summary>
    private const int FlushIntervalAppends = 256;

    private static readonly byte[] Magic = "FAROWAL1"u8.ToArray();

    private readonly string _path;
    private readonly Durability _durability;
    private readonly object _gate = new();
    private FileStream? _stream;
    private bool _dirty;
    private bool _disposed;
    private bool _discardTailOnFirstAppend;
    private int _appendsSinceFlush;

    /// <summary>Opens the log after <see cref="Scan"/> decided what to keep.</summary>
    /// <param name="path">Path of the WAL file.</param>
    /// <param name="durability">Flush policy.</param>
    /// <param name="replay">The scan result; appends start at <see cref="WalReplay.ValidLength"/>.</param>
    /// <param name="generation">Checkpoint generation written into a fresh header.</param>
    internal WalFile(string path, Durability durability, WalReplay replay, ulong generation)
    {
        _path = path;
        _durability = durability;
        _stream = new FileStream(
            path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);

        if (replay.ResetRequired || _stream.Length < HeaderSizeV1 || replay.ValidLength < HeaderSizeV1)
        {
            _stream.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            WriteHeader(generation);
            _stream.Flush(flushToDisk: true);
        }
        else
        {
            // Never append after bytes recovery decided not to keep: a frame written behind a torn
            // tail would be unreachable, and the next open would read the tail as mid-log damage.
            _stream.Seek(replay.ValidLength, SeekOrigin.Begin);
            _discardTailOnFirstAppend = _stream.Length > replay.ValidLength;
        }
    }

    internal string Path => _path;

    /// <summary>Appends one record. The caller builds the payload with a <see cref="ByteWriter"/>.</summary>
    internal void Append(byte type, ByteWriter payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(payload);

        ReadOnlySpan<byte> bytes = payload.Span;
        if (bytes.Length > MaxRecordBytes)
        {
            throw new InvalidOperationException("WAL record exceeds the maximum supported size");
        }

        var frame = new byte[FrameHeaderSize + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bytes.Length);
        Span<byte> typeByte = stackalloc byte[1];
        typeByte[0] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), Crc32C.Compute(typeByte, bytes));
        frame[8] = type;
        bytes.CopyTo(frame.AsSpan(FrameHeaderSize));

        lock (_gate)
        {
            if (_discardTailOnFirstAppend)
            {
                // TruncateTornTail = false left the damaged tail on disk at open; it must go before
                // the first new frame, or that frame would sit behind garbage.
                _stream!.SetLength(_stream.Position);
                _discardTailOnFirstAppend = false;
            }

            _stream!.Write(frame);
            _dirty = true;
            switch (_durability)
            {
                case Durability.Always:
                    _stream.Flush(flushToDisk: true);
                    _dirty = false;
                    break;

                case Durability.Batched:
                    if (++_appendsSinceFlush >= FlushIntervalAppends)
                    {
                        _stream.Flush(flushToDisk: true);
                        _appendsSinceFlush = 0;
                        _dirty = false;
                    }
                    else
                    {
                        // Improvement item 5: hand every acknowledged record to the OS. The page
                        // cache survives a process crash (kill -9, FailFast, OOM kill); only power
                        // loss can drop records written since the last fsync, as with SQLite's
                        // synchronous=NORMAL.
                        _stream.Flush(flushToDisk: false);
                    }

                    break;
            }
        }
    }

    /// <summary>Flushes pending records according to the configured durability mode.</summary>
    internal void Flush()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_durability != Durability.None)
            {
                _stream!.Flush(flushToDisk: true);
            }

            _dirty = false;
            _appendsSinceFlush = 0;
        }
    }

    /// <summary>
    /// Removes all WAL records and stamps the log with the generation of the checkpoint that now
    /// contains them. Called only after that checkpoint file is durable.
    /// </summary>
    internal void ResetAfterCheckpoint(ulong generation)
    {
        lock (_gate)
        {
            _stream!.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            WriteHeader(generation);
            _stream.Flush(flushToDisk: true);
            _dirty = false;
            _discardTailOnFirstAppend = false;
            _appendsSinceFlush = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_dirty && _durability == Durability.Batched)
            {
                _stream!.Flush(flushToDisk: true);
            }

            _dirty = false;
            _stream!.Dispose();
            _stream = null;
            _disposed = true;
        }
    }

    private void WriteHeader(ulong generation) => _stream!.Write(BuildHeader(generation));

    /// <summary>Builds a version-2 header: magic, version, reserved, generation, CRC32C of bytes [0,24).</summary>
    internal static byte[] BuildHeader(ulong generation)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), CurrentVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16, 8), generation);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), Crc32C.Compute(header.AsSpan(0, 24)));
        return header;
    }

    /// <summary>
    /// Scans a WAL file and decides which records apply on top of a checkpoint of generation
    /// <paramref name="checkpointGeneration"/>. Strict recovery throws on damage without touching
    /// the file; salvage copies the damaged log to <c>&lt;wal&gt;.corrupt</c> before keeping the prefix.
    /// </summary>
    internal static WalReplay Scan(
        string path,
        bool truncateTornTail,
        CheckpointRecovery recovery,
        CorruptionReport report,
        ulong checkpointGeneration)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            return new WalReplay([], 0, resetRequired: true);
        }

        byte[] bytes = File.ReadAllBytes(path);
        int headerSize = ReadHeader(bytes, out ulong generation);
        if (headerSize == 0)
        {
            // Shorter than any header: a crash while the header itself was being written (new
            // database or log reset). No frame can have been committed to this file.
            report.Add(0, -1, 0, bytes.Length,
                $"WAL '{path}' ends inside its header ({bytes.Length} bytes); started a fresh log",
                RecoveryIssueKind.TornTail);
            return new WalReplay([], 0, resetRequired: true);
        }

        if (headerSize < 0)
        {
            // A bad header is not a torn record: it is damage to the log itself. Never wipe it
            // silently. Strict mode refuses to open; salvage preserves a copy and reports it.
            report.Add(0, -1, 0, bytes.Length, $"WAL header is invalid or unsupported (file '{path}')");
            if (recovery == CheckpointRecovery.Fail)
            {
                throw new FaroCorruptionException(
                    $"WAL header is invalid or unsupported (file '{path}'); " +
                    "open with CheckpointRecovery.Salvage to preserve a copy and skip it");
            }

            PreserveCopy(path, bytes);
            return new WalReplay([], 0, resetRequired: true);
        }

        if (generation < checkpointGeneration)
        {
            // Improvement item 4: a crash after the checkpoint rename but before the log reset.
            // Every record in this log is already part of the newer checkpoint, and replaying it
            // again is wrong for non-idempotent records (collection drop and re-create).
            report.Add(0, -1, 0, bytes.Length,
                $"WAL generation {generation} predates checkpoint generation {checkpointGeneration}; " +
                "its records are already in the checkpoint, so the log was ignored and reset",
                RecoveryIssueKind.StaleLog);
            return new WalReplay([], 0, resetRequired: true);
        }

        if (generation > checkpointGeneration)
        {
            // The log belongs to a checkpoint this file is not (an older checkpoint restored over a
            // newer one, or a lost rename). Its records would be applied to the wrong base state.
            report.Add(0, -1, 0, bytes.Length,
                $"WAL generation {generation} is newer than checkpoint generation {checkpointGeneration}: " +
                "the checkpoint the log was written against is missing");
            if (recovery == CheckpointRecovery.Fail)
            {
                throw new FaroCorruptionException(
                    $"WAL '{path}' (generation {generation}) does not belong to checkpoint generation {checkpointGeneration}; " +
                    "open with CheckpointRecovery.Salvage to preserve a copy and start a new log");
            }

            PreserveCopy(path, bytes);
            return new WalReplay([], 0, resetRequired: true);
        }

        var records = new List<WalRecord>();
        int offset = headerSize;
        while (offset < bytes.Length && TryReadFrame(bytes, offset, out byte type, out int length))
        {
            records.Add(new WalRecord(type, bytes.AsMemory(offset + FrameHeaderSize, length).ToArray(), offset));
            offset += FrameHeaderSize + length;
        }

        if (offset == bytes.Length)
        {
            return new WalReplay(records, offset, resetRequired: false);
        }

        long next = FindNextValidFrame(bytes, offset + 1);
        if (next >= 0)
        {
            // Improvement item 3: a valid frame after a damaged one means committed records sit
            // behind the damage. Truncating here would silently discard them.
            report.Add(0, -1, offset, bytes.Length - offset,
                $"WAL '{path}' is damaged at offset {offset} but a valid record follows at offset {next}; " +
                $"{bytes.Length - offset} bytes of later records cannot be replayed");
            if (recovery == CheckpointRecovery.Fail)
            {
                throw new FaroCorruptionException(
                    $"WAL '{path}' is damaged at offset {offset} with valid records after it (offset {next}); " +
                    "the file was left untouched. Open with CheckpointRecovery.Salvage to keep the records " +
                    "before the damage and preserve a copy of the log");
            }

            PreserveCopy(path, bytes);
        }
        else
        {
            report.Add(0, -1, offset, bytes.Length - offset,
                $"WAL '{path}' ends with an incomplete record at offset {offset}; dropped {bytes.Length - offset} bytes",
                RecoveryIssueKind.TornTail);
        }

        if (truncateTornTail)
        {
            Truncate(path, offset);
        }

        return new WalReplay(records, offset, resetRequired: false);
    }

    /// <summary>
    /// Salvage path for a CRC-valid record that replay cannot apply: preserve the damaged log and
    /// cut it at that record so later appends are not hidden behind it.
    /// </summary>
    internal static void DiscardFrom(string path, long offset, bool truncate)
    {
        PreserveCopy(path, File.ReadAllBytes(path));
        if (truncate)
        {
            Truncate(path, offset);
        }
    }

    /// <summary>Returns the header size (16 for version 1, 32 for version 2), 0 when the file is shorter than a header, or -1 when it is invalid.</summary>
    private static int ReadHeader(byte[] bytes, out ulong generation)
    {
        generation = 0;
        if (bytes.Length < HeaderSizeV1)
        {
            return 0;
        }

        if (!bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return -1;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        if (version == 1)
        {
            // Version 1 (16 bytes) predates checkpoint generations; it is generation 0.
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4)) == Crc32C.Compute(bytes.AsSpan(0, 12))
                ? HeaderSizeV1
                : -1;
        }

        if (version != CurrentVersion)
        {
            return -1;
        }

        if (bytes.Length < HeaderSize)
        {
            return 0;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)) != Crc32C.Compute(bytes.AsSpan(0, 24)))
        {
            return -1;
        }

        generation = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(16, 8));
        return HeaderSize;
    }

    /// <summary>Validates the frame at <paramref name="offset"/>: length in range and CRC matching.</summary>
    private static bool TryReadFrame(byte[] bytes, int offset, out byte type, out int length)
    {
        type = 0;
        length = 0;
        if (bytes.Length - offset < FrameHeaderSize)
        {
            return false;
        }

        int declared = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
        if (declared <= 0 || declared > MaxRecordBytes || declared > bytes.Length - offset - FrameHeaderSize)
        {
            return false;
        }

        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
        type = bytes[offset + 8];
        if (Crc32C.Compute(bytes.AsSpan(offset + 8, 1), bytes.AsSpan(offset + FrameHeaderSize, declared)) != checksum)
        {
            return false;
        }

        length = declared;
        return true;
    }

    /// <summary>
    /// Looks for any CRC-valid frame starting at or after <paramref name="from"/>. The damaged
    /// frame's own length cannot be trusted, so every byte offset is a candidate. A candidate is
    /// checked cheaply first (known record type, length that fits, and either the end of the file
    /// or another plausible frame header right after it) before its CRC is computed, which keeps
    /// the scan near-linear even when the damage sits in front of a very long tail.
    /// </summary>
    internal static long FindNextValidFrame(byte[] bytes, int from)
    {
        for (int candidate = from; candidate <= bytes.Length - FrameHeaderSize - 1; candidate++)
        {
            if (!PlausibleFrameHeader(bytes, candidate, out int length))
            {
                continue;
            }

            int end = candidate + FrameHeaderSize + length;
            if (end != bytes.Length && !PlausibleFrameHeader(bytes, end, out _))
            {
                continue;
            }

            if (TryReadFrame(bytes, candidate, out _, out _))
            {
                return candidate;
            }
        }

        return -1;
    }

    private static bool PlausibleFrameHeader(byte[] bytes, int offset, out int length)
    {
        length = 0;
        if (bytes.Length - offset < FrameHeaderSize)
        {
            return false;
        }

        byte type = bytes[offset + 8];
        if (type is < 1 or > 4)
        {
            return false;
        }

        length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
        return length > 0 && length <= MaxRecordBytes && length <= bytes.Length - offset - FrameHeaderSize;
    }

    private static void PreserveCopy(string path, byte[] bytes) => File.WriteAllBytes(path + ".corrupt", bytes);

    private static void Truncate(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        if (stream.Length != length)
        {
            stream.SetLength(length);
            stream.Flush(flushToDisk: true);
        }
    }
}
