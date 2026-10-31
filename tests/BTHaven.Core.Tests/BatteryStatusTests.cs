using BTHaven.Core.Battery;

namespace BTHaven.Core.Tests;

public sealed class BatteryStatusTests
{
    private static readonly DateTimeOffset Read = new(2026, 10, 9, 21, 42, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(100, BatteryStatusKind.Normal, BatteryLevel.Normal)]
    [InlineData(82, BatteryStatusKind.Normal, BatteryLevel.Normal)]
    [InlineData(21, BatteryStatusKind.Normal, BatteryLevel.Normal)]
    [InlineData(20, BatteryStatusKind.Low, BatteryLevel.Low)]
    [InlineData(11, BatteryStatusKind.Low, BatteryLevel.Low)]
    [InlineData(10, BatteryStatusKind.Critical, BatteryLevel.Critical)]
    [InlineData(0, BatteryStatusKind.Critical, BatteryLevel.Critical)]
    public void Current_reading_is_classified_by_the_low_and_critical_thresholds(
        int percentage,
        BatteryStatusKind kind,
        BatteryLevel level)
    {
        var status = BatteryStatus.From(Entry(BatteryTelemetryStatus.Available, current: State(percentage)), isConnected: true);

        Assert.Equal(kind, status.Kind);
        Assert.Equal(level, status.Level);
        Assert.Equal(percentage, status.Percentage);
        Assert.False(status.IsStale);
        Assert.Equal(BatteryAction.None, status.Action);
    }

    [Fact]
    public void Thresholds_match_the_battery_alert()
    {
        Assert.Equal(BatteryAlertPolicy.LowPercentage, BatteryStatus.LowPercentage);
    }

