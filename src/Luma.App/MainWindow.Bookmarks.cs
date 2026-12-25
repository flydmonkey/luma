using Luma.App.Services;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Playback;

namespace Luma.App;

public sealed partial class MainWindow
{
    private async Task<string> AddRecordingBookmarkAsync()
    {
        // Keep the path and encoded time from one host snapshot, even if a segment rolls over next.
        var status = _session.GetStatus();
        if (_busy || _commands.StopRequested || status.OutputLost || string.IsNullOrWhiteSpace(status.OutputPath)
            || status.Phase is not (SessionPhase.Recording or SessionPhase.Paused))
            throw new InvalidOperationException(UiCopy.T("bookmarks.wait"));
        try
        {
            var mark = await RecordingBookmarks.AddAsync(status);
            return UiCopy.Tf("bookmarks.added", mark.Timecode);
        }
        catch (Exception ex) { throw new InvalidOperationException(UiCopy.Tf("bookmarks.error", ex.Message), ex); }
    }

    private async void AddBookmark_Click(object sender, RoutedEventArgs e)
    {
        BookmarkButton.IsEnabled = false;
        try { ShowBanner(await AddRecordingBookmarkAsync(), InfoBarSeverity.Success); }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
        finally { BookmarkButton.IsEnabled = true; }
    }

    private async void PreviewBookmarks_Click(object sender, RoutedEventArgs e)
    {
        if (_previewPath is not { } path || PreviewPlayer.MediaPlayer is not { } player) return;
        if (_previewVersion is not { } version)
        {
            ShowBanner(CoreText.F("job.changed", Path.GetFileName(path)), InfoBarSeverity.Warning);
            return;
        }
        var resume = false;
        try
        {
            var playback = player.PlaybackSession;
            resume = playback.PlaybackState == MediaPlaybackState.Playing;
            player.Pause();
            var current = playback.Position;
            var original = await Task.Run(() => RecordingBookmarks.Read(path, version));
            if (_previewPath != path || _previewVersion != version) return;
            var selected = await EditBookmarksAsync(path, version, original, current, playback.CanSeek);
            if (selected is { } position && _previewPath == path && _previewVersion == version)
            {
                var duration = playback.NaturalDuration;
                playback.Position = duration > TimeSpan.Zero && position >= duration
                    ? TimeSpan.FromTicks(duration.Ticks - 1) : position;
                resume = true;
            }
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
        finally
        {
            if (!_closed && resume && _previewPath == path && _previewVersion == version)
            {
                try { player.Play(); }
                catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Warning); }
            }
        }
    }

    private async Task<TimeSpan?> EditBookmarksAsync(string path, MediaFingerprint version,
        IReadOnlyList<RecordingBookmark> original, TimeSpan current, bool canSeek)
    {
        var rows = new StackPanel { Spacing = 8 };
        var fields = new List<(RecordingBookmark Mark, TextBox Label)>();
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .8 };
        var error = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var here = new RecordingBookmark(current);
        var add = new Button { Content = UiCopy.Tf("bookmarks.current", here.Timecode) };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(add);
        content.Children.Add(hint);
        content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 300 });
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Content = content, Title = UiCopy.T("bookmarks.title"),
            PrimaryButtonText = UiCopy.T("bookmarks.save"), CloseButtonText = UiCopy.T("settings.cancel")
        };
        TimeSpan? target = null;
        var saving = false;

        async Task<bool> SaveAsync()
        {
            if (saving) return false;
            saving = true;
            try
            {
                var updated = fields.Select(field => field.Mark with { Title = field.Label.Text.Trim() }).ToArray();
                await Task.Run(() =>
                {
                    if (updated.SequenceEqual(original)) version.Verify(path);
                    else RecordingBookmarks.Save(path, version, updated);
                });
                return true;
            }
            catch (Exception ex)
            {
                error.Text = UiCopy.Tf("bookmarks.error", ex.Message);
                error.Visibility = Visibility.Visible;
                return false;
            }
            finally { saving = false; }
        }

        void UpdateControls()
        {
            add.IsEnabled = fields.All(field => field.Mark.Position != current);
            hint.Text = fields.Count == 0 ? UiCopy.T("bookmarks.empty") : canSeek ? UiCopy.T("bookmarks.hint") : "";
        }

        TextBox Insert(RecordingBookmark mark, int index)
        {
            var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 8, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var jump = new Button { Content = mark.Timecode, IsEnabled = canSeek, FontSize = 13 };
            var label = new TextBox
            {
                Text = mark.Title, PlaceholderText = UiCopy.T("bookmarks.label"), MaxLength = RecordingBookmarks.TitleLimit
            };
            var remove = new Button { Content = new SymbolIcon(Symbol.Delete), Padding = new Thickness(8, 5, 8, 5) };
            var jumpText = UiCopy.Tf("bookmarks.jump", mark.Timecode);
            ToolTipService.SetToolTip(jump, jumpText);
            ToolTipService.SetToolTip(remove, UiCopy.T("lib.delete"));
            AutomationProperties.SetName(jump, jumpText);
            AutomationProperties.SetName(label, $"{mark.Timecode} {UiCopy.T("bookmarks.label")}");
            AutomationProperties.SetName(remove, $"{UiCopy.T("lib.delete")} {mark.Timecode}");
            Grid.SetColumn(label, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(jump);
            row.Children.Add(label);
            row.Children.Add(remove);
            rows.Children.Insert(index, row);
            fields.Insert(index, (mark, label));
            remove.Click += (_, _) =>
            {
                if (saving) return;
                rows.Children.Remove(row);
                fields.Remove((mark, label));
                UpdateControls();
            };
            jump.Click += async (_, _) =>
            {
                if (!await SaveAsync()) return;
                target = mark.Position;
                dialog.Hide();
            };
            return label;
        }

        foreach (var mark in original) Insert(mark, fields.Count);
        UpdateControls();
        add.Click += (_, _) =>
        {
            if (saving) return;
            var index = fields.FindIndex(field => field.Mark.Position > current);
            var label = Insert(here, index < 0 ? fields.Count : index);
            UpdateControls();
            label.Focus(FocusState.Programmatic);
            label.StartBringIntoView();
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var pending = args.GetDeferral();
            try { args.Cancel = !await SaveAsync(); }
            finally { pending.Complete(); }
        };
        dialog.Closing += (_, args) => { if (saving) args.Cancel = true; };
        await dialog.ShowAsync();
        return target;
    }
}
