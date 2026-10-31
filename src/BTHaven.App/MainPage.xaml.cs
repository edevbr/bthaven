using System.Collections.ObjectModel;
using BTHaven.Core.Audio;
using BTHaven.Core.Calls;
using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using BTHaven.Core.Diagnostics;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Battery;
using BTHaven.Windows.Bluetooth;
using BTHaven.Windows.Diagnostics;
using BTHaven.Windows.Telephony;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace BTHaven_App;

public sealed partial class MainPage : Page
{
    private readonly BluetoothDeviceManager deviceManager;
    private readonly WindowsBatteryService batteryService;
    private readonly AudioEndpointManager endpointManager;
    private readonly A2dpSinkService a2dpService;
    private readonly A2dpAutoReconnectService autoReconnectService;
    private readonly WindowsRemoteVolumeService remoteVolumeService;
    private readonly BluetoothDeviceInspector deviceInspector;
    private readonly HfpPhoneTransportService hfpService;
    private readonly DiagnosticsExporter diagnosticsExporter;
    private readonly TraceDiagnosticLogger logger;
    private readonly Dictionary<string, BluetoothDeviceModel> devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? signalProbe;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly OperationLifetime operations = new();
    private readonly MediaConnectionCoordinator media;
    // Valor neutro do slider de volume remoto: usado quando nao existe leitura real
    // do dispositivo (mesmo valor inicial declarado em MainPage.xaml).
    private const double NeutralRemoteVolume = 0.5;
    private ContentDialog? activeDialog;
    private string? selectedDeviceId;
    private string? selectedA2dpDeviceId;
    // Quantos alvos A2DP a ultima descoberta casou (-1 = nao consultado): permite recompor a
    // mensagem que embute o nome exibido sem repetir a consulta.
    private int a2dpMatchCount = -1;
    private string? selectedHfpTransportId;
    private BluetoothDeviceInspectionSnapshot? selectedInspection;
    private RemoteVolumeStatus? remoteVolumeStatus;
    private bool loaded;
    private bool ready;
    private bool isCompactLayout;
    private bool disposed;
    // Single-flight da escuta A2DP: um pedido durante uma rodada so marca mais uma, sem empilhar.
    private bool listeningRefreshRunning;
    private bool listeningRefreshPending;
    private static readonly IReadOnlyDictionary<string, string> NoListeningDevices = new Dictionary<string, string>();

    public ObservableCollection<DeviceRowViewModel> Rows { get; } = [];

    public MainPage()
    {
        InitializeComponent();
        InitializeStatusBar();
        DetailSelectorBar.SelectedItem = SummarySelectorItem;
        preferredDeviceId = AppSettings.ReadPreferredDeviceId();

        logger = TraceDiagnosticLogger.Instance;
        setupHealth = new SetupHealthObserver(logger);
        devicePreferences = AppSettings.ReadDevicePreferences();
        batteryHistoryEnabled = AppSettings.ReadBatteryHistoryEnabled();
        deviceManager = new BluetoothDeviceManager(logger);
        batteryService = new WindowsBatteryService(logger);
        batteryTelemetry = new BatteryTelemetryCoordinator(batteryService);
        batteryTelemetry.Changed += BatteryTelemetry_Changed;
        endpointManager = new AudioEndpointManager(logger);
        a2dpService = new A2dpSinkService(logger);
        a2dpService.StateChanged += A2dpService_StateChanged;
        autoReconnectService = new A2dpAutoReconnectService(a2dpService, logger);
        media = new MediaConnectionCoordinator(a2dpService, autoReconnectService, devices);
        hfpService = new HfpPhoneTransportService(logger);
        remoteVolumeService = new WindowsRemoteVolumeService(logger);
        deviceInspector = new BluetoothDeviceInspector(
            logger,
            batteryService,
            a2dpService,
            hfpService,
            remoteVolumeService);
        diagnosticsExporter = new DiagnosticsExporter(deviceManager, endpointManager, logger, deviceInspector);
        logger.Info("App.MainPage.Created", new Dictionary<string, object?>
        {
            ["defaultFilter"] = BluetoothDeviceFilter.All.ToString(),
        });

        DeviceList.ItemsSource = Rows;
        InitializeActivitySurface();
        UpdateFilterVisuals();
        ready = true;
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
    }

    private void MainPage_Loaded(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(LoadAsync);

    // Inicio oculto (StartupTask): a janela nunca e ativada, entao Loaded pode nunca disparar e a
    // carga roda daqui. LoadAsync ja ignora a segunda chamada quando a janela for exibida.
    internal void EnsureStarted() => _ = RunOperationAsync(LoadAsync);

    private async Task LoadAsync()
    {
        logger.Info("App.MainPage.Loaded", new Dictionary<string, object?>
        {
            ["alreadyLoaded"] = loaded,
        });
        if (loaded)
        {
            return;
        }

        loaded = true;
        await RefreshAsync();
        _ = RunOperationAsync(LoadActivityHistoryAsync);
        _ = RunOperationAsync(() => ConsumeDeviceChangesAsync(lifetime.Token));
        logger.Info("App.DeviceWatch.Started");
    }

    private async void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        // Unloaded e evento da arvore visual (Hide()/minimizar nao o disparam); o
        // teardown definitivo mora em ShutdownAsync, chamado por ExitApplication antes
        // de Close(). Este e apenas o fallback de fechamento real.
        if (MainWindow.IsShuttingDown)
        {
            try { await ShutdownAsync(); }
            catch (Exception exception) { logger.Error("App.Shutdown.Failed", exception); }
        }
    }

    public Task ShutdownAsync() => operations.ShutdownAsync(
        () =>
        {
            disposed = true;
            selectionEpoch++;
            a2dpService.StateChanged -= A2dpService_StateChanged;
            batteryTelemetry.Changed -= BatteryTelemetry_Changed;
            logger.EntryPublished -= OnLogEntryPublished;
            statusDismissTimer?.Stop();
            // Dialogs otherwise keep tracked operations alive until user input.
            try { activeDialog?.Hide(); }
            finally { lifetime.Cancel(); }
        },
        () => autoReconnectService.DisposeAsync(),
        () => a2dpService.DisposeAsync(),
        () => hfpService.DisposeAsync(),
        () => deviceManager.DisposeAsync(),
        () => batteryService.DisposeAsync(),
        () =>
        {
            lifetime.Dispose();
            refreshGate.Dispose();
            media.Dispose();
            LogSessionSummary();
            logger.Info("App.MainPage.Disposed");
            return ValueTask.CompletedTask;
        });

    private Task RunOperationAsync(Func<Task> operation) =>
        operations.RunAsync(async () =>
        {
            try { await operation(); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception exception) { logger.Error("App.Operation.Failed", exception); }
        });

    private Task RefreshAsync() => RunOperationAsync(RefreshCoreAsync);

