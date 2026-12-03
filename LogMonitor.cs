using System.Net;
using System.Net.Sockets;
using System.Text;

namespace YandereAutoDownloader;

/// <summary>
/// A deliberately tiny read-only HTTP endpoint bound to the loopback interface.
/// GET / returns the last 100 buffered log lines as plain text; every other path is 404.
/// Implemented over a raw TcpListener so it never needs a Windows URL ACL or
/// administrator rights.
/// </summary>
internal sealed class LogMonitor : IDisposable
{
    private const int MaxRequestBytes = 8 * 1024;

    private readonly TcpListener _listener;
    private readonly LogBuffer _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private LogMonitor(TcpListener listener, LogBuffer log)
    {
        _listener = listener;
        _log = log;
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public static LogMonitor? Start(MonitorSettings settings, LogBuffer log)
    {
        if (!settings.Enabled)
        {
            log.Add("[Monitor] Disabled; no local log endpoint is listening.");
            return null;
        }

        var listener = new TcpListener(IPAddress.Loopback, settings.Port);
        try
        {
            listener.Start(backlog: 32);
        }
        catch (Exception ex)
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Nothing was started.
            }

            log.Add($"[Monitor] Cannot listen on 127.0.0.1:{settings.Port} ({ex.Message}); "
                    + "logs stay in the ring buffer for this run.");
            return null;
        }

        log.Add($"[Monitor] Serving the last {LogBuffer.Capacity} log lines at "
                + $"http://127.0.0.1:{settings.Port}/");
        return new LogMonitor(listener, log);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                // A transient accept failure must not kill the monitor.
                try
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => HandleAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = client.GetStream();

                var (requestLine, headersEnded) = await ReadRequestHeadAsync(
                    stream, timeout.Token).ConfigureAwait(false);
                if (requestLine is null || !headersEnded)
                {
                    return;
                }

                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                {
                    await SendAsync(stream, 400, "Bad Request\n", head: false, timeout.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var method = parts[0].ToUpperInvariant();
                var path = parts[1];
                var isHead = method == "HEAD";

                if (method != "GET" && !isHead)
                {
                    await SendAsync(stream, 405, "Method Not Allowed\n", isHead, timeout.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var queryStart = path.IndexOf('?');
                if (queryStart >= 0)
                {
                    path = path[..queryStart];
                }

                if (path != "/")
                {
                    await SendAsync(stream, 404, "Not Found\n", isHead, timeout.Token)
                        .ConfigureAwait(false);
                    return;
                }

                await SendAsync(stream, 200, _log.Snapshot() + "\n", isHead, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // The client may have gone away mid-request; nothing to report.
            }
        }
    }

    private static async Task<(string? RequestLine, bool HeadersEnded)> ReadRequestHeadAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var used = 0;

        while (used < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return (null, false);
            }

            used += read;
            var text = Encoding.ASCII.GetString(buffer, 0, used);
            var lineBreak = text.IndexOf("\r\n", StringComparison.Ordinal);
            var headersDone = text.EndsWith("\r\n\r\n", StringComparison.Ordinal)
                              || text.Contains("\n\n", StringComparison.Ordinal);
            if (lineBreak > 0 && headersDone)
            {
                return (text[..lineBreak], true);
            }
        }

        return (null, false);
    }

    private static async Task SendAsync(
        NetworkStream stream, int status, string body, bool head, CancellationToken ct)
    {
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Error",
        };

        var payload = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n"
            + "Content-Type: text/plain; charset=utf-8\r\n"
            + $"Content-Length: {payload.Length}\r\n"
            + "Cache-Control: no-store\r\n"
            + "X-Content-Type-Options: nosniff\r\n"
            + "Connection: close\r\n"
            + "\r\n");

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!head)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // Ignore teardown races.
        }

        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // A slow accept loop must not delay process exit.
        }

        _cts.Dispose();
    }
}
