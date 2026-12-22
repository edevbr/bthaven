using BTHaven.Core.Audio;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;

namespace BTHaven_App;

// UI-free owner of target identity and the serialized connect/reconnect policy.
// The page invokes this on its dispatcher; service notifications are marshalled there first.
// The inventory is the page's live device dictionary; it is only read on that same dispatcher.
internal sealed class MediaConnectionCoordinator(
    A2dpSinkService sink,
    A2dpAutoReconnectService reconnect,
    IReadOnlyDictionary<string, BluetoothDeviceModel>? inventory = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null) : IDisposable
{
    // Waits before each automatic open: the phone may still be bringing its profiles up.
    private static readonly TimeSpan[] LinkOpenSchedule =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly Func<TimeSpan, CancellationToken, Task> delay = delayAsync ?? Task.Delay;
    // Targets whose current link already had its automatic open. The number cancels pending retries.
    private readonly Dictionary<string, (string DeviceId, long Number)> openedLinks = new(StringComparer.OrdinalIgnoreCase);
    private long linkNumber;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, string> bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> invalidated = new(StringComparer.OrdinalIgnoreCase);
    // Targets the sink keeps listening on for phone-initiated connections, with the device each one
    // correlates to. A listened target opening is the phone connecting on its own, so this map is
    // what identifies it even after a manual disconnect invalidated the binding.
    private readonly Dictionary<string, string> listening = new(StringComparer.OrdinalIgnoreCase);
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

    // The device left the inventory: its bindings and its listening entries both go, so a late
    // phone-initiated open cannot bring it back.
    public void RemoveDevice(string deviceId)
    {
        ForgetBindings(deviceId);
        foreach (var target in listening.Where(pair => SameId(pair.Value, deviceId)).Select(pair => pair.Key).ToArray())
        {
            listening.Remove(target);
        }
    }

    // Drops what the connect path knows about the device. Listening entries stay, so a manual
    // disconnect still lets the phone reconnect from its own Bluetooth menu.
    private void ForgetBindings(string deviceId)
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
            if (targetId is not null) EndLinkRetries(targetId);
            if (targetId is null) return false;
            var logicalId = invalidated.Contains(targetId) ? null : ResolveOpenedDevice(targetId, devices);
            if (logicalId is null)
            {
                // Not reachable through the connect path: only a listened target (the phone
                // connecting from its own Bluetooth menu) may still become the active device.
                if (!listening.TryGetValue(targetId, out var listenedDeviceId)
                    || !devices.ContainsKey(listenedDeviceId))
                {
                    return false;
                }
                logicalId = listenedDeviceId;
                Bind(targetId, logicalId);
            }
            ActiveDeviceId = logicalId;
        }
        else if (state is MediaAudioSinkState.Disabled or MediaAudioSinkState.Failed)
        {
            if (!reconnect.IsEnabled) ActiveDeviceId = null;
        }
        return true;
    }

    private string? ResolveOpenedDevice(string targetId, IReadOnlyDictionary<string, BluetoothDeviceModel> devices)
    {
        var logicalId = bindings.GetValueOrDefault(targetId);
        if (logicalId is not null && devices.ContainsKey(logicalId)) return logicalId;
        var matches = devices.Values.Where(device => device.Endpoints.Any(endpoint => SameId(endpoint.Id, targetId))).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    public async Task SetListeningAsync(
        IReadOnlyCollection<string> targetIds,
        IReadOnlyDictionary<string, string> targetDevices,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            listening.Clear();
            foreach (var (targetId, deviceId) in targetDevices) listening[targetId] = deviceId;
            await sink.SetListeningTargetsAsync(targetIds, cancellationToken);
        }
        finally { gate.Release(); }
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
        ReportArmedConnection();
        await reconnect.EnableAsync(targetId, cancellationToken);
    }

    // Tells the reconnect loop whether Windows has the armed device connected, so it only opens
    // audio over a link Windows made and never makes the PC call the phone.
    public void ReportArmedConnection()
    {
        if (armedTargetId is not { } targetId || inventory is null) return;
        var connected = bindings.TryGetValue(targetId, out var deviceId)
            && inventory.TryGetValue(deviceId, out var device)
            && BluetoothMediaEligibility.HasMediaLink(device);
        reconnect.ReportWindowsConnection(targetId, connected);
    }

    // Windows connecting the phone does not open its audio: the PC has to. Each link is opened once,
    // so audio that the user or the phone closed stays closed until the phone reconnects.
    public async Task OpenLinkedAsync(CancellationToken cancellationToken)
    {
        if (inventory is null) return;

        // Every remembered link is checked, listened or not: one that dropped while the target was
        // not listened must not block the open of the next one.
        foreach (var (targetId, opened) in openedLinks.ToArray())
        {
            if (!HasLink(opened.DeviceId)) openedLinks.Remove(targetId);
        }

        foreach (var (targetId, deviceId) in listening.ToArray())
        {
            if (!HasLink(deviceId) || openedLinks.ContainsKey(targetId)) continue;
            var link = ++linkNumber;
            openedLinks[targetId] = (deviceId, link);
            await OpenLinkAsync(targetId, deviceId, link, cancellationToken);
        }
    }

    private async Task OpenLinkAsync(string targetId, string deviceId, long link, CancellationToken cancellationToken)
    {
        foreach (var wait in LinkOpenSchedule)
        {
            if (wait > TimeSpan.Zero) await delay(wait, cancellationToken);
            await gate.WaitAsync(cancellationToken);
            try
            {
                // Another device playing is never interrupted.
                if (!openedLinks.TryGetValue(targetId, out var current) || current.Number != link
                    || !HasLink(deviceId) || sink.IsEnabled)
                {
                    return;
                }

                Bind(targetId, deviceId);
                if (await sink.ConnectAsync(targetId, cancellationToken))
                {
                    ActiveDeviceId = deviceId;
                    if (SameId(pendingReconnectDeviceId, deviceId))
                    {
                        pendingReconnectDeviceId = null;
                        await ArmAsync(targetId, cancellationToken);
                    }

                    return;
                }
            }
            finally { gate.Release(); }
        }
    }

    private void EndLinkRetries(string targetId)
    {
        if (openedLinks.TryGetValue(targetId, out var opened)) openedLinks[targetId] = (opened.DeviceId, ++linkNumber);
    }

    private bool HasLink(string deviceId) => inventory is not null
        && inventory.TryGetValue(deviceId, out var device)
        && BluetoothMediaEligibility.SupportsMediaToggle(device);

    public async Task DisconnectAsync(string deviceId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!SameId(ActiveDeviceId, deviceId)) return;
            await reconnect.DisableAsync();
            armedTargetId = null;
            ForgetBindings(deviceId);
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
