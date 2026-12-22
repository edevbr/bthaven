using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

/// <summary>
/// Regras do flyout da bandeja que nao dependem de UI: a bateria compacta (nunca um numero
/// inventado), o estado de cada linha, o agrupamento Conectados/Emparelhados e a posicao da
/// janela perto da barra de tarefas.
/// </summary>
public sealed class BatteryRowDisplayTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Now = new(2026, 10, 7, 22, 40, 0, TimeSpan.Zero);

    [Fact]
    public void Current_reading_shows_the_percentage_and_a_bar_fraction()
    {
        var display = BatteryRowDisplay.From(Entry(current: State(82)), Now, Utc);

        Assert.Equal("82%", display.Value);
        Assert.Equal(0.82, display.Fraction, precision: 3);
        Assert.False(display.IsStale);
        Assert.Equal(BatteryLevel.Normal, display.Level);
        Assert.Equal(string.Empty, display.Note);
    }

    [Theory]
    [InlineData(21, BatteryLevel.Normal)]
    [InlineData(20, BatteryLevel.Low)]
    [InlineData(11, BatteryLevel.Low)]
    [InlineData(10, BatteryLevel.Critical)]
    [InlineData(0, BatteryLevel.Critical)]
    public void Level_follows_the_low_and_critical_thresholds(int percentage, BatteryLevel expected)
    {
        Assert.Equal(expected, BatteryRowDisplay.From(Entry(current: State(percentage)), Now, Utc).Level);
    }

    [Fact]
    public void Charging_reading_is_never_flagged_low()
    {
        var display = BatteryRowDisplay.From(Entry(current: State(8, charging: true)), Now, Utc);

        Assert.True(display.IsCharging);
        Assert.Equal("Carregando", display.Note);
        Assert.Equal(BatteryLevel.Normal, display.Level);
    }

    [Fact]
    public void Missing_percentage_is_a_dash_and_an_empty_bar_not_a_guess()
    {
        var display = BatteryRowDisplay.From(Entry(current: State(null)), Now, Utc);

        Assert.Equal("Sem leitura", display.Value);
        Assert.Null(display.Percentage);
        Assert.Equal(0d, display.Fraction);
        Assert.Equal(BatteryLevel.Unknown, display.Level);
        Assert.Equal("Indisponível", display.Note);
    }

    [Fact]
    public void No_telemetry_at_all_never_shows_a_number_and_says_why()
    {
        var notQueried = BatteryRowDisplay.From(null, Now, Utc);
        var notReported = BatteryRowDisplay.From(Entry(status: BatteryTelemetryStatus.Unavailable), Now, Utc);

        Assert.Equal(BatteryStatusKind.NotQueried, notQueried.Kind);
        Assert.Equal("Sem leitura", notQueried.Value);
        Assert.Equal("Não consultada", notQueried.Note);
        Assert.Equal(BatteryStatusKind.NotReported, notReported.Kind);
        Assert.Equal("Sem leitura", notReported.Value);
        Assert.Equal("Bateria não informada", notReported.Note);
    }

    [Fact]
    public void Loading_without_a_reading_says_so()
    {
        var display = BatteryRowDisplay.From(Entry(status: BatteryTelemetryStatus.Loading), Now, Utc);

        Assert.Equal("Sem leitura", display.Value);
        Assert.Equal("Consultando", display.Note);
    }

    [Fact]
    public void Last_known_reading_is_stale_and_carries_when_it_was_read()
    {
        var display = BatteryRowDisplay.From(
            Entry(last: State(55, at: new DateTimeOffset(2026, 10, 7, 18, 42, 0, TimeSpan.Zero))), Now, Utc);

        Assert.Equal("55%", display.Value);
        Assert.True(display.IsStale);
        Assert.Equal("lido 18:42", display.Note);
    }

    [Fact]
    public void A_low_last_known_reading_still_warns()
    {
        var display = BatteryRowDisplay.From(
            Entry(last: State(18, at: new DateTimeOffset(2026, 10, 6, 21, 10, 0, TimeSpan.Zero))), Now, Utc);

        Assert.Equal(BatteryLevel.Low, display.Level);
        Assert.Equal("lido ontem 21:10", display.Note);
    }

    [Fact]
    public void Reading_time_depends_on_how_old_it_is()
    {
        var reading = new DateTimeOffset(2026, 10, 1, 9, 5, 0, TimeSpan.Zero);

        Assert.Equal("09:05", BatteryRowDisplay.FormatWhen(reading, reading.AddHours(2), Utc));
        Assert.Equal("ontem 09:05", BatteryRowDisplay.FormatWhen(reading, reading.AddDays(1), Utc));
        Assert.Equal("01/10", BatteryRowDisplay.FormatWhen(reading, reading.AddDays(6), Utc));
    }

    [Fact]
    public void Day_boundaries_use_the_local_zone_not_utc()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("utc-3", TimeSpan.FromHours(-3), "utc-3", "utc-3");
        // 01:30 UTC de 8/10 ainda e 22:30 de 7/10 em UTC-3: a mesma noite, nao "ontem".
        var reading = new DateTimeOffset(2026, 10, 8, 1, 30, 0, TimeSpan.Zero);
        var now = new DateTimeOffset(2026, 10, 8, 2, 40, 0, TimeSpan.Zero);

        Assert.Equal("22:30", BatteryRowDisplay.FormatWhen(reading, now, zone));
    }

    private static BatteryTelemetryEntry Entry(
        BatteryState? current = null,
        BatteryState? last = null,
        BatteryTelemetryStatus status = BatteryTelemetryStatus.Available) =>
        new() { DeviceId = "d", Status = status, Current = current, LastAvailable = last };

    private static BatteryState State(int? percentage, bool charging = false, DateTimeOffset? at = null) =>
        new()
        {
            Percentage = percentage,
            IsCharging = charging ? true : null,
            Source = "test",
            LastUpdated = at ?? Now,
            Confidence = BatteryConfidence.High,
        };
}

