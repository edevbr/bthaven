using System.Collections.Concurrent;
using BTHaven.Core.Audio;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Diagnostics;
using Windows.Media.Audio;

namespace BTHaven.IntegrationTests;

public sealed class A2dpSinkServiceTests
{
    [Fact]
    public async Task Concurrent_connects_dispose_the_previous_candidate_and_leave_only_the_winner_active()
    {
        var first = new FakeConnection("selector-a", waitForOpen: true);
        var second = new FakeConnection("selector-b");
        await using var service = CreateService(first, second);

        var firstTask = service.ConnectAsync(first.DeviceId);
        await first.OpenStarted.Task;
        var secondTask = service.ConnectAsync(second.DeviceId);
        first.AllowOpen();

        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.All(results, Assert.True);
        Assert.Equal(second.DeviceId, service.DeviceId);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(0, second.DisposeCount);
    }

    [Fact]
    public async Task Closed_event_from_previous_sender_does_not_change_the_current_connection()
    {
        var first = new FakeConnection("selector-a");
        var second = new FakeConnection("selector-b");
        await using var service = CreateService(first, second);

        Assert.True(await service.ConnectAsync(first.DeviceId));
        Assert.True(await service.ConnectAsync(second.DeviceId));

        first.RaiseClosed();

        Assert.Equal(second.DeviceId, service.DeviceId);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.True(service.IsEnabled);
    }