    private async Task RefreshCoreAsync()
    {
        await refreshGate.WaitAsync(lifetime.Token);
        logger.Info("App.Refresh.Started", new Dictionary<string, object?>
        {
            ["filter"] = GetSelectedFilter().ToString(),
        });
        RefreshButton.IsEnabled = false;
        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.IsOpen = true;
        StatusInfoBar.Message = "Atualizando dispositivos e endpoints de áudio...";

        try
        {
            var currentDevices = await deviceManager.GetDevicesAsync(BluetoothDeviceFilter.All, lifetime.Token);
            var previousSelectedDevice = selectedDeviceId is not null
                && devices.TryGetValue(selectedDeviceId, out var previous)
                    ? previous
                    : null;
            devices.Clear();
            foreach (var device in currentDevices)
            {
                devices[device.Id] = device;
            }
            media.Prune(devices);
            media.ReportArmedConnection();
            var selectedCapabilityChanged = previousSelectedDevice is not null
                && devices.TryGetValue(previousSelectedDevice.Id, out var refreshedSelectedDevice)
                && !DeviceCapabilityProvenance.IsSame(previousSelectedDevice, refreshedSelectedDevice);
            if (selectedCapabilityChanged)
            {
                selectionEpoch++;
                selectedInspection = null;
                ResetSelectedCapabilities();
                // A proveniencia de capacidade mudou: o resultado explicito do HFP nao descreve
                // mais o dispositivo atual.
                ClearHfpOutcome();
            }
            isRefreshingDeviceInventory = true;
            try
            {
                RefreshRows();
            }
            finally
            {
                isRefreshingDeviceInventory = false;
            }
            batteryTelemetry.Prune(devices.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            RefreshVisibleBatteryTelemetry();
            if (previousSelectedDevice is not null
                && selectedDeviceId is not null
                && SameId(previousSelectedDevice.Id, selectedDeviceId)
                && devices.TryGetValue(selectedDeviceId, out var selectedDevice))
            {
                RenderSelection(selectedDevice);
                if (selectedCapabilityChanged)
                {
                    _ = RefreshSelectedDeviceCapabilitiesAsync(selectedDevice.Id, selectionEpoch);
                }
            }

            // Cada direcao e enumerada por si: uma falha de render nao pode manter a lista, a
            // selecao e o padrao anteriores (a acao de midia sugeriria a saida errada) nem
            // esconder a contagem real de capture.
            AudioEndpointModel? defaultRenderEndpoint = null;
            var (renderEndpointList, renderFailure) = await TryGetEndpointsAsync(AudioEndpointDirection.Render);
            renderEndpointFailure = renderFailure;
            if (renderFailure is null)
            {
                OutputEndpointComboBox.ItemsSource = renderEndpointList;
                defaultRenderEndpoint = renderEndpointList.FirstOrDefault(endpoint => endpoint.IsDefault);
                // O ComboBox e a unica fonte do endpoint escolhido; sem padrao ele fica vazio,
                // entao o log nao pode citar um endpoint que nao esta mais selecionado.
                OutputEndpointComboBox.SelectedItem = defaultRenderEndpoint;
                renderEndpoints = renderEndpointList;
            }
            else
            {
                // A direcao que falhou nao conserva cache nem selecao.
                OutputEndpointComboBox.ItemsSource = null;
                OutputEndpointComboBox.SelectedItem = null;
                renderEndpoints = [];
            }

            var (captureEndpointList, captureFailure) = await TryGetEndpointsAsync(AudioEndpointDirection.Capture);
            captureEndpointFailure = captureFailure;
            captureEndpoints = captureFailure is null ? captureEndpointList : [];

            UpdateDefaultRenderEndpointText(defaultRenderEndpoint);
            batteryHistory.Prune(DateTimeOffset.UtcNow);
            batteryAlerts.Prune(devices.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            PruneTimelineReadings(devices.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            RefreshTimelineSurface();
            RefreshActivitySnapshot();
            RefreshBatteryHistorySurface();

            var connectedCount = currentDevices.Count(device => device.IsConnected);
            var pairedCount = currentDevices.Count(device => device.IsPaired);
            var adapterState = currentDevices.Count == 0
                ? "Nenhum dispositivo emparelhado foi retornado pelo Windows."
                : $"{currentDevices.Count} dispositivo(s) observado(s).";
            var audioFailure = renderEndpointFailure ?? captureEndpointFailure;
            StatusInfoBar.Severity = audioFailure is null ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
            StatusInfoBar.Message = audioFailure is null
                ? $"{adapterState} Conectados: {connectedCount}; emparelhados: {pairedCount}. As alterações serão atualizadas em tempo real."
                : $"{adapterState} Uma direção de endpoints de áudio não pôde ser enumerada; o relatório de setup mostra qual.";
            logger.Info("App.Refresh.Completed", new Dictionary<string, object?>
            {
                ["total"] = currentDevices.Count,
                ["connected"] = connectedCount,
                ["paired"] = pairedCount,
                ["renderEndpoints"] = renderEndpoints.Count,
                ["captureEndpoints"] = captureEndpoints.Count,
                ["renderEndpointFailure"] = renderEndpointFailure,
                ["captureEndpointFailure"] = captureEndpointFailure,
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.Refresh.Failed", exception);
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = $"Não foi possível atualizar os dispositivos: {exception.Message}";
        }
        finally
        {
            RefreshButton.IsEnabled = !disposed;
            refreshGate.Release();
        }

        // Os alvos A2DP acompanham o inventario relido: a escuta e reaplicada a cada refresh.
        if (!disposed)
        {
            _ = RunOperationAsync(RefreshListeningAsync);
        }
    }

    private async Task ConsumeDeviceChangesAsync(CancellationToken cancellationToken)
    {
        await new DeviceChangeWatchSupervisor(
            subscribe: token => deviceManager.WatchAsync(token),
            onChange: OnDeviceChange,
            onFailure: OnDeviceWatchFailure).RunAsync(cancellationToken);
        logger.Info(cancellationToken.IsCancellationRequested
            ? "App.DeviceWatch.Cancelled"
            : "App.DeviceWatch.Completed");
    }

    private void OnDeviceChange(BluetoothDeviceChange change)
    {
        logger.Debug("App.DeviceWatch.ChangeReceived", new Dictionary<string, object?>
        {
            ["kind"] = change.Kind.ToString(),
            ["deviceId"] = change.DeviceId,
            ["hasDevice"] = change.Device is not null,
        });
        if (!DispatcherQueue.TryEnqueue(() => ApplyDeviceChange(change)))
        {
            logger.Warning("App.DeviceChange.NotApplied", new Dictionary<string, object?>
            {
                ["deviceId"] = change.DeviceId,
                ["reason"] = "DispatcherQueue was unavailable",
            });
        }
    }

    // Roda na thread do watcher: o supervisor sobrevive a falha, entao aqui so ficam o registro e
    // o pedido de reconciliacao. O snapshot completo e necessario porque o que o watcher nao
    // publicou enquanto estava fora do ar (principalmente remocoes) nunca chega como evento.
    private void OnDeviceWatchFailure(Exception exception, int attempt)
    {
        logger.Error("App.DeviceWatch.Failed", exception, new Dictionary<string, object?>
        {
            ["attempt"] = attempt,
        });
        if (DispatcherQueue.TryEnqueue(() => _ = RunOperationAsync(() => RecoverDeviceWatchAsync(exception))))
        {
            return;
        }

        logger.Warning("App.DeviceWatch.RecoveryNotApplied");
    }

    // Roda no dispatcher: relê o inventario inteiro e so depois anuncia a reatentativa, para a
    // mensagem nao ser substituida pelo texto do refresh.
    private async Task RecoverDeviceWatchAsync(Exception exception)
    {
        if (disposed)
        {
            return;
        }

        await RefreshAsync();
        if (disposed)
        {
            return;
        }

        StatusInfoBar.Severity = InfoBarSeverity.Warning;
        StatusInfoBar.Message = $"O watcher de dispositivos foi interrompido ({exception.Message}); a lista foi relida e a leitura ao vivo será religada.";
    }

    private void ApplyDeviceChange(BluetoothDeviceChange change)
    {
        if (disposed) return;
        logger.Info("App.DeviceChange.Applying", new Dictionary<string, object?>
        {
            ["kind"] = change.Kind.ToString(),
            ["deviceId"] = change.DeviceId,
            ["name"] = change.Device?.Name,
            ["connected"] = change.Device?.IsConnected,
            ["paired"] = change.Device?.IsPaired,
            ["present"] = change.Device?.IsPresent,
        });

        var selectedDeviceUpdated = false;
        var selectedCapabilityChanged = false;
        var connectionChanged = false;
        var refreshChangedDeviceTelemetry = false;
        var replaceInFlightTelemetry = false;
        // Adicao, remocao ou mudanca de emparelhamento alteram os alvos A2DP escutados.
        var listeningChanged = change.Kind != BluetoothDeviceChangeKind.Updated;
        if (change.Kind == BluetoothDeviceChangeKind.Removed)
        {
            var selectedTargetMapsRemovedDevice = selectedA2dpDeviceId is not null
                && media.MapsTo(selectedA2dpDeviceId, change.DeviceId);
            var selectedTargetIsRemovedEndpoint = selectedA2dpDeviceId is not null
                && !string.IsNullOrWhiteSpace(change.EndpointId)
                && SameId(selectedA2dpDeviceId, change.EndpointId);

            devices.Remove(change.DeviceId);
            media.RemoveDevice(change.DeviceId);
            if (selectedTargetMapsRemovedDevice || selectedTargetIsRemovedEndpoint)
            {
                selectedA2dpDeviceId = null;
                A2dpTargetText.Text = "Alvo A2DP removido; aguardando nova consulta";
                // O alvo deixou de existir: a linha reconsulta em vez de ficar desabilitada.
                BluetoothDeviceModel? remainingSelection = selectedDeviceId is not null
                    && devices.TryGetValue(selectedDeviceId, out var selected)
                        ? selected
                        : null;
                RenderMediaAudioButtonState(remainingSelection, allowRediscovery: true);
            }
        }
        else if (change.Device is not null)
        {
            devices.TryGetValue(change.DeviceId, out var previousDevice);
            devices[change.DeviceId] = change.Device;
            media.ReportArmedConnection();
            var connectionProvenanceChanged = previousDevice is not null
                && !DeviceCapabilityProvenance.IsSameConnection(previousDevice, change.Device);
            var capabilityProvenanceChanged = previousDevice is not null
                && !DeviceCapabilityProvenance.IsSame(previousDevice, change.Device);
            replaceInFlightTelemetry = connectionProvenanceChanged;
            refreshChangedDeviceTelemetry = previousDevice is null || connectionProvenanceChanged;
            connectionChanged = previousDevice is null
                || previousDevice.IsConnected != change.Device.IsConnected
                || previousDevice.IsPresent != change.Device.IsPresent
                || previousDevice.IsPaired != change.Device.IsPaired;
            listeningChanged |= previousDevice is null || previousDevice.IsPaired != change.Device.IsPaired;
            selectedDeviceUpdated = SameId(selectedDeviceId, change.DeviceId);
            selectedCapabilityChanged = selectedDeviceUpdated && capabilityProvenanceChanged;
            if (connectionProvenanceChanged)
            {
                batteryTelemetry.Invalidate(change.Device.Id);
            }
            if (selectedCapabilityChanged)
            {
                selectionEpoch++;
                selectedInspection = null;
                ResetSelectedCapabilities();
                // A proveniencia de capacidade mudou: o resultado explicito do HFP nao descreve
                // mais o dispositivo atual.
                ClearHfpOutcome();
            }

            if (selectedDeviceUpdated)
            {
                var selectedTargetIsUpdatedEndpoint = selectedA2dpDeviceId is not null
                    && !string.IsNullOrWhiteSpace(change.EndpointId)
                    && SameId(selectedA2dpDeviceId, change.EndpointId);
                var selectedTargetMappingsChangedDevice = selectedA2dpDeviceId is not null
                    && media.MapsToDifferentDevice(selectedA2dpDeviceId, change.DeviceId);
                if (selectedTargetIsUpdatedEndpoint || selectedTargetMappingsChangedDevice)
                {
                    selectedA2dpDeviceId = null;
                    A2dpTargetText.Text = "Alvo A2DP: aguardando nova consulta";
                    RenderMediaAudioButtonState(change.Device, allowRediscovery: true);
                }
                if (change.Device.Category != BluetoothDeviceCategory.Smartphone)
                {
                    selectedHfpTransportId = null;
                    HfpEnableButton.IsEnabled = false;
                    HfpEnableButton.Content = "HFP disponível apenas para smartphones";
                    HfpTransportText.Text = "Transporte HFP: não aplicável a esta categoria";
                }
            }
        }

        // A linha do tempo registra a transicao observada: Added/Removed sempre, Updated so
        // quando o estado de conexao/presenca/emparelhamento mudou (RSSI nao e transicao).
        if (change.Kind != BluetoothDeviceChangeKind.Updated || connectionChanged)
        {
            RecordTimeline(SessionTimelineKind.Device, change.DeviceId, DescribeDeviceChange(change));
        }

        RefreshRows();
        if (selectedDeviceUpdated
            && selectedDeviceId is not null
            && SameId(selectedDeviceId, change.DeviceId)
            && devices.TryGetValue(selectedDeviceId, out var selectedDevice))
        {
            RenderSelection(selectedDevice);
            if (selectedCapabilityChanged)
            {
                _ = RefreshSelectedDeviceCapabilitiesAsync(selectedDevice.Id, selectionEpoch);
            }
        }
        if (change.Kind == BluetoothDeviceChangeKind.Removed)
        {
            batteryTelemetry.Prune(devices.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        else if (refreshChangedDeviceTelemetry && change.Device is not null)
        {
            RefreshBatteryTelemetryForDevice(change.Device, replaceInFlightTelemetry);
        }
        if (listeningChanged)
        {
            _ = RunOperationAsync(RefreshListeningAsync);
        }
    }

    private void A2dpService_StateChanged(MediaAudioSinkState state)
    {
        var targetId = a2dpService.DeviceId;
        TrackFirstSignal(state, targetId);
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (!disposed && media.ApplyState(state, targetId, devices))
                {
                    RecordTimeline(SessionTimelineKind.MediaAudio, media.ActiveDeviceId ?? selectedDeviceId, $"Sink A2DP: {state}");
                    RefreshRows();
                }
            }))
        {
            logger.Warning("App.A2DP.StateChange.NotApplied");
        }
    }

    // Mede o silencio entre Opened e o primeiro som (so log); qualquer outro estado cancela a medicao.
    private void TrackFirstSignal(MediaAudioSinkState state, string? targetId)
    {
        var next = state == MediaAudioSinkState.Opened && !disposed ? new CancellationTokenSource() : null;
        Interlocked.Exchange(ref signalProbe, next)?.Cancel();
        if (next is not null)
        {
            _ = AudioSignalProbe.RunAsync(logger, targetId, next.Token);
        }
    }

    // Mantem o receptor A2DP pronto para conexoes iniciadas pelo celular: cada alvo emparelhado fica
    // escutando, e o mapa alvo -> dispositivo deixa o coordenador reconhecer quem abriu a conexao.
    private async Task RefreshListeningAsync()
    {
        if (listeningRefreshRunning)
        {
            listeningRefreshPending = true;
            return;
        }

        listeningRefreshRunning = true;
        try
        {
            do
            {
                listeningRefreshPending = false;
                await ApplyListeningAsync();
            }
            while (listeningRefreshPending && !disposed);
        }
        finally
        {
            listeningRefreshRunning = false;
        }
    }

    private async Task ApplyListeningAsync()
    {
        var enabled = AppSettings.ReadAllowIncomingConnections();
        try
        {
            if (!enabled)
            {
                await media.SetListeningAsync([], NoListeningDevices, lifetime.Token);
                LogListeningApplied(enabled, targets: 0, mapped: 0);
                return;
            }

            var targets = await a2dpService.GetAvailableDevicesAsync(lifetime.Token);
            NoteA2dpDiscovery(targets.Count);
            var targetDevices = MapListeningTargets(targets);
            await media.SetListeningAsync(targets.Select(target => target.Id).ToArray(), targetDevices, lifetime.Token);
            LogListeningApplied(enabled, targets.Count, targetDevices.Count);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            NoteA2dpFailure(exception);
            logger.Error("App.A2DP.Listening.Failed", exception, new Dictionary<string, object?>
            {
                ["enabled"] = enabled,
            });
        }
    }

    // So um par unico dispositivo <-> alvo e mapeado: um alvo casado por varios dispositivos continua
    // escutado, mas sem dono, e o coordenador nao o atribui a ninguem.
    private Dictionary<string, string> MapListeningTargets(IReadOnlyList<RemoteAudioDeviceInfo> targets)
    {
        var matchesByDevice = devices.Values
            .Select(device => (device.Id, Targets: BluetoothDeviceCorrelation.FindMatches(device, targets)))
            .ToArray();
        var devicesPerTarget = matchesByDevice
            .SelectMany(entry => entry.Targets)
            .GroupBy(target => target.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var targetDevices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (deviceId, matches) in matchesByDevice)
        {
            if (matches.Length == 1 && devicesPerTarget[matches[0].Id] == 1)
            {
                targetDevices[matches[0].Id] = deviceId;
            }
        }
        return targetDevices;
    }

    private void LogListeningApplied(bool enabled, int targets, int mapped) =>
        logger.Info("App.A2DP.Listening.Applied", new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["targets"] = targets,
            ["mapped"] = mapped,
        });


    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (disposed || isReconcilingSelection)
        {
            return;
        }

        if (DeviceList.SelectedItem is not DeviceRowViewModel row
            || !devices.TryGetValue(row.Id, out var device))
        {
            RefreshRows();
            return;
        }

        preferredDeviceId = device.Id;
        AppSettings.WritePreferredDeviceId(device.Id);
        SetSelectedDevice(device.Id);
        ShowCompactDeviceDetails(moveFocus: true);
    }


    private Task RefreshSelectedDeviceCapabilitiesAsync(string deviceId, long epoch) =>
        RunOperationAsync(() => RefreshSelectedDeviceCapabilitiesCoreAsync(deviceId, epoch));

    private async Task RefreshSelectedDeviceCapabilitiesCoreAsync(string deviceId, long epoch)
    {
        // A etapa fica fora do try: o catch precisa saber qual superficie falhou para preservar o
        // que ja foi confirmado antes dela.
        var stage = CapabilityStage.A2dp;
        try
        {
            if (!IsCurrentSelection(deviceId, epoch)
                || !devices.TryGetValue(deviceId, out var device))
            {
                return;
            }

            logger.Info("App.DeviceCapabilities.Started", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["name"] = device.Name,
            });

            var audioTargets = await a2dpService.GetAvailableDevicesAsync(lifetime.Token);
            if (!IsCurrentSelection(deviceId, epoch)
                || !devices.TryGetValue(deviceId, out device))
            {
                return;
            }

            var matchingTargets = BluetoothDeviceCorrelation.FindMatches(device, audioTargets);
            if (matchingTargets.Length == 1)
            {
                media.ObserveTarget(matchingTargets[0].Id, device.Id);
            }
            selectedA2dpDeviceId = matchingTargets.Length == 1 ? matchingTargets[0].Id : null;
            NoteA2dpDiscovery(audioTargets.Count);
            ArmPersistedReconnect(device, selectedA2dpDeviceId);
            a2dpMatchCount = matchingTargets.Length;
            RenderA2dpTargetText(device);
            RenderMediaAudioButtonState(device, allowRediscovery: false);

            IReadOnlyList<PhoneLineTransportModel> hfpTargets = [];
            var matchingHfpTargets = Array.Empty<PhoneLineTransportModel>();
            if (device.Category == BluetoothDeviceCategory.Smartphone)
            {
                stage = CapabilityStage.Hfp;
                hfpTargets = await hfpService.GetAvailableDevicesAsync(lifetime.Token);
                if (!IsCurrentSelection(deviceId, epoch)
                    || !devices.TryGetValue(deviceId, out device))
                {
                    return;
                }
            }

            if (device.Category == BluetoothDeviceCategory.Smartphone)
            {
                // Uma enumeracao HFP bem-sucedida limpa a falha anterior: o relatorio nao pode
                // manter uma falha antiga como se fosse o estado atual.
                hfpEnumerationFailure = null;
                matchingHfpTargets = BluetoothDeviceCorrelation.FindMatches(device, hfpTargets);
                selectedHfpTransportId = matchingHfpTargets.Length == 1 ? matchingHfpTargets[0].Id : null;
                HfpEnableButton.IsEnabled = true;
                HfpEnableButton.Content = selectedHfpTransportId is null
                    ? "Reconsultar transporte HFP"
                    : "Verificar chamadas";
                HfpTransportText.Text = matchingHfpTargets.Length switch
                {
                    1 => $"Transporte HFP confirmado: {matchingHfpTargets[0].AudioRoutingStatus}",
                    > 1 => $"Transportes HFP ambíguos: {matchingHfpTargets.Length}; ação não iniciada.",
                    _ => "Nenhum PhoneLineTransportDevice correspondeu a este dispositivo.",
                };
                HfpStatusInfoBar.Severity = selectedHfpTransportId is null
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Informational;
                HfpStatusInfoBar.Title = selectedHfpTransportId is null
                    ? "HFP não exposto para este smartphone"
                    : "HFP disponível para teste";
                HfpStatusInfoBar.Message = selectedHfpTransportId is null
                    ? "Clique em Reconsultar transporte HFP para executar a descoberta real."
                    : "Clique em Verificar chamadas para pedir a permissão documentada ao Windows.";
            }
            else
            {
                // HFP nao se aplica a esta categoria: nao ha falha a carregar do dispositivo anterior.
                hfpEnumerationFailure = null;
                selectedHfpTransportId = null;
                HfpEnableButton.IsEnabled = false;
                HfpEnableButton.Content = "HFP disponível apenas para smartphones";
                HfpTransportText.Text = "Transporte HFP: não aplicável a esta categoria";
                HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
                HfpStatusInfoBar.Title = "HFP não aplicável";
                HfpStatusInfoBar.Message = "A ativação HFP só é suportada para dispositivos classificados como smartphone.";
            }

            if (!devices.TryGetValue(deviceId, out device))
            {
                return;
            }
            stage = CapabilityStage.RemoteVolume;
            var remoteVolume = await remoteVolumeService.GetStatusAsync(device, lifetime.Token);
            if (!IsCurrentSelection(deviceId, epoch))
            {
                return;
            }
            RenderRemoteVolumeStatus(remoteVolume);
            logger.Info("App.DeviceCapabilities.Completed", new Dictionary<string, object?>
            {
                ["deviceId"] = deviceId,
                ["a2dpCandidates"] = audioTargets.Count,
                ["a2dpMatches"] = matchingTargets.Length,
                // Nome bruto do alvo apenas no log local: a UI usa o nome exibido do dispositivo.
                ["a2dpTargetName"] = matchingTargets.Length == 1 ? matchingTargets[0].Name : null,
                ["hfpCandidates"] = hfpTargets.Count,
                ["hfpMatches"] = matchingHfpTargets.Length,
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            devices.TryGetValue(deviceId, out var device);
            logger.Error("App.DeviceCapabilities.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = deviceId,
                ["name"] = device?.Name,
            });
            if (!IsCurrentSelection(deviceId, epoch))
            {
                return;
            }

            // A falha e tratada por etapa: o que ja foi confirmado antes dela continua valendo e
            // so a superficie da etapa que falhou volta a ser uma reconsulta explicita. Uma falha
            // de HFP ou de volume remoto nao pode desabilitar um alvo A2DP ja confirmado.
            var hfpApplicable = device?.Category == BluetoothDeviceCategory.Smartphone;
            remoteVolumeStatus = null;
            RemoteVolumeSlider.IsEnabled = false;
            RemoteVolumeButton.IsEnabled = false;
            switch (stage)
            {
                case CapabilityStage.A2dp:
                    NoteA2dpFailure(exception);
                    selectedA2dpDeviceId = null;
                    a2dpMatchCount = -1;
                    RenderA2dpTargetText(device);
                    RenderMediaAudioButtonState(device, allowRediscovery: true);
                    // O pipeline parou antes do HFP e do volume remoto: nenhum dos dois foi avaliado.
                    selectedHfpTransportId = null;
                    HfpTransportText.Text = "Transporte HFP: não avaliado nesta consulta";
                    HfpEnableButton.Content = hfpApplicable
                        ? "Reconsultar transporte HFP"
                        : "HFP disponível apenas para smartphones";
                    HfpEnableButton.IsEnabled = hfpApplicable && !disposed;
                    HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
                    HfpStatusInfoBar.Title = hfpApplicable ? "HFP não avaliado" : "HFP não aplicável";
                    HfpStatusInfoBar.Message = hfpApplicable
                        ? "A consulta de alvos A2DP falhou antes da etapa HFP; repita a consulta para avaliar o transporte."
                        : "A ativação HFP só é suportada para dispositivos classificados como smartphone.";
                    RemoteVolumeInfoBar.Severity = InfoBarSeverity.Informational;
                    RemoteVolumeInfoBar.Title = "Volume remoto não avaliado";
                    RemoteVolumeInfoBar.Message = "A consulta falhou antes da etapa de volume remoto; repita a consulta.";
                    RemoteVolumeStatusText.Text = "Volume remoto: não avaliado nesta consulta";
                    break;

                case CapabilityStage.Hfp:
                    NoteHfpFailure(exception);
                    // O alvo A2DP confirmado antes da falha continua valido e acionavel.
                    selectedHfpTransportId = null;
                    HfpTransportText.Text = "Falha na consulta do transporte HFP; consulte Logs.";
                    HfpEnableButton.Content = hfpApplicable
                        ? "Reconsultar transporte HFP"
                        : "HFP disponível apenas para smartphones";
                    HfpEnableButton.IsEnabled = hfpApplicable && !disposed;
                    HfpStatusInfoBar.Severity = hfpApplicable ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
                    HfpStatusInfoBar.Title = hfpApplicable ? "Falha ao consultar o HFP" : "HFP não aplicável";
                    HfpStatusInfoBar.Message = hfpApplicable
                        ? "O alvo A2DP confirmado continua válido; o transporte HFP não foi atualizado."
                        : "A ativação HFP só é suportada para dispositivos classificados como smartphone.";
                    RemoteVolumeInfoBar.Severity = InfoBarSeverity.Informational;
                    RemoteVolumeInfoBar.Title = "Volume remoto não avaliado";
                    RemoteVolumeInfoBar.Message = "A consulta falhou antes da etapa de volume remoto; repita a consulta.";
                    RemoteVolumeStatusText.Text = "Volume remoto: não avaliado nesta consulta";
                    break;

                default:
                    // Volume remoto: A2DP e HFP ja foram confirmados nesta consulta e nao mudam.
                    RemoteVolumeInfoBar.Severity = InfoBarSeverity.Error;
                    RemoteVolumeInfoBar.Title = "Falha no volume remoto";
                    RemoteVolumeInfoBar.Message = "Não foi possível consultar o volume remoto deste dispositivo; consulte Logs.";
                    RemoteVolumeStatusText.Text = "Volume remoto: não confirmado; consulte Logs.";
                    break;
            }
        }
    }

    /// <summary>
    /// Compõe a linha do alvo A2DP a partir do estado cacheado, para o texto que embute o nome
    /// exibido poder acompanhar um apelido novo sem repetir a descoberta.
    /// </summary>
    private void RenderA2dpTargetText(BluetoothDeviceModel? device)
    {
        var displayName = device is null ? null : PreferenceFor(device.Id).DisplayName(device.Name);
        A2dpTargetText.Text = a2dpFailure is not null
            ? "Falha na consulta de alvos A2DP; consulte Logs."
            : a2dpMatchCount switch
            {
                1 => $"Alvo A2DP confirmado para {displayName}.",
                > 1 => $"Alvos A2DP ambíguos: {a2dpMatchCount}; conexão não iniciada.",
                0 => $"Alvo A2DP não exposto para {displayName}.",
                _ => "Alvo A2DP: aguardando consulta",
            };
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) =>
        _ = RefreshAsync();

    private void DiagnosticsButton_Click(object sender, RoutedEventArgs e) =>
        _ = ShowDiagnosticsAsync();

    private void LogsButton_Click(object sender, RoutedEventArgs e) =>
        _ = ShowLogsAsync();

    private async Task<(IReadOnlyList<BluetoothDeviceModel> Devices, string? Failure)> TryGetDevicesAsync()
    {
        try
        {
            return (await deviceManager.GetDevicesAsync(BluetoothDeviceFilter.All, lifetime.Token), null);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("App.Diagnostics.DevicesFailed", exception);
            // Nunca renderizar uma leitura que falhou como zero dispositivos.
            return ([], SetupHealthObserver.DescribeFailure(exception));
        }
    }

    private async Task<(IReadOnlyList<AudioEndpointModel> Endpoints, string? Failure)> TryGetEndpointsAsync(
        AudioEndpointDirection direction)
    {
        try
        {
            return (await endpointManager.GetEndpointsAsync(direction, lifetime.Token), null);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("App.AudioEndpoints.Failed", exception, new Dictionary<string, object?>
            {
                ["direction"] = direction.ToString(),
            });
            return ([], SetupHealthObserver.DescribeFailure(exception));
        }
    }

    public Task ShowDiagnosticsAsync() => RunOperationAsync(ShowDiagnosticsCoreAsync);

    private async Task ShowDiagnosticsCoreAsync()
    {
        DiagnosticsButton.IsEnabled = false;
        logger.Info("App.Diagnostics.Opened");
        try
        {
            // A leitura do inventario e independente: uma falha dela nao pode derrubar as
            // observacoes de adaptador, pacote, audio, A2DP e HFP do relatorio.
            var (currentDevices, deviceFailure) = await TryGetDevicesAsync();
            var (renderEndpointList, renderFailure) = await TryGetEndpointsAsync(AudioEndpointDirection.Render);
            var (captureEndpointList, captureFailure) = await TryGetEndpointsAsync(AudioEndpointDirection.Capture);
            // O relatório de setup só afirma o que foi observado; o HFP continua "não avaliado"
            // até a ação explícita do botão HFP (o relatório nunca chama RequestAccess/RegisterApp).
            var health = await BuildSetupHealthReportAsync(
                lifetime.Token,
                renderEndpointList,
                captureEndpointList,
                renderFailure,
                captureFailure);
            var summary = (deviceFailure is null
                              ? $"Dispositivos observados: {currentDevices.Count}\n"
                              : $"Dispositivos observados: falha na leitura ({deviceFailure}); as demais observações continuam válidas\n") +
                          (renderFailure is null
                              ? $"Endpoints de saída ativos: {renderEndpointList.Count}\n"
                              : $"Endpoints de saída: falha na enumeração ({renderFailure})\n") +
                          (captureFailure is null
                              ? $"Endpoints de entrada ativos: {captureEndpointList.Count}\n"
                              : $"Endpoints de entrada: falha na enumeração ({captureFailure})\n") +
                          $"Logs: {logger.LogDirectory}\n" +
                          "HFP: o botão executa RequestAccessAsync e registra o resultado real\n" +
                          "Privacidade: IDs, nomes e endereços são redigidos no ZIP. Incluídos: o snapshot de diagnóstico da bateria (valor atual, carga e origem), as observações da inspeção e a lista de endpoints. Excluídos: apelidos, favoritos e buscas; o histórico opt-in de bateria, os alertas e a linha do tempo da sessão; buffers e métricas de áudio; números de telefone. O ZIP fica local: não existe envio automático.\n\n" +
                          "Relatório de setup\n" +
                          FormatSetupHealthReport(health) + "\n\n" +
                          "A atividade de sinal não é observável por esta API: endpoint ativo ou padrão não indica atividade nem audibilidade.";
            logger.Info("App.Diagnostics.HealthReport", new Dictionary<string, object?>
            {
                ["lineCount"] = health.Lines.Count,
                ["hasFailure"] = health.HasFailure,
            });
            var dialog = new ContentDialog
            {
                Title = "Diagnósticos",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = summary,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
                PrimaryButtonText = "Exportar ZIP redigido",
                CloseButtonText = "Fechar",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            {
                var path = await diagnosticsExporter.ExportAsync(lifetime.Token);
                StatusInfoBar.Severity = InfoBarSeverity.Success;
                StatusInfoBar.Message = $"Diagnósticos exportados localmente para: {path}";
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.Diagnostics.Failed", exception);
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = $"Falha ao gerar diagnósticos: {exception.Message}";
        }
        finally
        {
            DiagnosticsButton.IsEnabled = !disposed;
            logger.Info("App.Diagnostics.Closed");
        }
    }

    public Task ShowLogsAsync() => RunOperationAsync(ShowLogsCoreAsync);

    private async Task ShowLogsCoreAsync()
    {
        // A leitura percorre arquivos de log (dezenas de MiB no pior caso): sai do dispatcher
        // da UI, que so monta o dialogo depois de receber a janela de linhas pronta. A janela
        // redigida e a padrao e e tambem a que a copia usa.
        var redacted = await Task.Run(
            () => logger.ReadRecent(maxLines: 1000, redactSensitive: true),
            lifetime.Token);
        logger.Info("App.LogViewer.Opened", new Dictionary<string, object?>
        {
            ["maxLines"] = 1000,
            ["returnedLines"] = redacted.Count,
            ["redacted"] = true,
        });

        // A janela compacta (e a escala de texto alta) fica abaixo da antiga largura
        // minima fixa: o painel usa o espaco disponivel menos as margens do ContentDialog
        // e nunca passa da janela (sem minimo que force overflow). Sem XamlRoot medido o
        // dialogo nem abre, entao vale o tamanho confortavel.
        var availableSize = XamlRoot?.Size ?? default;
        var logWidth = availableSize.Width > 0
            ? Math.Min(720, Math.Max(0, availableSize.Width - 96))
            : 720;
        var logHeight = availableSize.Height > 0
            ? Math.Min(420, Math.Max(0, availableSize.Height - 200))
            : 420;
        var logBox = new TextBox
        {
            Text = FormatLogLines(redacted),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Width = logWidth,
            Height = logHeight,
            FontFamily = new FontFamily("Cascadia Mono"),
        };
        var rawToggle = new ToggleSwitch
        {
            Header = "Mostrar identificadores brutos",
            OnContent = "Brutos (não compartilhe)",
            OffContent = "Redigidos (padrão)",
            IsOn = false,
        };
        rawToggle.Toggled += async (_, _) =>
        {
            try
            {
                var lines = rawToggle.IsOn
                    ? await Task.Run(() => logger.ReadRecent(maxLines: 1000, redactSensitive: false), lifetime.Token)
                    : redacted;
                logBox.Text = FormatLogLines(lines);
                logger.Info("App.LogViewer.RedactionChanged", new Dictionary<string, object?>
                {
                    ["redacted"] = !rawToggle.IsOn,
                    ["returnedLines"] = lines.Count,
                });
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                logger.Error("App.LogViewer.RedactionFailed", exception);
            }
        };

        var dialog = new ContentDialog
        {
            Title = $"Logs locais ({redacted.Count} eventos)",
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Os identificadores redigidos são pseudônimos gerados a cada leitura: valem só nesta janela, não são gravados em lugar nenhum e não podem ser revertidos para o dispositivo. Copiar sempre usa a versão redigida, mesmo com os brutos na tela.",
                            TextWrapping = TextWrapping.Wrap,
                            Style = (Style)Resources["CaptionText"],
                        },
                        rawToggle,
                        logBox,
                    },
                },
            },
            PrimaryButtonText = "Copiar redigido",
            CloseButtonText = "Fechar",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            CopyRedactedLogs(redacted);
        }

        logger.Info("App.LogViewer.Closed", new Dictionary<string, object?>
        {
            ["displayedLines"] = redacted.Count,
        });
    }

