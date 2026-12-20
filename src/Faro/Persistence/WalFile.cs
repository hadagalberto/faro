using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Faro.Persistence;

/// <summary>One decoded WAL record. The payload is parsed by <see cref="FaroDb"/> replay.</summary>
internal readonly record struct WalRecord(byte Type, ReadOnlyMemory<byte> Payload);

/// <summary>The end of the recoverable prefix and whether a fresh header is required.</summary>
/// <remarks>
/// <para>
/// <c>Stale</c> marks a log whose records are all in the checkpoint already; its
/// records are overwritten before the reset (docs/design/secure-delete.md).
/// </para>
/// <para>
/// <c>Encryption</c> is the header of an encrypted log whose records are kept, so appends can
/// continue under the same file key.
/// </para>
/// </remarks>
internal readonly record struct WalReplay(
    long ValidLength, bool ResetRequired, bool Stale = false, EncryptionHeader? Encryption = null);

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

    /// <summary>Header of an encrypted log (version 3, docs/design/encryption-at-rest.md).</summary>
    internal const int EncryptedHeaderSize = 80;
    private const int FrameHeaderSize = 9;
    private const int MaxRecordBytes = 256 * 1024 * 1024;
    private const uint CurrentVersion = 2;
    private const uint EncryptedVersion = 3;
    private const int EncryptionHeaderOffset = 24;
    private const int EncryptedHeaderChecksumOffset = EncryptionHeaderOffset + EncryptionHeader.Size;

    /// <summary>Type byte of every frame in an encrypted log; the real type is inside the ciphertext.</summary>
    internal const byte SealedRecordType = 5;

    /// <summary>Nonce, record type byte and tag added to each payload in an encrypted log.</summary>
    private const int SealOverhead = FileCipher.NonceSize + 1 + FileCipher.TagSize;

    /// <summary>Records appended between two fsyncs in Batched mode (they still reach the OS on every append).</summary>
    private const int FlushIntervalAppends = 256;

    private static readonly byte[] Magic = "FAROWAL1"u8.ToArray();

    private readonly string _path;
    private readonly Durability _durability;
    private readonly object _gate = new();
    private FaroEncryption? _encryption;
    private FileStream? _stream;
    private FileCipher? _cipher;
    private ulong _generation;
    private bool _dirty;
    private bool _disposed;
    private bool _discardTailOnFirstAppend;
    private int _appendsSinceFlush;
    private long _recordCount;

    /// <summary>Opens the log after <see cref="Scan"/> decided what to keep.</summary>
    /// <param name="path">Path of the WAL file.</param>
    /// <param name="durability">Flush policy.</param>
    /// <param name="replay">The scan result; appends start at <see cref="WalReplay.ValidLength"/>.</param>
    /// <param name="generation">Checkpoint generation written into a fresh header.</param>
    /// <param name="truncateTornTail">Whether to remove a discarded tail immediately.</param>
    /// <param name="encryption">
    /// The key of an encrypted database: a fresh log gets a version-3 header with a new salt, and
    /// every frame is sealed. <see cref="Scan"/> already checked that a kept log matches it.
    /// </param>
    /// <param name="replayedRecords">Number of records replayed from this log during open.</param>
    internal WalFile(
        string path, Durability durability, WalReplay replay, ulong generation, bool truncateTornTail,
        FaroEncryption? encryption = null, long replayedRecords = 0)
    {
        _path = path;
        _durability = durability;
        _encryption = encryption;
        _generation = generation;
        _stream = new FileStream(
            path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);

        if (replay.ResetRequired || _stream.Length < HeaderSizeV1 || replay.ValidLength < HeaderSizeV1)
        {
            if (replay.Stale)
            {
                // Left by a crash between installing a checkpoint and resetting the log (an
                // interrupted Purge included). Every record is in the checkpoint; overwrite them
                // rather than release their blocks unchanged.
                OverwriteRecords(_stream);
            }

            _stream.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            WriteHeader(generation);
            _stream.Flush(flushToDisk: true);
            _recordCount = 0;
        }
        else
        {
            _recordCount = replayedRecords;
            if (replay.Encryption is not null)
            {
                _cipher = replay.Encryption.CreateCipher(
                    encryption ?? throw new InvalidOperationException("an encrypted log needs its key"),
                    FilePurpose.Wal);
            }

            // Never append after bytes recovery decided not to keep: a frame written behind a torn
            // tail would be unreachable, and the next open would read the tail as mid-log damage.
            _stream.Seek(replay.ValidLength, SeekOrigin.Begin);
            if (truncateTornTail && _stream.Length > replay.ValidLength)
            {
                _stream.SetLength(replay.ValidLength);
                _stream.Flush(flushToDisk: true);
            }

            _discardTailOnFirstAppend = _stream.Length > replay.ValidLength;
        }
    }

    internal string Path => _path;

    /// <summary>Current logical size of the WAL file in bytes.</summary>
    internal long LengthBytes
    {
        get
        {
            lock (_gate)
            {
                return _disposed || _stream is null ? 0 : Math.Max(_stream.Length, _stream.Position);
            }
        }
    }

    /// <summary>Number of records accumulated in this WAL since the last checkpoint or open reset.</summary>
    internal long RecordCount
    {
        get
        {
            lock (_gate)
            {
                return _recordCount;
            }
        }
    }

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

        lock (_gate)
        {
            if (_discardTailOnFirstAppend)
            {
                // TruncateTornTail = false left the damaged tail on disk at open; it must go before
                // the first new frame, or that frame would sit behind garbage.
                _stream!.SetLength(_stream.Position);
                _discardTailOnFirstAppend = false;
            }

            byte[] frame = _cipher is null
                ? BuildFrame(type, bytes)
                : BuildSealedFrame(_cipher, _stream!.Position, _generation, type, bytes);
            _stream!.Write(frame);
            _recordCount++;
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

    private static byte[] BuildFrame(byte type, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[FrameHeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        Span<byte> typeByte = stackalloc byte[1];
        typeByte[0] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), Crc32C.Compute(typeByte, payload));
        frame[8] = type;
        payload.CopyTo(frame.AsSpan(FrameHeaderSize));
        return frame;
    }

    /// <summary>
    /// Builds an encrypted frame: the usual header with type <see cref="SealedRecordType"/>, then a
    /// random nonce and the AES-GCM seal of <c>(type || payload)</c>, bound to the frame's offset
    /// and the log's generation. The CRC32C covers the stored bytes, so torn-tail detection is the
    /// same as for plaintext frames.
    /// </summary>
    private static byte[] BuildSealedFrame(FileCipher cipher, long offset, ulong generation, byte type, ReadOnlySpan<byte> payload)
    {
        int storedLength = payload.Length + SealOverhead;
        var frame = new byte[FrameHeaderSize + storedLength];
        var plaintext = new byte[payload.Length + 1];
        plaintext[0] = type;
        payload.CopyTo(plaintext.AsSpan(1));

        Span<byte> nonce = frame.AsSpan(FrameHeaderSize, FileCipher.NonceSize);
        FileCipher.RandomNonce(nonce);
        cipher.Seal(nonce, plaintext, FrameAssociatedData(offset, generation), frame.AsSpan(FrameHeaderSize + FileCipher.NonceSize));
        CryptographicOperations.ZeroMemory(plaintext);

        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), storedLength);
        frame[8] = SealedRecordType;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), Crc32C.Compute(frame.AsSpan(8)));
        return frame;
    }

    /// <summary>Associated data of an encrypted frame: its offset in the file and the log generation.</summary>
    private static byte[] FrameAssociatedData(long offset, ulong generation)
    {
        var data = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(data, offset);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), generation);
        return data;
    }

    /// <summary>Decrypts a CRC-valid frame of an encrypted log; a frame that fails authentication is malformed.</summary>
    private static WalRecord Unseal(FileCipher cipher, long offset, ulong generation, byte type, byte[] stored)
    {
        if (type != SealedRecordType || stored.Length < SealOverhead)
        {
            throw new InvalidDataException($"record type {type} is not a sealed record of an encrypted log");
        }

        byte[]? plaintext = cipher.TryOpen(
            stored.AsSpan(0, FileCipher.NonceSize), stored.AsSpan(FileCipher.NonceSize), FrameAssociatedData(offset, generation));
        if (plaintext is null)
        {
            throw new InvalidDataException("record failed authentication");
        }

        return new WalRecord(plaintext[0], plaintext.AsMemory(1));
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
    /// Overwrites every record (and any discarded tail) with zeros and flushes them to the device,
    /// keeping the file length and the header. Called only after the checkpoint that contains the
    /// records is durable and installed, and followed by <see cref="ResetAfterCheckpoint"/>.
    /// </summary>
    /// <remarks>
    /// The header, which still carries the generation the records were written against, is left
    /// intact: a crash part-way through leaves a log older than the installed checkpoint, which the
    /// next open ignores as stale instead of replaying half-erased records
    /// (docs/design/secure-delete.md).
    /// </remarks>
    internal void OverwriteRecords()
    {
        lock (_gate)
        {
            OverwriteRecords(_stream!);
        }
    }

    private static void OverwriteRecords(FileStream stream)
    {
        stream.Flush(flushToDisk: false);
        long length = stream.Length;
        int headerSize = HeaderSizeV1;
        if (length >= 12)
        {
            Span<byte> prefix = stackalloc byte[12];
            stream.Seek(0, SeekOrigin.Begin);
            stream.ReadExactly(prefix);
            headerSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix[8..]) switch
            {
                1 => HeaderSizeV1,
                EncryptedVersion => EncryptedHeaderSize,
                _ => HeaderSize,
            };
        }

        SecureErase.Overwrite(stream, Math.Min(headerSize, length), length);
        stream.Seek(length, SeekOrigin.Begin);
    }

    /// <summary>
    /// Removes all WAL records and stamps the log with the generation of the checkpoint that now
    /// contains them. Called only after that checkpoint file is durable.
    /// </summary>
    /// <param name="generation">Generation of the checkpoint that holds the records.</param>
    /// <param name="encryption">
    /// The key of that checkpoint: the fresh log is written under it (a new salt either way), or
    /// in plaintext when it is <see langword="null"/>. Differs from the current key after a rekey.
    /// </param>
    internal void ResetAfterCheckpoint(ulong generation, FaroEncryption? encryption)
    {
        lock (_gate)
        {
            _encryption = encryption;
            _stream!.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            WriteHeader(generation);
            _stream.Flush(flushToDisk: true);
            _dirty = false;
            _discardTailOnFirstAppend = false;
            _appendsSinceFlush = 0;
            _recordCount = 0;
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
            _cipher?.Dispose();
            _cipher = null;
            _disposed = true;
        }
    }

    /// <summary>
    /// Writes a fresh header. An encrypted log draws a new salt, so every log instance (after each
    /// checkpoint) has its own file key and the random frame nonces never meet an older key.
    /// </summary>
    private void WriteHeader(ulong generation)
    {
        _cipher?.Dispose();
        _cipher = null;
        _generation = generation;
        if (_encryption is null)
        {
            _stream!.Write(BuildHeader(generation));
            return;
        }

        EncryptionHeader encryptionHeader = EncryptionHeader.Create(_encryption);
        _stream!.Write(BuildEncryptedHeader(generation, encryptionHeader));
        _cipher = encryptionHeader.CreateCipher(_encryption, FilePurpose.Wal);
    }

    /// <summary>
    /// Builds a version-3 header: magic, version, reserved, generation, the encryption header,
    /// CRC32C of bytes [0,76).
    /// </summary>
    internal static byte[] BuildEncryptedHeader(ulong generation, EncryptionHeader encryption)
    {
        var header = new byte[EncryptedHeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), EncryptedVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16, 8), generation);
        encryption.Write(header.AsSpan(EncryptionHeaderOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(
            header.AsSpan(EncryptedHeaderChecksumOffset, 4), Crc32C.Compute(header.AsSpan(0, EncryptedHeaderChecksumOffset)));
        return header;
    }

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
    /// <remarks>
    /// An encrypted log (version 3) must match <paramref name="encryption"/>; a missing, wrong or
    /// unexpected key is <see cref="FaroEncryptionException"/> in both modes. A stale log is ignored
    /// before its key is checked (after a key change it is still under the old key), and a log too
    /// short for its header holds no record. Frames are checked by CRC32C first, so a torn tail is
    /// classified exactly as in a plaintext log; a CRC-valid frame that fails authentication is a
    /// malformed record (docs/design/encryption-at-rest.md, "Torn tail and damage").
    /// </remarks>
    internal static WalReplay Scan(
        string path,
        CheckpointRecovery recovery,
        CorruptionReport report,
        ulong checkpointGeneration,
        Action<WalRecord> apply,
        FaroEncryption? encryption = null)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            return new WalReplay(0, ResetRequired: true);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long fileLength = stream.Length;
        Span<byte> header = stackalloc byte[(int)Math.Min(EncryptedHeaderSize, fileLength)];
        stream.ReadExactly(header);
        int headerSize = ReadHeader(header, out ulong generation, out EncryptionHeader? encryptionHeader);
        if (headerSize == 0)
        {
            // Shorter than any header: a crash while the header itself was being written (new
            // database or log reset). No frame can have been committed to this file.
            report.Add(0, -1, 0, fileLength,
                $"WAL '{path}' ends inside its header ({fileLength} bytes); started a fresh log",
                RecoveryIssueKind.TornTail);
            return new WalReplay(0, ResetRequired: true);
        }

        if (headerSize < 0)
        {
            // A bad header is not a torn record: it is damage to the log itself. Never wipe it
            // silently. Strict mode refuses to open; salvage preserves a copy and reports it.
            report.Add(0, -1, 0, fileLength, $"WAL header is invalid or unsupported (file '{path}')");
            if (recovery == CheckpointRecovery.Fail)
            {
                throw new FaroCorruptionException(
                    $"WAL header is invalid or unsupported (file '{path}'); " +
                    "open with CheckpointRecovery.Salvage to preserve a copy and skip it");
            }

            PreserveCopy(path);
            return new WalReplay(0, ResetRequired: true);
        }

        if (generation < checkpointGeneration)
        {
            // Improvement item 4: a crash after the checkpoint rename but before the log reset.
            // Every record in this log is already part of the newer checkpoint, and replaying it
            // again is wrong for non-idempotent records (collection drop and re-create).
            report.Add(0, -1, 0, fileLength,
                $"WAL generation {generation} predates checkpoint generation {checkpointGeneration}; " +
                "its records are already in the checkpoint, so the log was ignored and reset",
                RecoveryIssueKind.StaleLog);
            return new WalReplay(0, ResetRequired: true, Stale: true);
        }

        if (generation > checkpointGeneration)
        {
            // The log belongs to a checkpoint this file is not (an older checkpoint restored over a
            // newer one, or a lost rename). Its records would be applied to the wrong base state.
            report.Add(0, -1, 0, fileLength,
                $"WAL generation {generation} is newer than checkpoint generation {checkpointGeneration}: " +
                "the checkpoint the log was written against is missing");
            if (recovery == CheckpointRecovery.Fail)
            {
                throw new FaroCorruptionException(
                    $"WAL '{path}' (generation {generation}) does not belong to checkpoint generation {checkpointGeneration}; " +
                    "open with CheckpointRecovery.Salvage to preserve a copy and start a new log");
            }

            PreserveCopy(path);
            return new WalReplay(0, ResetRequired: true);
        }

        if (encryptionHeader is not null)
        {
            encryptionHeader.Verify(encryption, path);
        }
        else if (encryption is not null)
        {
            throw new FaroEncryptionException(
                FaroEncryptionError.NotEncrypted,
                $"WAL '{path}' is not encrypted; open the database without FaroOptions.Encryption, then call FaroDb.Rekey to encrypt it");
        }

        using FileCipher? cipher = encryptionHeader?.CreateCipher(encryption!, FilePurpose.Wal);
        int maxPayload = cipher is null ? MaxRecordBytes : MaxRecordBytes + SealOverhead;
        long offset = headerSize;
        Span<byte> frame = stackalloc byte[FrameHeaderSize];
        while (fileLength - offset >= FrameHeaderSize)
        {
            stream.Position = offset;
            stream.ReadExactly(frame);
            int length = FrameLength(frame, fileLength - offset, maxPayload);
            if (length == 0)
            {
                break;
            }

            var payload = new byte[length];
            stream.ReadExactly(payload);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
            if (Crc32C.Compute(frame[8..], payload) != checksum)
            {
                break;
            }

            try
            {
                apply(cipher is null
                    ? new WalRecord(frame[8], payload)
                    : Unseal(cipher, offset, generation, frame[8], payload));
            }
            catch (InvalidDataException error)
            {
                string reason = $"WAL record type {frame[8]} at offset {offset} cannot be applied: {error.Message}";
                report.Add(0, -1, offset, length + (long)FrameHeaderSize, reason);
                if (recovery == CheckpointRecovery.Fail)
                {
                    throw new FaroCorruptionException(reason + ". The file was left untouched", error);
                }

                PreserveCopy(path);
                return new WalReplay(offset, ResetRequired: false, Encryption: encryptionHeader);
            }

            offset += FrameHeaderSize + (long)length;
        }

        if (offset != fileLength)
        {
            long? next = FindNextValidFrame(stream, offset + 1, cipher is not null);
            if (next != -1)
            {
                string detail = next.HasValue ? $"a valid record follows at offset {next}"
                    : "the checksum scan budget was exhausted";
                string reason = $"WAL '{path}' is damaged at offset {offset} and {detail}";
                report.Add(0, -1, offset, fileLength - offset, reason);
                if (recovery == CheckpointRecovery.Fail)
                {
                    throw new FaroCorruptionException(reason + ". The file was left untouched");
                }

                PreserveCopy(path);
            }
            else
            {
                report.Add(0, -1, offset, fileLength - offset,
                    $"WAL '{path}' ends with an incomplete record at offset {offset}; dropped {fileLength - offset} bytes",
                    RecoveryIssueKind.TornTail);
            }
        }

        return new WalReplay(offset, ResetRequired: false, Encryption: encryptionHeader);
    }

    /// <summary>
    /// Returns the header size (16 for version 1, 32 for version 2, 80 for version 3), 0 when the
    /// file is shorter than its header, or -1 when it is invalid. A version-3 header also yields
    /// its encryption header.
    /// </summary>
    private static int ReadHeader(ReadOnlySpan<byte> bytes, out ulong generation, out EncryptionHeader? encryption)
    {
        generation = 0;
        encryption = null;
        if (bytes.Length < HeaderSizeV1)
        {
            return 0;
        }

        if (!bytes[..Magic.Length].SequenceEqual(Magic))
        {
            return -1;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        if (version == 1)
        {
            // Version 1 (16 bytes) predates checkpoint generations; it is generation 0.
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]) == Crc32C.Compute(bytes[..12])
                ? HeaderSizeV1
                : -1;
        }

        if (version == EncryptedVersion)
        {
            if (bytes.Length < EncryptedHeaderSize)
            {
                return 0;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[EncryptedHeaderChecksumOffset..]) !=
                Crc32C.Compute(bytes[..EncryptedHeaderChecksumOffset]))
            {
                return -1;
            }

            generation = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
            encryption = EncryptionHeader.Read(bytes[EncryptionHeaderOffset..]);
            return EncryptedHeaderSize;
        }

        if (version != CurrentVersion)
        {
            return -1;
        }

        if (bytes.Length < HeaderSize)
        {
            return 0;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]) != Crc32C.Compute(bytes[..24]))
        {
            return -1;
        }

        generation = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        return HeaderSize;
    }

    private static int FrameLength(ReadOnlySpan<byte> header, long remaining, int maxPayload)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        return length > 0 && length <= maxPayload && length <= remaining - FrameHeaderSize ? length : 0;
    }

    /// <summary>
    /// Returns the next checksummed frame, -1 when none is found, or null when the checksum work
    /// limit prevents classifying the tail safely. A frame can precede another damaged frame.
    /// An encrypted log only holds sealed frames, so only that type is a candidate there.
    /// </summary>
    private static long? FindNextValidFrame(FileStream stream, long from, bool encrypted)
    {
        int maxPayload = encrypted ? MaxRecordBytes + SealOverhead : MaxRecordBytes;
        const int BlockSize = 64 * 1024;
        long fileLength = stream.Length;
        long remaining = fileLength - from;
        long budget = Math.Max(BlockSize, Math.Min(remaining, long.MaxValue / 8) * 8);
        var block = new byte[BlockSize + FrameHeaderSize - 1];
        var checksumBuffer = new byte[BlockSize];
        for (long start = from; start <= fileLength - FrameHeaderSize; start += BlockSize)
        {
            int bytes = (int)Math.Min(block.Length, fileLength - start);
            stream.Position = start;
            stream.ReadExactly(block.AsSpan(0, bytes));
            int candidates = bytes - FrameHeaderSize + 1;
            for (int i = 0; i < candidates; i++)
            {
                ReadOnlySpan<byte> header = block.AsSpan(i, FrameHeaderSize);
                if (encrypted ? header[8] != SealedRecordType : header[8] is < 1 or > 4)
                {
                    continue;
                }

                long offset = start + i;
                int length = FrameLength(header, fileLength - offset, maxPayload);
                if (length == 0)
                {
                    continue;
                }

                budget -= length;
                if (budget < 0)
                {
                    return null;
                }

                uint crc = Crc32C.Update(Crc32C.Initial, header[8..]);
                stream.Position = offset + FrameHeaderSize;
                for (int left = length; left > 0;)
                {
                    int size = Math.Min(left, checksumBuffer.Length);
                    Span<byte> chunk = checksumBuffer.AsSpan(0, size);
                    stream.ReadExactly(chunk);
                    crc = Crc32C.Update(crc, chunk);
                    left -= size;
                }

                if (~crc == BinaryPrimitives.ReadUInt32LittleEndian(header[4..]))
                {
                    return offset;
                }
            }
        }

        return -1;
    }

    private static void PreserveCopy(string path) => File.Copy(path, path + ".corrupt", overwrite: true);
}
