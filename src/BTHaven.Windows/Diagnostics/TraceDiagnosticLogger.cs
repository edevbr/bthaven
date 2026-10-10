using System.Collections;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BTHaven.Windows.Diagnostics;

/// <summary>
/// Durable local JSONL diagnostics. Events are flushed before the call returns so a crash or
/// Bluetooth service restart leaves an actionable trail. Raw audio is never logged.
/// Local files retain raw device identities; only redacted reads and diagnostics exports pseudonymize them.
/// </summary>
public sealed class TraceDiagnosticLogger : IWindowsDiagnosticLogger
{
    private const string SchemaVersion = "3";
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxRetainedFiles = 40;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Regex SecretAssignment = new(
        @"(?i)(password|passwd|token|secret|authorization|cookie|private[_ -]?key|connection[_ -]?string)\s*[:=]\s*[^\s,;]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static TraceDiagnosticLogger Instance { get; } = new();

    private readonly object sync = new();
    private readonly string logDirectory;
    private readonly string sessionId = Guid.NewGuid().ToString("N");
    private long sequence;
    private string? lastPrunedPath;

    public TraceDiagnosticLogger(string? logDirectory = null)
    {
        this.logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BTHaven",
            "Logs");

        try
        {
            Directory.CreateDirectory(this.logDirectory);
            Write("Logging.SessionStarted", new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["processId"] = Environment.ProcessId,
                ["process"] = Environment.ProcessPath,
                ["os"] = Environment.OSVersion.VersionString,
                ["framework"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            }, "info");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger initialization failed: {exception}");
        }
    }

    public string LogDirectory => logDirectory;

    public string? CurrentLogPath
    {
        get
        {
            try
            {
                return GetWritablePath(DateTime.UtcNow);
            }
            catch
            {
                return null;
            }
        }
    }

    public void Trace(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write(eventName, fields, "trace");
    }

    public void Debug(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write(eventName, fields, "debug");
    }

