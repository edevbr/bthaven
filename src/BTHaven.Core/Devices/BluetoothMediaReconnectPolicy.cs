namespace BTHaven.Core.Devices;

/// <summary>
/// Decides when an explicit, persisted A2DP reconnect request may arm the reconnect loop.
/// A stored id alone is never enough: arming requires a connected, media-eligible device and a
/// target that the current discovery already confirmed, so a stale preference cannot open a
/// connection by itself and the loop keeps its identity from live evidence.
/// </summary>
public static class BluetoothMediaReconnectPolicy
{
    public static bool ShouldArm(bool requested, BluetoothDeviceModel? device, string? confirmedTargetId)
    {
        if (!requested || device is null || string.IsNullOrWhiteSpace(confirmedTargetId))
        {
            return false;
        }

        return BluetoothMediaEligibility.SupportsMediaToggle(device);
    }
}
