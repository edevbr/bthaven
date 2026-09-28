using BTHaven.Core.Battery;

namespace BTHaven.Core.Tests;

public sealed class BatteryHistoryBookTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_actual_available_readings_become_history()
    {
        var book = new BatteryHistoryBook();

        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Loading, current: null), Now, out _));
        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Unavailable, current: null), Now, out _));
        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Failed, current: null), Now, out _));
        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Available, current: null), Now, out _));
        Assert.Equal(0, book.DeviceCount);

        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70)), Now, out var sample));
        Assert.Equal("device-1", sample!.DeviceId);
        Assert.Equal(70, sample.Percentage);
        Assert.Equal(Now, sample.ObservedAt);
    }

    [Fact]
    public void Unchanged_readings_are_deduplicated_by_percentage_charging_and_source()
    {
        var book = new BatteryHistoryBook();

        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70)), Now, out _));
        // Identical reading: not a new sample.
        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70)), Now.AddMinutes(1), out _));
        // Any of the three key fields changing is a new sample.
        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70, source: "Gatt")), Now.AddMinutes(2), out _));
        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70, source: "Gatt", isCharging: true)), Now.AddMinutes(3), out _));
        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(69, source: "Gatt", isCharging: true)), Now.AddMinutes(4), out _));
        Assert.False(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(69, source: "Gatt", isCharging: true)), Now.AddMinutes(5), out _));

        Assert.Equal(4, book.SampleCount("device-1"));
    }

    [Fact]
    public void Samples_are_capped_per_device_and_the_newest_are_kept()
    {
        var book = new BatteryHistoryBook(new BatteryHistoryLimits { MaxSamplesPerDevice = 3, RetentionDays = 7, MaxDevices = 50 });

        for (var index = 1; index <= 5; index++)
        {
            book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(index)), Now.AddMinutes(index), out _);
        }

        var samples = book.ForDevice("device-1");

        Assert.Equal(new int?[] { 5, 4, 3 }, samples.Select(sample => sample.Percentage));
        Assert.Equal(3, book.SampleCount("device-1"));
    }

    [Fact]
    public void Retention_drops_samples_older_than_the_window()
    {
        var book = new BatteryHistoryBook(new BatteryHistoryLimits { RetentionDays = 1, MaxSamplesPerDevice = 200, MaxDevices = 50 });

        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(50)), Now.AddDays(-2), out _);
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(60)), Now.AddHours(-1), out _);

        Assert.Equal(new int?[] { 60 }, book.ForDevice("device-1").Select(sample => sample.Percentage));

        book.Prune(Now.AddDays(3));

        Assert.Equal(0, book.DeviceCount);
        Assert.Empty(book.ForDevice("device-1"));
    }

    [Fact]
    public void Device_cap_is_bounded_and_deterministic()
    {
        var book = new BatteryHistoryBook(new BatteryHistoryLimits { MaxDevices = 2 });

        book.TryRecord(EntryFor("device-a", 50), Now.AddMinutes(-3), out _);
        book.TryRecord(EntryFor("device-b", 50), Now.AddMinutes(-2), out _);
        book.TryRecord(EntryFor("device-c", 50), Now.AddMinutes(-1), out _);

        Assert.Equal(2, book.DeviceCount);
        Assert.Empty(book.ForDevice("device-a"));
        Assert.Equal(1, book.SampleCount("device-b"));
        Assert.Equal(1, book.SampleCount("device-c"));
    }

    [Fact]
    public void For_device_is_newest_first_and_can_be_capped()
    {
        var book = new BatteryHistoryBook();
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(50)), Now, out _);
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(60)), Now.AddMinutes(1), out _);
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(70)), Now.AddMinutes(2), out _);

        Assert.Equal(new int?[] { 70, 60, 50 }, book.ForDevice("device-1").Select(sample => sample.Percentage));
        Assert.Equal(new int?[] { 70 }, book.ForDevice("device-1", max: 1).Select(sample => sample.Percentage));
        Assert.Empty(book.ForDevice("device-unknown"));
    }

    [Fact]
    public void Expired_samples_are_pruned_even_when_the_reading_is_unchanged()
    {
        var book = new BatteryHistoryBook(new BatteryHistoryLimits { RetentionDays = 7 });
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(50)), Now, out _);

        // A mesma leitura oito dias depois: a amostra antiga expira e a leitura volta a ser nova,
        // entao a retencao roda antes da deduplicacao.
        Assert.True(book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(50)), Now.AddDays(8), out var sample));

        Assert.Equal(Now.AddDays(8), sample!.ObservedAt);
        Assert.Equal(1, book.SampleCount("device-1"));
    }

    [Fact]
    public void Clear_removes_every_device()
    {
        var book = new BatteryHistoryBook();
        book.TryRecord(Entry(BatteryTelemetryStatus.Available, State(50)), Now, out _);

        book.Clear();

        Assert.Equal(0, book.DeviceCount);
    }

    [Fact]
    public void Limits_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatteryHistoryBook(new BatteryHistoryLimits { RetentionDays = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatteryHistoryBook(new BatteryHistoryLimits { MaxSamplesPerDevice = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatteryHistoryBook(new BatteryHistoryLimits { MaxDevices = 0 }));
    }

    private static BatteryTelemetryEntry Entry(BatteryTelemetryStatus status, BatteryState? current) =>
        new()
        {
            DeviceId = "device-1",
            Status = status,
            Current = current,
            AttemptedAt = Now,
        };

    private static BatteryTelemetryEntry EntryFor(string deviceId, int percentage) =>
        new()
        {
            DeviceId = deviceId,
            Status = BatteryTelemetryStatus.Available,
            Current = State(percentage),
            AttemptedAt = Now,
        };

    private static BatteryState State(int percentage, bool? isCharging = false, string source = "Windows.Properties") => new()
    {
        Percentage = percentage,
        IsCharging = isCharging,
        Source = source,
        LastUpdated = Now,
        Confidence = BatteryConfidence.Medium,
    };
}
