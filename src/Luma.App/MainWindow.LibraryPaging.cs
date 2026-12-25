using Luma.App.Services;
using Luma.Core.Library;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, (LibraryItem Item, MediaFingerprint? Version)> _librarySelection =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<LibraryItem> _libraryMatches = [];
    private int _libraryPageIndex;
    private bool _rebindingPage;
    private CancellationTokenSource? _pageProbe;
    private DispatcherQueueTimer? _librarySearchDelay;

    private void LibrarySearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_localizingFilters || _closed) return;
        if (_librarySearchDelay is null)
        {
            _librarySearchDelay = DispatcherQueue.CreateTimer();
            _librarySearchDelay.Interval = TimeSpan.FromMilliseconds(180);
            _librarySearchDelay.IsRepeating = false;
            _librarySearchDelay.Tick += (_, _) => ApplyLibraryView(resetScroll: true);
        }
        _librarySearchDelay.Stop();
        _librarySearchDelay.Start();
    }

    private void ApplyLibraryView(bool resetScroll = false)
    {
        if (_closed || _localizingFilters || LibraryList is null) return;
        if (_librarySearchDelay?.IsRunning == true)
        {
            _librarySearchDelay.Stop();
            resetScroll = true;
        }
        var days = LibraryDates.SelectedIndex switch { 1 => 1, 2 => 7, 3 => 30, _ => 0 };
        DateOnly? since = days > 0 ? DateOnly.FromDateTime(DateTime.Today).AddDays(1 - days) : null;
        _libraryMatches = LibraryQuery.Apply(_libraryItems, LibrarySearch.Text, since, (LibrarySort)LibrarySortBox.SelectedIndex, OrganizationFilter);
        if (LibraryDuplicates.IsChecked == true)
            _libraryMatches = _libraryMatches.Where(i => _duplicateGroups.ContainsKey(i.Path))
                .OrderBy(i => _duplicateGroups[i.Path]).ToArray();
        if (resetScroll) _librarySelection.Clear();
        else if (_librarySelection.Count > 0)
        {
            // Refresh the displayed rows, retaining the original identity for the eventual confirmation.
            var kept = _libraryMatches.Where(item => _librarySelection.TryGetValue(item.Path, out var selected)
                    && item.SameVersionAs(selected.Item, selected.Version))
                .Select(item => (Item: item, Version: _librarySelection[item.Path].Version)).ToArray();
            _librarySelection.Clear();
            foreach (var selected in kept) _librarySelection[selected.Item.Path] = selected;
        }
        LibraryEmpty.Visibility = _libraryItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoMatches.Visibility = _libraryItems.Count > 0 && _libraryMatches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryListHost.Visibility = _libraryMatches.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowLibraryPage(resetScroll ? 0 : _libraryPageIndex, resetScroll);
    }

    private void LibraryPage_Click(object sender, RoutedEventArgs e)
    {
        var delta = ReferenceEquals(sender, LibraryNext) ? 1 : -1;
        ShowLibraryPage(_libraryPageIndex + delta, resetScroll: true);
    }

    private void ClearLibrarySelection_Click(object sender, RoutedEventArgs e)
    {
        _librarySelection.Clear();
        LibraryList.SelectedItems.Clear();
        UpdateLibraryCommands();
    }

    private void ShowLibraryPage(int index, bool resetScroll)
    {
        var page = LibraryPageSlice.Create(_libraryMatches, index);
        _libraryPageIndex = page.Index;
        LibraryPager.Visibility = page.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        LibraryPrevious.Content = UiCopy.T("lib.previous");
        LibraryNext.Content = UiCopy.T("lib.next");
        LibraryPrevious.IsEnabled = page.Index > 0;
        LibraryNext.IsEnabled = page.Index + 1 < page.Count;
        LibraryPageText.Text = UiCopy.Tf("lib.page", page.Index + 1, page.Count, page.Total);

        var scroller = FindScrollViewer(LibraryList);
        var offset = resetScroll ? 0 : scroller?.VerticalOffset ?? 0;
        var unknown = new List<LibraryItem>();
        foreach (var item in page.Items)
        {
            UpdateDuplicateLabel(item);
            var recording = !item.Missing && IsRecordingSource(item.Path);
            item.StatusText = item.Missing ? UiCopy.T("lib.deleted") :
                item.NeedsReview && !recording ? UiCopy.T("rec.check") : "";
            if (!item.Missing && !recording && item.Duration == TimeSpan.Zero) unknown.Add(item);
        }

        _rebindingPage = true;
        try
        {
            LibraryList.ItemsSource = page.Items;
            foreach (var item in page.Items)
                if (_librarySelection.ContainsKey(item.Path)) LibraryList.SelectedItems.Add(item);
        }
        finally { _rebindingPage = false; }
        UpdateLibraryCommands();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _libraryPageIndex != page.Index) return;
            scroller?.ChangeView(null, offset, null, disableAnimation: true);
            ApplyLibrarySelectionChrome();
        });
        _pageProbe?.Cancel();
        if (unknown.Count > 0 && _page == "library" && _loadedFolder is { } folder)
            _ = ProbePageAsync(folder, unknown);
    }

    private async Task ProbePageAsync(string folder, List<LibraryItem> unknown)
    {
        using var probe = new CancellationTokenSource();
        _pageProbe = probe;
        var token = probe.Token;
        try
        {
            await _libraryService.ProbeAsync(folder, unknown, (item, duration) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!token.IsCancellationRequested && !_closed) item.Duration = duration;
                }), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed && !token.IsCancellationRequested) ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (_pageProbe == probe) _pageProbe = null;
        }
    }
}