public sealed class DeviceRowHubStateTests
{
    [Fact]
    public void Connected_media_device_shows_the_switch_and_no_connect_button()
    {
        var row = new DeviceRowViewModel(Device(connected: true), mediaEnabled: true);

        Assert.True(row.ShowMediaSwitch);
        Assert.False(row.ShowConnectButton);
        Assert.Equal("Áudio de mídia ativo", row.HubStatusText);
    }

    [Fact]
    public void Connected_media_device_with_audio_off_says_so()
    {
        var row = new DeviceRowViewModel(Device(connected: true));

        Assert.True(row.ShowMediaSwitch);
        Assert.Equal("Conectado, mídia desligada", row.HubStatusText);
    }

    [Fact]
    public void Present_disconnected_media_device_offers_no_action_because_the_app_never_connects_it()
    {
        var row = new DeviceRowViewModel(Device(connected: false));

        Assert.False(row.ShowConnectButton);
        Assert.False(row.ShowMediaSwitch);
        Assert.False(row.TryBeginMediaToggle(requested: true));
        Assert.Equal("Emparelhado, presente", row.HubStatusText);
    }

    [Fact]
    public void Absent_device_offers_no_action_because_windows_reconnects_it_on_its_own()
    {
        var row = new DeviceRowViewModel(Device(connected: false, present: false, category: BluetoothDeviceCategory.Mouse, capabilities: BluetoothCapabilities.None));

        Assert.False(row.ShowConnectButton);
        Assert.False(row.ShowMediaSwitch);
        Assert.Equal("Emparelhado, desconectado", row.HubStatusText);
    }

    [Fact]
    public void Connected_non_media_device_shows_its_transport_and_no_action()
    {
        var row = new DeviceRowViewModel(Device(connected: true, category: BluetoothDeviceCategory.Keyboard, capabilities: BluetoothCapabilities.None, transport: BluetoothTransport.LowEnergy));

        Assert.False(row.ShowMediaSwitch);
        Assert.False(row.ShowConnectButton);
        Assert.Equal("Conectado (LE)", row.HubStatusText);
    }

    [Fact]
    public void Turning_off_audio_after_windows_dropped_the_link_keeps_the_button_slot_for_the_spinner()
    {
        var row = new DeviceRowViewModel(Device(connected: false), mediaEnabled: true);

        Assert.True(row.TryBeginMediaToggle(requested: false));

        Assert.True(row.ShowConnectButton);
        Assert.False(row.ShowMediaSwitch);
        Assert.Equal("Desligando áudio…", row.HubStatusText);

        row.CompleteMediaToggle(mediaEnabled: false);
        Assert.Equal("Emparelhado, presente", row.HubStatusText);
        Assert.False(row.ShowConnectButton);
    }

