namespace BTHaven.Core.Devices;

/// <summary>
/// Detects the categories named by Bluetooth text: a reported device category value or a device name.
/// </summary>
/// <remarks>
/// The words below are the only place the category vocabulary is known. The policy that decides how
/// much each detection is worth lives here rather than in the Windows adapter so it can be tested
/// without Windows, in the same way the device-watcher startup policy does.
/// </remarks>
public static class BluetoothDeviceCategoryText
{
    /// <summary>
    /// Every category whose vocabulary appears in <paramref name="text"/>, in detection order, so a
    /// single value that names both an audio category and a phone category contributes both to the
    /// evidence. A caller that needs one category for display resolves the list with
    /// <see cref="BluetoothDeviceProjection.SelectPrimaryCategory"/>.
    /// </summary>
    public static IReadOnlyList<BluetoothDeviceCategory> Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var detected = new List<BluetoothDeviceCategory>(4);
        if (NamesHeadphones(text))
        {
            detected.Add(BluetoothDeviceCategory.Headphones);
        }
        if (NamesSpeaker(text))
        {
            detected.Add(BluetoothDeviceCategory.Speaker);
        }
        if (NamesSmartphone(text))
        {
            detected.Add(BluetoothDeviceCategory.Smartphone);
        }
        if (NamesMouse(text))
        {
            detected.Add(BluetoothDeviceCategory.Mouse);
        }
        if (NamesKeyboard(text))
        {
            detected.Add(BluetoothDeviceCategory.Keyboard);
        }
        if (NamesController(text))
        {
            detected.Add(BluetoothDeviceCategory.Controller);
        }
        if (NamesPeripheral(text))
        {
            detected.Add(BluetoothDeviceCategory.Peripheral);
        }

        return detected;
    }

    /// <summary>
    /// Category guessed from a device name, when Windows reported no category at all.
    /// </summary>
    /// <remarks>
    /// A product name is a weak signal, so the first detected category wins and a name such as
    /// "Speakerphone" keeps resolving to the speaker it always did. This guess never widens
    /// <see cref="BluetoothCapabilities.MediaAudio"/>, which is projected from reported categories only.
    /// The predicates are shared with <see cref="Detect"/>, so a name is resolved in one pass without
    /// building the evidence list.
    /// </remarks>
    public static BluetoothDeviceCategory FromDeviceName(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? BluetoothDeviceCategory.Unknown
            : NamesHeadphones(text)
                ? BluetoothDeviceCategory.Headphones
                : NamesSpeaker(text)
                    ? BluetoothDeviceCategory.Speaker
                    : NamesSmartphone(text)
                        ? BluetoothDeviceCategory.Smartphone
                        : NamesMouse(text)
                            ? BluetoothDeviceCategory.Mouse
                            : NamesKeyboard(text)
                                ? BluetoothDeviceCategory.Keyboard
                                : NamesController(text)
                                    ? BluetoothDeviceCategory.Controller
                                    : NamesPeripheral(text)
                                        ? BluetoothDeviceCategory.Peripheral
                                        : BluetoothDeviceCategory.Unknown;

    private static bool NamesHeadphones(string text) =>
        Contains(text, "headphone") || Contains(text, "headset") || Contains(text, "earbud") || Contains(text, "earphone");

    private static bool NamesSpeaker(string text) =>
        Contains(text, "speaker") || Contains(text, "audio");

    private static bool NamesSmartphone(string text) =>
        Contains(text, "mobile") || NamesAPhone(text);

    private static bool NamesMouse(string text) =>
        Contains(text, "mouse");

    private static bool NamesKeyboard(string text) =>
        Contains(text, "keyboard") || Contains(text, "keypad");

    private static bool NamesController(string text) =>
        Contains(text, "controller") || Contains(text, "gamepad");

    private static bool NamesPeripheral(string text) =>
        Contains(text, "peripheral");

    private static bool Contains(string text, string word) =>
        text.Contains(word, StringComparison.OrdinalIgnoreCase);

    // "phone" is also a substring of the audio words "headphone" and "earphone", whose occurrences are
    // audio evidence rather than phone evidence. Only those embedded occurrences are skipped, so a
    // separate "phone" next to them still counts, as do "smartphone" and "speakerphone".
    private static bool NamesAPhone(string text)
    {
        // "phone" has no overlapping prefix, so a match can be skipped whole instead of rescanning it.
        for (var index = text.IndexOf("phone", StringComparison.OrdinalIgnoreCase);
             index >= 0;
             index = text.IndexOf("phone", index + 5, StringComparison.OrdinalIgnoreCase))
        {
            if (!EndsWith(text, index, "head") && !EndsWith(text, index, "ear"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsWith(string text, int endIndex, string word) =>
        endIndex >= word.Length
        && text.AsSpan(endIndex - word.Length, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase);
}
