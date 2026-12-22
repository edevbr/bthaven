using BTHaven.Core.Devices;

namespace BTHaven.Core.Tests;

public sealed class BluetoothDeviceProjectionTests
{
    [Fact]
    public void Projection_preserves_independent_paired_connected_present_states()
    {
        var observedAt = DateTimeOffset.Parse("2026-08-30T19:00:00Z");
        var observation = new BluetoothDeviceObservation
        {
            Id = "endpoint-id",
            ContainerId = "container-id",
            Name = "Test phone",
            Manufacturer = "Test vendor",
            Model = "Test model",
            Address = "00:11:22:33:44:55",
            Transport = BluetoothTransport.DualMode,
            IsPaired = true,
            IsConnected = false,
            IsPresent = true,
            Rssi = -42,
            Categories = [BluetoothDeviceCategory.Smartphone],
            Capabilities = BluetoothCapabilities.Classic | BluetoothCapabilities.Ble,
            ObservedAt = observedAt,
        };

        var model = BluetoothDeviceProjection.ToModel(observation);

        Assert.Equal("container:CONTAINER-ID", model.Id);
        Assert.Equal("container-id", model.ContainerId);
        Assert.Collection(
            model.Endpoints,
            endpoint =>
            {
                Assert.Equal("endpoint-id", endpoint.Id);
                Assert.Equal(BluetoothTransport.DualMode, endpoint.Transport);
                Assert.Equal("container-id", endpoint.ContainerId);
                Assert.False(endpoint.IsConnected);
                Assert.True(endpoint.IsPresent);
                Assert.Equal(observedAt, endpoint.ObservedAt);
            });
        Assert.True(model.IsPaired);
        Assert.False(model.IsConnected);
        Assert.True(model.IsPresent);
        Assert.Equal(BluetoothTransport.DualMode, model.Transport);
        Assert.Equal(BluetoothDeviceCategory.Smartphone, model.Category);
        Assert.Equal(observedAt, model.LastUpdated);
    }

    [Fact]
    public void Dual_mode_device_matches_both_transport_filters()
    {
        var device = new BluetoothDeviceModel
        {
            Id = "dual-mode",
            Name = "Dual mode",
            Transport = BluetoothTransport.DualMode,
        };

        Assert.True(BluetoothDeviceFilterMatcher.Matches(device, BluetoothDeviceFilter.Ble));
        Assert.True(BluetoothDeviceFilterMatcher.Matches(device, BluetoothDeviceFilter.Classic));
    }

    [Fact]
    public void Paired_filter_does_not_include_a_disconnected_unpaired_device()
    {
        var device = new BluetoothDeviceModel
        {
            Id = "unpaired",
            Name = "Not paired",
            IsPaired = false,
            IsConnected = false,
            IsPresent = true,
        };

        Assert.False(BluetoothDeviceFilterMatcher.Matches(device, BluetoothDeviceFilter.Paired));
        Assert.False(BluetoothDeviceFilterMatcher.Matches(device, BluetoothDeviceFilter.Connected));
    }

