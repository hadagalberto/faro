# Faro file format (version 2)

Faro persists one database as two files: a checkpoint (`knowledge.faro`) and its write-ahead log (`knowledge.faro.wal`), plus an empty lock file (`knowledge.faro.lock`, see "Lock file"). Both are versioned, little-endian and checksummed with CRC32C (Castagnoli, reflected polynomial `0x82F63B78`). The layout below is what the code in `src/Faro/Persistence` reads and writes; changing a byte offset requires a format version bump.

## Goals

- One `.faro` file per database, with vector pages read through a memory map.
- Self-describing enough to reject unsupported versions and damaged pages cleanly.
- Crash-safe: committed WAL records survive; a torn trailing write is ignored, truncated and reported on open.
- Loud on damage: a damaged checkpoint page, page table or WAL record in the middle of the log is never mistaken for "absent" or "torn".
- Confidential on request: an encrypted database (version 3, see "Encrypted files") holds no plaintext record data in any file.
- Deterministic: the same operation log on the same options produces byte-identical checkpoint files (unencrypted databases only; encryption draws a random salt per file). (The in-memory graph after a reopen is not necessarily identical to the one before it: reopen completes reciprocal links and re-links unreachable nodes, see "Page contents" below.)

## Top-level layout

| Region | Contents |
| --- | --- |
| Header | Magic `FARO`, version, page-table checksum, database id, checkpoint generation, page-table offset/count, header checksum |
| Page table | Fixed-size records: page kind, collection id, offset, length, CRC32C |
| Vector pages | Stored `float32` vectors (or packed sign bits for Hamming), 64-byte aligned |
| Graph pages | HNSW node levels and per-layer adjacency lists |
| Payload pages | Length-prefixed payload bytes and their encoded user keys |
| Text pages | BM25 postings and document lengths (validated for integrity) |
| WAL | Separate `.wal` file: append-only typed records with a CRC32C per record |

All integers are little-endian. Padding bytes are zero. Checkpoints are built in a temporary file: the header is written first, then the page table and pages, and the file is flushed before an atomic rename publishes it. Readers therefore only ever see a fully written checkpoint at the final path.

## Checkpoint header (128 bytes)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | Magic `FARO` |
| 4 | 4 | Format version (currently `2`) |
| 8 | 4 | Header size (128) |
| 12 | 4 | CRC32C of the whole page table (`pageCount × 32` bytes); version 2 only, zero in version 1 |
| 16 | 8 | Database id: FNV-1a of all serialized collection definitions |
| 24 | 8 | Checkpoint generation (version 2; version 1 files are generation 0) |
| 32 | 8 | Page-table offset (128) |
| 40 | 4 | Page count |
| 44 | 4 | Collection count |
| 48 | 16 | Reserved (zero) |
| 64 | 4 | CRC32C over bytes `[0,64)` |
| 68 | 60 | Reserved (zero) |

Both the page-table checksum and the generation sit inside bytes `[0,64)`, so the header checksum covers them too.

A missing checkpoint is valid for a new or WAL-only database. A bad magic, version, header size, or header checksum raises `InvalidDataException`. The following damage raises `FaroCorruptionException` in strict recovery:

- a page-table checksum mismatch (version 2);
- a page with a bad checksum, an out-of-range offset/length, or a malformed but CRC-valid body;
- an unknown page kind, or two pages of the same kind for one collection;
- a definition page whose collection id differs from its page-table entry, or two collections with the same name;
- a collection that lacks any of its five pages (definition, vectors, graph, payloads, text), including pages whose collection id has no definition;
- vector and graph pages that disagree on the node set, a vector of the wrong size, or a mismatch between live nodes and keyed payload records;
- a header collection count that differs from the collections in the page table.

Version 1 files (no page-table checksum, no generation) are still read; the structural checks above apply to them as well. The next checkpoint writes version 2. `FaroDb.OpenWithRecovery` (or `FaroOptions.Recovery = CheckpointRecovery.Salvage`) opts in to skipping damage and reports every skipped region on `FaroDb.RecoveryReport`. Salvage drops a damaged collection as a whole — it never loads part of a collection — and the checkpoint file is not rewritten by that open. Offsets are read as 64-bit values from a stream, so files larger than 2 GB are supported.

## Page table

`pageCount` fixed 32-byte records immediately after the header:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | Page kind |
| 1 | 3 | Reserved (zero) |
| 4 | 4 | Collection id |
| 8 | 8 | Absolute file offset |
| 16 | 8 | Page length |
| 24 | 4 | CRC32C of the page contents |
| 28 | 4 | Reserved (zero) |

