namespace BTHaven.Core.Devices;

[Flags]
public enum BluetoothCapabilities
{
    None = 0,
    MediaAudio = 1 << 0,
    PhoneCalls = 1 << 1,
    Ble = 1 << 2,
    Classic = 1 << 3,
    Battery = 1 << 4,
    Gatt = 1 << 5,
}

public enum BluetoothTransport
{
    Unknown,
    Classic,
    LowEnergy,
    DualMode,
}

public enum BluetoothDeviceCategory
{
    Unknown,
    Smartphone,
    Headphones,
    Speaker,
    Mouse,
    Keyboard,
    Controller,
    Peripheral,
    Other,
}

public sealed record BluetoothEndpointReference
{
    public required string Id { get; init; }
    public required BluetoothTransport Transport { get; init; }
    public string? ContainerId { get; init; }
    public string? Address { get; init; }
    public bool? IsConnected { get; init; }
    public bool? IsPresent { get; init; }
    public DateTimeOffset ObservedAt { get; init; }

    /// <summary>
    /// When this process saw the endpoint become connected. Null while it is disconnected or when it
    /// was already connected the first time it was observed.
    /// </summary>
    public DateTimeOffset? ConnectedAt { get; init; }
}

public static class BluetoothEndpointSelection
{
    /// <summary>
    /// The endpoint that represents the device's connection. The choice depends only on state and
    /// identity, never on which endpoint was updated last, so a property update cannot look like a
    /// connection change.
    /// </summary>
    public static BluetoothEndpointReference? SelectPreferredConnection(BluetoothDeviceModel device)
    {
        ArgumentNullException.ThrowIfNull(device);

        return device.Endpoints
            .OrderByDescending(endpoint => endpoint.IsConnected == true)
            .ThenByDescending(endpoint => endpoint.IsPresent == true)
            .ThenBy(endpoint => endpoint.Transport)
            .ThenBy(endpoint => endpoint.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    /// <summary>
    /// The Low Energy endpoint a GATT query may use, or null when none has its own link up. A device
    /// connected only over Classic has none: querying it would make Windows open an LE link.
    /// </summary>
    public static BluetoothEndpointReference? SelectGatt(BluetoothDeviceModel device)
    {
        ArgumentNullException.ThrowIfNull(device);

        return device.Endpoints
            .Where(endpoint => !string.IsNullOrWhiteSpace(endpoint.Id)
                && endpoint.IsConnected == true
                && endpoint.Transport is BluetoothTransport.LowEnergy or BluetoothTransport.DualMode)
            .OrderBy(endpoint => endpoint.Transport == BluetoothTransport.LowEnergy ? 0 : 1)
            .ThenBy(endpoint => endpoint.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static IReadOnlyList<BluetoothEndpointReference> SelectBatteryPropertyEndpoints(BluetoothDeviceModel device)
    {
        ArgumentNullException.ThrowIfNull(device);

        return device.Endpoints
            .Where(endpoint => !string.IsNullOrWhiteSpace(endpoint.Id))
            .OrderBy(endpoint => endpoint.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(endpoint => endpoint.Transport)
            .ToArray();
    }
}

public sealed record BluetoothDeviceModel
{
    public required string Id { get; init; }
    public string? ContainerId { get; init; }
    public required string Name { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Address { get; init; }
    public BluetoothTransport Transport { get; init; }
    public BluetoothDeviceCategory Category { get; init; }
    public bool IsPaired { get; init; }
    public bool IsConnected { get; init; }
    public bool IsPresent { get; init; }
    public int? Rssi { get; init; }
    public Battery.BatteryState? Battery { get; init; }
    public BluetoothCapabilities Capabilities { get; init; }
    public IReadOnlyList<BluetoothEndpointReference> Endpoints { get; init; } = [];
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public DateTimeOffset LastUpdated { get; init; } = DateTimeOffset.UtcNow;
}

public enum BluetoothDeviceFilter
{
    All,
    Connected,
    Paired,
    Ble,
    Classic,
    Audio,
    Smartphones,
    Peripherals,
}

public enum BluetoothDeviceChangeKind
{
    Added,
    Updated,
    Removed,
}

public sealed record BluetoothDeviceChange
{
    public required BluetoothDeviceChangeKind Kind { get; init; }
    public required string DeviceId { get; init; }
    public string? EndpointId { get; init; }
    public BluetoothDeviceModel? Device { get; init; }
}
