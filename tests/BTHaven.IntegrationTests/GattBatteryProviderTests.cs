using BTHaven.Core.Devices;
using BTHaven.Windows.Battery;

namespace BTHaven.IntegrationTests;

public sealed class GattBatteryProviderTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void Battery_level_parser_rejects_empty_and_out_of_range_values()
    {
        Assert.False(GattBatteryProvider.TryParseBatteryLevel(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(GattBatteryProvider.TryParseBatteryLevel(new byte[] { 101 }, out _));
        Assert.False(GattBatteryProvider.TryParseBatteryLevel(new byte[] { 255 }, out _));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Battery_level_parser_accepts_zero_and_one_hundred()
    {
        Assert.True(GattBatteryProvider.TryParseBatteryLevel(new byte[] { 0 }, out var empty));
        Assert.Equal(0, empty);
        Assert.True(GattBatteryProvider.TryParseBatteryLevel(new byte[] { 100 }, out var full));
        Assert.Equal(100, full);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_phone_connected_only_over_classic_is_never_queried_over_gatt()
    {
        var radio = new FakeRadio(level: 80);

        var state = await radio.Provider.GetBatteryAsync(Phone(classicConnected: true, bleConnected: false));

        Assert.Null(state.Percentage);
        Assert.Empty(radio.Reads);
        Assert.Empty(radio.Delays);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_settled_low_energy_link_is_read_without_waiting()
    {
        var radio = new FakeRadio(level: 80);

        var state = await radio.Provider.GetBatteryAsync(Phone(
            classicConnected: true,
            bleConnected: true,
            classicConnectedAt: DateTimeOffset.UtcNow.AddMinutes(-1)));

        Assert.Equal(80, state.Percentage);
        Assert.Equal(["ble"], radio.Reads);
        Assert.Empty(radio.Delays);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_device_that_just_connected_is_read_only_after_the_link_settles()
    {
        var radio = new FakeRadio(level: 80) { HoldDelays = true };
        using var cancellation = new CancellationTokenSource();

        // The Classic link carries the audio, so its connection is what the read has to wait for.
        var query = radio.Provider.GetBatteryAsync(
            Phone(classicConnected: true, bleConnected: true, classicConnectedAt: DateTimeOffset.UtcNow),
            cancellation.Token);

        Assert.InRange(Assert.Single(radio.Delays), TimeSpan.FromSeconds(10), GattBatteryProvider.ConnectionSettleDelay);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        Assert.Empty(radio.Reads);
    }

    private static BluetoothDeviceModel Phone(
        bool classicConnected,
        bool bleConnected,
        DateTimeOffset? classicConnectedAt = null) => new()
    {
        Id = "phone",
        Name = "Phone",
        IsConnected = classicConnected || bleConnected,
        IsPresent = true,
        Endpoints =
        [
            new BluetoothEndpointReference
            {
                Id = "classic",
                Transport = BluetoothTransport.Classic,
                IsConnected = classicConnected,
                ConnectedAt = classicConnectedAt,
            },
            new BluetoothEndpointReference { Id = "ble", Transport = BluetoothTransport.LowEnergy, IsConnected = bleConnected },
        ],
    };

    private sealed class FakeRadio
    {
        public FakeRadio(byte level)
        {
            Provider = new GattBatteryProvider(
                logger: null,
                (_, endpoint, _) =>
                {
                    Reads.Add(endpoint.Id);
                    return Task.FromResult<byte?>(level);
                },
                (duration, cancellationToken) =>
                {
                    Delays.Add(duration);
                    return HoldDelays ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
                });
        }

        public GattBatteryProvider Provider { get; }
        public List<string> Reads { get; } = [];
        public List<TimeSpan> Delays { get; } = [];
        public bool HoldDelays { get; init; }
    }
}
