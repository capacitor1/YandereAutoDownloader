using System.Text;

namespace YandereAutoDownloader;

internal static class AtomicFile
{
    /// <summary>
    /// Writes the file through a sibling temporary file and atomically replaces the target.
    /// A crash therefore leaves either the old or the new complete content, never a torn file.
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        var bytes = new UTF8Encoding(false).GetBytes(content);
        var tmp = path + ".tmp";
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using (var stream = new FileStream(
                   tmp,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None,
                   16 * 1024,
                   FileOptions.WriteThrough))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }
}
