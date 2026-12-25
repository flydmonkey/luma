using System.Runtime.InteropServices;
using Luma.App.Services;
using Luma.App.Views;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Os;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;
using Luma.Obs;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Luma.App;

public sealed partial class MainWindow : Window
{
    private readonly OsCompatibilityResult _compatibility;
    private readonly LibraryCatalog _library = new();
    private readonly MediaEditor _editor = new();
    private readonly ObsHostClient _host = new();
    private readonly RecordingSession _session;
    private readonly HotkeyService _hotkeys = new();
    private readonly TrayService _tray;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private FileSystemWatcher? _watcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _libraryRefreshTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveTimer;
    private string? _appliedHotkeys;
    private HotkeySettings? _lastHotkeys;
    private bool? _appliedLogonTask;
    private Task _logonTaskQueue = Task.CompletedTask;
    private CaptureMode _mode = CaptureMode.Display;
    private CaptureTarget _target = new() { Mode = CaptureMode.Display };
    private bool _loadingSettings = true;
    private bool _fillingCaptureMethod;
    private readonly RecordingCoordinator _commands = new();
    private bool _busy => _commands.Busy || _closing;
    private bool _closing;
    private bool _allowClose;
    private bool _countdownCanceled;
    private string _page = "record";
    private string? _lastFile;
    private string? _sessionNotice;
    private bool _micMuted;
    private string _micId = "default";
    private RecordingBarWindow? _bar;
    private SnipSession? _snip;
    private bool _hiddenForRecording;
    private bool _windowConcealed;
    private bool _centerOnLaunch = true;
    private PointInt32? _restorePos;
    private bool _draggingCamera;
    private bool _draggingMark;
    private string? _imageWatermarkPath;

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public MainWindow(OsCompatibilityResult compatibility)
    {
        _compatibility = compatibility;
        _session = new RecordingSession(_host);
        InitializeComponent();
        Title = "Luma";
        AppIcon.Apply(this);
        ApplySystemBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDrag);
        if (AppWindow?.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }

        if (AppWindow?.TitleBar is { } bar)
        {
            bar.ExtendsContentIntoTitleBar = true;
        }

        AppTheme.ApplyToWindow(this, App.Settings.Theme);
        NativeMenuTheme.Apply(App.Settings.Theme);
        SyncTitleBarInsets();

