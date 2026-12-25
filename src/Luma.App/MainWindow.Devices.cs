using Luma.App.Services;
using Luma.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public sealed partial class MainWindow
{
    private void DevicePolicyChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var lan = Settings.Lan;
        var old = (lan.RequireApproval, lan.AllowPreview);
        lan.RequireApproval = ApprovalSwitch.IsOn;
        lan.AllowPreview = RemotePreviewSwitch.IsOn;
        if (lan.RequireApproval != old.RequireApproval) App.LanServer.RevokeSessions();
        try { SaveSettings(); }
        catch (Exception ex)
        {
            (lan.RequireApproval, lan.AllowPreview) = old;
            _loadingSettings = true;
            ApprovalSwitch.IsOn = old.RequireApproval;
            RemotePreviewSwitch.IsOn = old.AllowPreview;
            _loadingSettings = false;
            ShowBanner(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void Devices_Click(object sender, RoutedEventArgs e)
    {
        var server = App.LanServer;
        var list = new StackPanel { Spacing = 16, MinWidth = 300 };
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        var labels = new[] { UiCopy.T("lan.view"), UiCopy.T("lan.control"), UiCopy.T("lan.manage") };
        string? current = null;
        var timestamps = new Dictionary<Guid, TextBlock>();
        void Refresh()
        {
            var devices = server.Devices();
            var key = string.Join(",", devices.Select(d => $"{d.Id}/{d.Access}")) + Settings.Lan.Access;
            if (current == key)
            {
                foreach (var device in devices)
                    if (timestamps.TryGetValue(device.Id, out var text))
                        text.Text = UiCopy.Tf("devices.seen", device.LastSeen.ToLocalTime().ToString("G"));
                return;
            }
            timestamps.Clear();
            current = key;
            list.Children.Clear();
            if (devices.Length == 0)
                list.Children.Add(new TextBlock { Text = UiCopy.T("devices.empty"), TextWrapping = TextWrapping.Wrap });
            var limit = Enum.IsDefined(Settings.Lan.Access) ? (int)Settings.Lan.Access : 0;
            foreach (var device in devices)
            {
                var row = new StackPanel { Spacing = 6 };
                row.Children.Add(new TextBlock { Text = $"{device.Browser} · {device.Address} · {device.Code}", TextWrapping = TextWrapping.Wrap });
                var role = new ComboBox
                {
                    ItemsSource = labels.Take(limit + 1).ToArray(),
                    SelectedIndex = Math.Min(limit, (int)(device.Access ?? LanAccess.View))
                };
                var apply = new Button { Content = UiCopy.T(device.Access == null ? "devices.approve" : "devices.apply") };
                var revoke = new Button { Content = UiCopy.T(device.Access == null ? "devices.reject" : "devices.revoke") };
                apply.Click += (_, _) => { if (role.SelectedIndex >= 0) server.SetDeviceAccess(device.Id, (LanAccess)role.SelectedIndex); Refresh(); };
                revoke.Click += (_, _) => { server.SetDeviceAccess(device.Id, null); Refresh(); };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(apply);
                buttons.Children.Add(revoke);
                var status = new TextBlock { Text = device.Access == null ? UiCopy.T("devices.pending") : UiCopy.Tf("devices.seen", device.LastSeen.ToLocalTime().ToString("G")), Opacity = .75 };
                if (device.Access != null) timestamps[device.Id] = status;
                row.Children.Add(status);
                row.Children.Add(role);
                row.Children.Add(buttons);
                list.Children.Add(row);
            }
        }
        try
        {
            Refresh();
            timer.Tick += (_, _) => Refresh();
            timer.Start();
            var dialog = new ContentDialog
            {
                Title = UiCopy.T("devices.title"), XamlRoot = Content.XamlRoot,
                Content = new ScrollViewer { Content = list, MaxHeight = 360 },
                CloseButtonText = UiCopy.T("common.close")
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { if (!_closed) ShowBanner(ex.Message, InfoBarSeverity.Error); }
        finally { timer.Stop(); }
    }
}
