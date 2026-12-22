namespace BTHaven.Core.Devices;

public sealed record BluetoothDeviceObservation
{
    public required string Id { get; init; }
    public string? ContainerId { get; init; }
    public required string Name { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Address { get; init; }
    public BluetoothTransport Transport { get; init; }
    public BluetoothDeviceCategory Category { get; init; }
    public IReadOnlyList<BluetoothDeviceCategory> Categories { get; init; } = [];
    public bool? IsPaired { get; init; }
    public bool? IsConnected { get; init; }
    public bool? IsPresent { get; init; }
    public int? Rssi { get; init; }
    public BluetoothCapabilities Capabilities { get; init; }
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ConnectedAt { get; init; }
}

public static class BluetoothDeviceIdentity
{
    public static string GetLogicalId(BluetoothDeviceObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        var containerId = NormalizeIdentifier(observation.ContainerId);
        if (containerId.Length > 0)
        {
            return $"container:{containerId}";
        }

        var address = NormalizeAddress(observation.Address);
        if (address.Length > 0)
        {
            return $"address:{address}";
        }

        return $"endpoint:{observation.Transport}:{observation.Id}";
    }

    public static string NormalizeAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return string.Empty;
        }

        var normalized = address.Trim().Replace(":", string.Empty).Replace("-", string.Empty);
        // A malformed property must not collapse unrelated endpoints into one device.
        return normalized.Length == 12 && normalized.All(char.IsAsciiHexDigit)
            ? normalized.ToUpperInvariant()
            : string.Empty;
    }

    private static string NormalizeIdentifier(string? identifier) =>
        identifier?.Trim().ToUpperInvariant() ?? string.Empty;
}

public static class BluetoothDeviceProjection
{
    public static BluetoothDeviceModel ToModel(BluetoothDeviceObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        // The reported list is evidence and outranks the single scalar, which an adapter may have
        // derived from the device name or resolved from one value only.
        var reportedCategory = SelectPrimaryCategory(observation.Categories);
        return new BluetoothDeviceModel
        {
            Id = BluetoothDeviceIdentity.GetLogicalId(observation),
            ContainerId = observation.ContainerId,
            Name = observation.Name,
            Manufacturer = observation.Manufacturer,
            Model = observation.Model,
            Address = observation.Address,
            Transport = observation.Transport,
            Category = reportedCategory != BluetoothDeviceCategory.Unknown
                ? reportedCategory
                : observation.Category,
            IsPaired = observation.IsPaired ?? false,
            IsConnected = observation.IsConnected ?? false,
            IsPresent = observation.IsPresent ?? false,
            Rssi = observation.Rssi,
            Capabilities = ProjectCapabilities(observation.Capabilities, observation.Categories),
            Endpoints =
            [
                new BluetoothEndpointReference
                {
                    Id = observation.Id,
                    Transport = observation.Transport,
                    ContainerId = observation.ContainerId,
                    Address = observation.Address,
                    IsConnected = observation.IsConnected,
                    IsPresent = observation.IsPresent,
                    ObservedAt = observation.ObservedAt,
                    ConnectedAt = observation.ConnectedAt,
                },
            ],
            Services = observation.Services,
            Profiles = observation.Profiles,
            LastUpdated = observation.ObservedAt,
        };
    }

    /// <summary>
    /// Adds <see cref="BluetoothCapabilities.MediaAudio"/> when Windows itself reported an
    /// audio device category for the observation.
    /// </summary>
    /// <remarks>
    /// Only <see cref="BluetoothDeviceObservation.Categories"/> is trusted. That list is filled
    /// from the Windows AEP category property, whereas the single
    /// <see cref="BluetoothDeviceObservation.Category"/> may be derived from the device name by an
    /// adapter, so a name guess must never widen the filter. <see
    /// cref="BluetoothCapabilities.PhoneCalls"/> is deliberately never inferred: no observed
    /// category, profile or public API result in this product proves a call profile.
    /// </remarks>
    public static BluetoothCapabilities ProjectCapabilities(
        BluetoothCapabilities observed,
        IEnumerable<BluetoothDeviceCategory> reportedCategories)
    {
        ArgumentNullException.ThrowIfNull(reportedCategories);

        return reportedCategories.Any(IsAudioCategory)
            ? observed | BluetoothCapabilities.MediaAudio
            : observed;
    }

