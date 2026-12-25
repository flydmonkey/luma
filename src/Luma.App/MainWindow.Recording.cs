using Luma.App.Services;
using Luma.App.Views;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private void Poll()
    {
        if (!_busy && _session.Phase == SessionPhase.Processing)
        {
            if (Interlocked.CompareExchange(ref _statusPoll, 1, 0) == 0)
                _ = RefreshElapsedAsync();
            return;
        }
        if (_session.Phase is not (SessionPhase.Recording or SessionPhase.Paused))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _statusPoll, 1, 0) == 0)
        {
            _ = RefreshElapsedAsync();
        }

        PaintElapsed();
    }

    private async Task RefreshElapsedAsync()
    {
        try
        {
            var updated = await _host.TryRefreshStatusAsync();
            if (!updated && !_closed && !_busy && _host.HasExited &&
                _session.Phase is SessionPhase.Recording or SessionPhase.Paused)
            {
                FinishWithNotice(UiCopy.T("rec.lost.other"));
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // window is closing
        }
        finally
        {
            Interlocked.Exchange(ref _statusPoll, 0);
        }

        if (!_busy && _session.Phase == SessionPhase.Idle)
        {
            SetRecordingUi(false);
            RefreshLibrary();
            if (_commands.StopRequested) FinishOperation();
            return;
        }
        DispatcherQueue.TryEnqueue(PaintElapsed);
    }

    private void PaintElapsed()
    {
        if (_session.Phase is not (SessionPhase.Recording or SessionPhase.Paused))
        {
            return;
        }

        var status = _session.GetStatus();
        ObserveRemaining(status);
        if (status.NativeSegments && !string.IsNullOrEmpty(status.OutputPath) && _lastFile != status.OutputPath)
        {
            if (_lastFile is { } previous)
            {
                _libraryChanges.Add(previous);
                RequestLibraryRefresh();
            }
            _lastFile = status.OutputPath;
        }
        ElapsedText.Text = status.EncodedDuration.ToString(@"hh\:mm\:ss");
        _tray.SetElapsed(status.EncodedDuration);
        TitleRecBadge.Visibility = Visibility.Visible;
        if (_busy)
        {
            return;
        }

        if (status.OutputLost)
        {
            FinishWithNotice(UiCopy.T(status.LostReason == "disk" ? "rec.lost.disk" : "rec.lost.other"));
            return;
        }

        var warnings = _warnings.Observe(status);
        if (warnings.Count > 0)
        {
            var message = string.Join(" ", warnings.Select(w => UiCopy.T("rec.warn." + w)));
            _sessionNotice = string.Join(" ", new[] { _sessionNotice, message }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!_silentRecording) Announce(message);
        }

        if (CheckDiskWhileRecording())
        {
            return;
        }

        if (_trial is null && _session.Phase == SessionPhase.Recording && SegmentGate.Due(Settings.Automation, status))
        {
            _ = RotateSegmentAsync();
        }
    }

    private int _statusPoll;
    private DateTime _lastDiskCheck;
    private bool _diskWarned;
    private RecordingWarnings _warnings = new();
    private bool _silentRecording;
    private RecordingRequest? _activeRequest;

    /// <summary>Returns a message when the save folder can't hold a useful recording, or null when it can.</summary>
    private string? DiskNoticeBeforeStart(out bool refuse)
    {
        refuse = false;
        var free = DiskSpaceRules.FreeBytes(Settings.SaveFolder);
        var verdict = BeginRemainingEstimate(free);
        if (free is not { } bytes)
        {
            return null;
        }

        refuse = verdict == DiskVerdict.Full;
        return verdict switch
        {
            DiskVerdict.Full => string.Format(UiCopy.T("rec.disk.full"), FormatBytes(bytes)),
            DiskVerdict.Low => LowDiskText(bytes),
            _ => null
        };
    }

    private bool CheckDiskWhileRecording()
    {
        if (DateTime.UtcNow - _lastDiskCheck < TimeSpan.FromSeconds(10))
        {
            return false;
        }

        _lastDiskCheck = DateTime.UtcNow;
        var folder = Path.GetDirectoryName(_lastFile) is { Length: > 0 } dir ? dir : Settings.SaveFolder;
        var free = DiskSpaceRules.FreeBytes(folder);
        var verdict = RefreshRemainingSpace(free);
        if (free is not { } bytes)
        {
            return false;
        }

        switch (verdict)
        {
            case DiskVerdict.Full:
                FinishWithNotice(UiCopy.T("rec.disk.stop"));
                return true;
            case DiskVerdict.Low when !_diskWarned:
                _diskWarned = true;
                Announce(LowDiskText(bytes));
                return false;
            default:
                return false;
        }
    }

    private static string FormatBytes(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} GB"
        : $"{bytes / (double)(1L << 20):0} MB";

    private void Announce(string text)
    {
        if (_windowConcealed) _tray.Notify(text);
        else ShowBanner(text, InfoBarSeverity.Warning);
    }

    /// <summary>Stops the recording on Luma's own initiative and makes sure the reason reaches the user.</summary>
    private void FinishWithNotice(string notice)
    {
        _sessionNotice = string.Join(" ", new[] { notice, _sessionNotice }.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (_windowConcealed && !_hiddenForRecording)
        {
            _tray.Notify(notice);
        }

        _ = StopAsync();
    }

    private async Task RotateSegmentAsync()
    {
        if (_busy) return;
        _commands.Begin(RecordingOperation.Rotating);
        var failed = false;
        RecordingResult? stopped = null;
        try
        {
            stopped = await StopRecordingAsync();
            if (!stopped.Verified || stopped.MovFallback)
            {
                var warning = stopped.Status.Warning ?? CoreText.T("stop.unverified");
                _sessionNotice = string.Join(" ", new[] { _sessionNotice, warning }.Where(text => !string.IsNullOrEmpty(text)).Distinct());
                if (!_silentRecording) Announce(warning);
            }
            if (_commands.StopRequested)
            {
                var final = stopped;
                stopped = null;
                await FinishStoppedAsync(final, _commands.RemoteStop && Settings.SilentMode);
                return;
            }
            _lanRecording.ObserveSegment(stopped);
            var current = _activeRequest ?? throw new InvalidOperationException(CoreText.T("session.stop.idle"));
            var path = RecordingFiles.NextOutputPath(Path.GetDirectoryName(current.OutputPath)!,
                current.Target.Mode, Path.GetExtension(current.OutputPath).TrimStart('.'), DateTime.Now);
            await StartEngineAsync(current.NextSegment(path, _micMuted));
            _lastFile = path;
        }
        catch (Exception ex)
        {
            failed = true;
            _lanRecording.Fail();
            if (stopped is not null) _lastFile = stopped.OutputPath;
            var restoreWindow = _hiddenForRecording && (_bar is not null || Settings.HideTrayIcon);
            HideBar();
            SetRecordingUi(_session.Phase is SessionPhase.Recording or SessionPhase.Paused);
            if (restoreWindow || _commands.ExitRequested) RevealWindow();
            if (_windowConcealed) _tray.Notify(ex.Message);
            else ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            FinishOperation(failed);
            // Start the next segment first. Even if it failed, keep the completed file indexed.
            if (stopped is not null)
            {
                await IndexRecordingAsync(stopped);
            }

            if (!_closed) RefreshLibrary();
        }
    }

    private async Task IndexRecordingAsync(RecordingResult result)
    {
        if (!result.Verified) return;
        var path = result.OutputPath;
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(path))
                {
                    LibraryFileInfo.Remember(path, result.Duration);
                    MediaProbe.TryPoster(path);
                }
            });
        }
        catch (Exception ex)
        {
            // Optional library metadata must not fail a stop or interrupt the next recording.
            Announce(ex.Message);
        }
    }

    private Task StartWithCountdownAsync() => StartAsync();

    private async void Preflight_Click(object sender, RoutedEventArgs e) => await StartAsync(checkOnly: true);

    private async Task StartAsync(bool fromLan = false, bool checkOnly = false, bool trial = false)
    {
        if (_busy || _session.Phase != SessionPhase.Idle) return;
        _commands.Begin(RecordingOperation.Starting);
        var failed = false;
        _countdownCanceled = false;
        try
        {
            CloseDevicePreview();
            if (!checkOnly) _duplicateScan?.Cancel();
            var rejection = _compatibility.IsSupported ? SessionStartRules.Reject(CurrentTarget()) : UiCopy.T("os.unsupported");
            if (rejection is not null)
            {
                ShowBanner(rejection, InfoBarSeverity.Warning);
                return;
            }

            if (!fromLan)
            {
                ShowBanner(null);
                CountdownText.FontSize = 20;
                CountdownText.Text = UiCopy.T("check.working");
                ShowCountdownOverlay();
            }
            var micNotice = await ResolveMicAsync() ? UiCopy.T("audio.mic.fallback") : null;
            var request = BuildRequest(NewOutputPath());
            var sample = trial ? new TrialRecording(request) : null;
            if (sample is not null) request = sample.Request;
            await Task.Run(() => RecordingPreflight.CheckLocal(request));
            var diskNotice = DiskNoticeBeforeStart(out var diskFull);
            if (diskFull) throw new InvalidOperationException(diskNotice);
            if (StartCancelled) return;

            var probeTask = _host.PreflightAsync(request);
            await WatchEngineAsync(probeTask);
            var probe = await probeTask;
            if (StartCancelled) return;
            RecordingPreflight.CheckHost(request, probe);
            var movNotice = request.OutputPath.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) && FfmpegLocator.Find() is null
                ? UiCopy.T("rec.mov") : null;
            if (checkOnly)
            {
                var software = request.Quality.HardwareEncoding && !probe.UsedHardware && request.Target.Mode != CaptureMode.AudioOnly
                    ? UiCopy.T("rec.encoder.fallback") : null;
                var details = string.Join(" ", new[] { micNotice, diskNotice, movNotice, software }.Where(s => s is not null));
                var ready = request.Target.Mode == CaptureMode.AudioOnly
                    ? UiCopy.Tf("check.audioReady", probe.EncoderName)
                    : UiCopy.Tf("check.ready", probe.EncoderName, probe.Width, probe.Height);
                ShowBanner(ready + " " + details,
                    details.Length > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
                return;
            }

            if (!fromLan)
            {
                _commands.BeginCountdown();
                CountdownText.FontSize = 48;
                for (var n = 3; n >= 1; n--)
                {
                    CountdownText.Text = n.ToString();
                    await Task.Delay(1000);
                    if (StartCancelled) return;
                }
                HideOverlay();
            }

            if (!fromLan || (!_windowConcealed && request.Target.Mode is CaptureMode.Display or CaptureMode.Region))
            {
                ConcealForRecording();
                await Task.Delay(200);
            }
            if (StartCancelled)
            {
                if (_hiddenForRecording && !_commands.ExitRequested) RevealWindow();
                return;
            }
            if (Path.Exists(request.OutputPath) || Path.Exists(request.OutputPath + ".partial.mkv"))
                throw new IOException(UiCopy.T("check.conflict"));

            if (sample is null) _lanRecording.Begin();
            _micMuted = false;
            await StartEngineAsync(request);
            _activeRequest = request;
            _trial = sample;
            if (sample is not null) _ = StopTrialWhenDueAsync(sample);
            _warnings = new RecordingWarnings();
            _silentRecording = fromLan && Settings.SilentMode;
            var path = request.OutputPath;
            _lastFile = path;
            _lastDiskCheck = DateTime.UtcNow;
            _diskWarned = diskNotice is not null;
            SetRecordingUi(true);
            if (RecordingChrome.ShowBar(Settings.ShowRecordingBar, fromLan, Settings.SilentMode))
            {
                if (!_hiddenForRecording)
                {
                    ConcealForRecording();
                }

                ShowBar();
            }

            var status = _session.GetStatus();
            StatusText.Text = request.Target.Mode == CaptureMode.AudioOnly
                ? status.EncoderName : $"{status.EncoderName}  {status.Width}×{status.Height}";
            HideOverlay();
            var fallback = EncoderNotice.FellBackToSoftware(request.Quality.HardwareEncoding, request.Target.Mode, status)
                ? UiCopy.T("rec.encoder.fallback")
                : null;
            var notice = string.Join(" ", new[] { fallback, status.Warning, diskNotice, movNotice, micNotice }.Where(text => !string.IsNullOrWhiteSpace(text)));
            _sessionNotice = notice.Length > 0 ? notice : null;
            if (_sessionNotice is not null && !(fromLan && Settings.SilentMode))
            {
                if (_windowConcealed) _tray.Notify(_sessionNotice);
                else ShowBanner(_sessionNotice, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            if (!trial) _lanRecording.Fail();
            if (_hiddenForRecording || !fromLan || _commands.ExitRequested) RevealWindow();
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_closed) HideOverlay();
            FinishOperation(failed);
        }
    }

    private bool StartCancelled => _countdownCanceled || _closed || _commands.StopRequested;

    private (int Width, int Height) CurrentQualityLimit()
    {
        var displays = DisplayCatalog.ListDisplays();
        var display = displays.FirstOrDefault(item => item.Index == Settings.MonitorIndex) ?? displays.FirstOrDefault();
        var width = display?.Width ?? 1920;
        var height = display?.Height ?? 1080;
        if (_mode == CaptureMode.Region && _target.CropWidth > 1 && _target.CropHeight > 1)
        {
            return (_target.CropWidth, _target.CropHeight);
        }

        if (_mode == CaptureMode.Window && !string.IsNullOrWhiteSpace(_target.WindowId))
        {
            var window = DisplayCatalog.ListWindows()
                .FirstOrDefault(item => string.Equals(item.ObsWindowId, _target.WindowId, StringComparison.Ordinal));
            if (window is { Width: > 1, Height: > 1 })
            {
                return (window.Width, window.Height);
            }
        }

        if (_mode == CaptureMode.AudioOnly)
        {
            return (1280, 720);
        }

        return (width, height);
    }

    private CaptureTarget CurrentTarget() => new()
    {
        Mode = _mode,
        MonitorIndex = Settings.MonitorIndex,
        WindowId = _target.WindowId,
        WindowTitle = _target.WindowTitle,
        CropX = _target.CropX,
        CropY = _target.CropY,
        CropWidth = _target.CropWidth,
        CropHeight = _target.CropHeight
    };

    private async Task<bool> ResolveMicAsync()
    {
        var id = SelectedMicId() ?? Settings.Audio.MicrophoneDeviceId;
        _micId = AudioDeviceId.IsDefault(id) ? "default" : id!;
        if (!Settings.Audio.CaptureMicrophone || _micId == "default")
        {
            return false;
        }

        try
        {
            var mics = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Enumeration.DeviceClass.AudioCapture);
            if (!AudioDeviceId.Contains(mics.Select(mic => mic.Id), _micId))
            {
                _micId = "default";
                return true;
            }
        }
        catch
        {
            // Keep the saved device when enumeration is unavailable.
        }
        return false;
    }

    private RecordingRequest BuildRequest(string path) => new()
    {
        OutputPath = path,
        SegmentMinutes = Settings.Automation.SegmentEnabled ? Settings.Automation.SegmentMinutes : 0,
        SegmentMaxMegabytes = Settings.Automation.SegmentEnabled ? Settings.Automation.SegmentMaxMegabytes : 0,
        Target = CurrentTarget(),
        Quality = new QualitySettings
        {
            Level = Settings.Quality.Level,
            FrameRate = Settings.Quality.FrameRate,
            BitrateKbps = Settings.Quality.BitrateKbps,
            HardwareEncoding = Settings.Quality.HardwareEncoding
        },
        CaptureSystemAudio = Settings.Audio.CaptureSystem,
        CaptureMicrophone = Settings.Audio.CaptureMicrophone,
        MicrophoneDeviceId = _micId,
        SystemVolume = AudioSettings.Gain(Settings.Audio.SystemVolume),
        MicrophoneVolume = AudioSettings.Gain(Settings.Audio.MicrophoneVolume),
        NoiseSuppression = Settings.Audio.NoiseSuppression,
        ShowCursor = Settings.ScreenAids.ShowCursor,
        DisplayCapture = Settings.DisplayCapture,
        // Audio-only recording must not depend on a saved camera or its privacy permission.
        Overlay = _mode == CaptureMode.AudioOnly ? null : BuildOverlay()
    };

    private void ApplyLiveVolume()
    {
        if (_session.Phase is SessionPhase.Recording or SessionPhase.Paused)
        {
            _ = _host.SetVolumeAsync(AudioSettings.Gain(Settings.Audio.SystemVolume), AudioSettings.Gain(Settings.Audio.MicrophoneVolume))
                .ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private string NewOutputPath() =>
        RecordingFiles.NextOutputPath(Settings.SaveFolder, _mode, Settings.RecordingFormat, DateTime.Now);

    private async Task PauseAsync()
    {
        if (_busy || _session.Phase is not (SessionPhase.Recording or SessionPhase.Paused)) return;
        try
        {
            if (_session.Phase == SessionPhase.Recording)
            {
                await _session.PauseAsync();
                PauseButton.Content = UiCopy.T("home.resume");
            }
            else
            {
                await _session.ResumeAsync();
                PauseButton.Content = UiCopy.T("home.pause");
            }
            _tray.SetSession(true, _session.Phase == SessionPhase.Paused);
        }
        catch (Exception ex)
        {
            if (!_closed) Announce(ex.Message);
        }
    }

    private void FinishOperation(bool failed = false)
    {
        switch (_commands.Finish(_session.Phase, failed))
        {
            case RecordingAction.Stop:
                _ = SaveAndStopAsync(_commands.RemoteStop);
                break;
            case RecordingAction.Close:
                _ = CloseAfterSavingAsync();
                break;
        }
    }

    private Task StopAsync(bool fromLan = false, bool exit = false)
    {
        if (_closed || _closing) return Task.CompletedTask;
        if (exit) _trialReview?.Hide();
        return _commands.RequestStop(_session.Phase, fromLan, exit) switch
        {
            RecordingAction.Stop => SaveAndStopAsync(fromLan),
            RecordingAction.Close => CloseAfterSavingAsync(),
            _ => Task.CompletedTask
        };
    }

    private async Task SaveAndStopAsync(bool fromLan)
    {
        _commands.Begin(RecordingOperation.Stopping);
        var silentLan = fromLan && Settings.SilentMode;
        var failed = false;
        try
        {
            if (_hiddenForRecording && !silentLan)
            {
                HideBar();
                RevealWindow();
            }
            if (!silentLan && !_windowConcealed) ShowBusyMask();

            var frozen = _session.GetStatus().EncodedDuration;
            ElapsedText.Text = frozen.ToString(@"hh\:mm\:ss");
            await FinishStoppedAsync(await StopRecordingAsync(), silentLan);
        }
        catch (Exception ex)
        {
            failed = true;
            if (_trial is null) _lanRecording.Fail();
            if (_windowConcealed && (_commands.ExitRequested || !silentLan)) RevealWindow();
            HideOverlay();
            HideBusyMask();
            HideBar();
            var trialFolder = _trial is null ? null : UiCopy.Tf("trial.path", _trial.Folder);
            var message = string.Join(" ", new[] { _sessionNotice, ex.Message, trialFolder }.Where(text => !string.IsNullOrEmpty(text)));
            if (_windowConcealed) _tray.Notify(message);
            ShowBanner(message, InfoBarSeverity.Error);
            _sessionNotice = null;
            SetRecordingUi(_session.Phase is SessionPhase.Recording or SessionPhase.Paused);
            RefreshLibrary();
        }
        finally
        {
            if (_session.Phase == SessionPhase.Idle) _trial = null;
            FinishOperation(failed);
        }
    }

    private async Task FinishStoppedAsync(RecordingResult result, bool silentLan)
    {
        if (_trial is { } take)
        {
            await FinishTrialAsync(take, result);
            return;
        }
        _lanRecording.Complete(result);
        _lastFile = result.OutputPath;
        HideBar();
        if (_hiddenForRecording && !silentLan) RevealWindow();
        await IndexRecordingAsync(result);
        SetRecordingUi(false);
        RefreshLibrary();
        var notice = string.Join(" ", new[] { _sessionNotice, result.Status.Warning }.Where(text => !string.IsNullOrWhiteSpace(text)).Distinct());
        _sessionNotice = null;
        if (!result.Verified || result.MovFallback || _lanRecording.EarlierSegmentNeedsAttention)
        {
            HideBusyMask();
            if (!silentLan)
            {
                if (_windowConcealed) _tray.Notify(notice);
                else
                {
                    ShowPage("library");
                    ShowBanner(notice, InfoBarSeverity.Warning);
                }
            }
            return;
        }
        if (silentLan || _windowConcealed || _commands.ExitRequested)
        {
            HideBusyMask();
            return;
        }

        await Play(result.OutputPath, Path.GetFileNameWithoutExtension(result.OutputPath));
        if (notice.Length > 0) ShowBanner(notice, InfoBarSeverity.Warning);
    }

    private void SetRecordingUi(bool recording)
    {
        StartActions.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        RecordingButtons.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        ElapsedText.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
        TitleRecBadge.Visibility = Visibility.Collapsed;
        PauseButton.Content = UiCopy.T("home.pause");
        _tray.SetSession(recording, recording && _session.Phase == SessionPhase.Paused);
        if (recording || _session.Phase == SessionPhase.Processing) _timer.Start();
        else _timer.Stop();
        if (recording) StartScreenAids();
        else StopScreenAids();
        if (!recording && _session.Phase == SessionPhase.Processing)
        {
            StartButton.IsEnabled = false;
            StatusText.Text = CoreText.T("session.stopping");
        }
        else if (!recording)
        {
            UpdateIdleSummary();
        }
    }

    private ClickHighlighter? _clicks;
    private ScreenInkOverlay? _ink;

    private void StartScreenAids()
    {
        if (!ScreenAidSettings.AppliesTo(_mode))
        {
            return;
        }

        try
        {
            if (Settings.ScreenAids.HighlightClicks)
            {
                _clicks ??= new ClickHighlighter(DispatcherQueue);
            }

        }
        catch (Exception)
        {
            // Click highlighting is optional; the pen can still be used.
        }

        if (Settings.ScreenAids.Annotation)
        {
            try { GetOrCreateInk(); }
            catch (Exception) { /* The pen button can retry and report a failure. */ }
        }
    }

    private ScreenInkOverlay GetOrCreateInk()
    {
        if (_ink is not null) return _ink;

        var displays = DisplayCatalog.ListDisplays();
        var display = displays.FirstOrDefault(item => item.Index == Settings.MonitorIndex) ?? displays.First();
        return _ink = new ScreenInkOverlay(
            display.X, display.Y, display.Width, display.Height,
            ScreenAidSettings.NormalizeInkColor(Settings.ScreenAids.InkColor),
            ScreenAidSettings.NormalizeInkWidth(Settings.ScreenAids.InkWidth));
    }

    private void StopScreenAids()
    {
        _clicks?.Dispose();
        _clicks = null;
        _ink?.Dispose();
        _ink = null;
    }

    private void ShowBusyMask()
    {
        BusyText.Text = UiCopy.T("rec.processing");
        BusyMask.Visibility = Visibility.Visible;
        BusyRing.IsActive = true;
    }

    private void HideBusyMask()
    {
        BusyRing.IsActive = false;
        BusyMask.Visibility = Visibility.Collapsed;
    }

    private void HideOverlay()
    {
        CountdownOverlay.Visibility = Visibility.Collapsed;
        if (_session.Phase == SessionPhase.Idle)
        {
            SetRecordingUi(false);
        }
    }

    private void ShowBar()
    {
        if (_bar is null)
        {
            var bar = new RecordingBarWindow(
                () => _session.GetStatus().EncodedDuration,
                () =>
                {
                    var status = _session.GetStatus();
                    var size = FormatBytes(status.SizeBytes ?? 0);
                    var details = _mode == CaptureMode.AudioOnly ? size :
                        UiCopy.Tf("rec.stats", status.EffectiveFps, status.SkippedFrames, size);
                    return details + " · " + (_trial is null ? RemainingBarText() : UiCopy.T("trial.button"));
                },
                () => _session.Phase == SessionPhase.Paused,
                () => PauseAsync(),
                () => StopAsync(),
                ChangeMuteAsync,
                _session.GetStatus().MicrophoneAvailable && _activeRequest?.CaptureMicrophone == true,
                _micMuted,
                () =>
                {
                    var status = _session.GetStatus();
                    return (status.SystemLevel, status.MicrophoneLevel);
                },
                Settings.Audio.CaptureSystem,
                ScreenAidSettings.AppliesTo(_mode) ? GetOrCreateInk : null,
                ScreenAidSettings.NormalizeInkColor(Settings.ScreenAids.InkColor),
                ScreenAidSettings.NormalizeInkWidth(Settings.ScreenAids.InkWidth),
                (color, width) =>
                {
                    Settings.ScreenAids.InkColor = color;
                    Settings.ScreenAids.InkWidth = width;
                    QueueSettingsSave();
                }, AddRecordingBookmarkAsync);
            bar.Closed += (_, _) =>
            {
                if (ReferenceEquals(_bar, bar))
                {
                    _bar = null;
                }
            };
            _bar = bar;
        }

        _bar.Reveal();
    }

    private void HideBar()
    {
        _bar?.Close();
        _bar = null;
    }

    private async Task<bool> ChangeMuteAsync(bool muted)
    {
        if (_busy || _session.Phase is not (SessionPhase.Recording or SessionPhase.Paused)) return false;
        var request = _activeRequest;
        try
        {
            await _host.MuteAsync(muted);
            if (!ReferenceEquals(request, _activeRequest)) return false;
            _micMuted = muted;
            return true;
        }
        catch (Exception ex)
        {
            if (!_closed) Announce(ex.Message);
            return false;
        }
    }

    private void ShowCountdownOverlay()
    {
        CountdownOverlay.Visibility = Visibility.Visible;
        CountdownPanel.Visibility = Visibility.Visible;
    }
}
