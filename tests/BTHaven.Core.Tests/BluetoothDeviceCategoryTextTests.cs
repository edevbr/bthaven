using BTHaven.Core.Devices;

namespace BTHaven.Core.Tests;

public sealed class BluetoothDeviceCategoryTextTests
{
    [Fact]
    public void A_reported_value_that_names_audio_and_phone_keeps_both_categories()
    {
        // The evidence list keeps the audio category even when the same value names the phone, so the
        // media capability survives; only the category shown for the device is resolved by precedence.
        Assert.Equal(
            [BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Smartphone],
            BluetoothDeviceCategoryText.Detect("Audio.Phone"));

        Assert.Equal(
            BluetoothDeviceCategory.Smartphone,
            BluetoothDeviceProjection.SelectPrimaryCategory(BluetoothDeviceCategoryText.Detect("Audio.Phone")));
    }

    [Fact]
    public void A_reported_value_naming_a_single_category_keeps_that_category()
    {
        Assert.Equal([BluetoothDeviceCategory.Speaker], BluetoothDeviceCategoryText.Detect("Audio.Speaker"));
        // The value names both the audio and the headphone wording, so both stay as evidence.
        Assert.Equal(
            [BluetoothDeviceCategory.Headphones, BluetoothDeviceCategory.Speaker],
            BluetoothDeviceCategoryText.Detect("Audio.Headphone"));
        Assert.Equal([BluetoothDeviceCategory.Mouse], BluetoothDeviceCategoryText.Detect("HID.Mouse"));
    }

    [Fact]
    public void Audio_wording_is_not_read_as_phone_evidence()
    {
        // "headphone" and "earphone" contain "phone", which is audio evidence and not phone evidence.
        Assert.Equal([BluetoothDeviceCategory.Headphones], BluetoothDeviceCategoryText.Detect("Wireless earphone"));
        Assert.Equal(
            [BluetoothDeviceCategory.Headphones, BluetoothDeviceCategory.Smartphone],
            BluetoothDeviceCategoryText.Detect("Headphone.Phone"));
        // A fused value that names both vocabularies keeps both categories, whatever the casing.
        Assert.Equal(
            [BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Smartphone],
            BluetoothDeviceCategoryText.Detect("Speakerphone"));
        Assert.Equal(
            [BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Smartphone],
            BluetoothDeviceCategoryText.Detect("SPEAKERPHONE"));
    }

    [Fact]
    public void Device_name_guesses_keep_the_first_detected_category()
    {
        // A product name is a weak signal, so "Speakerphone" keeps resolving to the speaker it always
        // did; the phone wording in it is not treated as reported phone evidence.
        Assert.Equal(BluetoothDeviceCategory.Speaker, BluetoothDeviceCategoryText.FromDeviceName("Anker Speakerphone"));
        Assert.Equal(BluetoothDeviceCategory.Headphones, BluetoothDeviceCategoryText.FromDeviceName("Wireless earbuds"));
        Assert.Equal(BluetoothDeviceCategory.Unknown, BluetoothDeviceCategoryText.FromDeviceName("Redmi Note 12"));
    }

    [Fact]
    public void Text_without_known_wording_detects_nothing()
    {
        Assert.Empty(BluetoothDeviceCategoryText.Detect(null));
        Assert.Empty(BluetoothDeviceCategoryText.Detect("   "));
        Assert.Equal(
            BluetoothDeviceCategory.Unknown,
            BluetoothDeviceProjection.SelectPrimaryCategory(BluetoothDeviceCategoryText.Detect("Video.Camera")));
        Assert.Equal(BluetoothDeviceCategory.Unknown, BluetoothDeviceCategoryText.FromDeviceName(null));
    }

    [Fact]
    public void Detection_lists_every_named_category_in_vocabulary_order()
    {
        Assert.Equal(
            [BluetoothDeviceCategory.Smartphone, BluetoothDeviceCategory.Mouse],
            BluetoothDeviceCategoryText.Detect("mouse mobile"));
    }

    [Theory]
    [InlineData("Wireless earphone", BluetoothDeviceCategory.Headphones)]
    [InlineData("Headphone.Phone", BluetoothDeviceCategory.Headphones)]
    [InlineData("headphoneheadphone phone", BluetoothDeviceCategory.Headphones)]
    [InlineData("xphone", BluetoothDeviceCategory.Smartphone)]
    [InlineData("mouse mobile", BluetoothDeviceCategory.Smartphone)]
    [InlineData("HID.Mouse", BluetoothDeviceCategory.Mouse)]
    [InlineData("HID.Keyboard", BluetoothDeviceCategory.Keyboard)]
    [InlineData("Gamepad", BluetoothDeviceCategory.Controller)]
    [InlineData("SPEAKERPHONE", BluetoothDeviceCategory.Speaker)]
    public void Device_name_guesses_resolve_the_named_category(string text, BluetoothDeviceCategory expected)
    {
        // Boundaries the existing cases do not cover: the phone wording embedded in the audio words is
        // audio evidence, a separate phone term still counts, and the vocabulary order decides when a
        // name names more than one category.
        Assert.Equal(expected, BluetoothDeviceCategoryText.FromDeviceName(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Device_name_guess_is_unknown_for_blank_text(string text)
    {
        Assert.Equal(BluetoothDeviceCategory.Unknown, BluetoothDeviceCategoryText.FromDeviceName(text));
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
    [InlineData("Keypad", BluetoothDeviceCategory.Keyboard)]
    [InlineData("Game Controller", BluetoothDeviceCategory.Controller)]
    [InlineData("Peripheral", BluetoothDeviceCategory.Peripheral)]
    [InlineData("Printer", BluetoothDeviceCategory.Unknown)]
    [InlineData("HEADSET", BluetoothDeviceCategory.Headphones)]
    public void Device_name_guess_maps_each_keyword_group_to_its_category(string text, BluetoothDeviceCategory expected)
    {
        Assert.Equal(expected, BluetoothDeviceCategoryText.FromDeviceName(text));
    }

    [Theory]
    [InlineData("phone headset", BluetoothDeviceCategory.Headphones)]
    [InlineData("audio phone", BluetoothDeviceCategory.Speaker)]
    [InlineData("mobile mouse", BluetoothDeviceCategory.Smartphone)]
    [InlineData("mouse keyboard", BluetoothDeviceCategory.Mouse)]
    [InlineData("keyboard controller", BluetoothDeviceCategory.Keyboard)]
    [InlineData("controller peripheral", BluetoothDeviceCategory.Controller)]
    public void Device_name_guess_prefers_the_earlier_group_when_several_keywords_match(
        string text,
        BluetoothDeviceCategory expected)
    {
        Assert.Equal(expected, BluetoothDeviceCategoryText.FromDeviceName(text));
    }
}
