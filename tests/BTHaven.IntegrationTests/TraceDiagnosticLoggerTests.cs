using System.Text.Json;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.IntegrationTests;

public sealed class TraceDiagnosticLoggerTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void Persists_all_levels_and_exception_details_as_structured_jsonl()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory, verbose: true);
            logger.Trace("Test.Trace", new Dictionary<string, object?> { ["value"] = 1 });
            logger.Debug("Test.Debug");
            logger.Info("Test.Info", new Dictionary<string, object?> { ["deviceId"] = "secret-device-id" });
            logger.Warning("Test.Warning");
            logger.Error("Test.Error", new InvalidOperationException("boom"));
            logger.Critical("Test.Critical", new InvalidOperationException("critical"));

            var lines = logger.ReadRecent(100);

            Assert.True(lines.Count >= 7);
            foreach (var line in lines)
            {
                using var document = JsonDocument.Parse(line);
                Assert.True(document.RootElement.TryGetProperty("timestampUtc", out _));
                Assert.True(document.RootElement.TryGetProperty("event", out _));
                Assert.True(document.RootElement.TryGetProperty("level", out _));
                Assert.True(document.RootElement.TryGetProperty("data", out _));
            }

            Assert.Contains(lines, line => line.Contains("Test.Trace", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("Test.Critical", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));

            var redacted = logger.ReadRecent(100, redactSensitive: true);
            Assert.DoesNotContain(redacted, line => line.Contains("secret-device-id", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Publishes_each_entry_live_and_reads_it_back_as_structured_data()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            DiagnosticLogEntry? published = null;
            logger.EntryPublished += (_, entry) => published = entry;

            logger.Info("Test.Live", new Dictionary<string, object?>
            {
                ["deviceId"] = "device-1",
                ["name"] = "Phone",
                ["connected"] = true,
                ["attempt"] = 2,
            });

            Assert.NotNull(published);
            Assert.Equal("Test.Live", published!.Event);
            Assert.Equal("info", published.Level);
            Assert.Equal(logger.SessionId, published.SessionId);
            Assert.Equal("device-1", published.Field("deviceId"));
            Assert.Equal("true", published.Field("connected"));
            Assert.Equal("2", published.Field("attempt"));

            var entries = logger.ReadRecentEntries(50);
            var read = Assert.Single(entries, entry => entry.Event == "Test.Live");
            Assert.Equal(published.SessionId, read.SessionId);
            Assert.Equal(published.Sequence, read.Sequence);
            Assert.Equal("Phone", read.Field("name"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Redacted_exception_logs_hide_device_identity_but_keep_type_and_hresult()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        const string deviceId = "device-sensitive-123";
        const string deviceName = "Living Room Headset";
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            var exception = new InvalidOperationException($"deviceId={deviceId}; name={deviceName}");

            logger.Error("Test.SensitiveError", exception);

            var redacted = logger.ReadRecent(100, redactSensitive: true);
            var line = Assert.Single(redacted, item => item.Contains("Test.SensitiveError", StringComparison.Ordinal));

            Assert.DoesNotContain(deviceId, line, StringComparison.Ordinal);
            Assert.DoesNotContain(deviceName, line, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", line, StringComparison.Ordinal);
            Assert.Contains("InvalidOperationException", line, StringComparison.Ordinal);
            Assert.Contains("hResult", line, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Redacted_reads_use_fresh_pseudonyms_without_changing_local_logs_or_service_metadata()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        const string deviceId = "private-device-id";
        const string serviceUuid = "0000180f-0000-1000-8000-00805f9b34fb";
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            logger.Info("Test.Pseudonyms", new Dictionary<string, object?>
            {
                ["deviceId"] = deviceId,
                ["deviceUuid"] = deviceId,
                ["nested"] = new[] { new Dictionary<string, object?> { ["endpointId"] = deviceId } },
                ["serviceUuid"] = serviceUuid,
                ["serviceId"] = serviceUuid,
                ["hResult"] = "0x80070005",
                ["status"] = "Success",
            });
            var raw = Assert.Single(logger.ReadRecent(), line => line.Contains("Test.Pseudonyms", StringComparison.Ordinal));
            using var rawDocument = JsonDocument.Parse(raw);
            var pseudonyms = new List<string>();
            for (var index = 0; index < 2; index++)
            {
                var line = Assert.Single(logger.ReadRecent(redactSensitive: true), item => item.Contains("Test.Pseudonyms", StringComparison.Ordinal));
                Assert.DoesNotContain(deviceId, line, StringComparison.Ordinal);
                using var document = JsonDocument.Parse(line);
                var data = document.RootElement.GetProperty("data");
                var pseudonym = data.GetProperty("deviceId").GetString()!;
                Assert.Equal(pseudonym, data.GetProperty("nested")[0].GetProperty("endpointId").GetString());
                Assert.Equal(pseudonym, data.GetProperty("deviceUuid").GetString());
                Assert.Equal(serviceUuid, data.GetProperty("serviceUuid").GetString());
                Assert.Equal(serviceUuid, data.GetProperty("serviceId").GetString());
                Assert.Equal("0x80070005", data.GetProperty("hResult").GetString());
                Assert.Equal("Success", data.GetProperty("status").GetString());
                foreach (var field in new[] { "timestampUtc", "sequence", "processId", "threadId", "level", "event" })
                {
                    Assert.Equal(rawDocument.RootElement.GetProperty(field).ToString(), document.RootElement.GetProperty(field).ToString());
                }
                pseudonyms.Add(pseudonym);
            }
            Assert.NotEqual(pseudonyms[0], pseudonyms[1]);
            Assert.Equal(raw, Assert.Single(logger.ReadRecent(), line => line.Contains("Test.Pseudonyms", StringComparison.Ordinal)));
            Assert.Contains(deviceId, raw, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Redacted_reads_do_not_pass_through_nonobject_or_malformed_log_records()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        const string identity = "private-corrupted-record";
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            logger.Flush();
            File.AppendAllLines(logger.CurrentLogPath!, [identity, $"\"{identity}\"", $"[\"{identity}\"]"]);

            var lines = logger.ReadRecent(redactSensitive: true);

            Assert.DoesNotContain(lines, line => line.Contains(identity, StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("Logging.SessionStarted", StringComparison.Ordinal));
            Assert.Contains(logger.ReadRecent(), line => line.Contains(identity, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Retention_prunes_on_a_new_log_file_instead_of_on_every_write()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var today = DateTime.UtcNow.ToString("yyyyMMdd");
            // A full file forces the first write to roll over to "-01".
            File.WriteAllBytes(
                Path.Combine(directory, $"bthaven-{today}.jsonl"),
                new byte[10 * 1024 * 1024]);
            for (var index = 0; index < 41; index++)
            {
                var older = Path.Combine(directory, $"bthaven-old-{index:00}.jsonl");
                File.WriteAllText(older, "{}\n");
                File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-index - 1));
            }

            using var logger = new TraceDiagnosticLogger(directory);
            logger.Info("Test.FirstWrite");
            logger.Flush();

            Assert.Equal(40, LogFiles(directory).Length);

            // A file that appears between rollovers survives, because retention does not run on
            // every write.
            var lateArrival = Path.Combine(directory, "bthaven-late.jsonl");
            File.WriteAllText(lateArrival, "{}\n");
            File.SetLastWriteTimeUtc(lateArrival, DateTime.UtcNow.AddHours(-50));

            logger.Info("Test.SecondWrite");
            logger.Flush();

            Assert.True(File.Exists(lateArrival));

            // The next rollover prunes again, so the retained file count stays bounded.
            var current = logger.CurrentLogPath;
            Assert.NotNull(current);
            File.WriteAllBytes(current!, new byte[10 * 1024 * 1024]);

            logger.Info("Test.ThirdWrite");
            logger.Flush();

            Assert.False(File.Exists(lateArrival));
            Assert.Equal(40, LogFiles(directory).Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Base_file_precedes_its_rollovers_and_the_window_returns_the_newest_lines()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var today = DateTime.UtcNow.ToString("yyyyMMdd");
        var yesterday = DateTime.UtcNow.AddDays(-1).ToString("yyyyMMdd");
        try
        {
            // O arquivo base do dia e a primeira geracao e recebe as linhas mais antigas; os
            // rollovers -01/-02 e o fallback com hora (-HHmmssfff) vem depois. Ordenar os
            // caminhos como texto colocaria "-01" antes do base ('-' < '.') e a janela "mais
            // recente" devolveria o comeco do dia.
            using var logger = new TraceDiagnosticLogger(directory);
            logger.Flush();
            WriteSynthetic(directory, $"bthaven-{yesterday}.jsonl", "yesterday-1", "yesterday-2");
            WriteSynthetic(directory, $"bthaven-{today}.jsonl", "base-1", "base-2");
            WriteSynthetic(directory, $"bthaven-{today}-01.jsonl", "rollover-1", "rollover-2");
            WriteSynthetic(directory, $"bthaven-{today}-02.jsonl", "rollover-3");
            WriteSynthetic(directory, $"bthaven-{today}-235959999.jsonl", "fallback-1");

            Assert.Equal(
                new[]
                {
                    "yesterday-1", "yesterday-2",
                    "base-1", "base-2",
                    "rollover-1", "rollover-2", "rollover-3",
                    "fallback-1",
                },
                Synthetic(logger.ReadRecent(maxLines: 100)));

            // A janela atravessa a fronteira das geracoes: parte do base, o rollover inteiro e o
            // fallback, sempre das linhas mais novas para as mais antigas.
            Assert.Equal(
                new[] { "base-2", "rollover-1", "rollover-2", "rollover-3", "fallback-1" },
                Synthetic(logger.ReadRecent(maxLines: 5)));

            Assert.Equal(
                new[] { "rollover-2", "rollover-3", "fallback-1" },
                Synthetic(logger.ReadRecent(maxLines: 3)));

            // As geracoes mais antigas que a janela nao entram, mesmo sendo as unicas com conteudo
            // marcado: a leitura para quando a janela esta cheia.
            Assert.Equal(
                new[] { "rollover-2", "rollover-3", "fallback-1" },
                Synthetic(logger.ReadRecent(maxLines: 3, redactSensitive: true)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Writes_wait_for_the_cross_instance_gate_of_the_same_log_directory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            using var otherInstance = new GateHolder(directory);
            Exception? failure;
            try
            {
                Assert.True(otherInstance.Held(TimeSpan.FromSeconds(10)), "the other instance never took the gate");

                // Only the write to the file waits for the gate, never the caller that logs.
                await Task.Run(() => logger.Info("Test.GatedWrite")).WaitAsync(TimeSpan.FromSeconds(2));

                var write = Task.Run(logger.Flush);
                var finished = await Task.WhenAny(write, Task.Delay(TimeSpan.FromMilliseconds(250)));
                Assert.NotSame(write, finished);
                otherInstance.Release();
                await write.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Contains(logger.ReadRecent(maxLines: 50), line => line.Contains("Test.GatedWrite", StringComparison.Ordinal));
            }
            finally
            {
                failure = otherInstance.Release();
            }

            Assert.Null(failure);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Events_logged_without_the_gate_leave_the_shared_file_alone_until_it_is_free()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory) { FileGateTimeout = TimeSpan.FromMilliseconds(100) };
            logger.Flush();
            using var otherInstance = new GateHolder(directory);
            Exception? failure;
            try
            {
                Assert.True(otherInstance.Held(TimeSpan.FromSeconds(10)), "the other instance never took the gate");

                // O gate fica tomado ate o timeout: em vez de anexar e podar o arquivo diario
                // compartilhado sem a posse do mutex (a colisao entre instancias que o gate
                // existe para evitar), a linha espera na fila.
                logger.Info("Test.HeldWrite");
                logger.Flush();
                Assert.DoesNotContain("Test.HeldWrite", ReadRaw(directory), StringComparison.Ordinal);
            }
            finally
            {
                failure = otherInstance.Release();
            }

            Assert.Null(failure);
            Assert.Contains(logger.ReadRecent(maxLines: 50), line => line.Contains("Test.HeldWrite", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Errors_and_dispose_put_every_earlier_event_in_the_file_before_returning()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            logger.Info("Test.BeforeError");
            logger.Error("Test.Error", new InvalidOperationException("boom"));

            var afterError = ReadRaw(directory);
            Assert.Contains("Test.BeforeError", afterError, StringComparison.Ordinal);
            Assert.Contains("Test.Error", afterError, StringComparison.Ordinal);

            logger.Info("Test.BeforeDispose");
            logger.Dispose();
            Assert.Contains("Test.BeforeDispose", ReadRaw(directory), StringComparison.Ordinal);

            // Shutdown code may still log after the logger was disposed.
            logger.Info("Test.AfterDispose");
            Assert.Contains("Test.AfterDispose", ReadRaw(directory), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Events_reach_the_file_in_the_background_and_debug_ones_only_when_verbose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            logger.Debug("Test.Debug");
            logger.Info("Test.Background");

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!ReadRaw(directory).Contains("Test.Background", StringComparison.Ordinal))
            {
                await Task.Delay(25, deadline.Token);
            }

            Assert.DoesNotContain("Test.Debug", ReadRaw(directory), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Reads the files without going through the logger, whose reads write the queue first.
    private static string ReadRaw(string directory) =>
        string.Concat(LogFiles(directory).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Two_instances_sharing_a_log_directory_keep_every_line_whole()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var first = new TraceDiagnosticLogger(directory);
            using var second = new TraceDiagnosticLogger(directory);
            var instances = new[] { first, second };
            var writers = Enumerable.Range(0, 2)
                .Select(writer => Task.Run(() =>
                {
                    for (var index = 0; index < 25; index++)
                    {
                        instances[writer].Info($"Test.Writer{writer}", new Dictionary<string, object?> { ["index"] = index });
                    }
                }))
                .ToArray();
            await Task.WhenAll(writers);

            second.Flush();
            var lines = first.ReadRecent(maxLines: 200);
            var written = lines.Where(line => line.Contains("Test.Writer", StringComparison.Ordinal)).ToArray();
            Assert.Equal(50, written.Length);
            foreach (var line in written)
            {
                using var document = JsonDocument.Parse(line);
                Assert.Equal("info", document.RootElement.GetProperty("level").GetString());
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Linhas sinteticas sao JSON valido para atravessarem tambem a leitura redigida (que
    // descarta qualquer registro que nao seja objeto JSON).
    private static void WriteSynthetic(string directory, string fileName, params string[] labels) =>
        File.AppendAllLines(
            Path.Combine(directory, fileName),
            labels.Select(label => JsonSerializer.Serialize(new
            {
                schemaVersion = "3",
                @event = "Test.Synthetic",
                data = new { label },
            })));

    private static string[] Synthetic(IReadOnlyList<string> lines) =>
        lines.Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.TryGetProperty("event", out var name)
                    && name.GetString() == "Test.Synthetic"
                        ? document.RootElement.GetProperty("data").GetProperty("label").GetString()
                        : null;
            })
            .Where(label => label is not null)
            .Select(label => label!)
            .ToArray();

    [Fact]
    [Trait("Category", "Integration")]
    public void Retention_defaults_to_40_and_is_read_from_the_shared_setting_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);

            Assert.Equal(40, logger.RetentionFileLimit);
            Assert.True(logger.TrySaveRetentionFileLimit(20));
            Assert.Equal(20, logger.RetentionFileLimit);

            var setting = Path.Combine(directory, TraceDiagnosticLogger.RetentionFileName);
            Assert.True(File.Exists(setting));
            using var document = JsonDocument.Parse(File.ReadAllText(setting));
            Assert.Equal(20, document.RootElement.GetProperty("maxFiles").GetInt32());

            // Valores fora da faixa sao limitados, e um arquivo ilegivel volta ao padrao de 40.
            Assert.True(logger.TrySaveRetentionFileLimit(1));
            Assert.Equal(10, logger.RetentionFileLimit);
            Assert.True(logger.TrySaveRetentionFileLimit(100_000));
            Assert.Equal(500, logger.RetentionFileLimit);
            File.WriteAllText(setting, "not-json");
            Assert.Equal(40, logger.RetentionFileLimit);
            File.Delete(setting);
            Assert.Equal(40, logger.RetentionFileLimit);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Retention_setting_written_by_one_writer_prunes_in_another_instance()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var first = new TraceDiagnosticLogger(directory);
            using var second = new TraceDiagnosticLogger(directory);
            first.Flush();
            second.Flush();
            Assert.True(first.TrySaveRetentionFileLimit(10));

            // A segunda instancia ja estava em execucao: o limite novo chega a ela pela leitura do
            // arquivo compartilhado na hora da poda, sem cache por processo.
            Assert.Equal(10, second.RetentionFileLimit);

            // As geracoes sinteticas ficam estritamente mais antigas que o arquivo real da sessao,
            // para a contagem nao depender do relogio.
            var sessionFile = Assert.Single(LogFiles(directory));
            var sessionWriteTime = File.GetLastWriteTimeUtc(sessionFile);
            for (var index = 0; index < 14; index++)
            {
                var path = Path.Combine(directory, $"bthaven-test-{index:00}.jsonl");
                File.WriteAllText(path, "{}\n");
                File.SetLastWriteTimeUtc(path, sessionWriteTime.AddMinutes(-index - 1));
            }

            second.EnforceRetention();

            // 1 arquivo real (o mais novo) + 14 geracoes: a poda mantem as 10 mais novas.
            Assert.Equal(10, LogFiles(directory).Length);
            var remaining = Directory.GetFiles(directory, "bthaven-test-*.jsonl");
            Assert.Equal(9, remaining.Length);
            Assert.DoesNotContain(Path.Combine(directory, "bthaven-test-13.jsonl"), remaining);
            // O arquivo de ajuste nao e um log: nao entra na contagem nem e removido pela poda.
            Assert.True(File.Exists(Path.Combine(directory, TraceDiagnosticLogger.RetentionFileName)));
            Assert.Contains(second.ReadRecent(maxLines: 10), line => line.Contains("Logging.SessionStarted", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void A_failed_retention_write_reports_failure_without_leaving_a_temp_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new TraceDiagnosticLogger(directory);
            Assert.True(logger.TrySaveRetentionFileLimit(20));
            Assert.Equal(20, logger.RetentionFileLimit);

            // O destino vira um diretorio: a substituicao atomica falha, nada e gravado pela
            // metade e o temporario nao fica para tras.
            var setting = Path.Combine(directory, TraceDiagnosticLogger.RetentionFileName);
            File.Delete(setting);
            Directory.CreateDirectory(setting);
            try
            {
                Assert.False(logger.TrySaveRetentionFileLimit(100));
                Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
                Assert.Equal(40, logger.RetentionFileLimit);
            }
            finally
            {
                Directory.Delete(setting, recursive: true);
            }

            // Com o destino livre a gravacao volta a funcionar e o valor e lido de volta.
            Assert.True(logger.TrySaveRetentionFileLimit(20));
            Assert.Equal(20, logger.RetentionFileLimit);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Outra instancia do app segurando o gate do mesmo diretorio. A posse do mutex e da thread,
    // entao ela fica numa thread dedicada em vez de atravessar awaits do teste; Release libera,
    // aguarda a thread e devolve a falha dela, para uma assercao que falhe antes nao deixar a
    // thread presa nem um evento descartado em uso.
    private sealed class GateHolder : IDisposable
    {
        private readonly ManualResetEventSlim holding = new(false);
        private readonly ManualResetEventSlim release = new(false);
        private readonly Thread thread;
        private Exception? failure;

        public GateHolder(string directory)
        {
            thread = new Thread(() => Hold(directory)) { IsBackground = true };
            thread.Start();
        }

        public bool Held(TimeSpan timeout) => holding.Wait(timeout);

        public Exception? Release()
        {
            release.Set();
            thread.Join(TimeSpan.FromSeconds(10));
            return failure;
        }

        public void Dispose()
        {
            Release();
            holding.Dispose();
            release.Dispose();
        }

        private void Hold(string directory)
        {
            try
            {
                using var gate = new Mutex(initiallyOwned: false, TraceDiagnosticLogger.FileGateName(directory));
                gate.WaitOne();
                try
                {
                    holding.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }
                finally
                {
                    gate.ReleaseMutex();
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Keeps_only_the_newest_forty_log_files_and_never_prunes_the_active_one()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            for (var index = 0; index < 45; index++)
            {
                var path = Path.Combine(directory, $"bthaven-2001{index / 28 + 1:00}{index % 28 + 1:00}.jsonl");
                File.WriteAllText(path, "{}" + Environment.NewLine);
                File.SetLastWriteTimeUtc(path, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(index));
            }

            using var logger = new TraceDiagnosticLogger(directory);
            for (var index = 0; index < 20; index++)
            {
                logger.Info("Test.Prune", new Dictionary<string, object?> { ["index"] = index });
            }

            logger.Flush();

            Assert.Equal(40, LogFiles(directory).Length);
            Assert.Equal(20, logger.ReadRecent(1000).Count(line => line.Contains("Test.Prune", StringComparison.Ordinal)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(1, new string[0])]
    [InlineData(2, new[] { "c2" })]
    [InlineData(4, new[] { "b2", "c1", "c2" })]
    [InlineData(100, new[] { "a1", "a2", "b1", "b2", "c1", "c2" })]
    [Trait("Category", "Integration")]
    public void ReadRecent_returns_the_newest_lines_across_files_in_file_name_order(int maxLines, string[] expectedOlderLines)
    {
        var directory = Path.Combine(Path.GetTempPath(), "bthaven-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllLines(Path.Combine(directory, "bthaven-20260101.jsonl"), ["a1", "", "a2"]);
            File.WriteAllLines(Path.Combine(directory, "bthaven-20260102.jsonl"), ["b1", "   ", "b2"]);
            File.WriteAllLines(Path.Combine(directory, "bthaven-20260103.jsonl"), ["c1", "c2", ""]);
            // The constructor appends Logging.SessionStarted to today's file, which sorts after the seeded ones.
            using var logger = new TraceDiagnosticLogger(directory);

            var lines = logger.ReadRecent(maxLines);

            Assert.Contains("Logging.SessionStarted", lines[^1], StringComparison.Ordinal);
            Assert.Equal(expectedOlderLines, lines.Take(lines.Count - 1));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string[] LogFiles(string directory) =>
        Directory.GetFiles(directory, "bthaven-*.jsonl");
}
