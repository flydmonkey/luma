using Luma.Core.Settings;

namespace Luma.Core.Session;

public static class SegmentGate
{
    public static bool Due(AutomationSettings settings, EngineStatus status)
    {
        if (!settings.SegmentEnabled || status.NativeSegments || status.Phase != SessionPhase.Recording)
        {
            return false;
        }

        // The host reports encoded time (excluding pauses) and the current muxer path.
        // For MOV the requested destination won't exist until remuxing finishes.
        var bytes = settings.SegmentMaxMegabytes > 0 ? status.SizeBytes ?? FileSize(status.OutputPath) : 0;
        return Due(true, status.EncodedDuration, bytes, settings.SegmentMinutes, settings.SegmentMaxMegabytes);
    }

    public static long FileSize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A transient failure to read the active file must not interrupt recording.
            return 0;
        }
    }

    public static bool Due(bool enabled, TimeSpan elapsed, long bytes, int minutes, int maxMegabytes)
    {
        if (!enabled)
        {
            return false;
        }

        if (minutes > 0 && elapsed >= TimeSpan.FromMinutes(minutes))
        {
            return true;
        }

        return maxMegabytes > 0 && bytes >= maxMegabytes * 1024L * 1024L;
    }
}

public static class RecordingFiles
{
    public static string NextOutputPath(string folder, CaptureMode mode, string format, DateTime localTime)
    {
        var extension = mode == CaptureMode.AudioOnly ? ".m4a" : RecordingContainers.VideoExtension(format);
        var stem = Path.Combine(folder, $"Luma-{localTime:yyyyMMdd-HHmmss}");
        for (var index = 0; ; index++)
        {
            var path = index == 0 ? stem + extension : $"{stem}-{index}{extension}";
            if (!Path.Exists(path) && !Path.Exists(path + ".partial.mkv"))
            {
                return path;
            }
        }
    }
}

public static class EncoderNotice
{
    public static bool FellBackToSoftware(bool hardwareRequested, CaptureMode mode, EngineStatus status) =>
        hardwareRequested
        && mode != CaptureMode.AudioOnly
        && status.Phase is SessionPhase.Recording or SessionPhase.Paused
        && !status.UsedHardware;
}

public static class RecordingChrome
{
    public static bool ShowBar(bool enabled, bool fromLan, bool silentMode) =>
        enabled && !(fromLan && silentMode);
}
