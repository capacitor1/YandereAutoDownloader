using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace YandereAutoDownloader;

/// <summary>
/// Resumable file downloader.
///
/// Bytes always land in a <c>&lt;name&gt;.tmp</c> file accompanied by a
/// <c>&lt;name&gt;.tmp.state</c> sidecar (ETag + expected length + validated offset).
/// The final name only appears through an atomic rename, so a crash can never leave a
/// truncated file under a real image name, and a restart resumes from the sidecar.
/// </summary>
internal sealed class FileDownloader
{
    private const int BufferSize = 128 * 1024;
    private const int ForbiddenRetries = 2;
    private const int ProgressLogIntervalSeconds = 5;

    private readonly HttpClient _http;
    private readonly LogBuffer _log;
    private readonly int _maxRetryDelaySeconds;
    private readonly int _readTimeoutSeconds;

    public FileDownloader(
        HttpClient http,
        LogBuffer log,
        int maxRetryDelaySeconds,
        int readTimeoutSeconds)
    {
        _http = http;
        _log = log;
        _maxRetryDelaySeconds = maxRetryDelaySeconds;
        _readTimeoutSeconds = readTimeoutSeconds;
    }

    /// <summary>
    /// Called at a coarse interval while bytes arrive, so the caller can persist live
    /// progress (and on completion). Values are (bytes on disk, total or -1).
    /// </summary>
    public Action<long, long>? Progress { get; set; }

    /// <summary>Validator of the response currently being consumed, if the server sent one.</summary>
    public string CurrentETag { get; private set; } = string.Empty;

    public async Task DownloadAsync(
        string url,
        string targetPath,
        long expectedSize,
        string expectedMd5,
        CancellationToken ct)
    {
        var fileName = Path.GetFileName(targetPath);
        var directory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(directory);

        var tempPath = targetPath + StateStore.TempSuffix;
        var sidecarPath = tempPath + ".state";

        if (IsUsableFile(targetPath))
        {
            _log.Add($"[Downloader] '{fileName}' already exists; skipping.");
            DeleteSidecars(tempPath, sidecarPath);
            return;
        }

        var resume = ResumeState.Load(sidecarPath);
        var attempt = 0;
        var forbiddenAttempts = 0;
        var lastProgressLog = DateTime.UtcNow;
        long lastLoggedBytes = -1;
        CurrentETag = string.Empty;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;

            long offset = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;

            if (offset > 0 && resume.TotalBytes > 0 && offset > resume.TotalBytes)
            {
                _log.Add($"[Downloader] '{fileName}' partial file exceeds its expected size; restarting.");
                ResetPartial(tempPath, sidecarPath, ref resume);
                offset = 0;
            }

            if (offset > 0 && string.IsNullOrEmpty(resume.ETag))
            {
                // Without a validator the remote bytes may differ from the partial file,
                // so restart instead of stitching unrelated data together.
                _log.Add($"[Downloader] '{fileName}' has no ETag record; restarting from zero.");
                ResetPartial(tempPath, sidecarPath, ref resume);
                offset = 0;
            }

            // The partial file may already hold every byte (crash right after the last
            // read, before the rename). Validate locally instead of asking for 0 bytes.
            if (offset > 0 && resume.TotalBytes > 0 && offset == resume.TotalBytes)
            {
                if (await VerifyAsync(tempPath, expectedSize, expectedMd5, ct).ConfigureAwait(false))
                {
                    Commit(tempPath, targetPath, sidecarPath, fileName);
                    return;
                }

                ResetPartial(tempPath, sidecarPath, ref resume);
                offset = 0;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                if (resume.ETag.Length > 0)
                {
                    request.Headers.TryAddWithoutValidation("If-Range", resume.ETag);
                }
            }

            HttpResponseMessage? response = null;
            try
            {
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(_readTimeoutSeconds));
                response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    _log.Add($"[Downloader] '{fileName}' -> 416; discarding partial data.");
                    response.Dispose();
                    response = null;
                    ResetPartial(tempPath, sidecarPath, ref resume);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    _log.Add($"[Downloader] '{fileName}' -> {status}; file is gone, skipping.");
                    DeleteSidecars(tempPath, sidecarPath);
                    return;
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    forbiddenAttempts++;
                    if (forbiddenAttempts > ForbiddenRetries)
                    {
                        _log.Add($"[Downloader] '{fileName}' -> 403 after "
                                 + $"{forbiddenAttempts} attempts; skipping.");
                        DeleteSidecars(tempPath, sidecarPath);
                        return;
                    }

                    var forbiddenDelay = Retry.Delay(attempt, _maxRetryDelaySeconds, response);
                    _log.Add($"[Downloader] '{fileName}' -> 403; retry #{attempt} in "
                             + $"{forbiddenDelay.TotalSeconds:0.0}s.");
                    response.Dispose();
                    response = null;
                    await Task.Delay(forbiddenDelay, ct).ConfigureAwait(false);
                    continue;
                }

