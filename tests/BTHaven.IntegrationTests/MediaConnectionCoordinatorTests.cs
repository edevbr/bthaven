using System.Threading.Channels;
using BTHaven.Core.Audio;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;
using BTHaven_App;
using Windows.Media.Audio;

namespace BTHaven.IntegrationTests;

public sealed class MediaConnectionCoordinatorTests
{
    [Fact]
    public async Task Queued_connection_rechecks_selection_before_replacing_active_media()
    {
        var connection = new ControlledConnection();
        await using var sink = new A2dpSinkService(id => id == "target" ? connection : throw new InvalidOperationException("Stale connection"));
        await using var reconnect = new A2dpAutoReconnectService(sink);
        using var media = new MediaConnectionCoordinator(sink, reconnect);
        var first = media.ConnectAsync("phone", "target", false, CancellationToken.None);
        await connection.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var current = true;
        var stale = media.ConnectAsync("other", "other-target", false, CancellationToken.None, () => current);
        Assert.False(stale.IsCompleted);
        current = false;
        connection.Release.SetResult();

        Assert.True(await first);
        Assert.False(await stale);
        Assert.Equal("phone", media.ActiveDeviceId);
        Assert.Equal("target", sink.DeviceId);
        await media.DisconnectAsync("other", CancellationToken.None);
        Assert.Equal("target", sink.DeviceId);
        await media.DisconnectAsync("phone", CancellationToken.None);
        Assert.Null(media.ActiveDeviceId);
        Assert.False(sink.IsEnabled);
    }

    [Fact]
    public async Task Removed_device_cannot_be_reactivated_by_a_delayed_open_notification()
    {
        var connection = new ControlledConnection();
        connection.Release.SetResult();
        await using var sink = new A2dpSinkService(_ => connection);
        await using var reconnect = new A2dpAutoReconnectService(sink);
        using var media = new MediaConnectionCoordinator(sink, reconnect);
        Assert.True(await media.ConnectAsync("phone", "target", false, CancellationToken.None));
        media.RemoveDevice("phone");
        var devices = new Dictionary<string, BluetoothDeviceModel>
        {
            ["phone"] = new()
            {
                Id = "phone",
                Name = "Phone",
                Endpoints = [new() { Id = "target", Transport = BluetoothTransport.Classic }],
            },
        };

        Assert.False(media.ApplyState(MediaAudioSinkState.Opened, "target", devices));
        Assert.Null(media.ActiveDeviceId);
        Assert.True(await media.ConnectAsync("phone", "target", false, CancellationToken.None));
        Assert.True(media.ApplyState(MediaAudioSinkState.Opened, "target", devices));
        Assert.Equal("phone", media.ActiveDeviceId);
    }

    [Fact]
    public async Task Failed_manual_connect_keeps_an_armed_reconnect_policy()
    {
        var open = new ControlledConnection();
        open.Release.SetResult();
        var refused = new RefusedConnection();
        await using var sink = new A2dpSinkService(id => id == "target" ? open : refused);
        await using var reconnect = new A2dpAutoReconnectService(new ArmedReconnectSink());
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        Assert.True(await media.ConnectAsync("phone", "target", true, CancellationToken.None));
        Assert.True(reconnect.IsEnabled);

        Assert.False(await media.ConnectAsync("phone", "other-target", false, CancellationToken.None));

        Assert.Null(sink.DeviceId);
        Assert.True(reconnect.IsEnabled);
    }

    [Fact]
    public async Task Reconnect_requested_before_a_target_is_confirmed_is_applied_by_the_next_connect()
    {
        var open = new ControlledConnection();
        open.Release.SetResult();
        await using var sink = new A2dpSinkService(_ => open);
        await using var reconnect = new A2dpAutoReconnectService(new ArmedReconnectSink());
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        await media.SetReconnectAsync(true, "phone", null, CancellationToken.None);

        Assert.False(reconnect.IsEnabled);

        Assert.True(await media.ConnectAsync("phone", "target", false, CancellationToken.None));

        Assert.True(reconnect.IsEnabled);
    }

    [Fact]
    public async Task Failed_manual_connect_keeps_an_armed_policy_while_the_target_is_recovering()
    {
        var open = new ControlledConnection();
        open.Release.SetResult();
        var refused = new RefusedConnection();
        await using var sink = new A2dpSinkService(id => id == "target" ? open : refused);
        await using var reconnect = new A2dpAutoReconnectService(new ArmedReconnectSink());
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        Assert.True(await media.ConnectAsync("phone", "target", true, CancellationToken.None));
        Assert.True(reconnect.IsEnabled);

        // The remote side dropped: the live connection id is gone while the loop is still armed, which
        // is exactly when a failed manual attempt used to lose the policy.
        await sink.DisconnectAsync(CancellationToken.None);
        Assert.Null(sink.DeviceId);
        Assert.True(reconnect.IsEnabled);

        Assert.False(await media.ConnectAsync("phone", "other-target", false, CancellationToken.None));

        Assert.True(reconnect.IsEnabled);
    }

