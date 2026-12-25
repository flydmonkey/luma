using Luma.App.Services;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private RecordingSpaceEstimator? _recordingSpace;
    private DispatcherQueueTimer? _idleSpaceTimer;
    private string _idleSummary = "";
    private string? _idleSpaceFolder;
    private Task<(long? Free, bool Remux)>? _idleSpaceQuery;
    private long _idleSpaceAt;
    private int _idleSpaceRevision;

    private RecordingSpaceEstimator NewSpaceEstimator(bool canRemux)
    {
        var automation = Settings.Automation;
        var mov = canRemux && RecordingContainers.Normalize(Settings.RecordingFormat) == RecordingContainers.Mov;
        return new(_mode, Settings.Quality.BitrateKbps, Settings.Audio.CaptureSystem, Settings.Audio.CaptureMicrophone,
            mov, automation.SegmentEnabled ? automation.SegmentMinutes : 0,
            automation.SegmentEnabled ? automation.SegmentMaxMegabytes : 0);
    }

    private async void UpdateIdleRemaining(string summary)
    {
        if (_closed) return;
        _idleSummary = summary;
        if (_idleSpaceTimer is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(30);
            timer.Tick += (_, _) =>
            {
                if (!_closed && !_windowConcealed && _page == "record" && _session.Phase == SessionPhase.Idle)
                    UpdateIdleRemaining(_idleSummary);
            };
            Closed += (_, _) => timer.Stop();
            _idleSpaceTimer = timer;
            timer.Start();
        }

        // A network volume can take time to respond. Share one read across rapid mode and quality changes.
        var folder = Settings.SaveFolder;
        var revision = ++_idleSpaceRevision;
        if (_idleSpaceFolder != folder || _idleSpaceQuery is null ||
            (_idleSpaceQuery.IsCompleted && Environment.TickCount64 - _idleSpaceAt >= 3000))
        {
            _idleSpaceFolder = folder;
            _idleSpaceAt = Environment.TickCount64;
            _idleSpaceQuery = Task.Run(() => (DiskSpaceRules.FreeBytes(folder), FfmpegLocator.Find() is not null));
        }
        if (!_idleSpaceQuery.IsCompleted) StatusText.Text = summary;
        var (free, remux) = await _idleSpaceQuery;
        if (_closed || revision != _idleSpaceRevision || Settings.SaveFolder != folder ||
            _session.Phase != SessionPhase.Idle) return;

        var space = NewSpaceEstimator(remux);
        space.RefreshSpace(free);
        var estimate = space.Estimate(beforeStart: true);
        var text = RemainingText(estimate);
        var details = estimate is { } result && free is { } available
            ? UiCopy.Tf("remaining.details", FormatBytes(available), FormatBytes(DiskSpaceRules.StopBelowBytes),
                result.BytesPerSecond / 125d)
            : UiCopy.T("remaining.unknown");
        StatusText.Text = text + "  ·  " + summary;
        StatusText.MaxLines = 1;
        StatusText.TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(StatusText, StatusText.Text + Environment.NewLine + details);
        ToolTipService.SetToolTip(StartButton, text + Environment.NewLine + details);
    }

    // Freeze target settings for this take, including any subsequent file rotations.
    private DiskVerdict BeginRemainingEstimate(long? freeBytes)
    {
        _idleSpaceRevision++;
        _idleSpaceQuery = null;
        var mov = _mode != CaptureMode.AudioOnly && RecordingContainers.Normalize(Settings.RecordingFormat) == RecordingContainers.Mov;
        _recordingSpace = NewSpaceEstimator(mov && FfmpegLocator.Find() is not null);
        _recordingSpace.RefreshSpace(freeBytes);
        return _recordingSpace.Estimate(beforeStart: true)?.Verdict ?? DiskVerdict.Ok;
    }

    private void ObserveRemaining(EngineStatus status) => _recordingSpace?.Observe(status);

    private DiskVerdict RefreshRemainingSpace(long? freeBytes)
    {
        _recordingSpace ??= NewSpaceEstimator(canRemux: false);
        _recordingSpace.RefreshSpace(freeBytes);
        return _recordingSpace.Estimate(beforeStart: false)?.Verdict ?? DiskVerdict.Ok;
    }

    private string RemainingBarText() => RemainingText(_recordingSpace?.Estimate(beforeStart: false));

    private string LowDiskText(long bytes) => UiCopy.Tf("remaining.low", FormatBytes(bytes), RemainingBarText());

    private static string RemainingText(RecordingSpaceEstimate? estimate)
    {
        if (estimate is not { } value) return UiCopy.T("remaining.unknown");
        var left = value.Remaining;
        if (left <= TimeSpan.Zero) return UiCopy.T("remaining.full");
        if (left.TotalMinutes < 1) return UiCopy.T("remaining.short");
        if (left.TotalHours < 1) return UiCopy.Tf("remaining.minutes", left.Minutes);
        if (left.TotalHours < 24) return UiCopy.Tf("remaining.hours", left.Hours, left.Minutes);
        return UiCopy.Tf("remaining.days", left.Days, left.Hours);
    }
}
