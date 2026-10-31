using BTHaven.Core.Devices;

namespace BTHaven_App;

// Texto de apresentação do dispositivo, sem tipos de UI. Categoria, transporte e
// capacidades compartilham um único mapeamento pt-BR para a UI não expor nomes de enum.
internal static class BluetoothDeviceTextFormatter
{
    public static string FormatCategory(BluetoothDeviceCategory category) => category switch
    {
        BluetoothDeviceCategory.Smartphone => "Smartphone",
        BluetoothDeviceCategory.Headphones => "Fones de ouvido",
        BluetoothDeviceCategory.Speaker => "Caixa de som",
        BluetoothDeviceCategory.Mouse => "Mouse",
        BluetoothDeviceCategory.Keyboard => "Teclado",
        BluetoothDeviceCategory.Controller => "Controle",
        BluetoothDeviceCategory.Peripheral => "Periférico",
        _ => "Dispositivo Bluetooth",
    };

    public static string FormatTransport(BluetoothTransport transport) => transport switch
    {
        BluetoothTransport.Classic => "Bluetooth Classic",
        BluetoothTransport.LowEnergy => "Bluetooth LE",
        BluetoothTransport.DualMode => "Bluetooth Classic + LE",
        _ => "Transporte não identificado",
    };

    // Forma curta para linhas compactas, onde o prefixo "Bluetooth" so repete o contexto.
    public static string FormatTransportShort(BluetoothTransport transport) => transport switch
    {
        BluetoothTransport.Classic => "Classic",
        BluetoothTransport.LowEnergy => "LE",
        BluetoothTransport.DualMode => "Classic + LE",
        _ => "transporte desconhecido",
    };

    public static string FormatCapabilities(BluetoothCapabilities capabilities)
    {
        var values = new List<string>();
        if (capabilities.HasFlag(BluetoothCapabilities.Classic)) values.Add("Bluetooth Classic");
        if (capabilities.HasFlag(BluetoothCapabilities.Ble)) values.Add("Bluetooth LE");
        if (capabilities.HasFlag(BluetoothCapabilities.MediaAudio)) values.Add("Áudio de mídia");
        if (capabilities.HasFlag(BluetoothCapabilities.PhoneCalls)) values.Add("Chamadas telefônicas");
        if (capabilities.HasFlag(BluetoothCapabilities.Battery)) values.Add("Propriedade de bateria");
        return values.Count == 0
            ? "Nenhuma capacidade de perfil confirmada"
            : string.Join(" · ", values);
    }
}