    [Fact]
    public void Charging_is_never_low_or_critical()
    {
        var status = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Available, current: State(8, charging: true)),
            isConnected: true);

        Assert.Equal(BatteryStatusKind.Charging, status.Kind);
        Assert.True(status.IsCharging);
        Assert.Equal(BatteryLevel.Normal, status.Level);
        Assert.Equal(8, status.Percentage);
    }

    [Fact]
    public void Out_of_range_percentage_is_clamped_not_trusted()
    {
        Assert.Equal(100, BatteryStatus.From(Entry(BatteryTelemetryStatus.Available, current: State(140))).Percentage);
        Assert.Equal(0, BatteryStatus.From(Entry(BatteryTelemetryStatus.Available, current: State(-3))).Percentage);
    }

    [Fact]
    public void Current_state_without_a_percentage_keeps_the_charging_flag_and_no_number()
    {
        var charging = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Available, current: State(null, charging: true)),
            isConnected: true);
        var notCharging = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Available, current: State(null)),
            isConnected: true);

        Assert.Equal(BatteryStatusKind.PercentageUnavailable, charging.Kind);
        Assert.True(charging.IsCharging);
        Assert.Null(charging.Percentage);
        Assert.Equal(BatteryLevel.Unknown, charging.Level);
        Assert.False(notCharging.IsCharging);
        Assert.Null(notCharging.Percentage);
    }

    [Fact]
    public void Only_an_old_reading_is_stale_and_still_warns_when_low()
    {
        var status = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Unavailable, last: State(18, at: Read)),
            isConnected: true);

        Assert.Equal(BatteryStatusKind.LastReading, status.Kind);
        Assert.True(status.IsStale);
        Assert.Equal(18, status.Percentage);
        Assert.Equal(BatteryLevel.Low, status.Level);
        Assert.Equal(Read, status.ReadAt);
        Assert.False(status.IsCharging);
        Assert.Equal(BatteryAction.Retry, status.Action);
    }

    [Fact]
    public void Old_reading_of_a_disconnected_device_suggests_connecting_not_retrying()
    {
        var status = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Unavailable, last: State(74)),
            isConnected: false);

        Assert.Equal(BatteryStatusKind.LastReading, status.Kind);
        Assert.Equal(BatteryAction.Connect, status.Action);
    }

    [Fact]
    public void Old_reading_stays_visible_while_refreshing_or_after_a_failed_attempt()
    {
        var refreshing = BatteryStatus.From(Entry(BatteryTelemetryStatus.Loading, last: State(74)), isConnected: true);
        var failed = BatteryStatus.From(Entry(BatteryTelemetryStatus.Failed, last: State(74)), isConnected: true);
        var plain = BatteryStatus.From(Entry(BatteryTelemetryStatus.Unavailable, last: State(74)), isConnected: true);

        Assert.Equal(BatteryStatusKind.LastReading, refreshing.Kind);
        Assert.True(refreshing.IsRefreshing);
        Assert.False(refreshing.LastAttemptFailed);
        Assert.Equal(BatteryStatusKind.LastReading, failed.Kind);
        Assert.True(failed.LastAttemptFailed);
        Assert.False(plain.IsRefreshing);
        Assert.False(plain.LastAttemptFailed);
    }

    [Fact]
    public void Old_reading_without_a_percentage_is_not_a_reading()
    {
        var status = BatteryStatus.From(
            Entry(BatteryTelemetryStatus.Unavailable, last: State(null, charging: true)),
            isConnected: true);

        Assert.Equal(BatteryStatusKind.NotReported, status.Kind);
        Assert.Null(status.Percentage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Query_in_progress_without_any_reading_is_querying(bool? connected)
    {
        var status = BatteryStatus.From(Entry(BatteryTelemetryStatus.Loading), connected);

        Assert.Equal(BatteryStatusKind.Querying, status.Kind);
        Assert.Null(status.Percentage);
        Assert.Equal(BatteryAction.None, status.Action);
    }

    [Theory]
    [InlineData(BatteryTelemetryStatus.NotRequested)]
    [InlineData(BatteryTelemetryStatus.Loading)]
    [InlineData(BatteryTelemetryStatus.Unavailable)]
    [InlineData(BatteryTelemetryStatus.Failed)]
    public void A_disconnected_device_without_a_reading_explains_itself_as_disconnected(BatteryTelemetryStatus status)
    {
        var result = BatteryStatus.From(Entry(status), isConnected: false);

        Assert.Equal(BatteryStatusKind.Disconnected, result.Kind);
        Assert.Null(result.Percentage);
        Assert.Equal(BatteryAction.Connect, result.Action);
    }

    [Fact]
    public void A_device_with_no_telemetry_at_all_is_not_queried_or_disconnected_by_connection()
    {
        Assert.Equal(BatteryStatusKind.NotQueried, BatteryStatus.From(null, isConnected: true).Kind);
        Assert.Equal(BatteryStatusKind.NotQueried, BatteryStatus.From(null).Kind);
        Assert.Equal(BatteryStatusKind.Disconnected, BatteryStatus.From(null, isConnected: false).Kind);
        Assert.Equal(BatteryAction.Retry, BatteryStatus.From(null, isConnected: true).Action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void A_connected_device_that_answered_without_a_value_did_not_report_battery(bool? connected)
    {
        var status = BatteryStatus.From(Entry(BatteryTelemetryStatus.Unavailable), connected);

        Assert.Equal(BatteryStatusKind.NotReported, status.Kind);
        Assert.Null(status.Percentage);
        Assert.Equal(BatteryLevel.Unknown, status.Level);
        Assert.Equal(BatteryAction.Retry, status.Action);
    }

    [Fact]
    public void A_failed_query_on_a_connected_device_is_a_failure_not_a_missing_value()
    {
        var status = BatteryStatus.From(Entry(BatteryTelemetryStatus.Failed), isConnected: true);

        Assert.Equal(BatteryStatusKind.Failed, status.Kind);
        Assert.Equal(BatteryAction.Retry, status.Action);
        Assert.Null(status.Percentage);
    }

    [Fact]
    public void No_state_without_a_reading_ever_carries_a_percentage()
    {
        var kinds = new[]
        {
            BatteryStatus.From(null, true),
            BatteryStatus.From(null, false),
            BatteryStatus.From(Entry(BatteryTelemetryStatus.Loading), true),
            BatteryStatus.From(Entry(BatteryTelemetryStatus.Unavailable), true),
            BatteryStatus.From(Entry(BatteryTelemetryStatus.Failed), true),
        };

        Assert.All(kinds, status =>
        {
            Assert.Null(status.Percentage);
            Assert.False(status.HasPercentage);
            Assert.Equal(BatteryLevel.Unknown, status.Level);
        });
    }

    private static BatteryTelemetryEntry Entry(
        BatteryTelemetryStatus status,
        BatteryState? current = null,
        BatteryState? last = null) =>
        new() { DeviceId = "d", Status = status, Current = current, LastAvailable = last };

    private static BatteryState State(int? percentage, bool charging = false, DateTimeOffset? at = null) =>
        new()
        {
            Percentage = percentage,
            IsCharging = charging ? true : null,
            Source = "test",
            LastUpdated = at ?? Read,
            Confidence = BatteryConfidence.High,
        };
}
