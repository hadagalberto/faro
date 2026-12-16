using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Faro.Persistence;

/// <summary>What a file key protects. Each purpose derives a different key from the same salt.</summary>
internal enum FilePurpose
{
    Checkpoint = 1,
    Wal = 2,
}

/// <summary>
/// AES-256-GCM (NIST SP 800-38D) under the key of one file: HKDF-SHA256 (RFC 5869) of the caller's
/// key and the file's random salt (docs/design/encryption-at-rest.md, "Algorithm and keys").
/// </summary>
/// <remarks>
/// Sealed data is <c>ciphertext || tag</c>; the nonce is supplied by the caller and stored or
/// recomputed by the file format. An instance is not thread-safe; callers serialise its use.
/// </remarks>
internal sealed class FileCipher : IDisposable
{
    internal const byte AesGcmCipherId = 1;
    internal const int SaltSize = 32;
    internal const int KeyCheckSize = 16;
    internal const int NonceSize = 12;
    internal const int TagSize = 16;

    private const int FileKeySize = 32;

    private readonly AesGcm _aes;

    private FileCipher(AesGcm aes) => _aes = aes;

    /// <summary>Derives the file key for <paramref name="purpose"/> and returns a cipher over it.</summary>
    internal static FileCipher Create(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, FilePurpose purpose)
    {
        ValidateSalt(salt);
        Span<byte> fileKey = stackalloc byte[FileKeySize];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, key, fileKey, salt, Info(purpose));
            return new FileCipher(new AesGcm(fileKey, TagSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <summary>Writes the 16-byte key-check value of <paramref name="key"/> for a file with <paramref name="salt"/>.</summary>
    internal static void ComputeKeyCheck(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, Span<byte> destination)
    {
        ValidateSalt(salt);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, destination[..KeyCheckSize], salt, "faro/v1/key-check"u8);
    }

    /// <summary>Whether <paramref name="stored"/> is the key-check value of <paramref name="key"/> (constant time).</summary>
    internal static bool KeyCheckMatches(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> stored)
    {
        Span<byte> expected = stackalloc byte[KeyCheckSize];
        ComputeKeyCheck(key, salt, expected);
        return stored.Length == KeyCheckSize && CryptographicOperations.FixedTimeEquals(expected, stored);
    }

    /// <summary>A new random salt.</summary>
    internal static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    /// <summary>A nonce for data written once under a fresh file key: <c>domain (uint32 LE) || counter (uint64 LE)</c>.</summary>
    internal static void CounterNonce(uint domain, ulong counter, Span<byte> nonce)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(nonce, domain);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..NonceSize], counter);
    }

    /// <summary>A random nonce, for files that are appended to across sessions (the WAL).</summary>
    internal static void RandomNonce(Span<byte> nonce) => RandomNumberGenerator.Fill(nonce[..NonceSize]);

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> into <paramref name="destination"/>, which receives
    /// <c>plaintext.Length + <see cref="TagSize"/></c> bytes: the ciphertext, then the tag.
    /// </summary>
    internal void Seal(
        ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, Span<byte> destination)
    {
        if (destination.Length != plaintext.Length + TagSize)
        {
            throw new ArgumentException("destination must hold the ciphertext and the tag", nameof(destination));
        }

        _aes.Encrypt(nonce, plaintext, destination[..plaintext.Length], destination[plaintext.Length..], associatedData);
    }

    /// <summary>Encrypts <paramref name="plaintext"/> into a new <c>ciphertext || tag</c> array.</summary>
    internal byte[] Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var sealedData = new byte[plaintext.Length + TagSize];
        Seal(nonce, plaintext, associatedData, sealedData);
        return sealedData;
    }

    /// <summary>
    /// Decrypts <c>ciphertext || tag</c> into <paramref name="plaintext"/> (which must be
    /// <see cref="TagSize"/> bytes shorter). Returns <see langword="false"/>, with
    /// <paramref name="plaintext"/> cleared, when the data, the nonce, the associated data or the
    /// key differ from the ones it was sealed with.
    /// </summary>
    internal bool TryOpen(
        ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData, Span<byte> plaintext)
    {
        if (sealedData.Length < TagSize || plaintext.Length != sealedData.Length - TagSize)
        {
            plaintext.Clear();
            return false;
        }

        int length = sealedData.Length - TagSize;
        try
        {
            _aes.Decrypt(nonce, sealedData[..length], sealedData[length..], plaintext, associatedData);
            return true;
        }
        catch (CryptographicException)
        {
            // AuthenticationTagMismatchException derives from CryptographicException; AesGcm
            // already clears the plaintext buffer when the tag does not match.
            plaintext.Clear();
            return false;
        }
    }

    /// <summary>Decrypts into a new array, or returns <see langword="null"/> when authentication fails.</summary>
    internal byte[]? TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData)
    {
        if (sealedData.Length < TagSize)
        {
            return null;
        }

        var plaintext = new byte[sealedData.Length - TagSize];
        return TryOpen(nonce, sealedData, associatedData, plaintext) ? plaintext : null;
    }

    public void Dispose() => _aes.Dispose();

    private static ReadOnlySpan<byte> Info(FilePurpose purpose) => purpose switch
    {
        FilePurpose.Checkpoint => "faro/v1/checkpoint"u8,
        FilePurpose.Wal => "faro/v1/wal"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
    };

    private static void ValidateSalt(ReadOnlySpan<byte> salt)
    {
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"a file salt must be {SaltSize} bytes", nameof(salt));
        }
    }
}

