namespace BTHaven.Core.Diagnostics;

public enum SessionTimelineKind
{
    Device,
    Battery,
    MediaAudio,
}

public sealed record SessionTimelineEntry
{
    public required SessionTimelineKind Kind { get; init; }
    public string? DeviceId { get; init; }
    public required string Summary { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
}

/// <summary>
/// In-session timeline built from observations that already happened (DeviceWatcher changes,
/// battery telemetry, A2DP state). It is bounded, lives only in memory, and is never persisted,
/// exported or written to the diagnostic log: the summaries are display text for the current
/// window, not a second log.
/// </summary>
public sealed class SessionTimeline
{
    public const int Capacity = 500;

    private readonly object gate = new();
    private readonly Queue<SessionTimelineEntry> entries = new();

    public int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    public void Add(SessionTimelineKind kind, string? deviceId, string summary, DateTimeOffset observedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        lock (gate)
        {
            entries.Enqueue(new SessionTimelineEntry
            {
                Kind = kind,
                DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId,
                Summary = summary,
                ObservedAt = observedAt,
            });
            while (entries.Count > Capacity)
            {
                entries.Dequeue();
            }
        }
    }

    /// <summary>Newest first, optionally filtered by device and capped.</summary>
    public IReadOnlyList<SessionTimelineEntry> Snapshot(string? deviceId = null, int max = Capacity)
    {
        if (max <= 0)
        {
            return [];
        }

        lock (gate)
        {
            var filtered = string.IsNullOrWhiteSpace(deviceId)
                ? entries
                : entries.Where(entry => entry.DeviceId is not null
                    && string.Equals(entry.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            return filtered.Reverse().Take(max).ToArray();
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
        }
    }
}
