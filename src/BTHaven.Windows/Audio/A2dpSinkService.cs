using System.Diagnostics;
using BTHaven.Core.Audio;
using BTHaven.Core.Contracts;
using BTHaven.Windows.Diagnostics;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BTHaven.Windows.Audio;

public sealed record RemoteAudioDeviceInfo(
    string Id,
    string Name,
    string? ContainerId,
    string? Address);

public sealed class A2dpSinkService : IMediaAudioSink, IA2dpReconnectSink, IAsyncDisposable
{
    // Cold Bluetooth links often open without audio; the same target reopened a few seconds later plays.
    public static readonly TimeSpan DefaultRefreshDelay = TimeSpan.FromSeconds(3);

    // A refresh can lose the race with a phone that closes the new connection immediately. One
    // bounded retry keeps that transient close from becoming a user-visible Failed state, without
    // turning a genuinely unavailable target into an endless reopen loop.
    private static readonly TimeSpan RefreshRetryDelay = TimeSpan.FromSeconds(2);
    private const int RefreshAttemptLimit = 2;

    // OpenAsync can complete with Success a moment before the connection reports Opened (field log:
    // OpenResult state Closed, StateChanged Opened ~1 ms later), so Closed right after Success is not a failure yet.
    private static readonly TimeSpan OpenedStateGrace = TimeSpan.FromSeconds(2);

    private static readonly IReadOnlyList<string> RequestedProperties =
    [
        "System.Devices.Aep.ContainerId",
        "System.Devices.Aep.DeviceAddress",
    ];

    private readonly object sync = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly IWindowsDiagnosticLogger logger;
    private readonly Func<string, IA2dpConnection?> connectionFactory;
    private readonly TimeSpan? refreshDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> delayAsync;
    // Started-but-not-opened connections, one per listened target, so the remote source can connect on its own.
    private readonly Dictionary<string, ListenerEntry> listeners = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> listeningTargets = new(StringComparer.OrdinalIgnoreCase);
    private IA2dpConnection? connection;
    private Action<IA2dpConnection>? connectionStateChanged;
    // Target the current connection was created for; kept while the remote has that connection closed.
    private string? connectionTargetId;
    private string? deviceId;
    private long generation;
    // Generation the service is opening itself (connect or refresh); its Opened events are not remote opens.
    private long openingGeneration;
    // Whoever takes a source out of this field disposes it; the refresh task only keeps its token.
    private CancellationTokenSource? refreshCancellation;
    private bool disposed;
    private MediaAudioSinkState state = MediaAudioSinkState.Disabled;

    public event Action<MediaAudioSinkState>? StateChanged;

    // No automatic refresh: tearing down a just-opened connection drops the stream the phone is starting.
    // shortcut: the refresh path stays reachable through the internal constructor; delete it once the
    // A2DP.Audio.FirstSignal field logs show the first open plays without it.
    public A2dpSinkService(IWindowsDiagnosticLogger? logger = null)
        : this(A2dpConnectionAdapters.TryCreate, logger, refreshDelay: null)
    {
    }

