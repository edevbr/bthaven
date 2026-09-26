namespace BTHaven.Core.Bluetooth;

/// <summary>
/// Why a platform device watcher stopped without reporting that enumeration completed.
/// </summary>
public enum DeviceWatcherStopKind
{
    /// <summary>The manager stopped the watcher itself while shutting down.</summary>
    Shutdown,

    /// <summary>The watcher stopped on its own before it reported that enumeration completed.</summary>
    Premature,
}

/// <summary>
/// Resolves the wait for device-watcher startup.
/// </summary>
/// <remarks>
/// A platform watcher that stops early raises only a stopped notification and never raises enumeration
/// completed, so waiting for the completed notification alone leaves the caller waiting forever. The
/// stop notification therefore resolves the same wait, but a stop that is not ours means the collected
/// observations are only partial: releasing that wait successfully would hand the caller an incomplete
/// device list as if enumeration had finished. The policy lives in the core so it can be tested without
/// Windows; the Windows adapter only maps its watcher status onto <see cref="DeviceWatcherStopKind"/>.
/// </remarks>
public sealed class DeviceWatcherStartupGate
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when startup has been resolved, successfully or not.</summary>
    public Task Completion => completion.Task;

    /// <summary>Reports that enumeration completed; the caller may use the observations collected so far.</summary>
    public bool TryComplete() => completion.TrySetResult();

    /// <summary>
    /// Reports that the watcher stopped without reporting enumeration completed. A stop the manager
    /// caused itself releases the wait; any other stop fails it, because the observations are partial and
    /// must not be read as a complete snapshot.
    /// </summary>
    public bool TryReportStop(DeviceWatcherStopKind kind) =>
        kind == DeviceWatcherStopKind.Shutdown
            ? completion.TrySetResult()
            : completion.TrySetException(new InvalidOperationException(
                "The device watcher stopped before enumeration completed, so the observed device list is incomplete."));
}
