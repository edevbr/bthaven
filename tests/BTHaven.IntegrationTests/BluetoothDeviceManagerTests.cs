using BTHaven.Core.Devices;
using BTHaven.Windows.Bluetooth;
using BTHaven.Windows.Diagnostics;
using Windows.Devices.Enumeration;

namespace BTHaven.IntegrationTests;

public sealed class BluetoothDeviceManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dual_mode_endpoints_in_any_order_produce_one_stable_model(bool classicFirst)
    {
        await using var manager = new BluetoothDeviceManager();
        var classic = Observation(
            "classic-endpoint",
            BluetoothTransport.Classic,
            "container-01",
            "02:00:00:AB:CD:EF",
            isPaired: true,
            isConnected: false,
            capabilities: BluetoothCapabilities.Classic,
            services: ["RFCOMM"],
            profiles: ["A2DP"]);
        var ble = Observation(
            "ble-endpoint",
            BluetoothTransport.LowEnergy,
            "container-01",
            "02-00-00-ab-cd-ef",
            isPaired: false,
            isConnected: true,
            capabilities: BluetoothCapabilities.Ble | BluetoothCapabilities.Battery,
            services: ["GATT"],
            profiles: ["Battery"]);

        manager.ApplyObservationForTesting(classicFirst ? classic : ble);
        manager.ApplyObservationForTesting(classicFirst ? ble : classic);

        var model = Assert.Single(manager.GetModelsForTesting());
        Assert.Equal("container:CONTAINER-01", model.Id);
        Assert.Equal(BluetoothTransport.DualMode, model.Transport);
        Assert.True(model.IsPaired);
        Assert.True(model.IsConnected);
        Assert.True(model.IsPresent);
        Assert.Equal(BluetoothCapabilities.Classic | BluetoothCapabilities.Ble | BluetoothCapabilities.Battery, model.Capabilities);
        Assert.Equal(2, model.Endpoints.Count);
        Assert.Contains(model.Endpoints, endpoint => endpoint.Id == "classic-endpoint" && endpoint.Transport == BluetoothTransport.Classic);
        Assert.Contains(model.Endpoints, endpoint => endpoint.Id == "ble-endpoint" && endpoint.Transport == BluetoothTransport.LowEnergy);
        Assert.Contains("RFCOMM", model.Services);
        Assert.Contains("GATT", model.Services);
        Assert.Contains("A2DP", model.Profiles);
        Assert.Contains("Battery", model.Profiles);

        var added = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Added, added.Kind);
        Assert.Null(added.EndpointId);
        var updated = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Updated, updated.Kind);
        Assert.Equal(model.Id, updated.DeviceId);
        Assert.Null(updated.EndpointId);
    }

    [Fact]
    public async Task Merged_model_claims_media_audio_only_from_reported_categories()
    {
        await using var manager = new BluetoothDeviceManager();
        manager.ApplyObservationForTesting(Observation(
            "classic-endpoint",
            BluetoothTransport.Classic,
            "container-audio",
            "10:20:30:40:50:60",
            capabilities: BluetoothCapabilities.Classic) with
        {
            Categories = [BluetoothDeviceCategory.Headphones],
        });
        manager.ApplyObservationForTesting(Observation(
            "classic-plain",
            BluetoothTransport.Classic,
            "container-plain",
            "0A:0B:0C:0D:0E:0F",
            capabilities: BluetoothCapabilities.Classic));

        var models = manager.GetModelsForTesting();

        var audio = Assert.Single(models, model => model.Id == "container:CONTAINER-AUDIO");
        Assert.True(BluetoothDeviceFilterMatcher.Matches(audio, BluetoothDeviceFilter.Audio));
        var plain = Assert.Single(models, model => model.Id == "container:CONTAINER-PLAIN");
        Assert.False(BluetoothDeviceFilterMatcher.Matches(plain, BluetoothDeviceFilter.Audio));
        Assert.False(plain.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
    }

    [Fact]
    public async Task Merged_phone_reporting_audio_and_phone_categories_stays_a_smartphone()
    {
        await using var manager = new BluetoothDeviceManager();
        // Windows reports the audio category on the connected endpoint and the phone category on the
        // other endpoint of the same smartphone; the merged model must not be demoted to a speaker by
        // whichever endpoint happens to win the scalar fields.
        manager.ApplyObservationForTesting(Observation(
            "classic-audio",
            BluetoothTransport.Classic,
            "container-phone",
            "D0:11:22:33:44:55",
            capabilities: BluetoothCapabilities.Classic) with
        {
            Category = BluetoothDeviceCategory.Speaker,
            Categories = [BluetoothDeviceCategory.Speaker],
        });
        manager.ApplyObservationForTesting(Observation(
            "ble-phone",
            BluetoothTransport.LowEnergy,
            "container-phone",
            "D0:11:22:33:44:55",
            isConnected: false,
            capabilities: BluetoothCapabilities.Ble) with
        {
            Category = BluetoothDeviceCategory.Smartphone,
            Categories = [BluetoothDeviceCategory.Smartphone],
        });

        var model = Assert.Single(manager.GetModelsForTesting());

        Assert.Equal(BluetoothDeviceCategory.Smartphone, model.Category);
        Assert.True(BluetoothDeviceFilterMatcher.Matches(model, BluetoothDeviceFilter.Smartphones));
        Assert.True(BluetoothDeviceFilterMatcher.Matches(model, BluetoothDeviceFilter.Audio));
        Assert.True(model.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
        Assert.False(model.Capabilities.HasFlag(BluetoothCapabilities.PhoneCalls));
    }

    [Fact]
    public async Task Connected_observation_supplies_scalar_fields_without_changing_aggregate_state()
    {
        await using var manager = new BluetoothDeviceManager();
        var observedAt = DateTimeOffset.Parse("2026-09-01T12:00:00Z");
        var disconnectedClassic = Observation(
            "classic-endpoint",
            BluetoothTransport.Classic,
            "container-01",
            "00:11:22:33:44:55",
            isPaired: true,
            isConnected: false,
            capabilities: BluetoothCapabilities.Classic) with
        {
            Name = "Stale classic name",
            Manufacturer = "Stale vendor",
            Model = "Stale model",
            Category = BluetoothDeviceCategory.Other,
            ObservedAt = observedAt.AddMinutes(1),
        };
        var connectedBle = Observation(
            "ble-endpoint",
            BluetoothTransport.LowEnergy,
            "container-01",
            "AA:BB:CC:DD:EE:FF",
            isPaired: false,
            isConnected: true,
            capabilities: BluetoothCapabilities.Ble) with
        {
            Name = "Connected phone",
            Manufacturer = "Connected vendor",
            Model = "Connected model",
            Category = BluetoothDeviceCategory.Smartphone,
            ObservedAt = observedAt,
        };

        manager.ApplyObservationForTesting(disconnectedClassic);
        manager.ApplyObservationForTesting(connectedBle);

        var model = Assert.Single(manager.GetModelsForTesting());
        Assert.Equal("Connected phone", model.Name);
        Assert.Equal("Connected vendor", model.Manufacturer);
        Assert.Equal("Connected model", model.Model);
        Assert.Equal("AA:BB:CC:DD:EE:FF", model.Address);
        Assert.Equal(BluetoothDeviceCategory.Smartphone, model.Category);
        Assert.Equal(BluetoothTransport.DualMode, model.Transport);
        Assert.True(model.IsPaired);
        Assert.True(model.IsConnected);
        Assert.True(model.IsPresent);
        Assert.Equal(BluetoothCapabilities.Classic | BluetoothCapabilities.Ble, model.Capabilities);
        Assert.Contains(model.Endpoints, endpoint =>
            endpoint.Id == connectedBle.Id
            && endpoint.IsConnected == true
            && endpoint.IsPresent == true
            && endpoint.ObservedAt == observedAt);
    }

    [Fact]
    public async Task Scalar_provenance_uses_presence_transport_and_endpoint_id_and_ignores_the_last_update()
    {
        var observedAt = DateTimeOffset.Parse("2026-09-01T12:00:00Z");

        await AssertPreferredNameAsync(
            Observation("absent", BluetoothTransport.Classic, "present-case", null, isConnected: false) with
            {
                Name = "Absent newer",
                IsPresent = false,
                ObservedAt = observedAt.AddMinutes(1),
            },
            Observation("present", BluetoothTransport.LowEnergy, "present-case", null, isConnected: false) with
            {
                Name = "Present older",
                IsPresent = true,
                ObservedAt = observedAt,
            },
            "Present older");

        await AssertPreferredNameAsync(
            Observation("ble", BluetoothTransport.LowEnergy, "transport-case", null, isConnected: false) with
            {
                Name = "Low energy",
                ObservedAt = observedAt.AddMinutes(1),
            },
            Observation("classic", BluetoothTransport.Classic, "transport-case", null, isConnected: false) with
            {
                Name = "Classic",
                ObservedAt = observedAt,
            },
            "Classic");

        await AssertPreferredNameAsync(
            Observation("z-endpoint", BluetoothTransport.Classic, "id-case", null, isConnected: true) with
            {
                Name = "Z endpoint",
                ObservedAt = observedAt,
            },
            Observation("a-endpoint", BluetoothTransport.Classic, "id-case", null, isConnected: true) with
            {
                Name = "A endpoint",
                ObservedAt = observedAt,
            },
            "A endpoint");
    }

    [Fact]
    public async Task Partial_removal_emits_updated_with_same_logical_id_and_one_remaining_line()
    {
        await using var manager = new BluetoothDeviceManager();
        var classic = Observation("classic-endpoint", BluetoothTransport.Classic, "container-01", "001122334455");
        var ble = Observation("ble-endpoint", BluetoothTransport.LowEnergy, "container-01", "00-11-22-33-44-55");
        manager.ApplyObservationForTesting(classic);
        manager.ApplyObservationForTesting(ble);
        DrainChanges(manager, 2);

        manager.RemoveObservationForTesting(classic.Id, classic.Transport);

        var change = ReadChange(manager);
        var model = Assert.Single(manager.GetModelsForTesting());
        Assert.Equal(BluetoothDeviceChangeKind.Updated, change.Kind);
        Assert.Equal(classic.Id, change.EndpointId);
        Assert.Equal("container:CONTAINER-01", change.DeviceId);
        Assert.Equal(change.DeviceId, model.Id);
        Assert.Single(model.Endpoints);
        Assert.Equal(ble.Id, model.Endpoints[0].Id);
    }

    [Fact]
    public async Task Removing_the_final_endpoint_emits_removed_and_no_models()
    {
        await using var manager = new BluetoothDeviceManager();
        var classic = Observation("classic-endpoint", BluetoothTransport.Classic, "container-01", "001122334455");
        var ble = Observation("ble-endpoint", BluetoothTransport.LowEnergy, "container-01", "00-11-22-33-44-55");
        manager.ApplyObservationForTesting(classic);
        manager.ApplyObservationForTesting(ble);
        DrainChanges(manager, 2);
        manager.RemoveObservationForTesting(classic.Id, classic.Transport);
        _ = ReadChange(manager);

        manager.RemoveObservationForTesting(ble.Id, ble.Transport);

        var change = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Removed, change.Kind);
        Assert.Equal(ble.Id, change.EndpointId);
        Assert.Equal("container:CONTAINER-01", change.DeviceId);
        Assert.Empty(manager.GetModelsForTesting());
    }

    [Fact]
    public async Task Incomplete_update_keeps_logical_identity_for_same_endpoint()
    {
        await using var manager = new BluetoothDeviceManager();
        var original = Observation("endpoint", BluetoothTransport.Classic, "container-stable", "001122334455");
        manager.ApplyObservationForTesting(original);
        _ = ReadChange(manager);

        manager.ApplyObservationForTesting(original with
        {
            ContainerId = null,
            Address = null,
            Manufacturer = "Acme",
        });

        var updated = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Updated, updated.Kind);
        Assert.Equal("container:CONTAINER-STABLE", updated.DeviceId);
        Assert.NotNull(updated.Device);
        Assert.Equal(updated.DeviceId, updated.Device!.Id);
        var endpoint = Assert.Single(updated.Device.Endpoints);
        Assert.Equal(original.Id, endpoint.Id);
        Assert.Equal(original.Transport, endpoint.Transport);
        Assert.Equal(original.ContainerId, endpoint.ContainerId);
        Assert.Equal(original.Address, endpoint.Address);
        Assert.False(manager.TryReadChangeForTesting(out _));
    }

    [Fact]
    public async Task Incomplete_first_observation_promotes_metadata_without_changing_logical_identity()
    {
        await using var manager = new BluetoothDeviceManager();
        var incomplete = Observation("endpoint", BluetoothTransport.Classic, null, null) with
        {
            Name = "Provisional device",
        };
        manager.ApplyObservationForTesting(incomplete);

        var added = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Added, added.Kind);
        Assert.Equal("endpoint:Classic:endpoint", added.DeviceId);

        var complete = incomplete with
        {
            ContainerId = "container-promoted",
            Address = "00:11:22:33:44:55",
            Name = "Promoted device",
            Manufacturer = "Acme",
            Model = "Phone",
        };
        manager.ApplyObservationForTesting(complete);

        var updated = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Updated, updated.Kind);
        Assert.Equal(added.DeviceId, updated.DeviceId);
        Assert.NotNull(updated.Device);
        Assert.Equal(complete.ContainerId, updated.Device!.ContainerId);
        Assert.Equal(complete.Address, updated.Device.Address);
        Assert.Equal(complete.Name, updated.Device.Name);
        Assert.Equal(complete.Manufacturer, updated.Device.Manufacturer);
        Assert.Equal(complete.Model, updated.Device.Model);

        var model = Assert.Single(manager.GetModelsForTesting());
        Assert.Equal(added.DeviceId, model.Id);
        var endpoint = Assert.Single(model.Endpoints);
        Assert.Equal(complete.Id, endpoint.Id);
        Assert.Equal(complete.Transport, endpoint.Transport);
        Assert.Equal(complete.ContainerId, endpoint.ContainerId);
        Assert.Equal(complete.Address, endpoint.Address);
    }

    [Fact]
    public async Task Same_endpoint_id_on_different_transports_remains_separate_without_identity()
    {
        await using var manager = new BluetoothDeviceManager();
        var classic = Observation("shared-endpoint", BluetoothTransport.Classic, null, null);
        var ble = Observation("shared-endpoint", BluetoothTransport.LowEnergy, null, null);

        manager.ApplyObservationForTesting(classic);
        manager.ApplyObservationForTesting(ble);

        var models = manager.GetModelsForTesting();
        Assert.Equal(2, models.Count);
        Assert.Contains(models, model => model.Id == "endpoint:Classic:shared-endpoint");
        Assert.Contains(models, model => model.Id == "endpoint:LowEnergy:shared-endpoint");
        Assert.Equal(
            2,
            Enumerable.Range(0, 2)
                .Select(_ => ReadChange(manager).Kind)
                .Count(kind => kind == BluetoothDeviceChangeKind.Added));
    }

    [Fact]
    public async Task Conflicting_container_ids_with_same_address_remain_separate_models()
    {
        await using var manager = new BluetoothDeviceManager();
        var first = Observation("endpoint-a", BluetoothTransport.Classic, "container-a", "001122334455");
        var second = Observation("endpoint-b", BluetoothTransport.Classic, "container-b", "001122334455");

        manager.ApplyObservationForTesting(first);
        manager.ApplyObservationForTesting(second);

        var models = manager.GetModelsForTesting();
        Assert.Equal(2, models.Count);
        Assert.Contains(models, model => model.Id == "container:CONTAINER-A");
        Assert.Contains(models, model => model.Id == "container:CONTAINER-B");
        Assert.Equal(
            2,
            Enumerable.Range(0, 2)
                .Select(_ => ReadChange(manager).Kind)
                .Count(kind => kind == BluetoothDeviceChangeKind.Added));
    }

    [Fact]
    public async Task Endpoint_identity_change_emits_removed_old_then_added_new()
    {
        await using var manager = new BluetoothDeviceManager();
        var oldObservation = Observation("endpoint", BluetoothTransport.Classic, "container-old", "001122334455");
        var newObservation = oldObservation with
        {
            ContainerId = "container-new",
            Address = "AABBCCDDEEFF",
        };
        manager.ApplyObservationForTesting(oldObservation);
        _ = ReadChange(manager);

        manager.ApplyObservationForTesting(newObservation);

        var removed = ReadChange(manager);
        var added = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Removed, removed.Kind);
        Assert.Equal("container:CONTAINER-OLD", removed.DeviceId);
        Assert.Equal(BluetoothDeviceChangeKind.Added, added.Kind);
        Assert.Equal("container:CONTAINER-NEW", added.DeviceId);
        Assert.Single(manager.GetModelsForTesting());
        Assert.Equal(added.DeviceId, manager.GetModelsForTesting().Single().Id);
    }

    [Fact]
    public async Task Equal_names_without_identity_data_remain_separate_models()
    {
        await using var manager = new BluetoothDeviceManager();
        var first = Observation("endpoint-b", BluetoothTransport.Classic, null, null) with { Name = "Phone" };
        var second = Observation("endpoint-a", BluetoothTransport.Classic, null, null) with { Name = "Phone" };

        manager.ApplyObservationForTesting(first);
        manager.ApplyObservationForTesting(second);

        var models = manager.GetModelsForTesting();
        Assert.Equal(
            ["endpoint:Classic:endpoint-a", "endpoint:Classic:endpoint-b"],
            models.Select(model => model.Id));
        Assert.Equal(2, Enumerable.Range(0, 2).Select(_ => ReadChange(manager).Kind).Count(kind => kind == BluetoothDeviceChangeKind.Added));
    }

    [Fact]
    public async Task Observations_are_logged_as_added_then_updated_with_the_resolved_logical_key()
    {
        var logger = new RecordingLogger();
        await using var manager = new BluetoothDeviceManager(logger);
        var observation = Observation("endpoint", BluetoothTransport.Classic, "container-log", "001122334455");

        manager.ApplyObservationForTesting(observation);
        manager.ApplyObservationForTesting(observation with { IsConnected = false });

        // Each connection transition is logged as an activity event before the observation itself.
        Assert.Equal(
            ["Bluetooth.Device.Connected", "Bluetooth.Device.Added", "Bluetooth.Device.Disconnected", "Bluetooth.Device.Updated"],
            logger.EventNames("Bluetooth.Device."));
        var fields = logger.Fields("Bluetooth.Device.Updated");
        Assert.Equal("container:CONTAINER-LOG", fields["logicalKey"]);
        Assert.Equal("endpoint", fields["deviceId"]);
        Assert.Equal(false, fields["isConnected"]);
    }

    [Fact]
    public async Task An_observation_that_repeats_the_known_state_is_neither_published_nor_logged()
    {
        var logger = new RecordingLogger();
        await using var manager = new BluetoothDeviceManager(logger);
        var observation = Observation(
            "endpoint",
            BluetoothTransport.Classic,
            "container-same",
            "001122334455",
            services: ["RFCOMM"]);
        manager.ApplyObservationForTesting(observation);
        _ = ReadChange(manager);

        manager.ApplyObservationForTesting(observation with
        {
            ObservedAt = observation.ObservedAt.AddMinutes(1),
            Services = ["RFCOMM"],
        });

        Assert.False(manager.TryReadChangeForTesting(out _));
        Assert.Empty(logger.EventNames("Bluetooth.Device.Updated"));
        Assert.Single(manager.GetModelsForTesting());
    }

    [Fact]
    public async Task Connected_at_marks_only_a_connection_seen_by_this_process()
    {
        await using var manager = new BluetoothDeviceManager();
        var observation = Observation("endpoint", BluetoothTransport.Classic, "container-edge", "001122334455");
        DateTimeOffset? ConnectedAt() =>
            Assert.Single(Assert.Single(manager.GetModelsForTesting()).Endpoints).ConnectedAt;

        manager.ApplyObservationForTesting(observation);
        Assert.Null(ConnectedAt());

        manager.ApplyObservationForTesting(observation with { IsConnected = false });
        Assert.Null(ConnectedAt());

        manager.ApplyObservationForTesting(observation);
        var connectedAt = ConnectedAt();
        Assert.NotNull(connectedAt);

        manager.ApplyObservationForTesting(observation with { Name = "Renamed" });
        Assert.Equal(connectedAt, ConnectedAt());
    }

    [Fact]
    public async Task A_watcher_that_stops_after_the_enumeration_fails_the_subscription_and_restarts()
    {
        var watchers = new FakeWatchers();
        await using var manager = new BluetoothDeviceManager(null, watchers.Create);
        var phone = Observation("phone", BluetoothTransport.Classic, "container-phone", "001122334455");
        var headset = Observation("headset", BluetoothTransport.Classic, "container-headset", "AABBCCDDEEFF");

        var snapshot = manager.GetDevicesAsync(BluetoothDeviceFilter.All);
        watchers.Classic.RaiseAdded(phone);
        watchers.Classic.RaiseAdded(headset);
        watchers.CompleteEnumeration();
        Assert.Equal(2, (await snapshot.WaitAsync(Timeout)).Count);

        await using var changes = manager.WatchAsync().GetAsyncEnumerator();
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(Timeout));
        var waiting = changes.MoveNextAsync().AsTask();
        Assert.False(waiting.IsCompleted);

        // The Bluetooth service restarted: one watcher aborts long after the enumeration.
        var (firstClassic, firstBle) = (watchers.Classic, watchers.LowEnergy);
        firstClassic.Abort();

        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(Timeout));
        Assert.Equal(DeviceWatcherStatus.Stopped, firstBle.Status);

        // The next subscription starts new watchers. The headset was unpaired in between, so only the
        // new enumeration can tell that it is gone.
        await using var restarted = manager.WatchAsync().GetAsyncEnumerator();
        var next = restarted.MoveNextAsync().AsTask();
        Assert.NotSame(firstClassic, watchers.Classic);
        watchers.Classic.RaiseAdded(phone);
        watchers.CompleteEnumeration();

        Assert.True(await next.WaitAsync(Timeout));
        Assert.Equal(BluetoothDeviceChangeKind.Removed, restarted.Current.Kind);
        Assert.Equal("container:CONTAINER-HEADSET", restarted.Current.DeviceId);
        Assert.Equal(
            "container:CONTAINER-PHONE",
            Assert.Single(await manager.GetDevicesAsync(BluetoothDeviceFilter.All)).Id);
    }

    [Fact]
    public async Task Disposing_the_manager_completes_the_subscription_without_an_error()
    {
        var watchers = new FakeWatchers();
        var manager = new BluetoothDeviceManager(null, watchers.Create);
        await using var changes = manager.WatchAsync().GetAsyncEnumerator();
        var next = changes.MoveNextAsync().AsTask();
        watchers.CompleteEnumeration();

        await manager.DisposeAsync();

        Assert.False(await next.WaitAsync(Timeout));
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class FakeWatchers
    {
        public FakeWatcher Classic { get; private set; } = null!;
        public FakeWatcher LowEnergy { get; private set; } = null!;

        public IBluetoothEndpointWatcher Create(BluetoothTransport transport) =>
            transport == BluetoothTransport.Classic ? Classic = new FakeWatcher() : LowEnergy = new FakeWatcher();

        public void CompleteEnumeration()
        {
            Classic.CompleteEnumeration();
            LowEnergy.CompleteEnumeration();
        }
    }

    private sealed class FakeWatcher : IBluetoothEndpointWatcher
    {
        public event Action<string, Func<BluetoothDeviceObservation>>? Added;
        public event Action<string, Func<BluetoothDeviceObservation, BluetoothDeviceObservation>>? Updated
        {
            add { }
            remove { }
        }

        public event Action<string>? Removed
        {
            add { }
            remove { }
        }

        public event Action? EnumerationCompleted;
        public event Action? Stopped;

        public DeviceWatcherStatus Status { get; private set; } = DeviceWatcherStatus.Created;

        public void Start() => Status = DeviceWatcherStatus.Started;

        public void Stop() => End(DeviceWatcherStatus.Stopped);

        public void Abort() => End(DeviceWatcherStatus.Aborted);

        public void RaiseAdded(BluetoothDeviceObservation observation) => Added?.Invoke(observation.Id, () => observation);

        public void CompleteEnumeration()
        {
            Status = DeviceWatcherStatus.EnumerationCompleted;
            EnumerationCompleted?.Invoke();
        }

        private void End(DeviceWatcherStatus status)
        {
            Status = status;
            Stopped?.Invoke();
        }
    }

    [Fact]
    public async Task Identity_change_of_one_endpoint_keeps_the_old_group_updated_and_adds_the_new_group()
    {
        await using var manager = new BluetoothDeviceManager();
        var classic = Observation("classic-endpoint", BluetoothTransport.Classic, "container-old", "001122334455");
        var ble = Observation("ble-endpoint", BluetoothTransport.LowEnergy, "container-old", "00-11-22-33-44-55");
        manager.ApplyObservationForTesting(classic);
        manager.ApplyObservationForTesting(ble);
        DrainChanges(manager, 2);

        manager.ApplyObservationForTesting(ble with
        {
            ContainerId = "container-new",
            Address = "AABBCCDDEEFF",
        });

        var oldGroup = ReadChange(manager);
        var newGroup = ReadChange(manager);
        Assert.Equal(BluetoothDeviceChangeKind.Updated, oldGroup.Kind);
        Assert.Equal("container:CONTAINER-OLD", oldGroup.DeviceId);
        Assert.Equal(classic.Id, Assert.Single(oldGroup.Device!.Endpoints).Id);
        Assert.Equal(BluetoothDeviceChangeKind.Added, newGroup.Kind);
        Assert.Equal("container:CONTAINER-NEW", newGroup.DeviceId);
        Assert.Equal(ble.Id, Assert.Single(newGroup.Device!.Endpoints).Id);
        Assert.False(manager.TryReadChangeForTesting(out _));
        Assert.Equal(2, manager.GetModelsForTesting().Count);
    }

    private sealed class RecordingLogger : IWindowsDiagnosticLogger
    {
        private readonly List<(string Name, IReadOnlyDictionary<string, object?> Fields)> events = [];

        public IReadOnlyList<string> EventNames(string prefix) =>
            events.Where(item => item.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(item => item.Name).ToArray();

        public IReadOnlyDictionary<string, object?> Fields(string name) =>
            events.Last(item => item.Name == name).Fields;

        public void Trace(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public void Debug(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public void Warning(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public void Critical(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Record(eventName, fields);
        public IReadOnlyList<string> ReadRecent(int maxLines = 2000, bool redactSensitive = false) => [];
        public void Flush()
        {
        }

        private void Record(string eventName, IReadOnlyDictionary<string, object?>? fields) =>
            events.Add((eventName, fields ?? new Dictionary<string, object?>()));
    }

    private static async Task AssertPreferredNameAsync(
        BluetoothDeviceObservation first,
        BluetoothDeviceObservation second,
        string expectedName)
    {
        await using var manager = new BluetoothDeviceManager();
        manager.ApplyObservationForTesting(first);
        manager.ApplyObservationForTesting(second);

        Assert.Equal(expectedName, Assert.Single(manager.GetModelsForTesting()).Name);
    }

    private static BluetoothDeviceObservation Observation(
        string id,
        BluetoothTransport transport,
        string? containerId,
        string? address,
        bool isPaired = true,
        bool isConnected = true,
        BluetoothCapabilities capabilities = BluetoothCapabilities.None,
        IReadOnlyList<string>? services = null,
        IReadOnlyList<string>? profiles = null) => new()
        {
            Id = id,
            ContainerId = containerId,
            Name = "Device",
            Address = address,
            Transport = transport,
            Category = BluetoothDeviceCategory.Smartphone,
            IsPaired = isPaired,
            IsConnected = isConnected,
            IsPresent = true,
            Capabilities = capabilities,
            Services = services ?? [],
            Profiles = profiles ?? [],
        };

    private static BluetoothDeviceChange ReadChange(BluetoothDeviceManager manager)
    {
        Assert.True(manager.TryReadChangeForTesting(out var change));
        return change!;
    }

    private static void DrainChanges(BluetoothDeviceManager manager, int count)
    {
        for (var index = 0; index < count; index++)
        {
            _ = ReadChange(manager);
        }
    }
}
