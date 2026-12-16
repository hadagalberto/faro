# Design: secure delete (erasing deleted records from disk)

Status: implemented (tombstones, WAL, replaced and temporary checkpoint overwrite, open-time cleanup). Motivation: data-protection laws such as Brazil's LGPD (art. 16 and 18, VI) and the GDPR (art. 17) give a data subject the right to have personal data eliminated. A database that only *hides* a deleted record, while its bytes stay readable in its own files, does not meet that bar. This document lists every place where a deleted record's bytes can survive on disk in Faro 0.8.0-preview, what Faro can do about each one, what it cannot, and the contract the public API offers.

"Record bytes" means any of: the stored vector (float32 or packed sign bits), the encoded user key, the serialized payload (UTF-8 JSON), and the full-text terms extracted from the payload. "Deleted" covers `Delete(key)`, the previous version of a record replaced by `Upsert` on the same key, and every record of a collection removed by `DeleteCollection`.

## Where deleted bytes survive today

Findings from reading `src/Faro/Persistence` and `src/Faro/FaroDb*.cs` at the start of this work:

| # | Location | What survives | Until |
| --- | --- | --- | --- |
| 1 | WAL (`<db>.wal`), type-2 upsert frames | Full vector, key and payload of every upsert since the last checkpoint, including records deleted or overwritten later. A delete appends a type-3 frame; it does not touch the earlier frame. | The next checkpoint truncates the log (`SetLength(0)`). |
| 2 | Freed WAL blocks | Truncation hands the blocks back to the file system without overwriting them. | Reused by some later write, which may never happen. |
| 3 | Checkpoint vector page (`<db>`, page kind 2) | `CollectionState.ApplyDelete` only flipped the deleted flag, so **every checkpoint rewrote the deleted node's vector**. `Compact()` rebuilds the in-memory graph only. The vector therefore stayed in the main file indefinitely, not "until someone compacts". | Never (before this work). |
| 4 | Checkpoint graph page (kind 3) | The tombstone's adjacency lists: which records were its neighbours. Not personal data by itself, but it is derived from the deleted vector. | Never (same cause as 3). |
| 5 | Checkpoint payload (kind 4) and text (kind 5) pages | Nothing after the next checkpoint: the payload record and the BM25 document are removed on delete. Until then the current checkpoint still holds them. | The next checkpoint. |
| 6 | Previous checkpoint file | A checkpoint is written to `<db>.tmp` and renamed over `<db>` (`File.Move(..., overwrite: true)`). The old file's blocks are released without being overwritten. | Reused by a later write. |
| 7 | Leftover `<db>.tmp` | A crash while a checkpoint is being written leaves a partial copy of the database. The next checkpoint truncates it (`FileMode.Create`) without overwriting it. | The next checkpoint (file level); never (block level). |
| 8 | `<db>.wal.corrupt` | Salvage mode copies a damaged log aside for inspection. It can hold any record of that log. | Never deleted by Faro, by design. |
| 9 | Memory-mapped vector pages | The map reads the checkpoint file; it is not a separate copy on disk. It goes away with the file. | Same as 3 and 6. |
| 10 | Quantized codes, payload indexes, HNSW graph, BM25 postings | In memory only; none of them is persisted (the checkpoint stores full vectors and rebuilds the rest). | Process exit (memory is out of scope, see "Limits"). |
| 11 | `<db>.lock` | Always empty. | n/a |

Outside Faro's files, and outside what any library can control (see "Limits"): SSD flash translation layers, copy-on-write file systems and snapshots, journaling of data blocks, backups, swap and hibernation files, and crash dumps.

## Contract

`FaroDb.Purge()` (and `PurgeAsync`) is the explicit "erase now" operation. After it returns:

1. **File level (guaranteed, tested).** No file that Faro manages for the database (`<db>`, `<db>.wal`, `<db>.tmp`, `<db>.purge`) contains the vector, key, payload or full-text bytes of a record that was deleted, overwritten or dropped with its collection before the call. This holds after a reopen. A crash during the purge never brings an erased record back and never loses a committed live record; once the new checkpoint is installed, the next open finishes the erase, and a crash before that leaves the previous files as they were, so the caller runs `Purge` again after reopening.
2. **Block level (best effort).** The file regions that held those bytes (the WAL frames, the previous checkpoint, a leftover temporary checkpoint) are overwritten with zeros and flushed with `fsync` before Faro releases them. On a plain disk or a file system that writes in place, this removes the bytes from the device.
3. **Not covered.** `<db>.wal.corrupt` salvage copies (the caller owns them: delete them once inspected), managed memory, and everything listed under "Limits".

An ordinary `Checkpoint()` also stops carrying deleted records (items 3 to 5 above) but does not overwrite released blocks; it keeps its current cost.

## Design

### 1. Tombstones carry no data (checkpoint pages)

