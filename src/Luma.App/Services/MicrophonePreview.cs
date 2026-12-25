using System.Runtime.InteropServices;
using Luma.Core.Session;
using Windows.Devices.Enumeration;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;

namespace Luma.App.Services;

// All graph changes and meter reads happen on the preview's UI thread.
internal sealed class MicrophonePreview : IDisposable
{
    private AudioGraph? _graph;
    private AudioDeviceInputNode? _input;
    private AudioDeviceOutputNode? _headphones;
    private AudioFrameOutputNode? _meter;
    private readonly float[] _samples = new float[1024];
    private bool _disposed;
    private bool _watchingOutput;
    private int _outputVersion;

    public event Action? Failed;
    public event Action? OutputChanged;

    public async Task<string> StartAsync(string? selectedId)
    {
        var id = AudioDeviceId.IsDefault(selectedId)
            ? MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Communications)
            : selectedId;
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.AudioCapture);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var device = devices.FirstOrDefault(d => d.IsEnabled &&
            string.Equals(AudioDeviceId.ToWasapi(d.Id), AudioDeviceId.ToWasapi(id), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException();

        var created = await AudioGraph.CreateAsync(new AudioGraphSettings(AudioRenderCategory.Media));
        if (created.Status != AudioGraphCreationStatus.Success) throw new InvalidOperationException();
        if (_disposed)
        {
            created.Graph.Dispose();
            throw new ObjectDisposedException(nameof(MicrophonePreview));
        }
        _graph = created.Graph;
        _graph.UnrecoverableErrorOccurred += OnGraphError;
        var capture = await _graph.CreateDeviceInputNodeAsync(MediaCategory.Other, _graph.EncodingProperties, device);
        if (capture.Status != AudioDeviceNodeCreationStatus.Success) throw new InvalidOperationException();
        if (_disposed)
        {
            capture.DeviceInputNode.Dispose();
            throw new ObjectDisposedException(nameof(MicrophonePreview));
        }
        _input = capture.DeviceInputNode;
        var format = AudioEncodingProperties.CreatePcm(_graph.EncodingProperties.SampleRate, 1, 32);
        format.Subtype = MediaEncodingSubtypes.Float;
        _meter = _graph.CreateFrameOutputNode(format);
        _input.AddOutgoingConnection(_meter);
        _graph.Start();
        return device.Name;
    }

    public async Task<string> ListenAsync()
    {
        if (_graph is null || _input is null || _disposed) throw new InvalidOperationException();
        var version = ++_outputVersion;
        MediaDevice.DefaultAudioRenderDeviceChanged += OnRenderChanged;
        _watchingOutput = true;
        var result = await _graph.CreateDeviceOutputNodeAsync();
        if (result.Status != AudioDeviceNodeCreationStatus.Success) throw new InvalidOperationException();
        if (_disposed || version != _outputVersion)
        {
            result.DeviceOutputNode.Dispose();
            throw new OperationCanceledException();
        }
        _headphones = result.DeviceOutputNode;
        // The meter stays at full gain. Only the explicitly requested monitor is attenuated.
        _input.AddOutgoingConnection(_headphones, 0.25);
        return _headphones.Device.Name;
    }

    public void StopListening()
    {
        ++_outputVersion;
        if (_watchingOutput)
        {
            _watchingOutput = false;
            MediaDevice.DefaultAudioRenderDeviceChanged -= OnRenderChanged;
        }
        var output = _headphones;
        _headphones = null;
        if (output is null) return;
        TryClose(() => _input?.RemoveOutgoingConnection(output));
        TryClose(output.Dispose);
    }

    public double ReadPeak()
    {
        if (_meter is null || _disposed) return 0;
        using var frame = _meter.GetFrame();
        using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
        using var reference = buffer.CreateReference();
        reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out var capacity);
        var count = checked((int)(Math.Min(capacity, buffer.Length) / sizeof(float)));
        var peak = 0f;
        for (var offset = 0; offset < count; offset += _samples.Length)
        {
            var length = Math.Min(_samples.Length, count - offset);
            Marshal.Copy(data + offset * sizeof(float), _samples, 0, length);
            for (var i = 0; i < length; ++i)
                peak = Math.Max(peak, Math.Abs(_samples[i]));
        }
        Array.Clear(_samples);
        return float.IsFinite(peak) ? Math.Clamp(peak, 0, 1) : 0;
    }

    private void OnGraphError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) => Failed?.Invoke();
    private void OnRenderChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args) => OutputChanged?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopListening();
        if (_graph is not null)
        {
            TryClose(() => _graph.UnrecoverableErrorOccurred -= OnGraphError);
            TryClose(_graph.Stop);
        }
        if (_input is not null) TryClose(_input.Dispose);
        if (_meter is not null) TryClose(_meter.Dispose);
        if (_graph is not null) TryClose(_graph.Dispose);
        Array.Clear(_samples);
    }

    private static void TryClose(Action close)
    {
        try { close(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            // A disconnected endpoint may already be closed. Always release the other nodes.
        }
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        void GetBuffer(out IntPtr data, out uint capacity);
    }
}
