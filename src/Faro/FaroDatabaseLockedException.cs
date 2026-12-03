namespace Faro;

/// <summary>
/// Raised by <see cref="FaroDb.Open"/> when another <see cref="FaroDb"/> instance, in this process
/// or another one, already has the database open. A database has a single writer; the lock is an
/// exclusive handle on <c>&lt;path&gt;.lock</c> held until <see cref="FaroDb.Dispose"/>.
/// </summary>
public sealed class FaroDatabaseLockedException : IOException
{
    /// <summary>Creates the exception for the database at <paramref name="path"/>.</summary>
    /// <param name="path">Full path of the database file.</param>
    /// <param name="innerException">The operating-system error raised by the lock attempt.</param>
    public FaroDatabaseLockedException(string path, Exception? innerException = null)
        : base($"database '{path}' is already open by another FaroDb instance or process", innerException)
    {
        DatabasePath = path;
    }

    /// <summary>Full path of the database that is locked.</summary>
    public string DatabasePath { get; }
}
