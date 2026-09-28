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
    private string batteryText = "—";
    private string telemetryText = string.Empty;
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
    public string BatteryText { get => batteryText; private set => Set(ref batteryText, value); }
    public string TelemetryText { get => telemetryText; private set => Set(ref telemetryText, value); }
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

    // A linha e reutilizada entre reconciliacoes: a lista atualiza os valores no lugar
    // em vez de recriar os itens, para nao perder selecao/foco nem rolar a viewport.
    /// <summary>
    /// Reconciles the row. <paramref name="preference"/> is required so every caller decides what
    /// the row displays: omitting it would silently erase an alias, a pin or a favorite badge on
    /// the next update.
    /// </summary>
    public void Update(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry,
        bool mediaEnabled,
        BluetoothDevicePreference? preference)
    {
        ArgumentNullException.ThrowIfNull(model);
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
        BatteryText = BuildBatteryText(telemetry);
        TelemetryText = BuildTelemetryText(model);
        TelemetryAutomationText = BuildTelemetryAutomationText(model, telemetry, DisplayName);
        MediaAutomationName = $"Áudio de mídia para {DisplayName}";
        IconGlyph = BuildGlyph(model.Category);
        mediaToggleSupported = SupportsMediaToggle(model);
        MediaToggleEnabled = mediaToggleSupported && !mediaToggleBusy;
        // Durante uma operacao a linha preserva o estado pedido pelo usuario; a conclusao
        // publica o estado autoritativo. Sem essa guarda, um evento do watcher no meio da
        // conexao apagaria o pedido e o switch piscaria desligado.
        if (!mediaToggleBusy)
        {
            MediaEnabled = mediaEnabled;
        }
        IsConnected = model.IsConnected;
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
        MediaToggleEnabled = mediaToggleSupported && !mediaToggleBusy;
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
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static string BuildBatteryText(BatteryTelemetryEntry? telemetry)
    {
        if (telemetry?.Current is { } current)
        {
            return current.Percentage is int percentage
                ? BatteryTextFormatter.FormatPercentage(percentage, current.IsCharging)
                : current.IsCharging switch { true => "Carregando", false => "Não carregando", _ => "—" };
        }

        if (telemetry?.LastAvailable is not { } lastAvailable)
        {
            return "—";
        }

        var lastValue = lastAvailable.Percentage is int lastPercentage
            ? BatteryTextFormatter.FormatPercentage(lastPercentage, lastAvailable.IsCharging)
            : lastAvailable.IsCharging switch
            {
                true => "carregando",
                false => "não carregando",
                _ => null,
            };
        return lastValue is null
            ? "—"
            : $"Última bateria: {lastValue} · {lastAvailable.LastUpdated.ToLocalTime():HH:mm}";
    }

    private static string BuildTelemetryText(BluetoothDeviceModel model)
    {
        var rssi = model.Rssi is int value ? FormatRssi(value) : null;
        var observed = $"observado {model.LastUpdated.ToLocalTime():HH:mm:ss}";
        return string.Join(
            " · ",
            new[] { rssi, observed }.Where(value => value is not null));
    }

    private static string BuildTelemetryAutomationText(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry,
        string displayName)
    {
        var battery = BuildBatteryAutomationText(telemetry);
        var transport = BluetoothDeviceTextFormatter.FormatTransport(
            BluetoothEndpointSelection.SelectPreferredConnection(model)?.Transport ?? model.Transport);
        var rssi = model.Rssi is int value ? $" · {FormatRssi(value)}" : string.Empty;
        // O nome abre a leitura da linha e o estado de conexão acompanha: sem eles varias
        // linhas soam iguais no leitor de tela, que le este AutomationProperties.Name.
        return $"{displayName} · {BuildStatus(model)} · {battery} · {transport}{rssi} · observado {model.LastUpdated.ToLocalTime():HH:mm:ss}";
    }

    private static string BuildBatteryAutomationText(BatteryTelemetryEntry? telemetry)
    {
        if (telemetry?.Current is { } current)
        {
            return current.Percentage is int percentage
                ? $"Bateria {BatteryTextFormatter.FormatPercentage(percentage, current.IsCharging)}"
                : current.IsCharging switch
                {
                    true => "Bateria carregando; porcentagem indisponível",
                    false => "Bateria não está carregando; porcentagem indisponível",
                    _ => "Bateria indisponível",
                };
        }

        if (telemetry?.LastAvailable is { } lastAvailable)
        {
            var prefix = telemetry.Status == BatteryTelemetryStatus.Loading
                ? "Consulta de bateria em andamento"
                : "Bateria atual indisponível";
            var lastValue = lastAvailable.Percentage is int lastPercentage
                ? BatteryTextFormatter.FormatPercentage(lastPercentage, lastAvailable.IsCharging)
                : lastAvailable.IsCharging switch
                {
                    true => "carregando; porcentagem indisponível",
                    false => "não carregando; porcentagem indisponível",
                    _ => "indisponível",
                };
            return $"{prefix} · Última bateria: {lastValue} · {lastAvailable.LastUpdated.ToLocalTime():HH:mm}";
        }

        return telemetry?.Status == BatteryTelemetryStatus.Loading
            ? "Consulta de bateria em andamento"
            : "Bateria indisponível";
    }

    private static string FormatRssi(int value) =>
        value < 0 ? $"−{-(long)value} dBm" : $"{value} dBm";

    private static string BuildSummary(BluetoothDeviceModel model) =>
        $"{BluetoothDeviceTextFormatter.FormatCategory(model.Category)} · " +
        BluetoothDeviceTextFormatter.FormatTransport(model.Transport);

    private static string BuildStatus(BluetoothDeviceModel model)
    {
        if (model.IsConnected)
        {
            return "Conectado";
        }
        if (model.IsPaired && model.IsPresent)
        {
            return "Emparelhado · presente";
        }
        if (model.IsPaired)
        {
            return "Emparelhado · desconectado";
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
