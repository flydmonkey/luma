using Luma.App.Services;
using Luma.App.Views;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Luma.App;

public sealed partial class MainWindow
{
    private async Task ShowTrimTimelineAsync(string path)
    {
        if (_closed || !TrimBarButton.IsEnabled) return;
        if (FfmpegLocator.Find() is null)
        {
            ShowBanner(UiCopy.T("lib.noffmpeg"), InfoBarSeverity.Warning);
            return;
        }

        using var lifetime = new CancellationTokenSource();
        void CancelOnClose(object sender, WindowEventArgs args) => lifetime.Cancel();
        Closed += CancelOnClose;
        TrimBarButton.IsEnabled = false;
        var preview = PreviewPlayer.MediaPlayer;
        var original = _previewVersion;
        var resume = false;
        MediaJobRequest? export = null;
        try
        {
            var source = _previewPath == path
                ? original ?? throw new IOException(CoreText.F("job.changed", Path.GetFileName(path)))
                : MediaFingerprint.Capture(path);
            source.Verify(path);
            var session = _previewPath == path ? preview?.PlaybackSession : null;
            resume = session?.PlaybackState == MediaPlaybackState.Playing;
            if (resume) preview!.Pause();
            var position = session?.Position ?? TimeSpan.Zero;
            var duration = session?.NaturalDuration ?? TimeSpan.Zero;
            if (duration <= TimeSpan.Zero)
                duration = await MediaProbe.TryDurationAsync(path, lifetime.Token);
            if (duration < TimeSpan.FromMilliseconds(1)) throw new InvalidOperationException(UiCopy.T("lib.details.fail"));

            var range = new TrimSelection(duration);
            IReadOnlyList<RecordingBookmark> marks;
            try
            {
                marks = await Task.Run(() => RecordingBookmarks.Read(path, source)
                    .Where(mark => mark.Position <= range.Duration).ToArray(), lifetime.Token);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                source.Verify(path);
                marks = []; // an invalid optional bookmark file must not prevent editing the media
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (await EditTrimSelectionAsync(path, range, position, marks, lifetime.Token) && !_closed)
            {
                source.Verify(path);
                export = new("trim", [path], Start: range.Start, End: range.End, ExpectedSource: source);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error); }
        finally
        {
            Closed -= CancelOnClose;
            lifetime.Cancel();
            if (!_closed)
            {
                TrimBarButton.IsEnabled = true;
                if (resume && _previewVersion == original && _previewPath == path)
                {
                    try { preview?.Play(); }
                    catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Warning); }
                }
            }
        }
        if (export is not null && !_closed) await RunJob(UiCopy.T("lib.trimming"), export);
    }

    private async Task<bool> EditTrimSelectionAsync(string path, TrimSelection selection, TimeSpan initial,
        IReadOnlyList<RecordingBookmark> marks, CancellationToken token)
    {
        var audio = path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
        using var previews = CancellationTokenSource.CreateLinkedTokenSource(token);
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
        using var source = MediaSource.CreateFromStorageFile(file);
        using var player = new MediaPlayer { AutoPlay = false };
        var session = player.PlaybackSession;
        var video = new MediaPlayerElement
        {
            Height = 184, AreTransportControlsEnabled = false, Stretch = Stretch.Uniform,
            Visibility = audio ? Visibility.Collapsed : Visibility.Visible
        };
        video.SetMediaPlayer(player);
        var track = new TrimTrack(selection, marks);
        var play = new Button { Content = UiCopy.T("timeline.play"), IsEnabled = false };
        var loop = new CheckBox { Content = UiCopy.T("timeline.loop"), MinWidth = 0 };
        var readout = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var start = TimeBox("timeline.start", selection.Start);
        var end = TimeBox("timeline.end", selection.End);
        var setIn = new Button { Content = UiCopy.T("timeline.in"), VerticalAlignment = VerticalAlignment.Bottom };
        var setOut = new Button { Content = UiCopy.T("timeline.out"), VerticalAlignment = VerticalAlignment.Bottom };
        var bookmarks = new ComboBox
        {
            PlaceholderText = UiCopy.T("bookmarks.title"), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = marks.Select(mark => $"{mark.Timecode}   {mark.Title}".TrimEnd()).ToArray(),
            Visibility = marks.Count > 0 ? Visibility.Visible : Visibility.Collapsed
        };
        AutomationProperties.SetName(bookmarks, UiCopy.T("bookmarks.title"));
        var length = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        var hint = new TextBlock { FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 10, Width = 454 };
        panel.Children.Add(video);
        panel.Children.Add(Row((play, false), (loop, false), (readout, true)));
        panel.Children.Add(track.Root);
        panel.Children.Add(Row((start, true), (setIn, false), (end, true), (setOut, false)));
        panel.Children.Add(Row((bookmarks, true), (length, false)));
        panel.Children.Add(hint);
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.trim"), XamlRoot = Content.XamlRoot,
            Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
            PrimaryButtonText = UiCopy.T("lib.export"), CloseButtonText = UiCopy.T("common.cancel")
        };
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(40);
        var ready = false;
        var failed = false;
        var playing = false;
        var syncing = false;
        var closing = false;
        var valid = true;
        var pendingSeek = 0L;

        void UpdateControls()
        {
            play.Content = UiCopy.T(playing ? "home.pause" : "timeline.play");
            play.IsEnabled = ready && valid;
            dialog.IsPrimaryButtonEnabled = valid;
            length.Text = UiCopy.Tf("timeline.duration", TrimSelection.Format(selection.Length));
            hint.Text = UiCopy.T(!valid ? "timeline.invalid" : failed ? "lib.no.preview" : "timeline.hint");
        }
        void ShowPosition(TimeSpan time)
        {
            track.SetCursor(time);
            readout.Text = $"{TrimSelection.Format(track.Cursor)} / {TrimSelection.Format(selection.Duration)}";
        }
        void Unavailable()
        {
            if (closing) return;
            timer.Stop();
            ready = playing = false;
            failed = true;
            UpdateControls();
        }
        void Pause()
        {
            timer.Stop();
            if (!playing) return;
            playing = false;
            try { player.Pause(); }
            catch (Exception) { Unavailable(); }
            UpdateControls();
        }
        void Seek(TimeSpan time)
        {
            ShowPosition(time);
            if (!ready || closing) return;
            try
            {
                session.Position = track.Cursor == selection.Duration ? track.Cursor - TimeSpan.FromTicks(1) : track.Cursor;
                pendingSeek = Environment.TickCount64 + 250;
            }
            catch (Exception) { Unavailable(); }
        }
        void PlayFrom(TimeSpan time)
        {
            Seek(time);
            if (!ready || closing) return;
            try
            {
                player.Play();
                playing = true;
                timer.Start();
                UpdateControls();
            }
            catch (Exception) { Unavailable(); }
        }
        void EndPlayback()
        {
            if (!playing || closing) return;
            if (loop.IsChecked == true) PlayFrom(selection.Start);
            else { Pause(); Seek(selection.End); }
        }
        void SyncFields()
        {
            syncing = true;
            start.Text = TrimSelection.Format(selection.Start);
            end.Text = TrimSelection.Format(selection.End);
            syncing = false;
            valid = true;
            UpdateControls();
        }
        void EditTime(object sender, TextChangedEventArgs args)
        {
            if (syncing || closing) return;
            if (valid && start.Text == TrimSelection.Format(selection.Start) && end.Text == TrimSelection.Format(selection.End))
                return; // WinUI may deliver TextChanged after a drag has synchronized both fields.
            Pause();
            valid = TrimSelection.TryParse(start.Text, out var from) && TrimSelection.TryParse(end.Text, out var to)
                && selection.TrySet(from, to);
            if (valid) Seek(ReferenceEquals(sender, start) ? selection.Start : selection.End);
            UpdateControls();
        }
        void SetBoundary(bool first)
        {
            Pause();
            var time = selection.Drag(first, track.Cursor.Ticks / (double)selection.Duration.Ticks);
            SyncFields();
            Seek(time);
        }

        track.Scrubbed += (time, changed) =>
        {
            Pause();
            if (changed) SyncFields();
            Seek(time);
        };
        setIn.Click += (_, _) => SetBoundary(true);
        setOut.Click += (_, _) => SetBoundary(false);
        start.TextChanged += EditTime;
        end.TextChanged += EditTime;
        bookmarks.SelectionChanged += (_, _) =>
        {
            if (bookmarks.SelectedIndex < 0) return;
            Pause();
            Seek(marks[bookmarks.SelectedIndex].Position);
            bookmarks.SelectedIndex = -1;
        };
        play.Click += (_, _) =>
        {
            if (playing) Pause();
            else PlayFrom(track.Cursor >= selection.Start && track.Cursor < selection.End ? track.Cursor : selection.Start);
        };
        timer.Tick += (_, _) =>
        {
            if (closing || !playing) return;
            try
            {
                var current = session.Position;
                if (current >= selection.End && Environment.TickCount64 >= pendingSeek) EndPlayback();
                else if (current >= selection.Start && current < selection.End)
                {
                    pendingSeek = 0;
                    ShowPosition(current);
                }
            }
            catch (Exception) { Unavailable(); }
        };
        var dispatcher = DispatcherQueue;
        player.MediaOpened += (_, _) => dispatcher.TryEnqueue(() =>
        {
            if (closing) return;
            if (!session.CanSeek) { Unavailable(); return; }
            ready = true;
            Seek(track.Cursor);
            UpdateControls();
        });
        player.MediaFailed += (_, _) => dispatcher.TryEnqueue(Unavailable);
        player.MediaEnded += (_, _) => dispatcher.TryEnqueue(EndPlayback);
        ShowPosition(initial);
        UpdateControls();
        Task frames = Task.CompletedTask;
        dialog.Opened += (_, _) =>
        {
            if (!audio) frames = track.PopulateAsync(path, previews.Token);
        };
        dialog.Closing += (_, _) =>
        {
            closing = true;
            timer.Stop();
            previews.Cancel();
        };
        using var close = token.Register(() => dispatcher.TryEnqueue(() => { if (!closing) dialog.Hide(); }));
        try
        {
            player.Source = source;
            return await dialog.ShowAsync() == ContentDialogResult.Primary && valid && !token.IsCancellationRequested;
        }
        finally
        {
            closing = true;
            timer.Stop();
            previews.Cancel();
            try
            {
                player.Pause();
                video.SetMediaPlayer(null);
                player.Source = null;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
                // The native player may already have closed with its window.
            }
            await frames;
        }

        static TextBox TimeBox(string key, TimeSpan value) => new()
        {
            Header = UiCopy.T(key), Text = TrimSelection.Format(value), FontSize = 13,
            FontFamily = new FontFamily("Consolas"), MaxLength = 20, IsSpellCheckEnabled = false
        };
        static Grid Row(params (FrameworkElement Element, bool Stretch)[] items)
        {
            var row = new Grid { ColumnSpacing = 8 };
            foreach (var (element, stretch) in items)
            {
                Grid.SetColumn(element, row.ColumnDefinitions.Count);
                row.ColumnDefinitions.Add(new ColumnDefinition
                    { Width = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                row.Children.Add(element);
            }
            return row;
        }
    }
}
