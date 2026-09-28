using BTHaven.Core.Bluetooth;
using BTHaven.Core.Devices;
using BTHaven.Windows.Bluetooth;

namespace BTHaven_App;

/// <summary>
/// Consome o watcher de dispositivos mantendo o consumo vivo. O canal do
/// <see cref="BluetoothDeviceManager"/> e sem limite e tem um unico leitor: se o consumidor morre
/// de vez (o watcher falha ao iniciar, por exemplo depois de o servico de Bluetooth reiniciar),
/// os eventos continuam sendo enfileirados sem destino, a UI congela no ultimo estado e a fila
/// cresce sem limite. A supervisao reata a assinatura com atraso limitado e avisa cada falha,
/// para o hospedeiro reconciliar o estado exibido com um snapshot completo.
/// </summary>
internal sealed class DeviceChangeWatchSupervisor
{
    private readonly Func<CancellationToken, IAsyncEnumerable<BluetoothDeviceChange>> subscribe;
    private readonly Action<BluetoothDeviceChange> onChange;
    private readonly Action<Exception, int> onFailure;
    private readonly ReconnectBackoff backoff;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public DeviceChangeWatchSupervisor(
        Func<CancellationToken, IAsyncEnumerable<BluetoothDeviceChange>> subscribe,
        Action<BluetoothDeviceChange> onChange,
        Action<Exception, int> onFailure,
        ReconnectBackoff? backoff = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(subscribe);
        ArgumentNullException.ThrowIfNull(onChange);
        ArgumentNullException.ThrowIfNull(onFailure);
        this.subscribe = subscribe;
        this.onChange = onChange;
        this.onFailure = onFailure;
        this.backoff = backoff ?? new ReconnectBackoff();
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Consome ate o canal terminar ou o token ser cancelado. Uma falha transitoria nunca encerra
    /// o consumo: o supervisor avisa o hospedeiro e reata depois do proximo atraso do backoff.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await foreach (var change in subscribe(cancellationToken).ConfigureAwait(false))
                {
                    // Uma assinatura que entregou eventos ficou saudavel de fato: a proxima falha
                    // recomeca pelo atraso minimo em vez de herdar o teto de uma sequencia antiga.
                    if (attempt != 0)
                    {
                        attempt = 0;
                        backoff.Reset();
                    }

                    onChange(change);
                }

                // Canal concluido (o manager foi descartado): nao ha o que reatar.
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                attempt++;
                NotifyFailure(exception, attempt);
            }

            try
            {
                await delay(backoff.NextDelay(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // O aviso e diagnostico, entao uma falha do hospedeiro ao reportar nao pode derrubar o unico
    // leitor (uma excecao aqui terminaria o laco e deixaria o canal enchendo sem destino). O
    // callback de entrega nao precisa da mesma guarda: ele roda dentro do try e, se falhar, e
    // tratado como falha da assinatura e reatado.
    private void NotifyFailure(Exception exception, int attempt)
    {
        try
        {
            onFailure(exception, attempt);
        }
        catch (Exception callbackException)
        {
            System.Diagnostics.Trace.WriteLine($"BTHaven device watch supervisor failure callback threw: {callbackException}");
        }
    }
}
