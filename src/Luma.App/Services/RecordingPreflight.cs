using Luma.Core.Session;
using Luma.Obs;
using Windows.Devices.Enumeration;

namespace Luma.App.Services;

internal static class RecordingPreflight
{
    public static void CheckLocal(RecordingRequest request)
    {
        var target = request.Target;
        if (target.Mode == CaptureMode.AudioOnly && !RecordingChecks.HasAudibleInput(request))
            throw new InvalidOperationException(UiCopy.T("rec.noaudio"));

        if (request.CaptureMicrophone && Denied(DeviceClass.AudioCapture) ||
            request.Overlay?.CameraEnabled == true && Denied(DeviceClass.VideoCapture))
            throw new InvalidOperationException(UiCopy.T("check.privacy"));

        if (target.Mode == CaptureMode.Window && !DisplayCatalog.ListWindows().Any(w =>
            w.ObsWindowId == target.WindowId && !w.Minimized && w.Width > 1 && w.Height > 1))
            throw new InvalidOperationException(UiCopy.T("check.target"));

        try { RecordingChecks.VerifyDestination(Path.GetDirectoryName(request.OutputPath)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException(UiCopy.T("check.folder") + " " + ex.Message, ex);
        }
    }

    public static void CheckHost(RecordingRequest request, HostStatus status)
    {
        var errors = new List<string>();
        if (!status.TargetAvailable) errors.Add(UiCopy.T("check.target"));
        if (string.IsNullOrWhiteSpace(status.EncoderName)) errors.Add(UiCopy.T("check.encoder"));
        if (request.CaptureSystemAudio && !status.SystemAudioAvailable) errors.Add(UiCopy.T("check.system"));
        if (request.CaptureMicrophone && !status.MicrophoneAvailable) errors.Add(UiCopy.T("check.mic"));
        if (request.Overlay?.CameraEnabled == true && !status.CameraAvailable) errors.Add(UiCopy.T("check.camera"));
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
    }

    // Never request access or start streaming from an input during a check.
    private static bool Denied(DeviceClass device)
    {
        try
        {
            var access = DeviceAccessInformation.CreateFromDeviceClass(device).CurrentStatus;
            return access is DeviceAccessStatus.DeniedByUser or DeviceAccessStatus.DeniedBySystem;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            return false; // Some desktop drivers only support enumeration through OBS.
        }
    }
}
