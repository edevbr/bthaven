using BTHaven.Core.Battery;

namespace BTHaven.Core.Tests;

public sealed class BatteryAlertPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(20)]
    [InlineData(19)]
    [InlineData(1)]
    [InlineData(0)]
    public void Low_percentage_notifies_once_and_disarms(int percentage)
    {
        var evaluation = BatteryAlertPolicy.Evaluate(BatteryAlertState.Initial, percentage, Now);

        Assert.True(evaluation.ShouldNotify);
        Assert.Equal("low-battery", evaluation.Reason);
        Assert.Equal(percentage, evaluation.Percentage);
        Assert.False(evaluation.Next.Armed);
        Assert.Equal(Now, evaluation.Next.LastNotifiedAt);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(25)]
    [InlineData(100)]
    public void Percentage_above_the_threshold_does_not_notify(int percentage)
    {
        var evaluation = BatteryAlertPolicy.Evaluate(new BatteryAlertState { Armed = false }, percentage, Now);

        Assert.False(evaluation.ShouldNotify);
        Assert.Equal("not-low", evaluation.Reason);
        Assert.Equal(percentage >= BatteryAlertPolicy.RearmPercentage, evaluation.Next.Armed);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(24)]
    public void Disarmed_device_stays_quiet_between_the_thresholds(int percentage)
    {
        var evaluation = BatteryAlertPolicy.Evaluate(new BatteryAlertState { Armed = false }, percentage, Now);

        Assert.False(evaluation.ShouldNotify);
        Assert.Equal("not-low", evaluation.Reason);
        Assert.False(evaluation.Next.Armed);
    }

    [Fact]
    public void Hysteresis_rearms_only_at_the_recovery_threshold()
    {
        var afterNotify = BatteryAlertPolicy.Evaluate(BatteryAlertState.Initial, 18, Now).Next;
        Assert.False(afterNotify.Armed);

        // Long past the rate limit, a device that is still low stays quiet because it was not
        // re-armed: the hysteresis, not the clock, is what keeps it silent here.
        var stillLow = BatteryAlertPolicy.Evaluate(afterNotify, 19, Now.AddHours(3));
        Assert.False(stillLow.ShouldNotify);
        Assert.Equal("not-armed", stillLow.Reason);
        Assert.False(stillLow.Next.Armed);

        var recovered = BatteryAlertPolicy.Evaluate(stillLow.Next, BatteryAlertPolicy.RearmPercentage, Now.AddHours(3));
        Assert.True(recovered.Next.Armed);

        var lowAgain = BatteryAlertPolicy.Evaluate(recovered.Next, 18, Now.AddHours(4));
        Assert.True(lowAgain.ShouldNotify);
        Assert.Equal("low-battery", lowAgain.Reason);
    }

    [Fact]
    public void Rate_limit_keeps_one_notification_per_hour_even_after_a_re_arm()
    {
        var afterNotify = BatteryAlertPolicy.Evaluate(BatteryAlertState.Initial, 18, Now).Next;

        // The device recovered past the re-arm threshold and dropped again inside the hour: the
        // hysteresis alone would notify, the rate limit is what keeps it quiet.
        var recovered = BatteryAlertPolicy.Evaluate(afterNotify, 26, Now.AddMinutes(10));
        Assert.True(recovered.Next.Armed);

        var tooSoon = BatteryAlertPolicy.Evaluate(recovered.Next, 19, Now.AddMinutes(30));
        Assert.False(tooSoon.ShouldNotify);
        Assert.Equal("rate-limited", tooSoon.Reason);
        Assert.True(tooSoon.Next.Armed);

        var atLimit = BatteryAlertPolicy.Evaluate(tooSoon.Next, 19, Now + BatteryAlertPolicy.MinimumNotificationInterval);
        Assert.True(atLimit.ShouldNotify);
        Assert.Equal("low-battery", atLimit.Reason);
    }

    [Fact]
    public void Thresholds_and_interval_are_the_documented_constants()
    {
        Assert.Equal(20, BatteryAlertPolicy.LowPercentage);
        Assert.Equal(25, BatteryAlertPolicy.RearmPercentage);
        Assert.Equal(TimeSpan.FromHours(1), BatteryAlertPolicy.MinimumNotificationInterval);
    }

    [Fact]
    public void Invalid_percentage_is_rejected_instead_of_clamped()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BatteryAlertPolicy.Evaluate(BatteryAlertState.Initial, -1, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => BatteryAlertPolicy.Evaluate(BatteryAlertState.Initial, 101, Now));
    }

    [Fact]
    public void Book_keeps_one_state_per_device()
    {
        var book = new BatteryAlertBook();

        Assert.True(book.Evaluate("device-1", 18, Now).ShouldNotify);
        Assert.False(book.Evaluate("device-1", 17, Now.AddMinutes(5)).ShouldNotify);
        Assert.True(book.Evaluate("device-2", 18, Now).ShouldNotify);
        Assert.False(book.For("device-1").Armed);
        Assert.False(book.For("device-2").Armed);
        Assert.True(book.For("device-unknown").Armed);
        Assert.Equal(2, book.DeviceCount);
    }

    [Fact]
    public void Book_prunes_devices_that_left_and_bounds_its_size()
    {
        var book = new BatteryAlertBook(maxDevices: 2);
        book.Evaluate("device-a", 50, Now.AddMinutes(-3));
        book.Evaluate("device-b", 50, Now.AddMinutes(-2));
        book.Evaluate("device-c", 50, Now.AddMinutes(-1));

        Assert.Equal(2, book.DeviceCount);
        Assert.Equal(BatteryAlertState.Initial, book.For("device-a"));

        book.Prune(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "device-b" });

        Assert.Equal(1, book.DeviceCount);
        Assert.Equal(BatteryAlertState.Initial, book.For("device-c"));

        book.Clear();
        Assert.Equal(0, book.DeviceCount);
    }
}