Page kinds: `1` collection definition, `2` vectors, `3` graph, `4` payloads, `5` text. Pages are written in collection-id order and each starts at a 64-byte-aligned offset. Each record's CRC covers only the page body; the record itself (kind, collection id, offset, length, CRC) is covered by the page-table checksum in the header. A collection is loaded only when all five of its pages are present, valid and consistent with each other.

### Page contents

- **Collection definition**: collection id, name, key kind (`int32=1`, `int64=2`, `guid=3`, `string=4`), dimensions, distance, normalization flag, HNSW tunables (`M`, `EfConstruction`, `EfSearch`, optional seed/level multiplier, Algorithm 4 flags, `Mc`), quantization kind/rescore/quantile, BM25 `k1`/`b`, declared field names and kinds, and the full-text field name.
- **Vector page**: slot count, then per slot: id (`int32`), level (`int32`), deleted flag (`byte`), and length-prefixed stored vector. Non-Hamming vectors are `dimensions × 4` bytes of `float32`. Hamming vectors are `ceil(dimensions/64) × 8` bytes of packed sign bits. A recovered WAL prefix may contain a higher id before a lower one. Checkpointing fills missing slots with unkeyed tombstones to preserve the surviving ids. A deleted node is written the same way: its id, level and deleted flag are kept, its vector is zero bytes and its graph entry has no layers, so a checkpoint never carries a deleted vector (see [secure delete](design/secure-delete.md)). Readers of every format version accept this shape.
- **Graph page**: node count, then per node: id and its neighbour/backbone layers (layer count, then each layer's id count and ids).
- **Payload page**: record count, then per record: internal vector id, length-prefixed encoded key, length-prefixed serialized payload (UTF-8 JSON produced by a source-generated `JsonTypeInfo<T>`).
- **Text page**: document count, then per document: id, total token count, distinct term count, and length-prefixed `(UTF-8 term, int32 frequency)` pairs. BM25 is rebuilt from typed payloads on materialisation so replay can proceed before the caller provides a serializer and tokenizer.

Encoded integer keys use the file's little-endian order. GUID keys follow the byte order of .NET's `Guid.ToByteArray()` overload without arguments. String keys use a length-prefixed UTF-8 scalar sequence. See [the .NET GUID byte-order documentation](https://learn.microsoft.com/dotnet/api/system.guid.tobytearray) and [RFC 3629 §3](https://www.rfc-editor.org/rfc/rfc3629#section-3).

HNSW adjacency pages are the authoritative graph on open: the stored per-layer neighbours and backbone links are loaded directly, so reopening an index is linear in the number of edges instead of rebuilding the graph from vectors. A WAL upsert records the links chosen for one newly inserted node but not the reciprocal links added to older nodes; open completes those asymmetric edges (and drops links to absent or tombstoned nodes) in a linear pass, then re-links any live node that is no longer reachable from the entry point (delete repairs are not persisted). See `HnswIndex.Restore` / `RestoreReciprocalLinks` / `RepairUnreachableNodes`.

## Write-ahead log

The WAL begins with a 32-byte header (version 2):

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Magic `FAROWAL1` |
| 8 | 4 | Version (`2`) |
| 12 | 4 | Reserved (zero) |
| 16 | 8 | Generation of the checkpoint these records apply to |
| 24 | 4 | CRC32C over bytes `[0,24)` |
| 28 | 4 | Reserved (zero) |

A version 1 log (16-byte header: magic, version `1`, CRC32C of the first 12 bytes) is still read as generation 0. Each record is framed as:

| Field | Size | Meaning |
| --- | --- | --- |
| length | 4 | Payload byte count (excludes the type byte) |
| crc32c | 4 | CRC32C over `(type byte || payload)` |
| type | 1 | Record kind |
| payload | length | Typed payload |

Record types:

| Type | Payload |
| --- | --- |
| `1` | Collection id + serialized collection definition |
| `2` | Collection id + full node snapshot (vector, level, topology) + full stored record (key and payload bytes) |
| `3` | Collection id + internal id of a deleted node |
| `4` | Collection id (delete collection) |

Records are self-contained: an upsert carries the complete vector, payload and key, so replaying any prefix of well-formed records yields a consistent prefix of committed operations.

### Torn tail versus damage in the middle of the log

The scan stops at the first frame with a partial header, a length that runs past the end of the file, or a CRC mismatch. What happens next depends on what follows that frame:

- **Torn tail.** No CRC-valid frame starts anywhere after the bad one. A crash can only cut the end of the log, so the incomplete record was never acknowledged as durable. Every earlier record is replayed, the file is truncated to the last valid frame, and `RecoveryReport` gets a `TornTail` entry with the offset and the number of bytes dropped. This happens in both recovery modes.
- **Mid-log damage.** A CRC-valid frame starts somewhere after the bad one, so committed records sit behind the damage. Strict mode raises `FaroCorruptionException` and leaves the file untouched. Salvage mode copies the log to `<path>.wal.corrupt`, reports a `Corruption` entry, replays the prefix and truncates the log at the damage so new records are not appended behind it.

The search for a later frame checks byte offsets for a known record type, a length that fits, and a matching CRC. This can find a valid frame followed by another damaged or incomplete frame. The scanner uses fixed-size buffers and caps checksum work relative to the damaged region's size. If that budget is exhausted, strict recovery reports corruption and preserves the file. Salvage keeps the proven prefix and copies the original WAL.

One caveat applies to `Batched` and `None` mode after a power loss (not a process crash): the operating system may persist the unsynced end of the log out of order, which can look like mid-log damage. Strict open then refuses, and salvage keeps the prefix that was synced.

A CRC-valid but structurally malformed record (or a collection create that conflicts with an existing collection) is treated the same way as mid-log damage: strict mode raises `FaroCorruptionException` without touching the file; salvage keeps the records before it, copies the log to `<path>.wal.corrupt` and cuts it there. Later records are never applied out of order.

An invalid WAL header is damage to the log itself: strict mode raises `FaroCorruptionException` without touching the file; salvage mode copies it to `<path>.wal.corrupt` and reports it before starting a fresh log. A file shorter than its header is a torn header (a crash while the log was being created or reset): it is reported as `TornTail` and replaced by a fresh log.

### Checkpoint generations

Each checkpoint stores a generation number, and the WAL header stores the generation of the checkpoint its records apply to. On open:

| WAL generation | Meaning | Action |
| --- | --- | --- |
| equal to the checkpoint's | normal | replay |
| older | a crash after the new checkpoint was renamed into place but before the log was reset; every record is already in the checkpoint | ignore the log, reset it to the checkpoint's generation, report a `StaleLog` entry (both modes) |
| newer | the log belongs to a checkpoint that is not this file (for example an older backup restored next to a newer log) | strict: `FaroCorruptionException`, file untouched; salvage: copy to `<path>.wal.corrupt`, report, start a fresh log |

Replaying a collection create for a collection that already exists with the same id and name is a no-op, and replaying a collection delete for a missing id is a no-op, as a second safety net.

## Durability modes

| Mode | Behaviour |
| --- | --- |
| `Always` | `fsync` after every WAL record. Every acknowledged record survives a process crash and a power loss. |
| `Batched` (default) | Every record is written to the operating system before the call returns, so every acknowledged record survives a process crash (`kill -9`, `FailFast`, an OOM kill). `fsync` runs at every commit group (explicit `Flush`, dispose, checkpoint, end of `UpsertBatch`) and every 256 records; a power loss can drop records written since the last `fsync`. This matches SQLite's `synchronous=NORMAL`. |
| `None` | No `fsync`, and records stay in the 64 KB `FileStream` buffer until it fills. A process crash or power loss can lose recent commits. No guarantee. |

`Flush()` and `FlushAsync()` force a durable flush in `Batched` mode; they are no-ops in `None` mode and redundant in `Always` mode. `UpsertBatch` is a commit group: it flushes when it returns, so a process crash afterwards cannot lose records still buffered by the `FileStream`.

## Checkpointing

`FaroDb.Checkpoint()` collects the current state of every collection, writes all pages to `<path>.tmp` with the next generation number, flushes it to disk, then atomically replaces the main file (`File.Move(..., overwrite: true)`). Only then is the WAL reset, and its new header carries the same generation. A crash between the rename and the reset leaves a log with the previous generation, which the next open ignores (see "Checkpoint generations"). .NET has no portable way to `fsync` a directory, so on Linux a power loss right after the rename can still lose the rename itself; the generation check then reports the newer log as corruption instead of replaying it onto the wrong checkpoint. The old memory map is released before the replace and a new one is created afterwards; mapped vector slices are rebound to it. Reads (`Search`, `HybridSearch`, `GetByFilter`, `TryGet`, ...) hold the database read gate for their duration, so they are safe to run concurrently with a checkpoint: the checkpoint's write gate waits for in-flight reads before releasing the mapping.

## Purge

`FaroDb.Purge()` writes a checkpoint as above with three differences, so that released blocks hold zeros instead of deleted records:

1. A leftover `<path>.tmp` from an earlier crash is overwritten with zeros and flushed before the name is reused.
2. The new checkpoint is installed with `File.Replace(<path>.tmp, <path>, <path>.purge)`. `<path>` always names a complete checkpoint (Windows renames the old file to `<path>.purge`; .NET on Unix hard-links it there, then renames the new file over `<path>`). After the rename, `<path>.purge` is overwritten with zeros, flushed and deleted.
3. Before the WAL reset, every byte after the WAL header is overwritten with zeros and flushed. The header keeps the previous generation while this happens, so a crash part-way leaves a stale log.

On open, a stale log (whatever left it) is overwritten the same way before it is reset, and a leftover `<path>.purge` is resolved before the checkpoint is read: if `<path>` is missing (Windows' `ReplaceFile` stopped half-way) it is moved back; if its 128-byte header equals that of `<path>` (a crash between the Unix hard link and the rename, so both names are the live file) only the extra name is removed; otherwise it is the replaced checkpoint and is overwritten and deleted. See [secure delete](design/secure-delete.md) for the contract and the storage-level limits.

## Encrypted files (version 3)

A database opened with `FaroOptions.Encryption` writes version 3 of both files; an unencrypted database keeps writing version 2, byte for byte as above. Readers accept versions 1, 2 and 3. Version 3 always means encrypted. The design, the key derivation and the threat model are in [encryption at rest](design/encryption-at-rest.md); this section is the byte layout.

Cipher `1` is AES-256-GCM (96-bit nonce, 128-bit tag). Each file has a 32-byte random salt; its key is `HKDF-SHA256(caller key, salt, "faro/v1/checkpoint")` or `"faro/v1/wal"`, and its key check is the first 16 bytes of `HKDF-SHA256(caller key, salt, "faro/v1/key-check")`. Both files carry the same 52-byte encryption header:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | Cipher id (`1`) |
| 1 | 3 | Reserved (zero) |
| 4 | 32 | File salt |
| 36 | 16 | Key check |

### Checkpoint

The 128-byte header keeps the version-2 fields at the same offsets, with these differences: the version is `3`, the database id is zero, the page-table CRC32C covers the stored (encrypted) table, the encryption header occupies bytes `[68,120)` and a CRC32C over those bytes sits at offset 120. A mismatch of that CRC is a bad header (`InvalidDataException`).

The page table is stored as `pageCount × 32` bytes of ciphertext followed by a 16-byte tag, sealed with nonce `uint32 1 || uint64 0` and associated data `generation (8) || page count (4) || collection count (4)`. Pages start at the next 64-byte boundary after it. Each page is stored as ciphertext followed by its tag, sealed with nonce `uint32 2 || uint64 page index` and associated data `kind (1) || collection id (4) || page index (4) || generation (8)`; its table entry records the stored length and the CRC32C of the stored bytes. CRCs are checked before decryption, so damage is reported exactly as for version 2; a CRC-valid table or page whose tag does not verify is reported as corruption ("failed authentication"). Encrypted checkpoints are not memory-mapped.

### WAL

The header is 80 bytes:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Magic `FAROWAL1` |
| 8 | 4 | Version (`3`) |
| 12 | 4 | Reserved (zero) |
| 16 | 8 | Generation of the checkpoint these records apply to |
| 24 | 52 | Encryption header |
| 76 | 4 | CRC32C over bytes `[0,76)` |

Every frame keeps the version-2 framing (`length`, `crc32c` over `type || payload`, `type`) with type `5`; its payload is a random 12-byte nonce, then the AES-GCM ciphertext of `record type || record payload`, then the tag, with associated data `frame offset (8) || generation (8)`. A new salt is drawn whenever the log is created or reset. Recovery checks the CRC first, so torn tails and mid-log damage are classified exactly as described above; a CRC-valid frame whose tag does not verify is a malformed record. A stale log is ignored before its key is checked.

### Keys

A missing key for a version-3 file, a wrong key, a key for a version-1/2 file or an unknown cipher id raises `FaroEncryptionException` (`KeyRequired`, `WrongKey`, `NotEncrypted`, `UnsupportedCipher`), in salvage mode too, and leaves the files untouched. `FaroDb.Rekey` writes a checkpoint under a new key (or none), then erases the previous checkpoint and the log as `Purge` does and restarts the log under the new key; a log left under the old key by a crash in between is stale and ignored.

## Lock file

`FaroDb.Open` creates `<path>.lock` (empty) and holds it open with an exclusive share mode until `Dispose`. A second `Open` of the same path, from this process or another, fails with `FaroDatabaseLockedException` instead of appending to the same WAL. The lock is released by the operating system when the process exits, so a crashed process never leaves the database locked; the file itself may stay behind and is harmless. On Linux and macOS .NET implements the exclusive share mode with an advisory `flock`, so it only stops other processes that also take the lock (every Faro version from 0.8.0 does).

## In-memory mode

`FaroDb.InMemory()` uses the same in-memory structures with no file, no WAL and no memory map. It is the mode used by tests that do not exercise durability; `Checkpoint()` throws in this mode.

## References

- Castagnoli et al., "Optimization of Cyclic Redundancy-Check Codes with 24 and 32 Parity Bits" (1993) — CRC32C.
- Malkov & Yashunin (2016/2018) — the HNSW topology stored in graph pages.
