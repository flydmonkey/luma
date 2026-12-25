namespace Luma.Core.Session;

public enum RecordingOperation { None, Countdown, Starting, Rotating, Stopping }
public enum RecordingAction { None, Stop, Close }

/// <summary>Serializes commands on the UI dispatcher, including the idle gap between files.</summary>
public sealed class RecordingCoordinator
{
    public RecordingOperation Operation { get; private set; }
    public bool Busy => Operation != RecordingOperation.None;
    public bool ExitRequested { get; private set; }
    public bool StopRequested { get; private set; }
    public bool RemoteStop { get; private set; }

    public void Begin(RecordingOperation operation)
    {
        if (Busy || operation == RecordingOperation.None) throw new InvalidOperationException();
        Operation = operation;
    }

    public void BeginCountdown()
    {
        if (Operation != RecordingOperation.Starting) throw new InvalidOperationException();
        Operation = RecordingOperation.Countdown;
    }

    public RecordingAction RequestStop(SessionPhase phase, bool remote = false, bool exit = false)
    {
        ExitRequested |= exit;
        if (!Busy && phase == SessionPhase.Idle)
            return ExitRequested ? RecordingAction.Close : RecordingAction.None;

        RemoteStop = remote && (!StopRequested || RemoteStop) && !ExitRequested;
        StopRequested = true;
        return !Busy && phase is SessionPhase.Recording or SessionPhase.Paused
            ? RecordingAction.Stop : RecordingAction.None;
    }

    public RecordingAction Finish(SessionPhase phase, bool failed = false)
    {
        Operation = RecordingOperation.None;
        if (!failed && StopRequested && phase is SessionPhase.Recording or SessionPhase.Paused)
            return RecordingAction.Stop;
        if (!failed && phase == SessionPhase.Processing) return RecordingAction.None;

        var close = !failed && ExitRequested && phase == SessionPhase.Idle;
        StopRequested = RemoteStop = ExitRequested = false;
        return close ? RecordingAction.Close : RecordingAction.None;
    }
}