/// <summary>
/// The 52-byte encryption header shared by checkpoints and WAL files: cipher id, reserved bytes,
/// file salt and key check (docs/design/encryption-at-rest.md, "File format").
/// </summary>
internal sealed class EncryptionHeader
{
    internal const int Size = 52;

    private EncryptionHeader(byte cipherId, byte[] salt, byte[] keyCheck)
    {
        CipherId = cipherId;
        Salt = salt;
        KeyCheck = keyCheck;
    }

    internal byte CipherId { get; }

    internal byte[] Salt { get; }

    internal byte[] KeyCheck { get; }

    /// <summary>A header with a fresh salt and the key check of <paramref name="encryption"/>.</summary>
    internal static EncryptionHeader Create(FaroEncryption encryption)
    {
        byte[] salt = FileCipher.NewSalt();
        var check = new byte[FileCipher.KeyCheckSize];
        FileCipher.ComputeKeyCheck(encryption.Key, salt, check);
        return new EncryptionHeader(FileCipher.AesGcmCipherId, salt, check);
    }

    /// <summary>Parses the first <see cref="Size"/> bytes of <paramref name="source"/>.</summary>
    internal static EncryptionHeader Read(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size)
        {
            throw new InvalidDataException("encryption header is truncated");
        }

        return new EncryptionHeader(
            source[0],
            source.Slice(4, FileCipher.SaltSize).ToArray(),
            source.Slice(4 + FileCipher.SaltSize, FileCipher.KeyCheckSize).ToArray());
    }

    /// <summary>Writes the header into the first <see cref="Size"/> bytes of <paramref name="destination"/>.</summary>
    internal void Write(Span<byte> destination)
    {
        destination[..Size].Clear();
        destination[0] = CipherId;
        Salt.CopyTo(destination[4..]);
        KeyCheck.CopyTo(destination[(4 + FileCipher.SaltSize)..]);
    }

    /// <summary>
    /// Checks that <paramref name="encryption"/> opens this file: a key is present, the cipher is
    /// known and the key check matches. Throws <see cref="FaroEncryptionException"/> otherwise.
    /// </summary>
    internal void Verify(FaroEncryption? encryption, string file)
    {
        if (encryption is null)
        {
            throw new FaroEncryptionException(
                FaroEncryptionError.KeyRequired,
                $"'{file}' is encrypted; open it with FaroOptions.Encryption set to its key");
        }

        if (CipherId != FileCipher.AesGcmCipherId)
        {
            throw new FaroEncryptionException(
                FaroEncryptionError.UnsupportedCipher,
                $"'{file}' is encrypted with cipher id {CipherId}, which this version of Faro does not support");
        }

        if (!FileCipher.KeyCheckMatches(encryption.Key, Salt, KeyCheck))
        {
            throw new FaroEncryptionException(
                FaroEncryptionError.WrongKey,
                $"'{file}' is encrypted with a different key");
        }
    }

    /// <summary>The cipher for this file's <paramref name="purpose"/>. Call <see cref="Verify"/> first.</summary>
    internal FileCipher CreateCipher(FaroEncryption encryption, FilePurpose purpose) =>
        FileCipher.Create(encryption.Key, Salt, purpose);
}
