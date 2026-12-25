using Luma.App.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Luma.App.Views;

internal sealed class DevicePreviewWindow
{
    private readonly ContentDialog _dialog = new();
    private readonly string? _micId;
    private readonly string? _cameraId;
    private readonly TextBlock _micName = Caption();
    private readonly TextBlock _cameraName = Caption();
    private readonly TextBlock _listeningOn = Caption();
    private readonly Button _testMic = new() { Content = UiCopy.T("preview.mic") };
    private readonly Button _showCamera = new() { Content = UiCopy.T("preview.camera") };
    private readonly ToggleButton _listen = new() { Content = UiCopy.T("preview.listen"), IsEnabled = false };
    private readonly ProgressBar _level = new() { Minimum = 0, Maximum = 60, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _decibels = new() { Text = "−∞ dB", MinWidth = 64, TextAlignment = TextAlignment.Right };
    private readonly MediaPlayerElement _video = new()
    {
        AreTransportControlsEnabled = false, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed
    };
    private readonly FontIcon _placeholder = new() { Glyph = "\uE714", FontSize = 40, Foreground = new SolidColorBrush(Colors.Gray) };
    private readonly InfoBar _notice = new() { Severity = InfoBarSeverity.Warning };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private MicrophonePreview? _mic;
    private MediaCapture? _camera;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private bool _closed;

    public DevicePreviewWindow(string? micId, string? micName, string? cameraId, string? cameraName)
    {
        _micId = micId;
        _cameraId = cameraId;
        _micName.Text = micName ?? UiCopy.T("settings.audio.micdev.ph");
        _cameraName.Text = cameraName ?? UiCopy.T("settings.camera.dev.ph");
        _dialog.Title = UiCopy.T("preview.title");
        AutomationProperties.SetName(_level, UiCopy.T("settings.audio.micvol"));
        _testMic.Click += async (_, _) => await ToggleMicrophoneAsync();
        _listen.Click += async (_, _) => await ToggleListeningAsync();
        _showCamera.Click += async (_, _) => await ToggleCameraAsync();
        _timer.Tick += (_, _) => ReadLevel();
        _dialog.CloseButtonText = UiCopy.T("common.close");

        _dialog.Content = new ScrollViewer
        {
            MaxHeight = 470, MinWidth = 390,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Padding = new Thickness(0, 0, 10, 0),
                Spacing = 10,
                Children =
                {
                    _notice,
                    Row(Heading("settings.audio.mic", _micName), _testMic),
                    Row(_level, _decibels),
                    Row(_listeningOn, _listen),
                    Caption(UiCopy.T("preview.feedback")),
                    new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6),
                        Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
                    Row(Heading("sec.camera", _cameraName), _showCamera),
                    new Border
                    {
                        Height = 202, CornerRadius = new CornerRadius(6),
                        Background = new SolidColorBrush(Colors.Black),
                        Child = new Grid { Children = { _placeholder, _video } }
                    },
                    Caption(UiCopy.T("preview.notSaved"))
                }
            }
        };
        _dialog.Closing += (_, _) => ReleaseDevices();
    }

    public async Task ShowAsync(Window owner)
    {
        _dialog.XamlRoot = owner.Content.XamlRoot;
        try { await _dialog.ShowAsync(); }
        finally { ReleaseDevices(); }
    }

    public void ShutDown()
    {
        if (_closed) return;
        ReleaseDevices();
        _dialog.Hide();
    }

    private void ReleaseDevices()
    {
        if (_closed) return;
        _closed = true;
        StopMicrophone();
        StopCamera();
    }

    private async Task ToggleMicrophoneAsync()
    {
        if (_closed) return;
        if (_mic is not null) { StopMicrophone(); return; }
        _notice.IsOpen = false;
        _testMic.IsEnabled = false;
        _testMic.Content = UiCopy.T("preview.wait");
        var mic = _mic = new MicrophonePreview();
        var queue = _dialog.DispatcherQueue;
        mic.Failed += () => queue.TryEnqueue(() =>
        {
            if (mic != _mic) return;
            StopMicrophone();
            Warn();
        });
        mic.OutputChanged += () => queue.TryEnqueue(() =>
        {
            if (mic != _mic || _listen.IsChecked != true) return;
            StopListening();
            Warn("preview.outputChanged");
        });
        try
        {
            var name = await mic.StartAsync(_micId);
            if (mic != _mic) return;
            _micName.Text = name;
            _testMic.Content = UiCopy.T("preview.micStop");
            _testMic.IsEnabled = _listen.IsEnabled = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            if (mic != _mic) return;
            StopMicrophone();
            WarnFor(ex);
        }
    }

    private void ReadLevel()
    {
        if (_mic is null) return;
        try
        {
            var peak = _mic.ReadPeak();
            var db = Math.Max(-60, 20 * Math.Log10(peak));
            _level.Value = db + 60;
            _decibels.Text = peak == 0 ? "−∞ dB" : $"{db:0} dB";
        }
        catch
        {
            StopMicrophone();
            Warn();
        }
    }

    private async Task ToggleListeningAsync()
    {
        if (_mic is not { } mic) return;
        if (_listen.IsChecked != true) { StopListening(); return; }
        _notice.IsOpen = false;
        _listen.IsEnabled = false;
        try
        {
            var output = await mic.ListenAsync();
            if (_mic == mic) _listeningOn.Text = output;
        }
        catch (Exception ex)
        {
            if (_mic != mic || _listen.IsChecked != true) return;
            StopListening();
            WarnFor(ex);
        }
        finally
        {
            if (_mic == mic) _listen.IsEnabled = true;
        }
    }

    private void StopListening()
    {
        _mic?.StopListening();
        _listen.IsChecked = false;
        _listeningOn.Text = "";
    }

    private void StopMicrophone()
    {
        _timer.Stop();
        var mic = _mic;
        _mic = null;
        mic?.Dispose();
        if (_closed) return;
        _testMic.Content = UiCopy.T("preview.mic");
        _testMic.IsEnabled = true;
        _listen.IsEnabled = false;
        _listen.IsChecked = false;
        _listeningOn.Text = "";
        _level.Value = 0;
        _decibels.Text = "−∞ dB";
    }

    private async Task ToggleCameraAsync()
    {
        if (_closed) return;
        if (_camera is not null) { StopCamera(); return; }
        _notice.IsOpen = false;
        _showCamera.Content = UiCopy.T("preview.wait");
        _showCamera.IsEnabled = false;
        MediaCapture? camera = null;
        var queue = _dialog.DispatcherQueue;
        void Failed() => queue.TryEnqueue(() =>
        {
            if (_camera != camera) return;
            StopCamera();
            Warn();
        });
        try
        {
            camera = _camera = new MediaCapture();
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (_camera != camera) return;
            var useDefault = string.IsNullOrWhiteSpace(_cameraId) || _cameraId == "default";
            var selected = devices.FirstOrDefault(d => d.IsEnabled &&
                (useDefault || string.Equals(d.Id, _cameraId, StringComparison.OrdinalIgnoreCase)))
                ?? throw new InvalidOperationException();
            camera.Failed += (_, _) => Failed();
            await camera.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                VideoDeviceId = selected.Id,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            });
            if (_camera != camera) return;
            var frame = camera.FrameSources.Values
                .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                .FirstOrDefault(s => s.Info.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord)
                ?? throw new InvalidOperationException();
            _source = MediaSource.CreateFromMediaFrameSource(frame);
            _player = new MediaPlayer { IsMuted = true, RealTimePlayback = true };
            _player.MediaFailed += (_, _) => Failed();
            _player.Source = _source;
            _video.SetMediaPlayer(_player);
            _video.Visibility = Visibility.Visible;
            _player.Play();
            _cameraName.Text = selected.Name;
            _placeholder.Visibility = Visibility.Collapsed;
            _showCamera.Content = UiCopy.T("preview.cameraStop");
            _showCamera.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (_camera != camera) return;
            StopCamera();
            WarnFor(ex);
        }
    }

    private void StopCamera()
    {
        var camera = _camera;
        _camera = null;
        if (_player is not null)
        {
            ReleaseCameraResource(() => _video.SetMediaPlayer(null));
            ReleaseCameraResource(_player.Dispose);
            _player = null;
        }
        if (_source is not null) ReleaseCameraResource(_source.Dispose);
        _source = null;
        if (camera is not null) ReleaseCameraResource(camera.Dispose);
        if (_closed) return;
        _video.Visibility = Visibility.Collapsed;
        _placeholder.Visibility = Visibility.Visible;
        _showCamera.IsEnabled = true;
        _showCamera.Content = UiCopy.T("preview.camera");
    }

    private static void ReleaseCameraResource(Action release)
    {
        try { release(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            // A disconnected camera may already have invalidated its player or frame source.
        }
    }

    private void WarnFor(Exception ex) => Warn(ex is UnauthorizedAccessException ? "check.privacy" : "preview.unavailable");

    private void Warn(string key = "preview.unavailable")
    {
        _notice.Message = UiCopy.T(key);
        _notice.IsOpen = true;
    }

    private static TextBlock Caption(string text = "") => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.76,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static StackPanel Heading(string key, TextBlock device) => new()
    {
        Spacing = 2,
        Children = { new TextBlock { Text = UiCopy.T(key), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, device }
    };

    private static Grid Row(FrameworkElement label, FrameworkElement action)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(action, 1);
        row.Children.Add(label);
        row.Children.Add(action);
        return row;
    }
}
