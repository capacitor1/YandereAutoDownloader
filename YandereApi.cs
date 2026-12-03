using System.Net;
using System.Text.Json;

namespace YandereAutoDownloader;

internal sealed record Post(
    int Id,
    string Url,
    string FileName,
    long FileSize,
    string Md5,
    string RawJson);

internal enum ApiResult
{
    Ok,
    NotFound,
    Forbidden,
}

/// <summary>
/// Reads post listings from yande.re. Network hiccups are retried with a capped,
/// jittered backoff; definitive answers (403/404/410 and other non-retryable 4xx) are
/// not retried forever.
/// </summary>
internal sealed class YandereApi
{
    private const string BaseUrl = "https://yande.re/post.json";
    private const int ForbiddenRetries = 2;
    private const int MaxPages = 5000;

    private readonly HttpClient _http;
    private readonly LogBuffer _log;
    private readonly int _maxRetryDelaySeconds;
    private readonly int _requestTimeoutSeconds;

    public YandereApi(
        HttpClient http, LogBuffer log, int maxRetryDelaySeconds, int requestTimeoutSeconds)
    {
        _http = http;
        _log = log;
        _maxRetryDelaySeconds = maxRetryDelaySeconds;
        _requestTimeoutSeconds = requestTimeoutSeconds;
    }

    public async Task<(ApiResult Result, List<Post> Posts)> GetPageAsync(
        int limit, int page, CancellationToken ct)
    {
        if (page < 1 || page > MaxPages)
        {
            return (ApiResult.NotFound, new List<Post>());
        }

        var url = $"{BaseUrl}?limit={limit}&page={page}";
        var attempt = 0;
        var forbiddenAttempts = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;

            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(_requestTimeoutSeconds));

                using var response = await _http.GetAsync(
                    url, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content
                        .ReadAsStreamAsync(requestTimeout.Token).ConfigureAwait(false);
                    using var document = await JsonDocument
                        .ParseAsync(stream, cancellationToken: requestTimeout.Token)
                        .ConfigureAwait(false);

                    if (document.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        throw new InvalidDataException("post listing was not a JSON array");
                    }

                    var posts = new List<Post>(Math.Min(limit, 256));
                    foreach (var element in document.RootElement.EnumerateArray())
                    {
                        var post = ParsePost(element);
                        if (post is not null)
                        {
                            posts.Add(post);
                        }
                    }

                    return (ApiResult.Ok, posts);
                }

                var code = (int)response.StatusCode;
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    _log.Add($"[API] {url} -> {code}; the listing is gone, not retrying.");
                    return (ApiResult.NotFound, new List<Post>());
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    forbiddenAttempts++;
                    if (forbiddenAttempts > ForbiddenRetries)
                    {
                        _log.Add($"[API] {url} -> 403 after {forbiddenAttempts} attempts; "
                                 + "giving up for now.");
                        return (ApiResult.Forbidden, new List<Post>());
                    }
                }
                else if (IsDefinitiveClientError(response.StatusCode))
                {
                    _log.Add($"[API] {url} -> {code}; request rejected, not retrying.");
                    return (ApiResult.Forbidden, new List<Post>());
                }

                var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, response);
                _log.Add($"[API] {url} -> {code}; retry #{attempt} in "
                         + $"{delay.TotalSeconds:0.0}s.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var delay = Retry.Delay(attempt, _maxRetryDelaySeconds, null);
                _log.Add($"[API] Request failed ({ex.GetType().Name}: {ex.Message}); "
                         + $"retry #{attempt} in {delay.TotalSeconds:0.0}s.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<(ApiResult Result, int PostId)> GetLatestPostIdAsync(CancellationToken ct)
    {
        var (result, posts) = await GetPageAsync(1, 1, ct).ConfigureAwait(false);
        if (result != ApiResult.Ok)
        {
            return (result, 0);
        }

        return posts.Count == 0 ? (ApiResult.NotFound, 0) : (ApiResult.Ok, posts[0].Id);
    }

    private static bool IsDefinitiveClientError(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.RequestUriTooLong
            or HttpStatusCode.UnsupportedMediaType;

    private static Post? ParsePost(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!element.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var id))
        {
            return null;
        }

        var url = GetString(element, "file_url");
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var extension = GetString(element, "file_ext");
        var fileName = extension.Length == 0 || !extension.All(char.IsLetterOrDigit)
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : $"{id}.{extension}";

        long fileSize = 0;
        if (element.TryGetProperty("file_size", out var sizeElement)
            && sizeElement.TryGetInt64(out var size))
        {
            fileSize = size;
        }

        return new Post(
            id,
            url,
            fileName,
            fileSize,
            GetString(element, "md5"),
            element.GetRawText());
    }

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
