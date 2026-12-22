using BTHaven.Core.Audio;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Bluetooth;
using BTHaven.Windows.Diagnostics;

namespace BTHaven_App;

// UI-free owner of "this PC is the phone's speaker": what is listened to, opening the audio when
// Windows connects the phone, and timing the first sound. Like the coordinator, it is called on the
// dispatcher and reads the page's live inventory there.
internal sealed class AudioReceiverHost(
    MediaConnectionCoordinator media,
    Func<CancellationToken, Task<IReadOnlyList<RemoteAudioDeviceInfo>>> discoverTargets,
    IReadOnlyDictionary<string, BluetoothDeviceModel> devices,
    Func<bool> allowIncoming,
    IWindowsDiagnosticLogger logger,
    CancellationToken lifetime) : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> NoDevices =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? signalProbe;
    private bool refreshRunning;
    private bool refreshPending;

    public event Action<int>? TargetsDiscovered;

    public event Action<Exception>? ListeningFailed;

    // Keeps a listener on every paired target. Calls that arrive while one runs are coalesced.
    public async Task RefreshListeningAsync()
    {
        if (refreshRunning)
        {
            refreshPending = true;
            return;
        }

        refreshRunning = true;
        try
        {
            do
            {
                refreshPending = false;
                await ApplyListeningAsync();
            }
            while (refreshPending && !lifetime.IsCancellationRequested);
        }
        finally
        {
            refreshRunning = false;
        }

        await OpenLinkedAsync();
    }

    public async Task DevicesChangedAsync()
    {
        media.ReportArmedConnection();
        await OpenLinkedAsync();
    }

    // Measures the silence between Opened and the first sound (log only). Any other state cancels it.
    public void TrackFirstSignal(MediaAudioSinkState state, string? targetId)
    {
        var next = state == MediaAudioSinkState.Opened && !lifetime.IsCancellationRequested
            ? new CancellationTokenSource()
            : null;
        var previous = Interlocked.Exchange(ref signalProbe, next);
        // Never disposed here: the probe thread may not have reached the token yet. A second Opened
        // for the same stream arrives milliseconds after the first one.
        previous?.Cancel();
        if (next is not null)
        {
            _ = AudioSignalProbe.RunAsync(logger, targetId, next.Token);
        }
    }

    public void Dispose() => TrackFirstSignal(MediaAudioSinkState.Disabled, null);

    private async Task OpenLinkedAsync()
    {
        try
        {
            await media.OpenLinkedAsync(lifetime);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.A2DP.AutoOpen.Failed", exception);
            ListeningFailed?.Invoke(exception);
        }
    }

    private async Task ApplyListeningAsync()
    {
        var enabled = allowIncoming();
        try
        {
            if (!enabled)
            {
                await media.SetListeningAsync([], NoDevices, lifetime);
                LogApplied(enabled, targets: 0, mapped: 0);
                return;
            }

            var targets = await discoverTargets(lifetime);
            TargetsDiscovered?.Invoke(targets.Count);
            var targetDevices = MapTargets(targets);
            await media.SetListeningAsync(targets.Select(target => target.Id).ToArray(), targetDevices, lifetime);
            LogApplied(enabled, targets.Count, targetDevices.Count);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.A2DP.Listening.Failed", exception, new Dictionary<string, object?>
            {
                ["enabled"] = enabled,
            });
            ListeningFailed?.Invoke(exception);
        }
    }

    // Only a one-to-one device and target pair is mapped: a target matched by several devices is
    // still listened to, but the coordinator attributes it to nobody.
    private Dictionary<string, string> MapTargets(IReadOnlyList<RemoteAudioDeviceInfo> targets)
    {
        var matchesByDevice = devices.Values
            .Select(device => (device.Id, Targets: BluetoothDeviceCorrelation.FindMatches(device, targets)))
            .ToArray();
        var devicesPerTarget = matchesByDevice
            .SelectMany(entry => entry.Targets)
            .GroupBy(target => target.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var mapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (deviceId, matches) in matchesByDevice)
        {
            if (matches.Length == 1 && devicesPerTarget[matches[0].Id] == 1)
            {
                mapped[matches[0].Id] = deviceId;
            }
        }

        return mapped;
    }

    private void LogApplied(bool enabled, int targets, int mapped) =>
        logger.Info("App.A2DP.Listening.Applied", new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["targets"] = targets,
            ["mapped"] = mapped,
        });
}
