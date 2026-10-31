namespace BTHaven.Core.Devices;

/// <summary>
/// Media eligibility of a device, derived from observations only (pairing, presence, connection,
/// category and the media capability bit). It is the single rule shared by the row switch and the
/// reconnect policy so both surfaces agree on what can be asked for. Connection is required because
/// opening A2DP to a phone Windows has not connected makes the PC call the phone, and the app must
/// not initiate Bluetooth connections.
/// </summary>
public static class BluetoothMediaEligibility
{
    public static bool SupportsMediaToggle(BluetoothDeviceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.IsPaired
            && model.IsPresent
            && model.IsConnected
            && (model.Category is BluetoothDeviceCategory.Smartphone
                or BluetoothDeviceCategory.Headphones
                or BluetoothDeviceCategory.Speaker
                || model.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
    }
}
