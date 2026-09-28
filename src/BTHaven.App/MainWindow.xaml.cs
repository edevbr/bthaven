using BTHaven.Core.Settings;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace BTHaven_App;

public sealed partial class MainWindow : Window
{
    private bool allowClose;
    private Task? exitTask;
    private bool trayDisposed;
    private readonly TraceDiagnosticLogger logger = TraceDiagnosticLogger.Instance;

    public static bool IsShuttingDown { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        logger.Info("App.MainWindow.Created");

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Closing += AppWindow_Closing;
        Closed += MainWindow_Closed;

        RootFrame.Navigate(typeof(MainPage));
        if (RootFrame.Content is MainPage page)
        {
            // A pagina nao conhece o icone da bandeja: ela pede a notificacao e a janela publica.
            // O toast e opcional, entao uma falha do shell fica contida aqui e nao escapa para o
            // callback (por exemplo o fluxo de telemetria de bateria) que o pediu.
            page.NotificationRequested = TryNotify;
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // A escolha e lida agora, nao guardada no inicio: uma janela aberta antes da mudanca de
        // ajuste fecha com o comportamento que o usuario escolheu.
        var exitOnClose = AppSettings.ReadCloseBehavior() == AppCloseBehavior.Exit;
        logger.Info("App.MainWindow.CloseRequested", new Dictionary<string, object?>
        {
            ["allowClose"] = allowClose,
            ["exitOnClose"] = exitOnClose,
        });
        if (allowClose)
        {
            return;
        }

        if (exitOnClose)
        {
            // Sair precisa drenar a pagina antes de fechar, como o comando Sair da bandeja.
            args.Cancel = true;
            _ = RunExitAsync();
            return;
        }

        args.Cancel = true;
        AppWindow.Hide();
        TryNotify("BTHaven", "BTHaven continua em execução na bandeja do sistema.");
        logger.Info("App.MainWindow.HiddenToTray");
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        DisposeTray();
        logger.Info("App.MainWindow.Closed");
    }

    private void TrayOpen_Click(object sender, RoutedEventArgs e)
    {
        logger.Info("App.Tray.OpenClicked");
        ShowFromTray();
    }

    private async void TrayDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (IsShuttingDown) return;
        try
        {
            logger.Info("App.Tray.DiagnosticsClicked");
            ShowFromTray();
            if (RootFrame.Content is MainPage page)
            {
                await page.ShowDiagnosticsAsync();
            }
        }
        catch (OperationCanceledException) when (IsShuttingDown) { }
        catch (Exception exception) { logger.Error("App.Tray.DiagnosticsFailed", exception); }
    }

    private void ShowFromTray()
    {
        if (IsShuttingDown) return;
        // Activate() nao restaura janela minimizada; sem isso, "Abrir" pela bandeja
        // parece nao fazer nada quando a janela foi minimizada em vez de escondida.
        if (AppWindow.Presenter is OverlappedPresenter presenter
            && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        AppWindow.Show();
        Activate();
    }

    private async void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        try { await ExitApplication(); }
        catch (Exception exception) { logger.Error("App.Exit.Failed", exception); }
    }

    // O toast e opcional: uma falha do shell fica contida e registrada, nunca escapa para o
    // callback que a pediu (telemetria de bateria) nem para o fechamento da janela.
    private void TryNotify(string title, string message)
    {
        try
        {
            TrayIcon.ShowNotification(title, message);
        }
        catch (Exception exception)
        {
            logger.Error("App.Notification.Failed", exception);
        }
    }

    private async Task RunExitAsync()
    {
        try
        {
            await ExitApplication();
        }
        catch (Exception exception)
        {
            logger.Error("App.Exit.Failed", exception);
        }
    }

    public Task ExitApplication()
    {
        if (exitTask is not null) return exitTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exitTask = completion.Task;
        IsShuttingDown = true;
        _ = ExitCoreAsync(completion);
        return exitTask;
    }

    private async Task ExitCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            logger.Info("App.Exit.Requested");
            if (RootFrame.Content is MainPage page)
            {
                try { await page.ShutdownAsync(); }
                catch (Exception exception) { logger.Error("App.Shutdown.Failed", exception); }
            }
            allowClose = true;
            DisposeTray();
            Close();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private void DisposeTray()
    {
        if (trayDisposed) return;
        trayDisposed = true;
        try { TrayIcon.Dispose(); }
        catch (Exception exception) { logger.Error("App.Tray.DisposeFailed", exception); }
    }
}
