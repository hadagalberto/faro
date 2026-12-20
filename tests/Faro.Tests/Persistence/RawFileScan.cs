using System.Runtime.InteropServices;
using System.Text;

namespace Faro.Tests.Persistence;

/// <summary>
/// Looks for raw byte sentinels in every file of a database directory, the way someone holding a
/// copy of the files would (docs/design/secure-delete.md, "Tests").
/// </summary>
internal static class RawFileScan
{
    /// <summary>Names of the files under <paramref name="directory"/> whose bytes contain <paramref name="pattern"/>.</summary>
    /// <remarks>
    /// Files are opened with every share flag so a live database (WAL handle, memory map) can be
    /// scanned. The lock file is skipped: Faro holds it exclusively and it is always empty.
    /// </remarks>
    internal static string[] FilesContaining(string directory, byte[] pattern)
    {
        var matches = new List<string>();
        foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".lock", StringComparison.Ordinal))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = ReadShared(file);
            }
            catch (FileNotFoundException) when (!File.Exists(file))
            {
                // On Windows, ReplaceFileW can briefly leave a delete-pending *.tmp entry visible
                // to Directory.GetFiles that vanishes before FileStream opens it.
                continue;
            }
            catch (UnauthorizedAccessException) when (!File.Exists(file))
            {
                continue;
            }

            if (bytes.AsSpan().IndexOf(pattern) >= 0)
            {
                matches.Add(Path.GetFileName(file));
            }
        }

        matches.Sort(StringComparer.Ordinal);
        return matches.ToArray();
    }

    /// <summary>The little-endian float32 bytes Faro writes for a vector (non-Hamming metrics).</summary>
    internal static byte[] Bytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    /// <summary>The UTF-8 bytes of a key, payload string or full-text term.</summary>
    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    internal static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(
            file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
