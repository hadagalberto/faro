# Design: encryption at rest

Status: implemented (checkpoint and WAL encryption, typed key errors, `Rekey`). This document is the design and the contract; the byte layout is also in [the file format](../file-format.md#encrypted-files-version-3). Motivation: a Faro database can hold personal and clinical data (vectors derived from text, the payload JSON, full-text terms and keys). Data-protection laws such as Brazil's LGPD (art. 46) and the GDPR (art. 32) ask for technical measures that keep such data unreadable to someone who gets a copy of the files: a stolen laptop, a leaked backup, a disk returned to a cloud provider. [Secure delete](secure-delete.md) removes deleted records from Faro's files but cannot reach copies that SSDs, copy-on-write file systems, snapshots and backups keep; encryption with key destruction is the robust answer there.

## Goals

- The checkpoint (`<db>`) and the write-ahead log (`<db>.wal`) of an encrypted database contain no plaintext vector, key, payload, full-text term or collection definition. The same holds for the files derived from them (`<db>.tmp`, `<db>.purge`, `<db>.wal.corrupt`).
- Authenticated: a modified, truncated, reordered or swapped ciphertext is detected, never decrypted into wrong data.
- Opening with the wrong key, or with no key, fails with a typed exception that says so, never with "corruption".
- Crash safety is unchanged: a torn WAL tail is still a torn tail, committed records still survive, and every recovery rule of [the file format](../file-format.md) still applies.
- Unencrypted databases keep working byte for byte as before, and old files stay readable.
- Only the .NET base class library: `System.Security.Cryptography.AesGcm`, `HKDF`, `RandomNumberGenerator`. No third-party cryptography. Native AOT and trimming compatible.
- The key can be changed, added or removed (re-encryption), and changing it is the way to make copies of old blocks unreadable (crypto-erase).

## Non-goals

- Key management. The caller supplies the key (from a KMS, a vault, DPAPI, an environment secret). Faro never stores, derives from a password, or escrows the raw key. A password-based KDF is easy to add on the caller's side and hard to get right inside a library (parameter choice, migration), so it is left out.
- Protecting a running process. Decrypted vectors and payloads live in managed memory while the database is open; swap, hibernation files and crash dumps can contain them. Use full-disk encryption for those.
- Hiding the database's shape. See "What still leaks".
- Per-record keys (crypto-shredding one data subject at a time). See "Crypto-erase".

## Algorithm and keys

| Item | Choice |
| --- | --- |
| Cipher | AES-256-GCM (NIST SP 800-38D), 96-bit nonce, 128-bit tag. Cipher id `1` in the headers. |
| Caller key `K` | 32 bytes, supplied through `FaroOptions.Encryption = FaroEncryption.FromKey(key)`. Faro copies it into a pinned array and zeroes the copy on `FaroEncryption.Dispose()`. |
| File salt | 32 random bytes (`RandomNumberGenerator`), new for every checkpoint file written and every time the WAL is created or reset. Stored in the file's plaintext header. |
| File key | `HKDF-SHA256(ikm = K, salt = file salt, info = "faro/v1/checkpoint" or "faro/v1/wal", 32 bytes)` (RFC 5869). Every file has its own key, so a nonce never repeats under one key across files, and a block copied from one file cannot be decrypted as part of another. |
| Key check | `HKDF-SHA256(ikm = K, salt = file salt, info = "faro/v1/key-check", 16 bytes)`, stored in the header. Compared in constant time on open; a mismatch is `FaroEncryptionException` with `WrongKey`. It is a PRF output under a key that is never used for encryption, so it reveals nothing about the file key, and it differs per file. |

`AesGcm.IsSupported` is false on some targets (for example browser WebAssembly). `FaroEncryption.FromKey` throws `PlatformNotSupportedException` there, before anything is written.

### Nonces

GCM fails badly when a nonce repeats under one key, so the rules are strict:

- **Checkpoint**: a checkpoint file is written once, by one writer, with a fresh salt and therefore a fresh key, so a counter is enough. Nonce = `domain (uint32 LE) || index (uint64 LE)`: domain `1` for the page table (index 0), domain `2` for pages (index = position in the page table). A retried checkpoint after a crash draws a new salt.
- **WAL**: the log is appended to over many sessions, and torn-tail recovery truncates and then writes new frames at an offset that already held a (partly written) frame. A counter or the file offset could therefore repeat. Each WAL frame uses a **random 96-bit nonce** stored in the frame. With a fresh key per log instance (a new salt on every reset), the chance of a collision stays far below the 2^-32 bound of SP 800-38D §8.3 for any realistic number of records between two checkpoints.

### Associated data

The associated data binds every ciphertext to its place, so frames cannot be swapped or replayed:

- Checkpoint page table: generation (8) || page count (4) || collection count (4).
- Checkpoint page: page kind (1) || collection id (4) || page index (4) || generation (8). The page-table entry carries the kind and collection id; changing either one fails authentication.
- WAL frame: frame offset in the file (8) || log generation (8). A frame moved to another offset, or replayed into a log of another generation, fails authentication. Moving a frame to another file fails because the file key differs.

All integers are little-endian.

## File format (version 3)

Unencrypted databases keep writing format version 2, unchanged. An encrypted database writes version 3 headers. Readers accept versions 1, 2 and 3. Version 3 is only ever written with a cipher, so "version 3" and "encrypted" mean the same thing.

### Checkpoint header (128 bytes, version 3)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | Magic `FARO` |
| 4 | 4 | Format version `3` |
| 8 | 4 | Header size (128) |
| 12 | 4 | CRC32C of the stored (encrypted) page table |
| 16 | 8 | Database id: always zero (version 2 stores a hash of the collection definitions, which would let anyone confirm a guessed collection name) |
| 24 | 8 | Checkpoint generation |
| 32 | 8 | Page-table offset (128) |
| 40 | 4 | Page count |
| 44 | 4 | Collection count |
| 48 | 16 | Reserved (zero) |
| 64 | 4 | CRC32C over bytes `[0,64)` |
| 68 | 52 | Encryption header (below) |
| 120 | 4 | CRC32C over bytes `[68,120)` |
| 124 | 4 | Reserved (zero) |

Encryption header (52 bytes, shared with the WAL):

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | Cipher id (`1` = AES-256-GCM) |
| 1 | 3 | Reserved (zero) |
| 4 | 32 | File salt |
| 36 | 16 | Key check |

The page table is stored as `pageCount × 32` bytes of ciphertext followed by a 16-byte tag. Each page is stored as its ciphertext followed by a 16-byte tag; the page-table entry's length is the stored length and its CRC32C covers the stored bytes. The CRCs are kept so that random damage is still reported as damage, with the same messages and the same salvage behaviour as version 2, before any decryption runs. A CRC-valid page that fails authentication is reported as corruption too (it was changed deliberately or by a bug).

Checkpoints of encrypted databases are not byte-for-byte deterministic: the salt is random.

### WAL header (80 bytes, version 3)

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | Magic `FAROWAL1` |
| 8 | 4 | Version `3` |
| 12 | 4 | Reserved (zero) |
| 16 | 8 | Generation of the checkpoint these records apply to |
| 24 | 52 | Encryption header (as above) |
| 76 | 4 | CRC32C over bytes `[0,76)` |

### WAL frames (version 3)

The frame header is unchanged (`length`, `crc32c`, `type`), so torn-tail detection is unchanged too:

| Field | Size | Meaning |
| --- | --- | --- |
| length | 4 | Stored payload byte count |
| crc32c | 4 | CRC32C over `(type byte || stored payload)` |
| type | 1 | Always `5` (sealed record) |
| nonce | 12 | Random |
| ciphertext | n + 1 | AES-GCM of `(record type || record payload)` |
| tag | 16 | GCM tag |

The real record type is inside the ciphertext, so the log does not show which frames are upserts and which are deletes.

### Torn tail and damage

The scan checks the CRC first, exactly as in version 2. A crash can only cut or garble the end of the file, and a garbled frame fails its CRC, so a torn tail is classified as a torn tail before any decryption: `TornTail` in `RecoveryReport`, every earlier record replayed, the tail dropped. A frame whose CRC is valid but whose tag is not was not produced by a crash; it is treated like a CRC-valid malformed record ("mid-log damage"): strict open throws `FaroCorruptionException` and leaves the file alone, salvage keeps the prefix and a `.wal.corrupt` copy. The search for a later valid frame accepts type `5` only in an encrypted log.

## Opening and mismatches

| File | Options | Result |
| --- | --- | --- |
| version 1/2 | no key | opens as before |
| version 1/2 | key | `FaroEncryptionException` (`NotEncrypted`); use `Rekey` on a database opened without a key to encrypt it |
| version 3 | no key | `FaroEncryptionException` (`KeyRequired`) |
| version 3 | wrong key | `FaroEncryptionException` (`WrongKey`) |
| version 3 | unknown cipher id | `FaroEncryptionException` (`UnsupportedCipher`) |

The checkpoint and the WAL are checked separately: a WAL encrypted under another key, or a plaintext WAL next to an encrypted checkpoint, fails the same way. A WAL whose generation predates the checkpoint is stale; it is ignored (and overwritten) before its key is checked, because after a key change that crashed between installing the new checkpoint and resetting the log, the stale log is still under the old key. A missing or empty WAL, or one shorter than its header, carries no committed record and is started fresh under the current key. These errors are never salvaged: `CheckpointRecovery.Salvage` does not turn a key problem into an empty database. `FaroEncryptionException` derives from `IOException` and is not a `FaroCorruptionException`.

Encrypted databases do not memory-map vector pages, because the mapped bytes would be ciphertext. Vectors are decrypted into arrays at open and after each checkpoint. Memory use for vectors roughly doubles compared with an unencrypted database (the checkpoint state already holds every vector once).

## Key change (`Rekey`)

`FaroDb.Rekey(FaroEncryption? newKey)` writes a new checkpoint under the new key (or in plaintext with `null`), installs it, and then erases what the old key protected exactly as `Purge` does: the replaced checkpoint, a leftover temporary file and the WAL records are overwritten with zeros, and the log is reset under the new key. It covers rotating a key, encrypting an existing plaintext database and decrypting one.

Crash windows: before the new checkpoint is renamed into place, the database is unchanged under the old key (a leftover `<db>.tmp` under the new key is erased by the next purge or rekey). After the rename, the checkpoint is under the new key and the stale log under the old one; the next open with the new key ignores and erases the stale log. A caller whose `Rekey` failed or whose process died therefore opens with the new key first and falls back to the old one on `WrongKey`.

## Crypto-erase

Overwriting cannot reach blocks that an SSD, a copy-on-write file system, a snapshot or a backup still holds ([secure delete](secure-delete.md), "Limits"). Under encryption those blocks hold ciphertext under the key that was current when they were written. `Rekey` to a new key followed by destroying the old key everywhere (KMS, vault, memory) makes every such copy unreadable, including a backup taken before the erasure request. This is the answer to "erase it from the disk" on storage that never overwrites in place.

Per-file keys are derived from the caller's key and a salt stored in the same file, so deleting a salt alone does not help: the salt survives with the blocks. Destroying the caller's key is what erases. Per-data-subject keys (one key per patient, deleted on request) would need record-level envelope encryption inside the payload and are left to the application; this design does not prevent it.

## What still leaks

An attacker with the files (but not the key) learns:

- That the database is encrypted with Faro, the format version, the cipher id and the checkpoint generation (how many checkpoints were written).
- The number of collections and pages (page count = 5 × collections).
- The size of each page and of the checkpoint file, which reveals roughly how many records each collection holds and how large the vectors and payloads are. Pages are not padded.
- The size of every WAL frame, hence the size of each upsert since the last checkpoint and whether a frame is small (a delete) or large (an upsert); the order and the number of operations; and, from file timestamps, when they happened.
- Whether a purge or rekey ran (a reset log, a zeroed file).

Faro does not hide sizes. Padding pages and frames to buckets would hide some of this at a large space cost; it can be added later behind the same format version, since the stored lengths are explicit.

## Threat model

Protected: someone who reads or copies the files at rest (backups, disks, snapshots, stolen devices), and someone who modifies them (detected by GCM tags, never silently accepted). Not protected: an attacker who can run code in the process or read its memory, who learns the key, or who replaces the whole database with an older complete copy encrypted under the same key (rollback: each file authenticates on its own; the checkpoint/WAL generation check catches mismatched pairs but not a consistent older pair). Keep the key in a store the attacker does not control and rotate it with `Rekey`.

## Plan

1. Design (this document) and the internal primitives: `FaroEncryption`, key derivation, key check, AEAD seal/open, the encryption header, `FaroEncryptionException`. Unit tests: round trip, wrong key, tampering, nonce uniqueness, known-answer vectors that pin the derivation. *(implemented)*
2. Encrypted checkpoints (version 3 header, encrypted page table and pages, no memory map). *(implemented)*
3. Encrypted WAL (version 3 header and sealed frames) with recovery, torn-tail, mismatch and crash tests; the public option. *(implemented)*
4. `Rekey`, documentation (README, file format, changelog) and raw-file scans that prove no plaintext sentinel reaches the disk. *(implemented)*
