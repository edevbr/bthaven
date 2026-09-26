using BTHaven.Core.Devices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;


namespace BTHaven.Windows.Bluetooth;

internal static class WindowsBluetoothDeviceObservationFactory
{
    public static BluetoothDeviceObservation FromDeviceInformation(DeviceInformation device, BluetoothTransport transport)
    {
        ArgumentNullException.ThrowIfNull(device);
        return FromProperties(
            device.Id,
            device.Name,
            device.Properties,
            transport,
            device.Pairing?.IsPaired);
    }

    public static BluetoothDeviceObservation FromUpdate(
        BluetoothDeviceObservation previous,
        DeviceInformationUpdate update)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(update);

        var properties = update.Properties;
        // Every category a reported value names stays in the evidence list, so an audio category is
        // not lost when the same value also names the phone category.
        var categories = WindowsDevicePropertyReader.Strings(properties, WindowsDevicePropertyNames.Category)
            .SelectMany(BluetoothDeviceCategoryText.Detect)
            .Distinct()
            .ToArray();

        var category = BluetoothDeviceProjection.SelectPrimaryCategory(categories);
        return previous with
        {
            ContainerId = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.ContainerId) ?? previous.ContainerId,
            Manufacturer = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.Manufacturer) ?? previous.Manufacturer,
            Model = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.ModelName) ?? previous.Model,
            Address = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.DeviceAddress) ?? previous.Address,
            IsPaired = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsPaired) ?? previous.IsPaired,
            IsConnected = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsConnected) ?? previous.IsConnected,
            IsPresent = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsPresent) ?? previous.IsPresent,
            Rssi = WindowsDevicePropertyReader.Int32(properties, WindowsDevicePropertyNames.SignalStrength) ?? previous.Rssi,
            Category = category == BluetoothDeviceCategory.Unknown ? previous.Category : category,
            Categories = categories.Length == 0 ? previous.Categories : categories,
            Capabilities = AddBatteryCapability(previous.Capabilities, properties),
            ObservedAt = DateTimeOffset.UtcNow,
        };
    }

    private static BluetoothDeviceObservation FromProperties(
        string id,
        string name,
        IReadOnlyDictionary<string, object> properties,
        BluetoothTransport transport,
        bool? pairingState)
    {
        // Every category a reported value names stays in the evidence list, so an audio category is
        // not lost when the same value also names the phone category.
        var categories = WindowsDevicePropertyReader.Strings(properties, WindowsDevicePropertyNames.Category)
            .SelectMany(BluetoothDeviceCategoryText.Detect)
            .Distinct()
            .ToArray();
        // A device that reports both an audio category and a phone category (a smartphone) must stay
        // categorized as a smartphone, whatever order Windows listed the categories in. The name is
        // only consulted when Windows reported no category at all.
        var category = BluetoothDeviceProjection.SelectPrimaryCategory(categories);
        if (category == BluetoothDeviceCategory.Unknown)
        {
            category = BluetoothDeviceCategoryText.FromDeviceName(name);
        }

        var capabilities = transport switch
        {
            BluetoothTransport.Classic => BluetoothCapabilities.Classic,
            BluetoothTransport.LowEnergy => BluetoothCapabilities.Ble,
            BluetoothTransport.DualMode => BluetoothCapabilities.Classic | BluetoothCapabilities.Ble,
            _ => BluetoothCapabilities.None,
        };
        capabilities = AddBatteryCapability(capabilities, properties);

        return new BluetoothDeviceObservation
        {
            Id = id,
            ContainerId = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.ContainerId),
            Name = string.IsNullOrWhiteSpace(name) ? "Bluetooth device" : name,
            Manufacturer = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.Manufacturer),
            Model = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.ModelName),
            Address = WindowsDevicePropertyReader.String(properties, WindowsDevicePropertyNames.DeviceAddress),
            Transport = transport,
            Category = category,
            Categories = categories,
            IsPaired = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsPaired) ?? pairingState,
            IsConnected = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsConnected),
            IsPresent = WindowsDevicePropertyReader.Bool(properties, WindowsDevicePropertyNames.IsPresent),
            Rssi = WindowsDevicePropertyReader.Int32(properties, WindowsDevicePropertyNames.SignalStrength),
            Capabilities = capabilities,
            ObservedAt = DateTimeOffset.UtcNow,
        };
    }

    private static BluetoothCapabilities AddBatteryCapability(
        BluetoothCapabilities capabilities,
        IReadOnlyDictionary<string, object> properties)
    {
        return WindowsDevicePropertyReader.Contains(properties, WindowsDevicePropertyNames.BatteryLife)
            || WindowsDevicePropertyReader.Contains(properties, WindowsDevicePropertyNames.BatteryPlusCharging)
            ? capabilities | BluetoothCapabilities.Battery
            : capabilities;
    }
}
