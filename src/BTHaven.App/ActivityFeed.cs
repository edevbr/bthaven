using System.Globalization;
using BTHaven.Windows.Diagnostics;

namespace BTHaven_App;

public enum ActivityCategory
{
    Connection,
    Disconnection,
    Audio,
    Battery,
    Usage,
    Other,
}

public enum ActivityFilter
{
    All,
    Connections,
    Audio,
    Battery,
    Usage,
    Alerts,
}

/// <summary>One display row of the activity surface, derived from a structured log event.</summary>
public sealed record ActivityRecord
{
    public DateTimeOffset TimestampUtc { get; init; }
    public string Level { get; init; } = "info";
    public string Event { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long Sequence { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public ActivityCategory Category { get; init; }

    public bool IsAlert => ActivityLog.IsAlertLevel(Level);
}

/// <summary>
/// Turns the durable log events into readable activity. This type has no WinUI dependency so the
/// classification and wording can be tested without a window; the page only wraps it in rows.
/// </summary>
public static class ActivityLog
{
    public static ActivityRecord Create(DiagnosticLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var data = entry.Data.Count == 0
            ? (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>()
            : entry.Data;
        return new ActivityRecord
        {
            TimestampUtc = entry.TimestampUtc,
            Level = entry.Level,
            Event = entry.Event,
            SessionId = entry.SessionId,
            Sequence = entry.Sequence,
            DeviceId = Field(data, "deviceId") ?? Field(data, "logicalKey"),
            DeviceName = Field(data, "name") ?? Field(data, "deviceName"),
            Text = Describe(entry.Event, data),
            Detail = DescribeDetail(entry.Event, data),
            Category = Classify(entry.Event),
        };
    }

    public static bool IsAlertLevel(string level) =>
        level is "warning" or "error" or "critical";

    public static ActivityCategory Classify(string eventName) => eventName switch
    {
        "Bluetooth.Device.Connected" => ActivityCategory.Connection,
        "Bluetooth.Device.Disconnected" or "Bluetooth.Device.Removed" => ActivityCategory.Disconnection,
        "A2DP.Connection.Opened" or "A2DP.Connection.IncomingOpened" => ActivityCategory.Connection,
        "A2DP.Connection.Closed" or "A2DP.Connection.RefreshFailed" => ActivityCategory.Disconnection,
        _ when eventName.StartsWith("A2DP.", StringComparison.Ordinal)
            || eventName.StartsWith("Audio.", StringComparison.Ordinal)
            || eventName.StartsWith("HFP.", StringComparison.Ordinal) => ActivityCategory.Audio,
        _ when eventName.StartsWith("Battery.", StringComparison.Ordinal)
            || eventName.StartsWith("RemoteVolume.", StringComparison.Ordinal) => ActivityCategory.Battery,
        _ when eventName.StartsWith("App.", StringComparison.Ordinal) => ActivityCategory.Usage,
        _ => ActivityCategory.Other,
    };

    public static bool Matches(ActivityRecord record, ActivityFilter filter, string? deviceId = null)
    {
        if (!string.IsNullOrWhiteSpace(deviceId)
            && !string.Equals(record.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return filter switch
        {
            ActivityFilter.All => true,
            ActivityFilter.Alerts => record.IsAlert,
            ActivityFilter.Connections => record.Category is ActivityCategory.Connection or ActivityCategory.Disconnection,
            ActivityFilter.Audio => record.Category == ActivityCategory.Audio,
            ActivityFilter.Battery => record.Category == ActivityCategory.Battery,
            ActivityFilter.Usage => record.Category == ActivityCategory.Usage,
            _ => true,
        };
    }

    public static string Describe(string eventName, IReadOnlyDictionary<string, string?> data)
    {
        var device = DeviceLabel(data);
        var reason = Field(data, "reason");
        var seconds = Field(data, "connectedSeconds");
        var duration = double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? $" após {FormatDuration(value)}"
            : string.Empty;

        return eventName switch
        {
            "Bluetooth.Device.Connected" => $"{device} conectado",
            "Bluetooth.Device.Disconnected" => $"{device} desconectado{duration}",
            "Bluetooth.Device.Added" => $"{device} detectado",
            "Bluetooth.Device.Removed" => $"{device} removido",
            "Bluetooth.Device.Updated" => $"{device} atualizado · conectado: {Flag(data, "isConnected")}",
            "A2DP.Connection.Requested" => "Áudio do telefone solicitado",
            "A2DP.Connection.Opened" => "Áudio do telefone aberto",
            "A2DP.Connection.IncomingOpened" => "Telefone abriu o áudio no PC",
            "A2DP.Connection.Closed" => $"Áudio do telefone encerrado{(reason is null ? string.Empty : $" · {reason}")}",
            "A2DP.Connection.RefreshFailed" => $"Ajuste automático do áudio falhou{(reason is null ? string.Empty : $" · {reason}")}",
            "A2DP.Connection.RefreshRetryScheduled" => "Ajuste do áudio: nova tentativa em 2 s",
            "A2DP.Connection.Refreshed" => "Áudio do telefone reajustado",
            "A2DP.Connection.RefreshSkipped" => "Ajuste do áudio ignorado",
            "A2DP.Listener.Started" => "Receptor de áudio pronto para o telefone",
            "A2DP.Listener.Opened" => "Telefone abriu o receptor de áudio",
            "A2DP.AutoReconnect.Enabled" => "Reconexão automática ligada",
            "A2DP.AutoReconnect.Disabled" => "Reconexão automática desligada",
            "A2DP.AutoReconnect.Attempt" => "Reconexão automática: tentando",
            "A2DP.AutoReconnect.Succeeded" => "Reconexão automática concluída",
            "A2DP.AutoReconnect.Waiting" => "Reconexão automática: aguardando o telefone",
            "A2DP.AutoReconnect.RetryScheduled" => $"Reconexão automática: nova tentativa em {Field(data, "delaySeconds") ?? "?"} s",
            "A2DP.AutoReconnect.TargetUnavailable" => "Reconexão automática: alvo indisponível",
            "A2DP.AutoReconnect.DiscoveryFailed" => "Reconexão automática: falha na descoberta",
            "A2DP.AutoReconnect.ConnectFailed" => "Reconexão automática: falha na conexão",
            "A2DP.Service.Disposed" => "Serviço de áudio encerrado",
            "App.MainPage.Loaded" => "Aplicativo iniciado",
            "App.Session.Ended" => "Aplicativo encerrado",
            "App.MainWindow.Shown" => "Janela aberta",
            "App.MainWindow.HiddenToTray" => "Janela oculta na bandeja",
            "App.Tray.LeftClicked" => "Painel da bandeja aberto",
            "App.Tray.DiagnosticsClicked" => "Diagnóstico aberto pela bandeja",
            "App.MediaAudioButton.Clicked" => "Áudio A2DP solicitado",
            "App.MediaAudioButton.Completed" => Flag(data, "connected") == "sim"
                ? "Áudio A2DP ativado"
                : "Áudio A2DP não abriu",
            "App.InspectionButton.Completed" => "Inspeção do dispositivo concluída",
            "App.Refresh.Completed" => $"Lista atualizada · {Field(data, "total") ?? "?"} dispositivo(s) · {Field(data, "connected") ?? "?"} conectado(s)",
            "App.BatteryAlert.Low" => $"Bateria baixa: {Field(data, "percentage") ?? "?"}%",
            "App.LogViewer.Opened" => "Logs completos consultados",
            "Battery.Query.Completed" => "Consulta de bateria concluída",
            "Battery.Query.Started" => "Consulta de bateria iniciada",
            "Battery.Service.Disposed" => "Serviço de bateria encerrado",
            "Battery.ProviderResult" => DescribeBatteryProvider(data),
            "Battery.WindowsProperties.Unavailable" => "Bateria: propriedades do Windows sem valor",
            "Battery.Gatt.QueryStarted" => "Bateria (GATT): consulta iniciada",
            "Battery.Gatt.EndpointResolved" => "Bateria (GATT): endpoint resolvido",
            "Battery.Gatt.ServiceQuery" => $"Bateria (GATT): serviços consultados · {Field(data, "status") ?? "?"}",
            "Battery.Gatt.Unavailable" => $"Bateria (GATT) indisponível{(reason is null ? string.Empty : $" · {reason}")}",
            "Battery.Gatt.Report" => "Bateria (GATT): leitura recebida",
            "Battery.Gatt.ReadResult" => "Bateria (GATT): leitura concluída",
            "Audio.Endpoints.Enumerated" => $"Endpoints de áudio: {Field(data, "count") ?? "?"} ({Field(data, "direction") ?? "?"})",
            "Audio.Endpoints.EnumerationStarted" => $"Enumerando endpoints de {Field(data, "direction") ?? "áudio"}",
            "Audio.DefaultEndpoint.Observed" => $"Saída padrão do Windows: {Field(data, "name") ?? "observada"}",
            "Bluetooth.Snapshot.Requested" => "Inventário Bluetooth solicitado",
            "Bluetooth.Snapshot.Completed" => $"Inventário Bluetooth: {Field(data, "count") ?? "?"} dispositivo(s), {Field(data, "connected") ?? "?"} conectado(s)",
            "Bluetooth.Watch.Subscribed" => "Observação de dispositivos ativa",
            "Bluetooth.DeviceWatcher.Ready" => "Observação de dispositivos pronta",
            "App.Device.Selected" => $"Dispositivo selecionado: {device}",
            "App.DeviceWatch.Started" => "Observação de dispositivos iniciada",
            "App.DeviceWatch.Failed" => "Observação de dispositivos interrompida",
            "App.MainPage.Created" => "Janela principal criada",
            "App.MainWindow.Created" => "Janela criada",
            "App.Filter.Changed" => $"Filtro de dispositivos: {Field(data, "filter") ?? "alterado"}",
            "App.AudioEndpoint.Selected" => $"Saída de áudio escolhida: {Field(data, "name") ?? "?"}",
            "App.A2DP.Listening.Applied" => $"Receptor A2DP: {Field(data, "targets") ?? "0"} alvo(s)",
            "App.A2DP.AutoReconnect.Armed" => "Reconexão automática armada",
            "RemoteVolume.Status.Requested" => "Volume remoto consultado",
            "RemoteVolume.Set.Requested" => "Volume remoto alterado",
            "HFP.Transport.Observed" => "Transporte de chamadas observado",
            _ => eventName,
        };
    }

    public static string DescribeDetail(string eventName, IReadOnlyDictionary<string, string?> data)
    {
        var parts = new List<string>(4) { eventName };
        foreach (var key in new[] { "reason", "state", "status", "result", "attempt", "elapsedMs" })
        {
            if (Field(data, key) is { } value)
            {
                parts.Add($"{key}={value}");
            }
        }

        return string.Join(" · ", parts);
    }

    private static string DeviceLabel(IReadOnlyDictionary<string, string?> data) =>
        Field(data, "name") ?? Field(data, "deviceName") ?? "Dispositivo";

    private static string DescribeBatteryProvider(IReadOnlyDictionary<string, string?> data)
    {
        var provider = Field(data, "provider") ?? "provider";
        return Field(data, "percentage") is { } percentage
            ? $"Bateria: {provider} → {percentage}%"
            : $"Bateria: {provider} → sem valor";
    }

    private static string Flag(IReadOnlyDictionary<string, string?> data, string key) => data.TryGetValue(key, out var value)
        ? value switch
        {
            "true" => "sim",
            "false" => "não",
            _ => value ?? "desconhecido",
        }
        : "desconhecido";

    private static string FormatDuration(double seconds)
    {
        if (seconds < 60)
        {
            return $"{seconds.ToString("0.#", CultureInfo.InvariantCulture)} s";
        }

        if (seconds < 3600)
        {
            return $"{(seconds / 60).ToString("0.#", CultureInfo.InvariantCulture)} min";
        }

        return $"{(seconds / 3600).ToString("0.#", CultureInfo.InvariantCulture)} h";
    }

    private static string? Field(IReadOnlyDictionary<string, string?> data, string key) =>
        data.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
}

/// <summary>
/// Bounded, deduplicated in-memory window over the durable log. It is a view: the JSONL file stays
/// authoritative, and clearing this feed never deletes a log file.
/// </summary>
public sealed class ActivityFeed
{
    public const int Capacity = 1000;

    private readonly object gate = new();
    private readonly List<ActivityRecord> entries = new();
    private readonly HashSet<string> keys = new(StringComparer.Ordinal);
    private int deviceConnections;
    private int deviceDisconnections;
    private int audioOpens;
    private int audioCloses;
    private int alerts;

    public int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    public int DeviceConnections
    {
        get
        {
            lock (gate)
            {
                return deviceConnections;
            }
        }
    }

    public int DeviceDisconnections
    {
        get
        {
            lock (gate)
            {
                return deviceDisconnections;
            }
        }
    }

    public int AudioOpens
    {
        get
        {
            lock (gate)
            {
                return audioOpens;
            }
        }
    }

    public int AudioCloses
    {
        get
        {
            lock (gate)
            {
                return audioCloses;
            }
        }
    }

    public int Alerts
    {
        get
        {
            lock (gate)
            {
                return alerts;
            }
        }
    }

    /// <summary>Adds an event once; the same session/sequence pair is ignored on a later seed.</summary>
    public bool Add(ActivityRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var key = record.Sequence > 0
            ? $"{record.SessionId}|{record.Sequence}"
            : $"{record.TimestampUtc:O}|{record.Event}";
        lock (gate)
        {
            if (!keys.Add(key))
            {
                return false;
            }

            entries.Add(record);
            Track(record, +1);
            while (entries.Count > Capacity)
            {
                var oldest = entries[0];
                entries.RemoveAt(0);
                Track(oldest, -1);
                keys.Remove(oldest.Sequence > 0
                    ? $"{oldest.SessionId}|{oldest.Sequence}"
                    : $"{oldest.TimestampUtc:O}|{oldest.Event}");
            }

            return true;
        }
    }

    private void Track(ActivityRecord record, int delta)
    {
        if (record.Event.StartsWith("Bluetooth.Device.", StringComparison.Ordinal))
        {
            deviceConnections += record.Event == "Bluetooth.Device.Connected" ? delta : 0;
            deviceDisconnections += record.Event == "Bluetooth.Device.Disconnected" ? delta : 0;
        }
        else if (record.Event is "A2DP.Connection.Opened" or "A2DP.Connection.IncomingOpened")
        {
            audioOpens += delta;
        }
        else if (record.Event == "A2DP.Connection.Closed")
        {
            audioCloses += delta;
        }

        alerts += record.IsAlert ? delta : 0;
    }

    /// <summary>Newest first, optionally filtered by category and device.</summary>
    public IReadOnlyList<ActivityRecord> Snapshot(
        ActivityFilter filter = ActivityFilter.All,
        string? deviceId = null,
        int max = Capacity)
    {
        if (max <= 0)
        {
            return [];
        }

        lock (gate)
        {
            var result = new List<ActivityRecord>(Math.Min(max, entries.Count));
            for (var index = entries.Count - 1; index >= 0 && result.Count < max; index--)
            {
                var record = entries[index];
                if (ActivityLog.Matches(record, filter, deviceId))
                {
                    result.Add(record);
                }
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            keys.Clear();
            deviceConnections = 0;
            deviceDisconnections = 0;
            audioOpens = 0;
            audioCloses = 0;
            alerts = 0;
        }
    }
}
