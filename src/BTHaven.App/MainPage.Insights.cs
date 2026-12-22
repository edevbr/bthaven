using System.Text;
using BTHaven.Core.Audio;
using BTHaven.Core.Battery;
using BTHaven.Core.Diagnostics;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Xaml;

namespace BTHaven_App;

/// <summary>
/// Superfícies de sessão: linha do tempo, histórico/alerta de bateria e o relatório de setup.
/// Tudo é derivado de observações que já aconteceram (watcher, telemetria de bateria, estado
/// A2DP) - nada aqui faz polling novo, grava em disco ou entra no export de diagnósticos.
/// </summary>
public sealed partial class MainPage
{
    private const int TimelineRowsShown = 20;
    private const int BatteryHistoryRowsShown = 20;

    private readonly SessionTimeline timeline = new();
    private readonly BatteryHistoryBook batteryHistory = new();
    private readonly BatteryAlertBook batteryAlerts = new();
    private readonly SetupHealthObserver setupHealth;
    // Ultima leitura publicada por dispositivo, usada apenas para deduplicar a linha do tempo
    // (ela registra transicoes observadas, nao historico) e podada junto com a lista de dispositivos.
    private readonly Dictionary<string, BatteryHistorySample> lastTimelineReading = new(StringComparer.OrdinalIgnoreCase);
    private bool batteryHistoryEnabled;

    // Observações que o relatório de saúde pode afirmar. Um valor ausente significa "não
    // observado", nunca um sucesso presumido.
    private IReadOnlyList<AudioEndpointModel> renderEndpoints = [];
    private IReadOnlyList<AudioEndpointModel> captureEndpoints = [];
    private string? renderEndpointFailure;
    private string? captureEndpointFailure;
    private int a2dpTargetCount;
    private string? a2dpFailure;
    private string? hfpActivationResult;
    private string? hfpActivationFailure;
    private string? hfpEnumerationFailure;

    /// <summary>
    /// Descarta o resultado explícito do HFP. É do dispositivo testado, então só a mudança de
    /// seleção (ou de proveniência de capacidade) o invalida - uma reconsulta A2DP do mesmo
    /// dispositivo não pode apagar uma negativa/resultado real do HFP.
    /// </summary>
    private void ClearHfpOutcome()
    {
        hfpActivationResult = null;
        hfpActivationFailure = null;
        hfpEnumerationFailure = null;
    }

    /// <summary>Notificação de bandeja pedida pela página; ligada pela janela que possui o ícone.</summary>
    internal Action<string, string>? NotificationRequested { get; set; }

    private void RecordTimeline(SessionTimelineKind kind, string? deviceId, string summary)
    {
        timeline.Add(kind, deviceId, summary, DateTimeOffset.UtcNow);
        RefreshTimelineSurface();
        RefreshActivitySnapshot();
    }

    private void UpdateDefaultRenderEndpointText(AudioEndpointModel? defaultRenderEndpoint)
    {
        // Ajuda de observacao: mostra qual endpoint o Windows expoe como padrao agora, sem afirmar
        // que ha audio passando por ele.
        DefaultRenderEndpointText.Text = defaultRenderEndpoint is null
            ? "Endpoint padrão do Windows: não observado nesta atualização."
            : $"Endpoint padrão do Windows: {defaultRenderEndpoint.Name}"
                + (defaultRenderEndpoint.Format is null ? " (formato não exposto)." : $" ({defaultRenderEndpoint.Format}).");
    }

    private void RefreshTimelineSurface()
    {
        if (disposed || DiagnosticsView.Visibility != Visibility.Visible)
        {
            return;
        }

        var entries = selectedDeviceId is null
            ? []
            : timeline.Snapshot(selectedDeviceId, TimelineRowsShown);
        TimelineSummaryText.Text = selectedDeviceId is null
            ? $"Linha do tempo da sessão: {timeline.Count} evento(s); selecione um dispositivo para filtrar."
            : $"Linha do tempo da sessão: {entries.Count} de {timeline.Count} evento(s) deste dispositivo (limite de {SessionTimeline.Capacity} na memória).";
        TimelineText.Text = entries.Count == 0
            ? "Nenhum evento desta sessão para este dispositivo."
            : string.Join(
                Environment.NewLine,
                entries.Select(entry => $"{entry.ObservedAt.ToLocalTime():HH:mm:ss}  {TimelineKindLabel(entry.Kind)}: {entry.Summary}"));
    }

