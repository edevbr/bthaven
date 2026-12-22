using BTHaven.Core.Devices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

public sealed partial class MainPage
{
    private bool isReconcilingSelection;
    private long selectionEpoch;
    private string? preferredDeviceId;

    private void RefreshRows()
    {
        var visible = GetVisibleDevices();
        ReconcileRowsAndSelection(visible);
        SynchronizeHub();
    }

    private IReadOnlyList<BluetoothDeviceModel> GetVisibleDevices()
    {
        var filter = GetSelectedFilter();
        // Uma unica materializacao: a busca local (nome, apelido, id, endereco e container) e a
        // ordenacao determinista com fixados primeiro acontecem na mesma passagem; identidade e
        // correlacao seguem no id real.
        return BluetoothDeviceSearch.Order(
            devices.Values
                .Where(device => BluetoothDeviceFilterMatcher.Matches(device, filter))
                .Where(device => BluetoothDeviceSearch.Matches(device, PreferenceFor(device.Id), searchQuery)),
            devicePreferences);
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
                row = new DeviceRowViewModel(device, preference: PreferenceFor(device.Id));
            }

            row.Update(
                device,
                batteryTelemetry.TryGet(device.Id, out var telemetry) ? telemetry : null,
                SameId(media.ActiveDeviceId, device.Id),
                PreferenceFor(device.Id));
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
        a2dpMatchCount = -1;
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
        CancelCapabilityRequery();
        if (deviceId is null || !devices.TryGetValue(deviceId, out var device))
        {
            ClearSelection();
            RefreshActivitySurface();
            return;
        }

        selectedInspection = null;
        ResetSelectedCapabilities();
        // A selecao mudou: o resultado explicito do HFP era do dispositivo anterior.
        ClearHfpOutcome();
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
        RestoreReconnectPreference(device);
        RefreshBatteryTelemetryForSelection(device, selectionEpoch);
        RefreshActivitySurface();
        RefreshActivitySnapshot();
        _ = RefreshSelectedDeviceCapabilitiesAsync(device.Id, selectionEpoch);
    }

    // Windows brings the profiles of a phone up one by one, each as its own update. The requery
    // waits for the burst to end, so it does not compete with the audio that is being opened.
    private static readonly TimeSpan CapabilityRequeryDelay = TimeSpan.FromSeconds(1.5);
    private DispatcherQueueTimer? capabilityRequeryTimer;
    private bool capabilityRequeryIsFull;

    /// <summary>
    /// The selected device changed in a way that matters to its capabilities. When only the link
    /// moved, the phone transport and the remote volume stay on screen and just A2DP is asked again.
    /// </summary>
    private void OnSelectedCapabilitiesChanged(BluetoothDeviceModel previous, BluetoothDeviceModel current)
    {
        if (DeviceCapabilityProvenance.IsSameExceptConnection(previous, current))
        {
            if (selectedA2dpDeviceId is not null)
            {
                RenderMediaAudioButtonState(current, allowRediscovery: true);
            }
        }
        else
        {
            capabilityRequeryIsFull = true;
            selectionEpoch++;
            selectedInspection = null;
            ResetSelectedCapabilities();
            // A proveniencia de capacidade mudou: o resultado explicito do HFP nao descreve
            // mais o dispositivo atual.
            ClearHfpOutcome();
        }

        capabilityRequeryTimer ??= CreateCapabilityRequeryTimer();
        capabilityRequeryTimer.Stop();
        capabilityRequeryTimer.Start();
    }

    private DispatcherQueueTimer CreateCapabilityRequeryTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = CapabilityRequeryDelay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            var mediaOnly = !capabilityRequeryIsFull;
            capabilityRequeryIsFull = false;
            if (!disposed && selectedDeviceId is not null)
            {
                _ = RefreshSelectedDeviceCapabilitiesAsync(selectedDeviceId, selectionEpoch, mediaOnly);
            }
        };
        return timer;
    }

    private void CancelCapabilityRequery()
    {
        capabilityRequeryTimer?.Stop();
        capabilityRequeryIsFull = false;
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
