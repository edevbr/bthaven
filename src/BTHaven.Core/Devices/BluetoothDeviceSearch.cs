namespace BTHaven.Core.Devices;

/// <summary>
/// Local search and ordering for the device list. The query is matched against the observed name,
/// the display-only alias, the real id and the address, and it is never logged or persisted here.
/// Ordering is deterministic: pinned first, then connected, then the display name, then the real
/// id, so two runs over the same observations always produce the same list.
/// </summary>
public static class BluetoothDeviceSearch
{
    public static bool Matches(BluetoothDeviceModel device, BluetoothDevicePreference preference, string? query)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(preference);

        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var term = query.Trim();
        return Contains(device.Name, term)
            || Contains(device.Address, term)
            || Contains(device.Id, term)
            || Contains(device.ContainerId, term)
            || Contains(preference.Alias, term);
    }

    public static IReadOnlyList<BluetoothDeviceModel> Order(
        IEnumerable<BluetoothDeviceModel> devices,
        BluetoothDevicePreferenceBook preferences)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(preferences);

        return devices
            .OrderByDescending(device => preferences.IsPinned(device.Id))
            .ThenByDescending(device => device.IsConnected)
            .ThenBy(device => preferences.For(device.Id).DisplayName(device.Name), StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool Contains(string? value, string term) =>
        value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);
}