    private static string TimelineKindLabel(SessionTimelineKind kind) => kind switch
    {
        SessionTimelineKind.Device => "dispositivo",
        SessionTimelineKind.Battery => "bateria",
        SessionTimelineKind.MediaAudio => "áudio",
        _ => "evento",
    };

    private void SetBatteryHistoryEnabled(bool enabled)
    {
        batteryHistoryEnabled = enabled;
        AppSettings.WriteBatteryHistoryEnabled(enabled);
        if (!enabled)
        {
            // Desligar apaga o que já estava na memória: o opt-in é a única fonte do histórico.
            batteryHistory.Clear();
            batteryAlerts.Clear();
        }

        RefreshBatteryHistorySurface();
    }

    /// <summary>
    /// Reage a uma leitura publicada pelo coordenador. Só leituras reais (Available com estado)
    /// entram no histórico, leituras repetidas são deduplicadas e nenhuma consulta extra é feita.
    /// </summary>
    private void RecordBatteryObservation(BatteryTelemetryEntry entry)
    {
        if (entry.Status != BatteryTelemetryStatus.Available || entry.Current is not { } current)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var reading = new BatteryHistorySample
        {
            DeviceId = entry.DeviceId,
            Percentage = current.Percentage,
            IsCharging = current.IsCharging,
            Source = current.Source,
            ObservedAt = now,
        };

        // A linha do tempo registra transicoes reais de leitura, deduplicadas pela mesma regra do
        // historico, mesmo com o historico/alertas opt-in desligados: ela nao retem historico, so
        // o ultimo valor por dispositivo para saber o que mudou.
        lastTimelineReading.TryGetValue(entry.DeviceId, out var previous);
        if (!BatteryHistorySample.IsUnchanged(previous, reading))
        {
            lastTimelineReading[entry.DeviceId] = reading;
            RecordTimeline(SessionTimelineKind.Battery, entry.DeviceId, DescribeBatterySample(reading));
        }

        if (!batteryHistoryEnabled
            || !batteryHistory.TryRecord(entry, now, out var sample)
            || sample is null)
        {
            return;
        }

        if (sample.Percentage is int percentage)
        {
            var evaluation = batteryAlerts.Evaluate(entry.DeviceId, percentage, now);
            if (evaluation.ShouldNotify)
            {
                NotifyLowBattery(entry.DeviceId, percentage);
            }
        }

        RefreshBatteryHistorySurface();
    }

    private void PruneTimelineReadings(IReadOnlySet<string> validDeviceIds)
    {
        foreach (var deviceId in lastTimelineReading.Keys.Where(id => !validDeviceIds.Contains(id)).ToArray())
        {
            lastTimelineReading.Remove(deviceId);
        }
    }

    private static string DescribeBatterySample(BatteryHistorySample sample)
    {
        var percentage = sample.Percentage is int value ? $"Bateria {value}%" : "Bateria sem porcentagem";
        var charging = sample.IsCharging switch
        {
            true => "carregando",
            false => "não carregando",
            _ => "carga desconhecida",
        };
        var via = BatteryTextFormatter.FormatSource(sample.Source) is { } source ? $", lida {source}" : string.Empty;
        return $"{percentage}, {charging}{via}";
    }

