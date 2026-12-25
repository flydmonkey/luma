namespace Luma.Core.Session;

public enum RecordingWarning { BlackScreen, DroppedFrames, Silence }

/// <summary>The host measures sustained problems. Only notify once per problem per take.</summary>
public sealed class RecordingWarnings
{
    private readonly HashSet<RecordingWarning> _sent = [];

    public IReadOnlyList<RecordingWarning> Observe(EngineStatus status)
    {
        if (status.Phase != SessionPhase.Recording) return [];
        var raised = new List<RecordingWarning>();
        if (status.BlackScreen && _sent.Add(RecordingWarning.BlackScreen)) raised.Add(RecordingWarning.BlackScreen);
        if (status.SustainedFrameDrops && _sent.Add(RecordingWarning.DroppedFrames)) raised.Add(RecordingWarning.DroppedFrames);
        if (status.AudioSilent && _sent.Add(RecordingWarning.Silence)) raised.Add(RecordingWarning.Silence);
        return raised;
    }
}

public static class RecordingChecks
{
    public static void VerifyDestination(string folder)
    {
        Directory.CreateDirectory(folder);
        // Exercise actual write access (including controlled folders) without ever opening a user's file.
        using var file = new FileStream(Path.Combine(folder, $".luma-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        file.WriteByte(0);
        file.Flush();
    }

    public static bool HasAudibleInput(RecordingRequest request) =>
        request.CaptureSystemAudio && request.SystemVolume > 0 ||
        request.CaptureMicrophone && !request.MicrophoneMuted && request.MicrophoneVolume > 0;
}
