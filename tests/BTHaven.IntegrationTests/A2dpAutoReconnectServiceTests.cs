using System.Collections.Concurrent;
using BTHaven.Core.Audio;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.IntegrationTests;

public sealed class A2dpAutoReconnectServiceTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Target_unavailable_retries_without_connecting()
    {
        var sink = new FakeReconnectSink();
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);

        await service.EnableAsync("target");
        await delay.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, sink.ConnectCalls);
        Assert.Equal([TimeSpan.FromSeconds(1)], delay.Durations.ToArray());
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Connect_false_schedules_the_next_retry()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
        };
        sink.ConnectionResults.Enqueue(false);
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);

        await service.EnableAsync("target");
        await delay.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, sink.ConnectCalls);
        Assert.Equal([TimeSpan.FromSeconds(1)], delay.Durations.ToArray());
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Retry_schedule_is_one_two_five_ten_thirty_sixty_seconds()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
        };
        for (var index = 0; index < 7; index++)
        {
            sink.ConnectionResults.Enqueue(false);
        }

        var delay = new ControlledDelay(completedCalls: 6);
        await using var service = CreateService(sink, delay);

        await service.EnableAsync("target");
        await delay.CallCountReached.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(
            [1d, 2d, 5d, 10d, 30d, 60d],
            delay.Durations.Select(duration => duration.TotalSeconds).Take(6).ToArray());
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Successful_connection_resets_backoff_after_closed_event()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
        };
        sink.ConnectionResults.Enqueue(false);
        sink.ConnectionResults.Enqueue(true);
        sink.ConnectionResults.Enqueue(false);
        var delay = new ControlledDelay(completedCalls: 1, stateWaitTimeout: TimeSpan.FromSeconds(30));
        await using var service = CreateService(sink, delay, TimeSpan.FromSeconds(30));

        await service.EnableAsync("target");
        await delay.StateWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await sink.StateChangedSubscriberAdded.Task.WaitAsync(TimeSpan.FromSeconds(1));
        sink.Close();
        await delay.SecondRetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal([1d, 1d], delay.Durations.Where(duration => duration == TimeSpan.FromSeconds(1)).Select(duration => duration.TotalSeconds).ToArray());
        Assert.True(delay.CanceledStateWaits > 0);
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Already_open_sink_waits_without_discovery_or_connect()
    {
        var sink = new FakeReconnectSink();
        sink.Open("target");
        var delay = new ControlledDelay(completedCalls: 0, stateWaitTimeout: TimeSpan.FromSeconds(30));
        await using var service = CreateService(sink, delay, TimeSpan.FromSeconds(30));

        await service.EnableAsync("target");
        await delay.StateWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, sink.DiscoveryCalls);
        Assert.Equal(0, sink.ConnectCalls);
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Closed_event_causes_a_new_connection_attempt()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
        };
        sink.ConnectionResults.Enqueue(true);
        sink.ConnectionResults.Enqueue(true);
        var delay = new ControlledDelay(completedCalls: 0, stateWaitTimeout: TimeSpan.FromSeconds(30));
        await using var service = CreateService(sink, delay, TimeSpan.FromSeconds(30));

        await service.EnableAsync("target");
        await delay.StateWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await sink.StateChangedSubscriberAdded.Task.WaitAsync(TimeSpan.FromSeconds(1));
        sink.Close();
        await sink.SecondConnectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(2, sink.ConnectCalls);
        await service.DisableAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task Disable_or_dispose_cancels_a_pending_retry_delay(bool dispose)
    {
        var sink = new FakeReconnectSink();
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);

        await service.EnableAsync("target");
        await delay.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        if (dispose)
        {
            await service.DisposeAsync();
        }
        else
        {
            await service.DisableAsync();
        }

        Assert.True(delay.CanceledDelays > 0);
        Assert.False(service.IsEnabled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Canceled_enable_does_not_start_the_reconnect_loop()
    {
        var sink = new FakeReconnectSink();
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.EnableAsync("target", cancellation.Token));

        Assert.False(service.IsEnabled);
        Assert.Equal(0, sink.DiscoveryCalls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Overlapping_enables_drain_the_previous_loop_before_starting_another()
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        await service.EnableAsync("first");

        var replacement = service.EnableAsync("second");
        Task latest;
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            latest = service.EnableAsync("third");

            Assert.False(replacement.IsCompleted);
            Assert.False(latest.IsCompleted);
            Assert.Equal(1, sink.DiscoveryCalls);
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await Task.WhenAll(replacement, latest).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(service.IsEnabled);
        await service.DisableAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(service.IsEnabled);
        Assert.Equal(2, delay.CanceledDelays);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Disable_during_replacement_waits_and_stops_the_replacement_loop()
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        await service.EnableAsync("first");

        var replacement = service.EnableAsync("second");
        Task disable;
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            disable = service.DisableAsync();

            Assert.False(disable.IsCompleted);
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await Task.WhenAll(replacement, disable).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(service.IsEnabled);
        Assert.Equal(1, delay.CanceledDelays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task Overlapping_stops_both_wait_for_the_running_loop(bool dispose)
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        await service.EnableAsync("target");

        var first = dispose ? service.DisposeAsync().AsTask() : service.DisableAsync();
        Task second;
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            second = service.DisableAsync();

            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(service.IsEnabled);
        Assert.Equal(1, sink.DiscoveryCalls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Enable_canceled_while_draining_the_previous_loop_does_not_start_a_replacement()
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        using var cancellation = new CancellationTokenSource();
        await service.EnableAsync("first");

        var replacement = service.EnableAsync("second", cancellation.Token);
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            cancellation.Cancel();
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => replacement.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(service.IsEnabled);
        Assert.Equal(1, sink.DiscoveryCalls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Enable_canceled_while_waiting_for_disable_does_not_wait_for_the_old_loop()
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        using var cancellation = new CancellationTokenSource();
        await service.EnableAsync("first");

        var disable = service.DisableAsync();
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            var replacement = service.EnableAsync("second", cancellation.Token);
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => replacement.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(disable.IsCompleted);
            Assert.Equal(1, sink.DiscoveryCalls);
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await disable.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(service.IsEnabled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Dispose_rejects_overlapping_and_subsequent_enables()
    {
        var sink = new FakeReconnectSink { HoldFirstDiscovery = true };
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = CreateService(sink, delay);
        await service.EnableAsync("first");

        var dispose = service.DisposeAsync().AsTask();
        Task replacement;
        try
        {
            await sink.FirstDiscoveryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            replacement = service.EnableAsync("second");
        }
        finally
        {
            sink.ReleaseFirstDiscovery.TrySetResult(true);
        }

        await dispose.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => replacement.WaitAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.EnableAsync("third"));
        Assert.False(service.IsEnabled);
        Assert.Equal(1, sink.DiscoveryCalls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Connect_fault_retries_with_the_backoff_schedule_instead_of_killing_the_loop()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
            ThrowOnConnect = true,
        };
        var delay = new ControlledDelay(completedCalls: 1);
        await using var service = CreateService(sink, delay);

        await service.EnableAsync("target");

        // Before the fix the loop faulted on the first connect and never attempted another one.
        await sink.SecondConnectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(service.IsEnabled);
        Assert.Contains(TimeSpan.FromSeconds(1), delay.Durations);
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Unexpected_loop_fault_reports_reconnect_as_disabled()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
            ThrowOnConnect = true,
        };
        var logger = new LoopFailureLogger();
        var delay = new ThrowingDelay();
        await using var service = CreateService(sink, delay.DelayAsync, logger);

        await service.EnableAsync("target");

        await logger.LoopFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(service.IsEnabled);
        Assert.Contains("A2DP.AutoReconnect.LoopFailed", logger.Events);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Unexpected_cancellation_from_the_loop_is_reported_instead_of_swallowed()
    {
        var sink = new FakeReconnectSink
        {
            AvailableDevices = [CreateTarget("target")],
            ThrowOnConnect = true,
        };
        var logger = new LoopFailureLogger();
        await using var service = new A2dpAutoReconnectService(
            sink, logger, new ThrowingCanceledDelay().DelayAsync, TimeSpan.FromMilliseconds(30));

        await service.EnableAsync("target");

        // The OCE does not come from this loop's own source, so it must end the policy honestly.
        await logger.LoopFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(service.IsEnabled);
        Assert.Contains("A2DP.AutoReconnect.LoopFailed", logger.Events);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Disabling_the_loop_is_not_reported_as_a_loop_failure()
    {
        var sink = new FakeReconnectSink { AvailableDevices = [CreateTarget("target")] };
        var logger = new LoopFailureLogger();
        var delay = new ControlledDelay(completedCalls: 0);
        await using var service = new A2dpAutoReconnectService(
            sink, logger, delay.DelayAsync, TimeSpan.FromMilliseconds(30));

        await service.EnableAsync("target");
        await delay.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await service.DisableAsync();

        Assert.False(service.IsEnabled);
        Assert.DoesNotContain("A2DP.AutoReconnect.LoopFailed", logger.Events);
    }

    private static A2dpAutoReconnectService CreateService(
        FakeReconnectSink sink,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        IWindowsDiagnosticLogger logger)
        => new(sink, logger, delayAsync, TimeSpan.FromMilliseconds(30));

    private static A2dpAutoReconnectService CreateService(
        FakeReconnectSink sink,
        ControlledDelay delay,
        TimeSpan? stateWaitTimeout = null)
        => new(
            sink,
            NullDiagnosticLogger.Instance,
            delay.DelayAsync,
            stateWaitTimeout ?? TimeSpan.FromMilliseconds(30));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Opens_only_after_windows_connects_the_target_and_the_phone_grace_ends()
    {
        var sink = new FakeReconnectSink { AvailableDevices = [CreateTarget("target")] };
        var logger = new LoopFailureLogger();
        var durations = new ConcurrentQueue<TimeSpan>();
        await using var service = CreateService(sink, GraceOnlyDelay(durations), logger);

        service.ReportWindowsConnection("target", isConnected: false);
        await service.EnableAsync("target");
        await logger.Seen("A2DP.AutoReconnect.WaitingForWindowsLink").WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, sink.DiscoveryCalls);
        Assert.Equal(0, sink.ConnectCalls);

        service.ReportWindowsConnection("target", isConnected: true);
        await logger.Seen("A2DP.AutoReconnect.Succeeded").WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, sink.ConnectCalls);
        Assert.Contains(A2dpAutoReconnectService.PhoneOpenGrace, durations);
        await service.DisableAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Audio_closed_on_a_live_link_waits_for_the_next_windows_connection()
    {
        var sink = new FakeReconnectSink { AvailableDevices = [CreateTarget("target")] };
        var logger = new LoopFailureLogger();
        await using var service = CreateService(sink, GraceOnlyDelay(new ConcurrentQueue<TimeSpan>()), logger);

        service.ReportWindowsConnection("target", isConnected: true);
        await service.EnableAsync("target");
        await logger.Seen("A2DP.AutoReconnect.Succeeded").WaitAsync(TimeSpan.FromSeconds(1));
        await sink.StateChangedSubscriberAdded.Task.WaitAsync(TimeSpan.FromSeconds(1));

        sink.Close();
        await logger.Seen("A2DP.AutoReconnect.HeldOnLiveLink").WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, sink.ConnectCalls);

        service.ReportWindowsConnection("target", isConnected: false);
        await logger.Seen("A2DP.AutoReconnect.WaitingForWindowsLink").WaitAsync(TimeSpan.FromSeconds(1));
        service.ReportWindowsConnection("target", isConnected: true);
        await sink.SecondConnectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(2, sink.ConnectCalls);
        await service.DisableAsync();
    }

    // Only the phone grace completes; every other wait (state wait, backoff) blocks until cancelled.
    private static Func<TimeSpan, CancellationToken, Task> GraceOnlyDelay(ConcurrentQueue<TimeSpan> durations) =>
        (duration, cancellationToken) =>
        {
            durations.Enqueue(duration);
            return duration == A2dpAutoReconnectService.PhoneOpenGrace
                ? Task.CompletedTask
                : Task.Delay(Timeout.Infinite, cancellationToken);
        };

    private static RemoteAudioDeviceInfo CreateTarget(string id)
        => new(id, "Target", null, null);

    private sealed class ThrowingDelay
    {
        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated scheduler failure.");
    }

    // Cancellation that does not come from the service's own loop source.
    private sealed class ThrowingCanceledDelay
    {
        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
            throw new OperationCanceledException("Simulated unrelated cancellation.");
    }

    private sealed class LoopFailureLogger : IWindowsDiagnosticLogger
    {
        public TaskCompletionSource<bool> LoopFailed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> Events { get; } = new();

        public void Trace(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public void Debug(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public void Warning(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public void Critical(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Track(eventName);

        public IReadOnlyList<string> ReadRecent(int maxLines = 2000, bool redactSensitive = false) => [];

        public void Flush()
        {
        }

        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> seen = new();

        public Task Seen(string eventName) => SeenSource(eventName).Task;

        private TaskCompletionSource<bool> SeenSource(string eventName) =>
            seen.GetOrAdd(eventName, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private void Track(string eventName)
        {
            Events.Enqueue(eventName);
            SeenSource(eventName).TrySetResult(true);
            if (eventName == "A2DP.AutoReconnect.LoopFailed")
            {
                LoopFailed.TrySetResult(true);
            }
        }
    }

    private sealed class ControlledDelay
    {

        private readonly int completedCalls;
        private readonly TimeSpan stateWaitTimeout;
        private readonly ConcurrentQueue<TimeSpan> durations = new();
        private int callCount;
        private int oneSecondCount;

        public ControlledDelay(int completedCalls, TimeSpan? stateWaitTimeout = null)
        {
            this.completedCalls = completedCalls;
            this.stateWaitTimeout = stateWaitTimeout ?? TimeSpan.FromMilliseconds(30);
        }

        public TaskCompletionSource<bool> FirstCallStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> CallCountReached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> StateWaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> SecondRetryStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerable<TimeSpan> Durations => durations;

        public int CanceledDelays { get; private set; }

        public int CanceledStateWaits { get; private set; }

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            durations.Enqueue(duration);
            var call = Interlocked.Increment(ref callCount);
            FirstCallStarted.TrySetResult(true);
            if (duration == stateWaitTimeout)
            {
                StateWaitStarted.TrySetResult(true);
                return WaitForCancellationAsync(cancellationToken, isStateWait: true);
            }

            if (duration == TimeSpan.FromSeconds(1)
                && Interlocked.Increment(ref oneSecondCount) == 2)
            {
                SecondRetryStarted.TrySetResult(true);
            }

            if (call == 6)
            {
                CallCountReached.TrySetResult(true);
            }

            if (call <= completedCalls)
            {
                return Task.CompletedTask;
            }

            return WaitForCancellationAsync(cancellationToken, isStateWait: false);
        }

        private async Task WaitForCancellationAsync(CancellationToken cancellationToken, bool isStateWait)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (isStateWait)
                {
                    CanceledStateWaits++;
                }
                else
                {
                    CanceledDelays++;
                }
            }
        }
    }

    private sealed class FakeReconnectSink : IA2dpReconnectSink
    {
        private Action<MediaAudioSinkState>? stateChanged;
        private int discoveryCalls;

        public bool HoldFirstDiscovery { get; init; }

        public TaskCompletionSource<bool> FirstDiscoveryCanceled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseFirstDiscovery { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<RemoteAudioDeviceInfo> AvailableDevices { get; init; } = [];

        public Queue<bool> ConnectionResults { get; } = new();

        public TaskCompletionSource<bool> StateChangedSubscriberAdded { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> SecondConnectionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsEnabled { get; private set; }

        public string? DeviceId { get; private set; }

        public MediaAudioSinkState State { get; private set; } = MediaAudioSinkState.Disabled;

        public int DiscoveryCalls => Volatile.Read(ref discoveryCalls);

        public int ConnectCalls { get; private set; }

        public event Action<MediaAudioSinkState>? StateChanged
        {
            add
            {
                stateChanged += value;
                StateChangedSubscriberAdded.TrySetResult(true);
            }
            remove => stateChanged -= value;
        }

        public async Task<IReadOnlyList<RemoteAudioDeviceInfo>> GetAvailableDevicesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref discoveryCalls) == 1 && HoldFirstDiscovery)
            {
                using var registration = cancellationToken.Register(
                    () => FirstDiscoveryCanceled.TrySetResult(true));
                // Model a native operation that observes cancellation only after returning.
                await ReleaseFirstDiscovery.Task.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return AvailableDevices;
        }

        public bool ThrowOnConnect { get; init; }

        public Task<bool> ConnectAsync(string requestedDeviceId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCalls++;
            if (ConnectCalls == 2)
            {
                SecondConnectionStarted.TrySetResult(true);
            }

            if (ThrowOnConnect)
            {
                throw new InvalidOperationException("Simulated connect failure.");
            }

            var connected = ConnectionResults.Count == 0 || ConnectionResults.Dequeue();
            if (connected)
            {
                Open(requestedDeviceId);
            }
            else
            {
                State = MediaAudioSinkState.Failed;
                IsEnabled = false;
                DeviceId = null;
            }

            return Task.FromResult(connected);
        }

        public void Open(string requestedDeviceId)
        {
            IsEnabled = true;
            DeviceId = requestedDeviceId;
            State = MediaAudioSinkState.Opened;
        }

        public void Close()
        {
            IsEnabled = false;
            DeviceId = null;
            State = MediaAudioSinkState.Disabled;
            stateChanged?.Invoke(MediaAudioSinkState.Disabled);
        }
    }
}
