using BTHaven.Core.Devices;
using BTHaven.Windows.Bluetooth;

namespace BTHaven.IntegrationTests;

public sealed class BluetoothDeviceInspectorMatchingTests
{
    [Fact]
    public void Explicit_classic_and_ble_endpoint_ids_win_over_shared_container_id()
    {
        var model = new BluetoothDeviceModel
        {
            Id = "container:CONTAINER-01",
            ContainerId = "container-01",
            Name = "Phone",
            Address = "02:00:00:00:00:01",
            Transport = BluetoothTransport.DualMode,
            Endpoints =
            [
                new BluetoothEndpointReference
                {
                    Id = "classic-real-id",
                    Transport = BluetoothTransport.Classic,
                    ContainerId = "container-01",
                    Address = "02:00:00:00:00:01",
                },
                new BluetoothEndpointReference
                {
                    Id = "ble-real-id",
                    Transport = BluetoothTransport.LowEnergy,
                    ContainerId = "container-01",
                    Address = "02:00:00:00:00:01",
                },
            ],
        };
        var candidates = new[]
        {
            Candidate("classic-real-id", "Phone", "container-01", "02-00-00-00-00-01"),
            Candidate("ble-real-id", "Phone", "container-01", "02:00:00:00:00:01"),
            Candidate("unrelated-container-id", "Other interface", "container-01", "AA:BB:CC:DD:EE:FF"),
        };

        var result = BluetoothDeviceInspector.MatchCandidates(model, candidates);

        Assert.Equal(BluetoothInspectionMatchStatus.Matched, result.Status);
        Assert.Equal(2, result.Matches.Count);
        Assert.Contains(result.Matches, match => match.Id == "classic-real-id");
        Assert.Contains(result.Matches, match => match.Id == "ble-real-id");
    }

    [Fact]
    public void Equal_name_without_identity_or_endpoint_match_is_ambiguous()
    {
        var model = new BluetoothDeviceModel
        {
            Id = "endpoint:Unknown:logical-endpoint",
            Name = "Phone",
            Transport = BluetoothTransport.Unknown,
        };
        var candidates = new[]
        {
            Candidate("candidate-a", "Phone", null, null),
            Candidate("candidate-b", "Phone", null, null),
        };

        var result = BluetoothDeviceInspector.MatchCandidates(model, candidates);

        Assert.Equal(BluetoothInspectionMatchStatus.Ambiguous, result.Status);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public void Unique_name_remains_a_valid_last_resort_match()
    {
        var model = new BluetoothDeviceModel
        {
            Id = "endpoint:Unknown:logical-endpoint",
            Name = "Phone",
            Transport = BluetoothTransport.Unknown,
        };
        var candidates = new[]
        {
            Candidate("candidate-a", "Phone", null, null),
            Candidate("candidate-b", "Keyboard", null, null),
        };

        var result = BluetoothDeviceInspector.MatchCandidates(model, candidates);

        Assert.Equal(BluetoothInspectionMatchStatus.Matched, result.Status);
        Assert.Collection(result.Matches, match => Assert.Equal("candidate-a", match.Id));
    }

    private static BluetoothInspectionCandidate Candidate(
        string id,
        string name,
        string? containerId,
        string? address) => new(id, name, containerId, address);
}
