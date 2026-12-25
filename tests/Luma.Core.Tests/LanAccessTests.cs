using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Library;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class LanAccessTests
{
    [Theory]
    [InlineData(LanAccess.View, false, false)]
    [InlineData(LanAccess.Control, true, false)]
    [InlineData(LanAccess.Manage, true, true)]
    [InlineData((LanAccess)9, false, false)]
    public void Access_tiers_allow_only_expected_operations(LanAccess access, bool control, bool manage)
    {
        access = LanAccessPolicy.Effective(access);
        Assert.True(LanAccessPolicy.Allows(access, "GET", "/events"));
        Assert.True(LanAccessPolicy.Allows(access, "GET", "/session"));
        Assert.True(LanAccessPolicy.Allows(access, "GET", "/library"));
        Assert.True(LanAccessPolicy.Allows(access, "GET", "/library/id"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "POST", "/jobs/id/retry"));
        Assert.Equal(control, LanAccessPolicy.Allows(access, "POST", "/session/start"));
        Assert.Equal(control, LanAccessPolicy.Allows(access, "POST", "/session/stop"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "PUT", "/target"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "GET", "/targets/windows"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "POST", "/settings/reset"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "DELETE", "/jobs/id"));
        Assert.Equal(manage, LanAccessPolicy.Allows(access, "POST", "/library/id/repair"));
    }

    [Fact]
    public void Activity_is_bounded_and_never_retains_arbitrary_request_text()
    {
        var log = new LanActivityLog();
        for (var i = 0; i < 130; i++)
            log.Record(IPAddress.Loopback, "POST", "/library/private-video/repair", 200);
        log.Record(IPAddress.Loopback, "DELETE", "/jobs/private-id", 401);
        log.Record(IPAddress.Loopback, "private-verb", "/private-path", 403);
        var items = log.Recent();
        Assert.Equal(100, items.Count);
        Assert.Equal(403, items[0].Status);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(items));
        log.Clear();
        Assert.Empty(log.Recent());
    }

    [Fact]
    public async Task Runtime_changes_gate_actions_and_keep_window_titles_private()
    {
        using var host = new Host();
        var client = host.Client;
        host.Settings.Lan.Access = LanAccess.View;
        var probe = await client.GetFromJsonAsync<JsonElement>("/api/v1");
        Assert.False(probe.GetProperty("data").GetProperty("control").GetBoolean());
        Assert.DoesNotContain("private-title", await client.GetStringAsync("/api/v1/session"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/session/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/screenshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/v1/jobs/id")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/activity")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/library")).StatusCode);
        host.Settings.Lan.Access = LanAccess.Control;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/v1/session/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync("/api/v1/target", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/targets/windows")).StatusCode);
        host.Settings.Lan.Access = LanAccess.Manage;
        Assert.Contains("private-title", await client.GetStringAsync("/api/v1/session"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/session/start")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/settings")).StatusCode);
        var activity = await client.GetFromJsonAsync<JsonElement>("/api/v1/activity");
        Assert.Contains(activity.GetProperty("data").EnumerateArray(), row =>
            row.GetProperty("action").GetString() == "POST /session/start" && row.GetProperty("status").GetInt32() == 200);
    }

    [Fact]
    public async Task Limited_clients_only_receive_saved_media()
    {
        using var host = new Host();
        var folder = host.Settings.SaveFolder;
        File.WriteAllText(Path.Combine(folder, "live.mp4"), "writing");
        File.WriteAllText(Path.Combine(folder, "saved.mp4"), "saved");
        host.Server.IsRecordingSource = path => Path.GetFileName(path) == "live.mp4";
        host.Settings.Lan.Access = LanAccess.View;
        var library = await host.Client.GetStringAsync("/api/v1/library");
        Assert.DoesNotContain("live", library);
        Assert.Contains("saved", library);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/media/live")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/v1/library/live")).StatusCode);
        Assert.DoesNotContain("live", await host.Client.GetStringAsync("/api/v1/library?page=1"));
        Assert.Equal("saved", await host.Client.GetStringAsync("/media/saved"));
    }

    [Fact]
    public async Task Library_pages_filter_before_paging_and_a_direct_preview_does_not_depend_on_the_page()
    {
        using var host = new Host();
        var folder = host.Settings.SaveFolder;
        foreach (var name in new[] { "clip-a.mp4", "clip-b.mp4", "clip-c.mkv", "other.m4a" })
            File.WriteAllText(Path.Combine(folder, name), name == "clip-c.mkv" ? "large-file" : "s");
        host.Settings.Lan.Access = LanAccess.View;
        var client = host.Client;
        var legacy = await client.GetFromJsonAsync<JsonElement>("/api/v1/library");
        Assert.Equal(4, legacy.GetProperty("data").GetArrayLength());
        var page = (await client.GetFromJsonAsync<JsonElement>(
            "/api/v1/library?search=CLIP&sort=name&page=2&pageSize=2")).GetProperty("data");
        Assert.Equal(2, page.GetProperty("page").GetInt32());
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        Assert.Equal("clip-c", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        var largest = await client.GetFromJsonAsync<JsonElement>("/api/v1/library?sort=largest&pageSize=1");
        Assert.Equal("clip-c", largest.GetProperty("data").GetProperty("items")[0].GetProperty("name").GetString());
        var empty = await client.GetFromJsonAsync<JsonElement>("/api/v1/library?since=2999-12-31&page=9");
        Assert.Equal(0, empty.GetProperty("data").GetProperty("total").GetInt32());
        Assert.Equal(1, empty.GetProperty("data").GetProperty("page").GetInt32());
        var id = LibraryCatalog.IdFor(Path.Combine(folder, "other.m4a"));
        var direct = await client.GetFromJsonAsync<JsonElement>("/api/v1/library/" + id);
        Assert.True(direct.GetProperty("data").GetProperty("isAudio").GetBoolean());
        Assert.DoesNotContain(folder, direct.GetRawText());
        foreach (var query in new[] { "page=-1", "pageSize=0", "pageSize=101", "sort=invalid", "since=not-a-date" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/library?" + query)).StatusCode);
    }

    [Fact]
    public async Task Replacing_a_video_invalidates_the_cached_poster_immediately()
    {
        using var host = new Host();
        var path = Path.Combine(host.Settings.SaveFolder, "clip.mp4");
        File.WriteAllText(path, "first");
        LibraryFileInfo.Remember(path, TimeSpan.FromSeconds(2));
        File.WriteAllText(LibraryPaths.PreparePoster(path), "original");
        Assert.Equal("original", await host.Client.GetStringAsync("/poster/clip"));
        File.WriteAllText(path, "new content");
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/poster/clip")).StatusCode);
    }

    [Fact]
    public async Task Partial_hotkey_updates_keep_the_enable_switch_and_each_unspecified_binding()
    {
        using var host = new Host();
        var before = new HotkeySettings
        {
            Enabled = false, Start = "Ctrl+F1", Pause = "Ctrl+F2", Stop = "Ctrl+F3", Screenshot = "Ctrl+F4"
        };
        host.Settings.Hotkeys = before with { };
        using var patch = await host.Client.PatchAsJsonAsync("/api/v1/settings", new { hotkeys = new { screenshot = "Ctrl+F9" } });
        patch.EnsureSuccessStatusCode();
        Assert.Equal(before with { Screenshot = "Ctrl+F9" }, host.Settings.Hotkeys);
        using var post = await host.Client.PostAsJsonAsync("/api/v1/settings", new { hotkeys = new { start = "Ctrl+F8" } });
        post.EnsureSuccessStatusCode();
        Assert.Equal(before with { Start = "Ctrl+F8", Screenshot = "Ctrl+F9" }, host.Settings.Hotkeys);
        using var toggle = await host.Client.PatchAsJsonAsync("/api/v1/settings", new { hotkeys = new { enabled = true } });
        toggle.EnsureSuccessStatusCode();
        Assert.Equal(before with { Enabled = true, Start = "Ctrl+F8", Screenshot = "Ctrl+F9" }, host.Settings.Hotkeys);
    }

    [Fact]
    public async Task A_shortcut_update_waiting_for_desktop_validation_preserves_the_previous_change()
    {
        using var host = new Host();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        host.Server.ApplyDesktopSettings = async updated =>
        {
            if (entered.TrySetResult()) await release.Task.WaitAsync(timeout.Token);
            host.Settings = updated;
        };
        var first = host.Client.PatchAsJsonAsync("/api/v1/settings", new { hotkeys = new { start = "Ctrl+F5" } }, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var second = host.Client.PatchAsJsonAsync("/api/v1/settings", new { hotkeys = new { stop = "Ctrl+F6" } }, timeout.Token);
        release.SetResult();
        using var accepted = await first;
        using var next = await second;
        accepted.EnsureSuccessStatusCode();
        next.EnsureSuccessStatusCode();
        Assert.Equal("Ctrl+F5", host.Settings.Hotkeys.Start);
        Assert.Equal("Ctrl+F6", host.Settings.Hotkeys.Stop);
    }

    [Fact]
    public async Task Settings_apply_rejection_preserves_the_original_and_only_an_accepted_update_notifies()
    {
        using var host = new Host();
        host.Settings.Hotkeys.Start = "Ctrl+Shift+F8";
        var changed = 0;
        host.Server.SettingsChanged += () => changed++;
        host.Server.ApplyDesktopSettings = _ => Task.FromException(new InvalidOperationException("shortcut unavailable"));
        var update = new { hotkeys = new { start = "Ctrl+Shift+F9" } };
        using var patch = await host.Client.PatchAsJsonAsync("/api/v1/settings", update);
        Assert.Equal(HttpStatusCode.BadRequest, patch.StatusCode);
        Assert.Contains("shortcut unavailable", await patch.Content.ReadAsStringAsync());
        using var reset = await host.Client.PostAsync("/api/v1/settings/reset", null);
        Assert.Equal(HttpStatusCode.BadRequest, reset.StatusCode);
        Assert.Equal("Ctrl+Shift+F8", host.Settings.Hotkeys.Start);
        Assert.False(File.Exists(Path.Combine(host.Settings.SaveFolder, "settings.json")));
        Assert.Equal(0, changed);

        host.Server.ApplyDesktopSettings = accepted =>
        {
            host.Settings = accepted;
            return Task.CompletedTask;
        };
        using var post = await host.Client.PostAsJsonAsync("/api/v1/settings", update);
        post.EnsureSuccessStatusCode();
        var body = await post.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Ctrl+Shift+F9", body.GetProperty("data").GetProperty("hotkeys").GetProperty("start").GetString());
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Only_manage_can_retry_a_remote_job_in_the_current_folder_with_its_original_parameters()
    {
        using var host = new Host();
        var folder = host.Settings.SaveFolder;
        var path = Path.Combine(folder, "clip.mp4");
        File.WriteAllText(path, "test");
        host.Server.Jobs.Executor = (_, _, _) => Task.FromException<string>(new InvalidOperationException("test failure"));
        using var response = await host.Client.PostAsJsonAsync("/api/v1/library/clip/trim",
            new { startSeconds = 1.25, endSeconds = 3.5 });
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("jobId").GetString()!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (host.Server.Jobs.Find(id)?.Status != "error") await Task.Delay(10, timeout.Token);
        var url = "/api/v1/jobs/" + id + "/retry";
        Assert.Contains("\"canRetry\":true", await host.Client.GetStringAsync("/api/v1/jobs"));
        var local = host.Server.Jobs.Enqueue(new MediaJobRequest("repair", [path]));
        await local.Completion.WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync("/api/v1/jobs/" + local.Id + "/retry", null)).StatusCode);
        host.Settings.Lan.Access = LanAccess.Control;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.PostAsync(url, null)).StatusCode);
        host.Settings.Lan.Access = LanAccess.Manage;
        host.Settings.SaveFolder = Path.Combine(folder, "other");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync(url, null)).StatusCode);
        host.Settings.SaveFolder = folder;
        host.Server.IsRecordingSource = p => p == path;
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsync(url, null)).StatusCode);
        host.Server.IsRecordingSource = null;
        var captured = new TaskCompletionSource<MediaJobRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Server.Jobs.Executor = (request, _, _) =>
        {
            captured.SetResult(request);
            return Task.FromResult("clip-trim.mp4");
        };
        using var retry = await host.Client.PostAsync(url, null);
        retry.EnsureSuccessStatusCode();
        var next = (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("jobId").GetString();
        Assert.NotEqual(id, next);
        var request = await captured.Task.WaitAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromSeconds(1.25), request.Start);
        Assert.Equal(TimeSpan.FromSeconds(3.5), request.End);
        Assert.False(request.Replace);
        Assert.True(request.Remote);
        Assert.Equal(path, Assert.Single(request.Sources));
        await host.Server.Jobs.DrainAsync().WaitAsync(timeout.Token);
        Assert.Contains("POST /jobs/{id}/retry", await host.Client.GetStringAsync("/api/v1/activity"));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ja")]
    [InlineData("ko")]
    public void Localized_api_describes_roles_events_and_recording_warnings(string locale)
    {
        using var spec = JsonDocument.Parse(OpenApiDocument.Render(locale));
        var paths = spec.RootElement.GetProperty("paths");
        foreach (var name in new[] { "events", "jobs", "activity", "preview" })
        {
            var route = paths.GetProperty("/api/v1/" + name).GetProperty("get");
            Assert.False(string.IsNullOrWhiteSpace(route.GetProperty("summary").GetString()));
            Assert.True(route.GetProperty("responses").TryGetProperty("200", out _));
        }
        var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(paths.GetProperty("/api/v1/library/{id}").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/v1/jobs/{jobId}/retry").TryGetProperty("post", out _));
        Assert.True(schemas.GetProperty("LastSaved").GetProperty("properties").TryGetProperty("verified", out _));
        Assert.True(schemas.GetProperty("SessionSnapshot").GetProperty("properties").TryGetProperty("saveState", out _));
        Assert.True(schemas.GetProperty("JobSummary").GetProperty("properties").TryGetProperty("canRetry", out _));
        Assert.Equal(3, schemas.GetProperty("LanAccess").GetProperty("enum").GetArrayLength());
        foreach (var field in new[] { "blackScreen", "sustainedFrameDrops", "audioSilent" })
        {
            Assert.Equal("boolean", schemas.GetProperty("SessionSnapshot").GetProperty("properties")
                .GetProperty(field).GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task Session_stream_pushes_changes_and_closes_when_access_changes()
    {
        using var host = new Host();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var response = await host.Client.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: session", await reader.ReadLineAsync(timeout.Token));
        Assert.Contains("idle", await reader.ReadLineAsync(timeout.Token));
        Assert.Empty((await reader.ReadLineAsync(timeout.Token))!);
        host.State = "recording";
        Assert.Equal("event: session", await reader.ReadLineAsync(timeout.Token));
        Assert.Contains("recording", await reader.ReadLineAsync(timeout.Token));
        Assert.Empty((await reader.ReadLineAsync(timeout.Token))!);
        host.Settings.Lan.Access = LanAccess.View;
        Assert.Equal("event: access", await reader.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task Revoking_a_browser_closes_its_status_stream_and_denies_media()
    {
        using var host = new Host();
        host.Settings.Lan.AccessKey = "test";
        File.WriteAllText(Path.Combine(host.Settings.SaveFolder, "clip.mp4"), "saved");
        using var login = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_key"] = "test" });
        using var result = await host.Client.PostAsync("/unlock", login);
        Assert.Equal("saved", await host.Client.GetStringAsync("/media/clip"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var response = await host.Client.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("event: session", await reader.ReadLineAsync(timeout.Token));
        Assert.Contains("idle", await reader.ReadLineAsync(timeout.Token));
        Assert.Empty((await reader.ReadLineAsync(timeout.Token))!);
        Assert.True(host.Server.SetDeviceAccess(Assert.Single(host.Server.Devices()).Id, null));
        Assert.Equal("event: access", await reader.ReadLineAsync(timeout.Token));
        Assert.DoesNotContain("event: session", await reader.ReadToEndAsync(timeout.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/media/clip")).StatusCode);
    }

    [Fact]
    public async Task Active_jobs_are_listed_without_directories_and_can_be_cancelled()
    {
        using var host = new Host();
        var ticket = host.Server.Jobs.Enqueue("compress", [@"C:\private-folder\clip.mp4"], async (token, _) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "";
        });
        var listing = await host.Client.GetStringAsync("/api/v1/jobs");
        Assert.DoesNotContain("private-folder", listing);
        Assert.Contains("clip.mp4", listing);
        Assert.Contains(ticket.Id, listing);
        var response = await host.Client.DeleteAsync("/api/v1/jobs/" + ticket.Id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("cancelled", (await ticket.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Contains("cancelled", await host.Client.GetStringAsync("/api/v1/jobs"));
    }

    [Fact]
    public async Task Rotating_key_revokes_web_cookies_and_activity_never_exposes_keys()
    {
        using var host = new Host();
        host.Settings.Lan.AccessKey = "first-key";
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/v1/events")).StatusCode);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_key"] = "first-key" });
        using var login = await host.Client.PostAsync("/unlock", form);
        Assert.True(login.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/api/v1/jobs")).StatusCode);
        host.Settings.Lan.AccessKey = "next-key";
        host.Server.RevokeSessions();
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/v1/session")).StatusCode);
        host.Client.DefaultRequestHeaders.Add("X-Record-Key", "next-key");
        var log = await host.Client.GetStringAsync("/api/v1/activity");
        Assert.Contains("/unlock", log);
        Assert.DoesNotContain("first-key", log);
        Assert.DoesNotContain("next-key", log);
    }

    [Fact]
    public async Task Approval_is_per_browser_and_direct_key_does_not_bypass_it()
    {
        using var host = new Host();
        var lan = host.Settings.Lan;
        lan.AccessKey = "test-only";
        lan.RequireApproval = true;
        using var another = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = host.Client.BaseAddress };
        host.Client.DefaultRequestHeaders.Add("X-Record-Key", lan.AccessKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/v1")).StatusCode);
        async Task<LanDevice> Login(HttpClient client)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_key"] = lan.AccessKey });
            var html = await (await client.PostAsync("/unlock", form)).Content.ReadAsStringAsync();
            var device = Assert.Single(host.Server.Devices(), d => html.Contains(d.Code));
            Assert.Null(device.Access);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/library")).StatusCode);
            return device;
        }
        var first = await Login(host.Client);
        Assert.True(host.Server.SetDeviceAccess(first.Id, LanAccess.Manage));
        var second = await Login(another);
        Assert.True(host.Server.SetDeviceAccess(second.Id, LanAccess.View));
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/api/v1/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await another.GetAsync("/api/v1/jobs")).StatusCode);
        Assert.DoesNotContain("private-title", await another.GetStringAsync("/api/v1/session"));
        lan.Access = LanAccess.Control;
        Assert.False(host.Server.SetDeviceAccess(second.Id, LanAccess.Manage));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.GetAsync("/api/v1/jobs")).StatusCode);
        Assert.True(host.Server.SetDeviceAccess(first.Id, null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/v1/session")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await another.GetAsync("/api/v1/session")).StatusCode);
        host.Server.RevokeSessions();
        Assert.Empty(host.Server.Devices());
    }

    [Fact]
    public async Task Preview_is_opt_in_keyed_rate_limited_and_rechecks_permission_before_writing()
    {
        using var host = new Host();
        var lan = host.Settings.Lan;
        const string path = "/api/v1/preview";
        var count = 0;
        host.Server.CapturePreview = () => { count++; return [1, 2, 3]; };
        lan.AllowPreview = true;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.GetAsync(path)).StatusCode);
        lan.AccessKey = "local-test";
        host.Client.DefaultRequestHeaders.Add("X-Record-Key", lan.AccessKey);
        lan.AllowPreview = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.GetAsync(path)).StatusCode);
        lan.AllowPreview = true;
        lan.Access = LanAccess.Control;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.GetAsync(path)).StatusCode);
        lan.Access = LanAccess.Manage;
        Assert.Equal(0, count);
        using var frame = await host.Client.GetAsync(path);
        Assert.Equal("image/jpeg", frame.Content.Headers.ContentType?.MediaType);
        Assert.True(frame.Headers.CacheControl?.NoStore);
        Assert.Equal(new byte[] { 1, 2, 3 }, await frame.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await host.Client.GetAsync(path)).StatusCode);
        Assert.Equal(1, count);
        await Task.Delay(550);
        host.Server.CapturePreview = () => { lan.AllowPreview = false; return [1]; };
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.GetAsync(path)).StatusCode);
    }

    private sealed class Host : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-access-");
        public AppSettings Settings { get; set; }
        public LanServer Server { get; }
        public HttpClient Client { get; }
        public volatile string State = "idle";

        public Host()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            Settings = new AppSettings { SaveFolder = _folder.FullName, Lan = new LanSettings { Enabled = true, Port = port } };
            Server = new LanServer(new SettingsStore(Path.Combine(_folder.FullName, "settings.json")), () => Settings);
            Server.SessionCommand += _ => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                ok = true, data = new { session = new { state = State }, target = new { mode = "window", windowTitle = "private-title" } }
            }));
            Server.StartForTests();
            Assert.True(Server.IsRunning, Server.LastError);
            Client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(Assert.Single(Server.BoundUrls)) };
        }

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
            _folder.Delete(recursive: true);
        }
    }
}
