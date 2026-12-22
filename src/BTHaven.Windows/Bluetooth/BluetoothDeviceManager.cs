using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BTHaven.Core.Bluetooth;
using BTHaven.Core.Contracts;
using BTHaven.Core.Devices;
using BTHaven.Windows.Diagnostics;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace BTHaven.Windows.Bluetooth;

public sealed class BluetoothDeviceManager : IBluetoothDeviceService, IAsyncDisposable
{
    private readonly object sync = new();
    private readonly Dictionary<string, string> endpointLogicalKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> reliableIdentityLogicalKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BluetoothDeviceObservation> endpointObservations = new(StringComparer.OrdinalIgnoreCase);
    // Logical device id -> when this process observed it connected, for the disconnection entry.
    private readonly Dictionary<string, DateTimeOffset> connectedSince = new(StringComparer.OrdinalIgnoreCase);
    // Fila compartilhada com um unico consumidor: a pagina consome por um supervisor que so reata
    // depois de a assinatura anterior terminar. SingleReader declara essa otimizacao porque dois
    // enumeradores concorrentes competiriam pelos eventos (cada um receberia so uma parte) em vez
    // de cada um receber tudo; um leitor morto deixaria a fila crescendo sem destino.
    private readonly Channel<BluetoothDeviceChange> changes = Channel.CreateUnbounded<BluetoothDeviceChange>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private readonly IWindowsDiagnosticLogger logger;
    private readonly Func<BluetoothTransport, IBluetoothEndpointWatcher> createWatcher;
    private Task? startTask;
    private long startupGeneration;
    // Canceled when the watchers of the current generation stop, so WatchAsync fails instead of
    // waiting forever on a queue nobody writes to anymore.
    private CancellationTokenSource watchersStopped = new();
    private IBluetoothEndpointWatcher? classicWatcher;
    private IBluetoothEndpointWatcher? bleWatcher;
    private bool disposed;

    public BluetoothDeviceManager(IWindowsDiagnosticLogger? logger = null)
        : this(logger, WindowsBluetoothEndpointWatcher.Create)
    {
    }

    internal BluetoothDeviceManager(
        IWindowsDiagnosticLogger? logger,
        Func<BluetoothTransport, IBluetoothEndpointWatcher> createWatcher)
    {
        this.logger = logger ?? NullDiagnosticLogger.Instance;
        this.createWatcher = createWatcher;
    }

    public async Task<IReadOnlyList<BluetoothDeviceModel>> GetDevicesAsync(
        BluetoothDeviceFilter filter = BluetoothDeviceFilter.Connected,
        CancellationToken cancellationToken = default)
    {
        logger.Info("Bluetooth.Snapshot.Requested", new Dictionary<string, object?>
        {
            ["filter"] = filter.ToString(),
        });
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<BluetoothDeviceModel> result;
        lock (sync)
        {
            result = OrderDevices(
                BuildModelsLocked().Values
                    .Where(device => BluetoothDeviceFilterMatcher.Matches(device, filter)));
        }
        logger.Info("Bluetooth.Snapshot.Completed", new Dictionary<string, object?>
        {
            ["filter"] = filter.ToString(),
            ["count"] = result.Count,
            ["connected"] = result.Count(device => device.IsConnected),
            ["paired"] = result.Count(device => device.IsPaired),
        });
        return result;
    }