                if (status is >= 400 and < 500 && status != 408 && status != 429)
                {
                    _log.Add($"[Downloader] '{fileName}' -> {status}; request rejected, skipping.");
                    DeleteSidecars(tempPath, sidecarPath);
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, response);
                    _log.Add($"[Downloader] '{fileName}' -> {status}; retry #{attempt} in "
                             + $"{delay.TotalSeconds:0.0}s.");
                    response.Dispose();
                    response = null;
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                var isPartial = response.StatusCode == HttpStatusCode.PartialContent;
                var validator = response.Headers.ETag?.ToString() ?? string.Empty;
                var contentLength = response.Content.Headers.ContentLength;

                long startOffset;
                long knownTotal;

                if (isPartial)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From is not long from || from != offset)
                    {
                        _log.Add($"[Downloader] '{fileName}' -> server resumed at an "
                                 + "unexpected offset; restarting.");
                        response.Dispose();
                        response = null;
                        ResetPartial(tempPath, sidecarPath, ref resume);
                        continue;
                    }

                    if (resume.ETag.Length > 0 && validator.Length > 0
                        && !string.Equals(resume.ETag, validator, StringComparison.Ordinal))
                    {
                        _log.Add($"[Downloader] '{fileName}' -> remote ETag changed; restarting.");
                        response.Dispose();
                        response = null;
                        ResetPartial(tempPath, sidecarPath, ref resume);
                        continue;
                    }

                    startOffset = from;
                    knownTotal = range!.Length
                        ?? (resume.TotalBytes > 0 ? resume.TotalBytes
                            : expectedSize > 0 ? expectedSize : -1);
                }
                else
                {
                    if (offset > 0)
                    {
                        _log.Add($"[Downloader] '{fileName}' -> server ignored the range "
                                 + "request; rewriting the whole file.");
                    }

                    startOffset = 0;
                    knownTotal = contentLength ?? (expectedSize > 0 ? expectedSize : -1);
                    resume = new ResumeState();
                }

                if (knownTotal < 0 && expectedSize > 0)
                {
                    knownTotal = expectedSize;
                }

                if (validator.Length > 0)
                {
                    resume.ETag = validator;
                }

                CurrentETag = resume.ETag;

                resume.TotalBytes = knownTotal;
                resume.BytesDownloaded = startOffset;
                ResumeState.Save(sidecarPath, resume);

                var mode = startOffset > 0 ? FileMode.Open : FileMode.Create;
                await using var tempStream = new FileStream(
                    tempPath,
                    mode,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                tempStream.SetLength(startOffset);
                tempStream.Position = startOffset;

                await using (var content = await response.Content
                    .ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                    try
                    {
                        long written = startOffset;
                        while (true)
                        {
                            var read = await ReadWithTimeoutAsync(
                                content, buffer, ct).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            await tempStream.WriteAsync(buffer.AsMemory(0, read), ct)
                                .ConfigureAwait(false);
                            written += read;

                            resume.BytesDownloaded = written;
                            var now = DateTime.UtcNow;
                            if (written != lastLoggedBytes
                                && (now - lastProgressLog).TotalSeconds >= ProgressLogIntervalSeconds)
                            {
                                lastProgressLog = now;
                                lastLoggedBytes = written;
                                _log.Add($"[Downloader] '{fileName}' "
                                         + FormatProgress(written, knownTotal));
                                Progress?.Invoke(written, knownTotal);
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                await tempStream.FlushAsync(ct).ConfigureAwait(false);
                tempStream.Flush(flushToDisk: true);
                await tempStream.DisposeAsync().ConfigureAwait(false);

                var actualLength = new FileInfo(tempPath).Length;
                if (knownTotal >= 0 && actualLength != knownTotal)
                {
                    var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, null);
                    _log.Add($"[Downloader] '{fileName}' incomplete: {actualLength}B of "
                             + $"{knownTotal}B; retry #{attempt} in {delay.TotalSeconds:0.0}s.");
                    ResumeState.Save(sidecarPath, resume);
                    response.Dispose();
                    response = null;
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                response.Dispose();
                response = null;

                if (!await VerifyAsync(tempPath, expectedSize, expectedMd5, ct)
                        .ConfigureAwait(false))
                {
                    ResetPartial(tempPath, sidecarPath, ref resume);
                    continue;
                }

                if (File.Exists(targetPath))
                {
                    _log.Add($"[Downloader] '{fileName}' appeared while downloading; keeping it.");
                    DeleteSidecars(tempPath, sidecarPath);
                    return;
                }

                Commit(tempPath, targetPath, sidecarPath, fileName);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SaveProgress(sidecarPath, tempPath, resume);
                throw;
            }
            catch (OperationCanceledException)
            {
                response?.Dispose();
                response = null;
                SaveProgress(sidecarPath, tempPath, resume);
                var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, null);
                _log.Add($"[Downloader] '{fileName}' timed out after "
                         + $"{_readTimeoutSeconds}s; retry #{attempt} in "
                         + $"{delay.TotalSeconds:0.0}s, resuming from "
                         + $"{resume.BytesDownloaded}B.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response?.Dispose();
                response = null;
                SaveProgress(sidecarPath, tempPath, resume);
                var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, null);
                _log.Add($"[Downloader] '{fileName}' failed ({ex.GetType().Name}: {ex.Message}); "
                         + $"retry #{attempt} in {delay.TotalSeconds:0.0}s, resuming from "
                         + $"{resume.BytesDownloaded}B.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> VerifyAsync(
        string tempPath, long expectedSize, string expectedMd5, CancellationToken ct)
    {
        var length = new FileInfo(tempPath).Length;
        if (expectedSize > 0 && length != expectedSize)
        {
            _log.Add($"[Downloader] '{Path.GetFileName(tempPath)}' size check failed "
                     + $"({length}B vs {expectedSize}B); discarding.");
            return false;
        }

        if (expectedMd5.Length == 0)
        {
            return true;
        }

        var actual = await ComputeMd5Async(tempPath, ct).ConfigureAwait(false);
        if (string.Equals(actual, expectedMd5, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _log.Add($"[Downloader] '{Path.GetFileName(tempPath)}' MD5 check failed "
                 + $"(expected {expectedMd5}, got {actual}); discarding.");
        return false;
    }

    private void Commit(string tempPath, string targetPath, string sidecarPath, string fileName)
    {
        var length = new FileInfo(tempPath).Length;
        try
        {
            File.Move(tempPath, targetPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(targetPath))
        {
            // Another writer finished the same file first; theirs wins.
            TryDelete(tempPath);
        }

        TryDelete(sidecarPath);
        _log.Add($"[Downloader] '{fileName}' finished ({length}B).");
    }

    private async ValueTask<int> ReadWithTimeoutAsync(
        Stream stream, byte[] buffer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_readTimeoutSeconds));
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(0, BufferSize), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no data received for {_readTimeoutSeconds}s");
        }
    }

    private static bool IsUsableFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> ComputeMd5Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await MD5.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatProgress(long written, long total)
    {
        var writtenMiB = written / (1024.0 * 1024.0);
        if (total <= 0)
        {
            return $"{writtenMiB:0.0} MiB downloaded";
        }

        return $"{writtenMiB:0.0}/{total / (1024.0 * 1024.0):0.0} MiB "
               + $"({written * 100.0 / total:0.0}%)";
    }

    private static void SaveProgress(string sidecarPath, string tempPath, ResumeState resume)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                resume.BytesDownloaded = new FileInfo(tempPath).Length;
            }

            ResumeState.Save(sidecarPath, resume);
        }
        catch
        {
            // Progress persistence must never mask the original failure.
        }
    }

    private static void ResetPartial(string tempPath, string sidecarPath, ref ResumeState resume)
    {
        TryDelete(tempPath);
        TryDelete(sidecarPath);
        resume = new ResumeState();
    }

    private static void DeleteSidecars(string tempPath, string sidecarPath)
    {
        TryDelete(sidecarPath);
        TryDelete(tempPath);
    }

    private static void TryDelete(string path)
    {
        // On Windows a lingering handle (e.g. antivirus) can block deletion briefly.
        for (var i = 0; i < 3; i++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return;
                }

                File.Delete(path);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>
/// Sidecar describing a partially downloaded file. Only resumability data lives here:
/// no logs, no error history, a fixed handful of fields.
/// </summary>
internal sealed class ResumeState
{
    public string ETag { get; set; } = string.Empty;
    public long TotalBytes { get; set; } = -1;
    public long BytesDownloaded { get; set; }

    public static ResumeState Load(string path)
    {
        if (!File.Exists(path))
        {
            return new ResumeState();
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ResumeState>(json, JsonDefaults.Compact)
                   ?? new ResumeState();
        }
        catch
        {
            return new ResumeState();
        }
    }

    public static void Save(string path, ResumeState state)
    {
        try
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(state, JsonDefaults.Compact));
        }
        catch
        {
            // Best effort: a failed save only costs a restart from a validated offset.
        }
    }
}