    [Fact]
    public void Active_audio_on_a_not_yet_connected_device_turns_the_button_into_the_switch()
    {
        var row = new DeviceRowViewModel(Device(connected: false), mediaEnabled: true);

        Assert.True(row.ShowMediaSwitch);
        Assert.False(row.ShowConnectButton);
        Assert.Equal("Áudio de mídia ativo", row.HubStatusText);
    }

    [Fact]
    public void Row_battery_properties_follow_the_telemetry()
    {
        var row = new DeviceRowViewModel(Device(connected: true), telemetry: new BatteryTelemetryEntry
        {
            DeviceId = "d",
            Status = BatteryTelemetryStatus.Available,
            Current = new BatteryState { Percentage = 64, IsCharging = true, Source = "t", LastUpdated = DateTimeOffset.Now },
        });

        Assert.Equal("64%", row.BatteryValueText);
        Assert.True(row.BatteryHasPercentage);
        Assert.True(row.BatteryIsCharging);
        Assert.Equal(0.64, row.BatteryFraction, precision: 3);

        row.Update(Device(connected: true), telemetry: null, mediaEnabled: false, preference: BluetoothDevicePreference.None);
        Assert.Equal("Sem leitura", row.BatteryValueText);
        Assert.False(row.BatteryHasPercentage);
        Assert.Equal(BatteryLevel.Unknown, row.BatteryLevel);
    }

    private static BluetoothDeviceModel Device(
        bool connected,
        bool present = true,
        BluetoothDeviceCategory category = BluetoothDeviceCategory.Smartphone,
        BluetoothCapabilities capabilities = BluetoothCapabilities.MediaAudio,
        BluetoothTransport transport = BluetoothTransport.Classic) =>
        new()
        {
            Id = "d",
            Name = "Dispositivo",
            Transport = transport,
            Category = category,
            Capabilities = capabilities,
            IsPaired = true,
            IsPresent = present || connected,
            IsConnected = connected,
        };
}