    // Um leitor por vez e o contrato do canal: os eventos saem de uma fila compartilhada, entao
    // dois enumeradores concorrentes competem por eles (cada evento vai para um so) em vez de cada
    // um receber tudo. Quando a assinatura atual termina (canal concluido) ou falha, ela libera o
    // leitor e o proximo WatchAsync retoma o que ficou na fila.
    public async IAsyncEnumerable<BluetoothDeviceChange> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        logger.Info("Bluetooth.Watch.Subscribed");
        var stopped = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopped);
        while (await WaitForChangeAsync(linked.Token, cancellationToken).ConfigureAwait(false))
        {
            while (changes.Reader.TryRead(out var change))
            {
                yield return change;
            }
        }
        logger.Info("Bluetooth.Watch.Completed");
    }

    private async ValueTask<bool> WaitForChangeAsync(CancellationToken linkedToken, CancellationToken cancellationToken)
    {
        try
        {
            return await changes.Reader.WaitToReadAsync(linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The Bluetooth device watchers stopped; subscribe again to restart them.");
        }
    }

    public ValueTask DisposeAsync()
    {
        IBluetoothEndpointWatcher?[] watchers;
        lock (sync)
        {
            if (disposed)
            {
                return ValueTask.CompletedTask;
            }

            disposed = true;
            watchers = [classicWatcher, bleWatcher];
            classicWatcher = null;
            bleWatcher = null;
        }

        foreach (var watcher in watchers)
        {
            if (watcher is null)
            {
                continue;
            }

            try
            {
                watcher.Stop();
            }
            catch (Exception exception)
            {
                logger.Error("Bluetooth.DeviceWatcher.StopFailed", exception, new Dictionary<string, object?>
                {
                    ["status"] = watcher.Status.ToString(),
                });
            }
        }

        changes.Writer.TryComplete();
        logger.Info("Bluetooth.DeviceManager.Disposed", new Dictionary<string, object?>());
        return ValueTask.CompletedTask;
    }

    internal void ApplyObservationForTesting(BluetoothDeviceObservation observation) =>
        ApplyObservation(observation);

    internal void RemoveObservationForTesting(string endpointId, BluetoothTransport transport) =>
        HandleRemoved(endpointId, transport);

    internal IReadOnlyList<BluetoothDeviceModel> GetModelsForTesting()
    {
        lock (sync)
        {
            return OrderDevices(BuildModelsLocked().Values);
        }
    }

    private static BluetoothDeviceModel[] OrderDevices(IEnumerable<BluetoothDeviceModel> devices) =>
        devices
            .OrderByDescending(device => device.IsConnected)
            .ThenBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal bool TryReadChangeForTesting(out BluetoothDeviceChange? change) =>
        changes.Reader.TryRead(out change);

    // Returns the token that is canceled when the watchers it started (or found running) stop.
    private async Task<CancellationToken> EnsureStartedAsync(CancellationToken cancellationToken)
    {
        Task task;
        long generation;
        CancellationToken stopped;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (startTask is null)
            {
                startupGeneration++;
                watchersStopped = new CancellationTokenSource();
                var attempt = StartCoreAsync(startupGeneration);
                // CreateWatcher or Start can fail before the attempt awaits anything, so it is already
                // complete here and no Stopped event will ever arrive to release it. A faulted or canceled
                // attempt is handed to this caller without being memoized, so the next refresh starts a
                // fresh attempt; only a running or successfully started attempt is shared.
                startTask = attempt.IsFaulted || attempt.IsCanceled ? null : attempt;
                task = attempt;
            }
            else
            {
                task = startTask;
            }

            generation = startupGeneration;
            stopped = watchersStopped.Token;
        }

        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return stopped;
        }
        catch
        {
            // Observing this generation's shared attempt as dead (faulted or canceled) is what releases the
            // memo, not this caller's cancellation: a token that fires while the attempt is still alive
            // leaves it in place, while a dead attempt is released (and anything it started is stopped) so
            // the next refresh retries instead of re-awaiting the same dead task forever.
            if (task.IsFaulted || task.IsCanceled)
            {
                ResetStartTask(generation);
            }

            throw;
        }
    }

    private async Task StartCoreAsync(long generation)
    {
        var classicEnumeration = new DeviceWatcherStartupGate();
        var bleEnumeration = new DeviceWatcherStartupGate();

        try
        {
            var classic = createWatcher(BluetoothTransport.Classic);
            var ble = createWatcher(BluetoothTransport.LowEnergy);
            Attach(classic, "classic", BluetoothTransport.Classic, classicEnumeration, generation);
            Attach(ble, "ble", BluetoothTransport.LowEnergy, bleEnumeration, generation);

            logger.Info("Bluetooth.DeviceWatchers.Starting", new Dictionary<string, object?>
            {
                ["classicSelector"] = BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                ["bleSelector"] = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
            });
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                // Publishing and starting both watchers under the same lock that DisposeAsync uses to
                // mark the manager disposed and capture the fields keeps the two operations ordered:
                // disposal either rejects this start (the check above) or sees started watchers it can
                // stop. Starting outside the lock would let Dispose stop a created watcher, find
                // nothing to stop, and miss the enumeration that starts right after.
                classicWatcher = classic;
                bleWatcher = ble;
                classic.Start();
                ble.Start();
            }

            await Task.WhenAll(classicEnumeration.Completion, bleEnumeration.Completion).ConfigureAwait(false);
            logger.Info("Bluetooth.DeviceWatchers.Ready", new Dictionary<string, object?>
            {
                ["classicStatus"] = classic.Status.ToString(),
                ["bleStatus"] = ble.Status.ToString(),
            });
        }
        catch (Exception exception)
        {
            logger.Error("Bluetooth.DeviceWatchers.StartFailed", exception);
            // The attempt is dead and will never publish Ready, so release the memo and stop anything
            // this generation started. The callers already awaiting the task still observe the failure,
            // and the next refresh starts a fresh attempt instead of re-awaiting this one forever.
            ResetStartTask(generation);
            throw;
        }
    }

    private void Attach(
        IBluetoothEndpointWatcher watcher,
        string name,
        BluetoothTransport transport,
        DeviceWatcherStartupGate enumeration,
        long generation)
    {
        var enumerated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        watcher.Added += (id, read) =>
        {
            lock (sync)
            {
                enumerated.Add(id);
            }

            HandleAdded(id, read, transport, afterEnumeration: enumeration.Completion.IsCompleted);
        };
        watcher.Updated += (id, apply) => HandleUpdated(id, apply, transport);
        watcher.Removed += id => HandleRemoved(id, transport);
        watcher.EnumerationCompleted += () =>
        {
            RemoveMissingEndpoints(enumerated, transport, generation);
            HandleEnumerationCompleted(name, watcher, enumeration);
        };
        watcher.Stopped += () => HandleStopped(name, watcher, enumeration, generation);
    }

    // A device unpaired while the watchers were down never raises Removed on the new ones: whatever a
    // complete enumeration did not report is gone.
    private void RemoveMissingEndpoints(HashSet<string> enumerated, BluetoothTransport transport, long generation)
    {
        string[] missing;
        lock (sync)
        {
            if (generation != startupGeneration)
            {
                return;
            }

            missing = endpointObservations.Values
                .Where(observation => observation.Transport == transport && !enumerated.Contains(observation.Id))
                .Select(observation => observation.Id)
                .ToArray();
        }

        foreach (var endpointId in missing)
        {
            HandleRemoved(endpointId, transport);
        }
    }

    private void HandleAdded(
        string endpointId,
        Func<BluetoothDeviceObservation> read,
        BluetoothTransport transport,
        bool afterEnumeration)
    {
        try
        {
            var observation = read();
            // An endpoint that shows up connected after the enumeration has just connected; one found
            // by the enumeration may have been connected for hours.
            ApplyObservation(afterEnumeration && observation.IsConnected == true
                ? observation with { ConnectedAt = DateTimeOffset.UtcNow }
                : observation);
        }
        catch (Exception exception)
        {
            logger.Error("Bluetooth.Device.AddFailed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = endpointId,
                ["transport"] = transport.ToString(),
            });
        }
    }

    private void HandleUpdated(
        string endpointId,
        Func<BluetoothDeviceObservation, BluetoothDeviceObservation> apply,
        BluetoothTransport transport)
    {
        try
        {
            BluetoothDeviceObservation? previous;
            lock (sync)
            {
                endpointObservations.TryGetValue(EndpointKey(endpointId, transport), out previous);
            }

            if (previous is null)
            {
                logger.Info("Bluetooth.Device.UpdateIgnored", new Dictionary<string, object?>
                {
                    ["deviceId"] = endpointId,
                    ["transport"] = transport.ToString(),
                    ["reason"] = "Update arrived before Added or after Removed",
                });
                return;
            }

            ApplyObservation(apply(previous));
        }
        catch (Exception exception)
        {
            logger.Error("Bluetooth.Device.UpdateFailed", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = endpointId,
                ["transport"] = transport.ToString(),
            });
        }
    }

    private void HandleRemoved(string endpointId, BluetoothTransport transport)
    {
        BluetoothDeviceModel? before;
        BluetoothDeviceModel? after;
        lock (sync)
        {
            var endpointKey = EndpointKey(endpointId, transport);
            if (!endpointObservations.TryGetValue(endpointKey, out var previous))
            {
                return;
            }

            var logicalKey = LogicalKey(previous);
            before = BuildModelLocked(logicalKey);
            endpointObservations.Remove(endpointKey);
            endpointLogicalKeys.Remove(endpointKey);
            after = BuildModelLocked(logicalKey);
            RemoveReliableBindingsIfUnused(logicalKey);
        }

        PublishChange(before, after, endpointId);
        LogConnectionTransition(before, after, before?.ContainerId ?? endpointId);
        logger.Info("Bluetooth.Device.Removed", new Dictionary<string, object?>
        {
            ["deviceId"] = endpointId,
            ["transport"] = transport.ToString(),
            ["logicalKey"] = before?.ContainerId ?? endpointId,
        });
    }

    private void ApplyObservation(BluetoothDeviceObservation observation)
    {
        ObservationApplication? applied;
        lock (sync)
        {
            applied = ApplyObservationLocked(observation);
        }

        if (applied is null)
        {
            return;
        }

        if (applied.LogicalKeyChanged)
        {
            PublishChange(applied.Before, applied.OldGroupAfter);
            PublishChange(null, applied.After);
            LogConnectionTransition(applied.Before, applied.OldGroupAfter, applied.OldLogicalKey!);
            LogConnectionTransition(null, applied.After, applied.NewLogicalKey);
        }
        else
        {
            PublishChange(applied.Before, applied.After);
            LogConnectionTransition(applied.Before, applied.After, applied.NewLogicalKey);
        }

        LogObservationApplied(applied);
    }

    private sealed record ObservationApplication(
        BluetoothDeviceObservation Effective,
        string? OldLogicalKey,
        string NewLogicalKey,
        BluetoothDeviceModel? Before,
        BluetoothDeviceModel? After,
        BluetoothDeviceModel? OldGroupAfter,
        bool LogicalKeyChanged);

    // Must be called with `sync` held. Null when the observation repeats what is already known: Windows
    // raises updates for properties this app does not read, and each published change costs log lines
    // and a list refresh.
    private ObservationApplication? ApplyObservationLocked(BluetoothDeviceObservation observation)
    {
        var endpointKey = EndpointKey(observation.Id, observation.Transport);
        var hadEndpointBinding = endpointLogicalKeys.ContainsKey(endpointKey);
        endpointObservations.TryGetValue(endpointKey, out var previous);
        var effective = previous is null
            ? observation
            : RetainPreviousIdentityIfIncomplete(previous, observation) with
            {
                ConnectedAt = observation.IsConnected != true ? null
                    : previous.IsConnected == true ? previous.ConnectedAt
                    : DateTimeOffset.UtcNow,
            };
        if (previous is not null && IsSameObservation(previous, effective))
        {
            endpointObservations[endpointKey] = effective;
            return null;
        }

        var oldLogicalKey = previous is null ? null : LogicalKey(previous);

        BluetoothDeviceModel? before;
        string newLogicalKey;
        if (previous is not null && IsIdentityConflict(previous, observation))
        {
            before = BuildModelLocked(oldLogicalKey!);
            endpointObservations.Remove(endpointKey);
            endpointLogicalKeys.Remove(endpointKey);
            RemoveReliableBindingsIfUnused(oldLogicalKey!);
            newLogicalKey = ResolveLogicalKey(effective);
        }
        else
        {
            newLogicalKey = oldLogicalKey ?? ResolveLogicalKey(effective);
            before = BuildModelLocked(newLogicalKey);
        }

        endpointObservations[endpointKey] = effective;
        if (hadEndpointBinding || (previous is null && !HasReliableIdentity(effective)))
        {
            endpointLogicalKeys[endpointKey] = newLogicalKey;
        }

        BindReliableIdentities(
            effective,
            newLogicalKey,
            previous is not null && !HasReliableIdentity(previous) && HasReliableIdentity(effective));
        var after = BuildModelLocked(newLogicalKey);
        var logicalKeyChanged = oldLogicalKey is not null
            && !string.Equals(oldLogicalKey, newLogicalKey, StringComparison.OrdinalIgnoreCase);
        var oldGroupAfter = logicalKeyChanged ? BuildModelLocked(oldLogicalKey!) : null;
        return new ObservationApplication(effective, oldLogicalKey, newLogicalKey, before, after, oldGroupAfter, logicalKeyChanged);
    }

    private static bool IsSameObservation(BluetoothDeviceObservation previous, BluetoothDeviceObservation current) =>
        // Record equality compares lists by reference, so they are compared apart.
        previous with
        {
            ObservedAt = current.ObservedAt,
            Categories = current.Categories,
            Services = current.Services,
            Profiles = current.Profiles,
        } == current
        && previous.Categories.SequenceEqual(current.Categories)
        && previous.Services.SequenceEqual(current.Services)
        && previous.Profiles.SequenceEqual(current.Profiles);

    private static bool IsIdentityConflict(
        BluetoothDeviceObservation previous,
        BluetoothDeviceObservation current) =>
        HasReliableIdentity(previous)
        && HasReliableIdentity(current)
        && !ReliableIdentityMatches(previous, current);

    private void LogObservationApplied(ObservationApplication applied)
    {
        var effective = applied.Effective;
        logger.Info(applied.Before is null ? "Bluetooth.Device.Added" : "Bluetooth.Device.Updated", new Dictionary<string, object?>
        {
            ["deviceId"] = effective.Id,
            ["name"] = effective.Name,
            ["transport"] = effective.Transport.ToString(),
            ["isPaired"] = effective.IsPaired,
            ["isConnected"] = effective.IsConnected,
            ["isPresent"] = effective.IsPresent,
            ["address"] = effective.Address,
            ["containerId"] = effective.ContainerId,
            ["manufacturer"] = effective.Manufacturer,
            ["model"] = effective.Model,
            ["category"] = effective.Category.ToString(),
            ["categories"] = effective.Categories,
            ["capabilities"] = effective.Capabilities.ToString(),
            ["logicalKey"] = applied.NewLogicalKey,
        });
    }

    private static BluetoothDeviceObservation RetainPreviousIdentityIfIncomplete(
        BluetoothDeviceObservation previous,
        BluetoothDeviceObservation current)
    {
        if (!string.IsNullOrWhiteSpace(current.ContainerId))
        {
            return current;
        }

        if (!string.IsNullOrWhiteSpace(previous.ContainerId))
        {
            var currentAddress = BluetoothDeviceIdentity.NormalizeAddress(current.Address);
            var previousAddress = BluetoothDeviceIdentity.NormalizeAddress(previous.Address);
            if (currentAddress.Length > 0
                && previousAddress.Length > 0
                && !string.Equals(currentAddress, previousAddress, StringComparison.Ordinal))
            {
                return current;
            }

            return current with
            {
                ContainerId = previous.ContainerId,
                Address = string.IsNullOrWhiteSpace(current.Address) ? previous.Address : current.Address,
            };
        }

        return string.IsNullOrWhiteSpace(current.Address) && !string.IsNullOrWhiteSpace(previous.Address)
            ? current with { Address = previous.Address }
            : current;
    }

    private string ResolveLogicalKey(BluetoothDeviceObservation observation)
    {
        if (TryGetReliableLogicalKey(observation, out var logicalKey))
        {
            return logicalKey;
        }

        return BluetoothDeviceIdentity.GetLogicalId(observation);
    }

    private string LogicalKey(BluetoothDeviceObservation observation)
    {
        var endpointKey = EndpointKey(observation.Id, observation.Transport);
        return endpointLogicalKeys.TryGetValue(endpointKey, out var logicalKey)
            ? logicalKey
            : ResolveLogicalKey(observation);
    }

    private bool TryGetReliableLogicalKey(BluetoothDeviceObservation observation, out string logicalKey)
    {
        var containerId = NormalizeContainerId(observation.ContainerId);
        if (containerId.Length > 0)
        {
            if (reliableIdentityLogicalKeys.TryGetValue($"container:{containerId}", out logicalKey!))
            {
                return true;
            }

            logicalKey = string.Empty;
            return false;
        }

        var address = BluetoothDeviceIdentity.NormalizeAddress(observation.Address);
        if (address.Length > 0
            && reliableIdentityLogicalKeys.TryGetValue($"address:{address}", out logicalKey!))
        {
            return true;
        }

        logicalKey = string.Empty;
        return false;
    }

    private void BindReliableIdentities(
        BluetoothDeviceObservation observation,
        string logicalKey,
        bool overwrite)
    {
        var containerId = NormalizeContainerId(observation.ContainerId);
        if (containerId.Length > 0)
        {
            BindReliableIdentity($"container:{containerId}", logicalKey, overwrite);
        }

        var address = BluetoothDeviceIdentity.NormalizeAddress(observation.Address);
        if (address.Length > 0)
        {
            BindReliableIdentity($"address:{address}", logicalKey, overwrite);
        }
    }

    private void BindReliableIdentity(string identityKey, string logicalKey, bool overwrite)
    {
        if (overwrite || !reliableIdentityLogicalKeys.ContainsKey(identityKey))
        {
            reliableIdentityLogicalKeys[identityKey] = logicalKey;
        }
    }

    private void RemoveReliableBindingsIfUnused(string logicalKey)
    {
        if (endpointObservations.Values.Any(observation =>
                string.Equals(LogicalKey(observation), logicalKey, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        foreach (var identityKey in reliableIdentityLogicalKeys
                     .Where(pair => string.Equals(pair.Value, logicalKey, StringComparison.OrdinalIgnoreCase))
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            reliableIdentityLogicalKeys.Remove(identityKey);
        }
    }

    private static bool HasReliableIdentity(BluetoothDeviceObservation observation) =>
        !string.IsNullOrWhiteSpace(observation.ContainerId)
        || !string.IsNullOrWhiteSpace(observation.Address);

    private static bool ReliableIdentityMatches(
        BluetoothDeviceObservation previous,
        BluetoothDeviceObservation current)
    {
        var previousContainerId = NormalizeContainerId(previous.ContainerId);
        var currentContainerId = NormalizeContainerId(current.ContainerId);
        if (previousContainerId.Length > 0 && currentContainerId.Length > 0)
        {
            return string.Equals(previousContainerId, currentContainerId, StringComparison.Ordinal);
        }

        var previousAddress = BluetoothDeviceIdentity.NormalizeAddress(previous.Address);
        var currentAddress = BluetoothDeviceIdentity.NormalizeAddress(current.Address);
        return previousAddress.Length > 0
            && currentAddress.Length > 0
            && string.Equals(previousAddress, currentAddress, StringComparison.Ordinal);
    }

    private static string NormalizeContainerId(string? containerId) =>
        containerId?.Trim().ToUpperInvariant() ?? string.Empty;

    private static string EndpointKey(string endpointId, BluetoothTransport transport) =>
        $"{transport}:{endpointId}";

    // A transicao de conexao e um evento de produto: o watcher publica atualizacoes de todo tipo
    // (RSSI, nome, endpoints), mas conectar e desconectar sao as que o usuario acompanha. O tempo
    // conectado e o desta sessao do processo; um dispositivo ja conectado quando o app abriu
    // comeca a contar na primeira observacao.
    private void LogConnectionTransition(BluetoothDeviceModel? before, BluetoothDeviceModel? after, string logicalKey)
    {
        var wasConnected = before?.IsConnected == true;
        var isConnected = after?.IsConnected == true;
        if (wasConnected == isConnected)
        {
            return;
        }

        double? connectedSeconds = null;
        if (isConnected)
        {
            lock (sync)
            {
                connectedSince[logicalKey] = DateTimeOffset.UtcNow;
            }
        }
        else
        {
            lock (sync)
            {
                if (connectedSince.Remove(logicalKey, out var connectedAt))
                {
                    connectedSeconds = Math.Round((DateTimeOffset.UtcNow - connectedAt).TotalSeconds, 1);
                }
            }
        }

        var model = isConnected ? after : before;
        logger.Info(isConnected ? "Bluetooth.Device.Connected" : "Bluetooth.Device.Disconnected", new Dictionary<string, object?>
        {
            ["deviceId"] = logicalKey,
            ["endpointId"] = model?.Id,
            ["name"] = model?.Name,
            ["transport"] = model?.Transport.ToString(),
            ["category"] = model?.Category.ToString(),
            ["connectedSeconds"] = connectedSeconds,
            ["reason"] = after is null ? "Removed" : null,
        });
    }

    private void PublishChange(
        BluetoothDeviceModel? before,
        BluetoothDeviceModel? after,
        string? endpointId = null)
    {
        BluetoothDeviceChange? change = before is null && after is not null
            ? new BluetoothDeviceChange
            {
                Kind = BluetoothDeviceChangeKind.Added,
                DeviceId = after.Id,
                EndpointId = endpointId,
                Device = after,
            }
            : before is not null && after is null
                ? new BluetoothDeviceChange
                {
                    Kind = BluetoothDeviceChangeKind.Removed,
                    DeviceId = before.Id,
                    EndpointId = endpointId,
                }
                : before is not null && after is not null
                    ? new BluetoothDeviceChange
                    {
                        Kind = BluetoothDeviceChangeKind.Updated,
                        DeviceId = after.Id,
                        EndpointId = endpointId,
                        Device = after,
                    }
                    : null;

        if (change is not null)
        {
            changes.Writer.TryWrite(change);
        }
    }

    private Dictionary<string, BluetoothDeviceModel> BuildModelsLocked()
    {
        return endpointObservations.Values
            .GroupBy(observation => LogicalKey(observation), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => Merge(group.Key, group), StringComparer.OrdinalIgnoreCase);
    }

    private BluetoothDeviceModel? BuildModelLocked(string logicalKey)
    {
        var group = endpointObservations.Values
            .Where(observation => string.Equals(LogicalKey(observation), logicalKey, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return group.Length == 0 ? null : Merge(logicalKey, group);
    }

    private static BluetoothDeviceModel Merge(
        string logicalKey,
        IEnumerable<BluetoothDeviceObservation> observations)
    {
        var items = observations
            .OrderBy(item => item.Transport)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var preferredItems = items
            .OrderByDescending(item => item.IsConnected == true)
            .ThenByDescending(item => item.IsPresent == true)
            .ThenBy(item => item.Transport)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hasClassic = items.Any(item => item.Transport is BluetoothTransport.Classic or BluetoothTransport.DualMode);
        var hasBle = items.Any(item => item.Transport is BluetoothTransport.LowEnergy or BluetoothTransport.DualMode);
        var transport = hasClassic && hasBle
            ? BluetoothTransport.DualMode
            : hasClassic
                ? BluetoothTransport.Classic
                : hasBle
                    ? BluetoothTransport.LowEnergy
                    : BluetoothTransport.Unknown;
        var reportedCategories = items.SelectMany(item => item.Categories).ToArray();
        var capabilities = items.Aggregate(BluetoothCapabilities.None, (current, item) => current | item.Capabilities);
        // Merged models are built here instead of through BluetoothDeviceProjection.ToModel, so the
        // same category-evidence rule has to be applied to the whole endpoint group.
        capabilities = BluetoothDeviceProjection.ProjectCapabilities(
            capabilities,
            reportedCategories);
        var reportedCategory = BluetoothDeviceProjection.SelectPrimaryCategory(reportedCategories);
        if (hasClassic)
        {
            capabilities |= BluetoothCapabilities.Classic;
        }
        if (hasBle)
        {
            capabilities |= BluetoothCapabilities.Ble;
        }

        return new BluetoothDeviceModel
        {
            Id = logicalKey,
            ContainerId = preferredItems.Select(item => item.ContainerId).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Name = preferredItems.Select(item => item.Name).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "Bluetooth device",
            Manufacturer = preferredItems.Select(item => item.Manufacturer).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Model = preferredItems.Select(item => item.Model).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Address = preferredItems.Select(item => item.Address).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Transport = transport,
            // The whole endpoint group decides by evidence precedence, because Windows reports the audio
            // category on one endpoint and the phone category on another endpoint of the same smartphone.
            // That is still a choice among observed categories: a category parsed from the device name is
            // used only when no endpoint reported an AEP category at all.
            Category = reportedCategory != BluetoothDeviceCategory.Unknown
                ? reportedCategory
                : preferredItems.Select(item => item.Category).FirstOrDefault(value => value != BluetoothDeviceCategory.Unknown),
            IsPaired = items.Any(item => item.IsPaired == true),
            IsConnected = items.Any(item => item.IsConnected == true),
            IsPresent = items.Any(item => item.IsPresent == true),
            Rssi = preferredItems.Select(item => item.Rssi).FirstOrDefault(value => value.HasValue),
            Capabilities = capabilities,
            Endpoints = items
                .Select(item => new BluetoothEndpointReference
                {
                    Id = item.Id,
                    Transport = item.Transport,
                    ContainerId = item.ContainerId,
                    Address = item.Address,
                    IsConnected = item.IsConnected,
                    IsPresent = item.IsPresent,
                    ObservedAt = item.ObservedAt,
                    ConnectedAt = item.ConnectedAt,
                })
                .ToArray(),
            Services = items.SelectMany(item => item.Services).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value).ToArray(),
            Profiles = items.SelectMany(item => item.Profiles).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value).ToArray(),
            LastUpdated = items.Max(item => item.ObservedAt),
        };
    }

    private void HandleEnumerationCompleted(string transport, IBluetoothEndpointWatcher watcher, DeviceWatcherStartupGate gate)
    {
        logger.Info("Bluetooth.DeviceWatcher.EnumerationCompleted", new Dictionary<string, object?>
        {
            ["transport"] = transport,
            ["status"] = watcher.Status.ToString(),
        });
        gate.TryComplete();
    }

    private void HandleStopped(
        string transport,
        IBluetoothEndpointWatcher watcher,
        DeviceWatcherStartupGate gate,
        long generation)
    {
        var status = watcher.Status;
        logger.Info("Bluetooth.DeviceWatcher.Stopped", new Dictionary<string, object?>
        {
            ["transport"] = transport,
            ["status"] = status.ToString(),
        });

        // A watcher that stops without reporting enumeration completed would otherwise leave callers
        // waiting forever. Resolve the wait: our own shutdown releases it, any other stop fails it so a
        // partial device list is never returned as a complete snapshot.
        bool shuttingDown;
        lock (sync)
        {
            shuttingDown = disposed;
        }

        gate.TryReportStop(shuttingDown ? DeviceWatcherStopKind.Shutdown : DeviceWatcherStopKind.Premature);
        // The wait may already be resolved: a Bluetooth service restart or an adapter reset stops the
        // watchers long after the enumeration, and the inventory would freeze without a restart.
        ResetStartTask(generation);
    }

    // Drops the memoized startup task after a watcher stopped on its own or an attempt failed, so the
    // next refresh or subscription starts from scratch instead of trusting dead watchers. Only the
    // attempt that owns the stop or failure may clear it, and any watcher of that attempt that is still
    // running has to be stopped first so the retry cannot leave an orphaned watcher publishing
    // observations beside the new one.
    private void ResetStartTask(long generation)
    {
        IBluetoothEndpointWatcher?[] watchers;
        CancellationTokenSource stopped;
        lock (sync)
        {
            if (disposed || generation != startupGeneration)
            {
                return;
            }

            startTask = null;
            stopped = watchersStopped;
            watchers = [classicWatcher, bleWatcher];
            classicWatcher = null;
            bleWatcher = null;
        }

        foreach (var watcher in watchers)
        {
            if (watcher is null
                || watcher.Status is not (DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted))
            {
                continue;
            }

            try
            {
                watcher.Stop();
            }
            catch (Exception exception)
            {
                logger.Error("Bluetooth.DeviceWatcher.StopFailed", exception, new Dictionary<string, object?>
                {
                    ["status"] = watcher.Status.ToString(),
                });
            }
        }

        stopped.Cancel();
    }
}