    internal A2dpSinkService(
        Func<string, IA2dpConnection?> connectionFactory,
        IWindowsDiagnosticLogger? logger = null,
        TimeSpan? refreshDelay = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        if (refreshDelay is { } delay)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero, nameof(refreshDelay));
        }

        this.connectionFactory = connectionFactory;
        this.logger = logger ?? NullDiagnosticLogger.Instance;
        this.refreshDelay = refreshDelay;
        this.delayAsync = delayAsync
            ?? (static (duration, cancellationToken) => Task.Delay(duration, cancellationToken));
    }

    public bool IsEnabled
    {
        get
        {
            lock (sync)
            {
                return state == MediaAudioSinkState.Opened;
            }
        }
    }

    public string? DeviceId
    {
        get
        {
            lock (sync)
            {
                return deviceId;
            }
        }
    }

    public MediaAudioSinkState State
    {
        get
        {
            lock (sync)
            {
                return state;
            }
        }
    }

    public MediaAudioSinkState GetConnectionState() => State;

    public IReadOnlyCollection<string> ListeningTargetIds
    {
        get
        {
            lock (sync)
            {
                return listeningTargets.ToArray();
            }
        }
    }

    public async Task<IReadOnlyList<RemoteAudioDeviceInfo>> GetAvailableDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selector = AudioPlaybackConnection.GetDeviceSelector();
        logger.Info("A2DP.Discovery.Started", new Dictionary<string, object?>
        {
            ["selector"] = selector,
            ["properties"] = RequestedProperties,
        });

        try
        {
            var devices = await DeviceInformation.FindAllAsync(selector, RequestedProperties);
            cancellationToken.ThrowIfCancellationRequested();
            var result = devices.Select(device => new RemoteAudioDeviceInfo(
                device.Id,
                device.Name,
                GetProperty(device, "System.Devices.Aep.ContainerId"),
                GetProperty(device, "System.Devices.Aep.DeviceAddress"))).ToArray();

            logger.Info("A2DP.Discovery.Completed", new Dictionary<string, object?>
            {
                ["count"] = result.Length,
                ["selector"] = selector,
            });
            foreach (var target in result)
            {
                logger.Debug("A2DP.Target.Observed", new Dictionary<string, object?>
                {
                    ["deviceId"] = target.Id,
                    ["name"] = target.Name,
                    ["containerId"] = target.ContainerId,
                    ["address"] = target.Address,
                });
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.Info("A2DP.Discovery.Cancelled");
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("A2DP.Discovery.Failed", exception, new Dictionary<string, object?>
            {
                ["selector"] = selector,
            });
            throw;
        }
    }

    public async Task<bool> ConnectAsync(
        string requestedDeviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedDeviceId);
        cancellationToken.ThrowIfCancellationRequested();
        logger.Info("A2DP.Connection.Requested", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
        });

        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var attempt = new ConnectAttempt();
        try
        {
            // Already playing this target: reopening would only drop the stream.
            if (IsOpenedFor(requestedDeviceId))
            {
                return true;
            }

            return await OpenCandidateAsync(requestedDeviceId, attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailIfCurrent(attempt);
            logger.Info("A2DP.Connection.Cancelled", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
            });
            throw;
        }
        catch (Exception exception)
        {
            FailIfCurrent(attempt);
            logger.Error("A2DP.Connection.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
            });
            return false;
        }
        finally
        {
            ReleaseAttempt(attempt);
            try
            {
                await EnsureListenersAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                lifecycleGate.Release();
            }
        }
    }

    // Runs with lifecycleGate held. On success the candidate is handed over to the service
    // (attempt.Candidate is cleared); otherwise the caller disposes whatever is left in the attempt.
    private async Task<bool> OpenCandidateAsync(
        string requestedDeviceId,
        ConnectAttempt attempt,
        CancellationToken cancellationToken)
    {
        CancelPendingRefresh();

        // Windows tears the A2DP transport down when the last reference goes away, so a connection
        // that is already started for this target is opened as is instead of being recreated.
        var started = TakeStartedConnection(requestedDeviceId);
        DisconnectCurrent();
        lock (sync)
        {
            attempt.Generation = ++generation;
        }

        var candidate = started ?? connectionFactory(requestedDeviceId);
        attempt.Candidate = candidate;
        if (candidate is null)
        {
            SetState(MediaAudioSinkState.Failed, null);
            logger.Warning("A2DP.Connection.Unavailable", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["reason"] = "TryCreateFromId returned null",
            });
            return false;
        }

        AttachCandidate(candidate, requestedDeviceId, attempt);
        SetState(MediaAudioSinkState.Starting, requestedDeviceId);
        logger.Debug("A2DP.Connection.Starting", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["state"] = candidate.State.ToString(),
        });
        var openStartedAt = Stopwatch.GetTimestamp();
        if (started is null)
        {
            await candidate.StartAsync().ConfigureAwait(false);
        }

        SetState(MediaAudioSinkState.Started, requestedDeviceId);
        SetState(MediaAudioSinkState.Opening, requestedDeviceId);
        var openStatus = await candidate.OpenAsync().ConfigureAwait(false);
        logger.Info("A2DP.Connection.OpenResult", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["status"] = openStatus.ToString(),
            ["state"] = candidate.State.ToString(),
            ["elapsedMs"] = ElapsedMilliseconds(openStartedAt),
        });
        // OpenAsync cannot be cancelled: once it succeeded the stream is live and is kept.
        if (openStatus != AudioPlaybackConnectionOpenResultStatus.Success)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetState(MediaAudioSinkState.Failed, null);
            return false;
        }

        if (!await WaitForOpenedStateAsync(candidate).ConfigureAwait(false))
        {
            SetState(MediaAudioSinkState.Disabled, null);
            return false;
        }

        if (!TryCommitOpened(candidate, attempt.Generation, requestedDeviceId))
        {
            return false;
        }

        logger.Info("A2DP.Connection.Opened", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["state"] = candidate.State.ToString(),
            ["audioPath"] = "Windows system playback endpoint",
        });
        StateChanged?.Invoke(MediaAudioSinkState.Opened);
        attempt.Candidate = null;
        attempt.StateChanged = null;
        ScheduleRefresh(requestedDeviceId, attempt.Generation);
        return true;
    }

    private bool IsOpenedFor(string targetId)
    {
        lock (sync)
        {
            return connection is not null
                && state == MediaAudioSinkState.Opened
                && string.Equals(connectionTargetId, targetId, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Detaches the listener, or the closed current connection, of a target so it can be opened.
    private IA2dpConnection? TakeStartedConnection(string targetId)
    {
        ListenerEntry? entry;
        lock (sync)
        {
            listeners.Remove(targetId, out entry);
        }

        if (entry is not null)
        {
            entry.Connection.StateChanged -= entry.StateChanged;
            return entry.Connection;
        }

        IA2dpConnection current;
        Action<IA2dpConnection>? handler;
        lock (sync)
        {
            if (connection is null
                || !string.Equals(connectionTargetId, targetId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            current = connection;
            handler = connectionStateChanged;
            connection = null;
            connectionStateChanged = null;
            connectionTargetId = null;
        }

        if (handler is not null)
        {
            current.StateChanged -= handler;
        }

        return current;
    }

    private void AttachCandidate(IA2dpConnection candidate, string requestedDeviceId, ConnectAttempt attempt)
    {
        var generationAtAttach = attempt.Generation;
        Action<IA2dpConnection> handler = sender => OnStateChanged(sender, generationAtAttach);
        attempt.StateChanged = handler;
        lock (sync)
        {
            connection = candidate;
            connectionStateChanged = handler;
            connectionTargetId = requestedDeviceId;
            openingGeneration = generationAtAttach;
        }
        candidate.StateChanged += handler;
    }

    private bool TryCommitOpened(IA2dpConnection candidate, long candidateGeneration, string requestedDeviceId)
    {
        lock (sync)
        {
            if (!ReferenceEquals(connection, candidate) || generation != candidateGeneration)
            {
                return false;
            }

            state = MediaAudioSinkState.Opened;
            deviceId = requestedDeviceId;
            return true;
        }
    }

    private void FailIfCurrent(ConnectAttempt attempt)
    {
        if (attempt.Candidate is null || IsCurrent(attempt.Candidate, attempt.Generation))
        {
            SetState(MediaAudioSinkState.Failed, null);
        }
    }

    // Ends the attempt: the service stops treating its generation as opening, and a candidate that
    // was not handed over is detached and disposed.
    private void ReleaseAttempt(ConnectAttempt attempt)
    {
        lock (sync)
        {
            if (openingGeneration == attempt.Generation)
            {
                openingGeneration = 0;
            }
        }

        var candidate = attempt.Candidate;
        if (candidate is null)
        {
            return;
        }

        if (attempt.StateChanged is not null)
        {
            candidate.StateChanged -= attempt.StateChanged;
        }

        lock (sync)
        {
            if (ReferenceEquals(connection, candidate) && generation == attempt.Generation)
            {
                connection = null;
                connectionStateChanged = null;
                connectionTargetId = null;
                deviceId = null;
            }
        }
        candidate.Dispose();
    }

    private sealed class ConnectAttempt
    {
        public IA2dpConnection? Candidate { get; set; }
        public Action<IA2dpConnection>? StateChanged { get; set; }
        public long Generation { get; set; }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelPendingRefresh();
            DisconnectCurrent();
            await EnsureListenersAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task SetListeningTargetsAsync(
        IReadOnlyCollection<string> targetIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetIds);
        cancellationToken.ThrowIfCancellationRequested();
        var requested = new HashSet<string>(
            targetIds.Where(targetId => !string.IsNullOrWhiteSpace(targetId)),
            StringComparer.OrdinalIgnoreCase);
        logger.Info("A2DP.Listener.TargetsRequested", new Dictionary<string, object?>
        {
            ["count"] = requested.Count,
        });

        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<ListenerEntry> stale;
            lock (sync)
            {
                listeningTargets = requested;
                stale = listeners.Values.Where(entry => !requested.Contains(entry.TargetId)).ToList();
                foreach (var entry in stale)
                {
                    listeners.Remove(entry.TargetId);
                }
            }

            foreach (var entry in stale)
            {
                StopListener(entry, "notListened");
            }

            await EnsureListenersAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task EnableAsync(string requestedDeviceId, CancellationToken cancellationToken = default)
    {
        logger.Info("A2DP.Enable.Requested", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
        });
        if (!await ConnectAsync(requestedDeviceId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Unable to open the A2DP connection for '{requestedDeviceId}'.");
        }
    }

    public Task DisableAsync(CancellationToken cancellationToken = default)
    {
        logger.Info("A2DP.Disable.Requested");
        return DisconnectAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        logger.Info("A2DP.Service.Disposed");
        lock (sync)
        {
            disposed = true;
        }

        // Pending refreshes are cancelled here; pending promotions find the service disposed once they get the gate.
        CancelPendingRefresh();
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            DisconnectCurrent();
            ListenerEntry[] remaining;
            lock (sync)
            {
                remaining = [.. listeners.Values];
                listeners.Clear();
            }

            foreach (var entry in remaining)
            {
                StopListener(entry, "disposed");
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private void SetState(MediaAudioSinkState nextState, string? requestedDeviceId)
    {
        lock (sync)
        {
            state = nextState;
            deviceId = nextState is MediaAudioSinkState.Disabled or MediaAudioSinkState.Failed
                ? null
                : requestedDeviceId;
        }
        logger.Info("A2DP.Connection.State", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["state"] = nextState.ToString(),
        });
        StateChanged?.Invoke(nextState);
    }

    private void DisconnectCurrent()
    {
        string? oldDeviceId;
        string? oldTargetId;
        IA2dpConnection? oldConnection;
        Action<IA2dpConnection>? oldStateChanged;
        lock (sync)
        {
            oldConnection = connection;
            oldDeviceId = deviceId;
            oldTargetId = connectionTargetId;
            oldStateChanged = connectionStateChanged;
            connection = null;
            connectionStateChanged = null;
            connectionTargetId = null;
            deviceId = null;
            state = MediaAudioSinkState.Disabled;
            generation++;
        }

        if (oldConnection is null)
        {
            logger.Debug("A2DP.Connection.NoActiveConnection");
            return;
        }

        if (oldStateChanged is not null)
        {
            oldConnection.StateChanged -= oldStateChanged;
        }
        oldConnection.Dispose();
        logger.Info("A2DP.Connection.Closed", new Dictionary<string, object?>
        {
            ["deviceId"] = oldDeviceId ?? oldTargetId,
        });
        StateChanged?.Invoke(MediaAudioSinkState.Disabled);
    }

    private bool IsCurrent(IA2dpConnection candidate, long candidateGeneration)
    {
        lock (sync)
        {
            return ReferenceEquals(connection, candidate) && generation == candidateGeneration;
        }
    }

    private void OnStateChanged(IA2dpConnection sender, long senderGeneration)
    {
        MediaAudioSinkState nextState;
        string targetId;
        bool duplicate;
        bool remoteOpened;
        lock (sync)
        {
            if (!ReferenceEquals(connection, sender) || generation != senderGeneration)
            {
                return;
            }

            targetId = connectionTargetId ?? sender.DeviceId;
            nextState = sender.State switch
            {
                AudioPlaybackConnectionState.Opened => MediaAudioSinkState.Opened,
                AudioPlaybackConnectionState.Closed => MediaAudioSinkState.Disabled,
                _ => state,
            };
            // A refreshed (or late-notified) connection reporting the Opened state the sink already publishes.
            duplicate = nextState == MediaAudioSinkState.Opened
                && state == MediaAudioSinkState.Opened
                && string.Equals(deviceId, targetId, StringComparison.Ordinal);
            // The remote source reopened a connection the service is not opening itself.
            remoteOpened = nextState == MediaAudioSinkState.Opened
                && state != MediaAudioSinkState.Opened
                && senderGeneration != openingGeneration;
            state = nextState;
            deviceId = nextState == MediaAudioSinkState.Opened ? targetId : null;
        }
        logger.Info("A2DP.Connection.StateChanged", new Dictionary<string, object?>
        {
            ["deviceId"] = sender.DeviceId,
            ["state"] = sender.State.ToString(),
            ["mappedState"] = nextState.ToString(),
        });
        if (duplicate)
        {
            return;
        }

        StateChanged?.Invoke(nextState);
        if (remoteOpened)
        {
            logger.Info("A2DP.Connection.IncomingOpened", new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["source"] = "currentConnection",
            });
            ScheduleRefresh(targetId, senderGeneration);
        }
    }

    // Call only while holding lifecycleGate. Every listened target without a live connection gets a
    // started-but-not-opened connection; the current connection, opened or closed, already listens for its target.
    private async Task EnsureListenersAsync(CancellationToken cancellationToken)
    {
        string[] missing;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            missing = listeningTargets
                .Where(targetId => !listeners.ContainsKey(targetId)
                    && !string.Equals(targetId, connectionTargetId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        foreach (var targetId in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await StartListenerAsync(targetId).ConfigureAwait(false);
        }
    }

    // Call only while holding lifecycleGate. A bad target is logged and skipped, never thrown.
    private async Task StartListenerAsync(string targetId)
    {
        IA2dpConnection? listener = null;
        ListenerEntry? entry = null;
        try
        {
            listener = connectionFactory(targetId);
            if (listener is null)
            {
                logger.Warning("A2DP.Listener.Unavailable", new Dictionary<string, object?>
                {
                    ["deviceId"] = targetId,
                    ["reason"] = "TryCreateFromId returned null",
                });
                return;
            }

            entry = new ListenerEntry(targetId, listener, OnListenerOpened);
            lock (sync)
            {
                listeners[targetId] = entry;
            }
            listener.StateChanged += entry.StateChanged;
            // StartAsync only: the remote source opens the connection when it connects on its own.
            await listener.StartAsync().ConfigureAwait(false);
            logger.Info("A2DP.Listener.Started", new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["state"] = listener.State.ToString(),
                ["source"] = "new",
            });
        }
        catch (Exception exception)
        {
            logger.Error("A2DP.Listener.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
            });
            if (entry is not null)
            {
                lock (sync)
                {
                    if (listeners.TryGetValue(targetId, out var registered) && ReferenceEquals(registered, entry))
                    {
                        listeners.Remove(targetId);
                    }
                }
                entry.Connection.StateChanged -= entry.StateChanged;
            }
            listener?.Dispose();
        }
    }

    private void RemoveListener(string targetId, string reason)
    {
        ListenerEntry? entry;
        lock (sync)
        {
            if (!listeners.Remove(targetId, out entry))
            {
                return;
            }
        }

        StopListener(entry, reason);
    }

    private void StopListener(ListenerEntry entry, string reason)
    {
        entry.Connection.StateChanged -= entry.StateChanged;
        entry.Connection.Dispose();
        logger.Info("A2DP.Listener.Stopped", new Dictionary<string, object?>
        {
            ["deviceId"] = entry.TargetId,
            ["reason"] = reason,
        });
    }

    // Raised on the listener's event thread; the promotion itself runs under lifecycleGate.
    private void OnListenerOpened(ListenerEntry entry)
    {
        lock (sync)
        {
            if (disposed
                || !listeners.TryGetValue(entry.TargetId, out var registered)
                || !ReferenceEquals(registered, entry))
            {
                return;
            }
        }

        logger.Debug("A2DP.Listener.Opened", new Dictionary<string, object?>
        {
            ["deviceId"] = entry.TargetId,
        });
        _ = PromoteAsync(entry);
    }

    // The remote source opened a listener: it becomes the current connection.
    private async Task PromoteAsync(ListenerEntry entry)
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var listenerState = entry.Connection.State;
            IA2dpConnection? previous;
            Action<IA2dpConnection>? previousStateChanged;
            string? previousTargetId;
            ListenerEntry? retained = null;
            long promotedGeneration;
            Action<IA2dpConnection> promotedStateChanged;
            lock (sync)
            {
                if (disposed
                    || listenerState != AudioPlaybackConnectionState.Opened
                    || !listeners.TryGetValue(entry.TargetId, out var registered)
                    || !ReferenceEquals(registered, entry))
                {
                    return;
                }

                listeners.Remove(entry.TargetId);
                previous = connection;
                previousStateChanged = connectionStateChanged;
                previousTargetId = connectionTargetId;
                if (previous is not null
                    && previousTargetId is not null
                    && !string.Equals(previousTargetId, entry.TargetId, StringComparison.OrdinalIgnoreCase)
                    && listeningTargets.Contains(previousTargetId)
                    && !listeners.ContainsKey(previousTargetId))
                {
                    // Already started for its own target, so it keeps listening instead of being disposed.
                    retained = new ListenerEntry(previousTargetId, previous, OnListenerOpened);
                    listeners[previousTargetId] = retained;
                }

                promotedGeneration = ++generation;
                promotedStateChanged = sender => OnStateChanged(sender, promotedGeneration);
                connection = entry.Connection;
                connectionStateChanged = promotedStateChanged;
                connectionTargetId = entry.TargetId;
                state = MediaAudioSinkState.Opened;
                deviceId = entry.TargetId;
            }

            CancelPendingRefresh();
            entry.Connection.StateChanged += promotedStateChanged;
            entry.Connection.StateChanged -= entry.StateChanged;
            if (previous is not null)
            {
                if (previousStateChanged is not null)
                {
                    previous.StateChanged -= previousStateChanged;
                }

                if (retained is not null)
                {
                    previous.StateChanged += retained.StateChanged;
                    logger.Info("A2DP.Listener.Started", new Dictionary<string, object?>
                    {
                        ["deviceId"] = previousTargetId,
                        ["state"] = previous.State.ToString(),
                        ["source"] = "previousConnection",
                    });
                }
                else
                {
                    previous.Dispose();
                    logger.Info("A2DP.Connection.Closed", new Dictionary<string, object?>
                    {
                        ["deviceId"] = previousTargetId,
                        ["reason"] = "incomingConnection",
                    });
                }
            }

            logger.Info("A2DP.Connection.IncomingOpened", new Dictionary<string, object?>
            {
                ["deviceId"] = entry.TargetId,
                ["source"] = "listener",
            });
            StateChanged?.Invoke(MediaAudioSinkState.Opened);
            if (entry.Connection.State == AudioPlaybackConnectionState.Closed)
            {
                // Closed before the current-connection handler was attached.
                OnStateChanged(entry.Connection, promotedGeneration);
            }
            else
            {
                ScheduleRefresh(entry.TargetId, promotedGeneration);
            }
        }
        catch (Exception exception)
        {
            logger.Error("A2DP.Listener.PromoteFailed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = entry.TargetId,
            });
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    // One refresh per trigger; a newer trigger supersedes the pending one.
    private void ScheduleRefresh(
        string targetId,
        long triggerGeneration,
        int attempt = 1,
        TimeSpan? delayOverride = null)
    {
        var delay = delayOverride ?? refreshDelay;
        if (delay is not { } refreshDelayValue)
        {
            return;
        }

        CancellationTokenSource source;
        CancellationTokenSource? previous;
        CancellationToken cancellationToken;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            previous = refreshCancellation;
            source = new CancellationTokenSource();
            cancellationToken = source.Token;
            refreshCancellation = source;
        }

        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        logger.Debug("A2DP.Connection.RefreshScheduled", new Dictionary<string, object?>
        {
            ["deviceId"] = targetId,
            ["delayMs"] = (long)refreshDelayValue.TotalMilliseconds,
            ["attempt"] = attempt,
        });
        _ = RefreshAfterDelayAsync(targetId, triggerGeneration, attempt, refreshDelayValue, source, cancellationToken);
    }

    private async Task RefreshAfterDelayAsync(
        string targetId,
        long triggerGeneration,
        int attempt,
        TimeSpan delay,
        CancellationTokenSource source,
        CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await delayAsync(delay, cancellationToken).ConfigureAwait(false);
                await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.Debug("A2DP.Connection.RefreshSkipped", new Dictionary<string, object?>
                {
                    ["deviceId"] = targetId,
                    ["reason"] = "cancelled",
                    ["attempt"] = attempt,
                });
                return;
            }

            try
            {
                await RefreshAsync(targetId, triggerGeneration, attempt).ConfigureAwait(false);
            }
            finally
            {
                lifecycleGate.Release();
            }
        }
        catch (Exception exception)
        {
            logger.Error("A2DP.Connection.RefreshFailed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["reason"] = "unexpected",
                ["attempt"] = attempt,
            });
        }
        finally
        {
            ReleaseRefreshSource(source);
        }
    }

    // Call only while holding lifecycleGate. Repeats the close, recreate, start and open cycle that makes a
    // silent first connection play, without publishing the intermediate states.
    private async Task RefreshAsync(string targetId, long triggerGeneration, int attempt)
    {
        string? skipReason;
        IA2dpConnection? previous = null;
        Action<IA2dpConnection>? previousStateChanged = null;
        var refreshGeneration = 0L;
        lock (sync)
        {
            skipReason = disposed ? "disposed"
                : generation != triggerGeneration ? "generationChanged"
                : state != MediaAudioSinkState.Opened ? "notOpened"
                : null;
            if (skipReason is null)
            {
                previous = connection;
                previousStateChanged = connectionStateChanged;
                refreshGeneration = ++generation;
                connection = null;
                connectionStateChanged = null;
                openingGeneration = refreshGeneration;
            }
        }

        if (skipReason is not null)
        {
            logger.Info("A2DP.Connection.RefreshSkipped", new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["reason"] = skipReason,
            });
            return;
        }

        logger.Info("A2DP.Connection.Refreshing", new Dictionary<string, object?>
        {
            ["deviceId"] = targetId,
            ["attempt"] = attempt,
        });
        var refreshStartedAt = Stopwatch.GetTimestamp();
        IA2dpConnection? fresh = null;
        Action<IA2dpConnection>? freshStateChanged = null;
        var started = false;
        string? failure = null;
        Exception? failureException = null;
        try
        {
            if (previous is not null)
            {
                if (previousStateChanged is not null)
                {
                    previous.StateChanged -= previousStateChanged;
                }
                previous.Dispose();
            }

            fresh = connectionFactory(targetId);
            if (fresh is null)
            {
                failure = "TryCreateFromId returned null";
            }
            else
            {
                freshStateChanged = sender => OnStateChanged(sender, refreshGeneration);
                lock (sync)
                {
                    connection = fresh;
                    connectionStateChanged = freshStateChanged;
                }
                fresh.StateChanged += freshStateChanged;
                await fresh.StartAsync().ConfigureAwait(false);
                started = true;
                var openStatus = await fresh.OpenAsync().ConfigureAwait(false);
                if (openStatus != AudioPlaybackConnectionOpenResultStatus.Success)
                {
                    failure = openStatus.ToString();
                }
                else if (!await WaitForOpenedStateAsync(fresh).ConfigureAwait(false))
                {
                    failure = AudioPlaybackConnectionState.Closed.ToString();
                }
                else if (!IsCurrent(fresh, refreshGeneration))
                {
                    failure = "Superseded";
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception.GetType().Name;
            failureException = exception;
        }
        finally
        {
            lock (sync)
            {
                if (openingGeneration == refreshGeneration)
                {
                    openingGeneration = 0;
                }
            }
        }

        var elapsedMs = ElapsedMilliseconds(refreshStartedAt);
        if (failure is null && fresh is not null)
        {
            bool republish;
            lock (sync)
            {
                republish = state != MediaAudioSinkState.Opened
                    || !string.Equals(deviceId, targetId, StringComparison.Ordinal);
                state = MediaAudioSinkState.Opened;
                deviceId = targetId;
            }
            logger.Info("A2DP.Connection.Refreshed", new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["elapsedMs"] = elapsedMs,
                ["state"] = fresh.State.ToString(),
                ["attempt"] = attempt,
            });
            if (republish)
            {
                StateChanged?.Invoke(MediaAudioSinkState.Opened);
            }
            return;
        }

        var fields = new Dictionary<string, object?>
        {
            ["deviceId"] = targetId,
            ["reason"] = failure,
            ["elapsedMs"] = elapsedMs,
            ["attempt"] = attempt,
        };

        // A single retry absorbs the observed transient close right after OpenAsync while still
        // ending in Failed when the target is genuinely unavailable.
        if (attempt < RefreshAttemptLimit)
        {
            ReleaseFailedRefreshConnection(targetId, fresh, freshStateChanged, started);
            // The failed attempt kept a started connection as the listener for a listened target;
            // the retry replaces it with its own fresh connection.
            RemoveListener(targetId, "refreshRetry");
            logger.Info("A2DP.Connection.RefreshRetryScheduled", new Dictionary<string, object?>
            {
                ["deviceId"] = targetId,
                ["reason"] = failure,
                ["attempt"] = attempt,
                ["nextAttempt"] = attempt + 1,
                ["delayMs"] = (long)RefreshRetryDelay.TotalMilliseconds,
            });
            ScheduleRefresh(targetId, refreshGeneration, attempt + 1, RefreshRetryDelay);
            return;
        }

        if (failureException is null)
        {
            logger.Warning("A2DP.Connection.RefreshFailed", fields);
        }
        else
        {
            logger.Error("A2DP.Connection.RefreshFailed", failureException, fields);
        }

        ReleaseFailedRefreshConnection(targetId, fresh, freshStateChanged, started);
        SetState(MediaAudioSinkState.Failed, null);
        await EnsureListenersAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // A refresh connection that StartAsync already started keeps listening for a listened target;
    // anything else is disposed.
    private void ReleaseFailedRefreshConnection(
        string targetId,
        IA2dpConnection? fresh,
        Action<IA2dpConnection>? freshStateChanged,
        bool started)
    {
        ListenerEntry? retained = null;
        lock (sync)
        {
            if (connection is null || ReferenceEquals(connection, fresh))
            {
                connection = null;
                connectionStateChanged = null;
                connectionTargetId = null;
            }

            if (fresh is not null
                && started
                && !disposed
                && listeningTargets.Contains(targetId)
                && !listeners.ContainsKey(targetId))
            {
                retained = new ListenerEntry(targetId, fresh, OnListenerOpened);
                listeners[targetId] = retained;
            }
        }

        if (fresh is null)
        {
            return;
        }

        if (freshStateChanged is not null)
        {
            fresh.StateChanged -= freshStateChanged;
        }

        if (retained is null)
        {
            fresh.Dispose();
            return;
        }

        fresh.StateChanged += retained.StateChanged;
        logger.Info("A2DP.Listener.Started", new Dictionary<string, object?>
        {
            ["deviceId"] = targetId,
            ["state"] = fresh.State.ToString(),
            ["source"] = "failedRefresh",
        });
    }

    private void CancelPendingRefresh()
    {
        CancellationTokenSource? source;
        lock (sync)
        {
            source = refreshCancellation;
            refreshCancellation = null;
        }

        if (source is null)
        {
            return;
        }

        source.Cancel();
        source.Dispose();
    }

    private void ReleaseRefreshSource(CancellationTokenSource source)
    {
        lock (sync)
        {
            if (!ReferenceEquals(refreshCancellation, source))
            {
                return;
            }

            refreshCancellation = null;
        }

        source.Dispose();
    }

    private async Task<bool> WaitForOpenedStateAsync(IA2dpConnection opening)
    {
        if (opening.State == AudioPlaybackConnectionState.Opened)
        {
            return true;
        }

        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpeningStateChanged(IA2dpConnection sender)
        {
            if (sender.State == AudioPlaybackConnectionState.Opened)
            {
                opened.TrySetResult();
            }
        }

        opening.StateChanged += OnOpeningStateChanged;
        using var grace = new CancellationTokenSource();
        try
        {
            if (opening.State != AudioPlaybackConnectionState.Opened)
            {
                await Task.WhenAny(opened.Task, delayAsync(OpenedStateGrace, grace.Token)).ConfigureAwait(false);
            }

            return opening.State == AudioPlaybackConnectionState.Opened;
        }
        finally
        {
            grace.Cancel();
            opening.StateChanged -= OnOpeningStateChanged;
        }
    }

    private static long ElapsedMilliseconds(long startedAt) =>
        (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    private static string? GetProperty(DeviceInformation device, string key)
    {
        return device.Properties.TryGetValue(key, out var value) ? value?.ToString() : null;
    }

    private sealed class ListenerEntry
    {
        public ListenerEntry(string targetId, IA2dpConnection connection, Action<ListenerEntry> opened)
        {
            TargetId = targetId;
            Connection = connection;
            // Closed and other transitions of a listener are ignored; only the remote opening it matters.
            StateChanged = sender =>
            {
                if (sender.State == AudioPlaybackConnectionState.Opened)
                {
                    opened(this);
                }
            };
        }

        public string TargetId { get; }
        public IA2dpConnection Connection { get; }
        public Action<IA2dpConnection> StateChanged { get; }
    }
}
