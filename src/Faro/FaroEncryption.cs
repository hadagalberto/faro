using System.Security.Cryptography;

namespace Faro;

/// <summary>
/// The caller's key for encryption at rest (AES-256-GCM, see <c>docs/design/encryption-at-rest.md</c>).
/// </summary>
/// <remarks>
/// <para>
/// Faro never stores this key. Each checkpoint and each write-ahead log derives its own key from it
/// with HKDF-SHA256 and a random salt kept in the file's header, together with a key-check value
/// that lets a wrong key fail with <see cref="FaroEncryptionException"/> instead of being mistaken
/// for damage.
/// </para>
/// <para>
/// The key is copied into a pinned array, so the garbage collector never leaves copies of it
/// elsewhere in the heap. <see cref="Dispose"/> overwrites that copy with zeros. Keep the instance
/// alive while any database opened with it is open.
/// </para>
/// </remarks>
internal sealed class FaroEncryption : IDisposable
{
    /// <summary>Length of the key in bytes (256 bits).</summary>
    public const int KeySize = 32;

    private readonly byte[] _key;
    private volatile bool _disposed;

    private FaroEncryption(ReadOnlySpan<byte> key)
    {
        _key = GC.AllocateUninitializedArray<byte>(KeySize, pinned: true);
        key.CopyTo(_key);
    }

    /// <summary>Whether this platform supports AES-GCM (false, for example, in browser WebAssembly).</summary>
    public static bool IsSupported => AesGcm.IsSupported;

    /// <summary>Creates encryption settings from a 32-byte key. The bytes are copied.</summary>
    /// <param name="key">A uniformly random 256-bit key, for example from a key vault or <see cref="RandomNumberGenerator"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not 32 bytes long.</exception>
    /// <exception cref="PlatformNotSupportedException">AES-GCM is not available on this platform.</exception>
    public static FaroEncryption FromKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException(
                $"an encryption key must be {KeySize} bytes (256 bits); got {key.Length}", nameof(key));
        }

        if (!AesGcm.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "AES-GCM is not supported on this platform, so Faro cannot encrypt a database here");
        }

        return new FaroEncryption(key);
    }

    /// <summary>The key. Throws once the instance is disposed.</summary>
    internal ReadOnlySpan<byte> Key
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _key;
        }
    }

    /// <summary>Overwrites the copy of the key with zeros. Databases opened with it can no longer write.</summary>
    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }
}