    public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write(eventName, fields, "info");
    }

    public void Warning(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        Write(eventName, fields, "warning");
    }

    public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
        WriteException(eventName, exception, fields, "error");
    }

    public void Critical(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
        WriteException(eventName, exception, fields, "critical");
    }

    public IReadOnlyList<string> ReadRecent(int maxLines = 2000, bool redactSensitive = false)
    {
        if (maxLines <= 0)
        {
            return [];
        }

        var pseudonyms = redactSensitive ? new DiagnosticPseudonymMap() : null;
        // Newest chunks first, oldest last; each chunk holds its file's last <= maxLines lines in order.
        var chunks = new List<IReadOnlyCollection<string>>();
        var collected = 0;
        string? failure = null;
        try
        {
            var files = Directory.EnumerateFiles(logDirectory, "bthaven-*.jsonl")
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // Walk newest to oldest and stop once enough lines were collected: the older
            // files (up to MaxRetainedFiles of MaxFileBytes each) cannot contribute any line.
            foreach (var path in files)
            {
                if (collected >= maxLines)
                {
                    break;
                }

                var chunk = ReadLastLines(path, maxLines);
                chunks.Add(chunk);
                collected += chunk.Count;
            }
        }
        catch (Exception exception)
        {
            failure = BuildReadFailureLine(exception);
        }

        var lines = TakeNewest(chunks, maxLines);
        if (pseudonyms is not null)
        {
            for (var index = 0; index < lines.Count; index++)
            {
                lines[index] = RedactJsonLine(lines[index], pseudonyms.Redact);
            }
        }

        if (failure is not null)
        {
            lines.Add(failure);
        }

        return lines;
    }

    private static string BuildReadFailureLine(Exception exception)
    {
        return JsonSerializer.Serialize(new
        {
            schemaVersion = SchemaVersion,
            timestampUtc = DateTimeOffset.UtcNow.ToString("O"),
            @event = "Logging.ReadRecentFailed",
            level = "error",
            data = new
            {
                exceptionType = exception.GetType().FullName,
                hResult = $"0x{exception.HResult:X8}",
            },
        }, JsonOptions);
    }

    // chunks are ordered newest first; the result is oldest first and holds at most maxLines lines.
    private static List<string> TakeNewest(List<IReadOnlyCollection<string>> chunks, int maxLines)
    {
        var lines = new List<string>();
        for (var index = chunks.Count - 1; index >= 0; index--)
        {
            lines.AddRange(chunks[index]);
        }

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(0, lines.Count - maxLines);
        }

        return lines;
    }

    private static Queue<string> ReadLastLines(string path, int maxLines)
    {
        var lines = new Queue<string>(Math.Min(maxLines, 1024));
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            options: FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            lines.Enqueue(line);
            if (lines.Count > maxLines)
            {
                lines.Dequeue();
            }
        }

        return lines;
    }

    public void Flush()
    {
        // Events are opened, written, flushed and closed synchronously. This method documents
        // that durability contract for lifecycle callers.
    }

    private void WriteException(
        string eventName,
        Exception exception,
        IReadOnlyDictionary<string, object?>? fields,
        string level)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var errorFields = new Dictionary<string, object?>(fields ?? new Dictionary<string, object?>())
        {
            ["exceptionType"] = exception.GetType().FullName,
            ["message"] = exception.Message,
            ["hResult"] = $"0x{exception.HResult:X8}",
            ["source"] = exception.Source,
            ["targetSite"] = exception.TargetSite?.ToString(),
            ["stackTrace"] = exception.ToString(),
        };
        Write(eventName, errorFields, level);
    }

    private void Write(
        string eventName,
        IReadOnlyDictionary<string, object?>? fields,
        string level)
    {
        var safeEventName = string.IsNullOrWhiteSpace(eventName) ? "UnnamedEvent" : eventName;
        var normalizedFields = NormalizeFields(fields);
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SchemaVersion,
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["sequence"] = Interlocked.Increment(ref sequence),
            ["sessionId"] = sessionId,
            ["processId"] = Environment.ProcessId,
            ["threadId"] = Environment.CurrentManagedThreadId,
            ["event"] = safeEventName,
            ["level"] = level,
            ["data"] = normalizedFields,
        };

        string line;
        try
        {
            line = JsonSerializer.Serialize(payload, JsonOptions);
        }
        catch (Exception exception)
        {
            line = JsonSerializer.Serialize(new
            {
                schemaVersion = SchemaVersion,
                timestampUtc = DateTimeOffset.UtcNow.ToString("O"),
                sequence = Interlocked.Increment(ref sequence),
                sessionId,
                processId = Environment.ProcessId,
                threadId = Environment.CurrentManagedThreadId,
                @event = "Logging.SerializationFailed",
                level = "error",
                data = new
                {
                    originalEvent = safeEventName,
                    exceptionType = exception.GetType().FullName,
                    hResult = $"0x{exception.HResult:X8}",
                },
            }, JsonOptions);
        }

        try
        {
            lock (sync)
            {
                Directory.CreateDirectory(logDirectory);
                var path = GetWritablePath(DateTime.UtcNow);
                using var stream = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    options: FileOptions.WriteThrough);
                using var writer = new StreamWriter(stream, Utf8NoBom);
                writer.WriteLine(line);
                writer.Flush();
                stream.Flush(flushToDisk: true);
                // Retention only changes when a new file starts, so scan the directory once per
                // file instead of once per event (every scan stats every retained log file).
                if (!string.Equals(path, lastPrunedPath, StringComparison.OrdinalIgnoreCase))
                {
                    PruneOldFiles();
                    lastPrunedPath = path;
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger write failed: {exception}");
        }

        System.Diagnostics.Trace.WriteLine(line);
    }

    private string GetWritablePath(DateTime utcNow)
    {
        Directory.CreateDirectory(logDirectory);
        var prefix = Path.Combine(logDirectory, $"bthaven-{utcNow:yyyyMMdd}");
        var path = $"{prefix}.jsonl";
        if (!File.Exists(path) || new FileInfo(path).Length < MaxFileBytes)
        {
            return path;
        }

        for (var index = 1; index < 100; index++)
        {
            path = $"{prefix}-{index:00}.jsonl";
            if (!File.Exists(path) || new FileInfo(path).Length < MaxFileBytes)
            {
                return path;
            }
        }

        return $"{prefix}-{DateTime.UtcNow:HHmmssfff}.jsonl";
    }

    private void PruneOldFiles()
    {
        try
        {
            var oldFiles = Directory.EnumerateFiles(logDirectory, "bthaven-*.jsonl")
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .Skip(MaxRetainedFiles)
                .ToArray();
            foreach (var oldFile in oldFiles)
            {
                File.Delete(oldFile);
            }
        }
        catch
        {
            // Logging must never fail the operation it is observing.
        }
    }

    private static Dictionary<string, object?> NormalizeFields(IReadOnlyDictionary<string, object?>? fields)
    {
        var normalized = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (fields is null)
        {
            return normalized;
        }

        foreach (var pair in fields)
        {
            normalized[pair.Key] = NormalizeValue(pair.Key, pair.Value);
        }

        return normalized;
    }

    private static object? NormalizeValue(string key, object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (IsSecretKey(key))
        {
            return "[REDACTED]";
        }

        if (value is byte[] bytes)
        {
            return new { type = "binary", length = bytes.Length, content = "[NOT_LOGGED]" };
        }

        if (value is ReadOnlyMemory<byte> memory)
        {
            return new { type = "binary", length = memory.Length, content = "[NOT_LOGGED]" };
        }

        if (value is Exception exception)
        {
            return new
            {
                exceptionType = exception.GetType().FullName,
                message = RedactText(exception.Message),
                hResult = $"0x{exception.HResult:X8}",
                stackTrace = exception.ToString(),
            };
        }

        if (value is string text)
        {
            return RedactText(text);
        }

        if (value is IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in dictionary)
            {
                var entryKey = entry.Key?.ToString() ?? "unknown";
                result[entryKey] = NormalizeValue(entryKey, entry.Value);
            }

            return result;
        }

        if (value is IEnumerable enumerable)
        {
            var result = new List<object?>();
            foreach (var item in enumerable)
            {
                result.Add(NormalizeValue(key, item));
            }

            return result;
        }

        return value.GetType().IsEnum ? value.ToString() : value;
    }

    private static string RedactText(string text)
    {
        return SecretAssignment.Replace(text, "$1=[REDACTED]");
    }

    private static bool IsSecretKey(string key)
    {
        var compact = key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        return compact.Contains("password", StringComparison.Ordinal)
            || compact.Contains("passwd", StringComparison.Ordinal)
            || compact.Contains("token", StringComparison.Ordinal)
            || compact.Contains("secret", StringComparison.Ordinal)
            || compact.Contains("authorization", StringComparison.Ordinal)
            || compact.Contains("cookie", StringComparison.Ordinal)
            || compact.Contains("privatekey", StringComparison.Ordinal)
            || compact.Contains("connectionstring", StringComparison.Ordinal)
            || compact.Equals("apikey", StringComparison.Ordinal);
    }

    internal static string RedactJsonLine(string line, Func<string, string?> pseudonymize)
    {
        try
        {
            var node = JsonNode.Parse(line);
            if (node is not JsonObject)
            {
                return "[REDACTED_INVALID_LOG_LINE]";
            }

            RedactExportNode(node, pseudonymize);
            return node.ToJsonString(JsonOptions);
        }
        catch
        {
            return "[REDACTED_INVALID_LOG_LINE]";
        }
    }

    private static void RedactExportNode(JsonNode node, Func<string, string?> pseudonymize)
    {
        if (node is JsonObject jsonObject)
        {
            foreach (var property in jsonObject.ToArray())
            {
                if (IsExportSensitiveKey(property.Key))
                {
                    jsonObject[property.Key] = property.Value is JsonValue value && value.TryGetValue<string>(out var text)
                        ? RedactExportValue(property.Key, text, pseudonymize)
                        : "[REDACTED]";
                    continue;
                }

                if (property.Value is not null)
                {
                    RedactExportNode(property.Value, pseudonymize);
                }
            }
        }
        else if (node is JsonArray jsonArray)
        {
            foreach (var item in jsonArray)
            {
                if (item is not null)
                {
                    RedactExportNode(item, pseudonymize);
                }
            }
        }
    }

    private static string RedactExportValue(string key, string value, Func<string, string?> pseudonymize)
    {
        var compact = key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        return IsSecretKey(key) || compact is "message" or "stacktrace"
            ? "[REDACTED]"
            : pseudonymize(value) ?? "[REDACTED]";
    }

    private static bool IsExportSensitiveKey(string key)
    {
        if (IsSecretKey(key))
        {
            return true;
        }

        var compact = key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        // These describe protocols/services or local execution, not device identity.
        if (compact is "uuid" or "serviceuuid" or "characteristicuuid" or "descriptoruuid"
            or "serviceid" or "protocolid" or "processid" or "threadid")
        {
            return false;
        }

        return compact is "id" or "deviceid" or "containerid" or "address" or "name"
            or "friendlyname" or "manufacturer" or "model" or "path" or "process"
            or "commandline" or "username" or "user" or "message" or "stacktrace"
            or "logicalkey" or "selector" or "hostname" or "devicename" or "endpointname"
            || compact.EndsWith("address", StringComparison.Ordinal)
            || compact.EndsWith("id", StringComparison.Ordinal)
            || compact.EndsWith("selector", StringComparison.Ordinal)
            || (compact.StartsWith("logical", StringComparison.Ordinal)
                && compact.EndsWith("key", StringComparison.Ordinal));
    }

}
