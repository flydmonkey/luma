using Luma.App.Services;
using Luma.Core.Localization;
using Luma.Core.Session;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private static readonly TimeSpan HostWarningDelay = TimeSpan.FromSeconds(120);
    private Button? _recoveryButton;
    private ContentDialog? _recoveryDialog;
    private bool _interrupted;

    private async Task StartEngineAsync(RecordingRequest request)
    {
        await WatchEngineAsync(_session.StartAsync(request));
    }

    private async Task WatchEngineAsync(Task operation)
    {
        try
        {
            try { await operation.WaitAsync(HostWarningDelay); }
            catch (TimeoutException) when (!operation.IsCompleted)
            {
                OfferRecovery(UiCopy.T("rec.start.timeout"));
                await operation;
            }
        }
        catch (Exception ex) when (_interrupted)
        {
            throw new InvalidOperationException(UiCopy.T("rec.recovery.stopped"), ex);
        }
        finally { ClearRecovery(); }
    }

    private async Task<RecordingResult> StopRecordingAsync()
    {
        try
        {
            return await _session.StopWithNoticeAsync(HostWarningDelay, () => OfferRecovery(CoreText.T("stop.timeout")));
        }
        catch (Exception ex) when (_interrupted)
        {
            throw new InvalidOperationException(UiCopy.T("rec.recovery.stopped"), ex);
        }
        finally { ClearRecovery(); }
    }

    private string? _recoveryMessage;

    private void OfferRecovery(string message)
    {
        if (_closed) return;
        _recoveryMessage = message;
        HideBusyMask();
        StartButton.IsEnabled = false;
        if (_windowConcealed) RevealWindow();
        var recover = _host.GetRecoveryAction();
        if (recover is not null)
        {
            var button = new Button { Content = UiCopy.T("rec.recovery.force") };
            _recoveryButton = button;
            HomeInfoBar.ActionButton = button;
            HomeInfoBar.IsClosable = false;
            button.Click += async (_, _) =>
            {
                if (_recoveryDialog is not null || button != _recoveryButton) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = UiCopy.T("rec.recovery.force"),
                    Content = UiCopy.T("rec.recovery.confirm"),
                    PrimaryButtonText = UiCopy.T("rec.recovery.force"),
                    CloseButtonText = UiCopy.T("rec.recovery.wait"),
                    DefaultButton = ContentDialogButton.Close
                };
                _recoveryDialog = dialog;
                try
                {
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary && button == _recoveryButton)
                        _interrupted = recover();
                }
                catch (Exception ex) { if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error); }
                finally { if (_recoveryDialog == dialog) _recoveryDialog = null; }
            };
        }
        ShowBanner(message, InfoBarSeverity.Warning);
    }

    private void ClearRecovery()
    {
        if (_recoveryMessage is null || _closed) return;
        _recoveryDialog?.Hide();
        _recoveryDialog = null;
        _recoveryButton = null;
        _interrupted = false;
        HomeInfoBar.ActionButton = null;
        HomeInfoBar.IsClosable = true;
        if (HomeInfoBar.Message == _recoveryMessage) ShowBanner(null);
        _recoveryMessage = null;
    }
}
