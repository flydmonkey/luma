using Luma.App.Services;
using Luma.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource _updateLifetime = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _updateTimer;
    private Version? _availableVersion;
    private bool _checking;

    private void StartUpdateTimer()
    {
        _updateTimer = DispatcherQueue.CreateTimer();
        _updateTimer.Interval = TimeSpan.FromHours(1);
        _updateTimer.Tick += (_, _) => _ = CheckReleaseAsync(false);
        _updateTimer.Start();
        _ = CheckReleaseAsync(false);
    }

    private void LocalizeUpdates()
    {
        AutoUpdateCard.Header = UiCopy.T("updates.auto");
        AutoUpdateCard.Description = UiCopy.T("updates.hint");
        UpdateCard.Header = UiCopy.T("updates.check");
        UpdateButton.Content = UiCopy.T(_availableVersion == null ? "updates.check" : "updates.open");
        UpdateCard.Description = _availableVersion == null ? "" : UiCopy.Tf("updates.new", _availableVersion);
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_availableVersion is null) await CheckReleaseAsync(true);
        else
        {
            try
            {
                if (!await Launcher.LaunchUriAsync(ReleaseCheck.Releases)) UpdateCard.Description = ReleaseCheck.Releases.AbsoluteUri;
            }
            catch (Exception) { UpdateCard.Description = ReleaseCheck.Releases.AbsoluteUri; }
        }
    }

    private void AutoUpdate_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        Settings.CheckForUpdates = AutoUpdateSwitch.IsOn;
        try { SaveSettings(); }
        catch (Exception ex)
        {
            Settings.CheckForUpdates = !AutoUpdateSwitch.IsOn;
            _loadingSettings = true;
            AutoUpdateSwitch.IsOn = Settings.CheckForUpdates;
            _loadingSettings = false;
            ShowBanner(ex.Message, InfoBarSeverity.Error);
            return;
        }
        if (Settings.CheckForUpdates) _ = CheckReleaseAsync(false);
    }

    private async Task CheckReleaseAsync(bool manual)
    {
        if (_checking || _closing || _closed || (!manual && !ReleaseCheck.Due(Settings, DateTimeOffset.UtcNow))) return;
        _checking = true;
        UpdateButton.IsEnabled = false;
        try
        {
            Settings.LastUpdateCheck = DateTimeOffset.UtcNow;
            SaveSettings();
            var latest = await ReleaseCheck.LatestAsync(_updateLifetime.Token);
            if (_closed || _closing || (!manual && !Settings.CheckForUpdates)) return;
            var current = Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));
            _availableVersion = latest > current ? latest : null;
            LocalizeUpdates();
            if (_availableVersion == null) UpdateCard.Description = UiCopy.T("updates.latest");
            else if (!manual && !_busy && !HomeInfoBar.IsOpen)
                ShowBanner(UiCopy.Tf("updates.new", latest));
        }
        catch (Exception)
        {
            if (!_closed && !_closing) UpdateCard.Description = UiCopy.T("updates.failed");
        }
        finally
        {
            _checking = false;
            if (!_closed && !_closing) UpdateButton.IsEnabled = true;
        }
    }
}
