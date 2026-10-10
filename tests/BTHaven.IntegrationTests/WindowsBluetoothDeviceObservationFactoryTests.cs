using BTHaven.Core.Devices;
using BTHaven.Windows.Bluetooth;

namespace BTHaven.IntegrationTests;

public sealed class WindowsBluetoothDeviceObservationFactoryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseCategory_returns_unknown_for_missing_text(string? text)
    {
        Assert.Equal(BluetoothDeviceCategory.Unknown, WindowsBluetoothDeviceObservationFactory.ParseCategory(text));
    }

    [Theory]
    [InlineData("Headphones", BluetoothDeviceCategory.Headphones)]
    [InlineData("Wireless Headset", BluetoothDeviceCategory.Headphones)]
    [InlineData("Earbuds Pro", BluetoothDeviceCategory.Headphones)]
    [InlineData("Portable Speaker", BluetoothDeviceCategory.Speaker)]
    [InlineData("Audio.Hifi", BluetoothDeviceCategory.Speaker)]
    [InlineData("Smartphone", BluetoothDeviceCategory.Smartphone)]
    [InlineData("Phone", BluetoothDeviceCategory.Smartphone)]
    [InlineData("Mobile device", BluetoothDeviceCategory.Smartphone)]
    [InlineData("Mouse", BluetoothDeviceCategory.Mouse)]
    [InlineData("Keyboard", BluetoothDeviceCategory.Keyboard)]
    [InlineData("Keypad", BluetoothDeviceCategory.Keyboard)]
    [InlineData("Game Controller", BluetoothDeviceCategory.Controller)]
    [InlineData("Gamepad", BluetoothDeviceCategory.Controller)]
    [InlineData("Peripheral", BluetoothDeviceCategory.Peripheral)]
    [InlineData("Printer", BluetoothDeviceCategory.Unknown)]
    public void ParseCategory_maps_each_keyword_group_to_its_category(string text, BluetoothDeviceCategory expected)
    {
        Assert.Equal(expected, WindowsBluetoothDeviceObservationFactory.ParseCategory(text));
    }

    [Fact]
    public void ParseCategory_is_case_insensitive()
    {
        Assert.Equal(BluetoothDeviceCategory.Headphones, WindowsBluetoothDeviceObservationFactory.ParseCategory("HEADSET"));
    }

    [Theory]
    [InlineData("phone headset", BluetoothDeviceCategory.Headphones)]
    [InlineData("audio phone", BluetoothDeviceCategory.Speaker)]
    [InlineData("mobile mouse", BluetoothDeviceCategory.Smartphone)]
    [InlineData("mouse keyboard", BluetoothDeviceCategory.Mouse)]
    [InlineData("keyboard controller", BluetoothDeviceCategory.Keyboard)]
    [InlineData("controller peripheral", BluetoothDeviceCategory.Controller)]
    public void ParseCategory_prefers_the_earlier_group_when_several_keywords_match(
        string text,
        BluetoothDeviceCategory expected)
    {
        Assert.Equal(expected, WindowsBluetoothDeviceObservationFactory.ParseCategory(text));
    }
}
