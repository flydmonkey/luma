using Luma.App.Services;
using Luma.Core.Library;
using Luma.Core.Session;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using WinRT.Interop;

namespace Luma.App;

public sealed partial class MainWindow
{
    private readonly LibraryService _libraryService = new();
    private readonly HashSet<string> _libraryChanges = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _libraryRefresh;
    private IReadOnlyList<LibraryItem> _libraryItems = [];
    private string? _loadedFolder;
    private bool _scanning;
    private bool _closed;
    private string? _recoveryNoticeFolder;

    private bool WatchSaveFolder()
    {
        if (_watcher is not null && string.Equals(_watcher.Path, Settings.SaveFolder, StringComparison.OrdinalIgnoreCase))
            return false;

        _watcher?.Dispose();
        _watcher = null;
        try
        {
            Directory.CreateDirectory(Settings.SaveFolder);
            var watcher = new FileSystemWatcher(Settings.SaveFolder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            watcher.Created += (_, e) => QueueChange(e.FullPath);
            watcher.Changed += (_, e) => QueueChange(e.FullPath, contentChanged: true);
            watcher.Deleted += (_, e) => QueueChange(e.FullPath);
            watcher.Renamed += (_, e) => { QueueChange(e.OldFullPath); QueueChange(e.FullPath); };
            watcher.Error += (_, _) => DispatcherQueue.TryEnqueue(RefreshLibrary);
            _watcher = watcher;
            watcher.EnableRaisingEvents = true;

            void QueueChange(string path, bool contentChanged = false)
            {
                if (!LibraryCatalog.IsMedia(path)) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed || watcher != _watcher) return;
                    if (contentChanged && IsRecordingSource(path)) return;
                    _libraryChanges.Add(path);
                    RequestLibraryRefresh();
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
        return true;
    }

    private void RequestLibraryRefresh()
    {
        if (_libraryRefreshTimer is null)
        {
            _libraryRefreshTimer = DispatcherQueue.CreateTimer();
            _libraryRefreshTimer.Interval = TimeSpan.FromMilliseconds(300);
            _libraryRefreshTimer.IsRepeating = false;
            _libraryRefreshTimer.Tick += (_, _) => RefreshLibraryAsync(incremental: true);
        }
        _libraryRefreshTimer.Stop();
        _libraryRefreshTimer.Start();
    }

    private void RefreshLibrary() => RefreshLibraryAsync(incremental: false);

    private async void RefreshLibraryAsync(bool incremental)
    {
        if (_closed) return;
        _libraryRefreshTimer?.Stop();
        _libraryRefresh?.Cancel();
        using var refresh = new CancellationTokenSource();
        _libraryRefresh = refresh;
        var token = refresh.Token;
        var folder = Settings.SaveFolder;
        var changes = incremental && !_scanning && folder == _loadedFolder && _libraryChanges.Count < 128
            ? new HashSet<string>(_libraryChanges, StringComparer.OrdinalIgnoreCase) : null;
        _libraryChanges.Clear();
        _scanning = true;
        try
        {
            var items = await _libraryService.LoadAsync(folder, _libraryItems, changes, token);
            if (token.IsCancellationRequested || folder != Settings.SaveFolder) return;
            _scanning = false;
            var switched = !string.Equals(_loadedFolder, folder, StringComparison.OrdinalIgnoreCase);
            _loadedFolder = folder;
            _libraryItems = items;
            RefreshOrganizationFilters(switched);
            RefreshLibraryStorage(switched);
            ApplyLibraryView(resetScroll: switched);
            if (_recoveryNoticeFolder != folder && !HomeInfoBar.IsOpen && _session.Phase == SessionPhase.Idle
                && items.FirstOrDefault(item => item.NeedsReview) is { } recovery)
            {
                _recoveryNoticeFolder = folder;
                ShowBanner($"{Path.GetFileName(recovery.Path)} · {UiCopy.T("rec.recovery")}", InfoBarSeverity.Warning);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (_libraryRefresh == refresh)
            {
                _scanning = false;
                _libraryRefresh = null;
            }
        }
    }

    private bool _localizingFilters;

    private void LocalizeLibraryFilters()
    {
        _localizingFilters = true;
        var date = LibraryDates.SelectedIndex;
        var sort = LibrarySortBox.SelectedIndex;
        LibrarySearch.PlaceholderText = UiCopy.T("lib.search");
        LibraryDates.ItemsSource = new[] { "lib.anyDate", "lib.today", "lib.week", "lib.month" }.Select(UiCopy.T).ToArray();
        LibrarySortBox.ItemsSource = new[] { "lib.newest", "lib.col.name", "lib.largest" }.Select(UiCopy.T).ToArray();
        LibraryDates.SelectedIndex = Math.Max(0, date);
        LibrarySortBox.SelectedIndex = Math.Max(0, sort);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LibrarySearch, LibrarySearch.PlaceholderText);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LibraryDates, UiCopy.T("lib.col.date"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LibrarySortBox, UiCopy.T("lib.sort"));
        NoMatchesText.Text = UiCopy.T("lib.none");
        ClearFilters.Content = UiCopy.T("lib.reset");
        FileDetailsItem.Text = PreviewDetailsButton.Label = UiCopy.T("lib.details");
        LocalizeOrganization();
        UpdateStorageButtons();
        BatchBarButton.Label = UiCopy.T("library.batch");
        BatchCompressItem.Text = UiCopy.T("batch.compress");
        BatchExportItem.Text = UiCopy.T("batch.export");
        BatchRenameItem.Text = UiCopy.T("batch.rename");
        JobsLabel.Text = UiCopy.T("job.short");
        OpenJobsButton.Content = UiCopy.T("job.center");
        ToolTipService.SetToolTip(JobsButton, UiCopy.T("job.center"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(JobsButton, UiCopy.T("job.center"));
        _localizingFilters = false;
    }

    private void LibraryFilter_Changed(object sender, SelectionChangedEventArgs e) => ApplyLibraryView(resetScroll: true);

    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        LibraryDuplicates.IsChecked = false;
        ResetOrganizationFilters();
        LibrarySearch.Text = "";
        LibraryDates.SelectedIndex = 0;
        ApplyLibraryView(resetScroll: true);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebindingPage) return;
        foreach (var item in e.RemovedItems.OfType<LibraryItem>()) _librarySelection.Remove(item.Path);
        foreach (var item in e.AddedItems.OfType<LibraryItem>())
            _librarySelection[item.Path] = (item, item.Missing ? null : MediaFingerprint.TryCapture(item.Path));
        UpdateLibraryCommands();
        ApplyLibrarySelectionChrome();
    }

    private void LibraryList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem row)
        {
            ApplyLibraryRowChrome(row, LibraryList.SelectedItems.Contains(args.Item));
        }
    }

