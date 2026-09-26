using BTHaven.Core.Audio;
using BTHaven.Core.Contracts;
using BTHaven.Windows.Diagnostics;
using NAudio.CoreAudioApi;

namespace BTHaven.Windows.Audio;

public sealed class AudioEndpointManager : IAudioEndpointService
{
    private readonly IWindowsDiagnosticLogger logger;

    public AudioEndpointManager(IWindowsDiagnosticLogger? logger = null)
    {
        this.logger = logger ?? NullDiagnosticLogger.Instance;
    }

    internal static Role GetDefaultRole(AudioEndpointDirection direction) =>
        direction == AudioEndpointDirection.Render ? Role.Multimedia : Role.Communications;

    public Task<IReadOnlyList<AudioEndpointModel>> GetEndpointsAsync(
        AudioEndpointDirection direction,
        CancellationToken cancellationToken = default)
    {
        // Core Audio enumeration is synchronous COM work. Callers await this from the UI thread, so
        // it runs on a worker thread; every COM object is created and disposed inside the delegate,
        // so no apartment-affine reference can cross a thread boundary and the returned models stay
        // plain records.
        return Task.Run<IReadOnlyList<AudioEndpointModel>>(
            () => EnumerateEndpoints(direction, cancellationToken),
            cancellationToken);
    }

    private IReadOnlyList<AudioEndpointModel> EnumerateEndpoints(
        AudioEndpointDirection direction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dataFlow = direction == AudioEndpointDirection.Render ? DataFlow.Render : DataFlow.Capture;
        logger.Info("Audio.Endpoints.EnumerationStarted", new Dictionary<string, object?>
        {
            ["direction"] = direction.ToString(),
            ["dataFlow"] = dataFlow.ToString(),
        });

        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(dataFlow, GetDefaultRole(direction));
            defaultId = defaultDevice.ID;
            logger.Info("Audio.DefaultEndpoint.Observed", new Dictionary<string, object?>
            {
                ["direction"] = direction.ToString(),
                ["endpointId"] = defaultDevice.ID,
                ["name"] = defaultDevice.FriendlyName,
            });
        }
        catch (Exception exception)
        {
            logger.Error("Audio.DefaultEndpoint.Unavailable", exception, new Dictionary<string, object?>
            {
                ["direction"] = direction.ToString(),
            });
        }

        // Core Audio calls cannot be interrupted, so cancellation arriving during them is observed
        // immediately afterwards - outside the swallow-all catch above, which must not turn it into a
        // successful partial result.
        cancellationToken.ThrowIfCancellationRequested();

        var endpoints = new List<AudioEndpointModel>();
        try
        {
            var nativeDevices = enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var nativeDevice in nativeDevices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (nativeDevice)
                {
                    var endpoint = new AudioEndpointModel
                    {
                        Id = nativeDevice.ID,
                        Name = nativeDevice.FriendlyName,
                        Direction = direction,
                        IsDefault = string.Equals(nativeDevice.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                        IsActive = nativeDevice.State == DeviceState.Active,
                        Format = TryGetMixFormat(nativeDevice),
                    };
                    endpoints.Add(endpoint);
                    logger.Debug("Audio.Endpoint.Observed", new Dictionary<string, object?>
                    {
                        ["direction"] = endpoint.Direction.ToString(),
                        ["endpointId"] = endpoint.Id,
                        ["name"] = endpoint.Name,
                        ["isDefault"] = endpoint.IsDefault,
                        ["isActive"] = endpoint.IsActive,
                        ["format"] = endpoint.Format,
                    });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("Audio.Endpoints.EnumerationFailed", exception, new Dictionary<string, object?>
            {
                ["direction"] = direction.ToString(),
            });
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        logger.Info("Audio.Endpoints.Enumerated", new Dictionary<string, object?>
        {
            ["direction"] = direction.ToString(),
            ["count"] = endpoints.Count,
            ["defaultFound"] = defaultId is not null,
        });
        return endpoints;
    }

    private string? TryGetMixFormat(MMDevice device)
    {
        try
        {
            var format = device.AudioClient.MixFormat;
            return $"{format.SampleRate}Hz/{format.Channels}ch/{format.Encoding}";
        }
        catch (Exception exception)
        {
            logger.Error("Audio.Endpoint.MixFormatUnavailable", exception, new Dictionary<string, object?>
            {
                ["deviceId"] = device.ID,
                ["friendlyName"] = device.FriendlyName,
            });
            return null;
        }
    }
}
