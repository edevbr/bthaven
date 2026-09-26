using BTHaven.Core.Bluetooth;

namespace BTHaven.Core.Tests;

public sealed class DeviceWatcherStartupGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Shutdown_stop_releases_a_wait_that_never_saw_enumeration_completed()
    {
        var gate = new DeviceWatcherStartupGate();

        Assert.True(gate.TryReportStop(DeviceWatcherStopKind.Shutdown));

        await gate.Completion.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Premature_stop_fails_the_wait_instead_of_completing_it()
    {
        var gate = new DeviceWatcherStartupGate();

        Assert.True(gate.TryReportStop(DeviceWatcherStopKind.Premature));

        Assert.True(gate.Completion.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.Completion.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Premature_stop_keeps_the_wait_failed_when_enumeration_completes_later()
    {
        var gate = new DeviceWatcherStartupGate();

        Assert.True(gate.TryReportStop(DeviceWatcherStopKind.Premature));

        // A late enumeration completion must not release the failed wait as a success: the caller
        // already observed a partial device list.
        Assert.False(gate.TryComplete());
        Assert.True(gate.Completion.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.Completion.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Enumeration_completion_is_not_overwritten_by_a_later_stop()
    {
        var gate = new DeviceWatcherStartupGate();

        Assert.True(gate.TryComplete());
        Assert.False(gate.TryReportStop(DeviceWatcherStopKind.Premature));

        await gate.Completion.WaitAsync(Timeout);
    }
}