    /// <summary>
    /// Chooses the single category of a device when Windows reported more than one observed category.
    /// </summary>
    /// <remarks>
    /// Windows reports every applicable AEP category, and a paired smartphone commonly carries both an
    /// audio category (A2DP) and a phone category, sometimes across different endpoints of the same
    /// logical device. Taking the first reported value would depend on the order inside the property,
    /// which would demote the phone to a speaker and hide it from the smartphone filter and the HFP
    /// gate. Precedence is explicit for that reason: phone evidence wins. It only orders categories
    /// that were actually observed, so it never invents one, and
    /// <see cref="BluetoothCapabilities.MediaAudio"/> keeps coming from the audio categories
    /// themselves rather than from this choice.
    /// </remarks>
    public static BluetoothDeviceCategory SelectPrimaryCategory(
        IEnumerable<BluetoothDeviceCategory> reportedCategories)
    {
        ArgumentNullException.ThrowIfNull(reportedCategories);

        // One pass keeps the reported order for equal precedence and avoids sorting a list that is
        // never longer than the handful of categories Windows reports for one device. Unknown ranks
        // below every known category, so it is returned only when nothing else was reported.
        var primary = BluetoothDeviceCategory.Unknown;
        var primaryPrecedence = int.MaxValue;
        foreach (var category in reportedCategories)
        {
            var precedence = CategoryPrecedence(category);
            if (precedence < primaryPrecedence)
            {
                primaryPrecedence = precedence;
                primary = category;
            }
        }

        return primary;
    }

    private static int CategoryPrecedence(BluetoothDeviceCategory category) => category switch
    {
        BluetoothDeviceCategory.Smartphone => 0,
        BluetoothDeviceCategory.Headphones => 1,
        BluetoothDeviceCategory.Speaker => 2,
        BluetoothDeviceCategory.Controller => 3,
        BluetoothDeviceCategory.Keyboard => 4,
        BluetoothDeviceCategory.Mouse => 5,
        BluetoothDeviceCategory.Peripheral => 6,
        BluetoothDeviceCategory.Other => 7,
        _ => 8,
    };

    private static bool IsAudioCategory(BluetoothDeviceCategory category) =>
        category is BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Speaker;
}

public static class BluetoothDeviceFilterMatcher
{
    public static bool Matches(BluetoothDeviceModel device, BluetoothDeviceFilter filter)
    {
        ArgumentNullException.ThrowIfNull(device);

        return filter switch
        {
            BluetoothDeviceFilter.All => true,
            BluetoothDeviceFilter.Connected => device.IsConnected,
            BluetoothDeviceFilter.Paired => device.IsPaired,
            BluetoothDeviceFilter.Ble => device.Transport is BluetoothTransport.LowEnergy or BluetoothTransport.DualMode,
            BluetoothDeviceFilter.Classic => device.Transport is BluetoothTransport.Classic or BluetoothTransport.DualMode,
            BluetoothDeviceFilter.Audio => (device.Capabilities & (BluetoothCapabilities.MediaAudio | BluetoothCapabilities.PhoneCalls)) != 0,
            BluetoothDeviceFilter.Smartphones => device.Category == BluetoothDeviceCategory.Smartphone,
            BluetoothDeviceFilter.Peripherals => device.Category is BluetoothDeviceCategory.Mouse
                or BluetoothDeviceCategory.Keyboard
                or BluetoothDeviceCategory.Controller
                or BluetoothDeviceCategory.Peripheral,
            _ => false,
        };
    }
}
