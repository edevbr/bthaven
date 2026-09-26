using BTHaven.Core.Audio;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;

namespace BTHaven_App;

// UI-free owner of target identity and the serialized connect/reconnect policy.
// The page invokes this on its dispatcher; service notifications are marshalled there first.
internal sealed class MediaConnectionCoordinator(A2dpSinkService sink, A2dpAutoReconnectService reconnect) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, string> bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> invalidated = new(StringComparer.OrdinalIgnoreCase);
    // Set when the user asks for auto-reconnect before a target is confirmed. The request cannot
    // arm a loop until an A2DP target exists (arming one opens the connection), so it is applied by
    // the next successful connect of the same device instead of being dropped.
    private string? pendingReconnectDeviceId;
    // Which target the reconnect loop is currently armed for. The coordinator owns this identity
    // because the live connection id is null exactly while the loop is recovering.
    private string? armedTargetId;

    public string? ActiveDeviceId { get; private set; }

    public void Dispose() => gate.Dispose();

    public bool MapsTo(string targetId, string deviceId) =>
        bindings.TryGetValue(targetId, out var mapped) && SameId(mapped, deviceId);

    public bool MapsToDifferentDevice(string targetId, string deviceId) =>
        bindings.TryGetValue(targetId, out var mapped) && !SameId(mapped, deviceId);

    public void ObserveTarget(string targetId, string deviceId)
    {
        if (!invalidated.Contains(targetId)) bindings[targetId] = deviceId;
    }

    private void Bind(string targetId, string deviceId)
    {
        bindings[targetId] = deviceId;
        invalidated.Remove(targetId);
    }

    public void RemoveDevice(string deviceId)
    {
        if (armedTargetId is not null && SameId(bindings.GetValueOrDefault(armedTargetId), deviceId))
        {
            armedTargetId = null;
        }
        foreach (var target in bindings.Where(pair => SameId(pair.Value, deviceId)).Select(pair => pair.Key).ToArray())
        {
            bindings.Remove(target);
            invalidated.Add(target);
        }
        if (SameId(ActiveDeviceId, deviceId)) ActiveDeviceId = null;
        if (SameId(pendingReconnectDeviceId, deviceId)) pendingReconnectDeviceId = null;
    }

    public void Prune(IReadOnlyDictionary<string, BluetoothDeviceModel> devices)
    {
        foreach (var deviceId in bindings.Values.Where(id => !devices.ContainsKey(id)).Distinct().ToArray())
            RemoveDevice(deviceId);
        if (ActiveDeviceId is not null && !devices.ContainsKey(ActiveDeviceId)) ActiveDeviceId = null;
    }

    public bool ApplyState(MediaAudioSinkState state, string? targetId, IReadOnlyDictionary<string, BluetoothDeviceModel> devices)
    {
        if (sink.State != state || !SameId(sink.DeviceId, targetId)) return false;
        if (state == MediaAudioSinkState.Opened)
        {
            if (targetId is null || invalidated.Contains(targetId)) return false;
            var logicalId = bindings.GetValueOrDefault(targetId);
            if (logicalId is null || !devices.ContainsKey(logicalId))
            {
                var matches = devices.Values.Where(device => device.Endpoints.Any(endpoint => SameId(endpoint.Id, targetId))).ToArray();
                if (matches.Length != 1) return false;
                logicalId = matches[0].Id;
            }
            ActiveDeviceId = logicalId;
        }
        else if (state is MediaAudioSinkState.Disabled or MediaAudioSinkState.Failed)
        {
            if (!reconnect.IsEnabled) ActiveDeviceId = null;
        }
        return true;
    }

    public async Task<bool> ConnectAsync(
        string deviceId, string targetId, bool autoReconnect, CancellationToken cancellationToken,
        Func<bool>? isCurrent = null)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Freshness is checked before any policy change: a superseded request must not disarm a
            // reconnect loop that is already armed.
            if (isCurrent?.Invoke() == false) return false;
            var armedTargetIdBeforeAttempt = reconnect.IsEnabled ? armedTargetId : null;
            await reconnect.DisableAsync();
            armedTargetId = null;
            cancellationToken.ThrowIfCancellationRequested();
            // Selection can change while the gate was held and the disable awaited, so the freshness
            // check has to be repeated; otherwise a stale request would replace the live connection.
            if (isCurrent?.Invoke() == false)
            {
                await ArmAsync(armedTargetIdBeforeAttempt, cancellationToken);
                return false;
            }

            Bind(targetId, deviceId);
            var connected = await sink.ConnectAsync(targetId, cancellationToken);
            if (connected && !invalidated.Contains(targetId) && MapsTo(targetId, deviceId))
            {
                ActiveDeviceId = deviceId;
                if (autoReconnect || SameId(pendingReconnectDeviceId, deviceId))
                {
                    pendingReconnectDeviceId = null;
                    await ArmAsync(targetId, cancellationToken);
                }
            }
            else if (!connected)
            {
                // The attempt failed. Reconnect requested by *this* attempt (a checked checkbox passed
                // per connect, or a request recorded before a target existed) is the current explicit
                // user intent and wins over the target armed earlier. Only when this attempt did not
                // request reconnect is the previously armed policy the thing to preserve. Arming keeps
                // retrying with the backoff schedule.
                var requestedNow = autoReconnect || SameId(pendingReconnectDeviceId, deviceId);
                var restoreTargetId = requestedNow ? targetId : armedTargetIdBeforeAttempt;
                if (restoreTargetId is not null)
                {
                    pendingReconnectDeviceId = null;
                    await ArmAsync(restoreTargetId, cancellationToken);
                }
            }
            return connected;
        }
        finally { gate.Release(); }
    }

    private async Task ArmAsync(string? targetId, CancellationToken cancellationToken)
    {
        if (targetId is null) return;
        armedTargetId = targetId;
        await reconnect.EnableAsync(targetId, cancellationToken);
    }

    public async Task DisconnectAsync(string deviceId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!SameId(ActiveDeviceId, deviceId)) return;
            await reconnect.DisableAsync();
            armedTargetId = null;
            RemoveDevice(deviceId);
            if (sink.DeviceId is { } targetId) invalidated.Add(targetId);
            await sink.DisconnectAsync(cancellationToken);
            ActiveDeviceId = null;
        }
        finally { gate.Release(); }
    }

    public async Task SetReconnectAsync(bool enabled, string? deviceId, string? targetId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!enabled)
            {
                pendingReconnectDeviceId = null;
                armedTargetId = null;
                foreach (var target in bindings.Keys) invalidated.Add(target);
                bindings.Clear();
                if (sink.DeviceId is { } current) invalidated.Add(current);
                await reconnect.DisableAsync();
                return;
            }

            if (deviceId is null)
            {
                return;
            }

            // Remember the request even when no target is confirmed yet; the next successful connect
            // of this device applies it instead of the checked box quietly doing nothing.
            pendingReconnectDeviceId = deviceId;
            var resolvedTargetId = targetId ?? ResolveBoundTarget(deviceId);
            if (resolvedTargetId is null)
            {
                return;
            }

            pendingReconnectDeviceId = null;
            Bind(resolvedTargetId, deviceId);
            await ArmAsync(resolvedTargetId, cancellationToken);
        }
        finally { gate.Release(); }
    }

    // The coordinator owns target identity, so it can resolve the target for an enable request that
    // arrives before the page has confirmed one.
    private string? ResolveBoundTarget(string deviceId)
    {
        if (sink.DeviceId is { } openTarget
            && !invalidated.Contains(openTarget)
            && MapsTo(openTarget, deviceId))
        {
            return openTarget;
        }

        var candidates = bindings
            .Where(pair => SameId(pair.Value, deviceId))
            .Select(pair => pair.Key)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool SameId(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
