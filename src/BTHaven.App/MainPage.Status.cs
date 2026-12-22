using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

// O aviso operacional nao fica aberto o tempo todo: abre a cada ShowStatus e some sozinho se for so
// informativo ou um sucesso. Avisos e erros ficam ate o usuario fechar.
public sealed partial class MainPage
{
    private static readonly TimeSpan StatusAutoDismiss = TimeSpan.FromSeconds(8);
    private DispatcherQueueTimer? statusDismissTimer;

    private void InitializeStatusBar() =>
        StatusInfoBar.Closed += (_, _) => statusDismissTimer?.Stop();

    private void ShowStatus(InfoBarSeverity severity, string message)
    {
        if (disposed)
        {
            return;
        }

        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
        statusDismissTimer ??= CreateStatusDismissTimer();
        statusDismissTimer.Stop();
        if (severity is InfoBarSeverity.Informational or InfoBarSeverity.Success)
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
