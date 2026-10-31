namespace BTHaven.Core.Settings;

/// <summary>What a window does when the user closes it.</summary>
public enum AppCloseBehavior
{
    /// <summary>Existing behaviour: the window hides and the app keeps running in the tray.</summary>
    HideToTray,
    Exit,
}

/// <summary>
/// Defaults and bounds for the local settings surface. The values live in Core so the settings
/// dialog, the persistence layer and the log writer agree on one default and one range; nothing
/// here adds service retry or concurrency knobs.
/// </summary>
public static class AppSettingsPolicy
{
    /// <summary>Diagnostic retention keeps the newest 40 files unless the user chose otherwise.</summary>
    public const int DefaultRetentionFileLimit = 40;

    /// <summary>Options offered by the settings dialog; any value inside the bounds is still honoured.</summary>
    public static IReadOnlyList<int> RetentionFileLimitOptions { get; } = [20, 40, 100, 200];

    public const int MinimumRetentionFileLimit = 10;
    public const int MaximumRetentionFileLimit = 500;

    /// <summary>Battery history and alerts are opt-in, so the default is off.</summary>
    public const bool DefaultBatteryHistoryEnabled = false;

    /// <summary>
    /// Listening for phone-initiated A2DP is on by default: without a started connection Windows offers the phone no media profile and it drops the link within seconds.
    /// </summary>
    public const bool DefaultAllowIncomingConnections = true;

    public static AppCloseBehavior DefaultCloseBehavior => AppCloseBehavior.HideToTray;

    public static int ClampRetentionFileLimit(int value) =>
        Math.Clamp(value, MinimumRetentionFileLimit, MaximumRetentionFileLimit);

    /// <summary>
    /// The choices a retention control must show for a stored limit. The standard options are always
    /// offered; a stored value inside the allowed range but outside them (for example a value written
    /// by an older build) is added so the control opens on the real value instead of silently falling
    /// back to the first option. Every returned value is bounded, sorted and unique.
    /// </summary>
    public static IReadOnlyList<int> RetentionOptionsFor(int storedLimit)
    {
        var current = ClampRetentionFileLimit(storedLimit);
        if (RetentionFileLimitOptions.Contains(current))
        {
            return RetentionFileLimitOptions;
        }

        var options = RetentionFileLimitOptions.ToList();
        options.Add(current);
        options.Sort();
        return options;
    }

    /// <summary>
    /// Position of the stored limit inside <see cref="RetentionOptionsFor"/>, so selecting the dialog
    /// default keeps the stored value even when it is not one of the standard options. Scans the
    /// already sorted standard options in place and returns the exact index, or the insertion
    /// position the clamped value would take, without rebuilding that list.
    /// </summary>
    public static int RetentionOptionIndexFor(int storedLimit)
    {
        var current = ClampRetentionFileLimit(storedLimit);
        var insertion = 0;
        for (var index = 0; index < RetentionFileLimitOptions.Count; index++)
        {
            var option = RetentionFileLimitOptions[index];
            if (option == current)
            {
                return index;
            }

            if (option < current)
            {
                insertion = index + 1;
            }
        }

        return insertion;
    }

    public static AppCloseBehavior ParseCloseBehavior(string? stored) =>
        string.Equals(stored, nameof(AppCloseBehavior.Exit), StringComparison.OrdinalIgnoreCase)
            ? AppCloseBehavior.Exit
            : DefaultCloseBehavior;

    public static string FormatCloseBehavior(AppCloseBehavior behavior) => behavior.ToString();

    public static bool ParseBatteryHistoryEnabled(string? stored) =>
        bool.TryParse(stored, out var enabled) && enabled;

    public static string FormatBatteryHistoryEnabled(bool enabled) => enabled ? bool.TrueString : bool.FalseString;

    public static bool ParseAllowIncomingConnections(string? stored) =>
        bool.TryParse(stored, out var allowed) ? allowed : DefaultAllowIncomingConnections;

    public static string FormatAllowIncomingConnections(bool allowed) => allowed ? bool.TrueString : bool.FalseString;
}
