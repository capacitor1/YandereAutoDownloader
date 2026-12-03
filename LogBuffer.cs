using System.Text;

namespace YandereAutoDownloader;

/// <summary>
/// Thread-safe fixed-size ring buffer holding the most recent log lines.
/// Runtime output goes here instead of the console; the local monitor serves it.
/// </summary>
internal sealed class LogBuffer
{
    public const int Capacity = 100;
    private const int MaxLineLength = 4000;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new(Capacity);

    public void Add(string line)
    {
        var clean = Sanitize(line);
        lock (_gate)
        {
            while (_lines.Count >= Capacity)
            {
                _lines.Dequeue();
            }

            _lines.Enqueue(clean);
        }
    }

    /// <summary>
    /// An unrecoverable problem: kept in the ring buffer and also written to stderr.
    /// Ordinary runtime messages never reach a console.
    /// </summary>
    public void Critical(string line)
    {
        var clean = Sanitize(line);
        lock (_gate)
        {
            while (_lines.Count >= Capacity)
            {
                _lines.Dequeue();
            }

            _lines.Enqueue(clean);
        }

        try
        {
            Console.Error.WriteLine(clean);
        }
        catch
        {
            // A detached or closed console must not take the downloader down.
        }
    }

    public string Snapshot()
    {
        lock (_gate)
        {
            return string.Join('\n', _lines);
        }
    }

    private static string Sanitize(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        var clean = line.Replace('\r', ' ').Replace('\n', ' ').TrimEnd();
        return clean.Length > MaxLineLength ? clean[..MaxLineLength] + "..." : clean;
    }
}
