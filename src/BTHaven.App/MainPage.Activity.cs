using System.Collections.ObjectModel;
using System.Diagnostics;
using BTHaven.Windows.Diagnostics;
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

        var record = ActivityLog.Create(entry);
        // The logger publishes on the writing thread; the durable write already happened, so a
        // failed dispatcher enqueue may drop the UI row but never the log event.
        _ = DispatcherQueue.TryEnqueue(() => AddActivityRecord(record, live: true));
    }

    private void AddActivityRecord(ActivityRecord record, bool live)
    {
        if (disposed || !activityFeed.Add(NormalizeActivityDevice(record)))
        {
            return;
        }

        if (live)
        {
            sessionLiveEvents++;
            if (record.Event.StartsWith("Bluetooth.Device.", StringComparison.Ordinal))
            {
                sessionConnections += record.Event == "Bluetooth.Device.Connected" ? 1 : 0;
                sessionDisconnections += record.Event == "Bluetooth.Device.Disconnected" ? 1 : 0;
            }
            else if (record.Event is "A2DP.Connection.Opened" or "A2DP.Connection.IncomingOpened")
            {
                sessionAudioOpens++;
            }
            else if (record.Event == "A2DP.Connection.Closed")
            {
                sessionAudioCloses++;
            }

            sessionAlerts += record.IsAlert ? 1 : 0;
        }

        if (live
            && ActivityView.Visibility == Visibility.Visible
            && ActivityLog.Matches(record, activityFilter, activityDeviceOnly ? selectedDeviceId : null))
        {
            ActivityRows.Insert(0, CreateActivityRow(record));
            while (ActivityRows.Count > ActivityRowLimit)
            {
                ActivityRows.RemoveAt(ActivityRows.Count - 1);
            }
        }

        UpdateActivitySummary();
    }

    private async Task LoadActivityHistoryAsync()
    {
        IReadOnlyList<DiagnosticLogEntry> entries;
        try
        {
            entries = await Task.Run(
                () => logger.ReadRecentEntries(ActivityFeed.Capacity),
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

        foreach (var entry in entries)
        {
            if (disposed)
            {
                return;
            }

            // Seeded events come from the file and may predate this process; only the live
            // counters above describe the current session.
            AddActivityRecord(ActivityLog.Create(entry), live: false);
        }

        RefreshActivitySurface();
    }

    private void RefreshActivitySurface()
    {
        if (disposed)
        {
            return;
        }

        var deviceId = activityDeviceOnly ? selectedDeviceId : null;
        ActivityRows.Clear();
        if (!activityDeviceOnly || deviceId is not null)
        {
            foreach (var record in activityFeed.Snapshot(activityFilter, deviceId, ActivityRowLimit))
            {
                ActivityRows.Add(CreateActivityRow(record));
            }
        }

        var empty = ActivityRows.Count == 0;
        ActivityList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ActivityEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ActivityEmptyText.Text = activityDeviceOnly && deviceId is null
            ? "Selecione um dispositivo para filtrar a atividade desta sessão."
            : activityFeed.Count == 0
                ? "Nenhum evento carregado ainda; a próxima ação aparece aqui."
                : "Nenhum evento corresponde ao filtro atual.";
        UpdateActivitySummary();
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
                entries.Select(entry => $"{entry.ObservedAt.ToLocalTime():HH:mm} · {entry.Summary}"));
    }

    private void UpdateActivitySummary()
    {
        if (disposed)
        {
            return;
        }

        ActivitySummaryText.Text =
            $"Sessão desde {sessionStartedAt.ToLocalTime():HH:mm} · janela: "
            + $"{activityFeed.DeviceConnections} conexão(ões) · {activityFeed.DeviceDisconnections} desconexão(ões) · "
            + $"{activityFeed.AudioOpens} áudio aberto(s) · {activityFeed.Alerts} alerta(s) · "
            + $"{sessionLiveEvents} evento(s) nesta sessão";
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
        activityFeed.Clear();
        ActivityRows.Clear();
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
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Message = "Não foi possível abrir a pasta de logs.";
        }
    }

    private void ActivityOpenLogs_Click(object sender, RoutedEventArgs e) =>
        _ = RunOperationAsync(ShowLogsAsync);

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
