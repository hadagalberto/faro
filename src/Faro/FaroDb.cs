using Faro.Hybrid;
using Faro.Payload;
using Faro.Persistence;

namespace Faro;

/// <summary>Implemented by collections that can contribute to a checkpoint.</summary>
internal interface IPersistedCollection
{
    int CollectionId { get; }
    Bm25Snapshot GetTextSnapshot();
    void Rebind(MappedVectorRegion region);
}

/// <summary>
/// An embedded database: one <c>.faro</c> file plus a write-ahead log, or a pure in-memory instance.
/// </summary>
/// <remarks>
/// Opening reads the checkpoint (if any), replays the WAL and truncates a torn tail. Mutations are
/// appended to the WAL before the process considers them durable; <see cref="Checkpoint"/> compacts
/// the log into a new file installed with an atomic rename. Vectors stored in the checkpoint are
/// read through a memory map, while vectors added since the last checkpoint live in arrays.
/// </remarks>
public sealed class FaroDb : IDisposable, IAsyncDisposable
{
    private readonly object _collectionGate = new();
    private readonly Dictionary<string, object> _collections = new(StringComparer.Ordinal);
    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.SupportsRecursion);
    private readonly DatabaseState _state = new();
    private readonly HashSet<(int CollectionId, int NodeId)> _walUpdatedNodes = [];
    private Dictionary<int, Dictionary<int, long>> _vectorOffsets = [];
    private MappedVectorRegion? _mapped;
    private WalFile? _wal;
    private readonly CorruptionReport _recoveryReport = new();
    private ulong _generation;
    private FileStream? _lock;
    private bool _disposed;

    private FaroDb(string? path, FaroOptions options, bool inMemory)
    {
        Path = path;
        IsInMemory = inMemory;
        Options = options;

        if (inMemory)
        {
            return;
        }

        // Improvement item 12c: one writer per database. Two instances used to surface a raw
        // sharing-violation IOException on the WAL (or, on some platforms, interleave writes).
        _lock = AcquireLock(path!);
        try
        {
            Load(path!, options);
        }
        catch
        {
            _wal?.Dispose();
            _mapped?.Dispose();
            _lock.Dispose();
            throw;
        }
    }

    private static FileStream AcquireLock(string path)
    {
        try
        {
            return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when (error is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException)
        {
            throw new FaroDatabaseLockedException(path, error);
        }
    }

    private void Load(string path, FaroOptions options)
    {
        CheckpointData checkpoint = Faro.Persistence.Checkpoint.Read(path!, options.Recovery, _recoveryReport);
        _generation = checkpoint.Generation;
        foreach ((int id, CollectionDefinition definition) in checkpoint.Definitions)
        {
            // Checkpoint.Read only returns collections whose definition, vector, graph, payload and
            // text pages were all present and consistent (improvement item 2).
            CollectionState state = _state.Add(definition);
            state.ReplaceAll(checkpoint.Nodes[id], checkpoint.Records[id]);
        }

        string walPath = path! + WalFile.Suffix;
        WalReplay replay = WalFile.Scan(
            walPath, options.TruncateTornTail, options.Recovery, _recoveryReport, _generation);
        long unapplied = Replay(replay, options.Recovery);
        if (unapplied >= 0)
        {
            // Salvage only (strict recovery threw): keep the applied prefix and cut the log at the
            // record that could not be applied, so later appends are not hidden behind it.
            WalFile.DiscardFrom(walPath, unapplied, options.TruncateTornTail);
            replay.ValidLength = unapplied;
        }

        _wal = new WalFile(walPath, options.Durability, replay, _generation);

        if (File.Exists(path!) && new FileInfo(path!).Length > 0)
        {
            _mapped = new MappedVectorRegion(path!);
            _vectorOffsets = Faro.Persistence.Checkpoint.ReadVectorOffsets(
                path!, options.Recovery, _recoveryReport, checkpoint.Definitions.Keys.ToHashSet());
            foreach ((int collectionId, int nodeId) in _walUpdatedNodes)
            {
                if (_vectorOffsets.TryGetValue(collectionId, out Dictionary<int, long>? offsets))
                {
                    offsets.Remove(nodeId);
                }
            }
        }
    }

    /// <summary>Full path of the main database file, or <see langword="null"/> in in-memory mode.</summary>
    public string? Path { get; }

    /// <summary>Whether this database has no file and no WAL.</summary>
    public bool IsInMemory { get; }

    /// <summary>The options this database was opened with.</summary>
    public FaroOptions Options { get; }

    /// <summary>
    /// What recovery found while opening. Damage (<see cref="RecoveryIssueKind.Corruption"/>) is
    /// listed only in <see cref="CheckpointRecovery.Salvage"/> mode, because the default
    /// <see cref="CheckpointRecovery.Fail"/> mode throws instead. Expected crash-recovery decisions
    /// (<see cref="RecoveryIssueKind.TornTail"/>, <see cref="RecoveryIssueKind.StaleLog"/>) are
    /// listed in both modes.
    /// </summary>
    public CorruptionReport RecoveryReport => _recoveryReport;

    /// <summary>
    /// Names of every collection in the database, sorted by ordinal: the ones stored in the
    /// checkpoint and WAL as well as the ones created in this session. A stored collection must be
    /// opened with <see cref="GetOrCreateCollection{TKey, TPayload}"/> (which supplies the payload
    /// serializer) before <see cref="GetCollection{TKey, TPayload}"/> returns it.
    /// </summary>
    public IReadOnlyCollection<string> CollectionNames
    {
        get
        {
            ThrowIfDisposed();
            return _state.Names();
        }
    }

    internal ReaderWriterLockSlim Gate => _gate;

    internal DatabaseState State => _state;

    internal MappedVectorRegion? MappedVectors => _mapped;

    /// <summary>Opens an existing database or creates a new one at <paramref name="path"/>.</summary>
    /// <param name="path">Path to the <c>.faro</c> file. Its WAL lives at <c>path + ".wal"</c>.</param>
    /// <param name="options">Durability and recovery options.</param>
    public static FaroDb Open(string path, FaroOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FaroDb(System.IO.Path.GetFullPath(path), options ?? new FaroOptions(), inMemory: false);
    }

    /// <summary>
    /// Opens a damaged database in salvage mode and reports everything that could not be recovered.
    /// Undamaged collections and records are loaded; damaged pages are skipped and listed on
    /// <paramref name="report"/>. The main checkpoint and WAL files are never silently wiped.
    /// </summary>
    public static FaroDb OpenWithRecovery(string path, FaroOptions? options, out CorruptionReport report)
    {
        var recoveryOptions = new FaroOptions
        {
            Durability = options?.Durability ?? Durability.Batched,
            TruncateTornTail = options?.TruncateTornTail ?? true,
            Recovery = CheckpointRecovery.Salvage,
        };
        FaroDb db = Open(path, recoveryOptions);
        report = db.RecoveryReport;
        return db;
    }

    /// <summary>Creates a database that keeps all state in memory, with no file and no WAL.</summary>
    /// <param name="options">Options; durability settings have no effect in this mode.</param>
    public static FaroDb InMemory(FaroOptions? options = null) =>
        new(null, options ?? new FaroOptions(), inMemory: true);

    /// <summary>Gets or creates a collection keyed by <see cref="int"/>.</summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="name">The collection name.</param>
    /// <param name="options">Collection definition and tuning.</param>
    public FaroDbCollection<TPayload> GetOrCreateCollection<TPayload>(
        string name,
        CollectionOptions<TPayload> options)
        where TPayload : class =>
        (FaroDbCollection<TPayload>)GetOrCreateCollection<int, TPayload>(name, options);

    /// <summary>Gets a collection keyed by <see cref="int"/> that was opened in this session.</summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="name">The collection name.</param>
    /// <returns>The collection, or <see langword="null"/> when no collection has this name.</returns>
    /// <exception cref="InvalidOperationException">
    /// The collection exists on disk but has not been opened in this session, or it was opened
    /// with a different key or payload type.
    /// </exception>
    public FaroDbCollection<TPayload>? GetCollection<TPayload>(string name)
        where TPayload : class =>
        (FaroDbCollection<TPayload>?)GetCollection<int, TPayload>(name);

    /// <summary>Gets or creates a collection with a caller-chosen key type.</summary>
    /// <typeparam name="TKey">One of <see cref="int"/>, <see cref="long"/>, <see cref="Guid"/> or <see cref="string"/>.</typeparam>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="name">The collection name.</param>
    /// <param name="options">Collection definition and tuning.</param>
    /// <exception cref="NotSupportedException"><typeparamref name="TKey"/> is not a supported key type.</exception>
    /// <exception cref="InvalidOperationException">An existing collection has an incompatible definition.</exception>
    public FaroDbCollection<TKey, TPayload> GetOrCreateCollection<TKey, TPayload>(
        string name,
        CollectionOptions<TPayload> options)
        where TKey : notnull
        where TPayload : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        KeyCodec<TKey>.Validate();

        lock (_collectionGate)
        {
            if (_collections.TryGetValue(name, out object? existing))
            {
                ValidateRequestedDefinition<TKey, TPayload>(name, options);
                return existing as FaroDbCollection<TKey, TPayload>
                    ?? throw new InvalidOperationException(
                        $"collection '{name}' is already open with a different key or payload type");
            }

            _gate.EnterWriteLock();
            try
            {
                PayloadSchema<TPayload> schema = options.BuildSchema();
                IPayloadSerializer<TPayload> serializer = options.ResolveSerializer();
                HnswOptions indexOptions = options.BuildIndexOptions();
                var fields = new StoredField[schema.Fields.Count];
                int i = 0;
                foreach ((string fieldName, PayloadSchema<TPayload>.FieldDefinition fieldDefinition) in schema.Fields)
                {
                    fields[i++] = new StoredField(fieldName, fieldDefinition.Kind);
                }

                CollectionDefinition? definitionFromDisk = null;
                if (_state.TryGet(name, out CollectionState? existingState))
                {
                    definitionFromDisk = existingState!.Definition;
                    ValidateCompatibility<TKey, TPayload>(definitionFromDisk, options, fields);
                }

                CollectionDefinition definition = definitionFromDisk ?? new CollectionDefinition(
                    _state.NextCollectionId,
                    name,
                    KeyCodec<TKey>.Kind,
                    options.Dimensions,
                    options.Distance,
                    indexOptions.NormalizeOnAdd ?? (options.Distance == Distance.Cosine),
                    indexOptions.M,
                    indexOptions.EfConstruction,
                    indexOptions.EfSearch,
                    indexOptions.Seed,
                    indexOptions.LevelMultiplier,
                    indexOptions.ExtendCandidates,
                    indexOptions.KeepPrunedConnections,
                    indexOptions.Mc,
                    options.Quantization?.Kind,
                    options.Quantization?.RescoreFactor ?? 4,
                    options.Quantization?.Quantile,
                    options.Bm25K1 ?? 1.5,
                    options.Bm25B ?? 0.75,
                    fields,
                    schema.FullTextFieldName);

                if (definitionFromDisk is null)
                {
                    _state.Add(definition);
                    AppendCreate(definition);
                }

                _state.TryGet(name, out CollectionState? collectionState);
                FaroDbCollection<TKey, TPayload> collection = typeof(TKey) == typeof(int)
                    ? (FaroDbCollection<TKey, TPayload>)(object)new FaroDbCollection<TPayload>(
                        this, collectionState!, definition, schema, serializer, options)
                    : new FaroDbCollection<TKey, TPayload>(
                        this, collectionState!, definition, schema, serializer, options);
                _collections.Add(name, collection);
                return collection;
            }
            finally
            {
                _gate.ExitWriteLock();
            }
        }
    }

    /// <summary>Gets a collection with a caller-chosen key type that was opened in this session.</summary>
    /// <typeparam name="TKey">The collection's key type.</typeparam>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="name">The collection name.</param>
    /// <returns>The collection, or <see langword="null"/> when no collection has this name.</returns>
    /// <exception cref="InvalidOperationException">
    /// The collection exists on disk but has not been opened in this session (call
    /// <see cref="GetOrCreateCollection{TKey, TPayload}"/> with its options), or it was opened with
    /// a different key or payload type.
    /// </exception>
    public FaroDbCollection<TKey, TPayload>? GetCollection<TKey, TPayload>(string name)
        where TKey : notnull
        where TPayload : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfDisposed();
        lock (_collectionGate)
        {
            if (_collections.TryGetValue(name, out object? value))
            {
                return value as FaroDbCollection<TKey, TPayload>
                    ?? throw new InvalidOperationException(
                        $"collection '{name}' is open with a different key or payload type than " +
                        $"<{typeof(TKey).Name}, {typeof(TPayload).Name}>");
            }

            // Improvement item 7: a stored collection used to come back as null, which reads as
            // "does not exist". Opening it needs the payload serializer, so say how.
            if (_state.TryGet(name, out _))
            {
                throw new InvalidOperationException(
                    $"collection '{name}' exists in the database but has not been opened in this session; " +
                    "call GetOrCreateCollection with its options (the payload serializer is needed to read it)");
            }

            return null;
        }
    }

    /// <summary>
    /// Deletes a collection and all of its records. The removal is written to the WAL so it
    /// survives a reopen; a subsequent checkpoint drops the collection from the main file.
    /// </summary>
    /// <param name="name">The collection name.</param>
    /// <returns><see langword="true"/> when a collection was removed.</returns>
    public bool DeleteCollection(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfDisposed();

        lock (_collectionGate)
        {
            _gate.EnterWriteLock();
            try
            {
                if (!_state.TryGet(name, out CollectionState? state))
                {
                    _collections.Remove(name);
                    return false;
                }

                int id = state!.Definition.Id;
                _collections.Remove(name);
                _state.Remove(id);
                AppendDeleteCollection(id);
                return true;
            }
            finally
            {
                _gate.ExitWriteLock();
            }
        }
    }

    /// <summary>Flushes pending WAL records according to the configured durability mode.</summary>
    public void Flush()
    {
        ThrowIfDisposed();
        _wal?.Flush();
    }

    /// <summary>Runs <see cref="Flush"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="cancellationToken">Cancels the wait before the flush starts.</param>
    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        Task.Run(Flush, cancellationToken);

    /// <summary>
    /// Writes a fresh checkpoint, atomically replaces the main file and resets the WAL.
    /// Not available in in-memory mode. Takes the database write lock: searches and writes from
    /// other threads are safe and wait until the checkpoint finishes.
    /// </summary>
    /// <exception cref="InvalidOperationException">The database is in-memory.</exception>
    public void Checkpoint()
    {
        ThrowIfDisposed();
        if (IsInMemory)
        {
            throw new InvalidOperationException("an in-memory database has no checkpoint file");
        }

        // Lock order must match GetOrCreateCollection: collection registry first, then the
        // read/write gate that excludes in-flight mutations.
        lock (_collectionGate)
        {
            _gate.EnterWriteLock();
            try
            {
                _wal!.Flush();
                var text = new Dictionary<int, Bm25Snapshot>();
                var collections = new List<IPersistedCollection>();
                foreach (object value in _collections.Values)
                {
                    if (value is IPersistedCollection persisted)
                    {
                        collections.Add(persisted);
                        text[persisted.CollectionId] = persisted.GetTextSnapshot();
                    }
                }

                ulong databaseId = _state.ComputeDatabaseId();
                _mapped?.Dispose();
                _mapped = null;

                // Improvement item 4: the new checkpoint and the reset log carry the same, newer
                // generation. A crash between the rename and the reset leaves a log with the old
                // generation, which the next open recognises as already checkpointed.
                ulong generation = _generation + 1;
                Faro.Persistence.Checkpoint.Write(
                    Path!, databaseId, generation, _state.Snapshot(), text, TestHooks.AfterCheckpointRename);
                _generation = generation;
                _wal.ResetAfterCheckpoint(generation);

                _mapped = new MappedVectorRegion(Path!);
                _vectorOffsets = Faro.Persistence.Checkpoint.ReadVectorOffsets(
                    Path!, Options.Recovery, _recoveryReport);
                foreach (IPersistedCollection collection in collections)
                {
                    collection.Rebind(_mapped);
                }
            }
            finally
            {
                _gate.ExitWriteLock();
            }
        }
    }

    /// <summary>Runs <see cref="Checkpoint"/> on the thread pool (no asynchronous I/O underneath).</summary>
    /// <param name="cancellationToken">Cancels the wait before the checkpoint starts.</param>
    public Task CheckpointAsync(CancellationToken cancellationToken = default) =>
        Task.Run(Checkpoint, cancellationToken);

    internal IReadOnlyDictionary<int, long> VectorOffsets(int collectionId) =>
        _vectorOffsets.TryGetValue(collectionId, out Dictionary<int, long>? offsets)
            ? offsets
            : new Dictionary<int, long>();

    internal void AppendUpsert(int collectionId, PersistedNode node, PersistedRecord record)
    {
        if (_wal is null)
        {
            return;
        }

        var payload = new ByteWriter();
        payload.WriteInt32(collectionId);
        node.Write(payload);
        record.Write(payload);
        _wal.Append(2, payload);
    }

    internal void AppendDelete(int collectionId, int internalId)
    {
        if (_wal is null)
        {
            return;
        }

        var payload = new ByteWriter();
        payload.WriteInt32(collectionId);
        payload.WriteInt32(internalId);
        _wal.Append(3, payload);
    }

    private void AppendCreate(CollectionDefinition definition)
    {
        if (_wal is null)
        {
            return;
        }

        var payload = new ByteWriter();
        payload.WriteInt32(definition.Id);
        definition.Write(payload);
        _wal.Append(1, payload);
    }

    private void AppendDeleteCollection(int collectionId)
    {
        if (_wal is null)
        {
            return;
        }

        var payload = new ByteWriter();
        payload.WriteInt32(collectionId);
        _wal.Append(4, payload);
    }

    /// <summary>
    /// Applies WAL records in order. Returns -1 when every record applied, or the file offset of the
    /// first record that could not be applied (salvage mode only; strict mode throws).
    /// </summary>
    private long Replay(WalReplay replay, CheckpointRecovery recovery)
    {
        foreach (WalRecord record in replay.Records)
        {
            var reader = new ByteReader(record.Payload);
            try
            {
                switch (record.Type)
                {
                    case 1:
                    {
                        int id = reader.ReadInt32();
                        CollectionDefinition definition = CollectionDefinition.Read(reader);
                        if (definition.Id != id)
                        {
                            throw new InvalidDataException(
                                $"create record for collection id {id} carries definition id {definition.Id}");
                        }

                        // Improvement item 4 (second safety net): re-creating a collection that is
                        // already present with the same id and name is a no-op. A different
                        // collection under the same name cannot come from a valid log.
                        if (_state.TryGet(id, out CollectionState? sameId))
                        {
                            if (sameId!.Definition.Name != definition.Name)
                            {
                                throw new InvalidDataException(
                                    $"create record for collection id {id} ('{definition.Name}') conflicts with '{sameId.Definition.Name}'");
                            }
                        }
                        else if (_state.TryGet(definition.Name, out CollectionState? sameName))
                        {
                            throw new InvalidDataException(
                                $"create record for collection '{definition.Name}' (id {id}) conflicts with existing id {sameName!.Definition.Id}");
                        }
                        else
                        {
                            _state.Add(definition);
                        }

                        break;
                    }

                    case 2:
                    {
                        int collectionId = reader.ReadInt32();
                        PersistedNode node = PersistedNode.Read(reader);
                        PersistedRecord persisted = PersistedRecord.Read(reader);
                        if (_state.TryGet(collectionId, out CollectionState? state))
                        {
                            state!.ApplyUpsert(node, persisted);
                            _walUpdatedNodes.Add((collectionId, node.Id));
                        }

                        break;
                    }

                    case 3:
                    {
                        int collectionId = reader.ReadInt32();
                        int nodeId = reader.ReadInt32();
                        if (_state.TryGet(collectionId, out CollectionState? state))
                        {
                            state!.ApplyDelete(nodeId);
                        }

                        break;
                    }

                    case 4:
                    {
                        // Collection deletion (idempotent). Upserts replayed before this record for
                        // the same id are discarded with the collection state; later ones are
                        // ignored because the id no longer exists.
                        int collectionId = reader.ReadInt32();
                        _state.Remove(collectionId);
                        break;
                    }

                    default:
                        // Unknown record types are ignored; their CRC was already verified.
                        break;
                }
            }
            catch (InvalidDataException error)
            {
                // A CRC-valid but structurally invalid payload is corruption, not a skipped
                // record: applying later records would apply operations out of their prefix.
                string reason = $"WAL record type {record.Type} at offset {record.Offset} cannot be applied: {error.Message}";
                _recoveryReport.Add(0, -1, record.Offset, record.Payload.Length + 9L, reason);
                if (recovery == CheckpointRecovery.Fail)
                {
                    throw new FaroCorruptionException(
                        reason + ". The file was left untouched; open with CheckpointRecovery.Salvage to keep the records before it",
                        error);
                }

                return record.Offset;
            }
        }

        return -1;
    }

    private void ValidateRequestedDefinition<TKey, TPayload>(string name, CollectionOptions<TPayload> options)
        where TKey : notnull
        where TPayload : class
    {
        PayloadSchema<TPayload> schema = options.BuildSchema();
        var fields = new StoredField[schema.Fields.Count];
        int i = 0;
        foreach ((string fieldName, PayloadSchema<TPayload>.FieldDefinition fieldDefinition) in schema.Fields)
        {
            fields[i++] = new StoredField(fieldName, fieldDefinition.Kind);
        }

        if (_state.TryGet(name, out CollectionState? state))
        {
            ValidateCompatibility<TKey, TPayload>(state!.Definition, options, fields);
        }
    }

    private static void ValidateCompatibility<TKey, TPayload>(
        CollectionDefinition definition,
        CollectionOptions<TPayload> options,
        StoredField[] fields)
        where TKey : notnull
        where TPayload : class
    {
        bool sameFields = definition.Fields.Length == fields.Length &&
                          definition.Fields.Zip(fields).All(pair =>
                              pair.First.Name == pair.Second.Name && pair.First.Kind == pair.Second.Kind);
        string? expectedFullText = options.Schema is null
            ? options.FullTextField is null ? null : "text"
            : options.Schema.FullTextFieldName;
        if (definition.KeyKind != KeyCodec<TKey>.Kind ||
            definition.Dimensions != options.Dimensions ||
            definition.Distance != options.Distance ||
            !sameFields ||
            definition.FullTextField != expectedFullText)
        {
            throw new InvalidOperationException(
                $"collection '{definition.Name}' was created with a different key type, dimensionality, metric or schema");
        }

        // Improvement item 7: graph construction tunables are fixed at creation. A reopen that
        // asks for different ones used to be silently ignored; an omitted Index accepts them.
        if (options.Index is { } index &&
            (index.M != definition.M || index.EfConstruction != definition.EfConstruction))
        {
            throw new InvalidOperationException(
                $"collection '{definition.Name}' was created with M = {definition.M} and EfConstruction = " +
                $"{definition.EfConstruction}; reopening with M = {index.M} and EfConstruction = " +
                $"{index.EfConstruction} is not supported. Omit CollectionOptions.Index to use the stored values.");
        }
    }

    /// <summary>Flushes the WAL and releases the log and memory map.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _gate.EnterWriteLock();
        try
        {
            _wal?.Dispose();
            _wal = null;
            _mapped?.Dispose();
            _mapped = null;
            _lock?.Dispose();
            _lock = null;
            _disposed = true;
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    /// <summary>Runs <see cref="Dispose"/> on the thread pool (no asynchronous I/O underneath).</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await Task.Run(Dispose).ConfigureAwait(false);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Fault-injection points used by the crash tests. Never set outside tests.</summary>
    internal static class TestHooks
    {
        /// <summary>Runs after a new checkpoint has been renamed into place and before the WAL is reset.</summary>
        internal static Action? AfterCheckpointRename { get; set; }
    }
}
