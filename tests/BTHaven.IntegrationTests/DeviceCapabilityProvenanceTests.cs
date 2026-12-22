using BTHaven.Core.Devices;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

public sealed class DeviceCapabilityProvenanceTests
{
    private static BluetoothDeviceModel Device(
        string name = "Fones da Ana",
        string? containerId = "container-1",
        string? address = "AA:BB:CC:DD:EE:FF",
        BluetoothDeviceCategory category = BluetoothDeviceCategory.Headphones,
        BluetoothCapabilities capabilities = BluetoothCapabilities.MediaAudio,
        bool isPaired = true,
        bool isPresent = true,
        bool isConnected = true,
        string endpointId = "aep:classic",
        bool endpointConnected = true)
    {
        return new BluetoothDeviceModel
        {
            Id = "container:logical-1",
            Name = name,
            ContainerId = containerId,
            Address = address,
            Transport = BluetoothTransport.DualMode,
            Category = category,
            Capabilities = capabilities,
            IsPaired = isPaired,
            IsPresent = isPresent,
            IsConnected = isConnected,
            Endpoints = new[]
            {
                new BluetoothEndpointReference
                {
                    Id = endpointId,
                    Transport = BluetoothTransport.Classic,
                    IsConnected = endpointConnected,
                    IsPresent = true,
                },
            },
        };
    }

    [Fact]
    public void Identical_observations_keep_the_cached_capabilities()
    {
        var device = Device();

        Assert.True(DeviceCapabilityProvenance.IsSame(device, Device()));
    }

    [Fact]
    public void Battery_only_capability_changes_do_not_rerun_discovery()
    {
        var previous = Device(capabilities: BluetoothCapabilities.MediaAudio);
        var current = Device(capabilities: BluetoothCapabilities.MediaAudio | BluetoothCapabilities.Battery);

        Assert.True(DeviceCapabilityProvenance.IsSame(previous, current));
    }

    [Fact]
    public void Media_or_call_eligibility_changes_rerun_discovery()
    {
        var baseline = Device(capabilities: BluetoothCapabilities.MediaAudio);

        Assert.False(DeviceCapabilityProvenance.IsSame(
            baseline, Device(capabilities: BluetoothCapabilities.MediaAudio | BluetoothCapabilities.PhoneCalls)));
        Assert.False(DeviceCapabilityProvenance.IsSame(
            baseline, Device(capabilities: BluetoothCapabilities.Classic)));
    }

    [Fact]
    public void Category_change_reruns_discovery()
    {
        Assert.False(DeviceCapabilityProvenance.IsSame(
            Device(category: BluetoothDeviceCategory.Peripheral),
            Device(category: BluetoothDeviceCategory.Smartphone)));
    }

    [Fact]
    public void Pairing_or_presence_change_reruns_discovery()
    {
        Assert.False(DeviceCapabilityProvenance.IsSame(Device(), Device(isPaired: false)));
        Assert.False(DeviceCapabilityProvenance.IsSame(Device(), Device(isPresent: false)));
    }

    [Fact]
    public void Identity_changes_that_correlation_uses_rerun_discovery()
    {
        var baseline = Device();

        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(containerId: "container-2")));
        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(containerId: null)));
        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(address: "AA:BB:CC:DD:EE:00")));
        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(name: "Fones do Bruno")));
    }

    [Fact]
    public void Identity_case_only_changes_keep_the_cached_capabilities()
    {
        Assert.True(DeviceCapabilityProvenance.IsSame(Device(name: "Fones da Ana"), Device(name: "FONES DA ANA")));
    }

    [Fact]
    public void Endpoint_changes_rerun_discovery()
    {
        var baseline = Device();

        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(endpointId: "aep:le")));
        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(endpointConnected: false)));
        Assert.False(DeviceCapabilityProvenance.IsSame(baseline, Device(isConnected: false)));
    }

    [Fact]
    public void An_update_that_only_refreshes_one_endpoint_is_not_a_connection_change()
    {
        var observedAt = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
        BluetoothDeviceModel Phone(DateTimeOffset classicAt, DateTimeOffset bleAt) => Device() with
        {
            Endpoints =
            [
                new BluetoothEndpointReference { Id = "classic", Transport = BluetoothTransport.Classic, IsConnected = true, IsPresent = true, ObservedAt = classicAt },
                new BluetoothEndpointReference { Id = "ble", Transport = BluetoothTransport.LowEnergy, IsConnected = true, IsPresent = true, ObservedAt = bleAt },
            ],
        };

        Assert.True(DeviceCapabilityProvenance.IsSame(
            Phone(observedAt.AddSeconds(1), observedAt),
            Phone(observedAt.AddSeconds(1), observedAt.AddSeconds(2))));
    }

    [Fact]
    public void Link_changes_alone_keep_the_phone_transport_and_volume_results()
    {
        var baseline = Device();
        Assert.True(DeviceCapabilityProvenance.IsSameExceptConnection(
            baseline, Device(isPresent: false, isConnected: false, endpointId: "aep:le", endpointConnected: false)));
        Assert.False(DeviceCapabilityProvenance.IsSameExceptConnection(baseline, Device(isPaired: false)));
        Assert.False(DeviceCapabilityProvenance.IsSameExceptConnection(baseline, Device(containerId: "container-2")));
        Assert.False(DeviceCapabilityProvenance.IsSameExceptConnection(
            baseline, Device(category: BluetoothDeviceCategory.Smartphone)));
    }

    [Fact]
    public void Connection_comparison_ignores_category_and_identity()
    {
        var previous = Device();
        var current = Device(name: "Renomeado", category: BluetoothDeviceCategory.Speaker);

        Assert.True(DeviceCapabilityProvenance.IsSameConnection(previous, current));
        Assert.False(DeviceCapabilityProvenance.IsSame(previous, current));
    }
}