public sealed class DeviceHubTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 7, 22, 40, 0, TimeSpan.Zero);

    [Fact]
    public void Splits_connected_from_paired_and_skips_unpaired_disconnected_devices()
    {
        var hub = new DeviceHub();

        hub.Synchronize(
        [
            Item("phone", connected: true),
            Item("speaker", connected: false),
            Item("stranger", connected: false, paired: false),
        ], Now);

        Assert.Equal(new[] { "phone" }, hub.Connected.Select(row => row.Id));
        Assert.Equal(new[] { "speaker" }, hub.Paired.Select(row => row.Id));
        Assert.Equal("1 conectado, 2 emparelhados", hub.Summary);
        Assert.True(hub.HasConnected);
        Assert.True(hub.HasPaired);
    }

    [Fact]
    public void Active_media_audio_counts_as_connected_even_before_windows_reports_it()
    {
        var hub = new DeviceHub();

        hub.Synchronize([Item("phone", connected: false, mediaActive: true)], Now);

        Assert.Equal(new[] { "phone" }, hub.Connected.Select(row => row.Id));
        Assert.Empty(hub.Paired);
    }

    [Fact]
    public void Device_moves_between_groups_keeping_the_same_row_and_its_busy_state()
    {
        var hub = new DeviceHub();
        hub.Synchronize([Item("phone", connected: true)], Now);
        var row = hub.Connected.Single();
        Assert.True(row.TryBeginMediaToggle(requested: true));

        hub.Synchronize([Item("phone", connected: false)], Now);

        Assert.Same(row, hub.Paired.Single());
        Assert.Empty(hub.Connected);
        Assert.True(row.MediaToggleBusy);
    }

    [Fact]
    public void Removed_devices_leave_the_lists_and_the_summary_follows()
    {
        var hub = new DeviceHub();
        hub.Synchronize([Item("a", connected: true), Item("b", connected: false)], Now);

        hub.Synchronize([Item("a", connected: true)], Now);

        Assert.Single(hub.Connected);
        Assert.Empty(hub.Paired);
        Assert.False(hub.HasPaired);
        Assert.Equal("1 conectado, 1 emparelhado", hub.Summary);
        Assert.False(hub.TryGetRow("b", out _));
    }

    [Fact]
    public void Keeps_the_order_given_by_the_caller_and_reorders_in_place()
    {
        var hub = new DeviceHub();
        hub.Synchronize([Item("a", connected: true), Item("b", connected: true), Item("c", connected: true)], Now);
        var first = hub.Connected[0];

        hub.Synchronize([Item("c", connected: true), Item("a", connected: true), Item("b", connected: true)], Now);

        Assert.Equal(new[] { "c", "a", "b" }, hub.Connected.Select(row => row.Id));
        Assert.Same(first, hub.Connected[1]);
    }

    [Fact]
    public void Empty_inventory_says_there_is_nothing_paired()
    {
        var hub = new DeviceHub();

        hub.Synchronize([], Now);

        Assert.Equal("Nenhum dispositivo emparelhado", hub.Summary);
        Assert.False(hub.HasConnected);
        Assert.False(hub.HasPaired);
    }

    [Fact]
    public void The_updated_stamp_moves_only_when_something_shown_changed()
    {
        var hub = new DeviceHub();
        var device = Item("a", connected: true);
        hub.Synchronize([device], Now);

        hub.Synchronize([device], Now.AddSeconds(30));
        Assert.Equal(Now, hub.LastChangedAt);

        hub.Synchronize([Item("a", connected: false)], Now.AddSeconds(60));
        Assert.Equal(Now.AddSeconds(60), hub.LastChangedAt);
    }

    [Fact]
    public void Telemetry_update_changes_only_the_affected_row_and_the_timestamp()
    {
        var hub = new DeviceHub();
        hub.Synchronize([Item("a", connected: true), Item("b", connected: true)], Now);
        var later = Now.AddSeconds(30);

        hub.UpdateTelemetry(Item("b", connected: true, battery: 41), later);

        Assert.Equal("Sem leitura", hub.Connected[0].BatteryValueText);
        Assert.Equal("41%", hub.Connected[1].BatteryValueText);
        Assert.Equal(later, hub.LastChangedAt);
        Assert.Equal(new[] { "a", "b" }, hub.Connected.Select(row => row.Id));
    }

    [Fact]
    public void Telemetry_for_an_unknown_device_is_ignored()
    {
        var hub = new DeviceHub();
        hub.Synchronize([Item("a", connected: true)], Now);

        hub.UpdateTelemetry(Item("ghost", connected: true, battery: 90), Now.AddSeconds(5));

        Assert.Equal(Now, hub.LastChangedAt);
    }

    [Theory]
    [InlineData(0, "Atualizado agora")]
    [InlineData(1, "Atualizado agora")]
    [InlineData(12, "Atualizado há 12 s")]
    [InlineData(59, "Atualizado há 59 s")]
    [InlineData(180, "Atualizado há 3 min")]
    public void Formats_how_long_ago_the_hub_changed(int secondsAgo, string expected)
    {
        Assert.Equal(expected, DeviceHub.FormatUpdated(Now.AddSeconds(-secondsAgo), Now));
    }

    private static HubDevice Item(
        string id,
        bool connected,
        bool paired = true,
        bool mediaActive = false,
        int? battery = null) =>
        new(
            new BluetoothDeviceModel
            {
                Id = id,
                Name = id,
                Category = BluetoothDeviceCategory.Smartphone,
                Capabilities = BluetoothCapabilities.MediaAudio,
                IsPaired = paired,
                IsPresent = true,
                IsConnected = connected,
            },
            battery is int percentage
                ? new BatteryTelemetryEntry
                {
                    DeviceId = id,
                    Status = BatteryTelemetryStatus.Available,
                    Current = new BatteryState { Percentage = percentage, Source = "t", LastUpdated = Now },
                }
                : null,
            mediaActive,
            BluetoothDevicePreference.None);
}

public sealed class HubFlyoutPlacementTests
{
    // Monitor 1920x1080 com barra de 48 px em cada borda possivel.
    private static readonly PixelRect Monitor = new(0, 0, 1920, 1080);

