using BTHaven.Core.Devices;
using BTHaven.Windows.Battery;
using Windows.Devices.Enumeration;

namespace BTHaven.IntegrationTests;

public sealed class WindowsDevicePropertiesBatteryProviderTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void Endpoint_lookup_asks_for_association_endpoints()
    {
        // Regressao: sem este kind o endpoint (um AEP) nunca era encontrado e a bateria nunca
        // era lida, mesmo com o dispositivo pareado e presente.
        Assert.Equal(
            DeviceInformationKind.AssociationEndpoint,
            WindowsDevicePropertiesBatteryProvider.EndpointKind);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Device_without_endpoint_references_is_unavailable_without_touching_windows()
    {
        var provider = new WindowsDevicePropertiesBatteryProvider();
        var device = new BluetoothDeviceModel
        {
            Id = "d",
            Name = "Sem endpoint",
            Endpoints = [],
        };

        var state = await provider.GetBatteryAsync(device);

        Assert.Null(state.Percentage);
        Assert.Null(state.IsCharging);
        Assert.Equal(WindowsDevicePropertiesBatteryProvider.SourceName, state.Source);
    }
}
