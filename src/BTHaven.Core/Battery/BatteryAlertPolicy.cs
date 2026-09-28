namespace BTHaven.Core.Battery;

/// <summary>Per-device alert state: armed after a recovery, disarmed right after a notification.</summary>
public sealed record BatteryAlertState
{
    public static readonly BatteryAlertState Initial = new();

    public bool Armed { get; init; } = true;
    public DateTimeOffset? LastNotifiedAt { get; init; }
}

/// <summary>Outcome of one evaluation: the next state plus whether the user should be told.</summary>
public sealed record BatteryAlertEvaluation
{
    public required BatteryAlertState Next { get; init; }
    public bool ShouldNotify { get; init; }
    public int Percentage { get; init; }
    public required string Reason { get; init; }
}

/// <summary>
/// Low-battery policy: notify at or below 20%, re-arm at or above 25%, and never notify the same
/// device more than once per hour. Only the actual percentage is used; a missing percentage never
/// produces an alert, and no value is invented for a reading the device did not report.
/// </summary>
public static class BatteryAlertPolicy
{
    public const int LowPercentage = 20;
    public const int RearmPercentage = 25;
    public static TimeSpan MinimumNotificationInterval { get; } = TimeSpan.FromHours(1);

    public static BatteryAlertEvaluation Evaluate(BatteryAlertState state, int percentage, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentOutOfRangeException.ThrowIfNegative(percentage);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percentage, 100);

        // Recovery re-arms the device even after a notification, which is what makes the
        // hysteresis work: a device that stays around 20% cannot re-notify on every reading.
        var armed = state.Armed || percentage >= RearmPercentage;
        if (percentage > LowPercentage)
        {
            return new BatteryAlertEvaluation
            {
                Next = state with { Armed = armed },
                Percentage = percentage,
                Reason = "not-low",
            };
        }

        // The rate limit is checked before arming: a device that dropped, recovered past the
        // re-arm threshold and dropped again inside the hour must still stay quiet.
        if (state.LastNotifiedAt is { } lastNotified && now - lastNotified < MinimumNotificationInterval)
        {
            return new BatteryAlertEvaluation
            {
                Next = state with { Armed = armed },
                Percentage = percentage,
                Reason = "rate-limited",
            };
        }

        if (!armed)
        {
            return new BatteryAlertEvaluation
            {
                Next = state with { Armed = false },
                Percentage = percentage,
                Reason = "not-armed",
            };
        }

        return new BatteryAlertEvaluation
        {
            Next = new BatteryAlertState { Armed = false, LastNotifiedAt = now },
            ShouldNotify = true,
            Percentage = percentage,
            Reason = "low-battery",
        };
    }
}

/// <summary>
/// Keeps one <see cref="BatteryAlertState"/> per device, bounded like the history book so a long
/// session with many devices cannot grow without limit.
/// </summary>
public sealed class BatteryAlertBook
{
    private readonly object gate = new();
    private readonly Dictionary<string, BatteryAlertState> states = new(StringComparer.OrdinalIgnoreCase);
    private readonly int maxDevices;

    public BatteryAlertBook(int maxDevices = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDevices, 1);
        this.maxDevices = maxDevices;
    }

    public int DeviceCount
    {
        get
        {
            lock (gate)
            {
                return states.Count;
            }
        }
    }

    public BatteryAlertEvaluation Evaluate(string deviceId, int percentage, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (gate)
        {
            var state = states.TryGetValue(deviceId, out var current) ? current : BatteryAlertState.Initial;
            var evaluation = BatteryAlertPolicy.Evaluate(state, percentage, now);
            states[deviceId] = evaluation.Next;
            TrimDevices();
            return evaluation;
        }
    }

    public BatteryAlertState For(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (gate)
        {
            return states.TryGetValue(deviceId, out var state) ? state : BatteryAlertState.Initial;
        }
    }

    public void Prune(IReadOnlySet<string> validDeviceIds)
    {
        ArgumentNullException.ThrowIfNull(validDeviceIds);
        var valid = new HashSet<string>(validDeviceIds, StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            foreach (var deviceId in states.Keys.Where(id => !valid.Contains(id)).ToArray())
            {
                states.Remove(deviceId);
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            states.Clear();
        }
    }

    // Deterministic bound: the device that has waited longest since its last notification is the
    // one dropped, so the same sequence of evaluations always keeps the same devices.
    private void TrimDevices()
    {
        while (states.Count > maxDevices)
        {
            var oldest = states
                .OrderBy(pair => pair.Value.LastNotifiedAt ?? DateTimeOffset.MinValue)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .First();
            states.Remove(oldest.Key);
        }
    }
}
