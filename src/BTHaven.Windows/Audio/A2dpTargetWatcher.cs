using BTHaven.Windows.Diagnostics;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace BTHaven.Windows.Audio;

// Follows the official A2DP selector: a phone's audio target can appear long after pairing (or
// after the radio comes up at logon), and no inventory event announces it.
public sealed class A2dpTargetWatcher : IDisposable
{
    private readonly IWindowsDiagnosticLogger logger;
    private DeviceWatcher? watcher;

    public A2dpTargetWatcher(IWindowsDiagnosticLogger? logger = null) =>
        this.logger = logger ?? NullDiagnosticLogger.Instance;

    public event Action? TargetsChanged;

    public void Start()
    {
        if (watcher is not null)
        {
            return;
        }

        try
        {
            watcher = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector());
            watcher.Added += OnAdded;
            watcher.Removed += OnRemoved;
            watcher.Updated += OnUpdated;
            watcher.Start();
        }
        catch (Exception exception)
        {
            logger.Error("A2DP.TargetWatcher.Failed", exception);
            Dispose();
        }
    }

    public void Dispose()
    {
        if (watcher is not { } current)
        {
            return;
        }

        watcher = null;
        current.Added -= OnAdded;
        current.Removed -= OnRemoved;
        current.Updated -= OnUpdated;
        if (current.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
        {
            current.Stop();
        }
    }

    private void OnAdded(DeviceWatcher sender, DeviceInformation device) => TargetsChanged?.Invoke();

    private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate update) => TargetsChanged?.Invoke();

    // Subscribed only because a watcher without an Updated handler does not report later changes.
    private void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
    {
    }
}