    private static string FormatLogLines(IReadOnlyList<string> lines) =>
        lines.Count == 0 ? "Nenhum evento gravado ainda." : string.Join(Environment.NewLine, lines);

    // A copia ignora o que esta na tela: o conteudo copiado e sempre a janela redigida lida no
    // inicio, para o botao nunca colocar identificadores brutos na area de transferencia.
    private void CopyRedactedLogs(IReadOnlyList<string> redacted)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(FormatLogLines(redacted));
            Clipboard.SetContent(package);
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Message = "Logs redigidos copiados; os pseudônimos são desta leitura e não são persistidos.";
            logger.Info("App.LogViewer.Copied", new Dictionary<string, object?>
            {
                ["redacted"] = true,
                ["lineCount"] = redacted.Count,
            });
        }
        catch (Exception exception)
        {
            logger.Error("App.LogViewer.CopyFailed", exception);
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Message = "Não foi possível copiar os logs; consulte Logs.";
        }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (activeDialog is not null) return ContentDialogResult.None;
        activeDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { activeDialog = null; }
    }

    private void MediaAudioButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(MediaAudioAsync);

    // O alvo confirmado habilita a ação; sem alvo o botão reinicia a descoberta (o que
    // também vale depois de uma falha de consulta) em vez de virar beco sem saída.
    private void RenderMediaAudioButtonState(BluetoothDeviceModel? device, bool allowRediscovery)
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: selectedA2dpDeviceId is not null,
            supportsMedia: device is not null && DeviceRowViewModel.SupportsMediaToggle(device),
            allowRediscovery: allowRediscovery,
            disposed: disposed);
        MediaAudioButton.Content = state.Kind switch
        {
            MediaAudioActionKind.Activate => "Ativar áudio do smartphone",
            MediaAudioActionKind.Rediscover => "Reconsultar alvo A2DP",
            _ => "Áudio A2DP indisponível para este dispositivo",
        };
        MediaAudioButton.IsEnabled = state.Enabled;
    }

    private async Task MediaAudioAsync()
    {
        logger.Info("App.MediaAudioButton.Clicked", new Dictionary<string, object?>
        {
            ["deviceId"] = selectedDeviceId,
            ["a2dpDeviceId"] = selectedA2dpDeviceId,
            ["outputEndpointId"] = (OutputEndpointComboBox.SelectedItem as AudioEndpointModel)?.Id,
        });
        var requestedDeviceId = selectedDeviceId;
        var epoch = selectionEpoch;
        if (requestedDeviceId is null || !IsCurrentSelection(requestedDeviceId, epoch))
        {
            return;
        }

        var requestedA2dpDeviceId = selectedA2dpDeviceId;
        if (requestedA2dpDeviceId is null)
        {
            // Sem alvo confirmado o botao repete a descoberta; o estado de capacidade anterior
            // (alvo HFP, InfoBar, volume) e descartado antes, para que uma falha nao deixe
            // alvos antigos acionaveis.
            ResetSelectedCapabilities();
            StatusInfoBar.Severity = InfoBarSeverity.Informational;
            StatusInfoBar.Message = "Consultando o alvo A2DP deste dispositivo novamente.";
            _ = RefreshSelectedDeviceCapabilitiesAsync(requestedDeviceId, epoch);
            return;
        }

        MediaAudioButton.IsEnabled = false;
        try
        {
            var connected = await media.ConnectAsync(
                requestedDeviceId, requestedA2dpDeviceId,
                PreferenceFor(requestedDeviceId).AutoReconnect, lifetime.Token,
                () => IsCurrentSelection(requestedDeviceId, epoch));
            if (!IsCurrentSelection(requestedDeviceId, epoch))
            {
                return;
            }
            if (connected)
            {
                RefreshRows();
            }
            var endpoint = OutputEndpointComboBox.SelectedItem as AudioEndpointModel;
            logger.Info("App.MediaAudioButton.Completed", new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["a2dpDeviceId"] = requestedA2dpDeviceId,
                ["connected"] = connected,
                ["state"] = a2dpService.State.ToString(),
                ["outputEndpointId"] = endpoint?.Id,
                ["outputIsDefault"] = endpoint?.IsDefault,
            });
            StatusInfoBar.Severity = connected ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            StatusInfoBar.Message = connected
                ? endpoint?.IsDefault == true
                    ? "A2DP ativo. Reproduza mídia no telefone; o Windows deve entregá-la ao headset padrão."
                    : "A2DP ativo, mas o endpoint escolhido não é o padrão do Windows; altere o padrão para ouvir no headset."
                : "O Windows não abriu a conexão A2DP; consulte Logs para o HRESULT.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.Error("App.MediaAudioActivation.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["a2dpDeviceId"] = requestedA2dpDeviceId,
            });
            if (!IsCurrentSelection(requestedDeviceId, epoch))
            {
                return;
            }
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = "Falha ao ativar o áudio; o HRESULT e a stack trace foram gravados nos Logs.";
        }
        finally
        {
            if (IsCurrentSelection(requestedDeviceId, epoch)
                && devices.TryGetValue(requestedDeviceId, out var currentDevice))
            {
                // Esta ação só chega aqui com um alvo A2DP já confirmado para o
                // dispositivo, então a reconsulta continua disponível.
                RenderMediaAudioButtonState(currentDevice, allowRediscovery: true);
            }
        }
    }

    private void AutoReconnectCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (ready) _ = RunOperationAsync(UpdateAutoReconnectAsync);
    }

    private async Task UpdateAutoReconnectAsync()
    {
        if (!ready)
        {
            return;
        }

        var enabled = AutoReconnectCheckBox.IsChecked == true;
        var deviceId = selectedDeviceId;
        if (deviceId is null)
        {
            return;
        }

        if (enabled == PreferenceFor(deviceId).AutoReconnect)
        {
            // Eco da restauracao da preferencia ao trocar de dispositivo: nao ha clique novo.
            return;
        }

        devicePreferences = devicePreferences.WithAutoReconnect(deviceId, enabled);
        PersistDevicePreferences();
        var device = devices.TryGetValue(deviceId, out var found) ? found : null;
        var arm = enabled && BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device, selectedA2dpDeviceId);
        logger.Info("App.A2DP.AutoReconnectSetting.Changed", new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["armed"] = arm,
            ["deviceId"] = deviceId,
            ["a2dpDeviceId"] = arm ? selectedA2dpDeviceId : null,
        });

        if (enabled && !arm)
        {
            // A escolha fica gravada; armar exige um alvo confirmado pela descoberta atual.
            ReconnectPreferenceText.Text = "Reconexão registrada; ela arma quando a descoberta confirmar um alvo A2DP presente para este dispositivo.";
            return;
        }

        await media.SetReconnectAsync(arm, deviceId, arm ? selectedA2dpDeviceId : null, lifetime.Token);
        ReconnectPreferenceText.Text = enabled
            ? "Reconexão automática armada para o alvo confirmado deste dispositivo."
            : "Reconexão automática desativada (padrão).";
        RecordTimeline(
            SessionTimelineKind.MediaAudio,
            deviceId,
            enabled ? "Reconexão automática ativada pelo usuário" : "Reconexão automática desativada pelo usuário");
    }

    private void HfpEnableButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(EnableHfpAsync);

    private async Task EnableHfpAsync()
    {
        var requestedDeviceId = selectedDeviceId;
        var requestedTransportId = selectedHfpTransportId;
        var epoch = selectionEpoch;
        logger.Info("App.HFP.EnableButton.Clicked", new Dictionary<string, object?>
        {
            ["deviceId"] = requestedDeviceId,
            ["transportDeviceId"] = requestedTransportId,
        });
        HfpEnableButton.IsEnabled = false;
        // A acao cobre duas etapas: a reconsulta de transportes (enumeracao passiva) e o
        // acesso/registro explicito. O catch precisa saber qual delas falhou.
        var activationStarted = false;
        var requeryMatchCount = 0;
        try
        {
            if (requestedDeviceId is null || !devices.TryGetValue(requestedDeviceId, out var device))
            {
                HfpStatusInfoBar.Severity = InfoBarSeverity.Warning;
                HfpStatusInfoBar.Title = "Selecione um smartphone";
                HfpStatusInfoBar.Message = "Nenhum dispositivo foi selecionado para o teste HFP.";
                return;
            }
            if (device.Category != BluetoothDeviceCategory.Smartphone)
            {
                HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
                HfpStatusInfoBar.Title = "HFP não aplicável";
                HfpStatusInfoBar.Message = "A ativação HFP só é suportada para dispositivos classificados como smartphone.";
                logger.Info("App.HFP.Enable.NotApplicable", new Dictionary<string, object?>
                {
                    ["deviceId"] = device.Id,
                    ["category"] = device.Category.ToString(),
                });
                return;
            }

            if (requestedTransportId is null)
            {
                var targets = await hfpService.GetAvailableDevicesAsync(lifetime.Token);
                if (!IsCurrentSelection(device.Id, epoch)
                    || !devices.TryGetValue(device.Id, out device))
                {
                    return;
                }
                if (device.Category != BluetoothDeviceCategory.Smartphone)
                {
                    return;
                }

                // A reconsulta deu certo e ainda pertence a selecao atual: uma falha antiga de
                // enumeracao nao descreve mais o estado. O clear fica depois dos guardas para uma
                // resposta superseded nao apagar a falha da selecao atual.
                hfpEnumerationFailure = null;
                var matches = BluetoothDeviceCorrelation.FindMatches(device, targets);
                requeryMatchCount = matches.Length;
                requestedTransportId = matches.Length == 1 ? matches[0].Id : null;
                selectedHfpTransportId = requestedTransportId;
            }

            if (requestedTransportId is null)
            {
                // Ambiguidade nao e ausencia: a mensagem diz quantos transportes existem e que
                // nenhum alvo foi ativado, em vez de afirmar que o seletor nao retornou nada.
                HfpStatusInfoBar.Severity = InfoBarSeverity.Warning;
                HfpStatusInfoBar.Title = requeryMatchCount > 1
                    ? "Transportes HFP ambíguos"
                    : "HFP não exposto para este dispositivo";
                HfpStatusInfoBar.Message = requeryMatchCount > 1
                    ? $"Foram encontrados {requeryMatchCount} transportes HFP; nenhum alvo foi ativado por ambiguidade."
                    : "O seletor oficial não retornou um transporte compatível; consulte Logs.";
                logger.Info("App.HFP.Enable.NotAvailable", new Dictionary<string, object?>
                {
                    ["deviceId"] = device.Id,
                    ["matchCount"] = requeryMatchCount,
                });
                return;
            }

            HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
            HfpStatusInfoBar.Title = "Solicitando acesso HFP";
            HfpStatusInfoBar.Message = "Solicitando a permissão documentada e tentando registrar o transporte...";
            activationStarted = true;
            var result = await hfpService.ActivateAsync(requestedTransportId, lifetime.Token);
            if (!IsCurrentSelection(device.Id, epoch))
            {
                // Acao superseded (o usuario trocou de dispositivo enquanto ela corria): o
                // resultado nao pode contaminar a avaliacao de HFP da selecao atual.
                return;
            }

            // O relatorio de saude so sai de "nao avaliado" com o resultado desta acao explicita,
            // e esse resultado (mesmo uma negativa) substitui a falha anterior da mesma etapa.
            hfpActivationFailure = null;
            hfpActivationResult = $"{result.Status} (0x{result.HResult:X8})";
            HfpStatusInfoBar.Severity = result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            HfpStatusInfoBar.Title = result.Succeeded ? "HFP ativo" : $"HFP: {result.Status}";
            HfpStatusInfoBar.Message = result.Succeeded
                ? result.Message ?? "Transporte HFP conectado."
                : $"{(result.Message is null ? string.Empty : result.Message + " ")}AccessStatus={result.AccessStatus ?? "unknown"}{(result.HResult is null ? string.Empty : $" HRESULT={result.HResult}")}. Consulte Logs para HRESULT e stack trace.";
            HfpTransportText.Text = $"Transporte HFP: {result.Status}; conectado={result.IsConnected}; registrado={result.IsRegistered}";
            logger.Info("App.HFP.EnableButton.Completed", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["transportDeviceId"] = requestedTransportId,
                ["status"] = result.Status,
                ["succeeded"] = result.Succeeded,
                ["accessStatus"] = result.AccessStatus,
                ["hResult"] = result.HResult,
                ["isRegistered"] = result.IsRegistered,
                ["isConnected"] = result.IsConnected,
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // So a selecao que originou a acao registra a falha no relatorio de saude: uma acao
            // antiga nao pode reescrever o estado de HFP do dispositivo selecionado agora.
            if (requestedDeviceId is not null && IsCurrentSelection(requestedDeviceId, epoch))
            {
                if (activationStarted)
                {
                    // Etapa de acesso/registro: nunca rotulada como falha de enumeracao.
                    hfpActivationFailure = SetupHealthObserver.DescribeFailure(exception);
                }
                else
                {
                    // A falha veio da reconsulta de transportes (enumeracao passiva): cada etapa
                    // tem o proprio campo no relatorio de saude.
                    NoteHfpFailure(exception);
                }
            }

            logger.Error("App.HFP.EnableButton.Failed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = requestedDeviceId,
                ["transportDeviceId"] = requestedTransportId,
            });
            if (requestedDeviceId is null || !IsCurrentSelection(requestedDeviceId, epoch))
            {
                return;
            }
            HfpStatusInfoBar.Severity = InfoBarSeverity.Error;
            HfpStatusInfoBar.Title = activationStarted ? "Falha ao ativar HFP" : "Falha ao consultar o HFP";
            HfpStatusInfoBar.Message = activationStarted
                ? "A ativação falhou; o HRESULT e a stack trace foram gravados nos Logs."
                : "A reconsulta do transporte HFP falhou; o HRESULT e a stack trace foram gravados nos Logs.";
        }
        finally
        {
            HfpEnableButton.IsEnabled = !disposed
                && selectedDeviceId is not null
                && devices.TryGetValue(selectedDeviceId, out var currentDevice)
                && currentDevice.Category == BluetoothDeviceCategory.Smartphone;
        }
    }

    private void LayoutStates_CurrentStateChanged(
        object sender,
        VisualStateChangedEventArgs args)
    {
        isCompactLayout = ReferenceEquals(args.NewState, CompactState);
        // Aceleradores de controles ocultos continuam disparando (comportamento
        // documentado); sem isso, Escape fecharia um ContentDialog e navegaria de
        // volta ao mesmo tempo em compact.
        CompactBackAccelerator.IsEnabled = isCompactLayout;
        if (!isCompactLayout)
        {
            return;
        }

        if (selectedDeviceId is null)
        {
            ShowCompactDeviceList(moveFocus: false);
        }
        else
        {
            ShowCompactDeviceDetails(moveFocus: false);
        }
    }

    private void CompactBackButton_Click(object sender, RoutedEventArgs e) =>
        ShowCompactDeviceList(moveFocus: true);

    private void ShowCompactDeviceList(bool moveFocus)
    {
        if (!isCompactLayout)
        {
            return;
        }

        DevicePane.Visibility = Visibility.Visible;
        SelectedDevicePane.Visibility = Visibility.Collapsed;
        if (moveFocus)
        {
            DeviceList.Focus(FocusState.Programmatic);
        }
    }

    private void ShowCompactDeviceDetails(bool moveFocus)
    {
        if (!isCompactLayout || selectedDeviceId is null)
        {
            return;
        }

        DevicePane.Visibility = Visibility.Collapsed;
        SelectedDevicePane.Visibility = Visibility.Visible;
        if (moveFocus)
        {
            SelectedDeviceHeading.Focus(FocusState.Programmatic);
        }
    }

    private void DetailSelectorBar_SelectionChanged(
        SelectorBar sender,
        SelectorBarSelectionChangedEventArgs args)
    {
        var showAudio = ReferenceEquals(sender.SelectedItem, AudioSelectorItem);
        var showActivity = ReferenceEquals(sender.SelectedItem, ActivitySelectorItem);
        var showDiagnostics = ReferenceEquals(sender.SelectedItem, DiagnosticsSelectorItem);
        SummaryView.Visibility = showAudio || showActivity || showDiagnostics ? Visibility.Collapsed : Visibility.Visible;
        AudioView.Visibility = showAudio ? Visibility.Visible : Visibility.Collapsed;
        ActivityView.Visibility = showActivity ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsView.Visibility = showDiagnostics ? Visibility.Visible : Visibility.Collapsed;
        if (showActivity)
        {
            // A aba reconstroi a janela visivel com o que chegou desde a ultima vez que esteve
            // aberta; o feed em memoria ja recebeu os eventos em segundo plano.
            RefreshActivitySurface();
        }
        if (showDiagnostics)
        {
            // As superficies de sessao so se atualizam enquanto estao visiveis (caminho rapido
            // quando ocultas), entao ativar a aba as atualiza com o que foi registrado nesse meio
            // tempo - sem esperar o proximo evento ou selecao.
            RefreshTimelineSurface();
            RefreshBatteryHistorySurface();
        }
    }

    private void OutputEndpointComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutputEndpointComboBox.SelectedItem is not AudioEndpointModel endpoint)
        {
            return;
        }

        logger.Info("App.AudioEndpoint.Selected", new Dictionary<string, object?>
        {
            ["endpointId"] = endpoint.Id,
            ["name"] = endpoint.Name,
            ["direction"] = endpoint.Direction.ToString(),
            ["isDefault"] = endpoint.IsDefault,
            ["isActive"] = endpoint.IsActive,
            ["format"] = endpoint.Format,
        });
        StatusInfoBar.Severity = endpoint.IsDefault ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        StatusInfoBar.Message = endpoint.IsDefault
            ? $"Endpoint padrão observado: {endpoint.Name}."
            : $"Endpoint selecionado: {endpoint.Name}, mas ele não é o padrão do Windows; A2DP público usa o endpoint padrão.";
    }

    private void RenderSelection(BluetoothDeviceModel device)
    {
        SelectionEmptyState.Visibility = Visibility.Collapsed;
        DeviceDetailContent.Visibility = Visibility.Visible;
        SelectedDeviceStatus.Visibility = Visibility.Visible;
        DetailSelectorBar.Visibility = Visibility.Visible;
        DeviceMoreButton.Visibility = Visibility.Visible;
        // A linha do dispositivo e o DataContext do cabecalho: acao principal e switch de audio
        // so exibem o estado do modelo, o mesmo da lista e do flyout.
        SelectedDevicePane.DataContext = Rows.FirstOrDefault(row => SameId(row.Id, device.Id));
        // O apelido e a exibicao escolhida pelo usuario; a identidade segue no Id real.
        SelectedDeviceName.Text = PreferenceFor(device.Id).DisplayName(device.Name);
        SelectedDeviceSubtitle.Text =
            $"{BluetoothDeviceTextFormatter.FormatCategory(device.Category)} · {BluetoothDeviceTextFormatter.FormatTransport(device.Transport)}";
        var connectedEndpointCount = device.Endpoints.Count(endpoint => endpoint.IsConnected == true);
        ConnectionStateText.Text = device.IsConnected
            ? "Conectado"
            : device.IsPaired && device.IsPresent
                ? "Emparelhado / presente"
                : device.IsPaired
                    ? "Emparelhado / desconectado"
                    : "Desconectado";
        ConnectionDotOn.Visibility = device.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        ConnectionDotOff.Visibility = device.IsConnected ? Visibility.Collapsed : Visibility.Visible;
        TransportText.Text = BluetoothDeviceTextFormatter.FormatTransport(device.Transport);
        // A contagem de endpoints ativos e detalhe tecnico: fica em Avancado, nao no cabecalho.
        ConnectionTransportText.Text =
            BluetoothEndpointSelection.SelectPreferredConnection(device) is { } preferredEndpoint
                ? BluetoothDeviceTextFormatter.FormatTransport(preferredEndpoint.Transport)
                    + (connectedEndpointCount > 1 ? $" · {connectedEndpointCount} endpoints ativos" : string.Empty)
                : "Não exposto pelo Windows";
        // 0 dBm e o valor que o Windows devolve quando nao conhece o sinal; exibi-lo como medida seria um numero inventado.
        RssiText.Text = device.Rssi is int rssi && rssi != 0 ? FormatRssi(rssi) : "Não exposto pelo Windows";
        DeviceObservedText.Text = device.LastUpdated.ToLocalTime().ToString("HH:mm:ss");
        AddressText.Text = device.Address ?? "Não exposto pelo Windows";
        ContainerIdText.Text = device.ContainerId ?? "Não exposto pelo Windows";
        RenderSelectedTelemetry(
            batteryTelemetry.TryGet(device.Id, out var telemetry) ? telemetry : null);
        CapabilitiesText.Text = BluetoothDeviceTextFormatter.FormatCapabilities(device.Capabilities);
        InspectButton.IsEnabled = !disposed;
        RefreshTimelineSurface();
        RefreshBatteryHistorySurface();
        if (selectedInspection is not null && SameId(selectedInspection.DeviceId, device.Id))
        {
            RenderInspection(selectedInspection);
        }
        else
        {
            // Diagnóstico preserva a aba entre trocas de dispositivo; sem isso o
            // relatório do dispositivo anterior continuaria visível sob o novo nome.
            ResetInspectionSurface();
        }
    }

    private void ClearSelection()
    {
        SelectionEmptyState.Visibility = Visibility.Visible;
        DeviceDetailContent.Visibility = Visibility.Collapsed;
        SelectedDeviceStatus.Visibility = Visibility.Collapsed;
        DetailSelectorBar.Visibility = Visibility.Collapsed;
        DeviceMoreButton.Visibility = Visibility.Collapsed;
        // Sem linha selecionada, os bindings do cabecalho (acao principal, switch) ficam vazios.
        SelectedDevicePane.DataContext = null;
        SelectedDeviceName.Text = "Selecione um dispositivo";
        SelectedDeviceSubtitle.Text = "Escolha um dispositivo na lista para ver a bateria, o áudio e os detalhes.";
        ConnectionStateText.Text = "—";
        ConnectionDotOn.Visibility = Visibility.Collapsed;
        ConnectionDotOff.Visibility = Visibility.Collapsed;
        TransportText.Text = "—";
        ConnectionTransportText.Text = "—";
        RssiText.Text = "—";
        DeviceObservedText.Text = "—";
        AddressText.Text = "—";
        ContainerIdText.Text = "—";
        ClearBatteryCard();
        BatteryTelemetryStatusText.Text = "—";
        BatterySourceText.Text = "—";
        BatteryConfidenceText.Text = "—";
        BatteryObservedText.Text = "—";
        CapabilitiesText.Text = "—";
        selectedInspection = null;
        remoteVolumeStatus = null;
        selectedA2dpDeviceId = null;
        a2dpMatchCount = -1;
        selectedHfpTransportId = null;
        ClearHfpOutcome();
        MediaAudioButton.IsEnabled = false;
        MediaAudioButton.Content = "Nenhum alvo A2DP confirmado";
        A2dpTargetText.Text = "Alvo A2DP: aguardando seleção";
        HfpEnableButton.IsEnabled = false;
        HfpEnableButton.Content = "Verificar chamadas";
        HfpTransportText.Text = "Transporte HFP: aguardando seleção";
        // Neutro ate o usuario pedir a verificacao: nada aqui e um problema ainda.
        HfpStatusInfoBar.Severity = InfoBarSeverity.Informational;
        HfpStatusInfoBar.Title = "Chamadas pelo PC: não verificado";
        HfpStatusInfoBar.Message = "Selecione um smartphone e use o botão para ver o resultado real neste PC.";
        InspectButton.IsEnabled = false;
        AutoReconnectCheckBox.IsChecked = false;
        AutoReconnectCheckBox.IsEnabled = false;
        ReconnectPreferenceText.Text = "Selecione um dispositivo para consultar a reconexão automática persistida.";
        ResetInspectionSurface();
        RenderRemoteVolumeStatus(null);
        RefreshTimelineSurface();
        RefreshBatteryHistorySurface();
    }

    private static string DescribeDeviceChange(BluetoothDeviceChange change) => change.Kind switch
    {
        BluetoothDeviceChangeKind.Removed => "Removido do Windows",
        _ => $"{(change.Kind == BluetoothDeviceChangeKind.Added ? "Adicionado" : "Atualizado")} · "
            + $"conectado: {YesNo(change.Device?.IsConnected)} · presente: {YesNo(change.Device?.IsPresent)} · emparelhado: {YesNo(change.Device?.IsPaired)}",
    };

    private static string YesNo(bool? value) => value switch
    {
        true => "sim",
        false => "não",
        _ => "desconhecido",
    };

    private void ResetInspectionSurface()
    {
        InspectionStatusText.Text = "Nenhuma inspeção executada";
        InspectionTextBox.Text = "Selecione um dispositivo e execute a inspeção detalhada.";
    }

    private void RenderRemoteVolumeStatus(RemoteVolumeStatus? status)
    {
        remoteVolumeStatus = status;
        if (status is null)
        {
            RemoteVolumeInfoBar.Severity = InfoBarSeverity.Informational;
            RemoteVolumeInfoBar.Title = "Volume remoto aguardando consulta";
            RemoteVolumeInfoBar.Message = "Selecione um dispositivo para consultar a capacidade real.";
            RemoteVolumeStatusText.Text = "Volume remoto: aguardando seleção";
            // Sem dispositivo nao existe leitura: o controle volta ao neutro e desabilitado
            // para nao exibir o valor do dispositivo anterior.
            RemoteVolumeSlider.Value = NeutralRemoteVolume;
            RemoteVolumeSlider.IsEnabled = false;
            RemoteVolumeButton.IsEnabled = false;
            return;
        }

        // O slider representa o nivel lido do dispositivo; sem leitura real ele volta ao
        // neutro e fica desabilitado, para nao manter o valor do dispositivo anterior nem
        // sugerir um valor atual que o Windows nao informou.
        var level = status.Level is float reported && reported is >= 0f and <= 1f
            ? reported
            : (float?)null;
        RemoteVolumeSlider.Value = level ?? NeutralRemoteVolume;

        var canControl = status.CanControl && level is not null && selectedDeviceId is not null && !disposed;
        RemoteVolumeInfoBar.Severity = status.Availability switch
        {
            RemoteVolumeAvailability.Available => InfoBarSeverity.Success,
            RemoteVolumeAvailability.Failed => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Warning,
        };
        RemoteVolumeInfoBar.Title = status.Availability switch
        {
            RemoteVolumeAvailability.Available => "Volume remoto disponível",
            RemoteVolumeAvailability.NotExposed => "Volume remoto não exposto",
            RemoteVolumeAvailability.Failed => "Falha no volume remoto",
            _ => "Volume remoto desconhecido",
        };
        RemoteVolumeInfoBar.Message = status.Message ?? "O Windows não retornou uma explicação adicional.";
        RemoteVolumeStatusText.Text = level is float shownLevel
            ? $"Volume remoto: {shownLevel:P0} · origem: {status.Source}"
            : $"Volume remoto: {status.Availability} · origem: {status.Source}";
        RemoteVolumeSlider.IsEnabled = canControl;
        RemoteVolumeButton.IsEnabled = canControl;
    }

    private void RenderInspection(BluetoothDeviceInspectionSnapshot snapshot)
    {
        InspectionStatusText.Text = $"Concluída em {snapshot.ObservedAt.ToLocalTime():HH:mm:ss}: {snapshot.Endpoints.Count} endpoint(s), {snapshot.GattServices.Count} GATT, {snapshot.RfcommServices.Count} RFCOMM, {snapshot.Diagnostics.Count} diagnóstico(s).";
        InspectionTextBox.Text = BluetoothInspectionTextFormatter.Format(snapshot);
        RenderRemoteVolumeStatus(snapshot.RemoteVolume);
    }


}
