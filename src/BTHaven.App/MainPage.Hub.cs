using BTHaven.Core.Battery;
using BTHaven.Core.Devices;

namespace BTHaven_App;

// Alimenta o flyout da bandeja. A pagina continua dona dos dados (inventario, bateria e midia);
// o hub so recebe um recorte que ignora filtro e busca da janela principal.
public sealed partial class MainPage
{
    public DeviceHub Hub { get; } = new();

    private void SynchronizeHub()
    {
        Hub.Synchronize(BuildHubDevices(), DateTimeOffset.Now);
    }

    private IReadOnlyList<HubDevice> BuildHubDevices() =>
        BluetoothDeviceSearch.Order(
                devices.Values.Where(device => device.IsConnected || device.IsPaired || IsMediaActive(device.Id)),
                devicePreferences)
            .Select(device => ToHubDevice(device, batteryTelemetry.TryGet(device.Id, out var entry) ? entry : null))
            .ToArray();

    private HubDevice ToHubDevice(BluetoothDeviceModel device, BatteryTelemetryEntry? telemetry) =>
        new(device, telemetry, IsMediaActive(device.Id), PreferenceFor(device.Id));

    private bool IsMediaActive(string deviceId) => SameId(media.ActiveDeviceId, deviceId);

    private void UpdateHubTelemetry(BluetoothDeviceModel device, BatteryTelemetryEntry? telemetry) =>
        Hub.UpdateTelemetry(ToHubDevice(device, telemetry), DateTimeOffset.Now);

    // O flyout mostra a bateria dos conectados mesmo quando o filtro da janela principal os
    // esconde, entao a consulta inicial os inclui.
    private IEnumerable<BluetoothDeviceModel> GetHubConnectedPresentDevices() =>
        devices.Values.Where(device => device.IsPresent && (device.IsConnected || IsMediaActive(device.Id)));

    /// <summary>Acao do switch/botao "Conectar" do flyout: a mesma da lista principal.</summary>
    public Task ToggleHubMediaAsync(DeviceRowViewModel row, bool requested) =>
        RunOperationAsync(() => ToggleMediaAsync(row, requested));
}