    private void NotifyLowBattery(string deviceId, int percentage)
    {
        var displayName = devices.TryGetValue(deviceId, out var device)
            ? PreferenceFor(deviceId).DisplayName(device.Name)
            : deviceId;
        logger.Warning("App.BatteryAlert.Low", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["percentage"] = percentage,
        });
        RecordTimeline(SessionTimelineKind.Battery, deviceId, $"Alerta de bateria baixa em {percentage}%");
        // A politica limita a uma *tentativa* por dispositivo por hora: se o shell nao exibir o
        // toast, a entrega e desconhecida e a tentativa continua contando para o limite.
        NotificationRequested?.Invoke("BTHaven", $"{displayName}: bateria em {percentage}%.");
    }

    private void RefreshBatteryHistorySurface()
    {
        if (disposed || DiagnosticsView.Visibility != Visibility.Visible)
        {
            return;
        }

        var samples = selectedDeviceId is null
            ? []
            : batteryHistory.ForDevice(selectedDeviceId, BatteryHistoryRowsShown);
        var sampleCount = selectedDeviceId is null ? 0 : batteryHistory.SampleCount(selectedDeviceId);
        BatteryHistorySummaryText.Text = batteryHistoryEnabled
            ? $"Histórico de bateria (sessão): {sampleCount} leitura(s) deste dispositivo, {batteryHistory.DeviceCount} dispositivo(s) acompanhado(s); retenção de {batteryHistory.Limits.RetentionDays} dias, {batteryHistory.Limits.MaxSamplesPerDevice} amostras por dispositivo."
            : "Histórico e alertas de bateria estão desativados (padrão). Ative em Configurações para guardar leituras desta sessão.";
        BatteryHistoryText.Text = samples.Count == 0
            ? batteryHistoryEnabled ? "Nenhuma leitura real de bateria registrada nesta sessão." : "Desativado."
            : string.Join(
                Environment.NewLine,
                samples.Select(sample => $"{sample.ObservedAt.ToLocalTime():HH:mm:ss}  {DescribeBatterySample(sample)}"));
    }

    /// <summary>
    /// Monta o relatório de setup com o que foi observado nesta sessão. A enumeração HFP é passiva
    /// e o resultado só aparece depois que a ação explícita da página rodou.
    /// </summary>
    private async Task<SetupHealthReport> BuildSetupHealthReportAsync(
        CancellationToken cancellationToken,
        IReadOnlyList<AudioEndpointModel> renderEndpointList,
        IReadOnlyList<AudioEndpointModel> captureEndpointList,
        string? renderFailure,
        string? captureFailure)
    {
        var inputs = await setupHealth.ObserveAsync(cancellationToken);

        // A abertura do diagnostico e uma checagem explicita de saude, e GetAvailableDevicesAsync e
        // so descoberta (sem Connect/Open): a consulta roda sempre, para o relatorio nao reusar uma
        // contagem antiga quando os dispositivos emparelhados mudaram sem nova selecao. O estado do
        // sink nao e alterado por ela.
        var targetCount = a2dpTargetCount;
        var discoveryFailure = a2dpFailure;
        try
        {
            var targets = await a2dpService.GetAvailableDevicesAsync(cancellationToken);
            NoteA2dpDiscovery(targets.Count);
            targetCount = targets.Count;
            discoveryFailure = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            NoteA2dpFailure(exception);
            discoveryFailure = SetupHealthObserver.DescribeFailure(exception);
        }

        inputs = inputs with
        {
            // A lista de endpoints vem da enumeracao que acabou de rodar, com a falha de cada
            // direcao separada: nenhuma direcao esconde a outra.
            AudioObserved = true,
            RenderEndpoints = renderEndpointList,
            CaptureEndpoints = captureEndpointList,
            RenderEndpointFailure = renderFailure,
            CaptureEndpointFailure = captureFailure,
            A2dpDiscoveryConsulted = true,
            A2dpTargetCount = targetCount,
            A2dpState = a2dpService.State,
            A2dpFailure = discoveryFailure,
            // A falha de enumeracao passiva vem do observador; a do refresh so entra quando a
            // observacao fresca nao trouxe nada (nem tipo, nem contagem), para nao esconder uma
            // falha real nem ressuscitar uma falha antiga depois de uma enumeracao bem-sucedida.
            HfpEnumerationFailure = SetupHealthReportBuilder.ResolveHfpEnumerationFailure(
                inputs.HfpEnumerationFailure,
                inputs.HfpTypePresent is not null || inputs.HfpTransportDeviceCount is not null,
                hfpEnumerationFailure),
            HfpActivationResult = hfpActivationResult,
            HfpActivationFailure = hfpActivationFailure,
        };
        return SetupHealthReportBuilder.Build(inputs);
    }

    private static string FormatSetupHealthReport(SetupHealthReport report)
    {
        var builder = new StringBuilder();
        foreach (var group in report.Lines.GroupBy(line => line.Section))
        {
            builder.AppendLine(group.Key);
            foreach (var line in group)
            {
                builder.AppendLine($"  {line.Label}: {TechnicalText.Describe(line.Value)} [{SetupHealthStatusText.Describe(line.Status)}]");
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }
}
