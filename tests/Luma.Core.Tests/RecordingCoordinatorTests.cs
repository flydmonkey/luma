using Luma.Core.Session;

namespace Luma.Core.Tests;

public sealed class RecordingCoordinatorTests
{
    [Theory]
    [InlineData(RecordingOperation.Countdown)]
    [InlineData(RecordingOperation.Starting)]
    [InlineData(RecordingOperation.Rotating)]
    [InlineData(RecordingOperation.Stopping)]
    public void Exit_waits_for_the_operation_even_while_the_engine_is_idle(RecordingOperation op)
    {
        var commands = new RecordingCoordinator();
        commands.Begin(op);
        Assert.Equal(RecordingAction.None, commands.RequestStop(SessionPhase.Idle, exit: true));
        Assert.True(commands.StopRequested);
        Assert.Equal(RecordingAction.Close, commands.Finish(SessionPhase.Idle));
        Assert.False(commands.Busy);
    }

    [Fact]
    public void Stop_during_rotation_prevents_restart_or_stops_a_newly_started_file_once()
    {
        var commands = new RecordingCoordinator();
        commands.Begin(RecordingOperation.Rotating);
        Assert.Equal(RecordingAction.None, commands.RequestStop(SessionPhase.Processing, remote: true));
        Assert.True(commands.StopRequested);
        Assert.True(commands.RemoteStop);
        Assert.Equal(RecordingAction.None, commands.Finish(SessionPhase.Idle));
        Assert.False(commands.StopRequested);

        commands.Begin(RecordingOperation.Rotating);
        commands.RequestStop(SessionPhase.Idle, remote: true);
        commands.RequestStop(SessionPhase.Recording, exit: true);
        Assert.False(commands.RemoteStop);
        Assert.Equal(RecordingAction.Stop, commands.Finish(SessionPhase.Recording));
        commands.Begin(RecordingOperation.Stopping);
        Assert.Equal(RecordingAction.None, commands.RequestStop(SessionPhase.Processing));
        Assert.Equal(RecordingAction.Close, commands.Finish(SessionPhase.Idle));
    }

    [Fact]
    public void Failed_stop_cancels_exit_and_releases_the_next_recording()
    {
        var commands = new RecordingCoordinator();
        Assert.Equal(RecordingAction.Stop, commands.RequestStop(SessionPhase.Paused, exit: true));
        commands.Begin(RecordingOperation.Stopping);
        Assert.Equal(RecordingAction.None, commands.Finish(SessionPhase.Idle, failed: true));
        Assert.False(commands.ExitRequested);
        Assert.False(commands.StopRequested);
        commands.Begin(RecordingOperation.Starting);
        Assert.Equal(RecordingAction.None, commands.Finish(SessionPhase.Recording));
    }

    [Fact]
    public void Exit_does_not_overtake_a_late_native_idle()
    {
        var commands = new RecordingCoordinator();
        commands.RequestStop(SessionPhase.Processing, exit: true);
        Assert.Equal(RecordingAction.None, commands.Finish(SessionPhase.Processing));
        Assert.Equal(RecordingAction.Close, commands.Finish(SessionPhase.Idle));
    }
}
