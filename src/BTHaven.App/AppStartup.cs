using BTHaven.Windows.Diagnostics;
using Windows.ApplicationModel;

namespace BTHaven_App;

/// <summary>
/// Inicio com o Windows pela StartupTask declarada no Package.appxmanifest. Sem identidade de
/// pacote (execucao fora do MSIX) a API lanca; o chamador recebe null e trata como indisponivel.
/// </summary>
internal static class AppStartup
{
    public const string TaskId = "BTHavenStartup";

    private static readonly TraceDiagnosticLogger logger = TraceDiagnosticLogger.Instance;

    public static async Task<StartupTaskState?> GetStateAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            return task.State;
        }
        catch (Exception exception)
        {
            logger.Error("App.Startup.Failed", exception, new Dictionary<string, object?>
            {
                ["operation"] = "GetState",
            });
            return null;
        }
    }

    public static async Task<StartupTaskState?> SetEnabledAsync(bool enabled)
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            if (enabled)
            {
                return await task.RequestEnableAsync();
            }

            task.Disable();
            return task.State;
        }
        catch (Exception exception)
        {
            logger.Error("App.Startup.Failed", exception, new Dictionary<string, object?>
            {
                ["operation"] = enabled ? "Enable" : "Disable",
            });
            return null;
        }
    }
}
