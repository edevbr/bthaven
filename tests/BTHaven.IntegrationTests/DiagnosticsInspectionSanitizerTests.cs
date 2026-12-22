using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BTHaven.Core.Audio;
using BTHaven.Core.Battery;
using BTHaven.Core.Devices;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.IntegrationTests;

/// <summary>
/// Fixes the exact shape of the sanitized inspection payload (what leaves the machine in an export)
/// for a fully populated snapshot and for a snapshot with every optional value absent.
/// </summary>
public sealed partial class DiagnosticsInspectionSanitizerTests
{
    private static readonly DateTimeOffset Stamp = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] RawSentinels =
    [
        "raw-name", "raw-container", "raw-maker", "raw-model", "AA:BB:CC:DD:EE:FF", "raw-host",
        "raw-endpoint-id", "raw-endpoint-name", "raw-profile-device", "raw-rfcomm-device",
        "raw-rfcomm-name", "raw-user-description", "raw-message",
    ];

    [Fact]
    public void Full_snapshot_is_serialized_with_redacted_identity_and_free_text()
    {
        var json = Serialize(FullSnapshot());

        Assert.Equal(Lf(FullGolden), json);
        foreach (var sentinel in RawSentinels)
        {
            Assert.DoesNotContain(sentinel, json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Minimal_snapshot_omits_every_absent_optional_value_and_keeps_empty_collections()
    {
        var json = Serialize(MinimalSnapshot());

        Assert.Equal(Lf(MinimalGolden), json);
    }

    [Theory]
    [InlineData("System.Devices.Aep.DeviceName", true)]
    [InlineData("Address", true)]
    [InlineData("ContainerId", true)]
    [InlineData("Manufacturer", true)]
    [InlineData("ModelNumber", true)]
    [InlineData("FriendlyText", true)]
    [InlineData("SomeDeviceId", true)]
    [InlineData("ProtocolId", false)]
    [InlineData("ServiceId", false)]
    [InlineData("BatteryServiceUuid", false)]
    [InlineData("BatteryCharacteristicUuid", false)]
    [InlineData("BatteryDescriptorUuid", false)]
    [InlineData("SignalStrength", false)]
    public void Property_values_are_pseudonymized_only_for_sensitive_keys(string key, bool pseudonymized)
    {
        var snapshot = MinimalSnapshot() with
        {
            DeviceProperties =
            [
                new BluetoothObservedProperty
                {
                    Key = key,
                    Type = "String",
                    Value = "raw-value",
                    ObservedAt = Stamp,
                },
            ],
        };

        var json = Serialize(snapshot);

        using var document = JsonDocument.Parse(json);
        var value = document.RootElement.GetProperty("properties")[0].GetProperty("value").GetString();
        if (pseudonymized)
        {
            Assert.StartsWith("redacted:", value, StringComparison.Ordinal);
            Assert.DoesNotContain("raw-value", json, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("raw-value", value);
        }
    }

    private static string Serialize(BluetoothDeviceInspectionSnapshot snapshot)
    {
        var payload = DiagnosticsExporter.SanitizeInspection(snapshot, new DiagnosticPseudonymMap());
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        // Pseudonyms embed a per-map random token; keep the sequence number and drop the token.
        return Lf(PseudonymToken().Replace(json, "redacted:TOKEN:"));
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n");

    [GeneratedRegex("redacted:[0-9a-f]{32}:")]
    private static partial Regex PseudonymToken();

    private static BluetoothDeviceInspectionSnapshot MinimalSnapshot() => new()
    {
        DeviceId = "raw-device-id",
        Name = "raw-name",
        ObservedAt = Stamp,
    };

    private static BluetoothDeviceInspectionSnapshot FullSnapshot() => new()
    {
        DeviceId = "raw-device-id",
        Name = "raw-name",
        ContainerId = "raw-container",
        Manufacturer = "raw-maker",
        Model = "raw-model",
        Address = "AA:BB:CC:DD:EE:FF",
        ClassOfDevice = "0x240404",
        ConnectionStatus = "Connected",
        IsPaired = true,
        IsConnected = true,
        IsPresent = false,
        Rssi = -60,
        HostName = "raw-host",
        WasSecureConnectionUsedForPairing = true,
        Transport = BluetoothTransport.DualMode,
        ObservedAt = Stamp,
        DeviceProperties =
        [
            new BluetoothObservedProperty { Key = "ContainerId", Type = "Guid", Value = "raw-container", ObservedAt = Stamp, HResult = "0x1", Message = "raw-message" },
        ],
        Endpoints =
        [
            new BluetoothEndpointInspection
            {
                Id = "raw-endpoint-id",
                Kind = "Classic",
                Name = "raw-endpoint-name",
                Transport = BluetoothTransport.Classic,
                Source = "DeviceInformation",
                ContainerId = "raw-container",
                Address = "AA:BB:CC:DD:EE:FF",
                Manufacturer = "raw-maker",
                Model = "raw-model",
                Rssi = -61,
                IsPaired = true,
                IsConnected = false,
                IsPresent = true,
                ProtocolId = "{protocol}",
                Status = "Observed",
                ObservedAt = Stamp,
                Properties = [new BluetoothObservedProperty { Key = "Plain", Type = "String", Value = "visible", ObservedAt = Stamp }],
                HResult = "0x2",
                Message = "raw-message",
            },
        ],
        BatteryObservations =
        [
            new BluetoothBatteryObservation
            {
                Source = "GATT",
                Status = "Read",
                Percentage = 80,
                IsCharging = false,
                Confidence = BatteryConfidence.High,
                ObservedAt = Stamp,
                HResult = "0x3",
                Message = "raw-message",
            },
        ],
        ProfileObservations =
        [
            new BluetoothProfileObservation
            {
                Profile = "A2DP",
                Source = "Enumeration",
                Status = "Found",
                DeviceId = "raw-profile-device",
                ObservedAt = Stamp,
                HResult = "0x4",
                Message = "raw-message",
            },
        ],
        RemoteVolume = new RemoteVolumeStatus
        {
            Availability = RemoteVolumeAvailability.Available,
            Source = "AVRCP",
            Level = 0.5f,
            ObservedAt = Stamp,
            HResult = "0x5",
            Message = "raw-message",
        },
        GattServices =
        [
            new BluetoothGattServiceInspection
            {
                Uuid = "0000180f-0000-1000-8000-00805f9b34fb",
                AttributeHandle = 17,
                Status = "Success",
                ObservedAt = Stamp,
                HResult = "0x6",
                Message = "raw-message",
                Characteristics =
                [
                    new BluetoothGattCharacteristicInspection
                    {
                        Uuid = "00002a19-0000-1000-8000-00805f9b34fb",
                        AttributeHandle = 23,
                        Properties = "Read, Notify",
                        UserDescription = "raw-user-description",
                        Status = "Success",
                        DescriptorStatus = "Success",
                        ObservedAt = Stamp,
                        HResult = "0x7",
                        Message = "raw-message",
                        Descriptors =
                        [
                            new BluetoothGattDescriptorInspection
                            {
                                Uuid = "00002902-0000-1000-8000-00805f9b34fb",
                                AttributeHandle = 24,
                                ObservedAt = Stamp,
                                HResult = "0x8",
                                Message = "raw-message",
                            },
                        ],
                    },
                ],
            },
        ],
        RfcommServices =
        [
            new BluetoothRfcommServiceInspection
            {
                ServiceId = "0000111e-0000-1000-8000-00805f9b34fb",
                KnownName = "raw-rfcomm-name",
                DeviceId = "raw-rfcomm-device",
                Status = "Success",
                ObservedAt = Stamp,
                HResult = "0x9",
                Message = "raw-message",
            },
        ],
        Diagnostics =
        [
            new BluetoothInspectionDiagnostic
            {
                Operation = "inspect",
                Source = "Test",
                Status = "Failed",
                HResult = "0xA",
                ExceptionType = "System.Exception",
                Message = "raw-message",
                ObservedAt = Stamp,
            },
        ],
    };

    private const string FullGolden = """
{
  "deviceId": "redacted:TOKEN:1",
  "name": "\u003Credacted\u003E",
  "containerId": "redacted:TOKEN:2",
  "manufacturer": "\u003Credacted\u003E",
  "model": "\u003Credacted\u003E",
  "address": "\u003Credacted\u003E",
  "classOfDevice": "0x240404",
  "connectionStatus": "Connected",
  "paired": true,
  "connected": true,
  "present": false,
  "rssi": -60,
  "hostName": "\u003Credacted\u003E",
  "securePairing": true,
  "transport": "DualMode",
  "observedAt": "2026-10-01T12:00:00+00:00",
  "properties": [
    {
      "key": "ContainerId",
      "type": "Guid",
      "value": "redacted:TOKEN:2",
      "source": "DeviceInformation",
      "status": "Observed",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x1",
      "message": "\u003Credacted\u003E"
    }
  ],
  "endpoints": [
    {
      "id": "redacted:TOKEN:3",
      "kind": "Classic",
      "name": "\u003Credacted\u003E",
      "transport": "Classic",
      "source": "DeviceInformation",
      "containerId": "redacted:TOKEN:2",
      "address": "\u003Credacted\u003E",
      "manufacturer": "\u003Credacted\u003E",
      "model": "\u003Credacted\u003E",
      "rssi": -61,
      "paired": true,
      "connected": false,
      "present": true,
      "protocolId": "{protocol}",
      "status": "Observed",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x2",
      "message": "\u003Credacted\u003E",
      "properties": [
        {
          "key": "Plain",
          "type": "String",
          "value": "visible",
          "source": "DeviceInformation",
          "status": "Observed",
          "observedAt": "2026-10-01T12:00:00+00:00"
        }
      ]
    }
  ],
  "battery": [
    {
      "source": "GATT",
      "status": "Read",
      "percentage": 80,
      "charging": false,
      "confidence": "High",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x3",
      "message": "\u003Credacted\u003E"
    }
  ],
  "profiles": [
    {
      "profile": "A2DP",
      "source": "Enumeration",
      "status": "Found",
      "deviceId": "redacted:TOKEN:4",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x4",
      "message": "\u003Credacted\u003E"
    }
  ],
  "remoteVolume": {
    "availability": "Available",
    "source": "AVRCP",
    "level": 0.5,
    "observedAt": "2026-10-01T12:00:00+00:00",
    "hResult": "0x5",
    "message": "\u003Credacted\u003E"
  },
  "gatt": [
    {
      "uuid": "0000180f-0000-1000-8000-00805f9b34fb",
      "attributeHandle": 17,
      "status": "Success",
      "source": "BluetoothLE.GATT",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x6",
      "message": "\u003Credacted\u003E",
      "characteristics": [
        {
          "uuid": "00002a19-0000-1000-8000-00805f9b34fb",
          "attributeHandle": 23,
          "properties": "Read, Notify",
          "userDescription": "\u003Credacted\u003E",
          "status": "Success",
          "descriptorStatus": "Success",
          "source": "BluetoothLE.GATT",
          "observedAt": "2026-10-01T12:00:00+00:00",
          "hResult": "0x7",
          "message": "\u003Credacted\u003E",
          "descriptors": [
            {
              "uuid": "00002902-0000-1000-8000-00805f9b34fb",
              "attributeHandle": 24,
              "source": "BluetoothLE.GATT",
              "observedAt": "2026-10-01T12:00:00+00:00",
              "hResult": "0x8",
              "message": "\u003Credacted\u003E"
            }
          ]
        }
      ]
    }
  ],
  "rfcomm": [
    {
      "serviceId": "0000111e-0000-1000-8000-00805f9b34fb",
      "knownName": "\u003Credacted\u003E",
      "deviceId": "redacted:TOKEN:5",
      "source": "BluetoothClassic.RFCOMM",
      "status": "Success",
      "observedAt": "2026-10-01T12:00:00+00:00",
      "hResult": "0x9",
      "message": "\u003Credacted\u003E"
    }
  ],
  "diagnostics": [
    {
      "operation": "inspect",
      "source": "Test",
      "status": "Failed",
      "hResult": "0xA",
      "exceptionType": "System.Exception",
      "message": "\u003Credacted\u003E",
      "observedAt": "2026-10-01T12:00:00+00:00"
    }
  ]
}
""";

    private const string MinimalGolden = """
{
  "deviceId": "redacted:TOKEN:1",
  "name": "\u003Credacted\u003E",
  "address": "\u003Credacted\u003E",
  "transport": "Unknown",
  "observedAt": "2026-10-01T12:00:00+00:00",
  "properties": [],
  "endpoints": [],
  "battery": [],
  "profiles": [],
  "gatt": [],
  "rfcomm": [],
  "diagnostics": []
}
""";
}
