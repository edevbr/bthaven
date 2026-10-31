using BTHaven.Core.Devices;

namespace BTHaven.Core.Tests;

public sealed class BluetoothMediaReconnectPolicyTests
{
    [Fact]
    public void A_stored_request_alone_never_arms_the_loop()
    {
        var device = Device();

        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: false, device, "aep:target"));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device, confirmedTargetId: null));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device, confirmedTargetId: "   "));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device: null, "aep:target"));
    }

    [Fact]
    public void Arming_requires_a_present_media_eligible_device_with_a_confirmed_target()
    {
        Assert.True(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, Device(), "aep:target"));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, Device(isPresent: false), "aep:target"));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, Device(isPaired: false), "aep:target"));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(
            requested: true,
            Device(category: BluetoothDeviceCategory.Mouse, capabilities: BluetoothCapabilities.None),
            "aep:target"));
    }

    [Fact]
    public void Eligibility_rule_is_the_same_one_the_row_switch_uses()
    {
        Assert.True(BluetoothMediaEligibility.SupportsMediaToggle(Device()));
        Assert.True(BluetoothMediaEligibility.SupportsMediaToggle(
            Device(category: BluetoothDeviceCategory.Unknown, capabilities: BluetoothCapabilities.MediaAudio)));
        Assert.False(BluetoothMediaEligibility.SupportsMediaToggle(
            Device(category: BluetoothDeviceCategory.Unknown, capabilities: BluetoothCapabilities.None)));
    }

    [Fact]
    public void A_present_device_the_system_has_not_connected_is_not_eligible()
    {
        var device = Device(isConnected: false);

        Assert.False(BluetoothMediaEligibility.SupportsMediaToggle(device));
        Assert.False(BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device, "target"));
    }

    private static BluetoothDeviceModel Device(
        bool isPaired = true,
        bool isPresent = true,
        bool isConnected = true,
        BluetoothDeviceCategory category = BluetoothDeviceCategory.Headphones,
        BluetoothCapabilities capabilities = BluetoothCapabilities.MediaAudio) =>
        new()
        {
            Id = "container:logical-1",
            Name = "Fones da Ana",
            Transport = BluetoothTransport.DualMode,
            Category = category,
            Capabilities = capabilities,
            IsPaired = isPaired,
            IsPresent = isPresent,
            IsConnected = isConnected,
        };
}
