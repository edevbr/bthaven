using BTHaven.Core.Devices;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

/// <summary>
/// O switch de midia e ligado so por binding, entao o modelo da linha precisa publicar cada
/// transicao que a UI deve exibir: pedido do usuario, ocupado, rollback de falha e
/// reconciliacao (desconexao externa). Um valor local escrito pela pagina venceria o binding
/// de uma via e prenderia o controle no estado errado - por isso a pagina nunca escreve
/// IsOn/IsEnabled e estas transicoes vivem aqui.
/// </summary>
public sealed class DeviceRowViewModelTests
{
    [Fact]
    public void Media_toggle_is_enabled_only_for_a_media_device_windows_connected()
    {
        Assert.True(DeviceRowViewModel.SupportsMediaToggle(Device()));
        Assert.True(new DeviceRowViewModel(Device()).MediaToggleEnabled);

        Assert.False(new DeviceRowViewModel(Device(isPaired: false)).MediaToggleEnabled);
        Assert.False(new DeviceRowViewModel(Device(isPresent: false)).MediaToggleEnabled);
        Assert.False(new DeviceRowViewModel(Device(isConnected: false)).MediaToggleEnabled);
        Assert.False(new DeviceRowViewModel(Device(category: BluetoothDeviceCategory.Unknown, capabilities: BluetoothCapabilities.None)).MediaToggleEnabled);
    }

    [Fact]
    public void Active_audio_on_a_disconnected_device_can_only_be_turned_off()
    {
        var row = new DeviceRowViewModel(Device(isConnected: false), mediaEnabled: true);
        Assert.True(row.MediaToggleEnabled);

        Assert.True(row.TryBeginMediaToggle(requested: false));
        row.CompleteMediaToggle(mediaEnabled: false);

        // Off on a link Windows does not have: nothing may offer to turn it back on.
        Assert.False(row.MediaToggleEnabled);
        Assert.False(row.TryBeginMediaToggle(requested: true));
        Assert.False(row.ShowConnectButton);
    }

    [Fact]
    public void User_request_owns_the_displayed_state_and_disables_the_switch_while_busy()
    {
        var row = new DeviceRowViewModel(Device());
        var changes = Record(row);

        Assert.True(row.TryBeginMediaToggle(requested: true));

        Assert.True(row.MediaEnabled);
        Assert.True(row.MediaToggleBusy);
        Assert.False(row.MediaToggleEnabled);
        Assert.Equal(new[] { "MediaToggleBusy", "MediaEnabled", "MediaToggleEnabled" }, changes);
    }

    [Fact]
    public void Binding_echo_does_not_start_a_second_operation()
    {
        var row = new DeviceRowViewModel(Device());
        var changes = Record(row);

        // O binding reaplica o valor exibido (item realizado pela virtualizacao da lista): nao ha
        // clique, entao nenhuma operacao comeca e o modelo nao notifica ninguem.
        Assert.False(row.TryBeginMediaToggle(requested: false));
        Assert.False(row.MediaToggleBusy);
        Assert.Empty(changes);

        row.CompleteMediaToggle(mediaEnabled: true);
        Assert.False(row.TryBeginMediaToggle(requested: true));
        Assert.False(row.MediaToggleBusy);
    }

    [Fact]
    public void Reconciliation_does_not_overwrite_the_request_while_busy()
    {
        var row = new DeviceRowViewModel(Device());
        row.TryBeginMediaToggle(requested: true);

        // Um evento do watcher durante a conexao reconcilia a linha sem apagar o pedido exibido.
        row.Update(Device(), telemetry: null, mediaEnabled: false, preference: BluetoothDevicePreference.None);

        Assert.True(row.MediaEnabled);
        Assert.False(row.MediaToggleEnabled);
    }

    [Fact]
    public void Failed_connection_rolls_the_switch_back_and_reenables_it()
    {
        var row = new DeviceRowViewModel(Device());
        row.TryBeginMediaToggle(requested: true);
        var changes = Record(row);

        row.CompleteMediaToggle(mediaEnabled: false);

        Assert.False(row.MediaEnabled);
        Assert.False(row.MediaToggleBusy);
        Assert.True(row.MediaToggleEnabled);
        Assert.Equal(new[] { "MediaToggleBusy", "MediaEnabled", "MediaToggleEnabled" }, changes);
    }

    [Fact]
    public void External_disconnect_reaches_the_switch_through_reconciliation()
    {
        var row = new DeviceRowViewModel(Device(), mediaEnabled: true);
        var changes = Record(row);

        row.Update(Device(), telemetry: null, mediaEnabled: false, preference: BluetoothDevicePreference.None);

        Assert.False(row.MediaEnabled);
        Assert.True(row.MediaToggleEnabled);
        Assert.Equal(new[] { "MediaEnabled" }, changes);
    }

    [Fact]
    public void Completion_reports_the_capacity_of_the_last_reconciled_model()
    {
        var row = new DeviceRowViewModel(Device());
        row.TryBeginMediaToggle(requested: true);
        // O dispositivo sai de alcance durante a operacao: a conclusao nao pode reabilitar a linha.
        row.Update(Device(isPresent: false), telemetry: null, mediaEnabled: false, preference: BluetoothDevicePreference.None);

        row.CompleteMediaToggle(mediaEnabled: false);

        Assert.False(row.MediaToggleEnabled);
        Assert.False(row.TryBeginMediaToggle(requested: true));
    }

