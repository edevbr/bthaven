using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using BTHaven.Windows.Battery;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

/// <summary>
/// Os estados de bateria da interface: cada leitura sem valor diz o motivo e o próximo passo, e
/// nenhum estado sem leitura real exibe número.
/// </summary>
public sealed class BatteryStatusDisplayTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 21, 45, 0, TimeSpan.Zero);

    [Fact]
    public void Normal_reading_names_the_source_and_how_fresh_it_is()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Available, current: State(82, source: WindowsDevicePropertiesBatteryProvider.SourceName, at: Now.AddSeconds(-20))), connected: true);

        Assert.Equal(BatteryStatusKind.Normal, display.Kind);
        Assert.Equal("Bateria em 82%", display.Headline);
        Assert.Equal("Lida agora pelas propriedades do Windows.", display.Explanation);
        Assert.False(display.HasAction);
    }

    [Fact]
    public void Reading_from_gatt_names_the_gatt_service_and_an_older_time()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Available, current: State(60, source: GattBatteryProvider.SourceName, at: Now.AddMinutes(-10))), connected: true);

        Assert.Equal("Lida 21:35 pelo serviço de bateria Bluetooth (GATT).", display.Explanation);
    }

    [Fact]
    public void Unknown_source_is_omitted_instead_of_invented()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Available, current: State(60, source: "vendor-x", at: Now.AddMinutes(-10))), connected: true);

        Assert.Equal("Lida 21:35.", display.Explanation);
    }

    [Fact]
    public void Charging_says_so_in_the_note_and_the_headline()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Available, current: State(64, charging: true)), connected: true);

        Assert.Equal(BatteryStatusKind.Charging, display.Kind);
        Assert.Equal("Carregando", display.Note);
        Assert.Equal("Carregando, 64%", display.Headline);
        Assert.True(display.IsCharging);
    }

    [Fact]
    public void Low_and_critical_explain_the_threshold()
    {
        var low = Display(Entry(BatteryTelemetryStatus.Available, current: State(18)), connected: true);
        var critical = Display(Entry(BatteryTelemetryStatus.Available, current: State(8)), connected: true);

        Assert.Equal("Bateria baixa, 18%", low.Headline);
        Assert.Contains("Abaixo de 20%", low.Explanation, StringComparison.Ordinal);
        Assert.Equal("Bateria crítica, 8%", critical.Headline);
        Assert.Contains("Abaixo de 10%", critical.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Last_reading_of_a_disconnected_device_asks_to_connect_and_keeps_the_dimmed_value()
    {
        var yesterday = new DateTimeOffset(2026, 10, 8, 21, 10, 0, TimeSpan.Zero);
        var display = Display(Entry(BatteryTelemetryStatus.Unavailable, last: State(74, at: yesterday)), connected: false);

        Assert.Equal(BatteryStatusKind.LastReading, display.Kind);
        Assert.Equal("74%", display.Value);
        Assert.True(display.IsStale);
        Assert.Equal("lido ontem 21:10", display.Note);
        Assert.Equal("Última leitura, ontem 21:10", display.Headline);
        Assert.Contains("desconectado", display.Explanation, StringComparison.Ordinal);
        Assert.Equal(BatteryAction.Connect, display.Action);
        Assert.Equal("Conectar", display.ActionLabel);
    }

    [Fact]
    public void Last_reading_of_a_connected_device_asks_to_retry()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Unavailable, last: State(74, at: Now.AddHours(-3))), connected: true);

        Assert.Equal(BatteryAction.Retry, display.Action);
        Assert.Equal("Tentar de novo", display.ActionLabel);
        Assert.Contains("não respondeu", display.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Querying_is_a_dash_with_no_action()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Loading), connected: true);

        Assert.Equal(BatteryStatusKind.Querying, display.Kind);
        Assert.Equal("Sem leitura", display.Value);
        Assert.Equal("Consultando…", display.Headline);
        Assert.False(display.HasAction);
        Assert.Equal(string.Empty, display.ActionLabel);
    }

    [Fact]
    public void Not_queried_offers_to_query()
    {
        var display = Display(null, connected: true);

        Assert.Equal(BatteryStatusKind.NotQueried, display.Kind);
        Assert.Equal("Consultar", display.ActionLabel);
    }

    [Fact]
    public void Disconnected_device_says_to_connect_and_offers_connect()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Unavailable), connected: false);

        Assert.Equal(BatteryStatusKind.Disconnected, display.Kind);
        Assert.Equal("Sem leitura", display.Value);
        Assert.Equal("Conecte para ver", display.Note);
        Assert.Equal("Conecte para ver a bateria", display.Headline);
        Assert.Equal("Aparelhos desconectados não informam bateria.", display.Explanation);
        Assert.Equal(BatteryAction.Connect, display.Action);
        Assert.Equal("Conectar", display.ActionLabel);
    }

    [Fact]
    public void A_connected_device_that_does_not_report_battery_gets_the_reason_and_the_longer_why()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Unavailable), connected: true);

        Assert.Equal(BatteryStatusKind.NotReported, display.Kind);
        Assert.Equal("Sem leitura", display.Value);
        Assert.Equal("Bateria não informada", display.Note);
        Assert.Equal("O aparelho não informou a bateria", display.Headline);
        Assert.Contains("GATT", display.Explanation, StringComparison.Ordinal);
        Assert.Contains("não estima", display.Explanation, StringComparison.Ordinal);
        Assert.NotEqual(string.Empty, display.Why);
        Assert.Equal(BatteryAction.Retry, display.Action);
        Assert.Equal(0d, display.Fraction);
        Assert.Equal(BatteryLevel.Unknown, display.Level);
    }

    [Fact]
    public void Failed_query_points_to_the_advanced_tab_and_the_logs()
    {
        var display = Display(Entry(BatteryTelemetryStatus.Failed), connected: true);

        Assert.Equal(BatteryStatusKind.Failed, display.Kind);
        Assert.Equal("Falha na consulta", display.Note);
        Assert.Equal("Não foi possível consultar", display.Headline);
        Assert.Contains("logs", display.Explanation, StringComparison.Ordinal);
        Assert.Equal("Tentar de novo", display.ActionLabel);
    }

    [Fact]
    public void Only_states_with_a_real_reading_show_a_number()
    {
        var withoutReading = new[]
        {
            Display(null, connected: true),
            Display(null, connected: false),
            Display(Entry(BatteryTelemetryStatus.Loading), connected: true),
            Display(Entry(BatteryTelemetryStatus.Unavailable), connected: true),
            Display(Entry(BatteryTelemetryStatus.Unavailable), connected: false),
            Display(Entry(BatteryTelemetryStatus.Failed), connected: true),
            Display(Entry(BatteryTelemetryStatus.Available, current: State(null)), connected: true),
        };

        Assert.All(withoutReading, display =>
        {
            Assert.Equal("Sem leitura", display.Value);
            Assert.Null(display.Percentage);
            Assert.Equal(0d, display.Fraction);
            Assert.NotEqual(string.Empty, display.Headline);
        });
    }

    [Fact]
    public void Row_view_model_knows_the_connection_and_tells_a_phone_that_does_not_report_from_one_that_is_off()
    {
        var unavailable = new BatteryTelemetryEntry { DeviceId = "d", Status = BatteryTelemetryStatus.Unavailable };

        var connected = new DeviceRowViewModel(Device(connected: true), unavailable);
        var disconnected = new DeviceRowViewModel(Device(connected: false), unavailable);

        Assert.Equal("Bateria não informada", connected.BatteryNote);
        Assert.Equal("Conecte para ver", disconnected.BatteryNote);
        Assert.Contains("o aparelho não informou a bateria", connected.TelemetryAutomationText, StringComparison.Ordinal);
        Assert.Contains("conecte para ver a bateria", disconnected.TelemetryAutomationText, StringComparison.Ordinal);

        connected.Update(Device(connected: false), unavailable, mediaEnabled: false, preference: BluetoothDevicePreference.None);
        Assert.Equal("Conecte para ver", connected.BatteryNote);
    }

    [Fact]
    public void Screen_reader_text_reads_the_value_and_flags_stale_or_charging()
    {
        var stale = new DeviceRowViewModel(
            Device(connected: false),
            new BatteryTelemetryEntry
            {
                DeviceId = "d",
                Status = BatteryTelemetryStatus.Unavailable,
                LastAvailable = State(74, at: DateTimeOffset.Now.AddDays(-1)),
            });
        var charging = new DeviceRowViewModel(
            Device(connected: true),
            new BatteryTelemetryEntry
            {
                DeviceId = "d",
                Status = BatteryTelemetryStatus.Available,
                Current = State(64, charging: true, at: DateTimeOffset.Now),
            });

        Assert.Contains("Bateria 74%, lido", stale.TelemetryAutomationText, StringComparison.Ordinal);
        Assert.Contains("Bateria 64%, carregando", charging.TelemetryAutomationText, StringComparison.Ordinal);
    }

    [Fact]
    public void Primary_action_follows_connection_and_media_state()
    {
        // A device Windows has not connected gets no action: the app never connects it.
        var disconnected = new DeviceRowViewModel(Device(connected: false));
        Assert.Equal(string.Empty, disconnected.PrimaryActionLabel);
        Assert.False(disconnected.HasMediaAction);
        Assert.False(disconnected.ShowAccentAction);

        var connected = new DeviceRowViewModel(Device(connected: true));
        Assert.Equal("Ativar áudio", connected.PrimaryActionLabel);
        Assert.True(connected.ShowAccentAction);

        Assert.True(connected.TryBeginMediaToggle(requested: true));
        Assert.Equal("Conectando áudio…", connected.PrimaryActionLabel);
        Assert.False(connected.MediaToggleEnabled);

        connected.CompleteMediaToggle(mediaEnabled: true);
        Assert.Equal("Desativar áudio", connected.PrimaryActionLabel);
        Assert.False(connected.ShowAccentAction);
        Assert.True(connected.ShowQuietAction);

        Assert.True(connected.TryBeginMediaToggle(requested: false));
        Assert.Equal("Desligando áudio…", connected.PrimaryActionLabel);
        connected.CompleteMediaToggle(mediaEnabled: false);
        Assert.Equal("Ativar áudio", connected.PrimaryActionLabel);
    }

    [Fact]
    public void A_device_without_media_support_has_no_primary_action()
    {
        var mouse = new DeviceRowViewModel(new BluetoothDeviceModel
        {
            Id = "m",
            Name = "Mouse",
            Transport = BluetoothTransport.LowEnergy,
            Category = BluetoothDeviceCategory.Mouse,
            Capabilities = BluetoothCapabilities.Ble,
            IsPaired = true,
            IsPresent = true,
            IsConnected = true,
        });

        Assert.Equal(string.Empty, mouse.PrimaryActionLabel);
        Assert.False(mouse.ShowAccentAction);
        Assert.False(mouse.ShowQuietAction);
    }

    private static BatteryRowDisplay Display(BatteryTelemetryEntry? entry, bool connected) =>
        BatteryRowDisplay.From(entry, Now, Utc, connected);

    private static BatteryTelemetryEntry Entry(
        BatteryTelemetryStatus status,
        BatteryState? current = null,
        BatteryState? last = null) =>
        new() { DeviceId = "d", Status = status, Current = current, LastAvailable = last };

    private static BatteryState State(
        int? percentage,
        bool charging = false,
        DateTimeOffset? at = null,
        string source = "test") =>
        new()
        {
            Percentage = percentage,
            IsCharging = charging ? true : null,
            Source = source,
            LastUpdated = at ?? Now,
            Confidence = BatteryConfidence.High,
        };

    private static BluetoothDeviceModel Device(bool connected) =>
        new()
        {
            Id = "d",
            Name = "Aparelho",
            Transport = BluetoothTransport.Classic,
            Category = BluetoothDeviceCategory.Smartphone,
            Capabilities = BluetoothCapabilities.MediaAudio,
            IsPaired = true,
            IsPresent = true,
            IsConnected = connected,
        };
}
