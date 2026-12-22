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
            && HasMediaLink(model)
            && (model.Category is BluetoothDeviceCategory.Smartphone
                or BluetoothDeviceCategory.Headphones
                or BluetoothDeviceCategory.Speaker
                || model.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
    }

    /// <summary>
    /// Whether Windows holds the link that carries media audio. A phone also has a Low Energy
    /// endpoint, and that one being up says nothing about A2DP.
    /// </summary>
    public static bool HasMediaLink(BluetoothDeviceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var hasClassic = false;
        var hasLowEnergy = false;
        foreach (var endpoint in model.Endpoints)
        {
            if (endpoint.Transport is BluetoothTransport.Classic or BluetoothTransport.DualMode)
            {
                hasClassic = true;
                if (endpoint.IsConnected == true)
                {
                    return true;
                }
            }
            else if (endpoint.Transport == BluetoothTransport.LowEnergy)
            {
                hasLowEnergy = true;
            }
        }

        return !hasClassic && !hasLowEnergy && model.IsConnected;
    }
}
