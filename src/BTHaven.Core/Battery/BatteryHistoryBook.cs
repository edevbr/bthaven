namespace BTHaven.Core.Battery;

/// <summary>Bounds for the in-memory battery history: 7 days, 200 samples per device, 50 devices.</summary>
public sealed record BatteryHistoryLimits
{
    public int RetentionDays { get; init; } = 7;
    public int MaxSamplesPerDevice { get; init; } = 200;
    public int MaxDevices { get; init; } = 50;

    public static BatteryHistoryLimits Default { get; } = new();

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(RetentionDays, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSamplesPerDevice, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDevices, 1);
    }
}

public sealed record BatteryHistorySample
{
    public required string DeviceId { get; init; }
    public int? Percentage { get; init; }
    public bool? IsCharging { get; init; }
    public required string Source { get; init; }
    public DateTimeOffset ObservedAt { get; init; }

    /// <summary>
    /// True when the three fields that define a new reading are identical. The same rule
    /// deduplicates the history book and the session timeline.
    /// </summary>
    public static bool IsUnchanged(BatteryHistorySample? previous, BatteryHistorySample candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return previous is not null
            && previous.Percentage == candidate.Percentage
            && previous.IsCharging == candidate.IsCharging
            && string.Equals(previous.Source, candidate.Source, StringComparison.Ordinal);
    }
}

/// <summary>
/// Opt-in, in-memory battery history. It records only actual readings published by
/// <see cref="BatteryTelemetryCoordinator"/> (an available entry with a current state), so a
/// loading, unavailable or failed publish never becomes history. An unchanged reading - same
/// percentage, charging flag and source - is deduplicated. Nothing here polls a provider, touches
/// disk or takes part in the diagnostics export.
/// </summary>
public sealed class BatteryHistoryBook
{
    private readonly object gate = new();
    private readonly Dictionary<string, List<BatteryHistorySample>> samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly BatteryHistoryLimits limits;

    public BatteryHistoryBook(BatteryHistoryLimits? limits = null)
    {
        this.limits = limits ?? BatteryHistoryLimits.Default;
        this.limits.Validate();
    }

    public BatteryHistoryLimits Limits => limits;

    public int DeviceCount
    {
        get
        {
            lock (gate)
            {
                return samples.Count;
            }
        }
    }

    public bool TryRecord(BatteryTelemetryEntry entry, DateTimeOffset observedAt, out BatteryHistorySample? sample)
    {
        ArgumentNullException.ThrowIfNull(entry);
        sample = null;
        if (entry.Status != BatteryTelemetryStatus.Available || entry.Current is not { } current)
        {
            return false;
        }

        var candidate = new BatteryHistorySample
        {
            DeviceId = entry.DeviceId,
            Percentage = current.Percentage,
            IsCharging = current.IsCharging,
            Source = current.Source,
            ObservedAt = observedAt,
        };

        lock (gate)
        {
            if (!samples.TryGetValue(entry.DeviceId, out var list))
            {
                list = [];
                samples[entry.DeviceId] = list;
            }

            // A retencao roda antes da deduplicacao: uma leitura repetida tambem precisa expirar
            // o que passou da janela, senao uma sequencia de leituras iguais manteria amostras
            // antigas vivas indefinidamente.
            Trim(list, observedAt);
            if (list.Count > 0 && BatteryHistorySample.IsUnchanged(list[^1], candidate))
            {
                return false;
            }

            list.Add(candidate);
            Trim(list, observedAt);
            TrimDevices();
            sample = candidate;
            return true;
        }
    }

    public int SampleCount(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (gate)
        {
            return samples.TryGetValue(deviceId, out var list) ? list.Count : 0;
        }
    }

    /// <summary>Newest samples first, optionally capped. An unknown device yields an empty list.</summary>
    public IReadOnlyList<BatteryHistorySample> ForDevice(string deviceId, int max = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        lock (gate)
        {
            if (!samples.TryGetValue(deviceId, out var list) || list.Count == 0)
            {
                return [];
            }

            var take = max > 0 ? Math.Min(max, list.Count) : list.Count;
            var result = new BatteryHistorySample[take];
            for (var index = 0; index < take; index++)
            {
                result[index] = list[list.Count - 1 - index];
            }

            return result;
        }
    }

    public void Prune(DateTimeOffset now)
    {
        lock (gate)
        {
            foreach (var deviceId in samples.Keys.ToArray())
            {
                var list = samples[deviceId];
                Trim(list, now);
                if (list.Count == 0)
                {
                    samples.Remove(deviceId);
                }
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            samples.Clear();
        }
    }

    private void Trim(List<BatteryHistorySample> list, DateTimeOffset now)
    {
        var oldest = now - TimeSpan.FromDays(limits.RetentionDays);
        list.RemoveAll(item => item.ObservedAt < oldest);
        if (list.Count > limits.MaxSamplesPerDevice)
        {
            list.RemoveRange(0, list.Count - limits.MaxSamplesPerDevice);
        }
    }

    // The cap is enforced deterministically: the device whose newest sample is the oldest is the
    // one dropped, so the same sequence of recordings always keeps the same devices.
    private void TrimDevices()
    {
        while (samples.Count > limits.MaxDevices)
        {
            var oldest = samples
                .OrderBy(pair => pair.Value.Count == 0 ? DateTimeOffset.MinValue : pair.Value[^1].ObservedAt)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .First();
            samples.Remove(oldest.Key);
        }
    }
}