    [Fact]
    public async Task Failed_first_connect_arms_a_checked_reconnect_preference()
    {
        var refused = new RefusedConnection();
        await using var sink = new A2dpSinkService(_ => refused);
        await using var reconnect = new A2dpAutoReconnectService(new ArmedReconnectSink());
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        Assert.False(await media.ConnectAsync("phone", "target", true, CancellationToken.None));

        Assert.True(reconnect.IsEnabled);
    }

    [Fact]
    public async Task Selection_change_during_the_disable_await_keeps_the_policy_armed_and_does_not_connect()
    {
        var open = new ControlledConnection();
        open.Release.SetResult();
        var refused = new RefusedConnection();
        await using var sink = new A2dpSinkService(id => id == "target" ? open : refused);
        var delay = new ControllableDelay();
        await using var reconnect = new A2dpAutoReconnectService(
            new ArmedReconnectSink(), null, delay.DelayAsync, TimeSpan.FromSeconds(30));
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        Assert.True(await media.ConnectAsync("phone", "target", true, CancellationToken.None));
        Assert.True(reconnect.IsEnabled);

        var current = true;
        var stale = media.ConnectAsync("phone", "other-target", false, CancellationToken.None, () => current);
        Assert.False(stale.IsCompleted);

        // Selection changes while the stale request holds the gate and awaits the disable.
        current = false;
        delay.Release.TrySetResult();

        Assert.False(await stale);
        Assert.Equal("target", sink.DeviceId);
        Assert.True(reconnect.IsEnabled);
    }

    [Fact]
    public async Task Reconnect_requested_by_this_attempt_wins_over_the_previously_armed_target()
    {
        var open = new ControlledConnection();
        open.Release.SetResult();
        var refused = new RefusedConnection();
        await using var sink = new A2dpSinkService(id => id == "target" ? open : refused);
        var loopSink = new RecordingReconnectSink();
        await using var reconnect = new A2dpAutoReconnectService(loopSink);
        using var media = new MediaConnectionCoordinator(sink, reconnect);

        Assert.True(await media.ConnectAsync("phone", "target", true, CancellationToken.None));
        Assert.Equal("target", loopSink.ArmedDeviceId);

        // The checkbox is still checked, so this attempt explicitly requests reconnect for its target.
        Assert.False(await media.ConnectAsync("phone", "other-target", true, CancellationToken.None));

        Assert.Equal("other-target", loopSink.ArmedDeviceId);
    }

    [Fact]
    public async Task Listened_target_opened_by_the_phone_becomes_active_after_a_manual_disconnect()
    {
        var connections = new RemoteConnectionFactory();
        await using var sink = new A2dpSinkService(connections.Create);
        await using var reconnect = new A2dpAutoReconnectService(sink);
        using var media = new MediaConnectionCoordinator(sink, reconnect);
        // The device carries no endpoint id, so only the listening map can identify the target.
        var devices = new Dictionary<string, BluetoothDeviceModel>
        {
            ["phone"] = new() { Id = "phone", Name = "Phone" },
        };

        Assert.True(await media.ConnectAsync("phone", "target", false, CancellationToken.None));
        await connections.NextStartedAsync();
        await media.SetListeningAsync(["target"], new Dictionary<string, string> { ["target"] = "phone" }, CancellationToken.None);
        await media.DisconnectAsync("phone", CancellationToken.None);
        Assert.Null(media.ActiveDeviceId);
        var listener = await connections.NextStartedAsync();

        await OpenRemotelyAsync(sink, listener);

        Assert.Equal("target", sink.DeviceId);
        Assert.True(media.ApplyState(MediaAudioSinkState.Opened, "target", devices));
        Assert.Equal("phone", media.ActiveDeviceId);
        Assert.True(media.MapsTo("target", "phone"));
    }

    [Fact]
    public async Task Listened_target_is_not_activated_while_its_device_is_absent()
    {
        var connections = new RemoteConnectionFactory();
        await using var sink = new A2dpSinkService(connections.Create);
        await using var reconnect = new A2dpAutoReconnectService(sink);
        using var media = new MediaConnectionCoordinator(sink, reconnect);
        await media.SetListeningAsync(["target"], new Dictionary<string, string> { ["target"] = "phone" }, CancellationToken.None);
        var listener = await connections.NextStartedAsync();

        await OpenRemotelyAsync(sink, listener);

        Assert.Equal("target", sink.DeviceId);
        var withoutPhone = new Dictionary<string, BluetoothDeviceModel>
        {
            ["other"] = new() { Id = "other", Name = "Other" },
        };
        Assert.False(media.ApplyState(MediaAudioSinkState.Opened, "target", withoutPhone));
        Assert.Null(media.ActiveDeviceId);
        Assert.False(media.MapsTo("target", "phone"));

        var withPhone = new Dictionary<string, BluetoothDeviceModel>(withoutPhone)
        {
            ["phone"] = new() { Id = "phone", Name = "Phone" },
        };
        Assert.True(media.ApplyState(MediaAudioSinkState.Opened, "target", withPhone));
        Assert.Equal("phone", media.ActiveDeviceId);
    }

