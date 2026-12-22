using BTHaven.Core.Devices;
using BTHaven.Core.Settings;
using BTHaven.Windows.Diagnostics;
using Windows.Storage;

namespace BTHaven_App;

/// <summary>
/// Ajustes locais do app. Tudo aqui e leitura/escrita direta do LocalSettings, sem cache: o
/// comportamento de fechamento e lido na hora de fechar a janela e o opt-in de bateria na hora de
/// usar, para uma janela que ja estava aberta nao decidir com um valor antigo. As preferencias de
/// dispositivo (fixar/favorito/apelido/reconectar) usam uma unica chave com o livro serializado,
/// que nunca e enviado para logs nem para o export de diagnosticos.
/// </summary>
internal static class AppSettings
{
    private const string PreferredDeviceIdKey = "PreferredBluetoothDeviceId";
    private const string CloseBehaviorKey = "AppCloseBehavior";
    private const string BatteryHistoryKey = "BatteryHistoryEnabled";
    // V2: a build briefly shipped this off by default; the new key drops any value saved meanwhile.
    private const string AllowIncomingConnectionsKey = "AllowIncomingA2dpConnectionsV2";
    private const string TrayHintShownKey = "TrayHintShown";
    private const string DevicePreferencesKey = "BluetoothDevicePreferences";

    private static ApplicationDataContainer Settings => ApplicationData.Current.LocalSettings;

    private static string? ReadString(string key) => Settings.Values[key] as string;

    private static void WriteString(string key, string value) => Settings.Values[key] = value;

    /// <summary>True only the first time: the "still running in the tray" notice is shown once.</summary>
    public static bool TryTakeTrayHint()
    {
        if (ReadString(TrayHintShownKey) is not null)
        {
            return false;
        }

        // Not recorded means it would come back on every close: then it is not shown at all.
        return TryWriteString(TrayHintShownKey, "1");
    }

    public static string? ReadPreferredDeviceId() => ReadString(PreferredDeviceIdKey);

    public static void WritePreferredDeviceId(string deviceId) => WriteString(PreferredDeviceIdKey, deviceId);

    public static AppCloseBehavior ReadCloseBehavior() => AppSettingsPolicy.ParseCloseBehavior(ReadString(CloseBehaviorKey));

    public static void WriteCloseBehavior(AppCloseBehavior behavior) =>
        WriteString(CloseBehaviorKey, AppSettingsPolicy.FormatCloseBehavior(behavior));

    public static bool ReadBatteryHistoryEnabled() => AppSettingsPolicy.ParseBatteryHistoryEnabled(ReadString(BatteryHistoryKey));

    public static void WriteBatteryHistoryEnabled(bool enabled) =>
        WriteString(BatteryHistoryKey, AppSettingsPolicy.FormatBatteryHistoryEnabled(enabled));

    public static bool ReadAllowIncomingConnections() =>
        AppSettingsPolicy.ParseAllowIncomingConnections(ReadString(AllowIncomingConnectionsKey));

    public static void WriteAllowIncomingConnections(bool allowed) =>
        WriteString(AllowIncomingConnectionsKey, AppSettingsPolicy.FormatAllowIncomingConnections(allowed));

    public static BluetoothDevicePreferenceBook ReadDevicePreferences() =>
        BluetoothDevicePreferenceBook.Parse(ReadString(DevicePreferencesKey));

    /// <summary>Devolve false quando o Windows recusa a gravacao; a falha nunca derruba o clique que a pediu.</summary>
    public static bool WriteDevicePreferences(BluetoothDevicePreferenceBook preferences) =>
        TryWriteString(DevicePreferencesKey, preferences.Serialize());

    private static bool TryWriteString(string key, string value)
    {
        try
        {
            WriteString(key, value);
            return true;
        }
        catch (Exception exception)
        {
            TraceDiagnosticLogger.Instance.Error("App.Settings.WriteFailed", exception, new Dictionary<string, object?>
            {
                ["setting"] = key,
            });
            return false;
        }
    }
}
