using BTHaven.Core.Devices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;

namespace BTHaven_App;

public sealed partial class MainPage
{
    private const string PreferredDeviceIdSettingKey = "PreferredBluetoothDeviceId";
    private bool isReconcilingSelection;
    private long selectionEpoch;
    private string? preferredDeviceId;

    private static string? LoadPreferredDeviceId() =>
        ApplicationData.Current.LocalSettings.Values[PreferredDeviceIdSettingKey] as string;

    private static void SavePreferredDeviceId(string deviceId) =>
        ApplicationData.Current.LocalSettings.Values[PreferredDeviceIdSettingKey] = deviceId;

    private void RefreshRows()
    {
        var visible = GetVisibleDevices();
        ReconcileRowsAndSelection(visible);

        logger.Debug("App.Rows.Refreshed", new Dictionary<string, object?>
        {
            ["filter"] = GetSelectedFilter().ToString(),
            ["visibleCount"] = visible.Length,
            ["knownCount"] = devices.Count,
        });
    }

    private BluetoothDeviceModel[] GetVisibleDevices()
    {
        var filter = GetSelectedFilter();
        return devices.Values
            .Where(device => BluetoothDeviceFilterMatcher.Matches(device, filter))
            .OrderByDescending(device => device.IsConnected)
            .ThenBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ReconcileRowsAndSelection(IReadOnlyList<BluetoothDeviceModel> visible)
    {
        var nextId = BluetoothDeviceSelectionPolicy.Resolve(visible, selectedDeviceId, preferredDeviceId);
        var selectionChanged = !SameId(selectedDeviceId, nextId);
        isReconcilingSelection = true;
        try
        {
            SynchronizeRows(visible);
            var target = Rows.FirstOrDefault(row => SameId(row.Id, nextId));
            if (!ReferenceEquals(DeviceList.SelectedItem, target))
            {
                DeviceList.SelectedItem = target;
            }
        }
        finally
        {
            isReconcilingSelection = false;
        }

        if (selectionChanged)
        {
            SetSelectedDevice(nextId);
        }

        AssertSelectionInvariant();

        // As linhas sao atualizadas no lugar; rolar so quando a selecao mudou de fato
        // (inclui a primeira exibicao), para um evento de telemetria/watcher nao
        // arrastar a lista que o usuario esta lendo.
        if (selectionChanged && DeviceList.SelectedItem is not null)
        {
            DeviceList.ScrollIntoView(DeviceList.SelectedItem);
        }
    }

    private void SynchronizeRows(IReadOnlyList<BluetoothDeviceModel> visible)
    {
        suppressMediaToggleEvents = true;
        try
        {
            var existing = new Dictionary<string, DeviceRowViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Rows)
            {
                existing[row.Id] = row;
            }

            var ordered = new DeviceRowViewModel[visible.Count];
            for (var index = 0; index < visible.Count; index++)
            {
                var device = visible[index];
                if (!existing.Remove(device.Id, out var row))
                {
                    row = new DeviceRowViewModel(device);
                }

                row.Update(
                    device,
                    batteryTelemetry.TryGet(device.Id, out var telemetry) ? telemetry : null,
                    SameId(media.ActiveDeviceId, device.Id));
                ordered[index] = row;
            }

            var retained = new HashSet<DeviceRowViewModel>(ordered);
            for (var index = Rows.Count - 1; index >= 0; index--)
            {
                if (!retained.Contains(Rows[index]))
                {
                    Rows.RemoveAt(index);
                }
            }

            for (var index = 0; index < ordered.Length; index++)
            {
                var row = ordered[index];
                if (index < Rows.Count && ReferenceEquals(Rows[index], row))
                {
                    continue;
                }

                var currentIndex = Rows.IndexOf(row);
                if (currentIndex < 0)
                {
                    Rows.Insert(index, row);
                }
                else
                {
                    Rows.Move(currentIndex, index);
                }
            }
        }
        finally
        {
            suppressMediaToggleEvents = false;
        }

        DeviceCountText.Text = visible.Count == 1 ? "1 dispositivo" : $"{visible.Count} dispositivos";
        EmptyState.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Zera o estado de capacidade do dispositivo selecionado (alvo A2DP, transporte HFP, o
    // InfoBar do HFP e o volume remoto). Roda sempre que a consulta anterior deixa de valer:
    // troca de seleção, mudança de conexão/endpoints e mudança de proveniência de capacidade
    // (categoria, emparelhamento/presença, bits de mídia/chamadas ou identidade usada pela
    // correlação de alvos), além da reconsulta manual de A2DP. Nada continua acionável
    // enquanto a nova consulta corre - nem depois, se ela falhar.
    private void ResetSelectedCapabilities()
    {
        selectedA2dpDeviceId = null;
        selectedHfpTransportId = null;
        MediaAudioButton.IsEnabled = false;
        MediaAudioButton.Content = "Consultando alvo A2DP...";
        A2dpTargetText.Text = "Alvo A2DP: aguardando consulta";
        HfpEnableButton.IsEnabled = false;
        HfpEnableButton.Content = "Consultando transporte HFP...";
        HfpTransportText.Text = "Transporte HFP: aguardando consulta";
        // O InfoBar tambem pertence ao estado da selecao: sem isso a mensagem do dispositivo
        // anterior ("HFP disponivel para teste") continuaria visivel durante a nova consulta.
        HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
        HfpStatusInfoBar.Title = "HFP aguardando consulta";
        HfpStatusInfoBar.Message = "Consultando o transporte telefônico deste dispositivo; o resultado substitui esta mensagem.";
        RenderRemoteVolumeStatus(null);
    }

    private void SetSelectedDevice(string? deviceId)
    {
        if (SameId(selectedDeviceId, deviceId))
        {
            return;
        }

        selectedDeviceId = deviceId;
        selectionEpoch++;
        if (deviceId is null || !devices.TryGetValue(deviceId, out var device))
        {
            ClearSelection();
            return;
        }

        selectedInspection = null;
        ResetSelectedCapabilities();
        logger.Info("App.Device.Selected", new Dictionary<string, object?>
        {
            ["deviceId"] = device.Id,
            ["name"] = device.Name,
            ["transport"] = device.Transport.ToString(),
            ["connected"] = device.IsConnected,
            ["paired"] = device.IsPaired,
            ["present"] = device.IsPresent,
        });
        RenderSelection(device);
        RefreshBatteryTelemetryForSelection(device, selectionEpoch);
        _ = RefreshSelectedDeviceCapabilitiesAsync(device.Id, selectionEpoch);
    }

    private bool IsCurrentSelection(string deviceId, long epoch) =>
        !disposed && epoch == selectionEpoch
        && SameId(selectedDeviceId, deviceId)
        && devices.ContainsKey(deviceId);

    private static bool SameId(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private void AssertSelectionInvariant()
    {
        System.Diagnostics.Debug.Assert(
            selectedDeviceId is null
                ? DeviceList.SelectedItem is null
                : DeviceList.SelectedItem is DeviceRowViewModel row
                    && SameId(row.Id, selectedDeviceId));
    }
}
