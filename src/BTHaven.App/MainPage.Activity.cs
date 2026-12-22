using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace BTHaven_App;

/// <summary>
/// Live activity surface over the durable JSONL log: structured events, filters and a session
/// summary. The feed is a bounded view; the file remains the complete record and is reachable
/// through the same tab.
/// </summary>
public sealed partial class MainPage
{
    private const int ActivityRowLimit = 300;

    private readonly ActivityFeed activityFeed = new();
    private readonly DateTimeOffset sessionStartedAt = DateTimeOffset.UtcNow;
    private ActivityFilter activityFilter = ActivityFilter.All;
    private bool activityDeviceOnly;
    private int sessionConnections;
    private int sessionDisconnections;
    private int sessionAudioOpens;
    private int sessionAudioCloses;
    private int sessionAlerts;
    private int sessionLiveEvents;
    // Published on any thread, applied to the feed in batches on the dispatcher. While the tab is
    // hidden nothing is dispatched: the newest entries wait here for the next time it is shown.
    private readonly ConcurrentQueue<DiagnosticLogEntry> pendingActivity = new();
    private volatile bool activityVisible;
    private int activityDrainQueued;

    public ObservableCollection<ActivityRow> ActivityRows { get; } = [];

    private void InitializeActivitySurface()
    {
        ActivityList.ItemsSource = ActivityRows;
        ActivityAllChip.IsChecked = true;
        logger.EntryPublished += OnLogEntryPublished;
    }

