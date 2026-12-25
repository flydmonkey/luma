using Luma.App.Services;
using Luma.App.Views;
using Luma.Core.Session;
using Luma.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics.Capture;
using WinRT.Interop;

namespace Luma.App;

public sealed partial class MainWindow
{
    private async Task BeginScreenshotAsync()
    {
        if (_snip is not null)
        {
            return;
        }

        var session = new SnipSession();
        _snip = session;
        try
        {
            var result = await session.RunAsync(Settings.SaveFolder, WindowNative.GetWindowHandle(this));
            if (result.Kind is SnipKind.SaveFailed or SnipKind.CopyFailed)
            {
                TellScreenshot(result.Message ?? UiCopy.T("shot.save.fail"), InfoBarSeverity.Error);
            }
            else if (result.Kind is SnipKind.Saved or SnipKind.Copied)
            {
                TellScreenshot(result.Message ?? "", InfoBarSeverity.Success);
            }
        }
        finally
        {
            if (ReferenceEquals(_snip, session))
            {
                _snip = null;
            }
        }
    }

    private void TellScreenshot(string message, InfoBarSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (_hiddenForRecording)
        {
            if (severity == InfoBarSeverity.Error)
            {
                SnipNotice.Show(message);
            }

            return;
        }

        ShowBanner(message, severity);
    }

    private async Task PickTargetAsync()
    {
        if (_mode == CaptureMode.Region)
        {
            var display = DisplayCatalog.ListDisplays().ElementAtOrDefault(Settings.MonitorIndex)
                          ?? DisplayCatalog.ListDisplays().First();
            var shot = DisplayCatalog.CaptureMonitorPng(display);
            var picker = new RegionPickerWindow(display, shot);
            picker.Activate();
            var picked = await picker.PickAsync();
            if (picked is not null)
            {
                _target = picked;
            }
        }
        else if (_mode == CaptureMode.Window)
        {
            var systemResult = await PickWithSystemCaptureAsync();
            if (systemResult == SystemPickResult.Unavailable)
            {
                await PickWindowFromListAsync();
            }
        }

        ApplyQualityCeiling();
        UpdateIdleSummary();
    }

    private enum SystemPickResult
    {
        Picked,
        Canceled,
        Unavailable
    }

    private async Task<SystemPickResult> PickWithSystemCaptureAsync()
    {
        try
        {
            var picker = new GraphicsCapturePicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var item = await picker.PickSingleItemAsync();
            if (item is null)
            {
                return SystemPickResult.Canceled;
            }

            var match = DisplayCatalog.ListWindows()
                .FirstOrDefault(window => string.Equals(window.Title, item.DisplayName, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                ShowBanner(UiCopy.T("rec.need.target"), InfoBarSeverity.Warning);
                return SystemPickResult.Canceled;
            }

            _target = new CaptureTarget
            {
                Mode = _mode,
                WindowId = match.ObsWindowId,
                WindowTitle = match.Title
            };
            return SystemPickResult.Picked;
        }
        catch (Exception ex)
        {
            ShowBanner(UiCopy.Tf("pick.system.fail", ex.Message), InfoBarSeverity.Error);
            return SystemPickResult.Unavailable;
        }
    }

    private async Task PickWindowFromListAsync()
    {
        var windows = DisplayCatalog.ListWindows();
        if (windows.Count == 0)
        {
            ShowBanner(UiCopy.T("sum.window.none"), InfoBarSeverity.Warning);
            return;
        }

        var list = new ListView
        {
            ItemsSource = windows.Select(window => window.Title).ToList(),
            SelectionMode = ListViewSelectionMode.Single,
            Height = 320
        };
        var dialog = new ContentDialog
        {
            Title = UiCopy.T("pick.window"),
            Content = list,
            PrimaryButtonText = UiCopy.T("common.ok"),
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

        if (choice == ContentDialogResult.Primary && list.SelectedIndex >= 0)
        {
            var info = windows[list.SelectedIndex];
            _target = new CaptureTarget
            {
                Mode = _mode,
                WindowId = info.ObsWindowId,
                WindowTitle = info.Title
            };
        }
    }
}
