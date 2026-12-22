using BTHaven.Core.Audio;
using BTHaven.Windows.Audio;

namespace BTHaven.IntegrationTests;

public sealed class WindowsAudioServicesSmokeTests
{
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("RequiresHardware", "Audio")]
    public async Task Endpoint_manager_returns_unique_render_and_capture_endpoints()
    {
        var manager = new AudioEndpointManager();

        var render = await manager.GetEndpointsAsync(AudioEndpointDirection.Render);
        var capture = await manager.GetEndpointsAsync(AudioEndpointDirection.Capture);
        Assert.True(
            render.Count > 0,
            "Active render audio hardware endpoint required.");
        Assert.True(
            capture.Count > 0,
            "Active capture audio hardware endpoint required.");

        Assert.Equal(render.Count, render.Select(endpoint => endpoint.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(capture.Count, capture.Select(endpoint => endpoint.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A2dp_service_starts_disabled_without_claiming_a_connection()
    {
        await using var service = new A2dpSinkService();

        Assert.False(service.IsEnabled);
        Assert.Null(service.DeviceId);
        Assert.Equal(MediaAudioSinkState.Disabled, service.GetConnectionState());

    }

    [A2dpHardwareFact]
    [Trait("Category", "Integration")]
    [Trait("RequiresHardware", "BluetoothAudio")]
    public async Task A2dp_service_opens_the_selected_windows_remote_audio_target()
    {
        var targetId = Environment.GetEnvironmentVariable(A2dpHardwareFactAttribute.TargetVariable)!;
        await using var service = new A2dpSinkService();
        var targets = await service.GetAvailableDevicesAsync();
        Assert.Contains(targets, target => string.Equals(target.Id, targetId, StringComparison.OrdinalIgnoreCase));

        var opened = await service.ConnectAsync(targetId);
        try
        {
            Assert.True(opened);
            Assert.Equal(MediaAudioSinkState.Opened, service.State);
        }
        finally
        {
            await service.DisconnectAsync();
        }
    }

    // Opening A2DP from a test can steal the audio of a running BTHaven, so it takes an explicit opt-in.
    private sealed class A2dpHardwareFactAttribute : FactAttribute
    {
        public const string TargetVariable = "BTHAVEN_A2DP_TARGET";

        public A2dpHardwareFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BTHAVEN_HARDWARE_TESTS") != "1" ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TargetVariable)))
            {
                Skip = $"Opens a real A2DP connection; set BTHAVEN_HARDWARE_TESTS=1 and {TargetVariable}=<device id>.";
            }
        }
    }
}
