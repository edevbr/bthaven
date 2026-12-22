using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTHaven.Core.Audio;
using BTHaven.Core.Contracts;
using BTHaven.Core.Devices;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;

namespace BTHaven.Windows.Diagnostics;

public sealed class DiagnosticsExporter
{
    private const string SchemaVersion = "5";
    private const int MaxLogLines = 5000;
    private const string ReadmeText = "BTHaven diagnostics export. Device identifiers use random, export-scoped pseudonyms shared by diagnostics and logs. The identity map is not included. Names and free-text errors are redacted; service UUIDs and diagnostic metadata are retained. Included: the live battery diagnostic snapshot (current percentage, charging state and source) and the inspection battery observations. Not included: device aliases, favorites, pins and search queries; the opt-in battery history, battery alert state and the in-session timeline; audio buffers and audio stream metrics; phone numbers and caller IDs. Local JSONL logs still contain raw device identities and must not be shared directly. This archive is written to the local diagnostics folder and BTHaven has no automated upload path. manifest.json lists the archive contents, its privacy rules and how complete each section is.\r\n";
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly IBluetoothDeviceService deviceService;
    private readonly IAudioEndpointService endpointService;
    private readonly IWindowsDiagnosticLogger logger;
    private readonly IBluetoothDeviceInspector? deviceInspector;
    private readonly string outputDirectory;