    private void OnLogEntryPublished(object? sender, DiagnosticLogEntry entry)
    {
        if (disposed)
        {
            return;
        }

        CountSessionEvent(entry);
        pendingActivity.Enqueue(entry);
        while (pendingActivity.Count > ActivityFeed.Capacity && pendingActivity.TryDequeue(out _))
        {
        }

        // The log keeps the event either way, so a refused enqueue costs at most a late row.
        if (activityVisible
            && Interlocked.Exchange(ref activityDrainQueued, 1) == 0
            && !DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ShowPendingActivity))
        {
            Volatile.Write(ref activityDrainQueued, 0);
        }
    }

    private void CountSessionEvent(DiagnosticLogEntry entry)
    {
        Interlocked.Increment(ref sessionLiveEvents);
        switch (entry.Event)
        {
            case "Bluetooth.Device.Connected":
                Interlocked.Increment(ref sessionConnections);
                break;
            case "Bluetooth.Device.Disconnected":
                Interlocked.Increment(ref sessionDisconnections);
                break;
            case "A2DP.Connection.Opened" or "A2DP.Connection.IncomingOpened":
                Interlocked.Increment(ref sessionAudioOpens);
                break;
            case "A2DP.Connection.Closed":
                Interlocked.Increment(ref sessionAudioCloses);
                break;
        }

        if (ActivityLog.IsAlertLevel(entry.Level))
        {
            Interlocked.Increment(ref sessionAlerts);
        }
    }

    private void ShowPendingActivity()
    {
        // Cleared first: an entry that arrives during the batch queues the next one.
        Volatile.Write(ref activityDrainQueued, 0);
        if (disposed || !activityVisible)
        {
            return;
        }

        var deviceId = activityDeviceOnly ? selectedDeviceId : null;
        foreach (var record in TakePendingActivity())
        {
            if ((!activityDeviceOnly || deviceId is not null)
                && ActivityLog.Matches(record, activityFilter, deviceId))
            {
                ActivityRows.Insert(0, CreateActivityRow(record));
            }
        }

        while (ActivityRows.Count > ActivityRowLimit)
        {
            ActivityRows.RemoveAt(ActivityRows.Count - 1);
        }

        UpdateActivityEmptyState();
        UpdateActivitySummary();
    }

    /// <summary>Moves the waiting entries into the feed and returns the ones that were new to it.</summary>
    private List<ActivityRecord> TakePendingActivity()
    {
        var added = new List<ActivityRecord>();
        while (pendingActivity.TryDequeue(out var entry))
        {
            var record = NormalizeActivityDevice(ActivityLog.Create(entry));
            if (activityFeed.Add(record))
            {
                added.Add(record);
            }
        }

        return added;
    }

    private async Task LoadActivityHistoryAsync()
    {
        ActivityRecord[] history;
        try
        {
            history = await Task.Run(
                () => logger.ReadRecentEntries(ActivityFeed.Capacity).Select(ActivityLog.Create).ToArray(),
                lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.Error("App.Activity.HistoryFailed", exception);
            return;
        }

        if (disposed)
        {
            return;
        }

        // Seeded events come from the file and may predate this process; only the live counters
        // above describe the current session.
        foreach (var record in history)
        {
            activityFeed.Add(NormalizeActivityDevice(record));
        }

        RefreshActivitySurface();
    }

    private void SetActivityVisible(bool visible)
    {
        activityVisible = visible;
        RefreshActivitySurface();
    }

    private void RefreshActivitySurface()
    {
        if (disposed || !activityVisible)
        {
            return;
        }

        _ = TakePendingActivity();
        var deviceId = activityDeviceOnly ? selectedDeviceId : null;
        ActivityRows.Clear();
        if (!activityDeviceOnly || deviceId is not null)
        {
            foreach (var record in activityFeed.Snapshot(activityFilter, deviceId, ActivityRowLimit))
            {
                ActivityRows.Add(CreateActivityRow(record));
            }
        }

        UpdateActivityEmptyState();
        UpdateActivitySummary();
    }

    private void UpdateActivityEmptyState()
    {
        var empty = ActivityRows.Count == 0;
        ActivityList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ActivityEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ActivityEmptyText.Text = activityDeviceOnly && selectedDeviceId is null
            ? "Selecione um dispositivo para filtrar a atividade desta sessão."
            : activityFeed.Count == 0
                ? "Nenhum evento carregado ainda; a próxima ação aparece aqui."
                : "Nenhum evento corresponde ao filtro atual.";
    }

    private ActivityRow CreateActivityRow(ActivityRecord record)
    {
        var fallbackName = record.DeviceId is not null && devices.TryGetValue(record.DeviceId, out var device)
            ? PreferenceFor(record.DeviceId).DisplayName(device.Name)
            : null;
        return new ActivityRow(record, fallbackName);
    }

    // A2DP events carry the target endpoint id, while the list is keyed by the logical device id.
    // Resolve the two so the device column, the device filter and the generated text all point at
    // the same device the user sees.
    private ActivityRecord NormalizeActivityDevice(ActivityRecord record)
    {
        var deviceId = ResolveActivityDeviceId(record.DeviceId);
        if (deviceId is null)
        {
            return record;
        }

        var name = record.DeviceName ?? DisplayNameFor(deviceId);
        return SameId(deviceId, record.DeviceId) && SameId(name ?? string.Empty, record.DeviceName ?? string.Empty)
            ? record
            : record with { DeviceId = deviceId, DeviceName = name };
    }

    private string? ResolveActivityDeviceId(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        if (devices.ContainsKey(deviceId))
        {
            return deviceId;
        }

        var byBinding = devices.Values.FirstOrDefault(device => media.MapsTo(deviceId, device.Id));
        if (byBinding is not null)
        {
            return byBinding.Id;
        }

        var byEndpoint = devices.Values.FirstOrDefault(device =>
            device.Endpoints.Any(endpoint => SameId(endpoint.Id, deviceId)));
        return byEndpoint?.Id;
    }

    private string? DisplayNameFor(string deviceId) =>
        devices.TryGetValue(deviceId, out var device)
            ? PreferenceFor(deviceId).DisplayName(device.Name)
            : null;

    private void RefreshActivitySnapshot()
    {
        if (disposed)
        {
            return;
        }

        if (selectedDeviceId is null)
        {
            ActivitySnapshotText.Text = "Selecione um dispositivo para ver conexões e eventos recentes.";
            return;
        }

        var entries = timeline.Snapshot(selectedDeviceId, 4);
        ActivitySnapshotText.Text = entries.Count == 0
            ? "Nenhum evento desta sessão para este dispositivo."
            : string.Join(
                Environment.NewLine,
                entries.Select(entry => $"{entry.ObservedAt.ToLocalTime():HH:mm}  {entry.Summary}"));
    }

    private void UpdateActivitySummary()
    {
        ActivitySummaryText.Text =
            $"Sessão desde {sessionStartedAt.ToLocalTime():HH:mm}, {Volatile.Read(ref sessionLiveEvents)} evento(s). "
            + $"Nesta lista: {activityFeed.DeviceConnections} conexão(ões), "
            + $"{activityFeed.DeviceDisconnections} desconexão(ões), "
            + $"{activityFeed.AudioOpens} abertura(s) de áudio e {activityFeed.Alerts} alerta(s).";
        ActivityCountText.Text = $"{ActivityRows.Count} de {activityFeed.Count} evento(s)";
    }

    private void ActivityFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton chip || chip.Tag is not string tag)
        {
            return;
        }

        // Um filtro sempre fica ativo; clicar no ativo nao deixa a lista sem criterio.
        if (chip.IsChecked != true)
        {
            chip.IsChecked = true;
            return;
        }

        foreach (var other in new[]
                 {
                     ActivityAllChip, ActivityConnectionsChip, ActivityAudioChip,
                     ActivityBatteryChip, ActivityUsageChip, ActivityAlertsChip,
                 })
        {
            if (!ReferenceEquals(other, chip))
            {
                other.IsChecked = false;
            }
        }

        activityFilter = Enum.TryParse<ActivityFilter>(tag, out var filter) ? filter : ActivityFilter.All;
        RefreshActivitySurface();
        logger.Debug("App.Activity.FilterChanged", new Dictionary<string, object?>
        {
            ["filter"] = activityFilter.ToString(),
        });
    }

    private void ActivityDeviceOnly_Changed(object sender, RoutedEventArgs e)
    {
        activityDeviceOnly = ActivityDeviceOnlyCheckBox.IsChecked == true;
        RefreshActivitySurface();
        logger.Debug("App.Activity.DeviceFilterChanged", new Dictionary<string, object?>
        {
            ["enabled"] = activityDeviceOnly,
        });
    }

    private void ActivityClear_Click(object sender, RoutedEventArgs e)
    {
        pendingActivity.Clear();
        activityFeed.Clear();
        logger.Info("App.Activity.Cleared");
        RefreshActivitySurface();
    }

    private void ActivityOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{logger.LogDirectory}\"",
                UseShellExecute = true,
            });
            logger.Info("App.Activity.OpenFolder", new Dictionary<string, object?>
            {
                ["path"] = logger.LogDirectory,
            });
        }
        catch (Exception exception)
        {
            logger.Error("App.Activity.OpenFolderFailed", exception);
            ShowStatus(InfoBarSeverity.Error, "Não foi possível abrir a pasta de logs.");
        }
    }

    private void ActivityOpenLogs_Click(object sender, RoutedEventArgs e) =>
        _ = ShowLogsAsync();

    private void ActivityLink_Click(object sender, RoutedEventArgs e) =>
        DetailSelectorBar.SelectedItem = ActivitySelectorItem;

    private void LogSessionSummary()
    {
        logger.Info("App.Session.Ended", new Dictionary<string, object?>
        {
            ["uptimeSeconds"] = Math.Round((DateTimeOffset.UtcNow - sessionStartedAt).TotalSeconds, 1),
            ["liveEvents"] = sessionLiveEvents,
            ["connections"] = sessionConnections,
            ["disconnections"] = sessionDisconnections,
            ["audioOpens"] = sessionAudioOpens,
            ["audioCloses"] = sessionAudioCloses,
            ["alerts"] = sessionAlerts,
            ["devicesObserved"] = devices.Count,
            ["connectedNow"] = devices.Values.Count(device => device.IsConnected),
            ["a2dpState"] = a2dpService.State.ToString(),
        });
    }
}
