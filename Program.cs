using System.Globalization;
using YandereAutoDownloader;

var log = new LogBuffer();

// Everything lives beside the executable so the app is portable and can be moved freely.
var root = AppContext.BaseDirectory;

Settings settings;
try
{
    settings = ConfigLoader.LoadOrCreate(root, log);
}
catch (ConfigException ex)
{
    Fatal($"[Config] {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Fatal($"[Config] Unexpected failure: {ex.Message}");
    return 2;
}

using var shutdown = new CancellationTokenSource();
using var monitor = LogMonitor.Start(settings.Monitor, log);

using var http = HttpClients.Create(settings.HttpTimeoutSeconds);
var api = new YandereApi(
    http, log, settings.MaxRetryDelaySeconds, settings.HttpTimeoutSeconds);
var downloader = new FileDownloader(
    http, log, settings.MaxRetryDelaySeconds, settings.HttpTimeoutSeconds);
var stateStore = new StateStore(root, log);
var state = stateStore.Load();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

log.Add($"[Info] Root: {root}");
log.Add($"[Info] Download directory: {settings.ResolvedDownloadPath}");
log.Add($"[Info] Interval: {settings.IntervalHours}h; HTTP timeout: "
        + $"{settings.HttpTimeoutSeconds}s; max retry delay: {settings.MaxRetryDelaySeconds}s.");

try
{
    Directory.CreateDirectory(settings.ResolvedDownloadPath);
}
catch (Exception ex)
{
    log.Critical($"[Info] Cannot create download directory "
                 + $"'{settings.ResolvedDownloadPath}': {ex.Message}");
    return 3;
}

if (state.PendingFile is { } pending)
{
    var pendingPath = Path.Combine(settings.ResolvedDownloadPath, pending.FileName);
    if (File.Exists(pendingPath))
    {
        // The rename happened just before the process died; the state was not yet cleared.
        log.Add($"[Info] '{pending.FileName}' is already complete; clearing the stale pending entry.");
        state.PendingFile = null;
        stateStore.Save(state);
    }
    else
    {
        // The sidecar and the temp file are the source of truth; the state document is
        // only a hint that a download was in flight.
        var sidecar = ResumeState.Load(
            pendingPath + StateStore.TempSuffix + ".state");
        var tempPath = pendingPath + StateStore.TempSuffix;
        var onDisk = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;

        pending.BytesDownloaded = onDisk;
        if (sidecar.TotalBytes > 0)
        {
            pending.TotalBytes = sidecar.TotalBytes;
        }

        if (sidecar.ETag.Length > 0)
        {
            pending.ETag = sidecar.ETag;
        }

        stateStore.Save(state);
        log.Add($"[Resume] Interrupted download '{pending.FileName}' "
                + $"({onDisk}B on disk) will be continued.");
    }
}

try
{
    await RunAsync(state, stateStore, api, downloader, settings, log, shutdown.Token)
        .ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    // Normal shutdown: the resumable state is already on disk.
}

log.Add("[Info] Shut down; progress is saved and will resume on the next start.");
return 0;

// ---------------------------------------------------------------------------------------

static void Fatal(string message)
{
    try
    {
        Console.Error.WriteLine(message);
    }
    catch
    {
        // If even stderr is unavailable there is nothing further to do.
    }
}

static async Task RunAsync(
    DownloaderState state,
    StateStore stateStore,
    YandereApi api,
    FileDownloader downloader,
    Settings settings,
    LogBuffer log,
    CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        try
        {
            var wait = await RunCycleAsync(
                state, stateStore, api, downloader, settings, log, ct).ConfigureAwait(false);
            log.Add($"[Info] Next check in {wait.TotalHours:0.00}h. "
                    + "Live log: http://127.0.0.1:" + settings.Monitor.Port + "/");
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // A cycle-level failure must not kill an unattended program.
            log.Add($"[Cycle] Unexpected failure ({ex.GetType().Name}: {ex.Message}); "
                    + "retrying in 60s.");
            await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        }
    }
}

