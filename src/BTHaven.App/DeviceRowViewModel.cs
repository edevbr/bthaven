using System.ComponentModel;
using System.Runtime.CompilerServices;
using BTHaven.Core.Battery;
using BTHaven.Core.Devices;

namespace BTHaven_App;

/// <summary>
/// Linha de um dispositivo na lista. O estado do switch de mídia (exibido, habilitado e
/// "ocupado") pertence a este modelo: a página nunca escreve <c>IsOn</c>/<c>IsEnabled</c> no
/// <c>ToggleSwitch</c>. Um valor local no controle vence o binding de uma via, que só reaplica
/// o valor do modelo quando <see cref="PropertyChanged"/> dispara, então uma escrita direta
/// prenderia a linha no estado errado depois de uma falha, de um cancelamento ou de uma
/// reconciliação do watcher.
/// </summary>
public sealed class DeviceRowViewModel : INotifyPropertyChanged
{
    private string name = string.Empty;
    private string summary = string.Empty;
    private string statusText = string.Empty;
    private string telemetryAutomationText = string.Empty;
    private string mediaAutomationName = string.Empty;
    private string iconGlyph = string.Empty;
    private string displayName = string.Empty;
    private string preferenceGlyph = string.Empty;
    private string preferenceAutomationText = string.Empty;
    private bool isConnected;
    private bool isPinned;
    private bool isFavorite;
    private bool mediaToggleEnabled;
    private bool mediaEnabled;
    private bool mediaToggleBusy;
    // Capacidade de mídia do último modelo reconciliado, memorizada para reabilitar a linha no
    // fim de uma operação sem esperar outra passagem do watcher.
    private bool mediaToggleSupported;
    // Eligibility of the last reconciled model alone, so finishing an operation never revives a
    // stale "supported" for a device Windows no longer has connected.
    private bool mediaEligible;
    private string transportText = string.Empty;
    private string hubStatusText = string.Empty;
    private string batteryValueText = BatteryRowDisplay.NoReading;
    private bool changed;
    private string batteryNote = string.Empty;
    private double batteryFraction;
    private bool batteryHasPercentage;
    private bool batteryIsCharging;
    private bool batteryIsStale;
    private BatteryLevel batteryLevel;
    private bool showMediaSwitch;
    private bool showConnectButton;
    private string primaryActionLabel = string.Empty;
    private bool hasMediaAction;
    private bool showAccentAction;
    private bool showQuietAction;

    public DeviceRowViewModel(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry = null,
        bool mediaEnabled = false,
        BluetoothDevicePreference? preference = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        Id = model.Id;
        Update(model, telemetry, mediaEnabled, preference);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }

    public string Name { get => name; private set => Set(ref name, value); }
    public string Summary { get => summary; private set => Set(ref summary, value); }
    public string StatusText { get => statusText; private set => Set(ref statusText, value); }
    public string TelemetryAutomationText { get => telemetryAutomationText; private set => Set(ref telemetryAutomationText, value); }
    public string MediaAutomationName { get => mediaAutomationName; private set => Set(ref mediaAutomationName, value); }
    public string IconGlyph { get => iconGlyph; private set => Set(ref iconGlyph, value); }
    public string DisplayName { get => displayName; private set => Set(ref displayName, value); }
    public string PreferenceGlyph { get => preferenceGlyph; private set => Set(ref preferenceGlyph, value); }
    public string PreferenceAutomationText { get => preferenceAutomationText; private set => Set(ref preferenceAutomationText, value); }
    public bool IsPinned { get => isPinned; private set => Set(ref isPinned, value); }
    public bool IsFavorite { get => isFavorite; private set => Set(ref isFavorite, value); }
    public bool IsConnected { get => isConnected; private set => Set(ref isConnected, value); }
    public bool MediaToggleEnabled { get => mediaToggleEnabled; private set => Set(ref mediaToggleEnabled, value); }
    public bool MediaEnabled { get => mediaEnabled; private set => Set(ref mediaEnabled, value); }
    public bool MediaToggleBusy { get => mediaToggleBusy; private set => Set(ref mediaToggleBusy, value); }

