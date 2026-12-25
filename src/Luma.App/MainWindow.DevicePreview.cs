using Luma.App.Services;
using Luma.App.Views;
using Luma.Core.Session;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private DevicePreviewWindow? _devicePreview;

    private async Task ShowDevicePreviewAsync()
    {
        if (_closed || _busy || _session.Phase != SessionPhase.Idle) return;
        if (_devicePreview is not null) return;

        var mic = MicDeviceBox.SelectedItem as ComboBoxItem;
        var camera = CameraDeviceBox.SelectedItem as ComboBoxItem;
        var preview = new DevicePreviewWindow(
            SelectedMicId() ?? Settings.Audio.MicrophoneDeviceId, mic?.Content?.ToString(),
            camera?.Tag as string ?? Settings.Overlay.CameraDeviceId, camera?.Content?.ToString());
        _devicePreview = preview;
        var size = AppWindow.Size;
        try
        {
            ApplyWindowSize(580, 680);
            await preview.ShowAsync(this);
        }
        catch (Exception ex)
        {
            preview.ShutDown();
            if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (_devicePreview == preview) _devicePreview = null;
            if (!_closed && !_closing && _page == "record") AppWindow.Resize(size);
        }
    }

    private void CloseDevicePreview()
    {
        var preview = _devicePreview;
        _devicePreview = null;
        preview?.ShutDown();
    }
}
