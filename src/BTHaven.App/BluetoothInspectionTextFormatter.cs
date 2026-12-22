using System.Text;
using BTHaven.Core.Devices;

namespace BTHaven_App;

internal static class BluetoothInspectionTextFormatter
{
    private const string NotExposed = "não exposto";

    public static string Format(BluetoothDeviceInspectionSnapshot snapshot)
    {
        var text = new StringBuilder();
        text.AppendLine("IDENTIDADE E ESTADO");
        text.AppendLine($"Id: {snapshot.DeviceId}");
        text.AppendLine($"Nome: {snapshot.Name}");
        text.AppendLine($"ContainerId: {snapshot.ContainerId ?? NotExposed}");
        text.AppendLine($"Fabricante: {snapshot.Manufacturer ?? NotExposed}");
        text.AppendLine($"Modelo: {snapshot.Model ?? NotExposed}");
        text.AppendLine($"Endereço: {snapshot.Address ?? NotExposed}");
        text.AppendLine($"Transporte: {BluetoothDeviceTextFormatter.FormatTransport(snapshot.Transport)}");
        text.AppendLine($"Conexão: {TechnicalText.Describe(snapshot.ConnectionStatus)}");
        text.AppendLine($"Emparelhado: {TechnicalText.YesNo(snapshot.IsPaired)}");
        text.AppendLine($"Conectado: {TechnicalText.YesNo(snapshot.IsConnected)}");
        text.AppendLine($"Presente: {TechnicalText.YesNo(snapshot.IsPresent)}");
        text.AppendLine($"Sinal (RSSI): {FormatRssi(snapshot.Rssi)}");
        text.AppendLine($"Classe do dispositivo: {snapshot.ClassOfDevice ?? NotExposed}");
        text.AppendLine($"Nome de host: {snapshot.HostName ?? NotExposed}");
        text.AppendLine($"Emparelhamento seguro: {TechnicalText.YesNo(snapshot.WasSecureConnectionUsedForPairing)}");

        text.AppendLine();
        text.AppendLine("PROPRIEDADES OBSERVADAS");
        if (snapshot.DeviceProperties.Count == 0)
        {
            text.AppendLine("  nenhuma propriedade retornada");
        }
        foreach (var property in snapshot.DeviceProperties)
        {
            text.AppendLine($"  {property.Key} ({property.Type}): {property.Value ?? NotExposed}");
            text.AppendLine($"    situação: {TechnicalText.Describe(property.Status)}, fonte: {property.Source}");
        }

        text.AppendLine();
        text.AppendLine("ENDPOINTS ASSOCIADOS");
        if (snapshot.Endpoints.Count == 0)
        {
            text.AppendLine("  nenhum endpoint associado encontrado");
        }
        foreach (var endpoint in snapshot.Endpoints)
        {
            text.AppendLine($"  {TechnicalText.Describe(endpoint.Kind)}: {endpoint.Id}");
            text.AppendLine($"    transporte: {BluetoothDeviceTextFormatter.FormatTransport(endpoint.Transport)}, situação: {TechnicalText.Describe(endpoint.Status)}");
            text.AppendLine($"    nome: {endpoint.Name ?? NotExposed}");
            text.AppendLine($"    endereço: {endpoint.Address ?? NotExposed}, container: {endpoint.ContainerId ?? NotExposed}");
            text.AppendLine($"    emparelhado: {TechnicalText.YesNo(endpoint.IsPaired)}, conectado: {TechnicalText.YesNo(endpoint.IsConnected)}, presente: {TechnicalText.YesNo(endpoint.IsPresent)}, sinal: {FormatRssi(endpoint.Rssi)}");
        }

        text.AppendLine();
        text.AppendLine("BATERIA");
        foreach (var battery in snapshot.BatteryObservations)
        {
            text.AppendLine($"  {BatteryTextFormatter.NameSource(battery.Source)}: {TechnicalText.Describe(battery.Status)}");
            text.AppendLine($"    nível: {(battery.Percentage is int percentage ? $"{percentage}%" : NotExposed)}, carregando: {TechnicalText.YesNo(battery.IsCharging)}, confiança: {TechnicalText.Describe(battery.Confidence.ToString())}");
            AppendMessage(text, battery.Message);
        }

        text.AppendLine();
        text.AppendLine("PERFIS");
        foreach (var profile in snapshot.ProfileObservations)
        {
            text.AppendLine($"  {profile.Profile}: {TechnicalText.Describe(profile.Status)}, fonte: {profile.Source}");
            text.AppendLine($"    id: {profile.DeviceId ?? "não confirmado"}");
            AppendMessage(text, profile.Message);
        }

        text.AppendLine();
        text.AppendLine("VOLUME REMOTO");
        if (snapshot.RemoteVolume is { } volume)
        {
            text.AppendLine($"  {TechnicalText.Describe(volume.Availability.ToString())}, nível: {volume.Level?.ToString("P0") ?? NotExposed}, fonte: {volume.Source}");
            AppendMessage(text, volume.Message);
        }
        else
        {
            text.AppendLine("  nenhum estado retornado");
        }

        text.AppendLine();
        text.AppendLine("GATT");
        if (snapshot.GattServices.Count == 0)
        {
            text.AppendLine("  nenhum serviço GATT enumerado");
        }
        foreach (var service in snapshot.GattServices)
        {
            text.AppendLine($"  serviço {service.Uuid}, identificador: {service.AttributeHandle}, situação: {TechnicalText.Describe(service.Status)}");
            foreach (var characteristic in service.Characteristics)
            {
                text.AppendLine($"    característica {characteristic.Uuid}, identificador: {characteristic.AttributeHandle}, situação: {TechnicalText.Describe(characteristic.Status)}");
                text.AppendLine($"      descritores: {(characteristic.DescriptorStatus is null ? "não consultados" : TechnicalText.Describe(characteristic.DescriptorStatus))}, propriedades: {characteristic.Properties}, descrição: {characteristic.UserDescription ?? "não exposta"}");
                foreach (var descriptor in characteristic.Descriptors)
                {
                    text.AppendLine($"      descritor {descriptor.Uuid}, identificador: {descriptor.AttributeHandle}");
                }
            }
        }

        text.AppendLine();
        text.AppendLine("RFCOMM");
        if (snapshot.RfcommServices.Count == 0)
        {
            text.AppendLine("  nenhum serviço RFCOMM enumerado");
        }
        foreach (var service in snapshot.RfcommServices)
        {
            text.AppendLine($"  {service.ServiceId}: {service.KnownName ?? "nome desconhecido"}, situação: {TechnicalText.Describe(service.Status)}");
        }

        text.AppendLine();
        text.AppendLine("DIAGNÓSTICOS");
        if (snapshot.Diagnostics.Count == 0)
        {
            text.AppendLine("  nenhum diagnóstico");
        }
        foreach (var diagnostic in snapshot.Diagnostics)
        {
            text.AppendLine($"  {diagnostic.Operation}: {TechnicalText.Describe(diagnostic.Status)}, fonte: {diagnostic.Source}");
            if (diagnostic.HResult is not null)
            {
                text.AppendLine($"    código do erro: {diagnostic.HResult}");
            }
            AppendMessage(text, diagnostic.Message);
        }
        return text.ToString();
    }

    private static void AppendMessage(StringBuilder text, string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            text.AppendLine($"    {TechnicalText.Describe(message)}");
        }
    }

    // 0 dBm is what Windows returns when it does not know the signal.
    private static string FormatRssi(int? value) => value is int rssi and not 0 ? $"{rssi} dBm" : NotExposed;
}
