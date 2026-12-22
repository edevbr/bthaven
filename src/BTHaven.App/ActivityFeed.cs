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

    public static string Describe(string eventName, IReadOnlyDictionary<string, string?> data) =>
        DescribeKnown(eventName, data) ?? DescribeUnlisted(eventName);

    private static string? DescribeKnown(string eventName, IReadOnlyDictionary<string, string?> data)
    {
        var device = DeviceLabel(data);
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
            "Bluetooth.Device.Updated" => $"{device} atualizado, conectado: {Flag(data, "isConnected")}",
            "A2DP.Connection.Requested" => "Áudio do telefone solicitado",
            "A2DP.Connection.Opened" => "Áudio do telefone aberto",
            "A2DP.Connection.IncomingOpened" => "Telefone abriu o áudio no PC",
            "A2DP.Connection.OpenResult" => $"Resposta do Windows ao abrir o áudio: {TechnicalText.Describe(Field(data, "status"))}",
            "A2DP.Connection.StateChanged" or "A2DP.Connection.State" =>
                $"Áudio do telefone: {TechnicalText.Describe(Field(data, "state"))}",
            "A2DP.Connection.Closed" => "Áudio do telefone encerrado",
            "A2DP.Connection.Cancelled" => "Abertura do áudio cancelada",
            "A2DP.Connection.Failed" => "Falha ao abrir o áudio do telefone",
            "A2DP.Connection.Unavailable" => "O Windows não criou a conexão de áudio",
            "A2DP.Connection.RefreshFailed" => "Ajuste automático do áudio falhou",
            "A2DP.Connection.RefreshRetryScheduled" => "Ajuste do áudio: nova tentativa em 2 s",
            "A2DP.Connection.Refreshed" => "Áudio do telefone reajustado",
            "A2DP.Connection.RefreshSkipped" => "Ajuste do áudio ignorado",
            "A2DP.Audio.FirstSignal" => $"Primeiro som na saída padrão após {Milliseconds(data, "msSinceOpened")}",
            "A2DP.Audio.NoSignal" => $"Áudio aberto, mas sem som na saída padrão por {Milliseconds(data, "windowMs")}",
            "A2DP.Audio.ProbeFailed" => "Não foi possível medir o som da saída padrão",
            "A2DP.Discovery.Started" => "Procurando celulares que enviam áudio",
            "A2DP.Discovery.Completed" => "Busca de celulares que enviam áudio concluída",
            "A2DP.Discovery.Failed" => "Falha ao procurar celulares que enviam áudio",
            "A2DP.Target.Observed" => $"{device} pode enviar áudio para este PC",
            "A2DP.TargetWatcher.Failed" => "Falha ao acompanhar os celulares que enviam áudio",
            "A2DP.Listener.Started" => "Receptor de áudio pronto para o telefone",
            "A2DP.Listener.Stopped" => "Receptor de áudio parado",
            "A2DP.Listener.Failed" or "A2DP.Listener.Unavailable" => "O Windows não iniciou o receptor de áudio",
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
            "App.Refresh.Completed" => $"Lista atualizada: {Field(data, "total") ?? "?"} dispositivo(s), {Field(data, "connected") ?? "?"} conectado(s)",
            "App.BatteryAlert.Low" => $"Bateria baixa: {Field(data, "percentage") ?? "?"}%",
            "App.LogViewer.Opened" => "Logs completos consultados",
            "Battery.Query.Completed" => "Consulta de bateria concluída",
            "Battery.Query.Started" => "Consulta de bateria iniciada",
            "Battery.Service.Disposed" => "Serviço de bateria encerrado",
            "Battery.ProviderResult" => DescribeBatteryProvider(data),
            "Battery.WindowsProperties.Unavailable" => "Bateria: propriedades do Windows sem valor",
            "Battery.Gatt.QueryStarted" => "Bateria (GATT): consulta iniciada",
            "Battery.Gatt.EndpointResolved" => "Bateria (GATT): endpoint resolvido",
            "Battery.Gatt.ServiceQuery" => "Bateria (GATT): serviços consultados",
            "Battery.Gatt.Unavailable" => "Bateria (GATT) indisponível",
            "Battery.Gatt.Report" => "Bateria (GATT): leitura recebida",
            "Battery.Gatt.ReadResult" => "Bateria (GATT): leitura concluída",
            "Audio.Endpoints.Enumerated" => $"Dispositivos de áudio de {TechnicalText.Describe(Field(data, "direction"))}: {Field(data, "count") ?? "?"}",
            "Audio.Endpoints.EnumerationStarted" => $"Listando dispositivos de áudio de {TechnicalText.Describe(Field(data, "direction"))}",
            "Audio.DefaultEndpoint.Observed" => $"Saída padrão do Windows: {Field(data, "name") ?? "observada"}",
            "Bluetooth.Snapshot.Requested" => "Inventário Bluetooth solicitado",
            "Bluetooth.Snapshot.Completed" => $"Inventário Bluetooth: {Field(data, "count") ?? "?"} dispositivo(s), {Field(data, "connected") ?? "?"} conectado(s)",
            "Bluetooth.Watch.Subscribed" => "Observação de dispositivos ativa",
            "Bluetooth.DeviceWatchers.Ready" => "Observação de dispositivos pronta",
            "App.Device.Selected" => $"Dispositivo selecionado: {device}",
            "App.DeviceWatch.Started" => "Observação de dispositivos iniciada",
            "App.DeviceWatch.Failed" => "Observação de dispositivos interrompida",
            "App.MainPage.Created" => "Janela principal criada",
            "App.MainWindow.Created" => "Janela criada",
            "App.Filter.Changed" => "Filtro de dispositivos alterado",
            "App.AudioEndpoint.Selected" => $"Saída de áudio escolhida: {Field(data, "name") ?? "?"}",
            "App.A2DP.AutoOpen.Failed" => "Falha ao abrir o áudio do telefone sozinho",
            "App.A2DP.Listening.Failed" => "Falha ao preparar o receptor de áudio",
            "App.Settings.Saved" => "Configurações salvas",
            "App.Shutdown.Failed" => "O encerramento falhou ou passou do limite de tempo",
            "App.A2DP.Listening.Applied" => $"Receptor A2DP: {Field(data, "targets") ?? "0"} alvo(s)",
            "App.A2DP.AutoReconnect.Armed" => "Reconexão automática armada",
            "RemoteVolume.Status.Requested" => "Volume remoto consultado",
            "RemoteVolume.Set.Requested" => "Volume remoto alterado",
            "HFP.Transport.Observed" => "Transporte de chamadas observado",
            _ => null,
        };
    }

    // The log grows new events faster than this table: the title still says the area and the outcome,
    // and the detail names the event so it can be found in the log.
    private static string DescribeUnlisted(string eventName)
    {
        var area = eventName.Split('.', 2)[0] switch
        {
            "A2DP" => "Áudio do telefone",
            "Audio" => "Dispositivos de áudio",
            "HFP" => "Chamadas pelo PC",
            "Battery" => "Bateria",
            "Bluetooth" => "Bluetooth",
            "RemoteVolume" => "Volume remoto",
            "Diagnostics" or "SetupHealth" => "Diagnóstico",
            "App" => "BTHaven",
            _ => "Outro componente",
        };
        var outcome = eventName switch
        {
            _ when eventName.EndsWith("Failed", StringComparison.Ordinal) => "falha",
            _ when eventName.EndsWith("Requested", StringComparison.Ordinal) => "pedido recebido",
            _ when eventName.EndsWith("Started", StringComparison.Ordinal) => "operação iniciada",
            _ when eventName.EndsWith("Completed", StringComparison.Ordinal) => "operação concluída",
            _ when eventName.EndsWith("Cancelled", StringComparison.Ordinal) => "operação cancelada",
            _ when eventName.EndsWith("Unavailable", StringComparison.Ordinal) => "indisponível",
            _ => "evento registrado",
        };
        return $"{area}: {outcome}";
    }

    public static string DescribeDetail(string eventName, IReadOnlyDictionary<string, string?> data)
    {
        var parts = new List<string>(4);
        Add("Motivo", TranslatedField("reason"));
        Add("Estado", TranslatedField("state"));
        Add("Resultado", TranslatedField("status") ?? TranslatedField("result"));
        Add("Tentativa", Field(data, "attempt"));
        Add("Duração", Field(data, "elapsedMs") is null ? null : Milliseconds(data, "elapsedMs"));
        Add("Evento", DescribeKnown(eventName, data) is null ? eventName : null);
        return string.Join(", ", parts);

        void Add(string label, string? value)
        {
            if (value is not null)
            {
                parts.Add($"{label}: {value}");
            }
        }

        string? TranslatedField(string key) =>
            Field(data, key) is { } value ? TechnicalText.Describe(value) : null;
    }

    private static string Milliseconds(IReadOnlyDictionary<string, string?> data, string key) =>
        double.TryParse(Field(data, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? FormatDuration(value / 1000)
            : "tempo desconhecido";

    private static string DeviceLabel(IReadOnlyDictionary<string, string?> data) =>
        Field(data, "name") ?? Field(data, "deviceName") ?? "Dispositivo";

    private static string DescribeBatteryProvider(IReadOnlyDictionary<string, string?> data)
    {
        var via = BatteryTextFormatter.FormatSource(Field(data, "provider")) is { } source ? $" {source}" : string.Empty;
        return Field(data, "percentage") is { } percentage
            ? $"Bateria lida{via}: {percentage}%"
            : $"Bateria consultada{via}: sem valor";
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

    /// <summary>
    /// Adds an event once, at its place in time: history read from the file arrives after the first
    /// live events and must stay below them. A full window refuses an event older than all it holds.
    /// </summary>
    public bool Add(ActivityRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (gate)
        {
            var index = entries.Count;
            while (index > 0 && IsAfter(entries[index - 1], record))
            {
                index--;
            }

            var full = entries.Count >= Capacity;
            if ((full && index == 0) || !keys.Add(KeyOf(record)))
            {
                return false;
            }

            entries.Insert(index, record);
            Track(record, +1);
            if (full)
            {
                var oldest = entries[0];
                entries.RemoveAt(0);
                Track(oldest, -1);
                keys.Remove(KeyOf(oldest));
            }

            return true;
        }
    }

    private static string KeyOf(ActivityRecord record) => record.Sequence > 0
        ? $"{record.SessionId}|{record.Sequence}"
        : $"{record.TimestampUtc:O}|{record.Event}";

    // Two events of one session can share a timestamp; the sequence then tells which came first.
    private static bool IsAfter(ActivityRecord left, ActivityRecord right) =>
        left.TimestampUtc > right.TimestampUtc
        || (left.TimestampUtc == right.TimestampUtc
            && left.Sequence > right.Sequence
            && string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal));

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