    [Fact]
    public void Audio_filter_matches_a_device_when_windows_reported_an_audio_category()
    {
        // Categories carries the System.Devices.Aep.Category evidence the Windows adapter observed.
        var headset = BluetoothDeviceProjection.ToModel(Observation(
            "classic-endpoint",
            "WH-1000XM4",
            BluetoothTransport.Classic,
            BluetoothDeviceCategory.Unknown,
            [BluetoothDeviceCategory.Headphones],
            BluetoothCapabilities.Classic));
        var mouse = BluetoothDeviceProjection.ToModel(Observation(
            "ble-endpoint",
            "MX Master 3",
            BluetoothTransport.LowEnergy,
            BluetoothDeviceCategory.Mouse,
            [BluetoothDeviceCategory.Mouse],
            BluetoothCapabilities.Ble));

        Assert.True(headset.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
        Assert.True(BluetoothDeviceFilterMatcher.Matches(headset, BluetoothDeviceFilter.Audio));
        Assert.False(BluetoothDeviceFilterMatcher.Matches(mouse, BluetoothDeviceFilter.Audio));
        Assert.True(BluetoothDeviceFilterMatcher.Matches(mouse, BluetoothDeviceFilter.Peripherals));
    }

    [Fact]
    public void Audio_filter_ignores_a_category_derived_only_from_the_device_name()
    {
        // The adapter falls back to parsing the device name when Windows exposes no category.
        // That guess must not widen the Audio filter.
        var guessed = BluetoothDeviceProjection.ToModel(Observation(
            "classic-endpoint",
            "Headset earbud speaker audio device",
            BluetoothTransport.Classic,
            BluetoothDeviceCategory.Headphones,
            [],
            BluetoothCapabilities.Classic));

        Assert.False(guessed.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
        Assert.False(BluetoothDeviceFilterMatcher.Matches(guessed, BluetoothDeviceFilter.Audio));
    }

    [Fact]
    public void Phone_calls_is_never_inferred_from_observed_categories()
    {
        var phone = BluetoothDeviceProjection.ToModel(Observation(
            "classic-endpoint",
            "Phone",
            BluetoothTransport.Classic,
            BluetoothDeviceCategory.Smartphone,
            [BluetoothDeviceCategory.Smartphone, BluetoothDeviceCategory.Headphones],
            BluetoothCapabilities.Classic));

        Assert.True(phone.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
        Assert.False(phone.Capabilities.HasFlag(BluetoothCapabilities.PhoneCalls));
    }

    [Theory]
    [InlineData(BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Smartphone, BluetoothDeviceCategory.Headphones)]
    [InlineData(BluetoothDeviceCategory.Headphones, BluetoothDeviceCategory.Smartphone, BluetoothDeviceCategory.Speaker)]
    [InlineData(BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Headphones, BluetoothDeviceCategory.Smartphone)]
    public void Primary_category_prefers_observed_phone_evidence_over_audio_categories(
        BluetoothDeviceCategory first,
        BluetoothDeviceCategory second,
        BluetoothDeviceCategory third)
    {
        // Windows reports every applicable AEP category and its order is not a precedence. A
        // smartphone that also advertises audio must stay a smartphone for the filter and the
        // HFP gate, whatever position the audio category takes in the reported list.
        Assert.Equal(
            BluetoothDeviceCategory.Smartphone,
            BluetoothDeviceProjection.SelectPrimaryCategory([first, second, third]));
    }

    [Fact]
    public void Projection_resolves_a_multi_category_phone_without_inventing_phone_calls()
    {
        // The scalar field may be a single category the adapter resolved first; the reported list is
        // evidence and outranks it, so the phone does not lose its category to the audio wording.
        var phone = BluetoothDeviceProjection.ToModel(Observation(
            "classic-endpoint",
            "Phone",
            BluetoothTransport.Classic,
            BluetoothDeviceCategory.Speaker,
            [BluetoothDeviceCategory.Speaker, BluetoothDeviceCategory.Smartphone],
            BluetoothCapabilities.Classic));

        Assert.Equal(BluetoothDeviceCategory.Smartphone, phone.Category);
        Assert.True(BluetoothDeviceFilterMatcher.Matches(phone, BluetoothDeviceFilter.Smartphones));
        Assert.True(phone.Capabilities.HasFlag(BluetoothCapabilities.MediaAudio));
        Assert.True(BluetoothDeviceFilterMatcher.Matches(phone, BluetoothDeviceFilter.Audio));
        Assert.False(phone.Capabilities.HasFlag(BluetoothCapabilities.PhoneCalls));
    }

    [Fact]
    public void Gatt_selection_uses_a_real_low_energy_endpoint_instead_of_logical_id()
    {
        var device = new BluetoothDeviceModel
        {
            Id = "container:PHONE",
            Name = "Phone",
            Endpoints =
            [
                new BluetoothEndpointReference { Id = "classic-endpoint", Transport = BluetoothTransport.Classic, IsConnected = true },
                new BluetoothEndpointReference { Id = "dual-endpoint", Transport = BluetoothTransport.DualMode, IsConnected = true },
                new BluetoothEndpointReference { Id = "a-ble-disconnected", Transport = BluetoothTransport.LowEnergy, IsConnected = false },
                new BluetoothEndpointReference { Id = "a-ble-unknown", Transport = BluetoothTransport.LowEnergy },
                new BluetoothEndpointReference { Id = "ble-endpoint", Transport = BluetoothTransport.LowEnergy, IsConnected = true },
                new BluetoothEndpointReference { Id = string.Empty, Transport = BluetoothTransport.LowEnergy, IsConnected = true },
            ],
        };

        var endpoint = BluetoothEndpointSelection.SelectGatt(device);

        Assert.NotNull(endpoint);
        Assert.Equal("ble-endpoint", endpoint!.Id);
        Assert.NotEqual(device.Id, endpoint.Id);
    }

    [Fact]
    public void Battery_property_selection_orders_real_endpoint_ids_deterministically()
    {
        var device = new BluetoothDeviceModel
        {
            Id = "container:PHONE",
            Name = "Phone",
            Endpoints =
            [
                new BluetoothEndpointReference { Id = "z-classic", Transport = BluetoothTransport.Classic },
                new BluetoothEndpointReference { Id = "b-dual", Transport = BluetoothTransport.DualMode },
                new BluetoothEndpointReference { Id = "a-low", Transport = BluetoothTransport.LowEnergy },
                new BluetoothEndpointReference { Id = " ", Transport = BluetoothTransport.LowEnergy },
            ],
        };

        var endpointIds = BluetoothEndpointSelection.SelectBatteryPropertyEndpoints(device)
            .Select(endpoint => endpoint.Id)
            .ToArray();

        Assert.Equal(["a-low", "b-dual", "z-classic"], endpointIds);
        Assert.DoesNotContain(device.Id, endpointIds);
    }

    private static BluetoothDeviceObservation Observation(
        string id,
        string name,
        BluetoothTransport transport,
        BluetoothDeviceCategory category,
        IReadOnlyList<BluetoothDeviceCategory> categories,
        BluetoothCapabilities capabilities) => new()
        {
            Id = id,
            Name = name,
            Transport = transport,
            Category = category,
            Categories = categories,
            IsPaired = true,
            IsPresent = true,
            Capabilities = capabilities,
        };
}