    [Fact]
    public void Bottom_taskbar_anchors_to_the_bottom_right_corner_above_the_bar()
    {
        var work = new PixelRect(0, 0, 1920, 1032);

        var rect = HubFlyoutPlacement.Compute(work, Monitor, width: 392, height: 500, margin: 12);

        Assert.Equal(TaskbarEdge.Bottom, HubFlyoutPlacement.DetectTaskbarEdge(work, Monitor));
        Assert.Equal(new PixelRect(1920 - 392 - 12, 1032 - 500 - 12, 392, 500), rect);
    }

    [Fact]
    public void Top_taskbar_anchors_below_the_bar_on_the_right()
    {
        var work = new PixelRect(0, 48, 1920, 1032);

        var rect = HubFlyoutPlacement.Compute(work, Monitor, 392, 500, 12);

        Assert.Equal(TaskbarEdge.Top, HubFlyoutPlacement.DetectTaskbarEdge(work, Monitor));
        Assert.Equal(new PixelRect(1920 - 392 - 12, 48 + 12, 392, 500), rect);
    }

    [Fact]
    public void Left_taskbar_anchors_to_the_bottom_left()
    {
        var work = new PixelRect(48, 0, 1872, 1080);

        var rect = HubFlyoutPlacement.Compute(work, Monitor, 392, 500, 12);

        Assert.Equal(TaskbarEdge.Left, HubFlyoutPlacement.DetectTaskbarEdge(work, Monitor));
        Assert.Equal(new PixelRect(48 + 12, 1080 - 500 - 12, 392, 500), rect);
    }

    [Fact]
    public void Right_taskbar_anchors_to_the_bottom_right_beside_the_bar()
    {
        var work = new PixelRect(0, 0, 1872, 1080);

        var rect = HubFlyoutPlacement.Compute(work, Monitor, 392, 500, 12);

        Assert.Equal(TaskbarEdge.Right, HubFlyoutPlacement.DetectTaskbarEdge(work, Monitor));
        Assert.Equal(new PixelRect(1872 - 392 - 12, 1080 - 500 - 12, 392, 500), rect);
    }

    [Fact]
    public void Auto_hidden_taskbar_is_treated_as_bottom()
    {
        Assert.Equal(TaskbarEdge.Bottom, HubFlyoutPlacement.DetectTaskbarEdge(Monitor, Monitor));
    }

    [Fact]
    public void Height_is_clamped_to_the_work_area_so_the_list_scrolls_instead()
    {
        var work = new PixelRect(0, 0, 1920, 1032);

        var rect = HubFlyoutPlacement.Compute(work, Monitor, 392, height: 4000, margin: 12);

        Assert.Equal(1032 - 24, rect.Height);
        Assert.Equal(12, rect.Y);
    }

    [Fact]
    public void Monitor_not_at_the_origin_places_inside_its_own_work_area()
    {
        var secondary = new PixelRect(1920, 0, 2560, 1440);
        var work = new PixelRect(1920, 0, 2560, 1392);

        var rect = HubFlyoutPlacement.Compute(work, secondary, 392, 600, 12);

        Assert.Equal(new PixelRect(1920 + 2560 - 392 - 12, 1392 - 600 - 12, 392, 600), rect);
    }
}

public sealed class ReopenGuardTests
{
    [Fact]
    public void Nothing_is_blocked_before_any_auto_hide_even_at_tick_zero()
    {
        var guard = new ReopenGuard(350);

        Assert.False(guard.IsBlocked(0));
        Assert.False(guard.IsBlocked(long.MaxValue));
    }

    [Fact]
    public void The_click_that_stole_focus_cannot_reopen_the_panel_it_just_closed()
    {
        var guard = new ReopenGuard(350);

        guard.NoteAutoHide(10_000);

        Assert.True(guard.IsBlocked(10_000));
        Assert.True(guard.IsBlocked(10_350));
    }

    [Fact]
    public void A_later_click_opens_the_panel_again()
    {
        var guard = new ReopenGuard(350);

        guard.NoteAutoHide(10_000);

        Assert.False(guard.IsBlocked(10_351));
        Assert.False(guard.IsBlocked(60_000));
    }
}
