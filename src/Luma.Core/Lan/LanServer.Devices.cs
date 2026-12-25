using System.Net;
using System.Security.Cryptography;
using Luma.Core.Localization;
using Luma.Core.Settings;

namespace Luma.Core.Lan;

public sealed record LanDevice(Guid Id, string Address, string Browser, DateTimeOffset LastSeen,
    LanAccess? Access, string Code);

public sealed partial class LanServer
{
    private readonly Dictionary<string, LanDevice> _devices = new(StringComparer.Ordinal);
    private readonly object _deviceLock = new();
    private long _generation;
    private readonly SemaphoreSlim _previewGate = new(1);
    private long _lastFrame = -1000;
    public Func<byte[]>? CapturePreview { get; set; }

    private void ExpireDevices()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _devices)
            if (now - value.LastSeen > (value.Access is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(12)))
                _devices.Remove(key);
    }

    public LanDevice[] Devices()
    {
        lock (_deviceLock)
        {
            ExpireDevices();
            return _devices.Values.OrderBy(x => x.Access.HasValue).ThenBy(x => x.Id).ToArray();
        }
    }

    // Management is desktop-only. The ID and pairing code are never bearer credentials.
    public bool SetDeviceAccess(Guid id, LanAccess? grant)
    {
        lock (_deviceLock)
        {
            ExpireDevices();
            var (key, device) = _devices.FirstOrDefault(e => e.Value.Id == id);
            if (device is null) return false;
            if (grant is null) return _devices.Remove(key);
            if (!Enum.IsDefined(grant.Value) || grant.Value > Access) return false;
            _devices[key] = device with { Access = grant, LastSeen = DateTimeOffset.UtcNow };
            return true;
        }
    }

    public void RevokeSessions()
    {
        lock (_deviceLock)
        {
            _generation++;
            _devices.Clear();
        }
    }

    private string? Login(HttpListenerRequest request, string key, long generation)
    {
        lock (_deviceLock)
        {
            var settings = _settings().Lan;
            if (generation != _generation || string.IsNullOrEmpty(key) || key != settings.AccessKey) return null;
            ExpireDevices();
            if (_devices.Count >= 64) return "";
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string code;
            do { code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString(); }
            while (_devices.Values.Any(d => d.Code == code));
            var browser = request.UserAgent ?? "";
            var label = new[] { "Android", "iPhone", "iPad", "Windows", "Macintosh", "Linux" }
                .FirstOrDefault(browser.Contains) ?? "Web";
            _devices.Add(token, new(Guid.NewGuid(), request.RemoteEndPoint?.Address.ToString() ?? "",
                label, DateTimeOffset.UtcNow, settings.RequireApproval ? null : Access, code));
            return token;
        }
    }

    private LanAccess? AccessFor(HttpListenerContext context)
    {
        var request = context.Request;
        var settings = _settings().Lan;
        var limit = LanAccessPolicy.Effective(settings.Access);
        if (!settings.RequireApproval)
        {
            if (string.IsNullOrEmpty(settings.AccessKey)) return limit;
            var header = request.Headers["X-Record-Key"] ?? request.Headers["Authorization"];
            if (header?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) header = header[7..];
            if (header == settings.AccessKey) return limit;
        }
        var token = request.Cookies["luma_lan"]?.Value;
        if (token is null || string.IsNullOrEmpty(settings.AccessKey)) return null;
        lock (_deviceLock)
        {
            ExpireDevices();
            if (!_devices.TryGetValue(token, out var device) || device.Access is not { } role) return null;
            if (DateTimeOffset.UtcNow - device.LastSeen >= TimeSpan.FromSeconds(1))
                _devices[token] = device with { LastSeen = DateTimeOffset.UtcNow };
            return role < limit ? role : limit;
        }
    }

    private string? PendingPage(HttpListenerRequest request)
    {
        lock (_deviceLock)
        {
            ExpireDevices();
            var token = request.Cookies["luma_lan"]?.Value;
            if (token is null || !_devices.TryGetValue(token, out var device) || device.Access != null) return null;
            var message = UiLanguages.ResolveEffective(_settings().UiLanguage) switch
            {
                UiLanguages.SimplifiedChinese => "请在电脑端的「局域网 → 设备管理」核对编号并授权",
                UiLanguages.TraditionalChinese => "請在電腦的「區域網路 → 裝置管理」核對編號並授權",
                UiLanguages.Japanese => "PC のデバイス管理で番号を確認して承認してください",
                UiLanguages.Korean => "PC의 기기 관리에서 번호를 확인하고 승인하세요",
                _ => "Confirm this code in Luma’s device manager on the computer."
            };
            return $"<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width'><meta http-equiv=refresh content=3><title>Luma</title><body style='font:16px system-ui;background:#171b22;color:white;text-align:center;padding:12vh 1em'>Luma<h1>{device.Code}</h1>{message}</body>";
        }
    }

    private bool CanPreview(HttpListenerContext context) =>
        _settings().Lan.AllowPreview && !string.IsNullOrEmpty(_settings().Lan.AccessKey)
        && CapturePreview != null && AccessFor(context) == LanAccess.Manage;

    private async Task PreviewAsync(HttpListenerContext context)
    {
        var response = context.Response;
        response.Headers["Cache-Control"] = "no-store";
        if (!CanPreview(context)) { response.StatusCode = 403; response.Close(); return; }
        if (!_previewGate.Wait(0)) { response.StatusCode = 429; response.Close(); return; }
        byte[]? frame = null;
        try
        {
            if (Environment.TickCount64 - _lastFrame >= 500 && CanPreview(context))
            {
                _lastFrame = Environment.TickCount64;
                try { frame = CapturePreview!(); }
                catch (Exception) { response.StatusCode = 503; response.Close(); return; }
            }
        }
        finally { _previewGate.Release(); }
        if (!CanPreview(context)) { response.StatusCode = 403; response.Close(); return; }
        if (frame == null) { response.StatusCode = 429; response.Close(); return; }
        await WriteBytesAsync(response, 200, frame, "image/jpeg").ConfigureAwait(false);
    }
}
