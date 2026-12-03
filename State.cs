using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YandereAutoDownloader;

/// <summary>
/// Persistent runtime state. It deliberately holds only the resume cursor and the file
/// currently in flight: no logs, no error history, no post lists. Its size is therefore
/// constant no matter how many posts have been processed.
/// </summary>
internal sealed class DownloaderState
{
    /// <summary>Highest post ID that has been fully handled. 0 means "not seeded yet".</summary>
    public int CursorPostId { get; set; }

    public DateTimeOffset? CursorUpdatedAt { get; set; }

    public PendingFile? PendingFile { get; set; }
}

internal sealed class PostRef
{
    public int Id { get; set; }
    public string Url { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string Md5 { get; set; } = string.Empty;

    /// <summary>
    /// The API payload is written to its own &lt;id&gt;.json next to the image; keeping it
    /// out of the state document is what keeps that file tiny.
    /// </summary>
    [JsonIgnore]
    public string RawJson { get; set; } = string.Empty;
}

internal sealed class PendingFile
{
    public int PostId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string Md5 { get; set; } = string.Empty;
    public string ETag { get; set; } = string.Empty;
    public long TotalBytes { get; set; } = -1;
    public long BytesDownloaded { get; set; }
}

internal sealed class StateStore
{
    public const string FileName = "YandereAutoDownloader.state.json";
    public const string TempSuffix = ".tmp";

    private readonly string _path;
    private readonly LogBuffer _log;

    public StateStore(string root, LogBuffer log)
    {
        _path = Path.Combine(root, FileName);
        _log = log;
    }

    public DownloaderState Load()
    {
        if (!File.Exists(_path))
        {
            return new DownloaderState();
        }

        try
        {
            var json = File.ReadAllText(_path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DownloaderState>(json, JsonDefaults.Pretty)
                   ?? new DownloaderState();
        }
        catch (Exception ex)
        {
            var broken = _path + $".broken-{DateTime.UtcNow:yyyyMMddHHmmss}";
            _log.Add($"[State] Unreadable ({ex.Message}); moved to '{broken}', starting fresh.");
            try
            {
                File.Move(_path, broken, overwrite: false);
            }
            catch
            {
                // The state is unusable either way; keep starting fresh.
            }

            return new DownloaderState();
        }
    }

    public void Save(DownloaderState state)
    {
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(state, JsonDefaults.Pretty));
        }
        catch (Exception ex)
        {
            _log.Add($"[State] Could not save state: {ex.Message}");
        }
    }
}
