using Luma.App.Services;
using Luma.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;

namespace Luma.App;

public sealed partial class MainWindow
{
    private void LocalizeLanOptions()
    {
        LanAccessCard.Header = UiCopy.T("lan.access");
        LanAccessView.Content = UiCopy.T("lan.view");
        LanAccessControl.Content = UiCopy.T("lan.control");
        LanAccessManage.Content = UiCopy.T("lan.manage");
        LanAccessCard.Description = LanAccessDescription();
        LanQrButton.Content = UiCopy.T("lan.qr");
        ApprovalCard.Header = UiCopy.T("devices.approval");
        ApprovalCard.Description = UiCopy.T("devices.approvalHint");
        DevicesCard.Header = UiCopy.T("devices.title");
        DevicesCard.Description = UiCopy.T("devices.hint");
        DevicesButton.Content = UiCopy.T("settings.view");
        RemotePreviewCard.Header = UiCopy.T("devices.preview");
        RemotePreviewCard.Description = UiCopy.T("devices.previewHint");
        LanActivityCard.Header = UiCopy.T("lan.activity");
        LanActivityCard.Description = UiCopy.T("lan.activity.desc");
        LanActivityButton.Content = UiCopy.T("settings.view");
    }

    private string LanAccessDescription() => UiCopy.T(Settings.Lan.Access switch
    {
        LanAccess.Manage => "lan.manage.desc",
        LanAccess.Control => "lan.control.desc",
        _ => "lan.view.desc"
    });

    private void LanAccessBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LanAccessBox.SelectedIndex < 0) return;
        Settings.Lan.Access = (LanAccess)LanAccessBox.SelectedIndex;
        LanAccessCard.Description = LanAccessDescription();
        try { SaveSettings(); }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    private async void LanQr_Click(object sender, RoutedEventArgs e)
    {
        // Encode only the bound origin. The browser's unlock form handles the key.
        var address = LanAddressText.Text;
        if (!App.LanServer.BoundUrls.Contains(address)) return;
        try
        {
            var origin = new Uri(address).GetLeftPart(UriPartial.Authority);
            using var generator = new QRCodeGenerator();
            using var code = generator.CreateQrCode(origin, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(code);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png.GetGraphic(8));
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new Image { Source = bitmap, Width = 240, Height = 240 });
            content.Children.Add(new TextBlock { Text = origin, IsTextSelectionEnabled = true, TextAlignment = TextAlignment.Center });
            content.Children.Add(new TextBlock { Text = UiCopy.T("lan.qr.desc"), TextWrapping = TextWrapping.Wrap });
            await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = UiCopy.T("lan.qr"),
                Content = content,
                CloseButtonText = UiCopy.T("common.close")
            }.ShowAsync();
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }

    private async void LanActivity_Click(object sender, RoutedEventArgs e)
    {
        var log = App.LanServer.Activity;
        var entries = log.Recent();
        var content = new TextBlock
        {
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            Text = entries.Count == 0 ? UiCopy.T("lan.activity.empty") : string.Join("\n\n", entries.Select(entry =>
                $"{entry.At.ToLocalTime():g}  ·  {entry.Client}\n{entry.Action}  ·  HTTP {entry.Status}"))
        };
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = UiCopy.T("lan.activity"),
                Content = new ScrollViewer { Content = content, MaxHeight = 340 },
                SecondaryButtonText = entries.Count == 0 ? "" : UiCopy.T("lan.activity.clear"),
                CloseButtonText = UiCopy.T("common.close")
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Secondary) log.Clear();
        }
        catch (Exception ex) { ShowBanner(ex.Message, InfoBarSeverity.Error); }
    }
}
