using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BTHaven.Core.Audio;
using BTHaven.Core.Contracts;
using BTHaven.Core.Devices;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Bluetooth;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.IntegrationTests;


public sealed class DiagnosticsExporterTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_creates_a_local_redacted_zip_without_audio_payloads()
    {
        await using var devices = new BluetoothDeviceManager();
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(root, "exports");
        Directory.CreateDirectory(root);
        try
        {
            var exporter = new DiagnosticsExporter(
                devices,
                new AudioEndpointManager(NullDiagnosticLogger.Instance),
                NullDiagnosticLogger.Instance,
                new BluetoothDeviceInspector(NullDiagnosticLogger.Instance),
                outputDirectory: exportDirectory);

            var path = await exporter.ExportAsync();
            try
            {
                Assert.True(File.Exists(path));
                using var archive = ZipFile.OpenRead(path);
                Assert.Contains(archive.Entries, entry => entry.FullName == "diagnostics.json");
                Assert.Contains(archive.Entries, entry => entry.FullName == "logs.jsonl");
                Assert.Contains(archive.Entries, entry => entry.FullName == "README.txt");
                Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("audio", StringComparison.OrdinalIgnoreCase));

                var jsonEntry = archive.GetEntry("diagnostics.json");
                Assert.NotNull(jsonEntry);
                using var reader = new StreamReader(jsonEntry!.Open(), Encoding.UTF8);
                var json = await reader.ReadToEndAsync();
                Assert.Contains("redacted", json, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("\"inspections\"", json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("audioBuffer", json, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_uses_injected_directory_and_allocates_distinct_paths_concurrently()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(root, "exports");
        var logDirectory = Path.Combine(root, "logs");
        Directory.CreateDirectory(root);
        try
        {
            using var logger = new TraceDiagnosticLogger(logDirectory);
            var exporter = new DiagnosticsExporter(
                new StubDeviceService(),
                new StubEndpointService(),
                logger,
                outputDirectory: exportDirectory);

            var paths = await Task.WhenAll(exporter.ExportAsync(), exporter.ExportAsync());

            Assert.Equal(2, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(paths, path =>
            {
                Assert.True(File.Exists(path));
                Assert.Equal(
                    Path.GetFullPath(exportDirectory),
                    Path.GetDirectoryName(Path.GetFullPath(path)),
                    StringComparer.OrdinalIgnoreCase);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_redacts_exception_message_and_stack_trace_but_keeps_type_and_hresult()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(root, "exports");
        var logDirectory = Path.Combine(root, "logs");
        Directory.CreateDirectory(root);
        const string deviceId = "device-sensitive-456";
        const string deviceName = "Kitchen Speaker";
        try
        {
            using var logger = new TraceDiagnosticLogger(logDirectory);
            logger.Error("Test.SensitiveError", new InvalidOperationException($"deviceId={deviceId}; name={deviceName}"));
            var exporter = new DiagnosticsExporter(
                new StubDeviceService(),
                new StubEndpointService(),
                logger,
                outputDirectory: exportDirectory);

            var path = await exporter.ExportAsync();
            try
            {
                using var archive = ZipFile.OpenRead(path);
                var logsEntry = archive.GetEntry("logs.jsonl");
                Assert.NotNull(logsEntry);
                using var reader = new StreamReader(logsEntry!.Open(), Encoding.UTF8);
                var logs = await reader.ReadToEndAsync();

                Assert.DoesNotContain(deviceId, logs, StringComparison.Ordinal);
                Assert.DoesNotContain(deviceName, logs, StringComparison.Ordinal);
                Assert.Contains("[REDACTED]", logs, StringComparison.Ordinal);
                Assert.Contains("InvalidOperationException", logs, StringComparison.Ordinal);
                Assert.Contains("hResult", logs, StringComparison.Ordinal);
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_and_read_redact_endpoint_identity_fields_but_keep_exception_metadata()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(root, "exports");
        var logDirectory = Path.Combine(root, "logs");
        Directory.CreateDirectory(root);
        var rawValues = new[]
        {
            "raw-id",
            "raw-logical-key",
            "raw-logical-device-id",
            "raw-selector",
            "raw-endpoint-id",
            "raw-ble-id",
            "raw-transport-device-id",
            "raw-a2dp-device-id",
            "raw-device-instance-id",
        };
        try
        {
            using var logger = new TraceDiagnosticLogger(logDirectory);
            logger.Info("Test.SensitiveEndpointFields", new Dictionary<string, object?>
            {
                ["id"] = rawValues[0],
                ["logicalKey"] = rawValues[1],
                ["logicalDeviceId"] = rawValues[2],
                ["selector"] = rawValues[3],
                ["endpointId"] = rawValues[4],
                ["bleId"] = rawValues[5],
                ["transportDeviceId"] = rawValues[6],
                ["a2dpDeviceId"] = rawValues[7],
                ["deviceInstanceId"] = rawValues[8],
                ["exceptionType"] = "InvalidOperationException",
                ["hResult"] = "0x80070005",
            });

            var readLine = Assert.Single(
                logger.ReadRecent(100, redactSensitive: true),
                line => line.Contains("Test.SensitiveEndpointFields", StringComparison.Ordinal));
            foreach (var rawValue in rawValues)
            {
                Assert.DoesNotContain(rawValue, readLine, StringComparison.Ordinal);
            }

            Assert.Contains("InvalidOperationException", readLine, StringComparison.Ordinal);
            Assert.Contains("0x80070005", readLine, StringComparison.Ordinal);

            var exporter = new DiagnosticsExporter(
                new StubDeviceService(),
                new StubEndpointService(),
                logger,
                outputDirectory: exportDirectory);
            var path = await exporter.ExportAsync();
            try
            {
                using var archive = ZipFile.OpenRead(path);
                var logsEntry = archive.GetEntry("logs.jsonl");
                Assert.NotNull(logsEntry);
                using var reader = new StreamReader(logsEntry!.Open(), Encoding.UTF8);
                var logs = await reader.ReadToEndAsync();

                foreach (var rawValue in rawValues)
                {
                    Assert.DoesNotContain(rawValue, logs, StringComparison.Ordinal);
                }

                Assert.Contains("InvalidOperationException", logs, StringComparison.Ordinal);
                Assert.Contains("0x80070005", logs, StringComparison.Ordinal);
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_preserves_service_identifiers_but_redacts_device_identity_and_free_text()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var exportDirectory = Path.Combine(root, "exports");
        Directory.CreateDirectory(root);
        const string gattServiceUuid = "0000180f-0000-1000-8000-00805f9b34fb";
        const string gattCharacteristicUuid = "00002a19-0000-1000-8000-00805f9b34fb";
        const string gattDescriptorUuid = "00002901-0000-1000-8000-00805f9b34fb";
        const string userDescription = "gatt-user-description-sentinel";
        const string rfcommName = "rfcomm-name-sentinel";
        var device = new BluetoothDeviceModel
        {
            Id = "device-sentinel",
            Name = "Phone",
            Transport = BluetoothTransport.LowEnergy,
            IsConnected = true,
            Endpoints =
            [
                new BluetoothEndpointReference
                {
                    Id = "endpoint-sentinel",
                    Transport = BluetoothTransport.LowEnergy,
                },
            ],
        };
        var snapshot = new BluetoothDeviceInspectionSnapshot
        {
            DeviceId = device.Id,
            Name = device.Name,
            Transport = device.Transport,
            GattServices =
            [
                new BluetoothGattServiceInspection
                {
                    Uuid = gattServiceUuid,
                    AttributeHandle = 17,
                    Status = "Success",
                    HResult = "0x80070005",
                    Characteristics =
                    [
                        new BluetoothGattCharacteristicInspection
                        {
                            Uuid = gattCharacteristicUuid,
                            AttributeHandle = 23,
                            UserDescription = userDescription,
                            Status = "Success",
                            HResult = "0x80070006",
                            Descriptors =
                            [
                                new BluetoothGattDescriptorInspection
                                {
                                    Uuid = gattDescriptorUuid,
                                    AttributeHandle = 29,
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
                    ServiceId = "rfcomm-id-sentinel",
                    KnownName = rfcommName,
                    DeviceId = "rfcomm-device-sentinel",
                    Status = "Success",
                    HResult = "0x80070007",
                },
            ],
            Diagnostics =
            [
                new BluetoothInspectionDiagnostic
                {
                    Operation = "inspection.sentinel",
                    Status = "Failed",
                    HResult = "0x80070008",
                    ExceptionType = "SentinelException",
                    Message = "diagnostic-message-sentinel",
                },
            ],
        };
        try
        {
            var exporter = new DiagnosticsExporter(
                new StubDeviceService([device]),
                new StubEndpointService(),
                NullDiagnosticLogger.Instance,
                new StubInspector(snapshot),
                outputDirectory: exportDirectory);

            var path = await exporter.ExportAsync();
            try
            {
                using var archive = ZipFile.OpenRead(path);
                var jsonEntry = archive.GetEntry("diagnostics.json");
                Assert.NotNull(jsonEntry);
                using var reader = new StreamReader(jsonEntry!.Open(), Encoding.UTF8);
                var json = await reader.ReadToEndAsync();

                foreach (var sentinel in new[]
                {
                    userDescription,
                    rfcommName,
                    "rfcomm-device-sentinel",
                })
                {
                    Assert.DoesNotContain(sentinel, json, StringComparison.Ordinal);
                }

                using var document = JsonDocument.Parse(json);
                var inspection = document.RootElement.GetProperty("inspections")[0];
                var service = inspection.GetProperty("gatt")[0];
                Assert.Equal(gattServiceUuid, service.GetProperty("uuid").GetString());
                var characteristic = service.GetProperty("characteristics")[0];
                Assert.Equal(gattCharacteristicUuid, characteristic.GetProperty("uuid").GetString());
                Assert.Equal(gattDescriptorUuid, characteristic.GetProperty("descriptors")[0].GetProperty("uuid").GetString());
                Assert.Equal("rfcomm-id-sentinel", inspection.GetProperty("rfcomm")[0].GetProperty("serviceId").GetString());

                Assert.Contains("\"attributeHandle\": 17", json, StringComparison.Ordinal);
                Assert.Contains("\"status\": \"Success\"", json, StringComparison.Ordinal);
                Assert.Contains("\"hResult\": \"0x80070005\"", json, StringComparison.Ordinal);
                Assert.Contains("\"exceptionType\": \"SentinelException\"", json, StringComparison.Ordinal);
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Exports_share_identity_pseudonyms_with_logs_only_within_each_archive()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var device = new BluetoothDeviceModel
        {
            Id = "private-device-identity",
            Name = "Private Phone Name",
            ContainerId = "private-container-identity",
            Transport = BluetoothTransport.LowEnergy,
            IsConnected = true,
        };
        const string endpointId = "private-endpoint-identity";
        var snapshot = new BluetoothDeviceInspectionSnapshot
        {
            DeviceId = device.Id,
            Name = device.Name,
            ContainerId = device.ContainerId,
            Endpoints =
            [
                new BluetoothEndpointInspection
                {
                    Id = endpointId,
                    Kind = "AssociationEndpoint",
                    ContainerId = device.ContainerId,
                    Properties =
                    [
                        new BluetoothObservedProperty { Key = "System.Devices.DeviceInstanceId", Type = "String", Value = device.Id },
                    ],
                },
            ],
        };
        try
        {
            using var logger = new TraceDiagnosticLogger(Path.Combine(root, "logs"));
            logger.Info("Test.Identity", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["containerId"] = device.ContainerId,
                ["endpointId"] = endpointId,
                ["name"] = device.Name,
                ["status"] = "Connected",
                ["count"] = 2,
            });
            var exporter = new DiagnosticsExporter(
                new StubDeviceService([device]), new StubEndpointService(), logger,
                new StubInspector(snapshot), Path.Combine(root, "exports"));
            var paths = await Task.WhenAll(exporter.ExportAsync(), exporter.ExportAsync());
            var identities = new List<string[]>();
            foreach (var path in paths)
            {
                using var archive = ZipFile.OpenRead(path);
                foreach (var entry in archive.Entries)
                {
                    using var entryReader = new StreamReader(entry.Open());
                    var content = await entryReader.ReadToEndAsync();
                    foreach (var identity in new[] { device.Id, device.ContainerId!, endpointId, device.Name })
                    {
                        Assert.DoesNotContain(identity, content, StringComparison.Ordinal);
                    }
                }

                using var reader = new StreamReader(archive.GetEntry("diagnostics.json")!.Open());
                using var document = JsonDocument.Parse(await reader.ReadToEndAsync());
                var exportedDevice = document.RootElement.GetProperty("devices")[0];
                var inspection = document.RootElement.GetProperty("inspections")[0];
                var exportedId = exportedDevice.GetProperty("id").GetString()!;
                var exportedContainer = exportedDevice.GetProperty("containerId").GetString()!;
                var exportedEndpoint = inspection.GetProperty("endpoints")[0].GetProperty("id").GetString()!;
                Assert.Equal(exportedId, inspection.GetProperty("deviceId").GetString());
                Assert.Equal(exportedContainer, inspection.GetProperty("containerId").GetString());
                Assert.Equal(exportedId, inspection.GetProperty("endpoints")[0].GetProperty("properties")[0].GetProperty("value").GetString());

                using var logReader = new StreamReader(archive.GetEntry("logs.jsonl")!.Open());
                var logLines = (await logReader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                using var log = JsonDocument.Parse(Assert.Single(logLines, line => line.Contains("Test.Identity", StringComparison.Ordinal)));
                var data = log.RootElement.GetProperty("data");
                Assert.Equal(exportedId, data.GetProperty("deviceId").GetString());
                Assert.Equal(exportedContainer, data.GetProperty("containerId").GetString());
                Assert.Equal(exportedEndpoint, data.GetProperty("endpointId").GetString());
                Assert.Equal("Connected", data.GetProperty("status").GetString());
                Assert.Equal(2, data.GetProperty("count").GetInt32());
                identities.Add([exportedId, exportedContainer, exportedEndpoint, log.RootElement.GetProperty("sessionId").GetString()!]);
                Assert.Equal(4, identities[^1].Distinct(StringComparer.Ordinal).Count());
            }

            Assert.Empty(identities[0].Intersect(identities[1], StringComparer.Ordinal));
            Assert.Contains(logger.ReadRecent(), line => line.Contains(device.Id, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_manifest_describes_contents_privacy_and_completeness_without_identities()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var device = new BluetoothDeviceModel
        {
            Id = "private-device-identity",
            Name = "Private Phone Name",
            ContainerId = "private-container-identity",
            Transport = BluetoothTransport.LowEnergy,
            Category = BluetoothDeviceCategory.Smartphone,
            IsConnected = true,
            Battery = new BTHaven.Core.Battery.BatteryState
            {
                Percentage = 70,
                IsCharging = false,
                Source = "Windows.Properties",
            },
        };
        try
        {
            using var logger = new TraceDiagnosticLogger(Path.Combine(root, "logs"));
            logger.Info("Test.Manifest", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["name"] = device.Name,
                ["status"] = "Connected",
            });
            var exporter = new DiagnosticsExporter(
                new StubDeviceService([device]),
                new StubEndpointService(),
                logger,
                new StubInspector(new BluetoothDeviceInspectionSnapshot
                {
                    DeviceId = device.Id,
                    Name = device.Name,
                    ContainerId = device.ContainerId,
                }),
                Path.Combine(root, "exports"));

            var path = await exporter.ExportAsync();
            try
            {
                using var archive = ZipFile.OpenRead(path);
                Assert.NotNull(archive.GetEntry("manifest.json"));
                var manifestText = await ReadEntryAsync(archive, "manifest.json");
                foreach (var identity in new[] { device.Id, device.ContainerId!, device.Name })
                {
                    Assert.DoesNotContain(identity, manifestText, StringComparison.Ordinal);
                }

                using var manifest = JsonDocument.Parse(manifestText);
                Assert.Equal("5", manifest.RootElement.GetProperty("schemaVersion").GetString());
                var contents = manifest.RootElement.GetProperty("contents");
                Assert.Equal(
                    new[] { "diagnostics.json", "logs.jsonl", "README.txt", "manifest.json" },
                    contents.EnumerateArray().Select(entry => entry.GetProperty("name").GetString()).ToArray());
                Assert.Equal(
                    Encoding.UTF8.GetByteCount(await ReadEntryAsync(archive, "diagnostics.json")),
                    contents[0].GetProperty("bytes").GetInt32());

                var privacy = manifest.RootElement.GetProperty("privacy");
                Assert.Equal("export-scoped-random-pseudonyms", privacy.GetProperty("identifiers").GetString());
                Assert.False(privacy.GetProperty("identityMapIncluded").GetBoolean());
                Assert.Equal("redacted", privacy.GetProperty("names").GetString());
                Assert.Equal("redacted", privacy.GetProperty("addresses").GetString());
                var excluded = privacy.GetProperty("excluded").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
                Assert.NotEmpty(excluded);
                // O manifesto nao pode negar o que o payload carrega: o snapshot de bateria entra,
                // o historico opt-in/alertas/linha do tempo ficam de fora e nao ha upload.
                Assert.Contains("battery history", string.Join(' ', excluded), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(excluded, entry => entry.Contains("telemetry", StringComparison.OrdinalIgnoreCase));
                Assert.Contains("included", privacy.GetProperty("batteryDiagnostics").GetString()!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("included", privacy.GetProperty("audioEndpoints").GetString()!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("no automated upload path", privacy.GetProperty("upload").GetString()!, StringComparison.OrdinalIgnoreCase);

                using var diagnostics = JsonDocument.Parse(await ReadEntryAsync(archive, "diagnostics.json"));
                Assert.Equal("5", diagnostics.RootElement.GetProperty("schemaVersion").GetString());
                // O payload inclui a leitura real de bateria e declara isso no mesmo lugar.
                var exportedDevice = diagnostics.RootElement.GetProperty("devices")[0];
                Assert.Equal(70, exportedDevice.GetProperty("batteryPercentage").GetInt32());
                var payloadPrivacy = diagnostics.RootElement.GetProperty("privacy");
                Assert.Equal("included", payloadPrivacy.GetProperty("batteryDiagnostics").GetString());
                Assert.Equal("not-collected", payloadPrivacy.GetProperty("batteryHistory").GetString());
                // A lista de endpoints entra; conteudo de audio nao - e o campo nomeia isso.
                Assert.Equal("included", payloadPrivacy.GetProperty("audioEndpointInventory").GetString());
                Assert.Equal("not-collected", payloadPrivacy.GetProperty("audioContent").GetString());
                Assert.False(payloadPrivacy.TryGetProperty("audio", out _));
                Assert.NotEqual("not-collected", payloadPrivacy.GetProperty("telemetry").GetString());

                var readme = await ReadEntryAsync(archive, "README.txt");
                Assert.Contains("battery diagnostic snapshot", readme, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("not included", readme, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("no automated upload path", readme, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("telemetry,", readme, StringComparison.OrdinalIgnoreCase);
                var completeness = manifest.RootElement.GetProperty("completeness");
                Assert.Equal(diagnostics.RootElement.GetProperty("devices").GetArrayLength(), completeness.GetProperty("deviceCount").GetInt32());
                Assert.Equal(diagnostics.RootElement.GetProperty("inspections").GetArrayLength(), completeness.GetProperty("inspectionCount").GetInt32());
                Assert.Equal(
                    diagnostics.RootElement.GetProperty("audioEndpoints").GetArrayLength(),
                    completeness.GetProperty("renderEndpointCount").GetInt32() + completeness.GetProperty("captureEndpointCount").GetInt32());
                Assert.Equal(diagnostics.RootElement.GetProperty("errors").GetArrayLength(), completeness.GetProperty("errorCount").GetInt32());
                Assert.Equal(5000, completeness.GetProperty("logLineLimit").GetInt32());
                Assert.False(completeness.GetProperty("logsTruncated").GetBoolean());
                Assert.NotEmpty(completeness.GetProperty("sections").EnumerateArray());
                // A completude distingue falha de inventario observado e vazio.
                Assert.Equal(
                    diagnostics.RootElement.GetProperty("adapter").GetProperty("status").GetString(),
                    completeness.GetProperty("adapterStatus").GetString());
                Assert.Equal(
                    diagnostics.RootElement.GetProperty("hfp").GetProperty("status").GetString(),
                    completeness.GetProperty("hfpStatus").GetString());
                Assert.Contains(completeness.GetProperty("adapterStatus").GetString(), new[] { "observed", "failed" });
                Assert.Contains(completeness.GetProperty("hfpStatus").GetString(), new[] { "observed", "failed" });
                // A redacao das notas precisa descrever o comportamento real (unknown/partial).
                var notes = completeness.GetProperty("notes").EnumerateArray().Select(note => note.GetString()!).ToArray();
                Assert.Contains(notes, note => note.Contains("unknown fields stay null", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(notes, note => note.Contains("partially successful", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(notes, note => note.Contains("included-record counts", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(notes, note => note.Contains("errors list", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(notes, note => note.Contains("stays empty instead of being omitted", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(notes, note => note.Contains("describe what was actually observed", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_reports_log_truncation_exactly_at_the_line_limit()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        var logDirectory = Path.Combine(root, "logs");
        try
        {
            using var logger = new TraceDiagnosticLogger(logDirectory);
            logger.Flush();
            var logPath = logger.CurrentLogPath;
            Assert.NotNull(logPath);
            // A linha de sessao + 4.998 sinteticas + o Diagnostics.ExportStarted que o exportador
            // grava antes de ler = exatamente o limite de 5.000.
            File.AppendAllLines(
                logPath!,
                Enumerable.Range(0, 4998).Select(index => JsonSerializer.Serialize(new
                {
                    schemaVersion = "3",
                    @event = "Test.Fill",
                    data = new { index },
                })));
            var exporter = new DiagnosticsExporter(
                new StubDeviceService(),
                new StubEndpointService(),
                logger,
                outputDirectory: Path.Combine(root, "exports"));

            var exact = await exporter.ExportAsync();
            try
            {
                using var manifest = await ReadManifestAsync(exact);
                var completeness = manifest.RootElement.GetProperty("completeness");
                Assert.Equal(5000, completeness.GetProperty("logLineCount").GetInt32());
                Assert.False(completeness.GetProperty("logsTruncated").GetBoolean());
            }
            finally
            {
                File.Delete(exact);
            }

            File.AppendAllLines(logPath!, [JsonSerializer.Serialize(new { schemaVersion = "3", @event = "Test.Extra" })]);
            var truncated = await exporter.ExportAsync();
            try
            {
                using var manifest = await ReadManifestAsync(truncated);
                var completeness = manifest.RootElement.GetProperty("completeness");
                Assert.Equal(5000, completeness.GetProperty("logLineCount").GetInt32());
                Assert.True(completeness.GetProperty("logsTruncated").GetBoolean());

                // A janela exportada e a mais nova: a linha de sessao (a mais antiga) saiu.
                using var archive = ZipFile.OpenRead(truncated);
                var logs = await ReadEntryAsync(archive, "logs.jsonl");
                Assert.DoesNotContain("Logging.SessionStarted", logs, StringComparison.Ordinal);
                Assert.Contains("Test.Extra", logs, StringComparison.Ordinal);
            }
            finally
            {
                File.Delete(truncated);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4999, false)]
    [InlineData(5000, false)]
    [InlineData(5001, true)]
    public void Log_window_reports_truncation_exactly_above_the_limit(int lineCount, bool expectedTruncated)
    {
        var lines = Enumerable.Range(0, lineCount).Select(index => $"line-{index}").ToArray();

        var (window, truncated) = DiagnosticsExporter.SelectLogWindow(lines, 5000);

        Assert.Equal(expectedTruncated, truncated);
        Assert.Equal(Math.Min(lineCount, 5000), window.Count);
        if (lineCount > 0)
        {
            Assert.Equal($"line-{lineCount - 1}", window[^1]);
        }

        if (expectedTruncated)
        {
            Assert.DoesNotContain("line-0", window);
            Assert.Equal("line-1", window[0]);
        }
    }

    [Fact]
    public void Failed_adapter_and_hfp_observations_report_unknowns_not_negative_facts()
    {
        // Falha: nada foi observado, entao os valores sao desconhecidos (null) e o status diz isso.
        using var adapterFailure = JsonDocument.Parse(JsonSerializer.Serialize(
            DiagnosticsExporter.AdapterObservation(null, null, null, observed: false)));
        var adapter = adapterFailure.RootElement;
        Assert.Equal("failed", adapter.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, adapter.GetProperty("available").ValueKind);
        Assert.Equal(JsonValueKind.Null, adapter.GetProperty("classicSupported").ValueKind);
        Assert.Equal(JsonValueKind.Null, adapter.GetProperty("lowEnergySupported").ValueKind);

        using var hfpFailure = JsonDocument.Parse(JsonSerializer.Serialize(
            DiagnosticsExporter.HfpObservation(null, null, null, observed: false)));
        var hfp = hfpFailure.RootElement;
        Assert.Equal("failed", hfp.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, hfp.GetProperty("typePresent").ValueKind);
        Assert.Equal(JsonValueKind.Null, hfp.GetProperty("transportDeviceCount").ValueKind);
        Assert.Equal("not-invoked", hfp.GetProperty("transportOperations").GetString());

        // Observado: um negativo real continua sendo negativo, e um tipo ausente nao inventa contagem.
        using var observedAdapter = JsonDocument.Parse(JsonSerializer.Serialize(
            DiagnosticsExporter.AdapterObservation(available: false, null, null, observed: true)));
        Assert.Equal("observed", observedAdapter.RootElement.GetProperty("status").GetString());
        Assert.False(observedAdapter.RootElement.GetProperty("available").GetBoolean());

        using var absentType = JsonDocument.Parse(JsonSerializer.Serialize(
            DiagnosticsExporter.HfpObservation(typePresent: false, contractPresent: false, transportDeviceCount: null, observed: true)));
        Assert.Equal("observed", absentType.RootElement.GetProperty("status").GetString());
        Assert.False(absentType.RootElement.GetProperty("typePresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, absentType.RootElement.GetProperty("transportDeviceCount").ValueKind);

        // Observacao parcial: o tipo presente e preservado quando a enumeracao falha.
        using var partial = JsonDocument.Parse(JsonSerializer.Serialize(
            DiagnosticsExporter.HfpObservation(typePresent: true, contractPresent: true, transportDeviceCount: null, observed: false)));
        Assert.Equal("failed", partial.RootElement.GetProperty("status").GetString());
        Assert.True(partial.RootElement.GetProperty("typePresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, partial.RootElement.GetProperty("transportDeviceCount").ValueKind);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Export_inspects_only_connected_devices()
    {
        var root = Path.Combine(Path.GetTempPath(), "bthaven-exporter-tests", Guid.NewGuid().ToString("N"));
        BluetoothDeviceModel[] devices =
        [
            new() { Id = "connected", Name = "Phone", IsConnected = true },
            new() { Id = "away", Name = "Headset", IsPaired = true, IsPresent = true },
        ];
        try
        {
            var exporter = new DiagnosticsExporter(
                new StubDeviceService(devices),
                new StubEndpointService(),
                NullDiagnosticLogger.Instance,
                new StubInspector(new BluetoothDeviceInspectionSnapshot { DeviceId = "connected", Name = "Phone" }),
                root);

            using var manifest = await ReadManifestAsync(await exporter.ExportAsync());

            var completeness = manifest.RootElement.GetProperty("completeness");
            Assert.Equal(2, completeness.GetProperty("deviceCount").GetInt32());
            Assert.Equal(1, completeness.GetProperty("inspectionCount").GetInt32());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<JsonDocument> ReadManifestAsync(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return JsonDocument.Parse(await ReadEntryAsync(archive, "manifest.json"));
    }

    private static async Task<string> ReadEntryAsync(ZipArchive archive, string name)
    {
        using var reader = new StreamReader(archive.GetEntry(name)!.Open(), Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private sealed class StubInspector(BluetoothDeviceInspectionSnapshot snapshot) : IBluetoothDeviceInspector
    {
        public Task<BluetoothDeviceInspectionSnapshot> InspectAsync(
            BluetoothDeviceModel device,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("An export must not call the device.");

        public Task<BluetoothDeviceInspectionSnapshot> InspectPassivelyAsync(
            BluetoothDeviceModel device,
            CancellationToken cancellationToken = default)
            => Task.FromResult(snapshot);
    }

    private sealed class StubDeviceService(IReadOnlyList<BluetoothDeviceModel>? devices = null) : IBluetoothDeviceService
    {
        private readonly IReadOnlyList<BluetoothDeviceModel> devices = devices ?? [];

        public Task<IReadOnlyList<BluetoothDeviceModel>> GetDevicesAsync(
            BluetoothDeviceFilter filter = BluetoothDeviceFilter.Connected,
            CancellationToken cancellationToken = default)
            => Task.FromResult(devices);

        public IAsyncEnumerable<BluetoothDeviceChange> WatchAsync(CancellationToken cancellationToken = default)
            => EmptyChanges();

        private static async IAsyncEnumerable<BluetoothDeviceChange> EmptyChanges()
        {
            yield break;
        }
    }

    private sealed class StubEndpointService : IAudioEndpointService
    {
        public Task<IReadOnlyList<AudioEndpointModel>> GetEndpointsAsync(
            AudioEndpointDirection direction,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AudioEndpointModel>>([]);
    }
}

