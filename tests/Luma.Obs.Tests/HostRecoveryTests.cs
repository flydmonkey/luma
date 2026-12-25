using System.IO.Pipes;
using Luma.Core.Session;

namespace Luma.Obs.Tests;

public sealed class HostRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_interrupts_a_stuck_read_but_never_a_late_idle(bool interrupt)
    {
        var name = $"luma-test-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(timeout.Token), client.ConnectAsync(timeout.Token));
        using var host = new ObsHostClient(client);
        using var reader = new StreamReader(server, leaveOpen: true);
        await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
        var stop = host.StopAsync();
        Assert.Same(stop, host.StopAsync());
        Assert.Contains("stop", await reader.ReadLineAsync(timeout.Token));
        await writer.WriteLineAsync("""{"ok":true,"phase":4}""");
        Assert.Contains("status", await reader.ReadLineAsync(timeout.Token));
        var recover = host.GetRecoveryAction();
        Assert.NotNull(recover);
        if (interrupt) Assert.True(recover());
        else await writer.WriteLineAsync("""{"ok":true,"phase":0}""");
        // No final file is supplied. Both stops must fail without publishing a file.
        var error = await Record.ExceptionAsync(() => stop.WaitAsync(timeout.Token));
        Assert.NotNull(error);
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(SessionPhase.Idle, host.GetStatus().Phase);
        Assert.False(recover());
        Assert.Null(host.GetRecoveryAction());
    }
}
