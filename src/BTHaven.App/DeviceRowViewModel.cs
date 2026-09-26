using System.ComponentModel;
using System.Runtime.CompilerServices;
using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace BTHaven_App;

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
    private bool isConnected;
    private bool mediaToggleEnabled;
    private bool mediaEnabled;

    public DeviceRowViewModel(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry = null,
        bool mediaEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        Id = model.Id;
        Update(model, telemetry, mediaEnabled);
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
    public bool IsConnected { get => isConnected; private set => Set(ref isConnected, value); }
    public bool MediaToggleEnabled { get => mediaToggleEnabled; private set => Set(ref mediaToggleEnabled, value); }
    public bool MediaEnabled { get => mediaEnabled; private set => Set(ref mediaEnabled, value); }

    // A linha e reutilizada entre reconciliacoes: a lista atualiza os valores no lugar
    // em vez de recriar os itens, para nao perder selecao/foco nem rolar a viewport.
    public void Update(
        BluetoothDeviceModel model,
        BatteryTelemetryEntry? telemetry = null,
        bool mediaEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        Name = model.Name;
        Summary = BuildSummary(model);
        StatusText = BuildStatus(model);
        BatteryText = BuildBatteryText(telemetry);
        TelemetryText = BuildTelemetryText(model);
        TelemetryAutomationText = BuildTelemetryAutomationText(model, telemetry);
        MediaAutomationName = $"Áudio de mídia para {model.Name}";
        IconGlyph = BuildGlyph(model.Category);
        MediaToggleEnabled = SupportsMediaToggle(model);
        MediaEnabled = mediaEnabled;
        IsConnected = model.IsConnected;
    }

    public static bool SupportsMediaToggle(BluetoothDeviceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.IsPaired
            && model.IsPresent
            && (model.Category is BluetoothDeviceCategory.Smartphone
                or BluetoothDeviceCategory.Headphones
                or BluetoothDeviceCategory.Speaker
                || model.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
    }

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
        BatteryTelemetryEntry? telemetry)
    {
        var battery = BuildBatteryAutomationText(telemetry);
        var transport = BluetoothDeviceTextFormatter.FormatTransport(
            BluetoothEndpointSelection.SelectPreferredConnection(model)?.Transport ?? model.Transport);
        var rssi = model.Rssi is int value ? $" · {FormatRssi(value)}" : string.Empty;
        // O nome abre a leitura da linha e o estado de conexão acompanha: sem eles varias
        // linhas soam iguais no leitor de tela, que le este AutomationProperties.Name.
        return $"{model.Name} · {BuildStatus(model)} · {battery} · {transport}{rssi} · observado {model.LastUpdated.ToLocalTime():HH:mm:ss}";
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

// WinUI 3 nao tem DataStateTrigger (XamlCompiler WMC0001); a visibilidade dos
// TextBlocks de status alternam a foreground ThemeResource apropriada no XAML.
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ^ parameter is "invert" ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
