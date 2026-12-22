using BTHaven.Core.Settings;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace BTHaven_App;

public sealed partial class MainWindow : Window
{
    // An audio open that ignores cancellation must not leave a process with no window and no exit.
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(5);
    private bool allowClose;
    private Task? exitTask;
    private bool trayDisposed;
    private HubFlyoutWindow? hubFlyout;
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
            CreateHubFlyout(page);
        }
    }

    // O flyout e a entrada principal pela bandeja: um clique no icone alterna o painel. Ele so le o
    // hub da pagina e delega a acao de midia a ela, entao continua valendo uma unica fonte de dados.
    private void CreateHubFlyout(MainPage page)
    {
        try
        {
            hubFlyout = new HubFlyoutWindow(page.Hub, page.ToggleHubMediaAsync);
            hubFlyout.OpenMainRequested += (_, _) => ShowFromTray();
            hubFlyout.DiagnosticsRequested += (_, _) => TrayDiagnostics_Click(this, new RoutedEventArgs());
            TrayIcon.LeftClickCommand = new DelegateCommand(ToggleHubFlyout);
            UpdateTrayToolTip(page.Hub);
            page.Hub.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(DeviceHub.Summary))
                {
                    UpdateTrayToolTip(page.Hub);
                }
            };
            logger.Info("App.Hub.Created");
        }
        catch (Exception exception)
        {
            // Sem o flyout a bandeja continua com "Abrir"/"Diagnosticos"; a janela principal nao depende dele.
            hubFlyout = null;
            logger.Error("App.Hub.CreateFailed", exception);
        }
    }

    private void ToggleHubFlyout()
    {
        if (IsShuttingDown) return;
        logger.Info("App.Tray.LeftClicked", new Dictionary<string, object?>
        {
            ["flyoutOpen"] = hubFlyout?.IsOpen,
        });
        try
        {
            hubFlyout?.Toggle();
        }
        catch (Exception exception)
        {
            logger.Error("App.Hub.ToggleFailed", exception);
        }
    }

    private void UpdateTrayToolTip(DeviceHub hub)
    {
        try { TrayIcon.ToolTipText = $"BTHaven: {hub.Summary}"; }
        catch (Exception exception) { logger.Error("App.Tray.ToolTipFailed", exception); }
    }

    private void TrayDevices_Click(object sender, RoutedEventArgs e) => ToggleHubFlyout();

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
        logger.Info("App.MainWindow.HiddenToTray");
        if (AppSettings.TryTakeTrayHint())
        {
            TryNotify("BTHaven", "O BTHaven continua aberto na bandeja do sistema. Este aviso aparece só uma vez.");
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        ShutdownHubFlyout();
        DisposeTray();
        logger.Info("App.MainWindow.Closed");
        logger.Flush();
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

    // Inicio no logon (StartupTask): a janela nao e ativada. O TaskbarIcon so se cria no Loaded,
    // que nao dispara numa janela nunca exibida, entao o icone e forcado aqui (sem Efficiency Mode,
    // como o proprio Loaded faz) e a pagina comeca a carga sem depender do Loaded dela.
    internal void StartInBackground()
    {
        try
        {
            TrayIcon.ForceCreate(false);
        }
        catch (Exception exception)
        {
            // Sem icone a instancia continua alcancavel: abrir pelo menu Iniciar redireciona para ela.
            logger.Error("App.Tray.CreateFailed", exception);
        }

        if (RootFrame.Content is MainPage page)
        {
            page.EnsureStarted();
        }
        logger.Info("App.MainWindow.StartedInBackground");
    }

    internal void ShowFromTray()
    {
        if (IsShuttingDown) return;
        logger.Info("App.MainWindow.Shown");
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
                try { await page.ShutdownAsync().WaitAsync(ShutdownLimit); }
                catch (Exception exception) { logger.Error("App.Shutdown.Failed", exception); }
            }
            allowClose = true;
            ShutdownHubFlyout();
            DisposeTray();
            Close();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
        finally
        {
            Application.Current.Exit();
        }
    }

    private void ShutdownHubFlyout()
    {
        var flyout = hubFlyout;
        hubFlyout = null;
        if (flyout is null) return;
        try { flyout.Shutdown(); }
        catch (Exception exception) { logger.Error("App.Hub.ShutdownFailed", exception); }
    }

    private void DisposeTray()
    {
        if (trayDisposed) return;
        trayDisposed = true;
        try { TrayIcon.Dispose(); }
        catch (Exception exception) { logger.Error("App.Tray.DisposeFailed", exception); }
    }
}
