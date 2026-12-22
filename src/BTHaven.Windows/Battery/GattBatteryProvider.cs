using System.Runtime.InteropServices.WindowsRuntime;
using BTHaven.Core.Battery;
using BTHaven.Core.Contracts;
using BTHaven.Core.Devices;
using BTHaven.Windows.Diagnostics;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation;

namespace BTHaven.Windows.Battery;

/// <summary>
/// Reads the standard GATT Battery Level over a Low Energy link that is already up. It never makes
/// Windows open one, and it stays off the radio right after a device connects, because that traffic
/// competes with the audio connection being established at the same moment.
/// </summary>
public sealed class GattBatteryProvider : IBatteryProvider
{
    /// <summary>Identificador gravado em <c>BatteryState.Source</c>; a interface o traduz para texto.</summary>
    public const string SourceName = "gatt-0x180f-0x2a19";

    internal static readonly TimeSpan ConnectionSettleDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly IWindowsDiagnosticLogger logger;
    private readonly Func<string, BluetoothEndpointReference, CancellationToken, Task<byte?>> readLevel;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public GattBatteryProvider(IWindowsDiagnosticLogger? logger = null)
        : this(logger, readLevel: null, delay: null)
    {
    }

    internal GattBatteryProvider(
        IWindowsDiagnosticLogger? logger,
        Func<string, BluetoothEndpointReference, CancellationToken, Task<byte?>>? readLevel,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        this.logger = logger ?? NullDiagnosticLogger.Instance;
        this.readLevel = readLevel ?? ReadLevelAsync;
        this.delay = delay ?? Task.Delay;
    }

    public string Name => SourceName;

    public async Task<BatteryState> GetBatteryAsync(
        BluetoothDeviceModel device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        cancellationToken.ThrowIfCancellationRequested();
        logger.Debug("Battery.Gatt.QueryStarted", new Dictionary<string, object?>
        {
            ["deviceId"] = device.Id,
            ["name"] = device.Name,
            ["serviceUuid"] = GattServiceUuids.Battery,
            ["characteristicUuid"] = GattCharacteristicUuids.BatteryLevel,
        });

        var endpoint = BluetoothEndpointSelection.SelectGatt(device);
        if (endpoint is null)
        {
            LogUnavailable(device.Id, "No connected Low Energy endpoint");
            return BatteryState.Unavailable(Name);
        }

        logger.Debug("Battery.Gatt.EndpointResolved", new Dictionary<string, object?>
        {
            ["deviceId"] = device.Id,
            ["endpointId"] = endpoint.Id,
            ["transport"] = endpoint.Transport.ToString(),
        });

        var settle = RemainingSettleTime(device, DateTimeOffset.UtcNow);
        if (settle > TimeSpan.Zero)
        {
            await delay(settle, cancellationToken).ConfigureAwait(false);
        }

        byte? level;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            level = await readLevel(device.Id, endpoint, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnavailable(device.Id, "The device did not answer in time");
            return BatteryState.Unavailable(Name);
        }

        if (level is null)
        {
            return BatteryState.Unavailable(Name);
        }

        logger.Info("Battery.Gatt.Report", new Dictionary<string, object?>
        {
            ["deviceId"] = device.Id,
            ["percentage"] = level,
        });
        return new BatteryState
        {
            Percentage = level,
            IsCharging = null,
            Source = Name,
            LastUpdated = DateTimeOffset.UtcNow,
            Confidence = BatteryConfidence.High,
        };
    }

    // Any endpoint counts: the audio connection being protected runs over Classic, not over LE.
    private static TimeSpan RemainingSettleTime(BluetoothDeviceModel device, DateTimeOffset now)
    {
        var connectedAt = device.Endpoints
            .Where(endpoint => endpoint.IsConnected == true)
            .Max(endpoint => endpoint.ConnectedAt);
        var elapsed = now - connectedAt;
        return elapsed >= TimeSpan.Zero && elapsed < ConnectionSettleDelay
            ? ConnectionSettleDelay - elapsed.Value
            : TimeSpan.Zero;
    }

