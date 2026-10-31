using System.Globalization;
using System.Text.Json;

namespace BTHaven.Windows.Diagnostics;

/// <summary>
/// One event as published by <see cref="TraceDiagnosticLogger"/>. Live entries and entries read
/// back from disk share this shape, so the in-app activity surface can display both without
/// parsing JSON itself. Values are flattened to display strings: this type is for presentation,
/// not for round-tripping the log file.
/// </summary>
public sealed record DiagnosticLogEntry
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string Level { get; init; }
    public required string Event { get; init; }
    public required string SessionId { get; init; }
    public long Sequence { get; init; }
    public required IReadOnlyDictionary<string, string?> Data { get; init; }

    public string? Field(string name) =>
        Data.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>Parses one JSONL line. A malformed or foreign line is skipped, never fatal.</summary>
    public static DiagnosticLogEntry? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("event", out var eventName)
                || eventName.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("data", out var dataNode) && dataNode.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in dataNode.EnumerateObject())
                {
                    data[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        _ => property.Value.GetRawText(),
                    };
                }
            }

            return new DiagnosticLogEntry
            {
                TimestampUtc = root.TryGetProperty("timestampUtc", out var timestamp)
                    && timestamp.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(
                        timestamp.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsedTimestamp)
                        ? parsedTimestamp
                        : DateTimeOffset.UtcNow,
                Level = root.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.String
                    ? level.GetString() ?? "info"
                    : "info",
                Event = eventName.GetString() ?? "UnnamedEvent",
                SessionId = root.TryGetProperty("sessionId", out var session) && session.ValueKind == JsonValueKind.String
                    ? session.GetString() ?? string.Empty
                    : string.Empty,
                Sequence = root.TryGetProperty("sequence", out var sequence) && sequence.TryGetInt64(out var parsedSequence)
                    ? parsedSequence
                    : 0,
                Data = data,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static Dictionary<string, string?> ToDisplayData(IReadOnlyDictionary<string, object?> fields)
    {
        var data = new Dictionary<string, string?>(fields.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in fields)
        {
            data[key] = FormatValue(value);
        }

        return data;
    }

    private static string? FormatValue(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => Serialize(value),
    };

    private static string Serialize(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch (Exception)
        {
            return value.ToString() ?? string.Empty;
        }
    }
}