    // Superficie compacta do flyout: a mesma linha alimenta a lista principal e o hub, e estes
    // valores derivam so do modelo, da telemetria e do estado do switch de midia.
    public string HubStatusText { get => hubStatusText; private set => Set(ref hubStatusText, value); }
    public string BatteryValueText { get => batteryValueText; private set => Set(ref batteryValueText, value); }
    public string BatteryNote { get => batteryNote; private set => Set(ref batteryNote, value); }
    public double BatteryFraction { get => batteryFraction; private set => Set(ref batteryFraction, value); }
    public bool BatteryHasPercentage { get => batteryHasPercentage; private set => Set(ref batteryHasPercentage, value); }
    public bool BatteryIsCharging { get => batteryIsCharging; private set => Set(ref batteryIsCharging, value); }
    public bool BatteryIsStale { get => batteryIsStale; private set => Set(ref batteryIsStale, value); }
    public BatteryLevel BatteryLevel { get => batteryLevel; private set => Set(ref batteryLevel, value); }
    public bool ShowMediaSwitch { get => showMediaSwitch; private set => Set(ref showMediaSwitch, value); }
    public bool ShowConnectButton { get => showConnectButton; private set => Set(ref showConnectButton, value); }

    // Acao principal do cabecalho de detalhe: um unico botao por estado (Conectar, Ativar audio
    // ou Desativar audio). Deriva do mesmo estado do switch de midia, entao nunca discorda dele.
    public string PrimaryActionLabel { get => primaryActionLabel; private set => Set(ref primaryActionLabel, value); }

    /// <summary>O dispositivo aceita a acao de audio de midia (cartao de audio e botao principal).</summary>
    public bool HasMediaAction { get => hasMediaAction; private set => Set(ref hasMediaAction, value); }

    /// <summary>A acao e a recomendada agora (Conectar, Ativar audio): botao de destaque.</summary>
    public bool ShowAccentAction { get => showAccentAction; private set => Set(ref showAccentAction, value); }

    /// <summary>A acao desfaz algo ja ativo (Desativar audio): botao comum.</summary>
    public bool ShowQuietAction { get => showQuietAction; private set => Set(ref showQuietAction, value); }

    // A linha e reutilizada entre reconciliacoes: a lista atualiza os valores no lugar
    // em vez de recriar os itens, para nao perder selecao/foco nem rolar a viewport.
    /// <summary>
    /// Reconciles the row. <paramref name="preference"/> is required so every caller decides what
    /// the row displays: omitting it would silently erase an alias, a pin or a favorite badge on
    /// the next update.
    /// </summary>
    /// <returns>Whether anything the row displays changed.</returns>
    public bool Update(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry,
        bool mediaEnabled,
        BluetoothDevicePreference? preference)
    {
        ArgumentNullException.ThrowIfNull(model);
        changed = false;
        var effectivePreference = preference ?? BluetoothDevicePreference.None;
        Name = model.Name;
        // O apelido e apenas exibicao: Id, correlacao e ordenacao continuam usando o id real.
        DisplayName = effectivePreference.DisplayName(model.Name);
        IsPinned = effectivePreference.IsPinned;
        IsFavorite = effectivePreference.IsFavorite;
        PreferenceGlyph = BuildPreferenceGlyph(effectivePreference);
        PreferenceAutomationText = BuildPreferenceAutomationText(effectivePreference);
        Summary = BuildSummary(model);
        StatusText = BuildStatus(model);
        // A conexao entra na classificacao: sem ela "desconectado" e "o aparelho nao informou"
        // seriam o mesmo "Sem leitura".
        var battery = BatteryRowDisplay.From(telemetry, model.IsConnected);
        BatteryValueText = battery.Value;
        BatteryNote = battery.Note;
        BatteryFraction = battery.Fraction;
        BatteryHasPercentage = battery.Percentage is not null;
        BatteryIsCharging = battery.IsCharging;
        BatteryIsStale = battery.IsStale;
        BatteryLevel = battery.Level;
        transportText = BluetoothDeviceTextFormatter.FormatTransportShort(
            BluetoothEndpointSelection.SelectPreferredConnection(model)?.Transport ?? model.Transport);
        TelemetryAutomationText = BuildTelemetryAutomationText(model, battery, DisplayName);
        MediaAutomationName = $"Áudio de mídia para {DisplayName}";
        IconGlyph = BuildGlyph(model.Category);
        // Audio already playing keeps the switch usable even before (or after) Windows reports the
        // link, so the user can always turn it off.
        mediaEligible = SupportsMediaToggle(model);
        mediaToggleSupported = mediaEligible || mediaEnabled;
        MediaToggleEnabled = mediaToggleSupported && !mediaToggleBusy;
        // Durante uma operacao a linha preserva o estado pedido pelo usuario; a conclusao
        // publica o estado autoritativo. Sem essa guarda, um evento do watcher no meio da
        // conexao apagaria o pedido e o switch piscaria desligado.
        if (!mediaToggleBusy)
        {
            MediaEnabled = mediaEnabled;
        }
        IsConnected = model.IsConnected;
        RefreshHubState();
        return changed;
    }

