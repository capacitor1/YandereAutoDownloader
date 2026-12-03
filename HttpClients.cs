using System.Net;

namespace YandereAutoDownloader;

internal static class HttpClients
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36";

    /// <summary>
    /// One shared client for the whole process: connection reuse, bounded pool.
    /// The client-level timeout is disabled on purpose: a whole-response timeout would
    /// abort a large file on a slow link. Callers apply a connect timeout and a
    /// per-read stall timeout instead.
    /// </summary>
    public static HttpClient Create(int connectTimeoutSeconds)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(connectTimeoutSeconds, 5, 60)),
            UseProxy = true,
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate");
        return client;
    }
}