static async Task<TimeSpan> RunCycleAsync(
    DownloaderState state,
    StateStore stateStore,
    YandereApi api,
    FileDownloader downloader,
    Settings settings,
    LogBuffer log,
    CancellationToken ct)
{
    var idle = TimeSpan.FromHours(settings.IntervalHours);

    // Finish an interrupted file before anything else, even if the site is unreachable.
    if (state.PendingFile is { } orphan)
    {
        log.Add($"[Resume] Continuing '{orphan.FileName}' from {orphan.BytesDownloaded}B.");
        await ProcessPendingAsync(state, stateStore, downloader, settings, log, ct)
            .ConfigureAwait(false);
    }

    var (headResult, headId) = await api.GetLatestPostIdAsync(ct).ConfigureAwait(false);
    if (headResult != ApiResult.Ok || headId <= 0)
    {
        log.Add($"[Info] Could not determine the newest post ({headResult}).");
        return idle;
    }

    if (state.CursorPostId <= 0)
    {
        state.CursorPostId = settings.StartPostId > 0 ? settings.StartPostId : headId;
        state.CursorUpdatedAt = DateTimeOffset.UtcNow;
        stateStore.Save(state);
        log.Add(settings.StartPostId > 0
            ? $"[Info] First run; cursor seeded from configuration: {settings.StartPostId}."
            : $"[Info] First run; starting at the newest post {headId}.");
    }

    if (state.CursorPostId >= headId)
    {
        log.Add($"[Info] No new posts (cursor {state.CursorPostId}, newest {headId}).");
        return idle;
    }

    log.Add($"[Info] Collecting posts after {state.CursorPostId} up to {headId}.");
    var (posts, walkedToCursor) = await CollectPostsAsync(
            api, state.CursorPostId, headId, settings, log, ct)
        .ConfigureAwait(false);
    log.Add($"[Info] Collected {posts.Count} post(s).");

    if (posts.Count == 0)
    {
        if (walkedToCursor)
        {
            // The whole range was walked and held nothing downloadable (for example posts
            // without a file_url). Advance so the next cycle does not repeat the walk.
            state.CursorPostId = headId;
            state.CursorUpdatedAt = DateTimeOffset.UtcNow;
            stateStore.Save(state);
            log.Add($"[Info] Cursor advanced to {headId}.");
        }

        return idle;
    }

    foreach (var post in posts)
    {
        ct.ThrowIfCancellationRequested();
        await ProcessPostAsync(state, stateStore, downloader, settings, post, log, ct)
            .ConfigureAwait(false);
    }

    log.Add($"[Info] Cycle finished; cursor is now {state.CursorPostId}.");
    return idle;
}

static async Task ProcessPostAsync(
    DownloaderState state,
    StateStore stateStore,
    FileDownloader downloader,
    Settings settings,
    PostRef post,
    LogBuffer log,
    CancellationToken ct)
{
    var targetPath = Path.Combine(settings.ResolvedDownloadPath, post.FileName);

    // The post JSON is the only record kept for permanently unavailable images, so write
    // it before any download attempt (and even when the image already exists).
    WriteMetadata(MetadataPath(settings, post.Id), post.RawJson, post.Id, log);

    if (HasFinalFile(targetPath))
    {
        AdvanceCursor(state, stateStore, post.Id);
        return;
    }

    state.PendingFile = new PendingFile
    {
        PostId = post.Id,
        FileName = post.FileName,
        Url = post.Url,
        FileSize = post.FileSize,
        Md5 = post.Md5,
    };
    stateStore.Save(state);

    // A permanent answer (403/404/410 and friends) leaves no image and no placeholder:
    // the retained metadata JSON is the only record, and the cursor moves past the post.
    await DownloadAndRecordAsync(
        state, stateStore, downloader, post.Url, targetPath, post.FileSize, post.Md5,
        post.Id, log, ct).ConfigureAwait(false);

    state.PendingFile = null;
    AdvanceCursor(state, stateStore, post.Id);
}

static async Task ProcessPendingAsync(
    DownloaderState state,
    StateStore stateStore,
    FileDownloader downloader,
    Settings settings,
    LogBuffer log,
    CancellationToken ct)
{
    var pending = state.PendingFile!;
    var targetPath = Path.Combine(settings.ResolvedDownloadPath, pending.FileName);

    if (HasFinalFile(targetPath))
    {
        state.PendingFile = null;
        AdvanceCursor(state, stateStore, pending.PostId);
        return;
    }

    await DownloadAndRecordAsync(
        state, stateStore, downloader, pending.Url, targetPath, pending.FileSize,
        pending.Md5, pending.PostId, log, ct).ConfigureAwait(false);

    state.PendingFile = null;
    AdvanceCursor(state, stateStore, pending.PostId);
}

