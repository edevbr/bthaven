using BTHaven.Windows.Diagnostics;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

public sealed class ActivityFeedTests
{
    [Fact]
    public void Connection_events_become_readable_rows_with_their_category()
    {
        var connected = ActivityLog.Create(Entry(
            "Bluetooth.Device.Connected",
            new Dictionary<string, string?>
            {
                ["deviceId"] = "device-1",
                ["name"] = "S26 Ultra",
                ["isConnected"] = "true",
            }));
        var disconnected = ActivityLog.Create(Entry(
            "Bluetooth.Device.Disconnected",
            new Dictionary<string, string?>
            {
                ["deviceId"] = "device-1",
                ["name"] = "S26 Ultra",
                ["connectedSeconds"] = "125",
            }));

        Assert.Equal(ActivityCategory.Connection, connected.Category);
        Assert.Equal("S26 Ultra conectado", connected.Text);
        Assert.Equal("S26 Ultra", connected.DeviceName);
        Assert.Equal("device-1", connected.DeviceId);
        Assert.Equal(ActivityCategory.Disconnection, disconnected.Category);
        Assert.Equal("S26 Ultra desconectado após 2.1 min", disconnected.Text);
        Assert.False(connected.IsAlert);
    }

    [Fact]
    public void Alert_filters_include_warnings_and_errors_across_categories()
    {
        var warning = ActivityLog.Create(Entry(
            "A2DP.Connection.RefreshFailed",
            new Dictionary<string, string?> { ["reason"] = "Closed" },
            level: "warning"));
        var audio = ActivityLog.Create(Entry("A2DP.Connection.Refreshed"));
        var usage = ActivityLog.Create(Entry("App.MainWindow.HiddenToTray"));

        Assert.True(warning.IsAlert);
        Assert.True(ActivityLog.Matches(warning, ActivityFilter.Alerts));
        Assert.True(ActivityLog.Matches(warning, ActivityFilter.Connections));
        Assert.False(ActivityLog.Matches(audio, ActivityFilter.Alerts));
        Assert.True(ActivityLog.Matches(audio, ActivityFilter.Audio));
        Assert.True(ActivityLog.Matches(usage, ActivityFilter.Usage));
        Assert.False(ActivityLog.Matches(usage, ActivityFilter.Connections));
    }

    [Fact]
    public void Feed_deduplicates_by_session_and_sequence_and_bounds_its_window()
    {
        var feed = new ActivityFeed();
        Assert.True(feed.Add(Record("session-a", 1, "App.One")));
        Assert.False(feed.Add(Record("session-a", 1, "App.One")));
        Assert.True(feed.Add(Record("session-a", 2, "App.Two")));

        for (var index = 3; index <= ActivityFeed.Capacity + 10; index++)
        {
            feed.Add(Record("session-a", index, $"App.{index}"));
        }

        Assert.Equal(ActivityFeed.Capacity, feed.Count);
        var snapshot = feed.Snapshot(max: 3);
        Assert.Equal(["App.1010", "App.1009", "App.1008"], snapshot.Select(item => item.Event));
    }

    [Fact]
    public void Feed_counts_device_audio_and_alert_events_in_its_window()
    {
        var feed = new ActivityFeed();
        feed.Add(Record("s", 1, "Bluetooth.Device.Connected", ActivityCategory.Connection));
        feed.Add(Record("s", 2, "Bluetooth.Device.Disconnected", ActivityCategory.Disconnection));
        feed.Add(Record("s", 3, "A2DP.Connection.Opened", ActivityCategory.Connection));
        feed.Add(Record("s", 4, "A2DP.Connection.Closed", ActivityCategory.Disconnection));
        feed.Add(Record("s", 5, "A2DP.Connection.RefreshFailed", ActivityCategory.Disconnection, "warning"));

        Assert.Equal(1, feed.DeviceConnections);
        Assert.Equal(1, feed.DeviceDisconnections);
        Assert.Equal(1, feed.AudioOpens);
        Assert.Equal(1, feed.AudioCloses);
        Assert.Equal(1, feed.Alerts);

        feed.Clear();
        Assert.Equal(0, feed.DeviceConnections);
        Assert.Equal(0, feed.Alerts);
    }

