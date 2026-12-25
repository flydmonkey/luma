using Luma.App.Services;
using Luma.Core.Library;
using Luma.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly DuplicateScanner _duplicateScanner = new();
    private readonly Dictionary<string, int> _duplicateGroups = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _duplicateScan;
    private DuplicateReport? _duplicateReport;
    private LibraryUsage _libraryUsage = new(0, 0, []);
    private long? _volumeFree;

    private static string StorageSize(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.##} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };

    private void RefreshLibraryStorage(bool switched)
    {
        _duplicateScan?.Cancel();
        if (switched)
        {
            LibraryDuplicates.IsChecked = false;
            _duplicateGroups.Clear();
            _volumeFree = null;
        }
        _duplicateReport = null;
        _libraryUsage = LibraryUsage.Measure(_libraryItems);
        if (_page == "library" && _session.Phase == SessionPhase.Idle && _loadedFolder is { } folder)
            _ = InspectStorageAsync(folder, _libraryItems);
        UpdateStorageButtons();
    }

    private async Task InspectStorageAsync(string folder, IReadOnlyList<LibraryItem> items)
    {
        using var scan = new CancellationTokenSource();
        _duplicateScan = scan;
        var token = scan.Token;
        try
        {
            // Coalesce watcher notifications. Never hash media on the dispatcher.
            await Task.Delay(400, token);
            var (report, free) = await Task.Run(async () =>
            {
                var result = await _duplicateScanner.ScanAsync(items, token);
                return (result, DiskSpaceRules.FreeBytes(folder));
            }, token);
            if (_closed || token.IsCancellationRequested || !ReferenceEquals(items, _libraryItems)) return;
            _volumeFree = free;
            _duplicateReport = report;
            _duplicateGroups.Clear();
            for (var group = 0; group < report.Groups.Count; group++)
                foreach (var path in report.Groups[group].Paths) _duplicateGroups[path] = group + 1;
            if (LibraryDuplicates.IsChecked == true) ApplyLibraryView();
            else if (LibraryList.ItemsSource is IEnumerable<LibraryItem> page)
                foreach (var item in page) UpdateDuplicateLabel(item);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed && !token.IsCancellationRequested) ShowBanner(ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            if (_duplicateScan == scan)
            {
                _duplicateScan = null;
                if (!_closed) UpdateStorageButtons();
            }
        }
    }

    private void UpdateDuplicateLabel(LibraryItem item) =>
        item.DuplicateText = _duplicateGroups.TryGetValue(item.Path, out var group)
            ? UiCopy.Tf("storage.group", group) : "";

    private void UpdateStorageButtons()
    {
        if (LibraryStorageText is null) return;
        LibraryStorageText.Text = StorageSize(_libraryUsage.Bytes);
        AutomationProperties.SetName(LibraryStorageButton, UiCopy.T("storage.title") + " " + LibraryStorageText.Text);
        ToolTipService.SetToolTip(LibraryStorageButton, UiCopy.T("storage.title"));
        LibraryDuplicates.Content = _duplicateScan is not null ? UiCopy.T("storage.scanning") :
            _duplicateReport is null ? UiCopy.T("storage.paused") : UiCopy.Tf("storage.copies", _duplicateGroups.Count);
        LibraryDuplicates.IsEnabled = LibraryDuplicates.IsChecked == true || _duplicateReport is not null && _duplicateGroups.Count > 0;
        ToolTipService.SetToolTip(LibraryDuplicates, UiCopy.T("storage.exact"));
    }

    private void DuplicateFilter_Click(object sender, RoutedEventArgs e) => ApplyLibraryView(resetScroll: true);

    private async void LibraryStorage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
            var usage = _libraryUsage;
            var report = _duplicateReport;
            panel.Children.Add(new TextBlock { Text = UiCopy.Tf("storage.total", usage.Count, StorageSize(usage.Bytes)),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
            if (_volumeFree is { } available)
                panel.Children.Add(new TextBlock { Text = UiCopy.Tf("storage.free", StorageSize(available)), Opacity = .75 });
            foreach (var format in usage.Formats)
            {
                var line = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
                line.Children.Add(new TextBlock { Text = $"{format.Extension}  ·  {format.Count}" });
                var size = new TextBlock { Text = StorageSize(format.Bytes) };
                Grid.SetColumn(size, 1);
                line.Children.Add(size);
                panel.Children.Add(line);
                panel.Children.Add(new ProgressBar { Maximum = Math.Max(1, usage.Bytes), Value = format.Bytes });
            }
            var summary = report is null ? LibraryDuplicates.Content?.ToString()
                : UiCopy.Tf("storage.savings", report.Groups.Count, StorageSize(report.ExtraBytes));
            if (report is { Skipped: > 0 }) summary += " " + UiCopy.Tf("storage.skipped", report.Skipped);
            panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(new TextBlock { Text = UiCopy.T("storage.exact"), TextWrapping = TextWrapping.Wrap, Opacity = .75 });
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = UiCopy.T("storage.title"),
                Content = new ScrollViewer { MaxHeight = 395, Content = panel },
                PrimaryButtonText = report is { Groups.Count: > 0 } ? UiCopy.T("storage.review") : "",
                CloseButtonText = UiCopy.T("common.close")
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && ReferenceEquals(report, _duplicateReport))
            {
                ClearFilters_Click(sender, e);
                LibraryDuplicates.IsChecked = true;
                ApplyLibraryView(resetScroll: true);
            }
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Warning); }
    }
}
