using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BTHaven_App;

/// <summary>Presentation row for the activity list. The record itself is UI-free.</summary>
public sealed class ActivityRow
{
    private static readonly SolidColorBrush NeutralBrush = new(Color.FromArgb(255, 0, 120, 212));
    private static readonly SolidColorBrush WarningBrush = new(Color.FromArgb(255, 157, 93, 0));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 196, 43, 28));

    public ActivityRow(ActivityRecord record, string? fallbackDeviceName = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        Record = record;
        TimeText = record.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        DeviceText = record.DeviceName ?? fallbackDeviceName ?? string.Empty;
    }

    public ActivityRecord Record { get; }

    public string TimeText { get; }

    public string Title => Record.Text;

    public string Detail => Record.Detail;

    public bool HasDetail => Record.Detail.Length > 0;

    public string DeviceText { get; }

    public string LevelGlyph => Record.Level switch
    {
        "warning" => "\uE7BA",
        "error" or "critical" => "\uEA39",
        _ => "\uE946",
    };

    public Brush LevelBrush => Record.Level switch
    {
        "warning" => WarningBrush,
        "error" or "critical" => ErrorBrush,
        _ => NeutralBrush,
    };
}