    /// <summary>
    /// Registra a intenção do usuário no switch de mídia e marca a linha como ocupada. Retorna
    /// <c>false</c> quando a linha não aceita a ação: sem capacidade de mídia, com operação em
    /// andamento, ou quando o pedido apenas ecoa o estado já exibido (um binding reaplicou o
    /// valor do modelo; não houve clique).
    /// </summary>
    public bool TryBeginMediaToggle(bool requested)
    {
        if (requested == mediaEnabled || !MediaToggleEnabled)
        {
            return false;
        }

        MediaToggleBusy = true;
        MediaEnabled = requested;
        MediaToggleEnabled = mediaToggleSupported && !mediaToggleBusy;
        RefreshHubState();
        return true;
    }

    /// <summary>
    /// Encerra a operação publicando o estado autoritativo do switch. No caminho de rollback o
    /// valor autoritativo ("desligado") difere da intenção exibida ("ligado"), então o
    /// <see cref="PropertyChanged"/> dispara e o binding desfaz o clique no controle — sem
    /// nenhuma escrita local de <c>IsOn</c>.
    /// </summary>
    public void CompleteMediaToggle(bool mediaEnabled)
    {
        MediaToggleBusy = false;
        MediaEnabled = mediaEnabled;
        mediaToggleSupported = mediaEligible || mediaEnabled;
        MediaToggleEnabled = mediaToggleSupported && !mediaToggleBusy;
        RefreshHubState();
    }

    // Regras do flyout. Uma linha conectada pelo Windows (ou com audio ativo) mostra o switch; o
    // app nunca oferece conectar um aparelho desconectado, porque isso faria o PC chamar o celular.
    // O slot do botao so aparece ocupado, como indicador de progresso. O estado ocupado so aparece como "Conectando"/"Desligando" para o usuario nao
    // ver "ativo" antes de o Windows confirmar.
    private void RefreshHubState()
    {
        var active = mediaEnabled && !mediaToggleBusy;
        ShowMediaSwitch = mediaToggleSupported && (isConnected || active) && !(mediaToggleBusy && !isConnected);
        ShowConnectButton = mediaToggleSupported && !isConnected && mediaToggleBusy;
        HubStatusText = mediaToggleBusy
            ? (mediaEnabled ? "Conectando áudio…" : "Desligando áudio…")
            : active
                ? "Áudio de mídia ativo"
                : isConnected
                    ? mediaToggleSupported
                        ? "Conectado, mídia desligada"
                        : $"Conectado ({transportText})"
                    : statusText;

        RefreshPrimaryAction(active);
    }

    // Sem capacidade de midia nao ha acao principal. Ocupado mostra o andamento no proprio
    // botao (desabilitado pelo binding de MediaToggleEnabled); ativo oferece desligar; o resto
    // oferece ativar o audio de um aparelho que o Windows ja conectou.
    private void RefreshPrimaryAction(bool active)
    {
        HasMediaAction = mediaToggleSupported;
        if (!mediaToggleSupported)
        {
            PrimaryActionLabel = string.Empty;
            ShowAccentAction = false;
            ShowQuietAction = false;
            return;
        }

        if (mediaToggleBusy)
        {
            PrimaryActionLabel = mediaEnabled ? "Conectando áudio…" : "Desligando áudio…";
            ShowAccentAction = true;
            ShowQuietAction = false;
            return;
        }

        PrimaryActionLabel = active ? "Desativar áudio" : "Ativar áudio";
        ShowAccentAction = !active;
        ShowQuietAction = active;
    }