`CollectionState.ApplyDelete` replaces the node by a tombstone that keeps only its id, its level and the deleted flag; the vector becomes zero bytes of the same length and the adjacency lists become empty. Every later checkpoint therefore writes zeros. The page layout does not change (format version stays 2): readers of every version already accept such tombstones, because checkpoints fill id holes with exactly this shape. On open, links to tombstones are already ignored, searches never traverse a tombstone, and quantizer training skips tombstones so the zero vectors do not widen int8 ranges. The id is kept so internal ids stay stable.

The in-memory HNSW node of a tombstone in the running process still holds its vector until `Compact()` or the next open; that is memory, not disk.

### 2. WAL frames are overwritten before the log is released

`Purge` runs a checkpoint. After the new checkpoint is durable and renamed into place, and before the log is reset, it overwrites every byte after the WAL header with zeros and fsyncs the log, then resets it as a normal checkpoint does. The header (with the old generation) is left intact while the frames are overwritten, so a crash in the middle leaves a log whose generation predates the checkpoint, which recovery already ignores as a stale log ("Checkpoint generations" in `docs/file-format.md`). Open now overwrites a stale log's records the same way before resetting it, whatever crash left it behind: its records are all in the checkpoint by definition.

### 3. The previous checkpoint is overwritten before it is released

`Purge` installs the new checkpoint with `File.Replace(<db>.tmp, <db>, <db>.purge)` instead of `File.Move`. The old checkpoint keeps its blocks under the name `<db>.purge` (Windows renames it; Unix .NET hard-links it, then renames the new file over `<db>`), so `<db>` always names a complete checkpoint. Faro then overwrites `<db>.purge` with zeros, fsyncs it and deletes it. A leftover `<db>.tmp` from an earlier crash is overwritten the same way before the new checkpoint is written.

Crash windows, handled on open:

- `<db>.purge` exists and `<db>` exists with a different header: the purge crashed after the replace. The leftover is the old checkpoint; it is overwritten and deleted.
- `<db>.purge` exists and has the same header as `<db>`: on Unix the crash came between the hard link and the rename, so both names point to the live file. Only the extra name is removed; nothing is overwritten.
- `<db>.purge` exists and `<db>` does not: Windows' `ReplaceFile` failed or crashed half-way. The leftover is the last complete checkpoint and the WAL still matches it, so it is renamed back to `<db>`.

### 4. Public API

`FaroDb.Purge()` / `PurgeAsync(CancellationToken)`, with the contract above in its XML documentation. In-memory databases have no files, so `Purge` returns immediately. The README and `docs/file-format.md` describe the contract and the limits in plain words.

## Durability interaction

The WAL is overwritten only after the new checkpoint has been flushed and renamed, which is the same point where an ordinary checkpoint already truncates the log. Purge therefore adds no crash window that a checkpoint does not already have. The one shared caveat stays: .NET cannot fsync a directory, so on some file systems a power loss right after the rename can lose the rename itself; the generation check then refuses to replay the wrong log (see "Checkpointing" in `docs/file-format.md`).

## Tests

A test helper scans every file in the database directory for byte sentinels: a vector with a distinctive bit pattern, a UTF-8 key, a payload string and a full-text term. Each test first proves that the sentinel *is* found before the delete (so a broken scanner cannot pass), then deletes, then asserts the sentinel is absent from every file, after the operation, after dispose, after reopen and after another checkpoint. Block-level overwrites are checked through test hooks that inspect the WAL and the old checkpoint just before they are released. Crash tests kill a child process at each step of a purge and check that reopening yields the committed live records and none of the erased bytes.

## Limits a library cannot remove

Faro can only overwrite logical file ranges through the operating system. It cannot guarantee that the physical medium no longer holds old data:

- **SSDs, NVMe and flash** remap writes (wear levelling, over-provisioning, TRIM). Overwriting a logical block usually writes a new physical block and leaves the old one until the drive's garbage collector erases it.
- **Copy-on-write and log-structured file systems** (Btrfs, ZFS, APFS, ReFS with integrity streams, F2FS) never overwrite in place.
- **Snapshots and backups**: LVM, ZFS and Btrfs snapshots, Windows Volume Shadow Copy, Time Machine, cloud disk snapshots, and any backup taken before the purge.
- **Data journaling** (for example ext4 `data=journal`) can keep copies in the journal.
- **Memory that reaches disk**: swap, hibernation files and crash dumps can contain the process heap, and managed memory (the GC moves objects) cannot be wiped reliably.

For those environments the robust answer is encryption at rest with key destruction (crypto-shredding): full-disk encryption (BitLocker, LUKS, FileVault) or encrypted volumes, Faro's own [encryption at rest](encryption-at-rest.md) (`FaroOptions.Encryption`, then `FaroDb.Rekey` to a new key and destroying the old one makes every surviving copy of an old block unreadable), and, per data subject, application-level encryption whose key is deleted on request. Purge remains useful there: it removes the data from Faro's files, so a later file copy, backup or upload no longer carries it.
