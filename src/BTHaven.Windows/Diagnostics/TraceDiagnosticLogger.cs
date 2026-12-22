using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BTHaven.Core.Settings;

namespace BTHaven.Windows.Diagnostics;

/// <summary>
/// Durable local JSONL diagnostics. Events are queued in memory and written in batches off the
/// calling thread, so logging never costs the UI or a Bluetooth handler a disk write; errors,
/// <see cref="Flush"/> and <see cref="Dispose"/> write the queue to disk before returning, and every
/// read writes it first. A crash can lose at most the last <see cref="WriteDelay"/> of non-error
/// events. The write of a shared log file is serialized with other app instances by a named mutex;
/// while that gate cannot be acquired the events stay queued (bounded, oldest dropped first), so the
/// shared file is never appended or pruned without owning the gate. Retention keeps
/// the newest files according to the shared setting file in the log directory, so every instance
/// prunes with the value the user chose. Raw audio is never logged. Local files retain raw device identities; only redacted reads and diagnostics
/// exports pseudonymize them.
/// </summary>
public sealed class TraceDiagnosticLogger : IWindowsDiagnosticLogger, IDisposable
{
    /// <summary>Set to 1 to also record Trace and Debug events, which are off by default.</summary>
    internal const string VerboseVariable = "BTHAVEN_VERBOSE_LOG";
    private const string SchemaVersion = "3";
    private const long MaxFileBytes = 10 * 1024 * 1024;
    /// <summary>File shared by every writer that keeps the newest files; the value is re-read at prune time.</summary>
    internal const string RetentionFileName = "retention.json";
    private const int FileGateTimeoutMilliseconds = 5_000;
    // Reached only when another process holds the log for minutes.
    private const int MaxPendingLines = 10_000;
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Regex SecretAssignment = new(
        @"(?i)(password|passwd|token|secret|authorization|cookie|private[_ -]?key|connection[_ -]?string)\s*[:=]\s*[^\s,;]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static TraceDiagnosticLogger Instance { get; } = CreateShared();

    // Held while touching the log files; always taken after the file gate.
    private readonly object sync = new();
    // Guards the queue and the flags below; never held during I/O.
    private readonly object pendingSync = new();
    private readonly Queue<string> pending = new();
    private readonly Timer writeTimer;
    private bool writeScheduled;
    private bool writing;
    private bool unsynced;
    private bool disposed;
    private readonly bool verbose;
    private readonly string logDirectory;
    // Criado uma unica vez, de forma thread-safe. A criacao nunca espera pelo mutex: a espera
    // fica em AcquireFileGate, fora de qualquer lock, para uma escrita concorrente nao segurar a
    // secao critica enquanto aguarda outra instancia. Uma criacao que falha fica memorizada como
    // null (nao ha flag separada a manter coerente).
    private readonly Lazy<Mutex?> fileGate;
    private readonly string sessionId = Guid.NewGuid().ToString("N");
    private long sequence;
    private string? lastWrittenPath;

    public TraceDiagnosticLogger(string? logDirectory = null, bool verbose = false)
    {
        this.verbose = verbose;
        writeTimer = new Timer(_ => WriteInBackground());
        this.logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BTHaven",
            "Logs");
        fileGate = new Lazy<Mutex?>(CreateFileGate, LazyThreadSafetyMode.ExecutionAndPublication);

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

    // The shared instance lives as long as the process, so the process exit is what disposes it: that
    // covers the app and every tool that logs through it, whichever way they end.
    private static TraceDiagnosticLogger CreateShared()
    {
        var logger = new TraceDiagnosticLogger(
            verbose: Environment.GetEnvironmentVariable(VerboseVariable) == "1");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => logger.Dispose();
        return logger;
    }

    public string LogDirectory => logDirectory;

    public string SessionId => sessionId;

    /// <summary>
    /// Every event this logger writes, including the ones that could only reach
    /// <see cref="System.Diagnostics.Trace"/> because the file gate was unavailable. The handler
    /// runs on the writing thread and must be cheap; failures inside it never fail the log write.
    /// </summary>
    public event EventHandler<DiagnosticLogEntry>? EntryPublished;

    /// <summary>
    /// Tempo maximo que uma escrita espera pelo gate de outra instancia; passado isso os eventos
    /// ficam na fila e a escrita e tentada de novo. Ajustavel para um teste exercitar o caminho sem
    /// esperar os 5 s.
    /// </summary>
    internal TimeSpan FileGateTimeout { get; init; } = TimeSpan.FromMilliseconds(FileGateTimeoutMilliseconds);

    /// <summary>
    /// Quantos arquivos de log a retencao mantem. O valor e lido do arquivo compartilhado do
    /// diretorio de log a cada poda, entao uma instancia ja em execucao nunca poda com um limite
    /// antigo depois que o usuario mudou a opcao em outra janela.
    /// </summary>
    public int RetentionFileLimit => ReadRetentionFileLimit();

    /// <summary>
    /// Persiste o limite no arquivo compartilhado do diretorio de log (fonte unica para todas as
    /// instancias) e devolve false quando o gate nao pode ser adquirido, para a UI nao afirmar que
    /// salvou algo que nao foi gravado.
    /// </summary>
    public bool TrySaveRetentionFileLimit(int maxFiles)
    {
        var limit = AppSettingsPolicy.ClampRetentionFileLimit(maxFiles);
        using var gate = AcquireFileGate();
        if (gate is null)
        {
            return false;
        }

        lock (sync)
        {
            var path = Path.Combine(logDirectory, RetentionFileName);
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(logDirectory);
                var payload = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["maxFiles"] = limit,
                };
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 512,
                    options: FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, Utf8NoBom))
                {
                    writer.Write(payload.ToJsonString(JsonOptions));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                // Substituicao atomica: um leitor nunca ve um ajuste pela metade, e uma queda no
                // meio da gravacao deixa apenas o temporario, que o finally limpa.
                File.Move(tempPath, path, overwrite: true);
                return true;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger retention setting write failed: {exception}");
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger retention setting cleanup failed: {exception}");
                }
            }
        }
    }

    /// <summary>Aplica o limite compartilhado agora, em vez de esperar o proximo rollover.</summary>
    public void EnforceRetention()
    {
        using var gate = AcquireFileGate();
        if (gate is null)
        {
            return;
        }

        lock (sync)
        {
            PruneOldFiles();
        }
    }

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
        if (verbose)
        {
            Write(eventName, fields, "trace");
        }
    }

    public void Debug(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (verbose)
        {
            Write(eventName, fields, "debug");
        }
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

        WriteNow(flushToDisk: false);
        var pseudonyms = redactSensitive ? new DiagnosticPseudonymMap() : null;
        // A janela pedida vive no fim das geracoes mais novas, entao a leitura comeca pela mais
        // nova e para assim que a janela esta cheia: abrir sempre todas as geracoes custaria ate
        // ~40 x 10 MiB por leitura para devolver as ultimas linhas.
        var newestFirst = new List<string>(Math.Min(maxLines, 10_000));
        try
        {
            foreach (var path in EnumerateLogFilesNewestFirst(logDirectory))
            {
                if (newestFirst.Count >= maxLines)
                {
                    break;
                }

                try
                {
                    AppendNewestLines(path, maxLines - newestFirst.Count, newestFirst);
                }
                catch (Exception exception)
                {
                    // A retencao (ou outra instancia) pode apagar a geracao entre a enumeracao e a
                    // leitura: pular o arquivo que sumiu e melhor que perder a janela inteira.
                    System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger read failed for {path}: {exception}");
                }
            }
        }
        catch (Exception exception)
        {
            newestFirst.Insert(0, SerializeReadFailure(exception));
        }

        // A falha de leitura e o evento mais novo; a sobra mais antiga sai da janela.
        if (newestFirst.Count > maxLines)
        {
            newestFirst.RemoveRange(maxLines, newestFirst.Count - maxLines);
        }

        newestFirst.Reverse();
        if (pseudonyms is null)
        {
            return newestFirst;
        }

        // A redacao roda em ordem cronologica sobre a janela escolhida: os pseudonimos saem na
        // ordem em que os eventos aparecem (como antes) e as linhas descartadas nao pagam a
        // desserializacao.
        for (var index = 0; index < newestFirst.Count; index++)
        {
            newestFirst[index] = RedactJsonLine(newestFirst[index], pseudonyms.Redact);
        }

        return newestFirst;
    }

    /// <summary>
    /// Reads the newest events as structured entries for the activity surface. Lines that are not
    /// objects with an event name (foreign files, truncated writes) are skipped.
    /// </summary>
    public IReadOnlyList<DiagnosticLogEntry> ReadRecentEntries(int maxEntries = 500)
    {
        if (maxEntries <= 0)
        {
            return [];
        }

        var entries = new List<DiagnosticLogEntry>(Math.Min(maxEntries, 512));
        foreach (var line in ReadRecent(maxEntries))
        {
            if (DiagnosticLogEntry.TryParse(line) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    // Le um arquivo em ordem cronologica e acrescenta ao destino apenas as suas linhas mais
    // novas, em ordem invertida. Como as geracoes sao percorridas da mais nova para a mais
    // antiga, toda linha descartada aqui e mais antiga que a pior linha ja coletada.
    private static void AppendNewestLines(string path, int limit, List<string> destination)
    {
        if (limit <= 0)
        {
            return;
        }

        var tail = new Queue<string>(Math.Min(limit, 4096));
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

            tail.Enqueue(line);
            while (tail.Count > limit)
            {
                tail.Dequeue();
            }
        }

        var buffered = tail.ToArray();
        for (var index = buffered.Length - 1; index >= 0; index--)
        {
            destination.Add(buffered[index]);
        }
    }

    // Ordena as geracoes da mais nova para a mais antiga pela data e pela sequencia de rollover
    // lidas do nome. Ordenar os caminhos como texto inverteria as geracoes do dia
    // ("bthaven-20260901-01.jsonl" vem antes de "bthaven-20260901.jsonl" porque '-' < '.'), e a
    // janela "mais recente" mostraria justamente as linhas antigas do dia.
    private static IEnumerable<string> EnumerateLogFilesNewestFirst(string directory) =>
        Directory.EnumerateFiles(directory, "bthaven-*.jsonl")
            .Select(path => (Path: path, Generation: DescribeGeneration(path)))
            .OrderByDescending(entry => entry.Generation.Date)
            .ThenByDescending(entry => entry.Generation.Sequence)
            .ThenByDescending(entry => entry.Generation.LastWriteUtc)
            .ThenByDescending(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .Select(entry => entry.Path);

    // bthaven-YYYYMMDD.jsonl (base, a primeira geracao do dia) | bthaven-YYYYMMDD-NN.jsonl
    // (rollover) | bthaven-YYYYMMDD-HHmmssfff.jsonl (fallback depois de 99 rollovers).
    private static readonly Regex LogFileName = new(
        @"^bthaven-(?<date>\d{8})(?:-(?<suffix>\d{2}|\d{9}))?\.jsonl$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Fica acima de qualquer sequencia de rollover (NN, ate 99) do mesmo dia.
    private const long TimestampFallbackSequenceBase = 1_000_000_000;

    private static LogGeneration DescribeGeneration(string path)
    {
        DateTime lastWriteUtc;
        try
        {
            lastWriteUtc = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            // O mtime e apenas desempate: um arquivo ilegivel nao pode derrubar a ordenacao.
            lastWriteUtc = DateTime.MinValue;
        }

        var match = LogFileName.Match(Path.GetFileName(path));
        if (!match.Success
            || !DateTime.TryParseExact(
                match.Groups["date"].Value,
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var date))
        {
            // Nome fora do padrao (arquivo de outra ferramenta/versao) fica antes das geracoes
            // conhecidas: ele nunca deve esconder a ultima linha conhecida.
            return new LogGeneration(DateTime.MinValue, 0, lastWriteUtc);
        }

        if (!match.Groups["suffix"].Success)
        {
            return new LogGeneration(date, 0, lastWriteUtc);
        }

        var suffix = match.Groups["suffix"].Value;
        return suffix.Length == 2
            ? new LogGeneration(date, long.Parse(suffix, CultureInfo.InvariantCulture), lastWriteUtc)
            : new LogGeneration(
                date,
                TimestampFallbackSequenceBase + long.Parse(suffix, CultureInfo.InvariantCulture),
                lastWriteUtc);
    }

    private readonly record struct LogGeneration(DateTime Date, long Sequence, DateTime LastWriteUtc);

    private static string SerializeReadFailure(Exception exception) =>
        JsonSerializer.Serialize(new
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

    /// <summary>Writes every queued event to disk before returning.</summary>
    public void Flush() => WriteNow(flushToDisk: true);

    /// <summary>Writes the queue and stops the background writer. Later events are written on the calling thread.</summary>
    public void Dispose()
    {
        lock (pendingSync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        writeTimer.Dispose();
        WritePending(flushToDisk: true);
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
        var now = DateTimeOffset.UtcNow;
        var entrySequence = Interlocked.Increment(ref sequence);
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SchemaVersion,
            ["timestampUtc"] = now.ToString("O"),
            ["sequence"] = entrySequence,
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
                timestampUtc = now.ToString("O"),
                sequence = entrySequence,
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

        // A visualizacao em tempo real recebe o mesmo evento que vai para o arquivo, inclusive
        // quando o gate do arquivo nao pode ser adquirido. A conversao dos campos e feita uma vez
        // e nunca pode derrubar a escrita.
        DiagnosticLogEntry entry;
        try
        {
            entry = new DiagnosticLogEntry
            {
                TimestampUtc = now,
                Level = level,
                Event = safeEventName,
                SessionId = sessionId,
                Sequence = entrySequence,
                Data = DiagnosticLogEntry.ToDisplayData(normalizedFields),
            };
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger entry conversion failed: {exception}");
            entry = new DiagnosticLogEntry
            {
                TimestampUtc = now,
                Level = level,
                Event = safeEventName,
                SessionId = sessionId,
                Sequence = entrySequence,
                Data = new Dictionary<string, string?>(),
            };
        }

        Enqueue(line, writeNow: level is "error" or "critical");
        System.Diagnostics.Trace.WriteLine(line);
        PublishEntry(entry);
    }

    private void Enqueue(string line, bool writeNow)
    {
        lock (pendingSync)
        {
            if (pending.Count >= MaxPendingLines)
            {
                // The gap stays visible in the file: the sequence numbers of a session are contiguous.
                pending.Dequeue();
            }

            pending.Enqueue(line);
            writeNow |= disposed;
            if (!writeNow)
            {
                ScheduleWriteLocked(WriteDelay);
            }
        }

        if (writeNow)
        {
            WriteNow(flushToDisk: true);
        }
    }

    // Must be called with `pendingSync` held.
    private void ScheduleWriteLocked(TimeSpan delay)
    {
        if (!writeScheduled && !disposed)
        {
            writeScheduled = true;
            writeTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void WriteInBackground()
    {
        var written = WritePending(flushToDisk: false);
        lock (pendingSync)
        {
            writeScheduled = false;
            if (pending.Count > 0)
            {
                ScheduleWriteLocked(written ? WriteDelay : RetryDelay);
            }
        }
    }

    private void WriteNow(bool flushToDisk)
    {
        if (!WritePending(flushToDisk))
        {
            lock (pendingSync)
            {
                ScheduleWriteLocked(RetryDelay);
            }
        }
    }

    // Writes everything queued so far, including a batch another thread is still writing. Returns
    // false when the events are still queued because the file could not be opened for writing.
    private bool WritePending(bool flushToDisk)
    {
        lock (pendingSync)
        {
            if (pending.Count == 0 && !writing && !(flushToDisk && unsynced))
            {
                return true;
            }
        }

        // O diretorio e compartilhado com outros processos: o mutex nomeado serializa escolher o
        // arquivo, anexar e podar, para dois processos nao escolherem a mesma geracao de rollover,
        // nao entrelacarem linhas e nao apagarem o arquivo que o outro esta anexando. Sem a posse do
        // gate nada e gravado: os eventos esperam na fila e a operacao observada nao falha.
        using var gate = AcquireFileGate();
        if (gate is null)
        {
            return false;
        }

        lock (sync)
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                var path = GetWritablePath(DateTime.UtcNow);
                using var stream = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                // Only an open file takes the batch, so a file that cannot be opened loses nothing.
                string[] batch;
                lock (pendingSync)
                {
                    batch = pending.ToArray();
                    pending.Clear();
                    writing = true;
                }

                try
                {
                    using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true);
                    foreach (var line in batch)
                    {
                        writer.WriteLine(line);
                    }

                    writer.Flush();
                    stream.Flush(flushToDisk);
                }
                finally
                {
                    lock (pendingSync)
                    {
                        writing = false;
                        unsynced = !flushToDisk;
                    }
                }

                // Retention only has to run when a write rolls over to another file: log files are
                // created here and nowhere else, so nothing can age out between rollovers. The first
                // write of a session prunes too, which enforces the limit at startup.
                if (!string.Equals(path, lastWrittenPath, StringComparison.OrdinalIgnoreCase))
                {
                    lastWrittenPath = path;
                    PruneOldFiles();
                }

                return true;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger write failed: {exception}");
                return false;
            }
        }
    }

    private void PublishEntry(DiagnosticLogEntry entry)
    {
        try
        {
            EntryPublished?.Invoke(this, entry);
        }
        catch (Exception exception)
        {
            // Um observador da visualizacao nunca pode falhar a operacao registrada.
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger observer failed: {exception}");
        }
    }


    // O nome deriva do diretorio: instancias do mesmo app calculam o mesmo nome, e diretorios
    // diferentes (loggers de teste, por exemplo) nao se bloqueiam. Sem prefixo de namespace, o
    // nome vive na sessao, que e o escopo em que as instancias compartilham o arquivo.
    internal static string FileGateName(string logDirectory) =>
        "BTHaven.Diagnostics.Write."
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logDirectory)))[..32];

    private Mutex? CreateFileGate()
    {
        try
        {
            return new Mutex(initiallyOwned: false, FileGateName(logDirectory));
        }
        catch (Exception exception)
        {
            // Logging nunca pode falhar por causa do lock: sem o gate os eventos seguem apenas
            // para o Trace (ver WritePending), nunca para o arquivo compartilhado.
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger could not open the cross-process write gate: {exception}");
            return null;
        }
    }

    // Retorna a posse do mutex ou null quando ela nao esta disponivel. Nao ha espera sob lock:
    // a criacao do handle e feita uma vez pelo Lazy e a espera acontece so aqui.
    private IDisposable? AcquireFileGate()
    {
        var gate = fileGate.Value;
        if (gate is null)
        {
            return null;
        }

        try
        {
            if (!gate.WaitOne(FileGateTimeout))
            {
                System.Diagnostics.Trace.WriteLine("BTHaven diagnostic logger write gate timed out; keeping the shared log untouched");
                return null;
            }

            return new GateLease(gate);
        }
        catch (AbandonedMutexException)
        {
            // A instancia que segurava o mutex morreu: a posse passou para nos.
            return new GateLease(gate);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger write gate failed: {exception}");
            return null;
        }
    }

    // Solta o mutex (o objeto fica vivo junto com o logger, em vez de ser descartado a cada
    // escrita) e mantem a posse dentro da thread que a adquiriu.
    private sealed class GateLease(Mutex gate) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                gate.ReleaseMutex();
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger write gate release failed: {exception}");
            }
        }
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
            var limit = ReadRetentionFileLimit();
            var oldFiles = Directory.EnumerateFiles(logDirectory, "bthaven-*.jsonl")
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .Skip(limit)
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

    // Le sempre do arquivo compartilhado, sem cache: o limite pertence ao diretorio de log, nao ao
    // processo, entao outra instancia ja em execucao passa a podar com o valor novo.
    private int ReadRetentionFileLimit()
    {
        try
        {
            var path = Path.Combine(logDirectory, RetentionFileName);
            if (!File.Exists(path))
            {
                return AppSettingsPolicy.DefaultRetentionFileLimit;
            }

            var node = JsonNode.Parse(File.ReadAllText(path, Utf8NoBom));
            return node is JsonObject jsonObject
                && jsonObject["maxFiles"] is JsonValue value
                && value.TryGetValue<int>(out var maxFiles)
                    ? AppSettingsPolicy.ClampRetentionFileLimit(maxFiles)
                    : AppSettingsPolicy.DefaultRetentionFileLimit;
        }
        catch (Exception exception)
        {
            // Um arquivo de ajuste ilegivel nao pode mudar a retencao nem falhar a poda.
            System.Diagnostics.Trace.WriteLine($"BTHaven diagnostic logger retention setting read failed: {exception}");
            return AppSettingsPolicy.DefaultRetentionFileLimit;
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