    // A regra mora no Core: a politica de reconexao usa exatamente a mesma elegibilidade.
    public static bool SupportsMediaToggle(BluetoothDeviceModel model) =>
        BluetoothMediaEligibility.SupportsMediaToggle(model);

    private static string BuildPreferenceGlyph(BluetoothDevicePreference preference) => (preference.IsPinned, preference.IsFavorite) switch
    {
        (true, _) => "\uE718",
        (_, true) => "\uE734",
        _ => string.Empty,
    };

    private static string BuildPreferenceAutomationText(BluetoothDevicePreference preference) => (preference.IsPinned, preference.IsFavorite) switch
    {
        (true, true) => "Fixado e favorito",
        (true, false) => "Fixado no topo",
        (false, true) => "Favorito",
        _ => string.Empty,
    };

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        changed = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static string BuildTelemetryAutomationText(
        BluetoothDeviceModel model,
        BatteryRowDisplay battery,
        string displayName)
    {
        var batteryText = BuildBatteryAutomationText(battery);
        var transport = BluetoothDeviceTextFormatter.FormatTransport(
            BluetoothEndpointSelection.SelectPreferredConnection(model)?.Transport ?? model.Transport);
        var rssi = model.Rssi is int value ? $", {FormatRssi(value)}" : string.Empty;
        // O nome abre a leitura da linha e o estado de conexão acompanha: sem eles varias
        // linhas soam iguais no leitor de tela, que le este AutomationProperties.Name.
        return $"{displayName}, {BuildStatus(model)}, {batteryText}, {transport}{rssi}, observado às {model.LastUpdated.ToLocalTime():HH:mm:ss}";
    }

    // Com porcentagem o leitor de tela le o valor e, se for antigo ou carregando, o contexto; sem
    // porcentagem le o motivo ("o aparelho nao informou a bateria"), nunca so "indisponivel".
    private static string BuildBatteryAutomationText(BatteryRowDisplay battery)
    {
        if (battery.Percentage is not null)
        {
            var text = $"Bateria {battery.Value}";
            if (battery.IsCharging)
            {
                text += ", carregando";
            }
            if (battery.IsStale)
            {
                text += $", {battery.Note}";
            }
            return text;
        }

        var headline = battery.Headline;
        return headline.Length == 0
            ? "Bateria indisponível"
            : $"Bateria: {char.ToLowerInvariant(headline[0])}{headline[1..]}";
    }

    private static string FormatRssi(int value) =>
        value < 0 ? $"−{-(long)value} dBm" : $"{value} dBm";

    private static string BuildSummary(BluetoothDeviceModel model) =>
        $"{BluetoothDeviceTextFormatter.FormatCategory(model.Category)}, " +
        BluetoothDeviceTextFormatter.FormatTransport(model.Transport);

    private static string BuildStatus(BluetoothDeviceModel model)
    {
        if (model.IsConnected)
        {
            return "Conectado";
        }
        if (model.IsPaired && model.IsPresent)
        {
            return "Emparelhado, presente";
        }
        if (model.IsPaired)
        {
            return "Emparelhado, desconectado";
        }
        return model.IsPresent ? "Presente" : "Desconectado";
    }

    private static string BuildGlyph(BluetoothDeviceCategory category)
    {
        return category switch
        {
            BluetoothDeviceCategory.Smartphone => "\uE8EA",
            BluetoothDeviceCategory.Headphones => "\uE7F6",
            BluetoothDeviceCategory.Speaker => "\uE7F5",
            BluetoothDeviceCategory.Mouse => "\uE962",
            BluetoothDeviceCategory.Keyboard => "\uE765",
            BluetoothDeviceCategory.Controller => "\uE7FC",
            _ => "\uE702",
        };
    }
}
