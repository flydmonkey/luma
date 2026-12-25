using Luma.App.Services;
using Luma.Core.Library;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private Action? _refreshJobCenter;

    private async void JobCenter_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshJobCenter is not null) return;
        var queue = App.LanServer.Jobs;
        var filter = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var labels = new[] { "job.running", "job.waiting", "job.history" };
        foreach (var _ in labels) filter.Items.Add(new ComboBoxItem());
        var rows = new StackPanel { Spacing = 16 };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(filter);
        content.Children.Add(new ScrollViewer { Content = rows, Height = 330 });
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Content = content,
            Title = UiCopy.T("job.center"), CloseButtonText = UiCopy.T("common.close")
        };

        // Preserve focus and text selection while progress events arrive.
        var previous = Array.Empty<string>();
        var updates = new List<Action<MediaJobView>>();
        void Refresh()
        {
            var active = queue.Active();
            IReadOnlyList<MediaJobView>[] groups =
            [
                active.Where(job => job.Status == "running").ToArray(),
                active.Where(job => job.Status == "queued").ToArray(),
                queue.Recent()
            ];
            for (var i = 0; i < labels.Length; ++i)
                ((ComboBoxItem)filter.Items[i]).Content = $"{UiCopy.T(labels[i])} ({groups[i].Count})";
            var selected = groups[Math.Max(0, filter.SelectedIndex)];
            if (rows.Children.Count == 0 || !previous.SequenceEqual(selected.Select(job => job.Id)))
            {
                previous = selected.Select(job => job.Id).ToArray();
                rows.Children.Clear();
                updates.Clear();
                if (selected.Count == 0) rows.Children.Add(new TextBlock { Text = UiCopy.T("job.empty"), Opacity = .7 });
                foreach (var job in selected) updates.Add(AddJobRow(rows, job));
            }
            for (var i = 0; i < selected.Count; ++i) updates[i](selected[i]);
        }

        filter.SelectedIndex = queue.Active().Count > 0 ? 0 : 2;
        filter.SelectionChanged += (_, _) => Refresh();
        try
        {
            _refreshJobCenter = Refresh;
            Refresh();
            await dialog.ShowAsync();
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
        finally { _refreshJobCenter = null; }
    }

    private Action<MediaJobView> AddJobRow(StackPanel rows, MediaJobView job)
    {
        var active = job.Status is "queued" or "running";
        var path = job.Result ?? job.SourcePath;
        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 10, 0) };
        rows.Children.Add(panel);
        var title = new TextBlock
        {
            Text = $"{UiCopy.T("lib." + job.Kind)}  ·  {Path.GetFileName(path) ?? job.FileName}",
            TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        if (path is not null) ToolTipService.SetToolTip(title, path);
        panel.Children.Add(title);
        var indicator = new TextBlock { FontSize = 13, Opacity = .8, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(indicator);
        var bar = new ProgressBar { Maximum = 1 };
        if (job.Status == "running") panel.Children.Add(bar);
        if (!string.IsNullOrWhiteSpace(job.Error))
        {
            var error = new TextBox
            {
                Text = job.Error, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true, MaxHeight = 104, FontSize = 12
            };
            ScrollViewer.SetVerticalScrollBarVisibility(error, ScrollBarVisibility.Auto);
            panel.Children.Add(error);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (path is not null)
        {
            var locate = new Button { Content = UiCopy.T("job.locate") };
            locate.Click += (_, _) =>
            {
                if (!File.Exists(path))
                {
                    indicator.Text = UiCopy.T("lib.rename.missing");
                    locate.IsEnabled = false;
                    return;
                }
                try { ProcessStart(path); }
                catch (Exception ex) { indicator.Text = ex.Message; }
            };
            actions.Children.Add(locate);
        }
        if (job.CanRetry)
        {
            var retry = new Button { Content = UiCopy.T(job.ReplacesSource ? "job.retryReplace" : "job.retry") };
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            retry.Click += async (_, _) =>
            {
                retry.IsEnabled = false;
                feedback.Visibility = Visibility.Visible;
                try
                {
                    var ticket = App.LanServer.Jobs.Retry(job.Id);
                    feedback.Text = UiCopy.T("job.waiting");
                    var result = await ticket.Completion;
                    if (!_closed && result.Status == "done") RefreshLibrary();
                }
                catch (Exception ex)
                {
                    feedback.Text = ex.Message;
                    retry.IsEnabled = true;
                }
            };
            actions.Children.Add(retry);
            panel.Children.Add(feedback);
        }
        if (active)
        {
            var cancel = new Button { Content = UiCopy.T("common.cancel") };
            cancel.Click += (_, _) =>
            {
                cancel.IsEnabled = false;
                App.LanServer.Jobs.Cancel(job.Id);
            };
            actions.Children.Add(cancel);
        }
        panel.Children.Add(actions);
        return updated =>
        {
            var details = new List<string> { UiCopy.T("job." + (updated.Status == "queued" ? "waiting" : updated.Status)) };
            bar.IsIndeterminate = updated.Progress is null;
            bar.Value = updated.Progress ?? 0;
            if (updated.Progress is double progress) details.Add(progress.ToString("P0"));
            if (active && updated.RemainingSeconds is > 0)
                details.Add(UiCopy.Tf("job.eta", Math.Ceiling(updated.RemainingSeconds.Value)));
            indicator.Text = string.Join("  ·  ", details);
        };
    }

    private async void MediaDetails_Click(object sender, RoutedEventArgs e)
    {
        var path = ReferenceEquals(sender, PreviewDetailsButton) ? _previewPath : SelectedItem()?.Path;
        if (path is null || !File.Exists(path))
        {
            ShowBanner(UiCopy.T("lib.rename.missing"), InfoBarSeverity.Warning);
            return;
        }
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var indicator = new ProgressBar { IsIndeterminate = true };
        panel.Children.Add(indicator);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = UiCopy.T("lib.details"),
            CloseButtonText = UiCopy.T("common.close"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 390 }
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var showing = dialog.ShowAsync();
            dialog.Closing += (_, _) => cancellation.Cancel();
            try
            {
                var info = await MediaDetails.ReadAsync(path, cancellation.Token);
                AddDetails(panel, info);
            }
            catch (Exception)
            {
                panel.Children.Add(new TextBlock { Text = UiCopy.T("lib.details.fail"), TextWrapping = TextWrapping.Wrap });
            }
            indicator.Visibility = Visibility.Collapsed;
            await showing;
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    private static void AddDetails(StackPanel panel, MediaDetails info)
    {
        void Field(string label, string value)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, Opacity = .75, TextWrapping = TextWrapping.Wrap });
            var text = new TextBlock { Text = value, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            panel.Children.Add(row);
        }

        Field(UiCopy.T("lib.col.duration"), info.Duration > TimeSpan.Zero
            ? $"{(int)info.Duration.TotalHours:00}:" + info.Duration.ToString(@"mm\:ss\.fff") : "—");
        Field(UiCopy.T("lib.bitrate"), info.Kbps > 0 ? $"{info.Kbps:N0} kb/s" : "—");
        if (info.VideoCodec.Length > 0)
        {
            Field(UiCopy.T("lib.resolution"), info.Width > 0 ? $"{info.Width} × {info.Height}" : "—");
            Field(UiCopy.T("settings.fps"), info.Fps > 0 ? $"{info.Fps:0.###} fps" : "—");
            Field(UiCopy.T("lib.codec"), info.VideoCodec);
            Field(UiCopy.T("lib.encoder"), string.IsNullOrWhiteSpace(info.Encoder) ? "—" : info.Encoder);
        }
        if (info.Audio.Count == 0) Field(UiCopy.T("lib.audioTracks"), "0");
        for (var i = 0; i < info.Audio.Count; ++i)
        {
            var track = info.Audio[i];
            var details = new List<string> { track.Codec };
            if (track.Channels > 0) details.Add(UiCopy.Tf("lib.channels", track.Channels));
            if (track.SampleRate > 0) details.Add($"{track.SampleRate / 1000d:0.###} kHz");
            if (track.Kbps > 0) details.Add($"{track.Kbps} kb/s");
            Field(UiCopy.Tf("lib.audioTrack", i + 1), string.Join(" · ", details));
        }
    }
}
