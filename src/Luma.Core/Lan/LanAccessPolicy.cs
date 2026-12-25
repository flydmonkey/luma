using System.Text.Json;
using Luma.Core.Settings;

namespace Luma.Core.Lan;

internal static class LanAccessPolicy
{
    public static LanAccess Effective(LanAccess access) => Enum.IsDefined(access) ? access : LanAccess.View;

    // Match the verb and path together. In particular a GET must never dispatch a session mutation.
    public static bool Allows(LanAccess access, string method, string path) => (method, path) switch
    {
        ("GET", "/" or "/session" or "/events" or "/library") => true,
        ("GET", _) when path.StartsWith("/library/", StringComparison.Ordinal)
            && !path.AsSpan("/library/".Length).Contains('/') => true,
        ("POST", "/session/start" or "/session/pause" or "/session/stop") => access is LanAccess.Control or LanAccess.Manage,
        _ => access == LanAccess.Manage
    };

    public static JsonElement SessionForClient(JsonElement response, LanAccess access)
    {
        if (access == LanAccess.Manage || !response.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("session", out var session))
            return response;

        // Keep the mode for the status display. Window identifiers and titles are private to management.
        var mode = data.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
            && target.TryGetProperty("mode", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        return JsonSerializer.SerializeToElement(new { ok = true, data = new { session, target = new { mode } }, error = (string?)null });
    }
}
