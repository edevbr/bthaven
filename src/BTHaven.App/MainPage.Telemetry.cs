using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

public sealed partial class MainPage
{
    private readonly BatteryTelemetryCoordinator batteryTelemetry;
    private bool isRefreshingDeviceInventory;

    private void BatteryTelemetry_Changed(object? sender, BatteryTelemetryChangedEventArgs e)
    {
        var entry = e.Entry;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (disposed || !devices.TryGetValue(entry.DeviceId, out var device))
                {
                    return;
                }

                // Historico, alertas e linha do tempo consomem a publicacao capturada no evento:
                // se uma atualizacao mais nova comecar antes de o dispatcher drenar este callback,
                // reler o estado do coordenador apagaria a leitura real que originou o evento.
                RecordBatteryObservation(entry);

                // A linha e o painel usam a leitura mais nova disponivel, para nao mostrarem um
                // valor que ja foi substituido.
                if (!batteryTelemetry.TryGet(entry.DeviceId, out var latest))
                {
                    return;
                }

                var epoch = selectionEpoch;
                // Somente a linha afetada muda de valor; reconstruir a lista aqui
                // apagava as linhas a cada leitura de bateria e rolava a viewport.
                UpdateRowTelemetry(device, latest);
                if (IsCurrentSelection(latest.DeviceId, epoch))
                {
                    RenderSelectedTelemetry(latest);
                }
            }))
        {
            logger.Warning("App.BatteryTelemetry.ChangeNotApplied", new Dictionary<string, object?>
            {
                ["deviceId"] = entry.DeviceId,
                ["status"] = entry.Status.ToString(),
            });
        }
    }

    private void UpdateRowTelemetry(BluetoothDeviceModel device, BatteryTelemetryEntry? telemetry)
    {
        UpdateHubTelemetry(device, telemetry);
        var row = Rows.FirstOrDefault(candidate => SameId(candidate.Id, device.Id));
        if (row is null)
        {
            return;
        }

        row.Update(device, telemetry, SameId(media.ActiveDeviceId, device.Id), PreferenceFor(device.Id));
    }

    private void RefreshVisibleBatteryTelemetry(bool onlyMissing = false)
    {
        var visiblePresent = GetVisibleDevices()
            .Concat(GetHubConnectedPresentDevices())
            .DistinctBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .Where(device => device.IsPresent)
            .Where(device => !onlyMissing
                || !batteryTelemetry.TryGet(device.Id, out var entry)
                || entry.Status == BatteryTelemetryStatus.NotRequested)
            .ToArray();
        QueueBatteryTelemetryRefresh(visiblePresent, selectedDeviceId);
    }

    private void RefreshBatteryTelemetryForSelection(BluetoothDeviceModel device, long epoch)
    {
        if (isRefreshingDeviceInventory
            || !device.IsPresent
            || !IsCurrentSelection(device.Id, epoch))
        {
            return;
        }
        if (batteryTelemetry.TryGet(device.Id, out var entry)
            && entry.Current is not null)
        {
            return;
        }

        QueueBatteryTelemetryRefresh([device], device.Id);
    }

    private void RefreshBatteryTelemetryForDevice(BluetoothDeviceModel device, bool replaceInFlight)
    {
        if (!device.IsPresent)
        {
            return;
        }
        if (!replaceInFlight
            && batteryTelemetry.TryGet(device.Id, out var entry)
            && entry.Status == BatteryTelemetryStatus.Loading)
        {
            return;
        }

        QueueBatteryTelemetryRefresh([device], SameId(selectedDeviceId, device.Id) ? device.Id : null);
    }

    private void QueueBatteryTelemetryRefresh(
        IReadOnlyList<BluetoothDeviceModel> devicesToRefresh,
        string? priorityDeviceId)
    {
        if (disposed || devicesToRefresh.Count == 0)
        {
            return;
        }

        _ = RunOperationAsync(() => ObserveBatteryTelemetryRefreshAsync(devicesToRefresh, priorityDeviceId));
    }

    private async Task ObserveBatteryTelemetryRefreshAsync(
        IReadOnlyList<BluetoothDeviceModel> devicesToRefresh,
        string? priorityDeviceId)
    {
        try
        {
            await batteryTelemetry.RefreshAsync(devicesToRefresh, priorityDeviceId, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.BatteryTelemetry.RefreshFailed", exception, new Dictionary<string, object?>
            {
                ["deviceCount"] = devicesToRefresh.Count,
                ["priorityDeviceId"] = priorityDeviceId,
            });
        }
    }

    // O cartao de bateria do detalhe usa o mesmo BatteryRowDisplay da lista e do flyout, mais a
    // conexao do dispositivo: assim "—" sempre vem com o motivo e o proximo passo.
    private void RenderSelectedTelemetry(BatteryTelemetryEntry? entry)
    {
        var device = selectedDeviceId is not null && devices.TryGetValue(selectedDeviceId, out var found)
            ? found
            : null;
        var display = BatteryRowDisplay.From(entry, device?.IsConnected);

        BatteryValueText.Text = display.Value;
        BatteryCardMeter.Fraction = display.Fraction;
        BatteryCardMeter.Level = display.Level;
        // Uma leitura antiga aparece esmaecida: o valor existe, mas pode ja ter mudado.
        BatteryMeterHost.Opacity = display.IsStale ? 0.7 : 1d;
        BatteryChargingIcon.Visibility = display.IsCharging ? Visibility.Visible : Visibility.Collapsed;
        var busy = display.Kind == BatteryStatusKind.Querying || display.IsRefreshing;
        BatteryProgressRing.IsActive = busy;
        BatteryProgressRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BatteryHeadlineText.Text = display.Headline;
        BatteryExplanationText.Text = display.Explanation;

        // So se oferece o que o app sabe executar: "Conectar" exige o caminho de audio de midia
        // e "Tentar de novo" exige o dispositivo ao alcance.
        var canAct = display.Action switch
        {
            BatteryAction.Retry => device?.IsPresent == true,
            BatteryAction.Connect => device is not null && DeviceRowViewModel.SupportsMediaToggle(device),
            _ => false,
        };
        BatteryActionButton.Content = display.ActionLabel;
        BatteryActionButton.Tag = display.Action;
        BatteryActionButton.Visibility = canAct ? Visibility.Visible : Visibility.Collapsed;

        var hasWhy = display.Why.Length > 0;
        BatteryWhyButton.Visibility = hasWhy ? Visibility.Visible : Visibility.Collapsed;
        BatteryWhyText.Text = display.Why;
        if (!hasWhy)
        {
            BatteryWhyPanel.Visibility = Visibility.Collapsed;
        }

        RenderBatterySourceDetails(entry);
    }

    // Aba Avancado: o que o coordenador sabe sobre a ultima consulta, sem traducao.
    private void RenderBatterySourceDetails(BatteryTelemetryEntry? entry)
    {
        BatteryTelemetryStatusText.Text = entry?.Status switch
        {
            BatteryTelemetryStatus.Loading => "Carregando",
            BatteryTelemetryStatus.Available => "Atual",
            BatteryTelemetryStatus.Unavailable => "Indisponível",
            BatteryTelemetryStatus.Failed => "Falha",
            _ => "Não consultada",
        };

        if (entry?.Current is { } current)
        {
            BatterySourceText.Text = current.Source;
            BatteryConfidenceText.Text = current.Confidence.ToString();
            BatteryObservedText.Text = $"Leitura atual: {current.LastUpdated.ToLocalTime():HH:mm:ss}";
            return;
        }

        if (entry?.LastAvailable is { } lastAvailable)
        {
            BatterySourceText.Text = $"Última fonte: {lastAvailable.Source}";
            BatteryConfidenceText.Text = $"Última confiança: {lastAvailable.Confidence}";
            BatteryObservedText.Text = $"Última leitura: {lastAvailable.LastUpdated.ToLocalTime():HH:mm:ss}";
            return;
        }

        BatterySourceText.Text = "Não disponível";
        BatteryConfidenceText.Text = "Não disponível";
        BatteryObservedText.Text = entry is { AttemptedAt: var attemptedAt } && attemptedAt != default
            ? $"Tentativa: {attemptedAt.ToLocalTime():HH:mm:ss}"
            : "Nenhuma leitura";
    }

    private void ClearBatteryCard()
    {
        BatteryValueText.Text = "—";
        BatteryCardMeter.Fraction = 0d;
        BatteryCardMeter.Level = BatteryLevel.Unknown;
        BatteryMeterHost.Opacity = 1d;
        BatteryChargingIcon.Visibility = Visibility.Collapsed;
        BatteryProgressRing.IsActive = false;
        BatteryProgressRing.Visibility = Visibility.Collapsed;
        BatteryHeadlineText.Text = string.Empty;
        BatteryExplanationText.Text = string.Empty;
        BatteryActionButton.Visibility = Visibility.Collapsed;
        BatteryWhyButton.Visibility = Visibility.Collapsed;
        BatteryWhyPanel.Visibility = Visibility.Collapsed;
    }

    private void BatteryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BatteryAction action }
            || selectedDeviceId is null
            || !devices.TryGetValue(selectedDeviceId, out var device))
        {
            return;
        }

        switch (action)
        {
            case BatteryAction.Retry:
                RefreshBatteryTelemetryForDevice(device, replaceInFlight: true);
                break;
            case BatteryAction.Connect:
                // Conectar o audio e a mesma operacao do botao principal e do flyout.
                if (Rows.FirstOrDefault(row => SameId(row.Id, device.Id)) is { } row)
                {
                    _ = RunOperationAsync(() => ToggleMediaAsync(row, requested: true));
                }
                break;
        }
    }

    private void BatteryWhyButton_Click(object sender, RoutedEventArgs e) =>
        BatteryWhyPanel.Visibility = BatteryWhyPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;

    private void TechnicalDetailsLink_Click(object sender, RoutedEventArgs e) =>
        DetailSelectorBar.SelectedItem = DiagnosticsSelectorItem;

    // Acao principal do cabecalho: o pedido e o inverso do estado exibido pelo modelo da linha
    // (conectar/ativar quando desligado, desligar quando ativo).
    private void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRowViewModel row })
        {
            return;
        }

        var requested = !row.MediaEnabled;
        _ = RunOperationAsync(() => ToggleMediaAsync(row, requested));
    }

    private static string FormatRssi(int value) =>
        value < 0 ? $"−{-(long)value} dBm" : $"{value} dBm";

    private static bool HasSameEndpointSet(BluetoothDeviceModel previous, BluetoothDeviceModel current) =>
        previous.Endpoints.Count == current.Endpoints.Count
        && previous.Endpoints.All(previousEndpoint => current.Endpoints.Any(currentEndpoint =>
            SameId(previousEndpoint.Id, currentEndpoint.Id)
            && previousEndpoint.Transport == currentEndpoint.Transport));
}
