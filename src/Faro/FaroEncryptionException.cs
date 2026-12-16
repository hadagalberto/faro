namespace Faro;

/// <summary>Why a database could not be opened or written with the encryption settings given.</summary>
internal enum FaroEncryptionError
{
    /// <summary>The file is encrypted and no key was supplied.</summary>
    KeyRequired = 0,

    /// <summary>The file is encrypted under a different key.</summary>
    WrongKey = 1,

    /// <summary>A key was supplied but the file is not encrypted.</summary>
    NotEncrypted = 2,

    /// <summary>The file names a cipher this version of Faro does not implement.</summary>
    UnsupportedCipher = 3,
}

/// <summary>
/// Raised when the encryption settings do not match a database file: a missing key, a wrong key,
/// a key for a file that is not encrypted, or an unknown cipher. It is not damage, so it is never
/// a <see cref="Persistence.FaroCorruptionException"/> and salvage recovery does not skip it.
/// </summary>
internal sealed class FaroEncryptionException : IOException
{
    /// <summary>Creates the error for <paramref name="error"/> with a message naming the file.</summary>
    public FaroEncryptionException(FaroEncryptionError error, string message)
        : base(message) => Error = error;

    /// <summary>What did not match.</summary>
    public FaroEncryptionError Error { get; }
}