    public DiagnosticsExporter(
        IBluetoothDeviceService deviceService,
        IAudioEndpointService endpointService,
        IWindowsDiagnosticLogger? logger = null,
        IBluetoothDeviceInspector? deviceInspector = null,
        string? outputDirectory = null)
    {
        this.deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
        this.endpointService = endpointService ?? throw new ArgumentNullException(nameof(endpointService));
        this.logger = logger ?? NullDiagnosticLogger.Instance;
        this.deviceInspector = deviceInspector;
        this.outputDirectory = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BTHaven",
                "Diagnostics")
            : outputDirectory;
    }

    public async Task<string> ExportAsync(CancellationToken cancellationToken = default)
    {
        logger.Info("Diagnostics.ExportStarted", new Dictionary<string, object?>
        {
            ["maxLogLines"] = 5000,
            ["redacted"] = true,
            ["includesInspection"] = deviceInspector is not null,
        });

        var errors = new List<object>();
        var pseudonyms = new DiagnosticPseudonymMap();
        var devices = await TryGetDevicesAsync(errors, cancellationToken).ConfigureAwait(false);
        var renderEndpoints = await TryGetEndpointsAsync(AudioEndpointDirection.Render, errors, cancellationToken).ConfigureAwait(false);
        var captureEndpoints = await TryGetEndpointsAsync(AudioEndpointDirection.Capture, errors, cancellationToken).ConfigureAwait(false);
        var (adapter, adapterStatus) = await TryGetAdapterAsync(errors, cancellationToken).ConfigureAwait(false);
        var (hfp, hfpStatus) = await TryGetHfpAsync(errors, cancellationToken).ConfigureAwait(false);
        var inspections = await TryGetInspectionsAsync(devices, errors, pseudonyms, cancellationToken).ConfigureAwait(false);
        // Le uma linha a mais que o limite para saber exatamente se a janela exportada cortou o
        // historico; sem isso exatamente 5.000 linhas seriam reportadas como truncadas.
        var (logWindow, logsTruncated) = SelectLogWindow(logger.ReadRecent(maxLines: MaxLogLines + 1), MaxLogLines);
        var recentLogs = logWindow
            .Select(line => TraceDiagnosticLogger.RedactJsonLine(line, pseudonyms.Redact))
            .ToArray();

        var payload = new
        {
            schemaVersion = SchemaVersion,
            generatedAtUtc = DateTimeOffset.UtcNow,
            application = "BTHaven",
            operatingSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            adapter,
            devices = devices.Select(device => SanitizeDevice(device, pseudonyms)).ToArray(),
            inspections = inspections.Select(snapshot => SanitizeInspection(snapshot, pseudonyms)).ToArray(),
            audioEndpoints = renderEndpoints.Concat(captureEndpoints).Select(endpoint => SanitizeEndpoint(endpoint, pseudonyms)).ToArray(),
            hfp,
            errors,
            privacy = new
            {
                identifiers = "export-scoped-random-pseudonyms",
                names = "redacted",
                phoneNumbers = "not-collected",
                // A lista de endpoints ativos faz parte do export; conteudo/buffers de audio nao.
                audioContent = "not-collected",
                audioEndpointInventory = "included",
                // O snapshot de diagnostico da bateria (valor atual, carga e origem) e as
                // observacoes da inspecao fazem parte do export; o historico opt-in, o estado dos
                // alertas e a linha do tempo da sessao ficam de fora.
                batteryDiagnostics = "included",
                batteryHistory = "not-collected",
                telemetry = "no-automated-upload-path",
            },
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        var logs = string.Join(Environment.NewLine, recentLogs)
            + (recentLogs.Length == 0 ? string.Empty : Environment.NewLine);
        var manifest = BuildManifest(json, logs, devices.Count, inspections.Count, renderEndpoints.Count, captureEndpoints.Count, recentLogs.Length, logsTruncated, adapterStatus, hfpStatus, errors);
        Directory.CreateDirectory(outputDirectory);
        using var stream = OpenUniqueArchiveFile(outputDirectory, out var path);
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
        {
            WriteEntry(archive, "diagnostics.json", json);
            WriteEntry(archive, "logs.jsonl", logs);
            WriteEntry(archive, "README.txt", ReadmeText);
            WriteEntry(archive, "manifest.json", manifest);
        }

        logger.Info("Diagnostics.ExportCompleted", new Dictionary<string, object?>
        {
            ["path"] = path,
            ["deviceCount"] = devices.Count,
            ["inspectionCount"] = inspections.Count,
            ["endpointCount"] = renderEndpoints.Count + captureEndpoints.Count,
            ["errorCount"] = errors.Count,
            ["logLineCount"] = recentLogs.Length,
        });
        return path;
    }

    private async Task<IReadOnlyList<BluetoothDeviceModel>> TryGetDevicesAsync(List<object> errors, CancellationToken cancellationToken)
    {
        try
        {
            return await deviceService.GetDevicesAsync(BluetoothDeviceFilter.All, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            AddError(errors, "devices", exception);
            return [];
        }
    }

    private async Task<IReadOnlyList<AudioEndpointModel>> TryGetEndpointsAsync(
        AudioEndpointDirection direction,
        List<object> errors,
        CancellationToken cancellationToken)
    {
        try
        {
            return await endpointService.GetEndpointsAsync(direction, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            AddError(errors, $"audio:{direction}", exception);
            return [];
        }
    }

    private async Task<IReadOnlyList<BluetoothDeviceInspectionSnapshot>> TryGetInspectionsAsync(
        IReadOnlyList<BluetoothDeviceModel> devices,
        List<object> errors,
        DiagnosticPseudonymMap pseudonyms,
        CancellationToken cancellationToken)
    {
        if (deviceInspector is null)
        {
            return [];
        }

        var snapshots = new List<BluetoothDeviceInspectionSnapshot>(devices.Count);
        // An export must not disturb an audio session: calling every paired device, including the ones
        // that are off or away, would page the radio for minutes.
        foreach (var device in devices.Where(device => device.IsConnected))
        {
            try
            {
                snapshots.Add(await deviceInspector.InspectPassivelyAsync(device, cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                AddError(errors, $"inspection:{pseudonyms.Redact(device.Id)}", exception);
            }
        }
        return snapshots;
    }

    /// <summary>
    /// Shape of the adapter section. A failed query reports nulls (unknown), never a negative
    /// observation; only a successful query may report false.
    /// </summary>
    internal static object AdapterObservation(bool? available, bool? classicSupported, bool? lowEnergySupported, bool observed) =>
        new
        {
            available,
            classicSupported,
            lowEnergySupported,
            status = observed ? "observed" : "failed",
        };

    private static async Task<(object Observation, string Status)> TryGetAdapterAsync(List<object> errors, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            return adapter is null
                ? (AdapterObservation(available: false, classicSupported: null, lowEnergySupported: null, observed: true), "observed")
                : (AdapterObservation(available: true, adapter.IsClassicSupported, adapter.IsLowEnergySupported, observed: true), "observed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            AddError(errors, "bluetooth-adapter", exception);
            return (AdapterObservation(null, null, null, observed: false), "failed");
        }
    }

    /// <summary>
    /// Shape of the HFP section. A failed discovery reports nulls (unknown) instead of asserting
    /// that the type is absent and no transport exists.
    /// </summary>
    internal static object HfpObservation(bool? typePresent, bool? contractPresent, int? transportDeviceCount, bool observed) =>
        new
        {
            typePresent,
            callsPhoneContractV5Present = contractPresent,
            transportDeviceCount,
            transportOperations = "not-invoked",
            status = observed ? "observed" : "failed",
        };

    private static async Task<(object Observation, string Status)> TryGetHfpAsync(List<object> errors, CancellationToken cancellationToken)
    {
        bool? typePresent = null;
        bool? contractPresent = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            typePresent = ApiInformation.IsTypePresent("Windows.ApplicationModel.Calls.PhoneLineTransportDevice");
            contractPresent = ApiInformation.IsApiContractPresent("Windows.ApplicationModel.Calls.CallsPhoneContract", 5);
            if (typePresent == false)
            {
                // Tipo ausente: nao ha enumeracao a fazer e a contagem fica desconhecida (nao zero).
                return (HfpObservation(typePresent: false, contractPresent, transportDeviceCount: null, observed: true), "observed");
            }

            var selector = PhoneLineTransportDevice.GetDeviceSelector();
            var devices = await DeviceInformation.FindAllAsync(selector);
            return (HfpObservation(typePresent, contractPresent, devices.Count, observed: true), "observed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            AddError(errors, "hfp-discovery", exception);
            // Observacoes parciais ja obtidas (tipo/contrato) sao preservadas; o que nao foi
            // observado fica desconhecido em vez de virar ausencia.
            return (HfpObservation(typePresent, contractPresent, transportDeviceCount: null, observed: false), "failed");
        }
    }

    private static object SanitizeDevice(BluetoothDeviceModel device, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            id = pseudonyms.Redact(device.Id),
            containerId = pseudonyms.Redact(device.ContainerId),
            name = "<redacted>",
            manufacturer = device.Manufacturer is null ? null : "<redacted>",
            model = device.Model is null ? null : "<redacted>",
            address = "<redacted>",
            transport = device.Transport.ToString(),
            category = device.Category.ToString(),
            paired = device.IsPaired,
            connected = device.IsConnected,
            present = device.IsPresent,
            rssi = device.Rssi,
            capabilities = device.Capabilities.ToString(),
            services = device.Services,
            profiles = device.Profiles,
            batteryPercentage = device.Battery?.Percentage,
            batteryCharging = device.Battery?.IsCharging,
            batterySource = device.Battery?.Source,
            lastUpdated = device.LastUpdated,
        };
    }

    internal static object SanitizeInspection(BluetoothDeviceInspectionSnapshot snapshot, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            deviceId = pseudonyms.Redact(snapshot.DeviceId),
            name = Redacted,
            containerId = pseudonyms.Redact(snapshot.ContainerId),
            manufacturer = RedactIfPresent(snapshot.Manufacturer),
            model = RedactIfPresent(snapshot.Model),
            address = Redacted,
            classOfDevice = snapshot.ClassOfDevice,
            connectionStatus = snapshot.ConnectionStatus,
            paired = snapshot.IsPaired,
            connected = snapshot.IsConnected,
            present = snapshot.IsPresent,
            rssi = snapshot.Rssi,
            hostName = RedactIfPresent(snapshot.HostName),
            securePairing = snapshot.WasSecureConnectionUsedForPairing,
            transport = snapshot.Transport.ToString(),
            observedAt = snapshot.ObservedAt,
            properties = snapshot.DeviceProperties.Select(property => SanitizeProperty(property, pseudonyms)).ToArray(),
            endpoints = snapshot.Endpoints.Select(endpoint => SanitizeInspectionEndpoint(endpoint, pseudonyms)).ToArray(),
            battery = snapshot.BatteryObservations.Select(SanitizeBatteryObservation).ToArray(),
            profiles = snapshot.ProfileObservations.Select(profile => SanitizeProfileObservation(profile, pseudonyms)).ToArray(),
            remoteVolume = snapshot.RemoteVolume is null ? null : SanitizeRemoteVolume(snapshot.RemoteVolume),
            gatt = snapshot.GattServices.Select(SanitizeGattService).ToArray(),
            rfcomm = snapshot.RfcommServices.Select(service => SanitizeRfcommService(service, pseudonyms)).ToArray(),
            diagnostics = snapshot.Diagnostics.Select(SanitizeInspectionDiagnostic).ToArray(),
        };
    }

    private const string Redacted = "<redacted>";

    private static string? RedactIfPresent(string? value) => value is null ? null : Redacted;

    private static object SanitizeInspectionEndpoint(BluetoothEndpointInspection endpoint, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            id = pseudonyms.Redact(endpoint.Id),
            kind = endpoint.Kind,
            name = Redacted,
            transport = endpoint.Transport.ToString(),
            source = endpoint.Source,
            containerId = pseudonyms.Redact(endpoint.ContainerId),
            address = Redacted,
            manufacturer = RedactIfPresent(endpoint.Manufacturer),
            model = RedactIfPresent(endpoint.Model),
            rssi = endpoint.Rssi,
            paired = endpoint.IsPaired,
            connected = endpoint.IsConnected,
            present = endpoint.IsPresent,
            protocolId = endpoint.ProtocolId,
            status = endpoint.Status,
            observedAt = endpoint.ObservedAt,
            hResult = endpoint.HResult,
            message = RedactIfPresent(endpoint.Message),
            properties = endpoint.Properties.Select(property => SanitizeProperty(property, pseudonyms)).ToArray(),
        };
    }

    private static object SanitizeBatteryObservation(BluetoothBatteryObservation observation)
    {
        return new
        {
            source = observation.Source,
            status = observation.Status,
            percentage = observation.Percentage,
            charging = observation.IsCharging,
            confidence = observation.Confidence.ToString(),
            observedAt = observation.ObservedAt,
            hResult = observation.HResult,
            message = RedactIfPresent(observation.Message),
        };
    }

    private static object SanitizeProfileObservation(BluetoothProfileObservation profile, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            profile = profile.Profile,
            source = profile.Source,
            status = profile.Status,
            deviceId = pseudonyms.Redact(profile.DeviceId),
            observedAt = profile.ObservedAt,
            hResult = profile.HResult,
            message = RedactIfPresent(profile.Message),
        };
    }

    private static object SanitizeRemoteVolume(RemoteVolumeStatus remoteVolume)
    {
        return new
        {
            availability = remoteVolume.Availability.ToString(),
            source = remoteVolume.Source,
            level = remoteVolume.Level,
            observedAt = remoteVolume.ObservedAt,
            hResult = remoteVolume.HResult,
            message = RedactIfPresent(remoteVolume.Message),
        };
    }

    private static object SanitizeGattService(BluetoothGattServiceInspection service)
    {
        return new
        {
            uuid = service.Uuid,
            attributeHandle = service.AttributeHandle,
            status = service.Status,
            source = service.Source,
            observedAt = service.ObservedAt,
            hResult = service.HResult,
            message = RedactIfPresent(service.Message),
            characteristics = service.Characteristics.Select(SanitizeGattCharacteristic).ToArray(),
        };
    }

    private static object SanitizeGattCharacteristic(BluetoothGattCharacteristicInspection characteristic)
    {
        return new
        {
            uuid = characteristic.Uuid,
            attributeHandle = characteristic.AttributeHandle,
            properties = characteristic.Properties,
            userDescription = RedactIfPresent(characteristic.UserDescription),
            status = characteristic.Status,
            descriptorStatus = characteristic.DescriptorStatus,
            source = characteristic.Source,
            observedAt = characteristic.ObservedAt,
            hResult = characteristic.HResult,
            message = RedactIfPresent(characteristic.Message),
            descriptors = characteristic.Descriptors.Select(SanitizeGattDescriptor).ToArray(),
        };
    }

    private static object SanitizeGattDescriptor(BluetoothGattDescriptorInspection descriptor)
    {
        return new
        {
            uuid = descriptor.Uuid,
            attributeHandle = descriptor.AttributeHandle,
            source = descriptor.Source,
            observedAt = descriptor.ObservedAt,
            hResult = descriptor.HResult,
            message = RedactIfPresent(descriptor.Message),
        };
    }

    private static object SanitizeRfcommService(BluetoothRfcommServiceInspection service, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            serviceId = service.ServiceId,
            knownName = RedactIfPresent(service.KnownName),
            deviceId = pseudonyms.Redact(service.DeviceId),
            source = service.Source,
            status = service.Status,
            observedAt = service.ObservedAt,
            hResult = service.HResult,
            message = RedactIfPresent(service.Message),
        };
    }

    private static object SanitizeInspectionDiagnostic(BluetoothInspectionDiagnostic diagnostic)
    {
        return new
        {
            operation = diagnostic.Operation,
            source = diagnostic.Source,
            status = diagnostic.Status,
            hResult = diagnostic.HResult,
            exceptionType = diagnostic.ExceptionType,
            message = RedactIfPresent(diagnostic.Message),
            observedAt = diagnostic.ObservedAt,
        };
    }

    private static object SanitizeProperty(BluetoothObservedProperty property, DiagnosticPseudonymMap pseudonyms)
    {
        var sensitive = property.Key.Contains("name", StringComparison.OrdinalIgnoreCase)
            || property.Key.Contains("address", StringComparison.OrdinalIgnoreCase)
            || property.Key.Contains("container", StringComparison.OrdinalIgnoreCase)
            || property.Key.Contains("manufacturer", StringComparison.OrdinalIgnoreCase)
            || property.Key.Contains("model", StringComparison.OrdinalIgnoreCase)
            || property.Key.Contains("friendly", StringComparison.OrdinalIgnoreCase)
            || (property.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                && !property.Key.EndsWith("ProtocolId", StringComparison.OrdinalIgnoreCase)
                && !property.Key.EndsWith("ServiceId", StringComparison.OrdinalIgnoreCase)
                && !property.Key.EndsWith("ServiceUuid", StringComparison.OrdinalIgnoreCase)
                && !property.Key.EndsWith("CharacteristicUuid", StringComparison.OrdinalIgnoreCase)
                && !property.Key.EndsWith("DescriptorUuid", StringComparison.OrdinalIgnoreCase));
        return new
        {
            key = property.Key,
            type = property.Type,
            value = sensitive ? pseudonyms.Redact(property.Value) : property.Value,
            source = property.Source,
            status = property.Status,
            observedAt = property.ObservedAt,
            hResult = property.HResult,
            message = property.Message is null ? null : "<redacted>",
        };
    }

    private static object SanitizeEndpoint(AudioEndpointModel endpoint, DiagnosticPseudonymMap pseudonyms)
    {
        return new
        {
            id = pseudonyms.Redact(endpoint.Id),
            name = "<redacted>",
            direction = endpoint.Direction.ToString(),
            isDefault = endpoint.IsDefault,
            isActive = endpoint.IsActive,
            format = endpoint.Format,
        };
    }

    /// <summary>
    /// Picks the newest <paramref name="maxLines"/> lines and reports whether the source had more,
    /// so the archive never claims truncation at exactly the limit.
    /// </summary>
    internal static (IReadOnlyList<string> Lines, bool Truncated) SelectLogWindow(IReadOnlyList<string> lines, int maxLines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);

        var truncated = lines.Count > maxLines;
        if (!truncated)
        {
            return (lines, false);
        }

        var window = new string[maxLines];
        for (var index = 0; index < maxLines; index++)
        {
            window[index] = lines[lines.Count - maxLines + index];
        }

        return (window, true);
    }

    private static void AddError(List<object> errors, string operation, Exception exception)
    {
        errors.Add(new
        {
            operation,
            exceptionType = exception.GetType().FullName,
            hResult = $"0x{exception.HResult:X8}",
        });
    }

    // The manifest describes the archive instead of the machine: entry list, privacy rules and how
    // complete each section is. It carries counts and sanitized error descriptors only - no raw
    // identifier, name, address, alias, query or secret ever reaches it.
    private static string BuildManifest(
        string diagnosticsJson,
        string logs,
        int deviceCount,
        int inspectionCount,
        int renderEndpointCount,
        int captureEndpointCount,
        int logLineCount,
        bool logsTruncated,
        string adapterStatus,
        string hfpStatus,
        List<object> errors)
    {
        var manifest = new
        {
            schemaVersion = SchemaVersion,
            generatedAtUtc = DateTimeOffset.UtcNow,
            application = "BTHaven",
            contents = new object[]
            {
                new
                {
                    name = "diagnostics.json",
                    description = "Redacted device, inspection, endpoint, adapter and HFP observations; identities are export-scoped pseudonyms.",
                    bytes = Encoding.UTF8.GetByteCount(diagnosticsJson),
                },
                new
                {
                    name = "logs.jsonl",
                    description = "Recent diagnostic log lines, redacted with the same export-scoped pseudonyms as diagnostics.json.",
                    lines = logLineCount,
                    bytes = Encoding.UTF8.GetByteCount(logs),
                },
                new
                {
                    name = "README.txt",
                    description = "Human-readable privacy notice.",
                    bytes = Encoding.UTF8.GetByteCount(ReadmeText),
                },
                new
                {
                    name = "manifest.json",
                    description = "This file: archive contents, privacy rules and completeness.",
                },
            },
            privacy = new
            {
                identifiers = "export-scoped-random-pseudonyms",
                identityMapIncluded = false,
                names = "redacted",
                addresses = "redacted",
                freeTextErrors = "redacted",
                serviceUuids = "retained",
                batteryDiagnostics = "included: the live battery snapshot (current percentage, charging state and source) and the inspection battery observations",
                audioEndpoints = "included: the active render and capture endpoint inventory (endpoint ids and names pseudonymized/redacted)",
                excluded = new[]
                {
                    "raw device identifiers, addresses, container ids and names",
                    "device aliases, favorites, pins and search queries",
                    "opt-in battery history, battery alert state and the in-session timeline",
                    "audio buffers and audio stream metrics",
                    "phone numbers and caller IDs",
                },
                upload = "none: the archive is written to the local diagnostics folder and BTHaven has no automated upload path",
                localLogs = "raw local JSONL logs keep raw identities; only the redacted lines listed above are inside this archive",
            },
            completeness = new
            {
                deviceCount,
                inspectionCount,
                renderEndpointCount,
                captureEndpointCount,
                logLineCount,
                logLineLimit = MaxLogLines,
                logsTruncated,
                // "failed" e distinguivel de um inventario observado e vazio.
                adapterStatus,
                hfpStatus,
                errorCount = errors.Count,
                errors = errors.ToArray(),
                sections = new[] { "adapter", "devices", "inspections", "audioEndpoints", "hfp", "errors", "privacy" },
                notes = new[]
                {
                    "A failed observation stays represented: unknown fields stay null (never zeros or negative facts), a partially successful observation keeps what it did observe, and the sanitized errors list plus adapterStatus/hfpStatus identify what failed.",
                    "The counts are included-record counts - what this archive contains - not observation counts: a failed device or audio read leaves its collection empty, so consult the errors list (and adapterStatus/hfpStatus for those two sections) instead of reading zero as an observed empty inventory; a successful empty list simply has no error entry.",
                    "A partial inspection keeps the snapshots that succeeded and reports each failed inspection separately in the errors list.",
                    "Only connected devices are inspected, from what Windows already holds: the export never calls a device, so the other devices have no inspection entry.",
                    "HFP transport operations are never invoked by the export.",
                    "The live battery diagnostic snapshot is included; the opt-in battery history, alert state and session timeline are not.",
                    "The archive is a redacted subset: local logs and the local device list remain the raw sources.",
                },
            },
        };

        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    private static FileStream OpenUniqueArchiveFile(string directory, out string path)
    {
        var prefix = Path.Combine(directory, $"BTHaven-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}");
        path = string.Empty;
        for (var index = 0; index < 100; index++)
        {
            path = index == 0 ? $"{prefix}.zip" : $"{prefix}-{index:00}.zip";
            try
            {
                return new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    options: FileOptions.SequentialScan);
            }
            catch (IOException) when (index < 99)
            {
            }
        }

        throw new IOException("Could not create a unique diagnostics archive path.");
    }

    private static void WriteEntry(System.IO.Compression.ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
