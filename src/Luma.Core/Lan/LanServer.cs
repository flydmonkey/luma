using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Luma.Core.Capture;
using Luma.Core.Legal;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Settings;
using Luma.Core.Skill;

namespace Luma.Core.Lan;

public sealed partial class LanServer : IDisposable
{
    private readonly SettingsStore _store;
    private readonly Func<AppSettings> _settings;
    private readonly SemaphoreSlim _settingsWrites = new(1, 1);
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    public string? LastError { get; private set; }
    public bool IsRunning { get; private set; }
    public int BoundPort { get; private set; }
    public IReadOnlyList<string> BoundUrls { get; private set; } = [];
    public IReadOnlyList<string> SkippedUrls { get; private set; } = [];

    public event Func<JsonElement, Task<JsonElement>>? SessionCommand;
    public event Action? SettingsChanged;
    public Func<AppSettings, Task>? ApplyDesktopSettings { get; set; }
    public Func<string, object>? ListTargets { get; set; }
    public Func<WebStillPayload>? CaptureWebStill { get; set; }
    public Func<int, WebStillPayload?>? CaptureWindowStill { get; set; }
    public Func<byte[], Task<string?>>? RecognizeWebStill { get; set; }
    public MediaJobQueue Jobs { get; }
    public LanActivityLog Activity { get; } = new();
    private readonly LanStatusFeed _feed = new();
    private LanAccess Access => LanAccessPolicy.Effective(_settings().Lan.Access);
    public Func<string, bool>? IsRecordingSource { get; set; }
    public Func<string, string, string, CancellationToken, IProgress<double>, Task<string>>? RunJob { get; set; }

    public LanServer(SettingsStore store, Func<AppSettings> settings)
    {
        _store = store;
        _settings = settings;
        Jobs = new MediaJobQueue(historyPath: Path.ChangeExtension(store.FilePath, ".jobs.json"));
        Jobs.Executor = (request, token, progress) =>
        {
            var path = request.Sources.Single();
            if (IsRecordingSource?.Invoke(path) == true) throw new MediaFileBusyException();
            var execute = RunJob ?? throw new InvalidOperationException("后期任务还不可用。");
            var body = request.Kind == "trim" ? JsonSerializer.Serialize(new
            {
                startSeconds = request.Start?.TotalSeconds,
                endSeconds = request.End?.TotalSeconds
            }) : "{}";
            return execute(request.Kind, path, body, token, progress);
        };
    }

    public void Start() => StartCore(loopbackOnly: false);

    // Exercise the same HTTP routes without LAN discovery or any system configuration.
    // An optional second loopback prefix lets tests simulate a conflicting address.
    internal void StartForTests(bool includeSecondLoopback = false) =>
        StartCore(loopbackOnly: true, includeSecondLoopback);

