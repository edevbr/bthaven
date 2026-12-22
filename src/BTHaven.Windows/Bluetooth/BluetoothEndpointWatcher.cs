using BTHaven.Core.Devices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace BTHaven.Windows.Bluetooth;

/// <summary>
/// The paired endpoints of one transport as Windows reports them. Added and Updated hand over a
/// reader instead of a value, so a property that cannot be read fails inside the manager's handler.
/// </summary>
internal interface IBluetoothEndpointWatcher
{
    event Action<string, Func<BluetoothDeviceObservation>>? Added;
    event Action<string, Func<BluetoothDeviceObservation, BluetoothDeviceObservation>>? Updated;
    event Action<string>? Removed;
    event Action? EnumerationCompleted;
    event Action? Stopped;

    DeviceWatcherStatus Status { get; }

    void Start();

    void Stop();
}

internal sealed class WindowsBluetoothEndpointWatcher : IBluetoothEndpointWatcher
{
    // SignalStrength is left out on purpose: asking for it can keep Windows scanning and raises an
    // update per advertisement. The on-demand inspection reads it instead.
    private static readonly IReadOnlyList<string> RequestedProperties =
    [
        WindowsDevicePropertyNames.IsConnected,
        WindowsDevicePropertyNames.IsPaired,
        WindowsDevicePropertyNames.IsPresent,
        WindowsDevicePropertyNames.DeviceAddress,
        WindowsDevicePropertyNames.Manufacturer,
        WindowsDevicePropertyNames.ModelName,
        WindowsDevicePropertyNames.ContainerId,
        WindowsDevicePropertyNames.Category,
        WindowsDevicePropertyNames.BatteryLife,
        WindowsDevicePropertyNames.BatteryPlusCharging,
        WindowsDevicePropertyNames.ChargingState,
    ];

    private readonly DeviceWatcher watcher;

    private WindowsBluetoothEndpointWatcher(DeviceWatcher watcher, BluetoothTransport transport)
    {
        this.watcher = watcher;
        watcher.Added += (_, device) => Added?.Invoke(
            device.Id,
            () => WindowsBluetoothDeviceObservationFactory.FromDeviceInformation(device, transport));
        watcher.Updated += (_, update) => Updated?.Invoke(
            update.Id,
            previous => WindowsBluetoothDeviceObservationFactory.FromUpdate(previous, update));
        watcher.Removed += (_, update) => Removed?.Invoke(update.Id);
        watcher.EnumerationCompleted += (_, _) => EnumerationCompleted?.Invoke();
        watcher.Stopped += (_, _) => Stopped?.Invoke();
    }

    public event Action<string, Func<BluetoothDeviceObservation>>? Added;
    public event Action<string, Func<BluetoothDeviceObservation, BluetoothDeviceObservation>>? Updated;
    public event Action<string>? Removed;
    public event Action? EnumerationCompleted;
    public event Action? Stopped;

    public DeviceWatcherStatus Status => watcher.Status;

    public static IBluetoothEndpointWatcher Create(BluetoothTransport transport) =>
        new WindowsBluetoothEndpointWatcher(
            DeviceInformation.CreateWatcher(
                transport == BluetoothTransport.Classic
                    ? BluetoothDevice.GetDeviceSelectorFromPairingState(true)
                    : BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                RequestedProperties),
            transport);

    public void Start() => watcher.Start();

    public void Stop() => watcher.Stop();
}
