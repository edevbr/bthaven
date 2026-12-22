using BTHaven.Core.Audio;
using BTHaven.Core.Bluetooth;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.Windows.Audio;

internal interface IA2dpReconnectSink
{
    bool IsEnabled { get; }
    string? DeviceId { get; }
    MediaAudioSinkState State { get; }
    event Action<MediaAudioSinkState>? StateChanged;
    Task<IReadOnlyList<RemoteAudioDeviceInfo>> GetAvailableDevicesAsync(
        CancellationToken cancellationToken = default);
    Task<bool> ConnectAsync(
        string requestedDeviceId,
        CancellationToken cancellationToken = default);
}

public sealed class A2dpAutoReconnectService : IAsyncDisposable
{

    private readonly object sync = new();
    // Windows' own Bluetooth link for one target, pushed by the shell. Without a report the loop
    // keeps its original behaviour; with one it never opens audio for a link Windows has not made.
    private WindowsLink? windowsLink;
    private TaskCompletionSource windowsLinkChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly IA2dpReconnectSink sink;
    private readonly IWindowsDiagnosticLogger logger;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;
    private readonly TimeSpan stateChangeTimeout;
    private CancellationTokenSource? cancellation;
    private string? loopTargetId;
    private Task? loop;
    private bool disposed;

    public A2dpAutoReconnectService(
        A2dpSinkService sink,
        IWindowsDiagnosticLogger? logger = null)
        : this(
            sink,
            logger,
            static (duration, cancellationToken) => Task.Delay(duration, cancellationToken))
    {
    }

