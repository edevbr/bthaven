using System.Runtime.CompilerServices;
using BTHaven.Core.Bluetooth;
using BTHaven.Core.Devices;
using BTHaven_App;

namespace BTHaven.IntegrationTests;

/// <summary>
/// O canal do BluetoothDeviceManager e sem limite e tem um unico leitor: uma falha transitoria
/// nao pode encerrar o consumo, senao os eventos continuam enfileirados sem destino e a UI
/// congela. Estes testes fixam o contrato do supervisor: reatar sempre, avisar cada falha e
/// atrasar de forma limitada.
/// </summary>
public sealed class DeviceChangeWatchSupervisorTests
{
    [Fact]
    public async Task Transient_failure_reattaches_and_keeps_delivering()
    {
        var delivered = new List<string>();
        var failures = new List<(string Message, int Attempt)>();
        var delays = new List<TimeSpan>();
        var subscriptions = 0;
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ =>
            {
                subscriptions++;
                return subscriptions == 1
                    ? Failing(new InvalidOperationException("device watcher restart"))
                    : Yielding("Change.1", "Change.2");
            },
            onChange: change => delivered.Add(change.DeviceId),
            onFailure: (exception, attempt) => failures.Add((exception.Message, attempt)),
            backoff: new ReconnectBackoff([TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(9)]),
            delay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await supervisor.RunAsync(cancellation.Token);

        Assert.Equal(2, subscriptions);
        Assert.Equal(new[] { "Change.1", "Change.2" }, delivered);
        Assert.Equal(new[] { ("device watcher restart", 1) }, failures);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(5) }, delays);
    }

    [Fact]
    public async Task Repeated_failures_keep_retrying_with_the_bounded_schedule()
    {
        var failures = new List<int>();
        var delays = new List<TimeSpan>();
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ => Failing(new InvalidOperationException("bluetooth service down")),
            onChange: _ => { },
            onFailure: (_, attempt) =>
            {
                failures.Add(attempt);
                if (failures.Count == 4)
                {
                    cancellation.Cancel();
                }
            },
            backoff: new ReconnectBackoff([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)]),
            delay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await supervisor.RunAsync(cancellation.Token);

        Assert.Equal(new[] { 1, 2, 3, 4 }, failures);
        Assert.Equal(
            new[]
            {
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
            },
            delays);
    }

    [Fact]
    public async Task Delivered_events_reset_the_consecutive_failure_backoff()
    {
        var attempts = new List<int>();
        var delays = new List<TimeSpan>();
        var subscriptions = 0;
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ =>
            {
                subscriptions++;
                return subscriptions switch
                {
                    1 => Failing(new InvalidOperationException("first")),
                    2 => YieldingThenFailing(new InvalidOperationException("second"), "Change.1"),
                    _ => Failing(new InvalidOperationException("third")),
                };
            },
            onChange: _ => { },
            onFailure: (_, attempt) =>
            {
                attempts.Add(attempt);
                if (attempts.Count == 2)
                {
                    cancellation.Cancel();
                }
            },
            backoff: new ReconnectBackoff([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)]),
            delay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await supervisor.RunAsync(cancellation.Token);

        Assert.Equal(new[] { 1, 1 }, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1) }, delays);
    }

    [Fact]
    public async Task Cancellation_stops_the_supervisor_instead_of_reattaching()
    {
        var subscriptions = 0;
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ =>
            {
                subscriptions++;
                return Failing(new InvalidOperationException("down"));
            },
            onChange: _ => { },
            onFailure: (_, _) => cancellation.Cancel(),
            backoff: new ReconnectBackoff([TimeSpan.FromSeconds(1)]),
            delay: (delay, token) => Task.Delay(delay, token));

        await supervisor.RunAsync(cancellation.Token);

        Assert.Equal(1, subscriptions);
    }

    [Fact]
    public async Task Completed_channel_ends_the_supervisor()
    {
        var subscriptions = 0;
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ =>
            {
                subscriptions++;
                return Yielding("Change.1");
            },
            onChange: _ => { },
            onFailure: (_, _) => Assert.Fail("A completed channel must not be reported as a failure."),
            backoff: new ReconnectBackoff([TimeSpan.FromSeconds(1)]),
            delay: (delay, token) => Task.Delay(delay, token));

        await supervisor.RunAsync(cancellation.Token);

        Assert.Equal(1, subscriptions);
    }

    [Fact]
    public async Task A_throwing_failure_callback_cannot_end_the_supervisor()
    {
        var attempts = new List<int>();
        using var cancellation = new CancellationTokenSource();

        var supervisor = new DeviceChangeWatchSupervisor(
            subscribe: _ => Failing(new InvalidOperationException("down")),
            onChange: _ => { },
            onFailure: (_, attempt) =>
            {
                attempts.Add(attempt);
                if (attempts.Count == 1)
                {
                    throw new InvalidOperationException("host callback failed");
                }

                cancellation.Cancel();
            },
            backoff: new ReconnectBackoff([TimeSpan.Zero]),
            delay: (_, _) => Task.CompletedTask);

        await supervisor.RunAsync(cancellation.Token);

        // A primeira falha do hospedeiro nao interrompeu o laco: a segunda tentativa aconteceu.
        Assert.Equal(new[] { 1, 2 }, attempts);
    }

    // Sem "yield return" o compilador recusa o iterador assincrono: o laco vazio mantem o
    // contrato e a excecao sai na primeira iteracao, como um watcher que falha ao (re)iniciar.
    private static IAsyncEnumerable<BluetoothDeviceChange> Failing(Exception exception) =>
        YieldingThenFailingCore([], exception);

    private static IAsyncEnumerable<BluetoothDeviceChange> Yielding(params string[] deviceIds) =>
        YieldingCore(deviceIds);

    private static IAsyncEnumerable<BluetoothDeviceChange> YieldingThenFailing(Exception exception, params string[] deviceIds) =>
        YieldingThenFailingCore(deviceIds, exception);

    private static async IAsyncEnumerable<BluetoothDeviceChange> YieldingCore(
        string[] deviceIds,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var deviceId in deviceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return Change(deviceId);
        }
    }

    private static async IAsyncEnumerable<BluetoothDeviceChange> YieldingThenFailingCore(
        string[] deviceIds,
        Exception exception,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var deviceId in deviceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return Change(deviceId);
        }

        throw exception;
    }

    private static BluetoothDeviceChange Change(string deviceId) => new()
    {
        Kind = BluetoothDeviceChangeKind.Updated,
        DeviceId = deviceId,
    };
}