    // Raises the remote open on the started listener and waits until the sink published it.
    private static async Task OpenRemotelyAsync(A2dpSinkService sink, RemoteConnection listener)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged(MediaAudioSinkState state)
        {
            if (state == MediaAudioSinkState.Opened) opened.TrySetResult();
        }
        sink.StateChanged += OnStateChanged;
        try
        {
            listener.OpenRemotely();
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { sink.StateChanged -= OnStateChanged; }
    }

    // Hands out connections and reports each one the sink starts, in order, so a test can reach the
    // listener the sink is holding for a target.
    private sealed class RemoteConnectionFactory
    {
        private readonly Channel<RemoteConnection> started = Channel.CreateUnbounded<RemoteConnection>();

        public IA2dpConnection? Create(string targetId) => new RemoteConnection(targetId, started.Writer);

        public async Task<RemoteConnection> NextStartedAsync() =>
            await started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    // Opens when the sink asks, and can also be opened by the remote side, which is what Windows
    // reports when the phone connects to a started connection from its own Bluetooth menu.
    private sealed class RemoteConnection(string targetId, ChannelWriter<RemoteConnection> started) : IA2dpConnection
    {
        public string DeviceId => targetId;
        public AudioPlaybackConnectionState State { get; private set; } = AudioPlaybackConnectionState.Closed;
        public event Action<IA2dpConnection>? StateChanged;

        public Task StartAsync()
        {
            started.TryWrite(this);
            return Task.CompletedTask;
        }

        public Task<AudioPlaybackConnectionOpenResultStatus> OpenAsync()
        {
            OpenRemotely();
            return Task.FromResult(AudioPlaybackConnectionOpenResultStatus.Success);
        }

        public void OpenRemotely()
        {
            State = AudioPlaybackConnectionState.Opened;
            StateChanged?.Invoke(this);
        }

        public void Dispose() { }
    }

    // Records which target the loop was armed for and then stays open, so the loop parks instead of
    // touching WinRT discovery.
    private sealed class RecordingReconnectSink : IA2dpReconnectSink
    {
        public string? ArmedDeviceId { get; private set; }
        public bool IsEnabled { get; private set; }
        public string? DeviceId { get; private set; }
        public MediaAudioSinkState State { get; private set; } = MediaAudioSinkState.Disabled;
        public event Action<MediaAudioSinkState>? StateChanged { add { } remove { } }

        public Task<IReadOnlyList<RemoteAudioDeviceInfo>> GetAvailableDevicesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<RemoteAudioDeviceInfo>>(
                [new RemoteAudioDeviceInfo("target", "Target", null, null), new RemoteAudioDeviceInfo("other-target", "Other", null, null)]);
        }

        public Task<bool> ConnectAsync(string requestedDeviceId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArmedDeviceId = requestedDeviceId;
            IsEnabled = true;
            DeviceId = requestedDeviceId;
            State = MediaAudioSinkState.Opened;
            return Task.FromResult(true);
        }
    }

    // Blocks the loop's state wait (and therefore the await inside DisableAsync) until the test releases
    // it, then parks until cancellation. That is what lets a selection change land while a stale connect
    // holds the gate. Release must be set before the service is disposed, or the parked loop would keep
    // StopLoopAsync waiting.
    private sealed class ControllableDelay
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            await Release.Task;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class RefusedConnection : IA2dpConnection
    {
        public string DeviceId => "refused";
        public AudioPlaybackConnectionState State => AudioPlaybackConnectionState.Closed;
        public event Action<IA2dpConnection>? StateChanged { add { } remove { } }
        public Task StartAsync() => Task.CompletedTask;
        public Task<AudioPlaybackConnectionOpenResultStatus> OpenAsync() =>
            Task.FromResult(AudioPlaybackConnectionOpenResultStatus.DeniedBySystem);
        public void Dispose() { }
    }

    // A reconnect target that is already open, so the loop parks in its state-change wait instead of
    // touching WinRT discovery or a real AudioPlaybackConnection.
    private sealed class ArmedReconnectSink : IA2dpReconnectSink
    {
        public bool IsEnabled => true;
        public string? DeviceId => "target";
        public MediaAudioSinkState State => MediaAudioSinkState.Opened;
        public event Action<MediaAudioSinkState>? StateChanged { add { } remove { } }

        public Task<IReadOnlyList<RemoteAudioDeviceInfo>> GetAvailableDevicesAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An armed target must not trigger discovery.");

        public Task<bool> ConnectAsync(string requestedDeviceId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An armed target must not be reconnected by the loop.");
    }

    private sealed class ControlledConnection : IA2dpConnection
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string DeviceId => "target";
        public AudioPlaybackConnectionState State { get; private set; } = AudioPlaybackConnectionState.Closed;
        public event Action<IA2dpConnection>? StateChanged;
        public Task StartAsync() => Task.CompletedTask;
        public async Task<AudioPlaybackConnectionOpenResultStatus> OpenAsync()
        {
            Started.TrySetResult();
            await Release.Task;
            State = AudioPlaybackConnectionState.Opened;
            StateChanged?.Invoke(this);
            return AudioPlaybackConnectionOpenResultStatus.Success;
        }
        public void Dispose() { }
    }
}
