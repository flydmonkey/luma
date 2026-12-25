using System.Collections.ObjectModel;
using System.Globalization;
using Luma.App.Services;
using Luma.Core.Library;
using Luma.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Luma.App;

public sealed partial class MainWindow
{
    private bool _batchOpen;

    private async void BatchCompress_Click(object sender, RoutedEventArgs e) => await ShowBatchAsync(LibraryBatchAction.Compress);
    private async void BatchExport_Click(object sender, RoutedEventArgs e) => await ShowBatchAsync(LibraryBatchAction.Export);
    private async void BatchRename_Click(object sender, RoutedEventArgs e) => await ShowBatchAsync(LibraryBatchAction.Rename);

    private bool BatchFileBusy(string path) => IsRecordingSource(path) || App.LanServer.Jobs.IsBusy(path);

    private async Task ShowBatchAsync(LibraryBatchAction action)
    {
        if (_closed || _batchOpen || _librarySelection.Count == 0) return;
        _batchOpen = true;
        try
        {
            // Snapshot the original identities before a picker, a dialog or
            // a watcher update can change which rows are on the current page.
            var selection = _libraryMatches.Where(item => _librarySelection.ContainsKey(item.Path))
                .Select(item => _librarySelection[item.Path])
                .Select(selected => new LibraryBatchSource(selected.Item, selected.Version)).ToArray();
            if (selection.Length == 0) return;
            if (action == LibraryBatchAction.Compress && FfmpegLocator.Find() is null)
            {
                ShowBanner(UiCopy.T("lib.noffmpeg"), InfoBarSeverity.Warning);
                return;
            }

            string? directory = null;
            if (action == LibraryBatchAction.Export)
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null || _closed) return;
                directory = folder.Path;
            }

