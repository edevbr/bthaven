using System.Collections.Concurrent;
using BTHaven.Windows.Audio;
using BTHaven.Windows.Diagnostics;

namespace BTHaven.IntegrationTests;

public sealed class AudioSignalProbeTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void First_peak_above_the_threshold_logs_the_first_signal()
    {
        var peaks = new Queue<float>([0f, AudioSignalProbe.SignalThreshold, 0.4f]);
        var logger = new EventLogger();
        var releases = 0;

        AudioSignalProbe.Run(
            logger, "target", () => new(peaks.Dequeue, () => releases++), Tick, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(["A2DP.Audio.FirstSignal"], logger.Events.Select(entry => entry.Name));
        Assert.Empty(peaks);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void Silence_for_the_whole_window_logs_no_signal()
    {
        var logger = new EventLogger();

        AudioSignalProbe.Run(logger, "target", () => Silent(), Tick, TimeSpan.FromMilliseconds(20), CancellationToken.None);

        var entry = Assert.Single(logger.Events);
        Assert.Equal("A2DP.Audio.NoSignal", entry.Name);
        Assert.Equal(20L, entry.Fields!["windowMs"]);
    }

    [Fact]
    public void A_meter_failure_is_logged_and_never_thrown()
    {
        var logger = new EventLogger();

        AudioSignalProbe.Run(
            logger, "target", () => throw new COMExceptionStub(), Tick, TimeSpan.FromMilliseconds(20), CancellationToken.None);

        Assert.Equal(["A2DP.Audio.ProbeFailed"], logger.Events.Select(entry => entry.Name));
    }

    [Fact]
    public void A_transient_meter_failure_is_retried_on_the_next_tick()
    {
        var logger = new EventLogger();
        var opens = 0;

        AudioSignalProbe.Run(
            logger,
            "target",
            () => ++opens == 1 ? throw new COMExceptionStub() : new(() => 0.5f, () => { }),
            Tick,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        Assert.Equal(2, opens);
        Assert.Equal(["A2DP.Audio.FirstSignal"], logger.Events.Select(entry => entry.Name));
    }

    [Fact]
    public async Task Cancellation_ends_the_probe_without_a_verdict()
    {
        var logger = new EventLogger();
        using var cancellation = new CancellationTokenSource();
        var probe = Task.Run(() => AudioSignalProbe.Run(logger, "target", () => Silent(), Tick, TimeSpan.FromMinutes(1), cancellation.Token));

        cancellation.Cancel();
        await probe.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Empty(logger.Events);
    }

    // Proves the COM declarations against the real Core Audio API; needs a default render endpoint.
    [Fact]
    [Trait("RequiresHardware", "Audio")]
    public async Task The_real_default_render_meter_opens_and_reads()
    {
        var logger = new EventLogger();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));

        await AudioSignalProbe.RunAsync(logger, "target", cancellation.Token);

        var failure = logger.Events.FirstOrDefault(entry => entry.Name == "A2DP.Audio.ProbeFailed");
        Assert.True(failure.Name is null, $"{failure.Fields?["error"]} HRESULT=0x{failure.Fields?["hresult"]:X8} step={failure.Fields?["step"]}");
    }

    [Fact]
    public void A_token_source_disposed_under_the_probe_does_not_throw()
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        source.Dispose();

        AudioSignalProbe.Run(new EventLogger(), "target", Silent, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(5), token);
    }

    private static AudioSignalProbe.PeakMeter Silent() => new(() => 0f, () => { });

    private sealed class COMExceptionStub() : Exception("Simulated endpoint activation failure.");

    private sealed class EventLogger : IWindowsDiagnosticLogger
    {
        public ConcurrentQueue<(string Name, IReadOnlyDictionary<string, object?>? Fields)> Events { get; } = new();

        public void Trace(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public void Debug(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public void Warning(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public void Critical(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) => Events.Enqueue((eventName, fields));

        public IReadOnlyList<string> ReadRecent(int maxLines = 2000, bool redactSensitive = false) => [];

        public void Flush()
        {
        }
    }
}
