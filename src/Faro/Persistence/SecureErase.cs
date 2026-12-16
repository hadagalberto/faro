namespace Faro.Persistence;

/// <summary>
/// Overwrites file ranges with zeros before Faro releases them (docs/design/secure-delete.md).
/// </summary>
/// <remarks>
/// Truncating or replacing a file hands its blocks back to the file system without changing
/// them, so their old contents stay readable on the device. Writing zeros through the same file
/// and flushing to the device first removes them on media that write in place. SSDs, copy-on-write
/// file systems and snapshots can still keep older copies; that is outside a library's reach.
/// </remarks>
internal static class SecureErase
{
    private const int ChunkSize = 64 * 1024;

    /// <summary>Writes zeros over <c>[from, to)</c> of <paramref name="stream"/> and flushes them to the device.</summary>
    internal static void Overwrite(FileStream stream, long from, long to)
    {
        if (to <= from)
        {
            return;
        }

        var zeros = new byte[(int)Math.Min(ChunkSize, to - from)];
        stream.Seek(from, SeekOrigin.Begin);
        for (long left = to - from; left > 0;)
        {
            int count = (int)Math.Min(zeros.Length, left);
            stream.Write(zeros, 0, count);
            left -= count;
        }

        stream.Flush(flushToDisk: true);
    }
}
