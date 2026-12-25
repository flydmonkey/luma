using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Session;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class LanServerTests
{
    [Fact]
    public void Default_port_is_12345_and_disabled_server_does_not_start()
    {
        var path = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"), "settings.json");
        var store = new SettingsStore(path);
        var settings = new AppSettings();
        Assert.Equal(12345, settings.Lan.Port);
        settings.Lan.Enabled = false;
        using var server = new LanServer(store, () => settings);
        server.StartForTests();
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.BoundPort);
        Assert.Empty(server.BoundUrls);
    }

    [Fact]
    public void Occupied_port_is_reported_and_not_rebound()
    {
        var port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"), "settings.json");
            var store = new SettingsStore(path);
            var settings = new AppSettings();
            settings.Lan.Enabled = true;
            settings.Lan.Port = port;
            using var server = new LanServer(store, () => settings);
            server.StartForTests();
            Assert.False(server.IsRunning);
            Assert.Contains("占用", server.LastError);
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    [Fact]
    public async Task Taken_lan_address_is_skipped_while_the_rest_keep_listening()
    {
        var port = FreePort();
        var taken = $"http://127.0.0.2:{port}/";
        var blocker = new HttpListener();
        blocker.Prefixes.Add(taken);
        blocker.Start();

        try
        {
            var path = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"), "settings.json");
            var store = new SettingsStore(path);
            var settings = new AppSettings();
            settings.Lan.Enabled = true;
            settings.Lan.Port = port;
            using var server = new LanServer(store, () => settings);
            server.StartForTests(includeSecondLoopback: true);

            Assert.True(server.IsRunning, server.LastError);
            Assert.Contains(taken.TrimEnd('/'), server.SkippedUrls);
            Assert.DoesNotContain(taken.TrimEnd('/'), server.BoundUrls);
            Assert.Equal($"http://127.0.0.1:{port}", Assert.Single(server.BoundUrls));
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            var health = await client.GetAsync($"http://127.0.0.1:{port}/openapi.json");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            blocker.Stop();
            blocker.Close();
        }
    }

    [Fact]
    public void Window_start_without_target_is_rejected()
    {
        var reason = SessionStartRules.Reject(new CaptureTarget { Mode = CaptureMode.Window });
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Null(SessionStartRules.Reject(new CaptureTarget { Mode = CaptureMode.Display }));
    }

    [Fact]
    public async Task Session_start_without_target_returns_error_and_writes_no_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "settings.json");
        var store = new SettingsStore(path);
        var settings = new AppSettings();
        settings.Lan.Enabled = true;
        settings.Lan.Port = FreePort();
        settings.SaveFolder = folder;
        using var server = new LanServer(store, () => settings);
        server.SessionCommand += payload =>
        {
            var route = payload.GetProperty("path").GetString();
            Assert.Equal("/api/v1/session/start", route);
            var reason = SessionStartRules.Reject(new CaptureTarget { Mode = CaptureMode.Game });
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = false, error = reason }));
        };
        server.ListTargets = _ => new[] { new { id = "0", label = "Display 1", previewMissing = true } };
        server.StartForTests(includeSecondLoopback: true);
        Assert.True(server.IsRunning, server.LastError);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var response = await client.PostAsync($"http://127.0.0.1:{settings.Lan.Port}/api/v1/session/start", new StringContent("{}", Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(body.TrimStart().StartsWith("{"), body);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.mp4"));

        var targets = await client.GetStringAsync($"http://127.0.0.1:{settings.Lan.Port}/api/v1/targets?kind=displays");
        Assert.Contains("Display 1", targets);
        using (var listed = JsonDocument.Parse(targets))
        {
            var first = listed.RootElement.ValueKind == JsonValueKind.Array
                ? listed.RootElement[0]
                : listed.RootElement.EnumerateObject().Select(p => p.Value).First(v => v.ValueKind == JsonValueKind.Array)[0];
            Assert.True(first.GetProperty("previewMissing").GetBoolean());
        }
        Assert.All(server.BoundUrls, url => Assert.True(IPAddress.IsLoopback(IPAddress.Parse(new Uri(url).Host))));
        var secondary = $"http://127.0.0.2:{settings.Lan.Port}";
        Assert.Contains(secondary, server.BoundUrls);
        Assert.Contains("Luma", await client.GetStringAsync(secondary + "/"));
    }

    [Fact]
    public async Task Web_assets_answer_304_when_the_etag_matches()
    {
        var path = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"), "settings.json");
        var store = new SettingsStore(path);
        var settings = new AppSettings();
        settings.Lan.Enabled = true;
        settings.Lan.Port = FreePort();
        settings.Lan.AccessKey = "";
        using var server = new LanServer(store, () => settings);
        server.StartForTests();
        Assert.True(server.IsRunning, server.LastError);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var url = $"http://127.0.0.1:{settings.Lan.Port}/app.js";
        using var first = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag;
        Assert.NotNull(etag);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.IfNoneMatch.Add(etag);
        using var again = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
        Assert.Empty(await again.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Cancelling_a_queued_job_via_http_does_not_cancel_the_running_job()
    {
        var folder = Directory.CreateTempSubdirectory("luma-job-api-");
        try
        {
            var settings = new AppSettings { SaveFolder = folder.FullName, Lan = new() { Enabled = true, Port = FreePort() } };
            using var server = new LanServer(new SettingsStore(Path.Combine(folder.FullName, "settings.json")), () => settings);
            var input = Path.Combine(folder.FullName, "clip.mp4");
            File.WriteAllBytes(input, [1]);
            var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.RunJob = (_, _, _, token, _) => release.Task.WaitAsync(token);
            server.StartForTests();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{settings.Lan.Port}/api/v1/")
            };
            var first = server.Jobs.Enqueue("trim", [input], (token, _) => release.Task.WaitAsync(token));
            using var queued = await client.PostAsync("library/clip/compress", null);
            queued.EnsureSuccessStatusCode();
            using var response = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
            var id = response.RootElement.GetProperty("data").GetProperty("jobId").GetString();
            Assert.Contains("\"queued\"", await client.GetStringAsync($"jobs/{id}"));
            using var busy = await client.DeleteAsync("library/clip?confirm=true");
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            using var cancel = await client.DeleteAsync($"jobs/{id}");
            Assert.Contains("\"cancelled\"", await cancel.Content.ReadAsStringAsync());
            Assert.True(File.Exists(input));
            release.SetResult("output.mp4");
            Assert.Equal("done", (await first.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Media_supports_byte_ranges()
    {
        var folder = Path.Combine(Path.GetTempPath(), "luma-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(folder, "clip.mp4"), bytes);
        var store = new SettingsStore(Path.Combine(folder, "settings.json"));
        var settings = new AppSettings();
        settings.Lan.Enabled = true;
        settings.Lan.Port = FreePort();
        settings.SaveFolder = folder;
        using var server = new LanServer(store, () => settings);
        server.StartForTests();
        Assert.True(server.IsRunning, server.LastError);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var url = $"http://127.0.0.1:{settings.Lan.Port}/media/clip";

        using var whole = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal("bytes", string.Join("", whole.Headers.AcceptRanges));
        Assert.Equal(bytes, await whole.Content.ReadAsByteArrayAsync());

        using var partRequest = new HttpRequestMessage(HttpMethod.Get, url);
        partRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
        using var part = await client.SendAsync(partRequest);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 100-199/1000", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal(bytes[100..200], await part.Content.ReadAsByteArrayAsync());

        using var pastEnd = new HttpRequestMessage(HttpMethod.Get, url);
        pastEnd.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(5000, null);
        using var refused = await client.SendAsync(pastEnd);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, refused.StatusCode);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