        UiCopy.SetLanguage(UiLanguages.ResolveEffective(App.Settings.UiLanguage));
        _tray = new TrayService(DispatcherQueue, ShowFromTray, () => ShowPage("library"), ExitApp, () => _ = StartWithCountdownAsync(), () => _ = PauseAsync(), () => _ = StopAsync());
        _hotkeys.StartPressed += () => DispatcherQueue.TryEnqueue(() => _ = StartWithCountdownAsync());
        _hotkeys.PausePressed += () => DispatcherQueue.TryEnqueue(() => _ = PauseAsync());
        _hotkeys.StopPressed += () => DispatcherQueue.TryEnqueue(() => _ = StopAsync());
        _hotkeys.ScreenshotPressed += () => DispatcherQueue.TryEnqueue(() => _ = BeginScreenshotAsync());
        FillMonitors();
        FillDevices();
        LoadSettingsIntoUi();
        SettingsPage.SizeChanged += (_, _) => LocalizeFrameworkChrome();
        TryApplyHotkeys(silent: true);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => Poll();
        WatchSaveFolder();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                _tray.Attach(root.XamlRoot);
                ApplyWindowSize(540, 370);
                _centerOnLaunch = false;
                ApplyLanguage();
                SyncTitleBarInsets();
            };
            root.SizeChanged += (_, _) => SyncTitleBarInsets();
        }

        if (AppWindow is { } appWindow)
        {
            appWindow.Closing += OnClosing;
            var dispatcher = DispatcherQueue;
            appWindow.Changed += (_, _) =>
            {
                if (!_closing && !_closed) dispatcher.TryEnqueue(SyncTitleBarInsets);
            };
        }

        Activated += (_, _) => SyncTitleBarInsets();

        Closed += (_, _) =>
        {
            _closed = true;
            _updateTimer?.Stop();
            _updateLifetime.Cancel();
            _updateLifetime.Dispose();
            CloseDevicePreview();
            _libraryRefreshTimer?.Stop();
            _libraryRefresh?.Cancel();
            _pageProbe?.Cancel();
            _duplicateScan?.Cancel();
            _librarySearchDelay?.Stop();
            _successTimer?.Stop();
            App.LanServer.Jobs.Changed -= OnJobsChanged;
            App.LanServer.Dispose();
            if (_saveTimer?.IsRunning == true) FlushQueuedSettings();
            _timer.Stop();
            _bar?.Close();
            _hotkeys.Dispose();
            _tray.Dispose();
            _host.Dispose();
            _watcher?.Dispose();
        };
        if (!_compatibility.IsSupported)
        {
            ShowBanner(UiCopy.T("os.unsupported"), InfoBarSeverity.Error);
            StartButton.IsEnabled = false;
        }
        else
        {
            ReportLanStart(UiCopy.T("lan.start.fail"));
        }

        StartUpdateTimer();
        ApplyLibraryItemStretch();
        ShowPage("record");
        RefreshLibrary();
        App.LanServer.SessionCommand += HandleLanCommandAsync;
        App.LanServer.ApplyDesktopSettings = ApplyLanPreferencesAsync;
        App.LanServer.ListTargets = LanTargetCatalog.List;
        App.LanServer.CapturePreview = LanTargetCatalog.CapturePreview;
        App.LanServer.CaptureWebStill = LanTargetCatalog.CaptureWebStill;
        App.LanServer.CaptureWindowStill = LanTargetCatalog.CaptureWindowStill;
        App.LanServer.RecognizeWebStill = StillShotOcr.RecognizePngAsync;
        App.LanServer.IsRecordingSource = IsRecordingSource;
        App.LanServer.Jobs.Executor = ExecuteMediaJobAsync;
        App.LanServer.Jobs.Changed += OnJobsChanged;
        App.LanServer.SettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
        {
            UiCopy.SetLanguage(UiLanguages.ResolveEffective(App.Settings.UiLanguage));
            LoadSettingsIntoUi();
            AppTheme.ApplyToWindow(this, App.Settings.Theme);
            NativeMenuTheme.Apply(App.Settings.Theme);
            _tray.ApplyVisibility(App.Settings.HideTrayIcon);
            _tray.ApplyLanguage();
            if (HotkeyKey(Settings.Hotkeys) != _appliedHotkeys)
            {
                TryApplyHotkeys(silent: true);
            }

            ApplyLogonTask();
            ApplyLiveVolume();
            if (WatchSaveFolder())
            {
                RefreshLibrary();
            }
        });
    }

    private void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        CloseDevicePreview();
        if (_allowClose) return;
        args.Cancel = true;
        if (App.Settings.CloseToTray) ConcealWindow();
        else ExitApp();
    }

    public void RestoreFromSecondStart() => ShowFromTray();

    public static ImageSource? PosterSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return new BitmapImage(new Uri(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private AppSettings Settings
    {
        get => App.Settings;
        set => App.Settings = value;
    }

    private void SaveSettings()
    {
        _saveTimer?.Stop();
        App.SettingsStore.Save(Settings);
    }

    private void FlushQueuedSettings()
    {
        try { SaveSettings(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error);
            else System.Diagnostics.Trace.TraceWarning("Settings save failed: {0}", ex.Message);
        }
    }

    // Sliders and text boxes report every step, so their writes are coalesced.
    private void QueueSettingsSave()
    {
        if (_saveTimer is null)
        {
            _saveTimer = DispatcherQueue.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => FlushQueuedSettings();
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void ApplyLogonTask()
    {
        var enabled = Settings.Automation.StartAtLogon || Settings.LaunchToTray;
        if (_appliedLogonTask == enabled)
        {
            return;
        }

        _appliedLogonTask = enabled;
        var exe = Environment.ProcessPath ?? "";
        _logonTaskQueue = _logonTaskQueue.ContinueWith(_ => AutomationTaskService.Apply(enabled, exe), TaskScheduler.Default);
    }

    private static string HotkeyKey(HotkeySettings hotkeys)
        => $"{hotkeys.Enabled}|{hotkeys.Start}|{hotkeys.Pause}|{hotkeys.Stop}|{hotkeys.Screenshot}";

    private void ShowFromTray()
    {
        if (_session.Phase is SessionPhase.Recording or SessionPhase.Paused)
        {
            if (RecordingChrome.ShowBar(Settings.ShowRecordingBar, fromLan: false, Settings.SilentMode))
            {
                ShowBar();
            }

            return;
        }

        RevealWindow();
    }

    private void ConcealForRecording()
    {
        _hiddenForRecording = true;
        ConcealWindow();
    }

    private void ConcealWindow()
    {
        var pos = AppWindow.Position;
        if (pos.X > -8000 && pos.Y > -8000)
        {
            _restorePos = pos;
        }

        _windowConcealed = true;
        AppWindow.IsShownInSwitchers = false;
        SetCloaked(true);
        AppWindow.Move(new PointInt32(-32000, -32000));
    }

    private void RevealWindow()
    {
        _hiddenForRecording = false;
        _windowConcealed = false;
        SetCloaked(false);
        AppWindow.IsShownInSwitchers = true;
        if (_restorePos is { } pos)
        {
            try
            {
                AppWindow.Move(pos);
            }
            catch (ArgumentException)
            {
                // Keep the last accepted position.
            }
        }

        try
        {
            AppWindow.Show();
            Activate();
        }
        catch (ArgumentException)
        {
            Activate();
        }

        ApplySystemBackdrop();
    }

    private void SetCloaked(bool cloak)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var value = cloak ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 13, ref value, sizeof(int));
    }

    private void ExitApp()
    {
        if (!_closing && !_closed) _ = StopAsync(exit: true);
    }

    private async Task CloseAfterSavingAsync()
    {
        if (_closed || _closing) return;
        _closing = true;
        var remaining = App.LanServer.Jobs.DrainAsync();
        if (!remaining.IsCompleted)
        {
            if (_windowConcealed) RevealWindow();
            ShowBanner(UiCopy.T("rec.exit.jobs"), InfoBarSeverity.Informational);
            await remaining;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            _allowClose = true;
            Close();
        });
    }

    private void ShowPage(string tag)
    {
        if (_page == "settings" && tag != "settings" && !_loadingSettings)
        {
            try
            {
                PersistSettingsFromUi();
            }
            catch
            {
                // leaving the page still has to show the destination
            }
        }

        _page = tag;
        Grid.SetRow(BannerHost, tag == "library" ? 2 : 1);
        if (tag != "library")
        {
            _pageProbe?.Cancel();
            _duplicateScan?.Cancel();
        }
        RecordPage.Visibility = tag == "record" ? Visibility.Visible : Visibility.Collapsed;
        LibraryPage.Visibility = tag == "library" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = tag == "record" ? Visibility.Collapsed : Visibility.Visible;
        LibraryButton.Visibility = tag == "library" ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = tag == "settings" ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Text = tag switch
        {
            "library" => UiCopy.T("page.library"),
            "settings" => UiCopy.T("page.settings"),
            _ => UiCopy.T("page.record")
        };
        if (tag == "library")
        {
            ClosePreview();
            RefreshLibrary();
            ApplyWindowSize(880, 720);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, LocalizeFrameworkChrome);
        }
        else if (tag == "settings")
        {
            ApplyWindowSize(600, 680);
            DispatcherQueue.TryEnqueue(PlaceOverlayRects);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, LocalizeFrameworkChrome);
        }
        else
        {
            ApplyWindowSize(540, 370);
            UpdateIdleSummary();
        }
    }

    private void ApplyWindowSize(int widthDip, int heightDip)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1;
        try
        {
            AppWindow.Resize(new SizeInt32(Math.Max(1, (int)(widthDip * scale)), Math.Max(1, (int)(heightDip * scale))));
        }
        catch (ArgumentException)
        {
            // A cloaked window rejects the size until it is back on screen.
        }

        if (_centerOnLaunch)
        {
            CenterOnWorkArea();
        }

        SyncTitleBarInsets();
    }

    private void CenterOnWorkArea()
    {
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)
            ?? DisplayArea.Primary;
        var work = display.WorkArea;
        var size = AppWindow.Size;
        try
        {
            AppWindow.Move(new PointInt32(
                work.X + Math.Max(0, (work.Width - size.Width) / 2),
                work.Y + Math.Max(0, (work.Height - size.Height) / 2)));
        }
        catch (ArgumentException)
        {
            // A cloaked window rejects the move until it is back on screen.
        }
    }

    private void SyncTitleBarInsets()
    {
        // Close can raise Activated before Closed, with the native window already gone.
        if (_closing || _closed || TitleBarRightPad is null || AppWindow?.TitleBar is not { } bar)
        {
            return;
        }

        var scale = Content is FrameworkElement { XamlRoot.RasterizationScale: > 0 and var rootScale }
            ? rootScale
            : GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        var insetDip = Math.Max(bar.RightInset, 0) / scale;
        const double floorDip = 46 * 3;
        TitleBarRightPad.Width = Math.Max(insetDip, floorDip);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_page == "library" && LibraryViewer.Visibility == Visibility.Visible)
        {
            ClosePreview();
            return;
        }

        ShowPage("record");
    }

    private void LibraryNav_Click(object sender, RoutedEventArgs e) => ShowPage("library");
    private void SettingsNav_Click(object sender, RoutedEventArgs e) => ShowPage("settings");
    private void EmptyStart_Click(object sender, RoutedEventArgs e) => ShowPage("record");

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button)
        {
            return;
        }

        var tag = Convert.ToString(button.Tag);
        _mode = tag switch
        {
            "1" => CaptureMode.Region,
            "2" => CaptureMode.Window,
            "audio" => CaptureMode.AudioOnly,
            _ => CaptureMode.Display
        };
        Settings.LastMode = _mode == CaptureMode.AudioOnly ? CaptureMode.Display : _mode;
        Settings.Audio.AudioOnly = _mode == CaptureMode.AudioOnly;
        AudioOnlyBox.IsOn = _mode == CaptureMode.AudioOnly;
        if (_mode != CaptureMode.AudioOnly)
        {
            _target = new CaptureTarget { Mode = _mode };
        }

        SaveSettings();
        SyncModeButtons();
        ApplyQualityCeiling();
        if (_mode is CaptureMode.Region or CaptureMode.Window)
        {
            _ = PickTargetAsync();
        }
    }

    private void SyncModeButtons()
    {
        ModeFullButton.IsChecked = _mode == CaptureMode.Display;
        ModeRegionButton.IsChecked = _mode == CaptureMode.Region;
        ModeWindowButton.IsChecked = _mode == CaptureMode.Window;
        ModeAudioButton.IsChecked = _mode == CaptureMode.AudioOnly;
        PickTargetButton.Visibility = _mode is CaptureMode.Region or CaptureMode.Window
            ? Visibility.Visible
            : Visibility.Collapsed;
        HomeMonitorBox.Visibility = _mode == CaptureMode.Display ? Visibility.Visible : Visibility.Collapsed;
        PickTargetButton.Content = UiCopy.T("pick.target");
        UpdateIdleSummary();
    }

    private void UpdateIdleSummary()
    {
        if (StatusText is null || _session.Phase is not SessionPhase.Idle)
        {
            return;
        }

        var target = _mode switch
        {
            CaptureMode.Display => MonitorSummary(),
            CaptureMode.Region when _target.CropWidth > 0 => UiCopy.Tf("sum.region", _target.CropWidth, _target.CropHeight),
            CaptureMode.Region => UiCopy.T("sum.region.none"),
            CaptureMode.Window when !string.IsNullOrWhiteSpace(_target.WindowTitle) => UiCopy.Tf("sum.window", _target.WindowTitle!),
            CaptureMode.Window => UiCopy.T("sum.window.none"),
            CaptureMode.AudioOnly => UiCopy.T("sum.audio"),
            _ => UiCopy.T("sum.pick")
        };

        var system = (HomeSystemAudioBox?.IsOn ?? SystemAudioBox?.IsOn ?? Settings.Audio.CaptureSystem)
            ? UiCopy.T("sum.sys.on")
            : UiCopy.T("sum.sys.off");
        var mic = (HomeMicBox?.IsOn ?? MicBox?.IsOn ?? Settings.Audio.CaptureMicrophone)
            ? UiCopy.T("sum.mic.on")
            : UiCopy.T("sum.mic.off");
        UpdateIdleRemaining(target + "  ·  " + system + " · " + mic);
        var ready = _mode is CaptureMode.Display or CaptureMode.AudioOnly || _target.IsReady;
        StartButton.IsEnabled = _compatibility.IsSupported && ready;
        TrialButton.IsEnabled = StartButton.IsEnabled;
    }

    private string MonitorSummary()
    {
        var displays = DisplayCatalog.ListDisplays();
        var index = Settings.MonitorIndex;
        if (HomeMonitorBox?.SelectedItem is ComboBoxItem { Tag: int selected })
        {
            index = selected;
        }

        var display = displays.FirstOrDefault(d => d.Index == index) ?? displays.ElementAtOrDefault(index);
        if (display is not null)
        {
            return DisplayCaption(display);
        }

        return UiCopy.Tf("sum.display", "1");
    }

    private static string DisplayCaption(DisplayInfo display)
    {
        var name = display.DeviceName?.Trim();
        var generic = string.IsNullOrWhiteSpace(name)
            || name.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase);
        var body = generic
            ? $"{display.Index + 1}  {display.Width}x{display.Height}"
            : $"{display.Index + 1}  {name}  {display.Width}x{display.Height}";
        return UiCopy.Tf("sum.display", body);
    }

    private void ApplySystemBackdrop()
    {
        SystemBackdrop = null;
        SystemBackdrop = new MicaBackdrop();
        AppTheme.ApplyToWindow(this, App.Settings.Theme);
        NativeMenuTheme.Apply(App.Settings.Theme);
    }

    private static string ModeLabel(CaptureMode mode) => mode switch
    {
        CaptureMode.Region => UiCopy.T("home.mode.region"),
        CaptureMode.Window => UiCopy.T("home.mode.window"),
        CaptureMode.AudioOnly => UiCopy.T("home.mode.audio"),
        _ => UiCopy.T("home.mode.display")
    };

    private void HomeQuick_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        Settings.Audio.CaptureSystem = HomeSystemAudioBox.IsOn;
        Settings.Audio.CaptureMicrophone = HomeMicBox.IsOn;
        SystemAudioBox.IsOn = HomeSystemAudioBox.IsOn;
        MicBox.IsOn = HomeMicBox.IsOn;
        SaveSettings();
        UpdateIdleSummary();
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartWithCountdownAsync();
    private async void Screenshot_Click(object sender, RoutedEventArgs e) => await BeginScreenshotAsync();
    private void CancelCountdown_Click(object sender, RoutedEventArgs e)
    {
        _countdownCanceled = true;
        if (_commands.Busy) _ = StopAsync();
    }
    private async void Pause_Click(object sender, RoutedEventArgs e) => await PauseAsync();
    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopAsync();
    private async void PickTarget_Click(object sender, RoutedEventArgs e) => await PickTargetAsync();

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _successTimer;

    private void ShowBanner(string? text, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        _successTimer?.Stop();
        Grid.SetRow(BannerHost, _page == "library" ? 2 : 1);
        var open = !string.IsNullOrWhiteSpace(text);
        HomeInfoBar.Message = text ?? "";
        HomeInfoBar.Severity = severity;
        HomeInfoBar.IsOpen = open;
        BannerHost.Visibility = HomeInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open && severity == InfoBarSeverity.Success)
        {
            if (_successTimer is null)
            {
                _successTimer = DispatcherQueue.CreateTimer();
                _successTimer.Interval = TimeSpan.FromSeconds(4);
                _successTimer.IsRepeating = false;
                _successTimer.Tick += (_, _) =>
                {
                    if (!_closed && HomeInfoBar.Severity == InfoBarSeverity.Success) ShowBanner(null);
                };
            }
            _successTimer.Start();
        }
    }

    private void HomeInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!sender.IsOpen) BannerHost.Visibility = HomeInfoBar.Visibility = Visibility.Collapsed;
    }

    private Task ApplyLanPreferencesAsync(AppSettings updated)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_closed || _closing || updated.Hotkeys is null)
                    throw new InvalidOperationException(CoreText.T("session.busy"));
                updated.CheckForUpdates = Settings.CheckForUpdates;
                updated.LastUpdateCheck = Settings.LastUpdateCheck;
                updated.Lan = Settings.Lan;
                CommitPreferences(updated);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        })) done.SetException(new InvalidOperationException(CoreText.T("session.busy")));
        return done.Task;
    }

    private void CommitPreferences(AppSettings updated)
    {
        if (HotkeyKey(updated.Hotkeys) != _appliedHotkeys)
        {
            _hotkeys.Apply(updated.Hotkeys, () => App.SettingsStore.Save(updated));
            RememberHotkeys(updated.Hotkeys);
        }
        else App.SettingsStore.Save(updated);
        _saveTimer?.Stop();
        Settings = updated;
    }

    private void RememberHotkeys(HotkeySettings keys)
    {
        _lastHotkeys = keys with { };
        _appliedHotkeys = HotkeyKey(keys);
        HotkeyErrorText.Text = "";
    }

    private void TryApplyHotkeys(bool silent)
    {
        try
        {
            var startup = _lastHotkeys is null;
            _hotkeys.Apply(Settings.Hotkeys, startup ? null : SaveSettings, startup);
            RememberHotkeys(Settings.Hotkeys);
        }
        catch (Exception ex)
        {
            if (_lastHotkeys is null) RememberHotkeys(Settings.Hotkeys);
            else
            {
                Settings.Hotkeys = _lastHotkeys with { };
                var loading = _loadingSettings;
                _loadingSettings = true;
                try
                {
                    HotkeyEnabledBox.IsOn = _lastHotkeys.Enabled;
                    StartHotkeyBox.Text = _lastHotkeys.Start;
                    PauseHotkeyBox.Text = _lastHotkeys.Pause;
                    StopHotkeyBox.Text = _lastHotkeys.Stop;
                    ScreenshotHotkeyBox.Text = _lastHotkeys.Screenshot;
                }
                finally { _loadingSettings = loading; }
                QueueSettingsSave();
            }
            HotkeyErrorText.Text = ex.Message;
            if (!silent) ShowBanner(ex.Message, InfoBarSeverity.Warning);
        }
    }
}