    private void StartCore(bool loopbackOnly, bool includeSecondLoopback = false)
    {
        var settings = _settings();
        if (!settings.Lan.Enabled)
        {
            Stop();
            return;
        }

        if (!LanPort.IsValid(settings.Lan.Port))
        {
            LastError = Localization.CoreText.T("port.invalid");
            IsRunning = false;
            return;
        }

        Stop();
        var loopback = new List<string> { $"http://127.0.0.1:{settings.Lan.Port}/" };
        string[] remote;
        if (loopbackOnly)
        {
            remote = includeSecondLoopback ? [$"http://127.0.0.2:{settings.Lan.Port}/"] : [];
        }
        else
        {
            RunNetsh($"http delete urlacl url=http://+:{settings.Lan.Port}/");
            loopback.Add($"http://localhost:{settings.Lan.Port}/");
            remote = RemoteUrls(settings.Lan.Port).ToArray();
            foreach (var url in loopback.Concat(remote))
            {
                RunNetsh($"http add urlacl url={url} user=Everyone");
            }
        }

        if (!TryListen(loopback, out var listener) || listener is null)
        {
            LastError = Localization.CoreText.F("port.taken", settings.Lan.Port);
            IsRunning = false;
            BoundUrls = [];
            SkippedUrls = [];
            return;
        }

        var bound = new List<string>(loopback);
        var skipped = new List<string>();
        foreach (var url in remote)
        {
            if (TryAddPrefix(listener, url))
            {
                bound.Add(url);
            }
            else
            {
                skipped.Add(url.TrimEnd('/'));
            }
        }

        if (!loopbackOnly) AllowFirewall(settings.Lan.Port);
        _listener = listener;
        BoundPort = settings.Lan.Port;
        BoundUrls = bound.Select(url => url.TrimEnd('/')).ToArray();
        SkippedUrls = skipped;
        LastError = null;
        IsRunning = true;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => ListenAsync(_cts.Token));
    }

    public void Stop()
    {
        RevokeSessions();
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }
        _listener?.Close();
        _listener = null;
        IsRunning = false;
        BoundPort = 0;
        BoundUrls = [];
        SkippedUrls = [];
    }

    private static IEnumerable<string> RemoteUrls(int port)
    {
        IPAddress[] addresses;
        try
        {
            addresses = Dns.GetHostAddresses(Dns.GetHostName());
        }
        catch
        {
            yield break;
        }

        foreach (var address in addresses.Distinct())
        {
            if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            {
                yield return $"http://{address}:{port}/";
            }
        }
    }

    // A started listener registers each new prefix immediately and leaves it out of Prefixes when registration fails.
    private static bool TryAddPrefix(HttpListener listener, string url)
    {
        try
        {
            listener.Prefixes.Add(url);
            return true;
        }
        catch (HttpListenerException)
        {
            return false;
        }
    }

    private static bool TryListen(IEnumerable<string> urls, out HttpListener? listener)
    {
        listener = new HttpListener();
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            listener.Prefixes.Add(url);
        }

        try
        {
            listener.Start();
            return true;
        }
        catch (HttpListenerException)
        {
            listener.Close();
            listener = null;
            return false;
        }
    }

    private static void AllowFirewall(int port) =>
        RunNetsh($"advfirewall firewall add rule name=\"Luma LAN {port}\" dir=in action=allow protocol=TCP localport={port}");

    private static void RunNetsh(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            process?.WaitForExit(3000);
        }
        catch
        {
            // loopback still works when reservation is unavailable
        }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(context, token), token);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        var path = context.Request.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? "/";
        if (path.Length == 0)
        {
            path = "/";
        }

        if (context.Request.HttpMethod == "GET" && await TryWriteDocumentAsync(context, path).ConfigureAwait(false))
        {
            return;
        }

        if (AccessFor(context) is null)
        {
            if (path == "/unlock" && context.Request.HttpMethod == "POST")
            {
                await UnlockAsync(context).ConfigureAwait(false);
                return;
            }

            if (path is "/favicon.ico" or "/favicon.png")
            {
                await WriteFaviconAsync(context, path).ConfigureAwait(false);
                return;
            }

            if (context.Request.HttpMethod == "GET" && path is "/" or "/index.html")
            {
                context.Response.Headers["Cache-Control"] = "no-store";
                await WriteHtml(context.Response, PendingPage(context.Request) ?? LanWebAssets.UnlockHtml(wrongKey: false, UiLanguages.ResolveEffective(_settings().UiLanguage))).ConfigureAwait(false);
                return;
            }

            Activity.Record(context.Request.RemoteEndPoint?.Address, context.Request.HttpMethod, path, 401);
            await WriteAsync(context.Response, 401, LanControlApi.Fail("需要访问密钥。")).ConfigureAwait(false);
            return;
        }

        try
        {
            if (path is "/" or "/index.html" or "/app.js" or "/app.css")
            {
                var file = path is "/" or "/index.html" ? "index.html" : path.TrimStart('/');
                if (!LanWebAssets.TryGet(file, out var type, out var body, out var etag))
                {
                    await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个页面。")).ConfigureAwait(false);
                    return;
                }

                await WriteRevalidatedAsync(context, body, type, etag).ConfigureAwait(false);
                return;
            }

            if (path is "/favicon.ico" or "/favicon.png")
            {
                await WriteFaviconAsync(context, path).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1" || path.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                await DispatchApiAsync(context, path, token).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/media/", StringComparison.Ordinal) || path.StartsWith("/poster/", StringComparison.Ordinal))
            {
                await WriteLibraryFileAsync(context, path).ConfigureAwait(false);
                return;
            }

            await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个接口。")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteAsync(context.Response, 500, LanControlApi.Fail(ex.Message)).ConfigureAwait(false);
        }
    }

    private async Task DispatchApiAsync(HttpListenerContext context, string path, CancellationToken token)
    {
        var address = context.Request.RemoteEndPoint?.Address;
        var response = context.Response;
        var relative = path.Length > "/api/v1".Length ? path["/api/v1".Length..] : "/";
        var method = context.Request.HttpMethod;
        try
        {
            if (AccessFor(context) is not { } level || !LanAccessPolicy.Allows(level, method, relative))
            {
                await WriteAsync(context.Response, 403, LanControlApi.Fail("当前远程权限不允许此操作。")).ConfigureAwait(false);
                return;
            }
            await DispatchAuthorizedAsync(context, path, relative, method, token).ConfigureAwait(false);
        }
        finally
        {
            Activity.Record(address, method, relative, response.StatusCode);
        }
    }

    private async Task DispatchAuthorizedAsync(HttpListenerContext context, string path, string relative, string method, CancellationToken token)
    {
        var settings = _settings();
        var query = context.Request.QueryString;
        var bodyText = "";
        if (method is "POST" or "PUT" or "PATCH")
        {
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            bodyText = await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        try
        {
            // A permission or key change while the request body arrived takes effect before dispatch.
            if (AccessFor(context) is not { } access || !LanAccessPolicy.Allows(access, method, relative))
            {
                await WriteAsync(context.Response, 403, LanControlApi.Fail("当前远程权限不允许此操作。")).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/")
            {
                await WriteAsync(context.Response, 200, LanControlApi.Ok(new
                {
                    name = "luma", control = access != LanAccess.View, access, preview = CanPreview(context), settings.Theme,
                    resolvedLanguage = UiLanguages.ResolveEffective(settings.UiLanguage)
                })).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/events")
            {
                var read = SessionCommand;
                if (read is null)
                {
                    await WriteAsync(context.Response, 503, LanControlApi.Fail("当前会话不可用。")).ConfigureAwait(false);
                    return;
                }
                var getSession = JsonSerializer.SerializeToElement(new { path = "/api/v1/session", method = "GET", body = new { } });
                var preview = CanPreview(context);
                await _feed.WriteAsync(context.Response, access, () => AccessFor(context) == access && CanPreview(context) == preview,
                    () => read(getSession), token).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/activity")
            {
                await WriteAsync(context.Response, 200, LanControlApi.Ok(Activity.Recent())).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/jobs")
            {
                // Summary rows identify files by name only. The single-job route keeps its original contract.
                var jobs = Jobs.Active().Concat(Jobs.Recent()).DistinctBy(job => job.Id).Select(job => new
                {
                    job.Id, job.Kind, job.Status, job.FileName, job.Progress, job.RemainingSeconds,
                    canRetry = CanRetryJob(job, settings.SaveFolder)
                });
                await WriteAsync(context.Response, 200, LanControlApi.Ok(jobs)).ConfigureAwait(false);
                return;
            }

            if (SessionCommand is not null && (method, relative) is ("GET", "/session") or ("PUT", "/target")
                or ("POST", "/session/start" or "/session/pause" or "/session/stop"))
            {
                var json = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var payload = JsonSerializer.SerializeToElement(new { path, method, body = json });
                var result = await SessionCommand(payload).ConfigureAwait(false);
                if (relative == "/session") result = LanAccessPolicy.SessionForClient(result, AccessFor(context) ?? LanAccess.View);
                var status = result.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False ? 400 : 200;
                await WriteAsync(context.Response, status, result.GetRawText()).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/preview")
            {
                await PreviewAsync(context).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && relative == "/screenshot")
            {
                var windowIndexText = query["windowIndex"];
                if (!string.IsNullOrEmpty(windowIndexText))
                {
                    if (CaptureWindowStill is null || !int.TryParse(windowIndexText, out var windowIndex))
                    {
                        await WriteAsync(context.Response, 400, LanControlApi.Fail("没有可截取的窗口。")).ConfigureAwait(false);
                        return;
                    }

                    var windowShot = CaptureWindowStill(windowIndex);
                    if (windowShot is null)
                    {
                        await WriteAsync(context.Response, 400, LanControlApi.Fail("没有可截取的窗口。")).ConfigureAwait(false);
                        return;
                    }

                    await WriteAsync(context.Response, 200, LanControlApi.Ok(windowShot)).ConfigureAwait(false);
                    return;
                }

                if (CaptureWebStill is null)
                {
                    await WriteAsync(context.Response, 400, LanControlApi.Fail("没有可截取的显示器。")).ConfigureAwait(false);
                    return;
                }

                var shot = CaptureWebStill();
                await WriteAsync(context.Response, 200, LanControlApi.Ok(shot)).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && relative == "/screenshot/ocr")
            {
                var png = ScreenshotPng(bodyText);
                if (png.Length == 0)
                {
                    await WriteAsync(context.Response, 400, LanControlApi.Fail("空图片。")).ConfigureAwait(false);
                    return;
                }

                string? text = null;
                if (RecognizeWebStill is not null)
                {
                    text = await RecognizeWebStill(png).ConfigureAwait(false);
                }

                await WriteAsync(context.Response, 200, LanControlApi.Ok(new { text })).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && (relative.StartsWith("/targets", StringComparison.Ordinal)))
            {
                var kind = relative.StartsWith("/targets/", StringComparison.Ordinal)
                    ? relative["/targets/".Length..]
                    : query["kind"] ?? "displays";
                var listed = ListTargets?.Invoke(kind) ?? Array.Empty<object>();
                await WriteAsync(context.Response, 200, LanControlApi.Ok(LanControlApi.Targets(listed))).ConfigureAwait(false);
                return;
            }

            if (relative == "/settings" && method == "GET")
            {
                await WriteAsync(context.Response, 200, LanControlApi.Ok(LanControlApi.SettingsForClient(settings))).ConfigureAwait(false);
                return;
            }

            if ((relative == "/settings" && method is "PATCH" or "POST") || (relative == "/settings/reset" && method == "POST"))
            {
                // A second patch must merge into the settings accepted by the first desktop callback.
                await _settingsWrites.WaitAsync(token).ConfigureAwait(false);
                string result;
                try
                {
                    if (AccessFor(context) != LanAccess.Manage)
                    {
                        await WriteAsync(context.Response, 403, LanControlApi.Fail("当前远程权限不允许此操作。")).ConfigureAwait(false);
                        return;
                    }
                    var current = _settings();
                    var updated = relative == "/settings/reset"
                        ? LanControlApi.Reset(current)
                        : LanControlApi.ApplySettings(current, JsonSerializer.Deserialize<JsonElement>(
                            string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText));
                    if (ApplyDesktopSettings is { } apply)
                        await apply(updated).ConfigureAwait(false);
                    else
                    {
                        _store.Save(updated);
                        CopySettings(updated, current);
                    }
                    SettingsChanged?.Invoke();
                    result = LanControlApi.Ok(LanControlApi.SettingsForClient(_settings()));
                }
                finally { _settingsWrites.Release(); }
                await WriteAsync(context.Response, 200, result).ConfigureAwait(false);
                return;
            }

            if (relative == "/library" && method == "GET")
            {
                var items = LanControlApi.LibraryList(settings.SaveFolder, query, access == LanAccess.Manage ? null : IsRecordingSource);
                await WriteAsync(context.Response, 200, LanControlApi.Ok(items)).ConfigureAwait(false);
                return;
            }

            if (relative.StartsWith("/library/", StringComparison.Ordinal))
            {
                await DispatchLibraryAsync(context, settings.SaveFolder, relative["/library/".Length..], method, query["confirm"], bodyText).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && relative.StartsWith("/jobs/", StringComparison.Ordinal)
                && relative.EndsWith("/retry", StringComparison.Ordinal) && relative.Length > "/jobs//retry".Length)
            {
                var id = relative["/jobs/".Length..^"/retry".Length];
                var previous = Jobs.Find(id);
                if (previous is null)
                {
                    await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个作业。")).ConfigureAwait(false);
                    return;
                }
                if (!CanRetryJob(previous, settings.SaveFolder) || !File.Exists(previous.SourcePath))
                    throw new InvalidOperationException("该任务无法重试。");
                if (IsRecordingSource?.Invoke(previous.SourcePath!) == true) throw new MediaFileBusyException();
                var next = Jobs.Retry(id, remoteOnly: true);
                await WriteAsync(context.Response, 200, LanControlApi.Ok(new { jobId = next.Id })).ConfigureAwait(false);
                return;
            }

            if (method is "GET" or "DELETE" && relative.StartsWith("/jobs/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(relative["/jobs/".Length..]);
                if (method == "DELETE") Jobs.Cancel(id);
                var job = Jobs.Find(id);
                if (job is not null) job = job with { CanRetry = CanRetryJob(job, settings.SaveFolder) };
                await WriteAsync(context.Response, job is null ? 404 : 200, job is null ? LanControlApi.Fail("未找到这个作业。") : LanControlApi.Ok(job)).ConfigureAwait(false);
                return;
            }

            await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个接口。")).ConfigureAwait(false);
        }
        catch (MediaQueueFullException ex)
        {
            await WriteAsync(context.Response, 429, LanControlApi.Fail(ex.Message)).ConfigureAwait(false);
        }
        catch (MediaFileBusyException ex)
        {
            await WriteAsync(context.Response, 409, LanControlApi.Fail(ex.Message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteAsync(context.Response, 400, LanControlApi.Fail(ex.Message)).ConfigureAwait(false);
        }
    }

    private bool IsFileBusy(string path) => Jobs.IsBusy(path) || IsRecordingSource?.Invoke(path) == true;

    private static bool CanRetryJob(MediaJobView job, string folder) =>
        job is { CanRetry: true, Remote: true, ReplacesSource: false, SourcePath: not null }
        && !string.IsNullOrWhiteSpace(folder)
        && string.Equals(Path.GetDirectoryName(job.SourcePath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            StringComparison.OrdinalIgnoreCase);

    private async Task DispatchLibraryAsync(HttpListenerContext context, string folder, string rest, string method, string? confirm, string bodyText)
    {
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个文件。")).ConfigureAwait(false);
            return;
        }

        var id = Uri.UnescapeDataString(parts[0]);
        if (parts.Length == 1 && method == "GET")
        {
            var item = LanControlApi.Find(folder, id);
            if (item is null || (AccessFor(context) != LanAccess.Manage && IsRecordingSource?.Invoke(item.Path) == true))
                await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个文件。")).ConfigureAwait(false);
            else
                await WriteAsync(context.Response, 200, LanControlApi.Ok(LanControlApi.LibraryDto(item))).ConfigureAwait(false);
            return;
        }

        if (parts.Length == 1 && method == "PATCH")
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
            var name = doc.RootElement.TryGetProperty("name", out var value) ? value.GetString() : null;
            await WriteAsync(context.Response, 200, LanControlApi.Ok(LanControlApi.Rename(folder, id, name ?? "", IsFileBusy))).ConfigureAwait(false);
            return;
        }

        if (parts.Length == 1 && method == "DELETE")
        {
            LanControlApi.Delete(folder, id, string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase), IsFileBusy);
            await WriteAsync(context.Response, 200, LanControlApi.Ok(new { deleted = id })).ConfigureAwait(false);
            return;
        }

        if (parts.Length == 2 && method == "POST")
        {
            var item = LanControlApi.Find(folder, id) ?? throw new InvalidOperationException("未找到这个文件。");
            if (item.Missing || !File.Exists(item.Path))
            {
                throw new InvalidOperationException("文件已删除。");
            }

            if (IsRecordingSource?.Invoke(item.Path) == true) throw new MediaFileBusyException();
            var kind = parts[1].ToLowerInvariant();
            var request = new MediaJobRequest(kind, [item.Path], Remote: true);
            if (kind == "trim")
            {
                using var json = JsonDocument.Parse(bodyText);
                var start = json.RootElement.TryGetProperty("startSeconds", out var s) ? s.GetDouble() : 0;
                var end = json.RootElement.TryGetProperty("endSeconds", out var e) ? e.GetDouble() : 0;
                if (start < 0 || end <= start) throw new ArgumentException("剪辑时间范围无效。");
                request = request with { Start = TimeSpan.FromSeconds(start), End = TimeSpan.FromSeconds(end) };
            }
            var jobId = Jobs.Enqueue(request).Id;
            await WriteAsync(context.Response, 200, LanControlApi.Ok(new { jobId })).ConfigureAwait(false);
            return;
        }

        await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个接口。")).ConfigureAwait(false);
    }

    private async Task WriteLibraryFileAsync(HttpListenerContext context, string path)
    {
        var poster = path.StartsWith("/poster/", StringComparison.Ordinal);
        var id = Uri.UnescapeDataString(path[(poster ? "/poster/" : "/media/").Length..]);
        var item = LanControlApi.FindMedia(_settings().SaveFolder, id);
        if (poster && item is { PosterPath: null } && File.Exists(LibraryPaths.PosterFor(item.Path)))
            item = LanControlApi.Find(_settings().SaveFolder, id);
        if (item is null || (AccessFor(context) != LanAccess.Manage && IsRecordingSource?.Invoke(item.Path) == true))
        {
            await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个文件。")).ConfigureAwait(false);
            return;
        }

        var file = poster ? item.PosterPath : item.Path;
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个文件。")).ConfigureAwait(false);
            return;
        }

        if (poster)
        {
            var info = new FileInfo(file);
            var etag = $"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"";
            await WriteRevalidatedAsync(context, await File.ReadAllBytesAsync(file).ConfigureAwait(false), "image/jpeg", etag).ConfigureAwait(false);
            return;
        }

        await WriteMediaAsync(context, file, ContentTypeFor(file)).ConfigureAwait(false);
    }

    private async Task WriteMediaAsync(HttpListenerContext context, string file, string contentType)
    {
        var response = context.Response;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        var size = stream.Length;
        var range = ByteRange.Parse(context.Request.Headers["Range"], size);
        response.Headers["Accept-Ranges"] = "bytes";

        if (range.Kind == ByteRangeKind.Unsatisfiable)
        {
            response.StatusCode = 416;
            response.Headers["Content-Range"] = $"bytes */{size}";
            response.ContentLength64 = 0;
            response.Close();
            return;
        }

        response.ContentType = contentType;
        if (range.Kind == ByteRangeKind.Partial)
        {
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {range.Start}-{range.End}/{size}";
        }
        else
        {
            response.StatusCode = 200;
        }

        var length = size == 0 ? 0 : range.Length;
        response.ContentLength64 = length;
        if (context.Request.HttpMethod == "HEAD" || length == 0)
        {
            response.Close();
            return;
        }

        stream.Position = range.Start;
        var buffer = new byte[1 << 16];
        var left = length;
        try
        {
            while (left > 0)
            {
                if (AccessFor(context) is not { } role || (role != LanAccess.Manage && IsRecordingSource?.Invoke(file) == true))
                {
                    response.Abort();
                    return;
                }
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left))).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                left -= read;
            }

            response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
        {
            // The player cancels requests while seeking.
            response.Abort();
        }
    }

    private static byte[] ScreenshotPng(string bodyText)
    {
        if (string.IsNullOrWhiteSpace(bodyText))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(bodyText);
        if (!doc.RootElement.TryGetProperty("png", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return [];
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? [] : Convert.FromBase64String(text);
    }

    private static string ContentTypeFor(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.ToLowerInvariant() switch
        {
            ".m4a" or ".aac" => "audio/mp4",
            ".mp3" => "audio/mpeg",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "video/mp4"
        };
    }

    private static void CopySettings(AppSettings source, AppSettings target)
    {
        var json = JsonSerializer.Serialize(source, LanControlApi.Json);
        var copy = JsonSerializer.Deserialize<AppSettings>(json, LanControlApi.Json) ?? source;
        target.SaveFolder = copy.SaveFolder;
        target.LastMode = copy.LastMode;
        target.MonitorIndex = copy.MonitorIndex;
        target.Quality = copy.Quality;
        target.RecordingFormat = copy.RecordingFormat;
        target.DisplayCapture = copy.DisplayCapture;
        target.Audio = copy.Audio;
        target.Overlay = copy.Overlay;
        target.ScreenAids = copy.ScreenAids;
        target.Hotkeys = copy.Hotkeys;
        target.Automation = copy.Automation;
        target.CloseToTray = copy.CloseToTray;
        target.LaunchToTray = copy.LaunchToTray;
        target.HideTrayIcon = copy.HideTrayIcon;
        target.ShowRecordingBar = copy.ShowRecordingBar;
        target.SilentMode = copy.SilentMode;
        target.Theme = copy.Theme;
        target.UiLanguage = copy.UiLanguage;
        target.Lan = copy.Lan;
    }

    private async Task<bool> TryWriteDocumentAsync(HttpListenerContext context, string path)
    {
        var settings = _settings();
        var dark = settings.Theme != AppThemeMode.Light;
        var locale = UiLanguages.ResolveEffective(settings.UiLanguage);
        if (path is "/legal/privacy" or "/legal/terms")
        {
            var document = path.EndsWith("terms", StringComparison.Ordinal) ? LegalDocuments.Terms : LegalDocuments.Privacy;
            var html = LegalDocuments.ApplyTheme(LegalDocuments.ReadHtml(document, locale), dark);
            await WriteHtml(context.Response, html).ConfigureAwait(false);
            return true;
        }

        if (path is "/openapi.json" or "/skill/openapi.json")
        {
            var lang = context.Request.QueryString["lang"];
            await WriteAsync(context.Response, 200, OpenApiDocument.Render(string.IsNullOrWhiteSpace(lang) ? locale : lang)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/docs")
        {
            await WriteHtml(context.Response, OpenApiDocument.DocsHtml(dark, locale)).ConfigureAwait(false);
            return true;
        }

        if (path == "/rapidoc-min.js")
        {
            if (!LanWebAssets.TryGet("rapidoc-min.js", out var type, out var body, out var etag))
            {
                await WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个页面。")).ConfigureAwait(false);
                return true;
            }

            await WriteRevalidatedAsync(context, body, type, etag).ConfigureAwait(false);
            return true;
        }

        if (path == "/skill/reference.md")
        {
            await WriteAsync(context.Response, 200, ControlSkillDocument.ReadReference(), "text/markdown; charset=utf-8").ConfigureAwait(false);
            return true;
        }

        if (path == "/skill")
        {
            await WriteHtml(context.Response, ControlSkillDocument.ToHtml(dark)).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private async Task UnlockAsync(HttpListenerContext context)
    {
        var generation = Interlocked.Read(ref _generation);
        using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
        var key = "";
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0] == "access_key")
            {
                key = Uri.UnescapeDataString(pair[1].Replace("+", " ", StringComparison.Ordinal));
            }
        }

        var token = Login(context.Request, key, generation);
        if (token is null)
        {
            Activity.Record(context.Request.RemoteEndPoint?.Address, "POST", "/unlock", 401);
            await WriteHtml(context.Response, LanWebAssets.UnlockHtml(wrongKey: true, UiLanguages.ResolveEffective(_settings().UiLanguage))).ConfigureAwait(false);
            return;
        }

        if (token.Length == 0)
        {
            await WriteAsync(context.Response, 429, LanControlApi.Fail("Device limit reached.")).ConfigureAwait(false);
            return;
        }
        Activity.Record(context.Request.RemoteEndPoint?.Address, "POST", "/unlock", 302);
        context.Response.StatusCode = 302;
        context.Response.RedirectLocation = "/";
        context.Response.Headers["Set-Cookie"] = $"luma_lan={token}; HttpOnly; Path=/; SameSite=Strict";
        context.Response.Close();
    }

    private Task WriteFaviconAsync(HttpListenerContext context, string path)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", path.TrimStart('/'));
        if (!File.Exists(file))
        {
            return WriteAsync(context.Response, 404, LanControlApi.Fail("未找到这个文件。"));
        }

        var type = path.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/x-icon";
        return WriteBytesAsync(context.Response, 200, File.ReadAllBytes(file), type);
    }

    private static Task WriteHtml(HttpListenerResponse response, string html) =>
        WriteAsync(response, 200, html, "text/html; charset=utf-8");

    private static Task WriteJson(HttpListenerResponse response, object value) =>
        WriteAsync(response, 200, JsonSerializer.Serialize(value), "application/json");

    // "no-cache" makes the browser ask every time; a matching ETag answers with 304 and no body.
    private static async Task WriteRevalidatedAsync(HttpListenerContext context, byte[] bytes, string contentType, string etag)
    {
        if (NotModified(context, etag))
        {
            return;
        }

        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["ETag"] = etag;
        await WriteBytesAsync(context.Response, 200, bytes, contentType).ConfigureAwait(false);
    }

    private static bool NotModified(HttpListenerContext context, string etag)
    {
        var sent = context.Request.Headers["If-None-Match"];
        if (string.IsNullOrEmpty(sent) || !sent.Split(',').Any(tag => tag.Trim() == etag))
        {
            return false;
        }

        context.Response.StatusCode = 304;
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["ETag"] = etag;
        context.Response.ContentLength64 = 0;
        context.Response.Close();
        return true;
    }

    private static async Task WriteBytesAsync(HttpListenerResponse response, int status, byte[] bytes, string contentType)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, string body, string contentType = "application/json")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    public void Dispose()
    {
        Stop();
        Jobs.Dispose();
    }
}