            var key = "batch." + action.ToString().ToLowerInvariant();
            var plan = await ConfirmBatchAsync(action, key, selection, directory);
            if (!_closed && plan is not null) await ProcessBatchAsync(action, key, plan);
        }
        catch (Exception ex)
        {
            if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally { _batchOpen = false; }
    }

    private async Task<LibraryBatchEntry[]?> ConfirmBatchAsync(LibraryBatchAction action, string key,
        LibraryBatchSource[] selection, string? directory)
    {
        var content = new StackPanel { Spacing = 10 };
        var prefix = new TextBox { Header = UiCopy.T("batch.prefix"), Text = "Luma-", MaxLength = 200 };
        var first = new TextBox { Header = UiCopy.T("batch.first"), Text = "1", Width = 112, MaxLength = 8 };
        if (action == LibraryBatchAction.Rename)
        {
            var names = new Grid { ColumnSpacing = 10 };
            names.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            names.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(first, 1);
            names.Children.Add(prefix);
            names.Children.Add(first);
            content.Children.Add(names);
        }
        content.Children.Add(new TextBlock { Text = UiCopy.T(key + "Hint"), TextWrapping = TextWrapping.Wrap });
        if (directory is not null)
            content.Children.Add(new TextBlock { Text = directory, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        content.Children.Add(summary);
        var rows = BatchList();
        content.Children.Add(rows);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = UiCopy.T(key), Content = content,
            PrimaryButtonText = UiCopy.T(key), CloseButtonText = UiCopy.T("common.cancel"),
            IsPrimaryButtonEnabled = false
        };

        LibraryBatchEntry[]? plan = null;
        CancellationTokenSource? preview = null;
        async Task PreviewAsync(bool editing)
        {
            preview?.Cancel();
            using var request = new CancellationTokenSource();
            preview = request;
            var token = request.Token;
            dialog.IsPrimaryButtonEnabled = false;
            plan = null;
            summary.Text = UiCopy.T("batch.checking");
            var name = prefix.Text;
            var number = int.TryParse(first.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            try
            {
                if (editing) await Task.Delay(180, token);
                var next = await Task.Run(() => LibraryBatch.Plan(selection, action, BatchFileBusy,
                    directory, name, number, token), token);
                if (token.IsCancellationRequested || _closed) return;
                plan = next;
                var ready = next.Count(item => item.Ready);
                rows.ItemsSource = next.Select(BatchRow).ToArray();
                summary.Text = UiCopy.Tf("batch.preview", next.Length, ready, next.Length - ready);
                dialog.IsPrimaryButtonEnabled = ready > 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !_closed) summary.Text = ex.Message;
            }
            finally { if (preview == request) preview = null; }
        }

        prefix.TextChanged += async (_, _) => await PreviewAsync(true);
        first.TextChanged += async (_, _) => await PreviewAsync(true);
        _ = PreviewAsync(false);
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary ? plan : null; }
        finally { preview?.Cancel(); }
    }

    private static ListView BatchList()
    {
        var list = new ListView { Height = 252, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = false };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollMode(list, ScrollMode.Enabled);
        return list;
    }

    private static string BatchRow(LibraryBatchEntry entry)
    {
        var name = Path.GetFileName(entry.Path);
        if (entry.Destination is not null) name += "  →  " + Path.GetFileName(entry.Destination);
        if (entry.Ready) return name;
        var reason = UiCopy.T(entry.Issue switch
        {
            LibraryBatchIssue.Missing => "lib.rename.missing",
            LibraryBatchIssue.Changed => "batch.changed",
            LibraryBatchIssue.Busy => "job.busy",
            LibraryBatchIssue.Conflict => "lib.rename.exists",
            LibraryBatchIssue.Unchanged => "batch.unchanged",
            _ => "lib.rename.invalid"
        });
        return $"{UiCopy.T("batch.skipped")} · {reason} · {name}";
    }

    private async Task ProcessBatchAsync(LibraryBatchAction action, string key, LibraryBatchEntry[] plan)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var ready = plan.Count(item => item.Ready);
        var bar = new ProgressBar { Maximum = ready };
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var rows = new ObservableCollection<string>(plan.Select(BatchRow));
        var list = BatchList();
        list.ItemsSource = rows;
        var dialog = new ContentDialog
        {
            Title = UiCopy.T(key), XamlRoot = Content.XamlRoot,
            Content = new StackPanel { Spacing = 12, Children = { label, bar, list } },
            CloseButtonText = UiCopy.T("common.cancel")
        };
        var running = true;
        dialog.Closing += (_, args) =>
        {
            if (!running || _closed) return;
            args.Cancel = true;
            label.Text = UiCopy.T("batch.cancelling");
            cancellation.Cancel();
        };
        var shown = dialog.ShowAsync();
        var succeeded = 0;
        var failed = 0;
        var cancelled = 0;
        try
        {
            for (var i = 0; i < plan.Length && !_closed; ++i)
            {
                var entry = plan[i];
                if (!entry.Ready) continue;
                var name = Path.GetFileName(entry.Path);
                if (token.IsCancellationRequested)
                {
                    ++cancelled;
                    rows[i] = $"{UiCopy.T("job.cancelled")} · {name}";
                    continue;
                }
                var done = succeeded + failed + cancelled;
                try
                {
                    label.Text = $"{done + 1} / {ready}  ·  {name}";
                    list.ScrollIntoView(rows[i]);
                    // Keep at most one ticket from this batch in the shared queue.
                    // Other jobs can run between files, even across hundreds of selections.
                    var ticket = await Task.Run(() => QueueBatchItemAsync(action, entry, token), token);
                    using var registration = token.Register(() => App.LanServer.Jobs.Cancel(ticket.Id));
                    while (!ticket.Completion.IsCompleted)
                    {
                        await Task.WhenAny(ticket.Completion, Task.Delay(180));
                        if (!_closed && App.LanServer.Jobs.Find(ticket.Id)?.Progress is double value)
                            bar.Value = done + value;
                    }
                    var job = await ticket.Completion;
                    if (_closed) return;
                    if (job.Status == "cancelled") throw new OperationCanceledException();
                    if (job.Status != "done") throw new IOException(job.Error ?? UiCopy.T("job.error"));
                    rows[i] = $"{UiCopy.T("job.done")} · {name}  →  {Path.GetFileName(job.Result)}";
                    ++succeeded;
                    if (_librarySelection.TryGetValue(entry.Path, out var current) && current.Version == entry.Source.Version)
                        _librarySelection.Remove(entry.Path);
                }
                catch (OperationCanceledException)
                {
                    ++cancelled;
                    rows[i] = $"{UiCopy.T("job.cancelled")} · {name}";
                }
                catch (Exception ex)
                {
                    ++failed;
                    rows[i] = $"{UiCopy.T("job.error")} · {name} · {ex.Message}";
                }
                bar.Value = succeeded + failed + cancelled;
            }
            if (_closed) return;
            bar.Value = ready;
            label.Text = UiCopy.Tf("batch.summary", succeeded, failed, plan.Length - ready, cancelled);
            dialog.CloseButtonText = UiCopy.T("common.close");
            if (succeeded > 0) RefreshLibrary();
        }
        finally { running = false; }
        await shown;
    }

    private async Task<MediaJobTicket> QueueBatchItemAsync(LibraryBatchAction action, LibraryBatchEntry entry,
        CancellationToken token)
    {
        var queue = App.LanServer.Jobs;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (BatchFileBusy(entry.Path) || entry.Destination is { } target && BatchFileBusy(target))
                throw new InvalidOperationException(UiCopy.T("job.busy"));
            var version = LibraryBatch.Verify(entry);
            try
            {
                if (action == LibraryBatchAction.Compress)
                    return queue.Enqueue(new MediaJobRequest("compress", [entry.Path], ExpectedSource: version));
                var paths = new[] { entry.Path, entry.Destination! };
                return queue.Enqueue(action == LibraryBatchAction.Export ? "export" : "rename", paths,
                    (jobToken, progress) =>
                    {
                        jobToken.ThrowIfCancellationRequested();
                        if (paths.Any(IsRecordingSource)) throw new InvalidOperationException(UiCopy.T("job.busy"));
                        return action == LibraryBatchAction.Export
                            ? LibraryBatch.ExportAsync(entry, jobToken, progress)
                            : Task.FromResult(LibraryBatch.Rename(_library, entry));
                    });
            }
            catch (MediaQueueFullException) { await Task.Delay(400, token).ConfigureAwait(false); }
        }
    }
}
