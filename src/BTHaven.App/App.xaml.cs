using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using BTHaven.Windows.Diagnostics;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace BTHaven_App;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private MainWindow? _window;
    private readonly TraceDiagnosticLogger logger = TraceDiagnosticLogger.Instance;
    private readonly DispatcherQueue dispatcherQueue;
    // A Start-menu launch redirected before OnLaunched created the window: the window is shown even
    // when this instance itself was started in the background at sign-in.
    private bool showRequestedBeforeLaunch;

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
        dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        logger.Info("App.Created");
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var kind = AppInstance.GetCurrent().GetActivatedEventArgs().Kind;
        var background = kind == ExtendedActivationKind.StartupTask && !showRequestedBeforeLaunch;
        logger.Info("App.Launched", new Dictionary<string, object?>
        {
            ["activationKind"] = kind.ToString(),
            ["background"] = background,
        });
        _window = new MainWindow();
        if (background)
        {
            // Started at sign-in: the app lives in the tray and keeps the A2DP receiver listening
            // without showing a window.
            _window.StartInBackground();
            return;
        }

        _window.Activate();
    }

    /// <summary>
    /// A second launch was redirected to this instance (see <see cref="Program"/>). Runs on a
    /// thread-pool thread, so the work is marshalled to the UI dispatcher.
    /// </summary>
    internal void OnRedirectedActivation(AppActivationArguments args)
    {
        var kind = args.Kind;
        logger.Info("App.Activation.Redirected", new Dictionary<string, object?>
        {
            ["kind"] = kind.ToString(),
        });
        if (kind != ExtendedActivationKind.Launch)
        {
            return;
        }

        if (!dispatcherQueue.TryEnqueue(ShowRedirectedLaunch))
        {
            logger.Warning("App.Activation.NotApplied", new Dictionary<string, object?>
            {
                ["kind"] = kind.ToString(),
                ["reason"] = "DispatcherQueue was unavailable",
            });
        }
    }

    private void ShowRedirectedLaunch()
    {
        if (_window is null)
        {
            showRequestedBeforeLaunch = true;
            return;
        }

        _window.ShowFromTray();
    }
}
