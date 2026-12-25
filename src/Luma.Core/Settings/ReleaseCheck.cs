using System.Text.Json;

namespace Luma.Core.Settings;

public static class ReleaseCheck
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 * 1024 };
    public static readonly Uri Releases = new("https://github.com/flydmonkey/luma/releases/latest");

    public static bool Due(AppSettings settings, DateTimeOffset now) =>
        settings.CheckForUpdates && (settings.LastUpdateCheck > now || now - settings.LastUpdateCheck >= TimeSpan.FromDays(1));

    public static async Task<Version> LatestAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/flydmonkey/luma/releases/latest");
        request.Headers.UserAgent.ParseAdd("Luma-Windows");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ReadLatest(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    internal static Version ReadLatest(string data)
    {
        using var doc = JsonDocument.Parse(data);
        var json = doc.RootElement;
        if (json.GetProperty("draft").GetBoolean() || json.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException();
        var tag = json.GetProperty("tag_name").GetString();
        if (tag is not { Length: > 1 } || tag[0] != 'v' || !Version.TryParse(tag[1..], out var version)
            || version.Build < 0 || version.Revision != -1 || tag != "v" + version)
            throw new InvalidDataException();
        return version;
    }
}