    private void ApplyLibraryItemStretch()
    {
        var style = new Style(typeof(ListViewItem));
        style.Setters.Add(new Setter(ListViewItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(ListViewItem.MinHeightProperty, 80d));
        style.Setters.Add(new Setter(ListViewItem.PaddingProperty, new Thickness(8, 4, 8, 4)));
        style.Setters.Add(new Setter(ListViewItem.MarginProperty, new Thickness(0, 3, 0, 3)));
        style.Setters.Add(new Setter(ListViewItem.CornerRadiusProperty, new CornerRadius(8)));
        LibraryList.ItemContainerStyle = style;
    }

    private void ApplyLibrarySelectionChrome()
    {
        if (LibraryList.ItemsPanelRoot is not ItemsStackPanel panel) return;
        for (int i = Math.Max(0, panel.FirstVisibleIndex); i <= panel.LastVisibleIndex && i < LibraryList.Items.Count; i++)
        {
            if (LibraryList.ContainerFromIndex(i) is ListViewItem row)
                ApplyLibraryRowChrome(row, row.IsSelected);
        }
    }

    private void ApplyLibraryRowChrome(ListViewItem row, bool selected)
    {
        row.CornerRadius = new CornerRadius(8);
        row.BorderThickness = selected ? new Thickness(2) : new Thickness(0);
        row.BorderBrush = selected ? ThemeBrush("AccentFillColorDefaultBrush") : null;
        row.Background = selected ? ThemeBrush("AccentFillColorTertiaryBrush") : null;
    }

    private static Brush? ThemeBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush ? brush : null;

    private void LibraryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => _ = OpenSelectedAsync();

    private void LibraryList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) _ = OpenSelectedAsync();
        if (e.Key == VirtualKey.Delete) Delete_Click(sender, e);
    }

    private void UpdateLibraryCommands()
    {
        var selected = _librarySelection.Values.Select(entry => entry.Item).ToArray();
        var count = selected.Length;
        OrganizeBarButton.IsEnabled = count > 0 && selected.All(item => !item.Missing);
        BatchBarButton.IsEnabled = selected.Any(item => !item.Missing);
        LibraryClearSelection.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryClearSelection.Content = UiCopy.Tf("lib.clearSelected", count);
        var usable = count == 1 && !selected[0].Missing && SelectedItem() == selected[0];
        PreviewBarButton.IsEnabled = usable;
        RenameBarButton.IsEnabled = usable;
        DeleteBarButton.IsEnabled = count > 0;
        RepairBarButton.IsEnabled = usable;
        RetryMovItem.Text = UiCopy.T("lib.remux");
        RetryMovItem.Visibility = usable && RecordingFinalizer.CanRetryMov(selected[0].Path)
            ? Visibility.Visible : Visibility.Collapsed;
        FileDetailsItem.IsEnabled = usable;
        MergeMenuItem.IsEnabled = count > 1 && selected.All(item => !item.Missing);
        SubtitleBarButton.IsEnabled = usable;
        MusicBarButton.IsEnabled = usable;
    }

    private string? _previewPath;
    private MediaFingerprint? _previewVersion;
    private LibraryItem? SelectedItem() => LibraryList.SelectedItem as LibraryItem;

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_previewPath is null) return;
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(_previewPath);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            ShowBanner(UiCopy.T("shot.copied"), InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    private void Preview_Click(object sender, RoutedEventArgs e) => _ = OpenSelectedAsync();

    private async Task OpenSelectedAsync()
    {
        if (SelectedItem() is not { } item) return;
        if (item.Missing || !File.Exists(item.Path))
        {
            ShowBanner(UiCopy.T("lib.deleted"), InfoBarSeverity.Warning);
            return;
        }
        if (_session.Phase == SessionPhase.Processing && IsCurrentCut(item.Path))
        {
            if (!_windowConcealed)
            {
                ShowBusyMask();
            }

            return;
        }

        await Play(item.Path, item.Name);
    }

    private bool IsCurrentCut(string path)
    {
        if (string.IsNullOrWhiteSpace(_lastFile) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (string.Equals(path, _lastFile, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var partial = _lastFile + ".partial.mkv";
        return string.Equals(path, partial, StringComparison.OrdinalIgnoreCase);
    }

    private async Task Play(string path, string title)
    {
        if (_windowConcealed)
        {
            return;
        }

        if (!File.Exists(path))
        {
            HideBusyMask();
            ShowBanner(UiCopy.T("lib.rename.missing"), InfoBarSeverity.Error);
            return;
        }

        var previewVersion = MediaFingerprint.TryCapture(path);
        ShowBusyMask();
        _page = "library";
        Grid.SetRow(BannerHost, 2);
        RecordPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        LibraryPage.Visibility = Visibility.Visible;
        LibraryListPane.Visibility = Visibility.Collapsed;
        LibraryViewer.Visibility = Visibility.Collapsed;
        LibraryButton.Visibility = Visibility.Collapsed;
        SettingsButton.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Visible;
        TitleText.Text = UiCopy.T("page.preview");
        PreviewTitle.Text = title;
        ApplyWindowSize(960, 720);
        var opened = new TaskCompletionSource<bool>();
        MediaPlayer? player = null;
        void OnOpened(MediaPlayer sender, object args) => opened.TrySetResult(true);
        void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => opened.TrySetResult(false);
        try
        {
            player = PreviewPlayer.MediaPlayer ?? new MediaPlayer();
            if (PreviewPlayer.MediaPlayer is null)
            {
                PreviewPlayer.SetMediaPlayer(player);
            }

            MediaControlGlyphs.Attach(PreviewPlayer.TransportControls);

            player.MediaOpened += OnOpened;
            player.MediaFailed += OnFailed;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                PreviewPlayer.Source = MediaSource.CreateFromStorageFile(file);
            }
            catch (Exception)
            {
                PreviewPlayer.Source = MediaSource.CreateFromUri(new Uri(path));
            }

            var finished = await Task.WhenAny(opened.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            if (_windowConcealed)
            {
                HideBusyMask();
                return;
            }

            if (finished != opened.Task || !opened.Task.Result)
            {
                HideBusyMask();
                LibraryViewer.Visibility = Visibility.Collapsed;
                LibraryListPane.Visibility = Visibility.Visible;
                TitleText.Text = UiCopy.T("page.library");
                ShowBanner(UiCopy.T("lib.no.preview"), InfoBarSeverity.Error);
                return;
            }

            _previewPath = path;
            _previewVersion = previewVersion;
            LibraryViewer.Visibility = Visibility.Visible;
            HideBusyMask();
            player.Play();
        }
        catch (Exception ex)
        {
            HideBusyMask();
            ShowBanner(UiCopy.Tf("lib.preview.fail", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            if (player is not null)
            {
                player.MediaOpened -= OnOpened;
                player.MediaFailed -= OnFailed;
            }
        }
    }

    private void ClosePreview()
    {
        _previewPath = null;
        _previewVersion = null;
        if (_previewFullScreen)
        {
            _previewFullScreen = false;
            try
            {
                PreviewPlayer.IsFullWindow = false;
                AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
                if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                }
            }
            catch (ArgumentException)
            {
            }

            PreviewFullScreenButton.Label = UiCopy.T("lib.fullscreen");
        }

        HideBusyMask();
        PreviewPlayer.MediaPlayer?.Pause();
        PreviewPlayer.Source = null;
        LibraryViewer.Visibility = Visibility.Collapsed;
        LibraryListPane.Visibility = Visibility.Visible;
        PreviewPlayer.IsFullWindow = false;
        if (_page == "library")
        {
            TitleText.Text = UiCopy.T("page.library");
            ApplyWindowSize(880, 720);
        }
    }

    private bool _previewFullScreen;

    private void PreviewFullScreen_Click(object sender, RoutedEventArgs e) => SetPreviewFullScreen(!_previewFullScreen);

    private void PreviewEscape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_previewFullScreen)
        {
            return;
        }

        args.Handled = true;
        SetPreviewFullScreen(false);
    }

    private void SetPreviewFullScreen(bool on)
    {
        _previewFullScreen = on;
        try
        {
            if (PreviewPlayer.IsFullWindow != _previewFullScreen)
            {
                PreviewPlayer.IsFullWindow = _previewFullScreen;
            }

            AppWindow.SetPresenter(_previewFullScreen
                ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen
                : Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
            if (!_previewFullScreen && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.IsMaximizable = false;
                ApplyWindowSize(960, 720);
            }

            PreviewFullScreenButton.Label = _previewFullScreen ? UiCopy.T("lib.fullscreen.exit") : UiCopy.T("lib.fullscreen");
        }
        catch (Exception ex)
        {
            _previewFullScreen = false;
            ShowBanner(string.Format(UiCopy.T("lib.fullscreen.fail"), ex.Message), InfoBarSeverity.Error);
        }
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem() is not { } item || item.Missing || !File.Exists(item.Path)) return;
        if (!_librarySelection.TryGetValue(item.Path, out var selected) || selected.Version is not { } version)
        {
            ShowBanner(Luma.Core.Localization.CoreText.F("job.changed", item.Name), InfoBarSeverity.Warning);
            return;
        }
        var box = new TextBox { Text = item.Name };
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.rename"),
            Content = box,
            PrimaryButtonText = UiCopy.T("common.ok"),
            CloseButtonText = UiCopy.T("common.cancel"),
            XamlRoot = Content.XamlRoot
        };
        ContentDialogResult renameChoice;
        try
        {
            renameChoice = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
            return;
        }

        if (renameChoice != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return;
        try
        {
            var name = box.Text.Trim();
            if (FileBusy(item.Path) || FileBusy(Path.Combine(Path.GetDirectoryName(item.Path)!, name + Path.GetExtension(item.Path)))) return;
            version.Verify(item.Path);
            _library.Rename(item.Path, name);
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
        RefreshLibrary();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = _librarySelection.Values.ToArray();
        var items = selected.Select(entry => entry.Item).ToArray();
        if (items.Length == 0) return;
        var existing = items.Count(item => !item.Missing);
        var confirmation = new List<string>();
        if (existing > 0)
            confirmation.Add(items.Length == 1 ? UiCopy.Tf("lib.recycle.one", items[0].Name) : UiCopy.Tf("lib.recycle.many", existing));
        if (existing < items.Length) confirmation.Add(UiCopy.Tf("lib.recycle.missing", items.Length - existing));
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.delete.title"),
            Content = string.Join(Environment.NewLine, confirmation),
            PrimaryButtonText = UiCopy.T(existing > 0 ? "lib.recycle" : "lib.remove"),
            CloseButtonText = UiCopy.T("common.cancel"),
            XamlRoot = Content.XamlRoot
        };
        ContentDialogResult deleteChoice;
        try
        {
            deleteChoice = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
            return;
        }

        if (deleteChoice != ContentDialogResult.Primary) return;
        foreach (var (item, version) in selected)
        {
            if (FileBusy(item.Path)) break;
            try { await Task.Run(() => _library.Delete(item, version)); }
            catch (Exception)
            {
                ShowBanner(UiCopy.Tf("lib.recycle.fail", item.Name), InfoBarSeverity.Error);
                break;
            }
        }
        RefreshLibrary();
    }

    private bool FileBusy(string path)
    {
        if (!App.LanServer.Jobs.IsBusy(path) && !IsRecordingSource(path)) return false;
        ShowBanner(UiCopy.T("job.busy"), InfoBarSeverity.Warning);
        return true;
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_previewPath is not null)
        {
            ProcessStart(_previewPath);
            return;
        }
        Directory.CreateDirectory(Settings.SaveFolder);
        if (SelectedItem() is { } item)
        {
            ProcessStart(item.Path);
            return;
        }

        await Launcher.LaunchFolderPathAsync(Settings.SaveFolder);
    }

    private static void ProcessStart(string path)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{path}\"",
            UseShellExecute = true
        });
    }

    private async void RefreshMetadata_Click(object sender, RoutedEventArgs e)
    {
        RefreshLibrary();
        await Task.CompletedTask;
    }

    private async void RetryMov_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem() is not { Missing: false } item || !RecordingFinalizer.CanRetryMov(item.Path)) return;
        await RunJob(UiCopy.T("lib.remux"), new("remux", [item.Path]));
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem() is not { } item || item.Missing || !File.Exists(item.Path)) return;
        await RunJob(UiCopy.T("lib.repairing"), new("repair", [item.Path]));
    }

    private async void Compress_Click(object sender, RoutedEventArgs e)
    {
        var path = _previewPath ?? SelectedItem()?.Path;
        if (path is null || !File.Exists(path)) return;
        MediaFingerprint source;
        try
        {
            source = _previewPath is null ? MediaFingerprint.Capture(path) :
                _previewVersion ?? throw new IOException(Luma.Core.Localization.CoreText.F("job.changed", Path.GetFileName(path)));
            source.Verify(path);
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); return; }
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.compress"),
            Content = UiCopy.T("lib.compress.body"),
            PrimaryButtonText = UiCopy.T("lib.compress.export"),
            SecondaryButtonText = UiCopy.T("lib.compress.replace"),
            CloseButtonText = UiCopy.T("common.cancel"),
            XamlRoot = Content.XamlRoot
        };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        await RunJob(UiCopy.T("lib.compressing"), new("compress", [path],
            Replace: choice == ContentDialogResult.Secondary, ExpectedSource: source));
    }

    private async void Trim_Click(object sender, RoutedEventArgs e)
    {
        var path = _previewPath ?? SelectedItem()?.Path;
        if (path is null || !File.Exists(path)) return;
        try { await ShowTrimTimelineAsync(path); }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    private async void Merge_Click(object sender, RoutedEventArgs e)
    {
        var picked = _librarySelection.Values.Select(entry => entry.Item).OrderBy(item => item.Created).ToArray();
        if (picked.Length < 2 || picked.Any(item => item.Missing || !File.Exists(item.Path))) return;
        var items = picked.Select(item => item.Path).ToArray();
        await RunJob(UiCopy.T("lib.merging"), new("merge", items));
    }

    private async void Subtitle_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem() is not { } item || item.Missing || !File.Exists(item.Path)) return;
        var box = new TextBox { PlaceholderText = UiCopy.T("lib.sub.ph") };
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.sub.title"),
            Content = box,
            PrimaryButtonText = UiCopy.T("lib.sub.text"),
            SecondaryButtonText = UiCopy.T("lib.sub.file"),
            CloseButtonText = UiCopy.T("common.cancel"),
            XamlRoot = Content.XamlRoot
        };
        ContentDialogResult choice;
        try
        {
            choice = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
            return;
        }

        if (choice == ContentDialogResult.None)
        {
            return;
        }

        if (choice == ContentDialogResult.Secondary)
        {
            var file = NativeFilePicker.Pick(WindowNative.GetWindowHandle(this), UiCopy.T("lib.sub.file"), UiCopy.T("lib.subtitle"), "*.srt;*.ass");
            if (file is null)
            {
                return;
            }

            await RunJob(UiCopy.T("lib.subbing"), new("subtitle", [item.Path, file]));
            return;
        }

        var text = box.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ShowBanner(UiCopy.T("lib.sub.ph"), InfoBarSeverity.Warning);
            return;
        }

        await RunJob(UiCopy.T("lib.subbing"), new("subtitle", [item.Path], Caption: text));
    }

    private async void Music_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem() is not { } item || item.Missing || !File.Exists(item.Path)) return;
        var file = NativeFilePicker.Pick(WindowNative.GetWindowHandle(this), UiCopy.T("lib.music"), UiCopy.T("lib.music"), "*.mp3;*.m4a;*.wav");
        if (file is null) return;
        var volume = new Slider { Header = UiCopy.T("lib.music.vol"), Value = 40, Minimum = 1, Maximum = 100 };
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("lib.music"),
            Content = volume,
            PrimaryButtonText = UiCopy.T("lib.export"),
            CloseButtonText = UiCopy.T("common.cancel"),
            XamlRoot = Content.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var gain = volume.Value / 100;
        await RunJob(UiCopy.T("lib.mixing"), new("music", [item.Path, file], Gain: gain));
    }

    private void OnJobsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed) return;
        var jobs = App.LanServer.Jobs.Active();
        _refreshJobCenter?.Invoke();
        JobPanel.Visibility = jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (jobs.FirstOrDefault() is not { } job) return;
        JobCancel.Tag = job.Id;
        JobProgress.IsIndeterminate = !job.Progress.HasValue;
        JobProgress.Value = job.Progress ?? 0;
        var details = new List<string> { UiCopy.T("lib." + job.Kind), job.FileName };
        if (job.Progress is double progress) details.Add(progress.ToString("P0"));
        if (job.RemainingSeconds is double seconds) details.Add(UiCopy.Tf("job.eta", Math.Ceiling(seconds)));
        if (jobs.Count > 1) details.Add(UiCopy.Tf("job.queued", jobs.Count - 1));
        JobLabel.Text = string.Join("  ·  ", details);
    });

    private void JobCancel_Click(object sender, RoutedEventArgs e)
    {
        if (JobCancel.Tag is string id) App.LanServer.Jobs.Cancel(id);
    }

    private bool IsRecordingSource(string path) =>
        _host.IsFinalizing(path) ||
        _session.Phase is SessionPhase.Recording or SessionPhase.Paused or SessionPhase.Processing
        && (string.Equals(path, _lastFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, _session.GetStatus().OutputPath, StringComparison.OrdinalIgnoreCase));

    private Task<string> ExecuteMediaJobAsync(MediaJobRequest request, CancellationToken token, IProgress<double> progress)
    {
        var sources = request.Sources;
        if (sources.Any(IsRecordingSource)) throw new InvalidOperationException(UiCopy.T("lib.post.busy"));
        if (sources.Any(path => !File.Exists(path))) throw new FileNotFoundException(UiCopy.T("lib.rename.missing"));
        var path = sources[0];
        return request.Kind switch
        {
            "compress" => _editor.CompressAsync(path, request.Replace, token, progress, request.ExpectedSource),
            "remux" => RecordingFinalizer.RetryMovAsync(path, token),
            "repair" => _editor.RepairAsync(path, token, progress),
            "trim" when request.Start is { } from && request.End is { } to =>
                _editor.TrimAsync(path, from, to, token: token, progress: progress, expectedSource: request.ExpectedSource),
            "merge" => _editor.MergeAsync(sources, token: token, progress: progress),
            "subtitle" when sources.Length == 2 =>
                _editor.BurnSubtitlesAsync(path, sources[1], token: token, progress: progress),
            "subtitle" when request.Caption is { } text =>
                _editor.BurnCaptionTextAsync(path, text, token: token, progress: progress),
            "music" when sources.Length == 2 =>
                _editor.MixMusicAsync(path, sources[1], request.Gain, token: token, progress: progress),
            _ => throw new InvalidOperationException(UiCopy.T("job.error"))
        };
    }

    private async Task RunJob(string working, MediaJobRequest request)
    {
        if (FfmpegLocator.Find() is null)
        {
            ShowBanner(UiCopy.T("lib.noffmpeg"), InfoBarSeverity.Warning);
            return;
        }
        if (request.Sources.Any(IsRecordingSource))
        {
            ShowBanner(UiCopy.T("lib.post.busy"), InfoBarSeverity.Warning);
            return;
        }

        try
        {
            var ticket = App.LanServer.Jobs.Enqueue(request);
            if (request.Replace && request.ExpectedSource == _previewVersion &&
                string.Equals(request.Sources[0], _previewPath, StringComparison.OrdinalIgnoreCase))
                ClosePreview();
            ShowBanner(working);
            var job = await ticket.Completion;
            if (job.Status == "cancelled")
            {
                ShowBanner(null);
                return;
            }
            if (job.Status == "error")
            {
                ShowBanner(job.Error, InfoBarSeverity.Error);
                return;
            }
            RefreshLibrary();
            ShowBanner(string.Format(UiCopy.T("lib.post.done"), Path.GetFileName(job.Result)), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
    }
}