    internal A2dpAutoReconnectService(
        IA2dpReconnectSink sink,
        IWindowsDiagnosticLogger? logger = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? stateChangeTimeout = null)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        this.logger = logger ?? NullDiagnosticLogger.Instance;
        this.delayAsync = delayAsync ?? ((duration, cancellationToken) => Task.Delay(duration, cancellationToken));
        this.stateChangeTimeout = stateChangeTimeout ?? TimeSpan.FromSeconds(30);
        if (this.stateChangeTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(stateChangeTimeout));
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (sync)
            {
                return cancellation is not null;
            }
        }
    }

    public async Task EnableAsync(string requestedDeviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedDeviceId);
        cancellationToken.ThrowIfCancellationRequested();
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Re-arming the same target would forget which link already had its audio opened and
            // cancel an open in flight.
            lock (sync)
            {
                if (cancellation is not null && loopTargetId is { } armed && SameTarget(armed, requestedDeviceId))
                {
                    return;
                }
            }

            await StopLoopAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var source = new CancellationTokenSource();
            var running = RunAsync(requestedDeviceId, source.Token);
            lock (sync)
            {
                cancellation = source;
                loop = running;
                loopTargetId = requestedDeviceId;
            }
            _ = ObserveLoopAsync(running, source, requestedDeviceId);
            logger.Info("A2DP.AutoReconnect.Enabled", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["schedule"] = "1s,2s,5s,10s,30s,60s",
            });
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public void ReportWindowsConnection(string targetId, bool isConnected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        TaskCompletionSource changed;
        lock (sync)
        {
            if (windowsLink is { } known && SameTarget(known.TargetId, targetId) && known.IsConnected == isConnected)
            {
                return;
            }

            var rises = windowsLink is { } previous && SameTarget(previous.TargetId, targetId) ? previous.Rises : 0;
            windowsLink = new WindowsLink(targetId, isConnected, isConnected ? rises + 1 : rises);
            changed = windowsLinkChanged;
            windowsLinkChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        logger.Info("A2DP.AutoReconnect.WindowsLinkReported", new Dictionary<string, object?>
        {
            ["deviceId"] = targetId,
            ["connected"] = isConnected,
        });
        changed.TrySetResult();
    }

    // The link and the signal are read together, so a report that lands between them is not lost.
    private bool? ReadWindowsLink(string targetId, out long rises, out Task changed)
    {
        lock (sync)
        {
            changed = windowsLinkChanged.Task;
            if (windowsLink is { } known && SameTarget(known.TargetId, targetId))
            {
                rises = known.Rises;
                return known.IsConnected;
            }

            rises = 0;
            return null;
        }
    }

    private static bool SameTarget(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed record WindowsLink(string TargetId, bool IsConnected, long Rises);

    public async Task DisableAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    // Call only while holding lifecycleGate; never reacquire it while draining a loop.
    private async Task StopLoopAsync()
    {
        CancellationTokenSource? source;
        Task? running;
        lock (sync)
        {
            source = cancellation;
            running = loop;
            cancellation = null;
            loop = null;
        }

        if (source is null)
        {
            return;
        }

        try
        {
            source.Cancel();
            if (running is not null)
            {
                try
                {
                    await running.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                }
                catch (Exception)
                {
                    // A loop that already faulted is reported by ObserveLoopAsync; disabling or
                    // disposing must not fail because the background loop died first.
                }
            }
        }
        finally
        {
            source.Dispose();
        }
        logger.Info("A2DP.AutoReconnect.Disabled");
    }

    // Discovery, connect and state-wait failures are retried inside RunAsync with the bounded backoff
    // schedule. This last-resort observer covers anything outside those boundaries (for example a
    // logger or backoff failure): a loop that faults must not keep reporting IsEnabled for a policy
    // that is no longer running.
    private async Task ObserveLoopAsync(Task running, CancellationTokenSource source, string requestedDeviceId)
    {
        try
        {
            await running.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // Expected: disable or dispose cancelled this loop's own source.
        }
        catch (Exception exception)
        {
            // This includes a cancellation the loop did not receive from its own source, which would
            // otherwise end the loop silently while IsEnabled kept reporting true.
            CancellationTokenSource? published = null;
            lock (sync)
            {
                if (ReferenceEquals(loop, running))
                {
                    published = cancellation;
                    cancellation = null;
                    loop = null;
                }
            }

            published?.Dispose();
            logger.Error("A2DP.AutoReconnect.LoopFailed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
            });
        }
    }


    private async Task RunAsync(string requestedDeviceId, CancellationToken cancellationToken)
    {
        var backoff = new ReconnectBackoff();
        // Audio already opened during the current Windows link: if the phone or the user closes media
        // audio while the link stays up, reopening it would override that choice.
        // Counting link rises (not sampling the state) catches a drop and return between two reads.
        var openedRise = -1L;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = ReadWindowsLink(requestedDeviceId, out var rises, out var linkChanged);
            if (sink.IsEnabled && string.Equals(sink.DeviceId, requestedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                openedRise = rises;
                logger.Debug("A2DP.AutoReconnect.Waiting", new Dictionary<string, object?>
                {
                    ["deviceId"] = requestedDeviceId,
                    ["state"] = sink.State.ToString(),
                });
                await WaitForStateChangeOrTimeoutAsync(requestedDeviceId, linkChanged, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var openedOnLink = openedRise == rises;
            if (link is false || (link is true && openedOnLink))
            {
                // Opening now would make the PC call the phone (link down) or fight the phone (link up).
                logger.Info(
                    link is false ? "A2DP.AutoReconnect.WaitingForWindowsLink" : "A2DP.AutoReconnect.HeldOnLiveLink",
                    new Dictionary<string, object?> { ["deviceId"] = requestedDeviceId });
                await linkChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
                backoff.Reset();
                continue;
            }


            IReadOnlyList<RemoteAudioDeviceInfo> targets;
            try
            {
                targets = await sink.GetAvailableDevicesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.Error("A2DP.AutoReconnect.DiscoveryFailed", exception, new Dictionary<string, object?>
                {
                    ["deviceId"] = requestedDeviceId,
                });
                await DelayForRetryAsync(backoff, requestedDeviceId, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!targets.Any(target => string.Equals(target.Id, requestedDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                logger.Info("A2DP.AutoReconnect.TargetUnavailable", new Dictionary<string, object?>
                {
                    ["deviceId"] = requestedDeviceId,
                    ["availableCount"] = targets.Count,
                });
                await DelayForRetryAsync(backoff, requestedDeviceId, cancellationToken).ConfigureAwait(false);
                continue;
            }

            logger.Info("A2DP.AutoReconnect.Attempt", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["attempt"] = "next",
            });
            bool connected;
            try
            {
                connected = await sink.ConnectAsync(requestedDeviceId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // A connect fault is a failed attempt, not a dead loop: reuse the same bounded
                // backoff the discovery failure above already uses.
                logger.Error("A2DP.AutoReconnect.ConnectFailed", exception, new Dictionary<string, object?>
                {
                    ["deviceId"] = requestedDeviceId,
                });
                await DelayForRetryAsync(backoff, requestedDeviceId, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!connected)
            {
                await DelayForRetryAsync(backoff, requestedDeviceId, cancellationToken).ConfigureAwait(false);
                continue;
            }

            backoff.Reset();
            openedRise = rises;
            logger.Info("A2DP.AutoReconnect.Succeeded", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
            });

            try
            {
                await WaitForStateChangeOrTimeoutAsync(requestedDeviceId, linkChanged, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.Error("A2DP.AutoReconnect.StateWaitFailed", exception, new Dictionary<string, object?>
                {
                    ["deviceId"] = requestedDeviceId,
                });
                await DelayForRetryAsync(backoff, requestedDeviceId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task DelayForRetryAsync(
        ReconnectBackoff backoff,
        string requestedDeviceId,
        CancellationToken cancellationToken)
    {
        var delay = backoff.NextDelay();
        logger.Info("A2DP.AutoReconnect.RetryScheduled", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["delaySeconds"] = delay.TotalSeconds,
        });
        await delayAsync(delay, cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForStateChangeOrTimeoutAsync(
        string targetId,
        Task linkChanged,
        CancellationToken cancellationToken)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged(MediaAudioSinkState _) => signal.TrySetResult(true);
        sink.StateChanged += OnStateChanged;

        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = delayAsync(stateChangeTimeout, timeoutCancellation.Token);
        try
        {
            // A close that happened before the subscription above is read here instead of waited for.
            // Without a reported link there is nothing to hold the loop back, so it always waits then.
            var closedMeanwhile = ReadWindowsLink(targetId, out _, out _) is not null
                && !(sink.IsEnabled && SameTarget(sink.DeviceId ?? string.Empty, targetId));
            if (!closedMeanwhile)
            {
                await Task.WhenAny(signal.Task, linkChanged, timeout).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            timeoutCancellation.Cancel();
            try
            {
                await timeout.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCancellation.IsCancellationRequested)
            {
            }

            sink.StateChanged -= OnStateChanged;
        }
    }
}
