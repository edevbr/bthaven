using BTHaven.Core.Devices;

namespace BTHaven.Core.Tests;

public sealed class BluetoothDeviceSearchTests
{
    [Fact]
    public void Search_matches_name_alias_id_address_and_container_locally()
    {
        var device = Device(id: "container:logical-1", name: "Fones da Ana", address: "AA:BB:CC:DD:EE:FF", containerId: "container-1");
        var preference = new BluetoothDevicePreference { Alias = "Sala de estar" };

        Assert.True(BluetoothDeviceSearch.Matches(device, preference, null));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "   "));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "fones"));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "SALA"));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "logical-1"));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "aa:bb"));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "container-1"));
        Assert.False(BluetoothDeviceSearch.Matches(device, preference, "teclado"));
    }

    [Fact]
    public void Search_still_matches_the_real_identity_when_an_alias_is_set()
    {
        var device = Device(id: "container:logical-1", name: "WH-1000XM4");
        var preference = new BluetoothDevicePreference { Alias = "Meu fone" };

        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "wh-1000"));
        Assert.True(BluetoothDeviceSearch.Matches(device, preference, "meu fone"));
    }

    [Fact]
    public void Order_puts_pinned_devices_first_and_keeps_the_remaining_criteria()
    {
        var devices = new[]
        {
            Device(id: "device-a", name: "Alpha", isConnected: false),
            Device(id: "device-b", name: "Beta", isConnected: true),
            Device(id: "device-c", name: "Zulu", isConnected: false),
        };
        var preferences = BluetoothDevicePreferenceBook.Empty.TogglePinned("device-c");

        var ordered = BluetoothDeviceSearch.Order(devices, preferences);

        Assert.Equal(new[] { "device-c", "device-b", "device-a" }, ordered.Select(device => device.Id));
    }

    [Fact]
    public void Order_is_deterministic_and_uses_the_display_name_inside_a_pinned_group()
    {
        var devices = new[]
        {
            Device(id: "device-2", name: "Beta"),
            Device(id: "device-1", name: "Zulu"),
            Device(id: "device-3", name: "Alpha"),
        };
        var preferences = BluetoothDevicePreferenceBook.Empty
            .TogglePinned("device-2")
            .WithAlias("device-3", "Zzz");

        var first = BluetoothDeviceSearch.Order(devices, preferences);
        var second = BluetoothDeviceSearch.Order(devices.Reverse().ToArray(), preferences);

        // Pinned first, then the display name: "Zulu" (device-1) sorts before "Zzz" (device-3),
        // while the observed name would have put "Alpha" (device-3) first.
        Assert.Equal(new[] { "device-2", "device-1", "device-3" }, first.Select(device => device.Id));
        Assert.Equal(first.Select(device => device.Id), second.Select(device => device.Id));
    }

    [Fact]
    public void Order_falls_back_to_the_real_id_when_names_collide()
    {
        var devices = new[]
        {
            Device(id: "device-b", name: "Fone"),
            Device(id: "device-a", name: "Fone"),
        };

        var ordered = BluetoothDeviceSearch.Order(devices, BluetoothDevicePreferenceBook.Empty);

        Assert.Equal(new[] { "device-a", "device-b" }, ordered.Select(device => device.Id));
    }

    private static BluetoothDeviceModel Device(
        string id,
        string name,
        string? address = null,
        string? containerId = null,
        bool isConnected = true,
        bool isPaired = true,
        bool isPresent = true) =>
        new()
        {
            Id = id,
            Name = name,
            Address = address,
            ContainerId = containerId,
            Transport = BluetoothTransport.DualMode,
            Category = BluetoothDeviceCategory.Headphones,
            Capabilities = BluetoothCapabilities.MediaAudio,
            IsConnected = isConnected,
            IsPaired = isPaired,
            IsPresent = isPresent,
        };
}