static async Task DownloadAndRecordAsync(
    DownloaderState state,
    StateStore stateStore,
    FileDownloader downloader,
    string url,
    string targetPath,
    long fileSize,
    string md5,
    int postId,
    LogBuffer log,
    CancellationToken ct)
{
    // Mirror the sidecar into the state document so an observer can see progress live.
    var sidecar = ResumeState.Load(targetPath + StateStore.TempSuffix + ".state");
    if (state.PendingFile is { } pending && pending.PostId == postId)
    {
        pending.ETag = sidecar.ETag;
        pending.TotalBytes = sidecar.TotalBytes;
        pending.BytesDownloaded = sidecar.BytesDownloaded;
    }

    // Persist live byte counts during a long download, throttled to avoid disk churn.
    var lastSave = DateTime.UtcNow;
    downloader.Progress = (written, total) =>
    {
        if (state.PendingFile is not { } current)
        {
            return;
        }

        current.BytesDownloaded = written;
        if (total > 0)
        {
            current.TotalBytes = total;
        }

        if (downloader.CurrentETag.Length > 0)
        {
            current.ETag = downloader.CurrentETag;
        }

        var now = DateTime.UtcNow;
        if ((now - lastSave).TotalSeconds >= 5)
        {
            lastSave = now;
            stateStore.Save(state);
        }
    };

    try
    {
        await downloader
            .DownloadAsync(url, targetPath, fileSize, md5, ct).ConfigureAwait(false);
    }
    finally
    {
        downloader.Progress = null;

        // Capture the final on-disk offset (including a cancellation) so the state
        // document never lags behind the sidecar by more than one progress interval.
        if (state.PendingFile is { } current)
        {
            var latest = ResumeState.Load(targetPath + StateStore.TempSuffix + ".state");
            if (latest.BytesDownloaded >= current.BytesDownloaded)
            {
                current.BytesDownloaded = latest.BytesDownloaded;
            }

            if (latest.TotalBytes > 0)
            {
                current.TotalBytes = latest.TotalBytes;
            }

            if (latest.ETag.Length > 0)
            {
                current.ETag = latest.ETag;
            }

            stateStore.Save(state);
        }
    }
}

static void AdvanceCursor(DownloaderState state, StateStore stateStore, int postId)
{
    if (postId > state.CursorPostId)
    {
        state.CursorPostId = postId;
        state.CursorUpdatedAt = DateTimeOffset.UtcNow;
    }

    stateStore.Save(state);
}

static bool HasFinalFile(string path)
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

/// <summary>
/// Walks listing pages from newest to oldest until the cursor is reached or the API
/// refuses to continue. <c>WalkedToCursor</c> is false for a truncated walk, which tells
/// the caller not to jump the cursor to the head (that would silently skip posts).
/// </summary>
static async Task<(List<PostRef> Posts, bool WalkedToCursor)> CollectPostsAsync(
    YandereApi api,
    int cursor,
    int head,
    Settings settings,
    LogBuffer log,
    CancellationToken ct)
{
    const int pageSize = 100;
    const int maxPostsPerCycle = 5000;

    var seen = new HashSet<int>();
    var collected = new List<PostRef>();
    var walkedToCursor = false;

    for (var page = 1; page <= 5000 && collected.Count < maxPostsPerCycle; page++)
    {
        var (result, posts) = await api.GetPageAsync(pageSize, page, ct).ConfigureAwait(false);
        if (result != ApiResult.Ok)
        {
            log.Add($"[Info] Collection stopped at page {page} ({result}); "
                    + "the cursor advances only as far as the handled posts.");
            break;
        }

        if (posts.Count == 0)
        {
            walkedToCursor = true;
            break;
        }

        var reachedCursorThisPage = false;
        foreach (var post in posts)
        {
            if (post.Id <= cursor)
            {
                reachedCursorThisPage = true;
                continue;
            }

            if (!seen.Add(post.Id))
            {
                continue;
            }

            collected.Add(new PostRef
            {
                Id = post.Id,
                Url = post.Url,
                FileName = post.FileName,
                FileSize = post.FileSize,
                Md5 = post.Md5,
                RawJson = post.RawJson,
            });

            // Persist metadata as soon as it is known so a crash does not lose the post
            // description; the state document itself stays deliberately small.
            WriteMetadata(MetadataPath(settings, post.Id), post.RawJson, post.Id, log);
        }

        if (reachedCursorThisPage)
        {
            walkedToCursor = true;
            break;
        }
    }

    collected.Sort((a, b) => a.Id.CompareTo(b.Id));
    return (collected, walkedToCursor);
}

static string MetadataPath(Settings settings, int postId) =>
    Path.Combine(
        settings.ResolvedDownloadPath,
        postId.ToString(CultureInfo.InvariantCulture) + ".json");

static void WriteMetadata(string path, string rawJson, int postId, LogBuffer log)
{
    if (string.IsNullOrWhiteSpace(rawJson) || File.Exists(path))
    {
        return;
    }

    try
    {
        // Kept byte-for-byte as delivered by the API: this file is the permanent record
        // for posts whose image is unavailable.
        AtomicFile.WriteAllText(path, rawJson);
    }
    catch (Exception ex)
    {
        log.Add($"[Info] Could not write metadata for post {postId}: {ex.Message}");
    }
}
