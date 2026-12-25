using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Localization;
using Luma.Core.Session;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly LanRecordingState _lanRecording = new();

    private static string? RequestedLanMode(JsonElement payload)
    {
        if (!payload.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!body.TryGetProperty("mode", out var mode))
        {
            return null;
        }

        return mode.ValueKind switch
        {
            JsonValueKind.String => mode.GetString(),
            JsonValueKind.Number => mode.GetRawText(),
            _ => null
        };
    }

    private Task<JsonElement> HandleLanCommandAsync(JsonElement payload)
    {
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                done.SetResult(await HandleLanOnUiAsync(payload));
            }
            catch (Exception ex)
            {
                done.SetResult(JsonSerializer.SerializeToElement(new { ok = false, error = ex.Message }));
            }
        }))
        {
            done.SetResult(JsonSerializer.SerializeToElement(new { ok = false, error = "界面线程不可用。" }));
        }

        return done.Task;
    }

    private async Task<JsonElement> HandleLanOnUiAsync(JsonElement payload)
    {
        var path = payload.TryGetProperty("path", out var pathValue) ? pathValue.GetString() ?? "" : "";
        var method = payload.TryGetProperty("method", out var methodValue) ? methodValue.GetString() ?? "GET" : "GET";
        if (path.EndsWith("/target", StringComparison.OrdinalIgnoreCase) && method.Equals("PUT", StringComparison.OrdinalIgnoreCase))
        {
            return ApplyLanTarget(payload);
        }

        if (path.EndsWith("/session", StringComparison.OrdinalIgnoreCase) && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(new
            {
                session = LanSessionSnapshot(),
                target = LanTargetSummary()
            }));
        }

        var action = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (_trial is not null && action is "pause" or "stop") return FailLan(CoreText.T("session.busy"));
        switch (action)
        {
            case "start":
                if (SessionStartRules.IsGameMode(RequestedLanMode(payload)) || _mode == CaptureMode.Game)
                {
                    return FailLan("游戏录制已关闭。");
                }

                if (_busy || _session.Phase is not SessionPhase.Idle)
                {
                    return FailLan("已有录制正在进行。");
                }

                await StartAsync(fromLan: true);
                if (_session.Phase == SessionPhase.Idle)
                {
                    return FailLan(string.IsNullOrWhiteSpace(HomeInfoBar.Message) ? "请先选择录制目标。" : HomeInfoBar.Message);
                }

                return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(LanSessionSnapshot()));
            case "pause":
                if (_session.Phase is SessionPhase.Recording or SessionPhase.Paused)
                {
                    await PauseAsync();
                }

                return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(LanSessionSnapshot()));
            case "stop":
                if (payload.TryGetProperty("body", out var stop) && !_lanRecording.MatchesStop(stop))
                {
                    return FailLan(CoreText.T("session.stop.idle"));
                }
                _ = StopAsync(fromLan: true);

                return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(LanSessionSnapshot()));
            default:
                return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(new
                {
                    session = LanSessionSnapshot(),
                    target = LanTargetSummary()
                }));
        }
    }

    private JsonElement ApplyLanTarget(JsonElement payload)
    {
        if (_busy || _session.Phase != SessionPhase.Idle) return FailLan(CoreText.T("session.busy"));
        var mode = RequestedLanMode(payload);
        if (SessionStartRules.IsGameMode(mode))
        {
            return FailLan("游戏录制已关闭。");
        }

        _mode = mode?.ToLowerInvariant() switch
        {
            "region" => CaptureMode.Region,
            "window" => CaptureMode.Window,
            "audio" => CaptureMode.AudioOnly,
            _ => CaptureMode.Display
        };
        Settings.Audio.AudioOnly = _mode == CaptureMode.AudioOnly;
        Settings.LastMode = _mode == CaptureMode.AudioOnly ? CaptureMode.Display : _mode;
        if (payload.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("displayId", out var display))
            {
                var text = display.ValueKind == JsonValueKind.String ? display.GetString() : display.GetRawText();
                if (int.TryParse(text, out var index))
                {
                    Settings.MonitorIndex = index;
                }
            }

            if (body.TryGetProperty("region", out var region) && region.ValueKind == JsonValueKind.Object)
            {
                _target = new CaptureTarget
                {
                    Mode = CaptureMode.Region,
                    MonitorIndex = Settings.MonitorIndex,
                    CropX = region.TryGetProperty("x", out var x) ? x.GetInt32() : 0,
                    CropY = region.TryGetProperty("y", out var y) ? y.GetInt32() : 0,
                    CropWidth = region.TryGetProperty("width", out var w) ? w.GetInt32() : 0,
                    CropHeight = region.TryGetProperty("height", out var h) ? h.GetInt32() : 0
                };
            }
            else if (_mode == CaptureMode.Window)
            {
                _target = new CaptureTarget
                {
                    Mode = CaptureMode.Window,
                    WindowId = body.TryGetProperty("windowId", out var id) ? id.GetString() : null,
                    WindowTitle = body.TryGetProperty("windowTitle", out var title) ? title.GetString() : null
                };
            }
            else
            {
                _target = new CaptureTarget { Mode = _mode, MonitorIndex = Settings.MonitorIndex };
            }
        }

        AudioOnlyBox.IsOn = _mode == CaptureMode.AudioOnly;
        SyncModeButtons();
        ApplyQualityCeiling();
        SaveSettings();
        return JsonSerializer.Deserialize<JsonElement>(LanControlApi.Ok(LanTargetSummary()));
    }

    private object LanSessionSnapshot()
    {
        var status = _session.GetStatus();
        var state = StopFileRules.WireState(_commands.StopRequested ? SessionPhase.Processing : _session.Phase);
        return new
        {
            state,
            elapsed = status.EncodedDuration.ToString(@"hh\:mm\:ss"),
            recordingId = _trial is null ? _lanRecording.RecordingId : null,
            saveState = _trial is null ? _lanRecording.SaveState : null,
            lastSaved = _trial is null ? _lanRecording.LastSaved : null,
            encoderName = status.EncoderName,
            usedHardware = status.UsedHardware,
            effectiveFps = status.EffectiveFps,
            skippedFrames = status.SkippedFrames,
            blackScreen = status.BlackScreen,
            sustainedFrameDrops = status.SustainedFrameDrops,
            audioSilent = status.AudioSilent,
            sizeBytes = status.SizeBytes ?? 0,
            actualWidth = status.Width,
            actualHeight = status.Height,
            stopForced = status.StopForced
        };
    }

    private object LanTargetSummary() => new
    {
        mode = _mode switch
        {
            CaptureMode.Region => "region",
            CaptureMode.Window => "window",
            CaptureMode.AudioOnly => "audio",
            _ => "fullscreen"
        },
        monitorIndex = Settings.MonitorIndex,
        region = _target.CropWidth > 0 ? new { x = _target.CropX, y = _target.CropY, width = _target.CropWidth, height = _target.CropHeight } : null,
        windowId = _target.WindowId,
        windowTitle = _target.WindowTitle
    };

    private static JsonElement FailLan(string error) =>
        JsonSerializer.Deserialize<JsonElement>(LanControlApi.Fail(error));
}
