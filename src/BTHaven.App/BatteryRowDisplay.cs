using System.Globalization;
using BTHaven.Core.Battery;

namespace BTHaven_App;

/// <summary>
/// Leitura de bateria no formato de interface: valor, barra, nota, e o motivo quando nao ha
/// valor. A mesma estrutura alimenta a linha da lista, o flyout da bandeja e o cartao de
/// detalhe, para que os tres digam sempre a mesma coisa. Sem UI e sem relogio proprio, para que
/// "lido ontem 21:10" seja testavel. Sem porcentagem real o valor e "Sem leitura": nunca se
/// estima um numero, e <see cref="Headline"/>/<see cref="Explanation"/> dizem por que.
/// </summary>
public readonly record struct BatteryRowDisplay(
    string Value,
    int? Percentage,
    bool IsCharging,
    bool IsStale,
    string Note,
    BatteryLevel Level)
{
    public const string NoReading = "Sem leitura";
    public const int LowThreshold = BatteryStatus.LowPercentage;
    public const int CriticalThreshold = BatteryStatus.CriticalPercentage;

    public BatteryStatusKind Kind { get; init; }

    /// <summary>Titulo do cartao de detalhe: "O aparelho nao informou a bateria".</summary>
    public string Headline { get; init; } = string.Empty;

    /// <summary>Uma ou duas frases com o motivo e o que isso significa.</summary>
    public string Explanation { get; init; } = string.Empty;

    /// <summary>Explicacao mais longa, aberta sob demanda ("Por que isso acontece?").</summary>
    public string Why { get; init; } = string.Empty;

    public BatteryAction Action { get; init; }

    public string ActionLabel { get; init; } = string.Empty;

    /// <summary>Ha uma consulta em andamento enquanto a leitura antiga continua visivel.</summary>
    public bool IsRefreshing { get; init; }

    public bool HasAction => Action != BatteryAction.None;

    /// <summary>Fracao 0..1 usada pela barra; 0 quando nao ha porcentagem.</summary>
    public double Fraction => Percentage is int percentage ? Math.Clamp(percentage, 0, 100) / 100d : 0d;

    /// <param name="isConnected">
    /// Estado de conexao do dispositivo, quando conhecido. Sem ele nunca se conclui
    /// "desconectado".
    /// </param>
    public static BatteryRowDisplay From(
        BatteryTelemetryEntry? telemetry,
        DateTimeOffset now,
        TimeZoneInfo zone,
        bool? isConnected = null) =>
        FromStatus(BatteryStatus.From(telemetry, isConnected), now, zone);

    public static BatteryRowDisplay From(BatteryTelemetryEntry? telemetry, bool? isConnected = null) =>
        From(telemetry, DateTimeOffset.Now, TimeZoneInfo.Local, isConnected);

    public static BatteryRowDisplay FromStatus(BatteryStatus status, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(zone);

        var when = status.ReadAt is { } readAt ? DescribeAge(readAt, now, zone) : null;
        var via = BatteryTextFormatter.FormatSource(status.Source);
        var read = via is null ? $"Lida {when}." : $"Lida {when} {via}.";

        var display = new BatteryRowDisplay(
            status.Percentage is int percentage ? $"{percentage}%" : NoReading,
            status.Percentage,
            status.IsCharging,
            status.IsStale,
            string.Empty,
            status.Level)
        {
            Kind = status.Kind,
            Action = status.Action,
            IsRefreshing = status.IsRefreshing,
            ActionLabel = ActionLabelFor(status),
        };

        return status.Kind switch
        {
            BatteryStatusKind.Normal => display with
            {
                Headline = $"Bateria em {display.Value}",
                Explanation = read,
            },
            BatteryStatusKind.Charging => display with
            {
                Note = "Carregando",
                Headline = $"Carregando, {display.Value}",
                Explanation = $"O aparelho informou que está carregando. {read}",
            },
            BatteryStatusKind.Low => display with
            {
                Headline = $"Bateria baixa, {display.Value}",
                Explanation = $"Abaixo de {LowThreshold}%. Com o alerta ligado em Ajustes, o aviso chega no máximo uma vez por hora.",
            },
            BatteryStatusKind.Critical => display with
            {
                Headline = $"Bateria crítica, {display.Value}",
                Explanation = $"Abaixo de {CriticalThreshold}%. Carregue o aparelho em breve.",
            },
            BatteryStatusKind.PercentageUnavailable => display with
            {
                Note = status.IsCharging ? "Carregando" : "Indisponível",
                Headline = status.IsCharging
                    ? "Carregando, porcentagem indisponível"
                    : "Porcentagem indisponível",
                Explanation = "O aparelho informou o estado, mas não o nível.",
            },
            BatteryStatusKind.LastReading => display with
            {
                Note = $"lido {when}",
                Headline = $"Última leitura, {when}",
                Explanation = status.Action == BatteryAction.Connect
                    ? "O aparelho está desconectado, então este valor pode ter mudado. Conecte para atualizar."
                    : status.IsRefreshing
                        ? "Consultando de novo; este valor pode ter mudado."
                        : status.LastAttemptFailed
                            ? "A última consulta falhou, então este valor pode ter mudado."
                            : "O aparelho não respondeu agora, então o valor pode ter mudado.",
            },
            BatteryStatusKind.Querying => display with
            {
                Note = "Consultando",
                Headline = "Consultando…",
                Explanation = "Perguntando ao Windows pelas propriedades do dispositivo e pelo serviço de bateria.",
            },
            BatteryStatusKind.NotQueried => display with
            {
                Note = "Não consultada",
                Headline = "Bateria ainda não consultada",
                Explanation = "Consulte para ler a bateria deste aparelho.",
            },
            BatteryStatusKind.Disconnected => display with
            {
                Note = "Conecte para ver",
                Headline = "Conecte para ver a bateria",
                Explanation = "Aparelhos desconectados não informam bateria.",
            },
            BatteryStatusKind.NotReported => display with
            {
                Note = "Bateria não informada",
                Headline = "O aparelho não informou a bateria",
                Explanation = "O Windows não recebeu o nível, nem pelas propriedades do dispositivo nem pelo serviço GATT. O app não estima um valor.",
                Why = "Celulares costumam não expor a bateria por Bluetooth. Quando o Windows passar a receber o nível, o cartão mostra a porcentagem na próxima consulta. Se o aparelho estiver desconectado, conecte e tente de novo.",
            },
            BatteryStatusKind.Failed => display with
            {
                Note = "Falha na consulta",
                Headline = "Não foi possível consultar",
                Explanation = "O Windows devolveu um erro. O detalhe fica em Avançado e nos logs.",
            },
            _ => display with
            {
                Note = "Indisponível",
                Headline = "Bateria indisponível",
            },
        };
    }

    private static string ActionLabelFor(BatteryStatus status) => status.Action switch
    {
        BatteryAction.Connect => "Conectar",
        BatteryAction.Retry => status.Kind == BatteryStatusKind.NotQueried ? "Consultar" : "Tentar de novo",
        _ => string.Empty,
    };

    // "agora" para uma leitura de segundos atras; alem disso a hora so significa algo quando a
    // leitura e recente (ver FormatWhen).
    private static string DescribeAge(DateTimeOffset reading, DateTimeOffset now, TimeZoneInfo zone)
    {
        var age = now - reading;
        return age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(90)
            ? "agora"
            : FormatWhen(reading, now, zone);
    }

    // "18:42" no mesmo dia, "ontem 21:10" no dia anterior e "dd/MM" alem disso: a hora so
    // significa algo quando a leitura e recente.
    internal static string FormatWhen(DateTimeOffset reading, DateTimeOffset now, TimeZoneInfo zone)
    {
        var localReading = TimeZoneInfo.ConvertTime(reading, zone);
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var days = localNow.Date.Subtract(localReading.Date).Days;
        return days switch
        {
            <= 0 => localReading.ToString("HH:mm", CultureInfo.InvariantCulture),
            1 => $"ontem {localReading.ToString("HH:mm", CultureInfo.InvariantCulture)}",
            _ => localReading.ToString("dd/MM", CultureInfo.InvariantCulture),
        };
    }
}
