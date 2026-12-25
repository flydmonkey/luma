using System.Net;

namespace Luma.Core.Lan;

public sealed record LanActivity(DateTimeOffset At, string Client, string Action, int Status);

/// <summary>Recent remote operations only. Never retain arbitrary URLs, bodies, keys or file names.</summary>
public sealed class LanActivityLog
{
    private readonly Queue<LanActivity> _entries = new();

    public IReadOnlyList<LanActivity> Recent()
    {
        lock (_entries) return _entries.Reverse().ToArray();
    }

    public void Clear()
    {
        lock (_entries) _entries.Clear();
    }

    internal void Record(IPAddress? client, string method, string path, int status)
    {
        var action = (method, path) switch
        {
            ("POST", "/unlock") => "POST /unlock",
            ("GET", "/screenshot") => "GET /screenshot",
            ("POST", "/screenshot/ocr") => "POST /screenshot/ocr",
            ("POST", "/session/start" or "/session/pause" or "/session/stop" or "/settings/reset") => method + " " + path,
            ("PUT", "/target") => "PUT /target",
            ("POST" or "PATCH", "/settings") => method + " /settings",
            ("DELETE", _) when path.StartsWith("/jobs/") => "DELETE /jobs/{id}",
            ("POST", _) when path.StartsWith("/jobs/") && path.EndsWith("/retry") => "POST /jobs/{id}/retry",
            ("PATCH" or "DELETE", _) when path.StartsWith("/library/") => method + " /library/{id}",
            ("POST", _) when path.StartsWith("/library/") => path.Split('/').Last() switch
            {
                "trim" => "POST /library/{id}/trim",
                "compress" => "POST /library/{id}/compress",
                "repair" => "POST /library/{id}/repair",
                _ => "POST /library/{id}"
            },
            _ when status is 401 or 403 => "ACCESS",
            _ => null
        };
        if (action is null) return;
        lock (_entries)
        {
            _entries.Enqueue(new(DateTimeOffset.UtcNow, client?.ToString() ?? "", action, status));
            if (_entries.Count > 100) _entries.Dequeue();
        }
    }
}
