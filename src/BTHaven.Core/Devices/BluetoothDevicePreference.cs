namespace BTHaven.Core.Devices;

/// <summary>
/// Local, display-only preference for one device. Identity and correlation keep using the real
/// device id: an alias never replaces it, is never written to the logs, and none of these values
/// take part in the diagnostics export.
/// </summary>
public sealed record BluetoothDevicePreference
{
    public static readonly BluetoothDevicePreference None = new();

    public bool IsPinned { get; init; }
    public bool IsFavorite { get; init; }

    /// <summary>Explicit, per-device A2DP reconnect request. Off unless the user asked for it.</summary>
    public bool AutoReconnect { get; init; }

    public string? Alias { get; init; }

    public bool IsEmpty => !IsPinned && !IsFavorite && !AutoReconnect && string.IsNullOrWhiteSpace(Alias);

    /// <summary>Display-only name: the alias when one was set, otherwise the observed name.</summary>
    public string DisplayName(string observedName)
    {
        ArgumentNullException.ThrowIfNull(observedName);
        return string.IsNullOrWhiteSpace(Alias) ? observedName : Alias;
    }
}
