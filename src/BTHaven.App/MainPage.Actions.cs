using BTHaven.Core.Audio;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Bluetooth;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

public sealed partial class MainPage
{
    private void InspectButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(InspectAsync);

    private async Task InspectAsync()
    {
        logger.Info("App.InspectionButton.Clicked", new Dictionary<string, object?>
        {
            ["deviceId"] = selectedDeviceId,
        });
        if (selectedDeviceId is null || !devices.TryGetValue(selectedDeviceId, out var device))
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Message = "Selecione um dispositivo antes de iniciar a inspeção.";
            return;
        }
        var epoch = selectionEpoch;

        InspectButton.IsEnabled = false;
        InspectionStatusText.Text = "Inspeção em andamento; GATT e RFCOMM podem demorar.";
        try
        {
            var snapshot = await deviceInspector.InspectAsync(device, lifetime.Token);
            if (!IsCurrentSelection(device.Id, epoch))
            {
                return;
            }

            selectedInspection = snapshot;
            RenderInspection(snapshot);
            StatusInfoBar.Severity = snapshot.Diagnostics.Any(diagnostic => diagnostic.Status == "Failed")
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Success;
            StatusInfoBar.Message = $"Inspeção concluída: {snapshot.Endpoints.Count} endpoint(s), {snapshot.GattServices.Count} serviço(s) GATT, {snapshot.RfcommServices.Count} serviço(s) RFCOMM.";
            logger.Info("App.InspectionButton.Completed", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["endpointCount"] = snapshot.Endpoints.Count,
                ["gattServiceCount"] = snapshot.GattServices.Count,
                ["rfcommServiceCount"] = snapshot.RfcommServices.Count,
                ["diagnosticCount"] = snapshot.Diagnostics.Count,
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.InspectionButton.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
            });
            if (!IsCurrentSelection(device.Id, epoch))
            {
                return;
            }
            InspectionStatusText.Text = "Inspeção falhou; consulte Logs.";
            InspectionTextBox.Text = $"Falha na inspeção: {exception.Message}";
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = "A inspeção falhou; o HRESULT e a stack trace foram gravados nos Logs.";
        }
        finally
        {
            InspectButton.IsEnabled = selectedDeviceId is not null && !disposed;
        }
    }

    private void MediaToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: DeviceRowViewModel row } toggle)
        {
            var requested = toggle.IsOn;
            _ = RunOperationAsync(() => ToggleMediaAsync(row, requested));
        }
    }

    // Compartilhada pela lista principal e pelo flyout: quem chama so entrega a linha e o valor
    // pedido; o estado exibido continua pertencendo ao modelo da linha.
    private async Task ToggleMediaAsync(DeviceRowViewModel row, bool requested)
    {
        if (!devices.TryGetValue(row.Id, out var device))
        {
            return;
        }

        // O estado do switch pertence ao modelo da linha: o pedido do usuário vira o valor
        // exibido e o "ocupado" desabilita o controle pelo binding. A conclusão publica o
        // estado autoritativo do coordenador, então uma conexão que falha volta a "desligado"
        // no próprio controle, sem escrita local de IsOn/IsEnabled.
        if (!row.TryBeginMediaToggle(requested))
        {
            return;
        }

        try
        {
            if (requested)
            {
                var targets = await a2dpService.GetAvailableDevicesAsync(lifetime.Token);
                NoteA2dpDiscovery(targets.Count);
                var matches = BluetoothDeviceCorrelation.FindMatches(device, targets);
                if (matches.Length != 1)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Message = matches.Length == 0
                        ? "Nenhum alvo A2DP oficial correspondeu a este dispositivo."
                        : $"Foram encontrados {matches.Length} alvos A2DP; a conexão não foi iniciada por ambiguidade.";
                    return;
                }

                var targetId = matches[0].Id;
                if (string.Equals(selectedDeviceId, device.Id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedA2dpDeviceId = targetId;
                }
                // A acao pode partir da linha de qualquer dispositivo, entao a reconexao vem da
                // preferencia daquele dispositivo - nunca da caixa do dispositivo selecionado.
                var connected = await media.ConnectAsync(
                    device.Id, targetId, PreferenceFor(device.Id).AutoReconnect, lifetime.Token);
                if (connected)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Success;
                    StatusInfoBar.Message = $"Áudio A2DP ativo para {PreferenceFor(device.Id).DisplayName(device.Name)}. Reproduza mídia no telefone para exercitar o caminho.";
                }
                else
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Error;
                    StatusInfoBar.Message = "O Windows não abriu a conexão A2DP; consulte Logs para o HRESULT.";
                }
            }
            else if (string.Equals(media.ActiveDeviceId, device.Id, StringComparison.OrdinalIgnoreCase))
            {
                await media.DisconnectAsync(device.Id, lifetime.Token);
                StatusInfoBar.Severity = InfoBarSeverity.Informational;
                StatusInfoBar.Message = "Áudio A2DP desativado.";
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.MediaToggle.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["isOn"] = requested,
            });
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = "Falha na ação de mídia; o HRESULT e a stack trace foram gravados nos Logs.";
        }
        finally
        {
            // O coordenador é a autoridade sobre a mídia: falha de conexão, alvo ambíguo,
            // cancelamento, desconexão externa e desligamento pelo usuário convergem para o
            // mesmo valor, e o binding aplica esse valor no controle.
            row.CompleteMediaToggle(SameId(media.ActiveDeviceId, device.Id));
            RefreshRows();
        }
    }

    private void RemoteVolumeButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(SetRemoteVolumeAsync);

    private async Task SetRemoteVolumeAsync()
    {
        logger.Info("App.RemoteVolumeButton.Clicked", new Dictionary<string, object?>
        {
            ["deviceId"] = selectedDeviceId,
            ["level"] = RemoteVolumeSlider.Value,
        });
        if (selectedDeviceId is null || !devices.TryGetValue(selectedDeviceId, out var device))
        {
            return;
        }
        if (remoteVolumeStatus?.CanControl != true)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Message = "O Windows não expôs um controlador oficial de volume remoto para este smartphone.";
            return;
        }
        var epoch = selectionEpoch;

        RemoteVolumeButton.IsEnabled = false;
        try
        {
            var status = await remoteVolumeService.SetVolumeAsync(device, (float)RemoteVolumeSlider.Value, lifetime.Token);
            if (!IsCurrentSelection(device.Id, epoch))
            {
                return;
            }
            RenderRemoteVolumeStatus(status);
            StatusInfoBar.Severity = status.CanControl ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            StatusInfoBar.Message = status.Message ?? $"Volume remoto: {status.Availability}.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.RemoteVolumeButton.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
            });
            if (!IsCurrentSelection(device.Id, epoch))
            {
                return;
            }
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = "Falha ao alterar o volume remoto; consulte Logs.";
        }
        finally
        {
            RemoteVolumeButton.IsEnabled = remoteVolumeStatus?.CanControl == true && !disposed;
        }
    }
}
