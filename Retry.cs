using System.Net;

namespace YandereAutoDownloader;

internal static class Retry
{
    /// <summary>
    /// Exponential backoff with jitter, capped at <paramref name="maxDelaySeconds"/>.
    /// Retry-After is honoured when present.
    /// </summary>
    public static TimeSpan Delay(int attempt, int maxDelaySeconds, HttpResponseMessage? response)
    {
        if (response is not null)
        {
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta > TimeSpan.FromSeconds(maxDelaySeconds)
                    ? TimeSpan.FromSeconds(maxDelaySeconds)
                    : delta;
            }

            if (retryAfter?.Date is { } date)
            {
                var until = date - DateTimeOffset.UtcNow;
                if (until > TimeSpan.Zero)
                {
                    return until > TimeSpan.FromSeconds(maxDelaySeconds)
                        ? TimeSpan.FromSeconds(maxDelaySeconds)
                        : until;
                }
            }
        }

        var seconds = Math.Min(maxDelaySeconds, Math.Pow(2, Math.Min(attempt, 10)));
        var jitter = Random.Shared.NextDouble() * 0.5 + 0.75;
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    public static bool IsDefinitiveClientError(HttpStatusCode status) =>
        status is HttpStatusCode.NotFound
            or HttpStatusCode.Gone
            or HttpStatusCode.Forbidden
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.RequestUriTooLong
            or HttpStatusCode.UnsupportedMediaType;
}
