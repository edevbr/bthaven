using BTHaven.Windows.Battery;

namespace BTHaven_App;

internal static class BatteryTextFormatter
{
    /// <summary>
    /// Traduz o identificador de provedor gravado em <c>BatteryState.Source</c> na locução que
    /// completa "Lida agora ...". Uma fonte desconhecida devolve <c>null</c>: o texto exibido
    /// omite a origem em vez de inventá-la.
    /// </summary>
    public static string? FormatSource(string? source) => source switch
    {
        WindowsDevicePropertiesBatteryProvider.SourceName => "pelas propriedades do Windows",
        GattBatteryProvider.SourceName => "pelo serviço de bateria Bluetooth (GATT)",
        _ => null,
    };

    /// <summary>Nome da fonte para um campo próprio; um identificador novo aparece como veio.</summary>
    public static string NameSource(string source) => source switch
    {
        WindowsDevicePropertiesBatteryProvider.SourceName => "Propriedades do Windows",
        GattBatteryProvider.SourceName => "Serviço de bateria Bluetooth (GATT)",
        _ => source,
    };
}
