using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YandereAutoDownloader;

internal sealed class ConfigException : Exception
{
    public ConfigException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

internal sealed class MonitorSettings
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 59001;
}

internal sealed class Settings
{
    public string DownloadPath { get; set; } = "YandereAutoDownloader_Files";
    public double IntervalHours { get; set; } = 1;
    public int HttpTimeoutSeconds { get; set; } = 10;
    public int StartPostId { get; set; }
    public int MaxRetryDelaySeconds { get; set; } = 60;
    public MonitorSettings Monitor { get; set; } = new();

    [JsonIgnore]
    public string ResolvedDownloadPath { get; set; } = string.Empty;
}

internal static class ConfigLoader
{
    public const string FileName = "YandereAutoDownloader.json";

    public static Settings LoadOrCreate(string root, LogBuffer log)
    {
        var path = Path.Combine(root, FileName);
        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<Settings>(json, JsonDefaults.Pretty)
                    ?? throw new ConfigException($"{FileName} contains no configuration object.");
                NormalizeAndValidate(settings, root);
                log.Add($"Configuration loaded from '{path}'.");
                return settings;
            }
            catch (ConfigException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ConfigException($"Failed to read '{path}': {ex.Message}", ex);
            }
        }

        var created = new Settings();
        NormalizeAndValidate(created, root);
        try
        {
            Write(path, created);
        }
        catch (Exception ex)
        {
            throw new ConfigException($"Failed to create '{path}': {ex.Message}", ex);
        }

        log.Add($"Configuration file created at '{path}'.");
        return created;
    }

    private static void NormalizeAndValidate(Settings settings, string root)
    {
        settings.Monitor ??= new MonitorSettings();

        if (string.IsNullOrWhiteSpace(settings.DownloadPath))
        {
            throw new ConfigException("downloadPath must not be empty.");
        }

        if (double.IsNaN(settings.IntervalHours) || double.IsInfinity(settings.IntervalHours)
            || settings.IntervalHours <= 0 || settings.IntervalHours > 24 * 365)
        {
            throw new ConfigException("intervalHours must be greater than 0 and at most 8760.");
        }

        if (settings.HttpTimeoutSeconds < 1)
        {
            throw new ConfigException("httpTimeoutSeconds must be at least 1.");
        }

        if (settings.MaxRetryDelaySeconds < 1)
        {
            throw new ConfigException("maxRetryDelaySeconds must be at least 1.");
        }

        if (settings.StartPostId < 0)
        {
            throw new ConfigException("startPostId must be 0 or a positive post ID.");
        }

        if (settings.Monitor.Port is < 1 or > 65535)
        {
            throw new ConfigException("monitor.port must be between 1 and 65535.");
        }

        settings.DownloadPath = settings.DownloadPath.Trim();
        settings.ResolvedDownloadPath = Path.IsPathRooted(settings.DownloadPath)
            ? Path.GetFullPath(settings.DownloadPath)
            : Path.GetFullPath(Path.Combine(root, settings.DownloadPath));
    }

    private static void Write(string path, Settings settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonDefaults.Pretty);
        AtomicFile.WriteAllText(path, json);
    }
}