    private async Task<byte?> ReadLevelAsync(
        string deviceId,
        BluetoothEndpointReference endpoint,
        CancellationToken cancellationToken)
    {
        BluetoothLEDevice? bluetoothDevice = null;
        IReadOnlyList<GattDeviceService> services = [];
        try
        {
            bluetoothDevice = await RunAsync(BluetoothLEDevice.FromIdAsync(endpoint.Id), cancellationToken).ConfigureAwait(false);
            // The link can drop between the observation and the read, and any GATT call would reopen it.
            if (bluetoothDevice?.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                LogUnavailable(deviceId, bluetoothDevice is null
                    ? "BluetoothLEDevice.FromIdAsync returned null"
                    : "The Low Energy link is down");
                return null;
            }

            services = await GetServicesAsync(deviceId, bluetoothDevice, BluetoothCacheMode.Cached, cancellationToken).ConfigureAwait(false);
            if (services.Count == 0)
            {
                services = await GetServicesAsync(deviceId, bluetoothDevice, BluetoothCacheMode.Uncached, cancellationToken).ConfigureAwait(false);
            }

            if (services.Count == 0)
            {
                LogUnavailable(deviceId, "Battery Service was not returned");
                return null;
            }

            foreach (var service in services)
            {
                var characteristics = await GetCharacteristicsAsync(deviceId, service, BluetoothCacheMode.Cached, cancellationToken).ConfigureAwait(false);
                if (characteristics.Count == 0)
                {
                    characteristics = await GetCharacteristicsAsync(deviceId, service, BluetoothCacheMode.Uncached, cancellationToken).ConfigureAwait(false);
                }

                foreach (var characteristic in characteristics)
                {
                    // Only discovery uses the cache: a cached value would be an old level shown as current.
                    var readResult = await RunAsync(characteristic.ReadValueAsync(BluetoothCacheMode.Uncached), cancellationToken).ConfigureAwait(false);
                    logger.Debug("Battery.Gatt.ReadResult", new Dictionary<string, object?>
                    {
                        ["deviceId"] = deviceId,
                        ["status"] = readResult.Status.ToString(),
                        ["valueLength"] = readResult.Value?.Length,
                    });
                    if (readResult.Status == GattCommunicationStatus.Success
                        && TryParseBatteryLevel(readResult.Value?.ToArray(), out var level))
                    {
                        return level;
                    }
                }
            }

            LogUnavailable(deviceId, "Battery Level characteristic did not return a usable value");
            return null;
        }
        finally
        {
            foreach (var service in services)
            {
                service.Dispose();
            }

            bluetoothDevice?.Dispose();
        }
    }

    private async Task<IReadOnlyList<GattDeviceService>> GetServicesAsync(
        string deviceId,
        BluetoothLEDevice bluetoothDevice,
        BluetoothCacheMode cacheMode,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            bluetoothDevice.GetGattServicesForUuidAsync(GattServiceUuids.Battery, cacheMode),
            cancellationToken).ConfigureAwait(false);
        logger.Debug("Battery.Gatt.ServiceQuery", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["cacheMode"] = cacheMode.ToString(),
            ["status"] = result.Status.ToString(),
            ["count"] = result.Services.Count,
        });
        return result.Status == GattCommunicationStatus.Success ? result.Services : [];
    }

    private async Task<IReadOnlyList<GattCharacteristic>> GetCharacteristicsAsync(
        string deviceId,
        GattDeviceService service,
        BluetoothCacheMode cacheMode,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, cacheMode),
            cancellationToken).ConfigureAwait(false);
        logger.Debug("Battery.Gatt.CharacteristicQuery", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["serviceUuid"] = service.Uuid,
            ["cacheMode"] = cacheMode.ToString(),
            ["status"] = result.Status.ToString(),
            ["count"] = result.Characteristics.Count,
        });
        return result.Status == GattCommunicationStatus.Success ? result.Characteristics : [];
    }

    // AsTask asks Windows to cancel, but its task only ends when the operation does. WaitAsync
    // releases the caller even when the Bluetooth stack ignores the request.
    private static Task<T> RunAsync<T>(IAsyncOperation<T> operation, CancellationToken cancellationToken) =>
        operation.AsTask(cancellationToken).WaitAsync(cancellationToken);

    private void LogUnavailable(string deviceId, string reason) =>
        logger.Info("Battery.Gatt.Unavailable", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["reason"] = reason,
        });

    internal static bool TryParseBatteryLevel(ReadOnlySpan<byte> value, out byte level)
    {
        level = value.IsEmpty ? byte.MaxValue : value[0];
        if (level <= 100)
        {
            return true;
        }

        level = 0;
        return false;
    }
}
