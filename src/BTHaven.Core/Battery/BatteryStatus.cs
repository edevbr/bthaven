namespace BTHaven.Core.Battery;

/// <summary>Faixa de carga usada para cor e alerta; <see cref="Unknown"/> quando não há porcentagem.</summary>
public enum BatteryLevel
{
    Unknown,
    Normal,
    Low,
    Critical,
}

/// <summary>
/// O que a bateria de um dispositivo "diz" ao usuário. Cada valor sem porcentagem carrega o
/// motivo, para que "Sem leitura" nunca signifique três coisas diferentes.
/// </summary>
public enum BatteryStatusKind
{
    // Há uma leitura atual com porcentagem.
    Normal,
    Charging,
    Low,
    Critical,

    /// <summary>Leitura atual com estado de carga, mas sem porcentagem.</summary>
    PercentageUnavailable,

    /// <summary>Não há leitura atual; só uma leitura antiga, que pode ter mudado.</summary>
    LastReading,

    // Sem nenhum valor, sempre com um motivo.
    Querying,
    NotQueried,
    Disconnected,
    NotReported,
    Failed,
}

/// <summary>Próximo passo recomendado. A interface só o oferece se souber executá-lo.</summary>
public enum BatteryAction
{
    None,
    Connect,
    Retry,
}

/// <summary>
/// Classificação pura da bateria de um dispositivo a partir da telemetria e do estado de
/// conexão. Não contém texto de interface nem relógio: a regra "sem leitura real, sem número"
/// fica aqui, onde pode ser testada sem UI.
/// </summary>
public sealed record BatteryStatus
{
    public const int LowPercentage = BatteryAlertPolicy.LowPercentage;
    public const int CriticalPercentage = 10;

    public required BatteryStatusKind Kind { get; init; }

    /// <summary>Porcentagem 0..100 da leitura exibida; <c>null</c> quando não há leitura.</summary>
    public int? Percentage { get; init; }

    public bool IsCharging { get; init; }
    public BatteryLevel Level { get; init; }

    /// <summary>Quando a leitura exibida (atual ou antiga) foi feita.</summary>
    public DateTimeOffset? ReadAt { get; init; }

    /// <summary>Provedor que produziu a leitura exibida.</summary>
    public string? Source { get; init; }

    public BatteryConfidence Confidence { get; init; }

    /// <summary>Há uma consulta em andamento enquanto uma leitura antiga continua à vista.</summary>
    public bool IsRefreshing { get; init; }

    /// <summary>A última tentativa terminou em falha, embora exista uma leitura antiga.</summary>
    public bool LastAttemptFailed { get; init; }

    public BatteryAction Action { get; init; }

    public bool HasPercentage => Percentage is not null;

    /// <summary>O valor exibido é antigo, não a leitura atual.</summary>
    public bool IsStale => Kind == BatteryStatusKind.LastReading;

    /// <param name="telemetry">Entrada do coordenador; <c>null</c> se o dispositivo nunca foi consultado.</param>
    /// <param name="isConnected">
    /// Estado de conexão do dispositivo. <c>null</c> = desconhecido: nesse caso nunca se conclui
    /// "desconectado".
    /// </param>
    public static BatteryStatus From(BatteryTelemetryEntry? telemetry, bool? isConnected = null)
    {
        var disconnected = isConnected == false;

        if (telemetry?.Current is { } current)
        {
            var charging = current.IsCharging == true;
            if (current.Percentage is int percentage)
            {
                var clamped = Clamp(percentage);
                return new BatteryStatus
                {
                    Kind = charging ? BatteryStatusKind.Charging : KindFor(clamped),
                    Percentage = clamped,
                    IsCharging = charging,
                    Level = LevelFor(clamped, charging),
                    ReadAt = current.LastUpdated,
                    Source = current.Source,
                    Confidence = current.Confidence,
                };
            }

            return new BatteryStatus
            {
                Kind = BatteryStatusKind.PercentageUnavailable,
                IsCharging = charging,
                Level = BatteryLevel.Unknown,
                ReadAt = current.LastUpdated,
                Source = current.Source,
                Confidence = current.Confidence,
            };
        }

        if (telemetry?.LastAvailable is { Percentage: int lastPercentage } last)
        {
            var clamped = Clamp(lastPercentage);
            return new BatteryStatus
            {
                Kind = BatteryStatusKind.LastReading,
                Percentage = clamped,
                Level = LevelFor(clamped, charging: false),
                ReadAt = last.LastUpdated,
                Source = last.Source,
                Confidence = last.Confidence,
                IsRefreshing = telemetry.Status == BatteryTelemetryStatus.Loading,
                LastAttemptFailed = telemetry.Status == BatteryTelemetryStatus.Failed,
                Action = disconnected ? BatteryAction.Connect : BatteryAction.Retry,
            };
        }

        // Um aparelho desconectado não consegue responder: isso explica o "sem valor" melhor do
        // que uma consulta em andamento, uma falha ou um "não informou" que seria só consequência
        // da desconexão. Ele vem antes de "consultando" porque a consulta de um aparelho que não
        // responde pode levar vários segundos, e o que o usuário pode fazer é conectar.
        if (disconnected)
        {
            return new BatteryStatus
            {
                Kind = BatteryStatusKind.Disconnected,
                Action = BatteryAction.Connect,
            };
        }

        var status = telemetry?.Status ?? BatteryTelemetryStatus.NotRequested;
        if (status == BatteryTelemetryStatus.Loading)
        {
            return new BatteryStatus { Kind = BatteryStatusKind.Querying };
        }

        return status switch
        {
            BatteryTelemetryStatus.Failed => new BatteryStatus
            {
                Kind = BatteryStatusKind.Failed,
                Action = BatteryAction.Retry,
            },
            BatteryTelemetryStatus.NotRequested => new BatteryStatus
            {
                Kind = BatteryStatusKind.NotQueried,
                Action = BatteryAction.Retry,
            },
            _ => new BatteryStatus
            {
                Kind = BatteryStatusKind.NotReported,
                Action = BatteryAction.Retry,
            },
        };
    }

    /// <summary>Carregando nunca é "baixa": o aparelho já está na tomada.</summary>
    public static BatteryLevel LevelFor(int percentage, bool charging)
    {
        if (charging)
        {
            return BatteryLevel.Normal;
        }

        return percentage switch
        {
            <= CriticalPercentage => BatteryLevel.Critical,
            <= LowPercentage => BatteryLevel.Low,
            _ => BatteryLevel.Normal,
        };
    }

    private static BatteryStatusKind KindFor(int percentage) => LevelFor(percentage, charging: false) switch
    {
        BatteryLevel.Critical => BatteryStatusKind.Critical,
        BatteryLevel.Low => BatteryStatusKind.Low,
        _ => BatteryStatusKind.Normal,
    };

    private static int Clamp(int percentage) => Math.Clamp(percentage, 0, 100);
}