    [Fact]
    public async Task Open_failure_disposes_candidate_and_finishes_failed_without_active_device()
    {
        var failed = new FakeConnection(
            "selector-fail",
            openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue);
        await using var service = CreateService(failed);

        var opened = await service.ConnectAsync(failed.DeviceId);

        Assert.False(opened);
        Assert.Equal(MediaAudioSinkState.Failed, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
        Assert.Equal(1, failed.DisposeCount);
    }

    [Fact]
    public async Task Cancellation_during_a_failing_open_disposes_candidate_and_finishes_failed()
    {
        var connection = new FakeConnection(
            "selector-cancel",
            waitForOpen: true,
            openStatus: AudioPlaybackConnectionOpenResultStatus.RequestTimedOut);
        await using var service = CreateService(connection);
        using var cancellation = new CancellationTokenSource();

        var connectTask = service.ConnectAsync(connection.DeviceId, cancellation.Token);
        await connection.OpenStarted.Task;
        cancellation.Cancel();
        connection.AllowOpen();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await connectTask);

        Assert.Equal(MediaAudioSinkState.Failed, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task Cancellation_that_arrives_after_a_successful_open_keeps_the_stream()
    {
        var connection = new FakeConnection("selector-late-cancel", waitForOpen: true);
        await using var service = CreateService(connection);
        using var cancellation = new CancellationTokenSource();

        var connectTask = service.ConnectAsync(connection.DeviceId, cancellation.Token);
        await connection.OpenStarted.Task;
        cancellation.Cancel();
        connection.AllowOpen();

        Assert.True(await connectTask);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal(0, connection.DisposeCount);
    }

    [Fact]
    public async Task Disconnect_finishes_disabled_and_disposes_the_current_connection()
    {
        var connection = new FakeConnection("selector-disconnect");
        await using var service = CreateService(connection);

        Assert.True(await service.ConnectAsync(connection.DeviceId));
        await service.DisconnectAsync();

        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task Refresh_after_a_successful_connect_replaces_the_connection_without_intermediate_states()
    {
        var factory = new ConnectionFactory();
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        Assert.True(await service.ConnectAsync("phone"));
        var first = Assert.Single(factory.CreatedFor("phone"));
        var published = new ConcurrentQueue<MediaAudioSinkState>();
        service.StateChanged += published.Enqueue;

        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.Refreshed");

        var connections = factory.CreatedFor("phone");
        Assert.Equal(2, connections.Count);
        Assert.Equal(1, first.DisposeCount);
        var refreshed = connections[1];
        Assert.Equal(1, refreshed.StartCount);
        Assert.Equal(1, refreshed.OpenCount);
        Assert.Equal(0, refreshed.DisposeCount);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone", service.DeviceId);
        Assert.All(published, state => Assert.Equal(MediaAudioSinkState.Opened, state));
        // The refresh's own open does not schedule another refresh.
        Assert.Equal(1, delay.RequestCount);
    }

    // Field log: a warm OpenAsync returned Success while the connection still reported Closed and
    // StateChanged(Opened) followed ~1 ms later; the refresh treated that as a failure and published Failed.
    [Fact]
    public async Task Refresh_keeps_the_connection_when_Opened_is_reported_after_OpenAsync_returns()
    {
        var factory = new ConnectionFactory();
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        Assert.True(await service.ConnectAsync("phone"));
        var late = new FakeConnection("phone", reportsOpenedLate: true);
        factory.Plan(late);
        var published = new ConcurrentQueue<MediaAudioSinkState>();
        service.StateChanged += published.Enqueue;

        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        // The refresh's open returned Success with the state still Closed: it waits for the event.
        await delay.WaitForRequestsAsync(2);
        late.RaiseOpened();
        await logger.WaitForAsync("A2DP.Connection.Refreshed");

        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone", service.DeviceId);
        Assert.Equal(0, late.DisposeCount);
        Assert.DoesNotContain(MediaAudioSinkState.Failed, published);
        Assert.DoesNotContain(MediaAudioSinkState.Disabled, published);
    }

    [Fact]
    public async Task Disconnect_before_the_refresh_delay_elapses_creates_no_refresh_connection()
    {
        var factory = new ConnectionFactory();
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        Assert.True(await service.ConnectAsync("phone"));
        await delay.WaitForRequestsAsync(1);
        await service.DisconnectAsync();
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.RefreshSkipped");

        var connection = Assert.Single(factory.CreatedFor("phone"));
        Assert.Equal(1, connection.DisposeCount);
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Null(service.DeviceId);
    }

    [Fact]
    public async Task Refresh_open_failure_publishes_failed_after_the_retry_and_without_an_active_device()
    {
        var factory = new ConnectionFactory();
        factory.Plan(new FakeConnection("phone"));
        var firstFailure = new FakeConnection("phone", openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue);
        var secondFailure = new FakeConnection("phone", openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue);
        factory.Plan(firstFailure);
        factory.Plan(secondFailure);
        var delay = new ManualDelay();
        await using var service = CreateRefreshingService(factory, delay, new RecordingLogger());

        Assert.True(await service.ConnectAsync("phone"));
        var failed = WaitForStateAsync(service, MediaAudioSinkState.Failed);
        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        // The first refresh failure schedules the bounded retry instead of publishing Failed.
        await delay.WaitForRequestsAsync(2);
        delay.ReleaseAll();
        await failed;

        Assert.Equal(MediaAudioSinkState.Failed, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
        Assert.Equal(3, factory.CreatedFor("phone").Count);
        Assert.Equal(1, firstFailure.OpenCount);
        Assert.Equal(1, firstFailure.DisposeCount);
        Assert.Equal(1, secondFailure.OpenCount);
        Assert.Equal(1, secondFailure.DisposeCount);
    }

    [Fact]
    public async Task Transient_refresh_failure_retries_and_keeps_the_sink_opened()
    {
        var factory = new ConnectionFactory();
        factory.Plan(new FakeConnection("phone"));
        factory.Plan(new FakeConnection("phone", openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue));
        factory.Plan(new FakeConnection("phone"));
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        Assert.True(await service.ConnectAsync("phone"));
        var published = new ConcurrentQueue<MediaAudioSinkState>();
        service.StateChanged += published.Enqueue;

        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        await delay.WaitForRequestsAsync(2);
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.Refreshed");

        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone", service.DeviceId);
        Assert.DoesNotContain(MediaAudioSinkState.Failed, published);
        Assert.Equal(3, factory.CreatedFor("phone").Count);
    }

    [Fact]
    public async Task Refresh_failure_keeps_the_started_connection_listening_for_a_listened_target()
    {
        var factory = new ConnectionFactory();
        // The first planned connection is the listener, which the explicit connect then opens.
        factory.Plan(new FakeConnection("phone"));
        var firstFailure = new FakeConnection("phone", openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue);
        var failing = new FakeConnection("phone", openStatus: (AudioPlaybackConnectionOpenResultStatus)int.MaxValue);
        factory.Plan(firstFailure);
        factory.Plan(failing);
        var delay = new ManualDelay();
        await using var service = CreateRefreshingService(factory, delay, new RecordingLogger());
        await service.SetListeningTargetsAsync(["phone"]);

        Assert.True(await service.ConnectAsync("phone"));
        var failed = WaitForStateAsync(service, MediaAudioSinkState.Failed);
        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        await delay.WaitForRequestsAsync(2);
        delay.ReleaseAll();
        await failed;

        Assert.Equal(3, factory.CreatedFor("phone").Count);
        Assert.Equal(1, firstFailure.DisposeCount);
        Assert.Equal(0, failing.DisposeCount);
        Assert.Null(service.DeviceId);

        var opened = WaitForStateAsync(service, MediaAudioSinkState.Opened);
        failing.RaiseOpened();
        await opened;

        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone", service.DeviceId);
        Assert.Equal(3, factory.CreatedFor("phone").Count);
        Assert.Equal(0, failing.DisposeCount);
    }

    [Fact]
    public async Task Listened_targets_start_without_opening_and_a_remote_open_becomes_the_connection()
    {
        var factory = new ConnectionFactory();
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        await service.SetListeningTargetsAsync(["phone-a", "phone-b"]);

        var listenerA = Assert.Single(factory.CreatedFor("phone-a"));
        var listenerB = Assert.Single(factory.CreatedFor("phone-b"));
        Assert.All(new[] { listenerA, listenerB }, listener =>
        {
            Assert.Equal(1, listener.StartCount);
            Assert.Equal(0, listener.OpenCount);
        });
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Equal(new[] { "phone-a", "phone-b" }, service.ListeningTargetIds.Order(StringComparer.Ordinal));

        var opened = WaitForStateAsync(service, MediaAudioSinkState.Opened);
        listenerB.RaiseOpened();
        await opened;

        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone-b", service.DeviceId);
        Assert.True(service.IsEnabled);
        Assert.Equal(0, listenerA.DisposeCount);
        Assert.Equal(0, listenerB.DisposeCount);

        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.Refreshed");

        var phoneB = factory.CreatedFor("phone-b");
        Assert.Equal(2, phoneB.Count);
        Assert.Equal(1, listenerB.DisposeCount);
        Assert.Equal(1, phoneB[1].OpenCount);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone-b", service.DeviceId);
        Assert.Single(factory.CreatedFor("phone-a"));
        Assert.Equal(0, listenerA.DisposeCount);
    }

    [Fact]
    public async Task Remote_reopen_of_the_current_connection_schedules_one_refresh()
    {
        var factory = new ConnectionFactory();
        var delay = new ManualDelay();
        var logger = new RecordingLogger();
        await using var service = CreateRefreshingService(factory, delay, logger);

        Assert.True(await service.ConnectAsync("phone"));
        await delay.WaitForRequestsAsync(1);
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.Refreshed");
        var current = factory.CreatedFor("phone")[1];

        current.RaiseClosed();
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Null(service.DeviceId);

        var opened = WaitForStateAsync(service, MediaAudioSinkState.Opened);
        current.RaiseOpened();
        await opened;
        Assert.Equal("phone", service.DeviceId);

        await delay.WaitForRequestsAsync(2);
        delay.ReleaseAll();
        await logger.WaitForAsync("A2DP.Connection.Refreshed", 2);

        Assert.Equal(3, factory.CreatedFor("phone").Count);
        Assert.Equal(1, current.DisposeCount);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal(2, delay.RequestCount);
    }

    [Fact]
    public async Task Disconnect_on_a_listened_target_starts_a_new_listener_for_it()
    {
        var factory = new ConnectionFactory();
        await using var service = new A2dpSinkService(factory.Create);
        await service.SetListeningTargetsAsync(["phone"]);
        var listener = Assert.Single(factory.CreatedFor("phone"));

        Assert.True(await service.ConnectAsync("phone"));
        Assert.Equal(0, listener.DisposeCount);
        var connected = Assert.Single(factory.CreatedFor("phone"));
        await service.DisconnectAsync();

        var connections = factory.CreatedFor("phone");
        Assert.Equal(2, connections.Count);
        Assert.Equal(1, connected.DisposeCount);
        var relistening = connections[1];
        Assert.Equal(1, relistening.StartCount);
        Assert.Equal(0, relistening.OpenCount);
        Assert.Equal(0, relistening.DisposeCount);
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Null(service.DeviceId);
    }

    [Fact]
    public async Task Connecting_another_target_gives_the_replaced_target_a_listener_again()
    {
        var factory = new ConnectionFactory();
        await using var service = new A2dpSinkService(factory.Create);
        await service.SetListeningTargetsAsync(["phone-a", "phone-b"]);

        Assert.True(await service.ConnectAsync("phone-a"));
        Assert.True(await service.ConnectAsync("phone-b"));

        var phoneA = factory.CreatedFor("phone-a");
        Assert.Equal(2, phoneA.Count);
        Assert.Equal(1, phoneA[0].DisposeCount);
        Assert.Equal(1, phoneA[1].StartCount);
        Assert.Equal(0, phoneA[1].OpenCount);
        Assert.Equal(0, phoneA[1].DisposeCount);
        Assert.Equal("phone-b", service.DeviceId);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
    }

    [Fact]
    public async Task Clearing_listened_targets_stops_listeners_and_keeps_the_open_connection()
    {
        var factory = new ConnectionFactory();
        await using var service = new A2dpSinkService(factory.Create);
        await service.SetListeningTargetsAsync(["phone-a", "phone-b"]);
        Assert.True(await service.ConnectAsync("phone-a"));
        var connectedA = Assert.Single(factory.CreatedFor("phone-a"));
        var listenerB = Assert.Single(factory.CreatedFor("phone-b"));

        await service.SetListeningTargetsAsync([]);

        Assert.Equal(1, listenerB.DisposeCount);
        Assert.Equal(0, connectedA.DisposeCount);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal("phone-a", service.DeviceId);
        Assert.Empty(service.ListeningTargetIds);

        await service.DisconnectAsync();

        Assert.Single(factory.CreatedFor("phone-a"));
        Assert.Single(factory.CreatedFor("phone-b"));
    }

    [Fact]
    public async Task Connect_rejects_blank_device_id_before_touching_the_factory()
    {
        var factoryCalls = 0;
        await using var service = new A2dpSinkService(_ =>
        {
            factoryCalls++;
            return null;
        });

        await Assert.ThrowsAsync<ArgumentException>(async () => await service.ConnectAsync(" "));

        Assert.Equal(0, factoryCalls);
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
    }

    [Fact]
    public async Task Connect_with_an_already_cancelled_token_throws_without_creating_a_connection()
    {
        var factoryCalls = 0;
        await using var service = new A2dpSinkService(_ =>
        {
            factoryCalls++;
            return null;
        });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await service.ConnectAsync("selector-a", cancellation.Token));

        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task Connect_fails_when_the_factory_cannot_create_a_connection()
    {
        await using var service = new A2dpSinkService(_ => null);

        var opened = await service.ConnectAsync("selector-missing");

        Assert.False(opened);
        Assert.Equal(MediaAudioSinkState.Failed, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
    }

    [Fact]
    public async Task Start_failure_is_reported_as_failed_and_disposes_the_candidate()
    {
        var connection = new FakeConnection(
            "selector-start-fail",
            startFailure: new InvalidOperationException("start failed"));
        await using var service = CreateService(connection);

        var opened = await service.ConnectAsync(connection.DeviceId);

        Assert.False(opened);
        Assert.Equal(MediaAudioSinkState.Failed, service.State);
        Assert.Null(service.DeviceId);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task Connection_that_is_already_closed_after_open_finishes_disabled_and_is_disposed()
    {
        var connection = new FakeConnection("selector-closed", stateAfterOpen: AudioPlaybackConnectionState.Closed);
        await using var service = CreateService(connection);

        var opened = await service.ConnectAsync(connection.DeviceId);

        Assert.False(opened);
        Assert.Equal(MediaAudioSinkState.Disabled, service.State);
        Assert.Null(service.DeviceId);
        Assert.False(service.IsEnabled);
        Assert.Equal(1, connection.DisposeCount);
    }

    [Fact]
    public async Task Successful_connect_reports_each_state_transition_and_keeps_the_connection()
    {
        var connection = new FakeConnection("selector-ok");
        await using var service = CreateService(connection);
        var states = new List<MediaAudioSinkState>();
        service.StateChanged += states.Add;

        var opened = await service.ConnectAsync(connection.DeviceId);

        Assert.True(opened);
        Assert.Equal(
            [
                MediaAudioSinkState.Starting,
                MediaAudioSinkState.Started,
                MediaAudioSinkState.Opening,
                MediaAudioSinkState.Opened,
                MediaAudioSinkState.Opened,
            ],
            states);
        Assert.Equal(MediaAudioSinkState.Opened, service.State);
        Assert.Equal(connection.DeviceId, service.DeviceId);
        Assert.Equal(0, connection.DisposeCount);
    }

    private static A2dpSinkService CreateService(params FakeConnection[] connections)
    {
        var byId = connections.ToDictionary(connection => connection.DeviceId, StringComparer.Ordinal);
        return new A2dpSinkService(deviceId => byId[deviceId]);
    }

    private static A2dpSinkService CreateRefreshingService(
        ConnectionFactory factory,
        ManualDelay delay,
        RecordingLogger logger)
        => new(factory.Create, logger, TimeSpan.FromSeconds(3), delay.DelayAsync);

    private static Task WaitForStateAsync(A2dpSinkService service, MediaAudioSinkState expected)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += state =>
        {
            if (state == expected)
            {
                reached.TrySetResult();
            }
        };
        return reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Creates a fresh connection per call (planned ones first), like AudioPlaybackConnection.TryCreateFromId.
    private sealed class ConnectionFactory
    {
        private readonly object gate = new();
        private readonly Dictionary<string, Queue<FakeConnection>> planned = new(StringComparer.Ordinal);
        private readonly List<FakeConnection> created = [];

        public void Plan(FakeConnection connection)
        {
            lock (gate)
            {
                if (!planned.TryGetValue(connection.DeviceId, out var queue))
                {
                    queue = new Queue<FakeConnection>();
                    planned[connection.DeviceId] = queue;
                }

                queue.Enqueue(connection);
            }
        }

        public IA2dpConnection? Create(string deviceId)
        {
            lock (gate)
            {
                var connection = planned.TryGetValue(deviceId, out var queue) && queue.Count > 0
                    ? queue.Dequeue()
                    : new FakeConnection(deviceId);
                created.Add(connection);
                return connection;
            }
        }

        public IReadOnlyList<FakeConnection> CreatedFor(string deviceId)
        {
            lock (gate)
            {
                return created.Where(connection => connection.DeviceId == deviceId).ToArray();
            }
        }
    }

    // Refresh delays complete only when the test releases them (or the service cancels them).
    private sealed class ManualDelay
    {
        private readonly object gate = new();
        private readonly List<TaskCompletionSource> pending = [];
        private readonly List<(int Count, TaskCompletionSource Reached)> waiters = [];

        public int RequestCount
        {
            get
            {
                lock (gate)
                {
                    return pending.Count;
                }
            }
        }

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            List<TaskCompletionSource> reached;
            lock (gate)
            {
                pending.Add(completion);
                reached = waiters.Where(waiter => pending.Count >= waiter.Count).Select(waiter => waiter.Reached).ToList();
                waiters.RemoveAll(waiter => pending.Count >= waiter.Count);
            }

            reached.ForEach(waiter => waiter.TrySetResult());
            return completion.Task;
        }

        public Task WaitForRequestsAsync(int count)
        {
            lock (gate)
            {
                if (pending.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((count, reached));
                return reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        public void ReleaseAll()
        {
            TaskCompletionSource[] released;
            lock (gate)
            {
                released = [.. pending];
            }

            foreach (var completion in released)
            {
                completion.TrySetResult();
            }
        }
    }

    private sealed class RecordingLogger : IWindowsDiagnosticLogger
    {
        private readonly object gate = new();
        private readonly List<string> events = [];
        private readonly List<(string EventName, int Count, TaskCompletionSource Reached)> waiters = [];

        public Task WaitForAsync(string eventName, int count = 1)
        {
            lock (gate)
            {
                if (events.Count(name => name == eventName) >= count)
                {
                    return Task.CompletedTask;
                }

                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((eventName, count, reached));
                return reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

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

        private void Track(string eventName)
        {
            List<TaskCompletionSource> reached;
            lock (gate)
            {
                events.Add(eventName);
                var count = events.Count(name => name == eventName);
                reached = waiters
                    .Where(waiter => waiter.EventName == eventName && count >= waiter.Count)
                    .Select(waiter => waiter.Reached)
                    .ToList();
                waiters.RemoveAll(waiter => waiter.EventName == eventName && count >= waiter.Count);
            }

            reached.ForEach(waiter => waiter.TrySetResult());
        }
    }

    private sealed class FakeConnection : IA2dpConnection
    {
        private readonly TaskCompletionSource openStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource allowOpen =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool waitForOpen;
        private readonly AudioPlaybackConnectionOpenResultStatus openStatus;
        // Success returned while State is still Closed; the test raises Opened afterwards.
        private readonly bool reportsOpenedLate;
        private readonly Exception? startFailure;
        private readonly AudioPlaybackConnectionState stateAfterOpen;
        private Action<IA2dpConnection>? stateChanged;
        private Action<IA2dpConnection>? historicalStateChanged;

        public FakeConnection(
            string deviceId,
            bool waitForOpen = false,
            AudioPlaybackConnectionOpenResultStatus openStatus = AudioPlaybackConnectionOpenResultStatus.Success,
            bool reportsOpenedLate = false,
            Exception? startFailure = null,
            AudioPlaybackConnectionState stateAfterOpen = AudioPlaybackConnectionState.Opened)
        {
            DeviceId = deviceId;
            this.waitForOpen = waitForOpen;
            this.openStatus = openStatus;
            this.reportsOpenedLate = reportsOpenedLate;
            this.startFailure = startFailure;
            this.stateAfterOpen = stateAfterOpen;
        }

        public string DeviceId { get; }
        public AudioPlaybackConnectionState State { get; private set; } = AudioPlaybackConnectionState.Closed;
        public TaskCompletionSource OpenStarted => openStarted;
        public int DisposeCount { get; private set; }
        public int StartCount { get; private set; }
        public int OpenCount { get; private set; }
        public event Action<IA2dpConnection>? StateChanged
        {
            add
            {
                stateChanged += value;
                historicalStateChanged = value;
            }
            remove => stateChanged -= value;
        }

        public Task StartAsync()
        {
            StartCount++;
            return startFailure is null ? Task.CompletedTask : Task.FromException(startFailure);
        }

        public async Task<AudioPlaybackConnectionOpenResultStatus> OpenAsync()
        {
            OpenCount++;
            openStarted.TrySetResult();
            if (waitForOpen)
            {
                await allowOpen.Task;
            }

            if (openStatus == AudioPlaybackConnectionOpenResultStatus.Success && !reportsOpenedLate)
            {
                State = stateAfterOpen;
                stateChanged?.Invoke(this);
            }

            return openStatus;
        }

        public void AllowOpen() => allowOpen.TrySetResult();

        // The remote source opening this connection on its own.
        public void RaiseOpened()
        {
            State = AudioPlaybackConnectionState.Opened;
            stateChanged?.Invoke(this);
        }

        public void RaiseClosed()
        {
            State = AudioPlaybackConnectionState.Closed;
            (stateChanged ?? historicalStateChanged)?.Invoke(this);
        }

        public void Dispose() => DisposeCount++;
    }
}
