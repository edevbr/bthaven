using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

// O aviso operacional nao fica aberto o tempo todo: abre quando alguem escreve uma mensagem nele
// e some sozinho se for so informativo ou um sucesso. Avisos e erros ficam ate o usuario fechar.
// Todos os chamadores continuam so escrevendo Severity e Message.
public sealed partial class MainPage
{
    private static readonly TimeSpan StatusAutoDismiss = TimeSpan.FromSeconds(8);
    private DispatcherQueueTimer? statusDismissTimer;

    private void InitializeStatusBar()
    {
        StatusInfoBar.RegisterPropertyChangedCallback(InfoBar.MessageProperty, (_, _) => OnStatusMessageChanged());
        StatusInfoBar.Closed += (_, _) => statusDismissTimer?.Stop();
    }

    private void OnStatusMessageChanged()
    {
        if (disposed || string.IsNullOrEmpty(StatusInfoBar.Message))
        {
            return;
        }

        StatusInfoBar.IsOpen = true;
        statusDismissTimer ??= CreateStatusDismissTimer();
        statusDismissTimer.Stop();
        if (StatusInfoBar.Severity is InfoBarSeverity.Informational or InfoBarSeverity.Success)
        {
            statusDismissTimer.Start();
        }
    }

    private DispatcherQueueTimer CreateStatusDismissTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = StatusAutoDismiss;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (!disposed)
            {
                StatusInfoBar.IsOpen = false;
            }
        };
        return timer;
    }
}