    [Fact]
    public void Device_filter_uses_the_structured_device_id()
    {
        var matching = ActivityLog.Create(Entry(
            "Bluetooth.Device.Connected",
            new Dictionary<string, string?>
            {
                ["deviceId"] = "device-1",
                ["name"] = "Phone",
            }));
        var other = ActivityLog.Create(Entry(
            "Bluetooth.Device.Connected",
            new Dictionary<string, string?>
            {
                ["deviceId"] = "device-2",
                ["name"] = "Headset",
            }));

        Assert.True(ActivityLog.Matches(matching, ActivityFilter.All, "device-1"));
        Assert.False(ActivityLog.Matches(other, ActivityFilter.All, "device-1"));
        Assert.True(ActivityLog.Matches(other, ActivityFilter.All, null));
    }

    [Fact]
    public void History_seeded_after_live_events_stays_below_them()
    {
        var start = DateTimeOffset.Parse("2026-12-22T12:00:00Z");
        var feed = new ActivityFeed();
        feed.Add(Record("now", 1, "Live.One") with { TimestampUtc = start });
        feed.Add(Record("now", 2, "Live.Two") with { TimestampUtc = start.AddSeconds(1) });

        // The file also holds the first live event: it was written before the history was read.
        Assert.True(feed.Add(Record("before", 8, "Old.One") with { TimestampUtc = start.AddDays(-2) }));
        Assert.True(feed.Add(Record("before", 9, "Old.Two") with { TimestampUtc = start.AddDays(-1) }));
        Assert.False(feed.Add(Record("now", 1, "Live.One") with { TimestampUtc = start }));

        Assert.Equal(
            ["Live.Two", "Live.One", "Old.Two", "Old.One"],
            feed.Snapshot().Select(item => item.Event));
    }

    [Fact]
    public void A_full_feed_drops_its_oldest_event_and_never_a_live_one_for_history()
    {
        var start = DateTimeOffset.Parse("2026-12-22T12:00:00Z");
        var feed = new ActivityFeed();
        feed.Add(Record("now", 1, "Live") with { TimestampUtc = start });
        for (var index = 1; index < ActivityFeed.Capacity; index++)
        {
            feed.Add(Record("before", index, $"Old.{index}") with { TimestampUtc = start.AddHours(-2).AddSeconds(index) });
        }

        Assert.False(feed.Add(Record("older", 1, "Too.Old") with { TimestampUtc = start.AddDays(-1) }));
        Assert.True(feed.Add(Record("before", 5000, "Newest.Old") with { TimestampUtc = start.AddMinutes(-1) }));

        var snapshot = feed.Snapshot();
        Assert.Equal(ActivityFeed.Capacity, snapshot.Count);
        Assert.Equal(["Live", "Newest.Old"], snapshot.Take(2).Select(item => item.Event));
        Assert.Equal("Old.2", snapshot[^1].Event);
    }

    [Fact]
    public void Technical_values_are_shown_in_portuguese_and_unlisted_events_stay_traceable()
    {
        var closed = ActivityLog.Create(Entry(
            "A2DP.Connection.Closed",
            new Dictionary<string, string?> { ["reason"] = "unexpected", ["state"] = "Closed" }));
        var unlisted = ActivityLog.Create(Entry("HFP.Something.Failed"));

        Assert.Equal("Áudio do telefone encerrado", closed.Text);
        Assert.Equal("Motivo: encerrado pelo celular ou pelo Windows, Estado: fechado", closed.Detail);
        Assert.Equal("Chamadas pelo PC: falha", unlisted.Text);
        Assert.Equal("Evento: HFP.Something.Failed", unlisted.Detail);
    }

    private static DiagnosticLogEntry Entry(
        string eventName,
        IReadOnlyDictionary<string, string?>? data = null,
        string level = "info") => new()
    {
        TimestampUtc = DateTimeOffset.UtcNow,
        Level = level,
        Event = eventName,
        SessionId = "session-a",
        Sequence = 1,
        Data = data ?? new Dictionary<string, string?>(),
    };

    private static ActivityRecord Record(
        string sessionId,
        long sequence,
        string eventName,
        ActivityCategory category = ActivityCategory.Usage,
        string level = "info") => new()
    {
        TimestampUtc = DateTimeOffset.UtcNow,
        Level = level,
        Event = eventName,
        SessionId = sessionId,
        Sequence = sequence,
        Text = eventName,
        Detail = eventName,
        Category = category,
    };
}