    [Fact]
    public void Alias_is_display_only_and_preference_badges_are_exposed()
    {
        var row = new DeviceRowViewModel(
            Device(),
            preference: new BluetoothDevicePreference { Alias = "Fone da sala", IsPinned = true, IsFavorite = true });

        // O id real continua sendo a identidade; o apelido so muda o que a linha exibe.
        Assert.Equal("container:logical-1", row.Id);
        Assert.Equal("Fones da Ana", row.Name);
        Assert.Equal("Fone da sala", row.DisplayName);
        Assert.True(row.IsPinned);
        Assert.True(row.IsFavorite);
        Assert.Equal("\uE718", row.PreferenceGlyph);
        Assert.Equal("Fixado e favorito", row.PreferenceAutomationText);
        Assert.Contains("Fone da sala", row.MediaAutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_preference_the_row_keeps_the_observed_name_and_no_badge()
    {
        var row = new DeviceRowViewModel(Device());

        Assert.Equal("Fones da Ana", row.DisplayName);
        Assert.False(row.IsPinned);
        Assert.False(row.IsFavorite);
        Assert.Equal(string.Empty, row.PreferenceGlyph);
        Assert.Equal(string.Empty, row.PreferenceAutomationText);
    }

    [Fact]
    public void Reconciliation_clears_a_stale_badge_and_display_name()
    {
        var row = new DeviceRowViewModel(
            Device(),
            preference: new BluetoothDevicePreference { IsPinned = true, IsFavorite = true, Alias = "Sala" });

        row.Update(Device(), telemetry: null, mediaEnabled: false, preference: BluetoothDevicePreference.None);

        Assert.False(row.IsPinned);
        Assert.False(row.IsFavorite);
        Assert.Equal("Fones da Ana", row.DisplayName);
        Assert.Equal(string.Empty, row.PreferenceGlyph);
        Assert.Equal("\uE734", new DeviceRowViewModel(Device(), preference: new BluetoothDevicePreference { IsFavorite = true }).PreferenceGlyph);
    }

    [Fact]
    public void Every_update_caller_decides_the_preference_and_keeping_it_preserves_the_badge()
    {
        // Regressao: uma atualizacao de telemetria/linha que nao passasse a preferencia apagava o
        // apelido, o fixado e o favorito da linha (o parametro deixou de ser opcional para o
        // compilador cobrar cada chamador).
        var preference = new BluetoothDevicePreference { Alias = "Fone da sala", IsPinned = true, IsFavorite = true };
        var row = new DeviceRowViewModel(Device(), preference: preference);

        row.Update(Device(), telemetry: null, mediaEnabled: true, preference: preference);

        Assert.Equal("Fone da sala", row.DisplayName);
        Assert.True(row.IsPinned);
        Assert.True(row.IsFavorite);
        Assert.Equal("\uE718", row.PreferenceGlyph);

        row.Update(Device(), telemetry: null, mediaEnabled: true, preference: BluetoothDevicePreference.None);

        Assert.Equal("Fones da Ana", row.DisplayName);
        Assert.False(row.IsPinned);
        Assert.Equal(string.Empty, row.PreferenceGlyph);
    }

    // Estes testes fixam o contrato do switch de midia. As propriedades derivadas para o flyout
    // (texto de estado, visibilidade do switch/botao e bateria compacta) tem testes proprios em
    // DeviceRowHubStateTests e nao entram na sequencia comparada aqui.
    private static readonly HashSet<string> HubDerivedProperties =
    [
        nameof(DeviceRowViewModel.HubStatusText),
        nameof(DeviceRowViewModel.ShowMediaSwitch),
        nameof(DeviceRowViewModel.ShowConnectButton),
        nameof(DeviceRowViewModel.BatteryValueText),
        nameof(DeviceRowViewModel.BatteryNote),
        nameof(DeviceRowViewModel.BatteryFraction),
        nameof(DeviceRowViewModel.BatteryHasPercentage),
        nameof(DeviceRowViewModel.BatteryIsCharging),
        nameof(DeviceRowViewModel.BatteryIsStale),
        nameof(DeviceRowViewModel.BatteryLevel),
        // Acao principal do cabecalho de detalhe: derivada do mesmo estado do switch.
        nameof(DeviceRowViewModel.PrimaryActionLabel),
        nameof(DeviceRowViewModel.HasMediaAction),
        nameof(DeviceRowViewModel.ShowAccentAction),
        nameof(DeviceRowViewModel.ShowQuietAction),
    ];

    private static List<string> Record(DeviceRowViewModel row)
    {
        var changes = new List<string>();
        row.PropertyChanged += (_, args) =>
        {
            if (!HubDerivedProperties.Contains(args.PropertyName!))
            {
                changes.Add(args.PropertyName!);
            }
        };
        return changes;
    }

    private static BluetoothDeviceModel Device(
        bool isPaired = true,
        bool isPresent = true,
        BluetoothDeviceCategory category = BluetoothDeviceCategory.Headphones,
        BluetoothCapabilities capabilities = BluetoothCapabilities.MediaAudio,
        bool isConnected = true) =>
        new()
        {
            Id = "container:logical-1",
            Name = "Fones da Ana",
            Transport = BluetoothTransport.DualMode,
            Category = category,
            Capabilities = capabilities,
            IsPaired = isPaired,
            IsPresent = isPresent,
            IsConnected = isConnected,
        };
}
