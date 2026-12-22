using System.Runtime.InteropServices;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace BTHaven_App;

/// <summary>
/// Ponto de entrada de instancia unica (guia do Windows App SDK). Uma instancia iniciada no logon
/// vive so na bandeja e e a dona do receptor A2DP; uma segunda abertura pelo menu Iniciar redireciona
/// a ativacao para ela em vez de criar outro dono.
/// </summary>
internal static class Program
{
    private const string InstanceKey = "BTHaven.Main";
    private const uint CwmoDefault = 0;
    // Longer than the shutdown limit of the running instance, so a stuck one cannot hold this process.
    private const uint RedirectTimeoutMilliseconds = 10_000;
    // Activated arrives on a pool thread, possibly before the App exists: the lock hands a launch
    // that came too early over to the constructor instead of dropping it.
    private static readonly Lock ActivationGate = new();
    private static App? app;
    private static bool launchPending;

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var keyInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!keyInstance.IsCurrent)
        {
            RedirectActivationTo(AppInstance.GetCurrent().GetActivatedEventArgs(), keyInstance);
            return 0;
        }

        keyInstance.Activated += OnActivated;
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var created = new App();
            bool showWindow;
            lock (ActivationGate)
            {
                app = created;
                showWindow = launchPending;
            }

            if (showWindow)
            {
                created.OnRedirectedActivation(ExtendedActivationKind.Launch);
            }
        });
        return 0;
    }

    // Chega numa thread do pool: o App reencaminha para o dispatcher da interface.
    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        var kind = args.Kind;
        App? target;
        lock (ActivationGate)
        {
            target = app;
            launchPending |= target is null && kind == ExtendedActivationKind.Launch;
        }

        target?.OnRedirectedActivation(kind);
    }

    // A janela da instancia principal pode estar oculta na bandeja, entao nao se usa
    // SetForegroundWindow(MainWindowHandle): so se permite que ela traga a propria janela a frente.
    // O redirecionamento roda em outra thread e a espera nao bloqueia o STA.
    private static void RedirectActivationTo(AppActivationArguments args, AppInstance keyInstance)
    {
        try
        {
            AllowSetForegroundWindow(keyInstance.ProcessId);
            var redirectEventHandle = CreateEvent(IntPtr.Zero, true, false, null);
            _ = Task.Run(() =>
            {
                try { keyInstance.RedirectActivationToAsync(args).AsTask().Wait(); }
                catch (Exception exception) { TraceDiagnosticLogger.Instance.Error("App.Activation.RedirectFailed", exception); }
                finally { SetEvent(redirectEventHandle); }
            });
            var result = CoWaitForMultipleObjects(
                CwmoDefault, RedirectTimeoutMilliseconds, 1, [redirectEventHandle], out _);
            if (result == 0)
            {
                CloseHandle(redirectEventHandle);
            }
            else
            {
                // The task may still signal the event, so the handle is left to the process exit.
                TraceDiagnosticLogger.Instance.Warning("App.Activation.RedirectTimedOut", new Dictionary<string, object?>
                {
                    ["result"] = $"0x{result:X8}",
                });
            }
        }
        catch (Exception exception)
        {
            TraceDiagnosticLogger.Instance.Error("App.Activation.RedirectFailed", exception);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    // cHandles e ULONG (32 bits) na assinatura nativa.
    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(
        uint dwFlags, uint dwMilliseconds, uint cHandles, IntPtr[] pHandles, out uint lpdwindex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
