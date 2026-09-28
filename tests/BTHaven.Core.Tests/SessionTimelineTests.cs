using BTHaven.Core.Diagnostics;

namespace BTHaven.Core.Tests;

public sealed class SessionTimelineTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Entries_are_returned_newest_first_and_filtered_by_device()
    {
        var timeline = new SessionTimeline();
        timeline.Add(SessionTimelineKind.Device, "device-1", "Added", Now);
        timeline.Add(SessionTimelineKind.Battery, "device-2", "70%", Now.AddSeconds(1));
        timeline.Add(SessionTimelineKind.MediaAudio, "device-1", "Opened", Now.AddSeconds(2));

        Assert.Equal(
            new[] { "Opened", "70%", "Added" },
            timeline.Snapshot().Select(entry => entry.Summary));
        Assert.Equal(
            new[] { "Opened", "Added" },
            timeline.Snapshot("device-1").Select(entry => entry.Summary));
        Assert.Equal(
            new[] { "70%" },
            timeline.Snapshot("device-2").Select(entry => entry.Summary));
        Assert.Empty(timeline.Snapshot("device-unknown"));
        Assert.Empty(timeline.Snapshot(max: 0));
    }

    [Fact]
    public void Timeline_is_bounded_and_drops_the_oldest_entries()
    {
        var timeline = new SessionTimeline();
        for (var index = 0; index < SessionTimeline.Capacity + 25; index++)
        {
            timeline.Add(SessionTimelineKind.Device, "device-1", $"entry-{index}", Now.AddSeconds(index));
        }

        Assert.Equal(SessionTimeline.Capacity, timeline.Count);
        var snapshot = timeline.Snapshot();
        Assert.Equal(SessionTimeline.Capacity, snapshot.Count);
        Assert.Equal($"entry-{SessionTimeline.Capacity + 24}", snapshot[0].Summary);
        Assert.DoesNotContain(snapshot, entry => entry.Summary == "entry-0");
    }

    [Fact]
    public void Snapshot_can_be_capped_and_clear_empties_the_timeline()
    {
        var timeline = new SessionTimeline();
        timeline.Add(SessionTimelineKind.Device, "device-1", "first", Now);
        timeline.Add(SessionTimelineKind.Device, "device-1", "second", Now.AddSeconds(1));

        Assert.Equal(new[] { "second" }, timeline.Snapshot(max: 1).Select(entry => entry.Summary));

        timeline.Clear();

        Assert.Equal(0, timeline.Count);
        Assert.Empty(timeline.Snapshot());
    }

    [Fact]
    public void Empty_summary_is_rejected_and_blank_device_is_stored_as_no_device()
    {
        var timeline = new SessionTimeline();

        Assert.Throws<ArgumentException>(() => timeline.Add(SessionTimelineKind.Device, "device-1", "   ", Now));

        timeline.Add(SessionTimelineKind.Device, null, "sem dispositivo", Now);

        Assert.Null(timeline.Snapshot()[0].DeviceId);
        Assert.Empty(timeline.Snapshot("device-1"));
    }
}
