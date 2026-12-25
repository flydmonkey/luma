using Luma.App.Services;
using Luma.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Luma.App;

public sealed partial class MainWindow
{
    private TrialRecording? _trial;
    private ContentDialog? _trialReview;

    private async void Trial_Click(object sender, RoutedEventArgs e) => await StartAsync(trial: true);

    private async void DevicePreview_Click(object sender, RoutedEventArgs e)
    {
        try { await ShowDevicePreviewAsync(); }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    // The encoded clock excludes pauses. A stalled encoder still has a wall-clock limit.
    private async Task StopTrialWhenDueAsync(TrialRecording take)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (_trial == take && !_closed)
        {
            await Task.Delay(100);
            if (_trial != take || _closed || _commands.Operation == RecordingOperation.Stopping) return;
            if (_session.Phase == SessionPhase.Paused) { deadline.Restart(); continue; }
            if (_session.Phase != SessionPhase.Recording) return;
            if (_session.GetStatus().EncodedDuration < TrialRecording.Length &&
                deadline.Elapsed < TrialRecording.Length + TimeSpan.FromSeconds(2)) continue;
            await StopAsync();
            return;
        }
    }

    private async Task FinishTrialAsync(TrialRecording take, RecordingResult result)
    {
        HideBar();
        if (_hiddenForRecording && !_commands.ExitRequested) RevealWindow();
        HideBusyMask();
        SetRecordingUi(false);
        take.Open(result.OutputPath);
        var notice = string.Join(" ", new[] { _sessionNotice, result.Status.Warning }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        _sessionNotice = null;
        var keep = !_commands.ExitRequested && await ReviewTrialAsync(result.OutputPath, notice);
        var saved = await Task.Run(() => take.Finish(keep));
        if (saved is not null)
        {
            _lastFile = saved;
            await IndexRecordingAsync(new RecordingResult
            {
                OutputPath = saved, Duration = result.Duration, Status = result.Status,
                Verified = result.Verified, MovFallback = result.MovFallback
            });
            RefreshLibrary();
            ShowBanner(UiCopy.Tf("trial.saved", Path.GetFileName(saved)) + " " + notice,
                result.Verified && !result.MovFallback ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        else
        {
            _lastFile = null;
            ShowBanner(null);
        }
    }

    private async Task<bool> ReviewTrialAsync(string path, string notice)
    {
        var oldSize = AppWindow.Size;
        using var source = MediaSource.CreateFromUri(new Uri(path));
        using var player = new MediaPlayer();
        ApplyWindowSize(620, 580);
        var video = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true, Height = path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) ? 112 : 248,
            MinWidth = 360, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        video.SetMediaPlayer(player);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = notice, MaxLines = 3 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(video);
        panel.Children.Add(message);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = UiCopy.T("trial.review"), Content = panel,
            PrimaryButtonText = UiCopy.T("trial.keep"),
            CloseButtonText = UiCopy.T("trial.discard"),
            DefaultButton = ContentDialogButton.Primary
        };
        _trialReview = dialog;
        try
        {
            var dispatcher = DispatcherQueue;
            player.MediaFailed += (_, _) => dispatcher.TryEnqueue(() =>
            {
                if (_trialReview == dialog) message.Text = UiCopy.T("lib.no.preview") + " " + notice;
            });
            player.Source = source;
            dialog.Opened += (_, _) => player.Play();
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _trialReview = null;
            player.Pause();
            video.SetMediaPlayer(null);
            player.Source = null;
            if (!_closed && !_closing && !_windowConcealed) AppWindow.Resize(oldSize);
        }
    }
}
