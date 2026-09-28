using System.Runtime.InteropServices;
using BTHaven.Core.Diagnostics;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;

namespace BTHaven.Windows.Diagnostics;

/// <summary>
/// Observa o que o relatório de setup/saúde pode afirmar: adaptador Bluetooth, sistema/runtime/
/// pacote e a presença do transporte telefônico. A enumeração do HFP é passiva - este observador
/// nunca chama RequestAccessAsync nem RegisterApp -, então o HFP só sai de "não avaliado" quando a
/// ação explícita da página produz um resultado.
/// </summary>
public sealed class SetupHealthObserver
{
    private readonly IWindowsDiagnosticLogger logger;

    public SetupHealthObserver(IWindowsDiagnosticLogger? logger = null)
    {
        this.logger = logger ?? NullDiagnosticLogger.Instance;
    }

    public async Task<SetupHealthInputs> ObserveAsync(CancellationToken cancellationToken = default)
    {
        var inputs = new SetupHealthInputs
        {
            OperatingSystem = Environment.OSVersion.VersionString,
            Runtime = RuntimeInformation.FrameworkDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
        };
        inputs = ObservePackageIdentity(inputs);

        inputs = await ObserveAdapterAsync(inputs, cancellationToken).ConfigureAwait(false);
        inputs = await ObserveHfpPresenceAsync(inputs, cancellationToken).ConfigureAwait(false);
        logger.Info("SetupHealth.Observed", new Dictionary<string, object?>
        {
            ["adapterAvailable"] = inputs.AdapterAvailable,
            ["adapterFailed"] = inputs.AdapterFailure is not null,
            ["hfpTypePresent"] = inputs.HfpTypePresent,
            ["hfpTransportDeviceCount"] = inputs.HfpTransportDeviceCount,
            ["hfpEnumerationFailed"] = inputs.HfpEnumerationFailure is not null,
        });
        return inputs;
    }

    /// <summary>Resumo de falha sem mensagem nem identidade: tipo e HRESULT bastam para o relatório.</summary>
    public static string DescribeFailure(Exception exception) =>
        $"{exception.GetType().Name} (0x{exception.HResult:X8})";

    private async Task<SetupHealthInputs> ObserveAdapterAsync(SetupHealthInputs inputs, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            return adapter is null
                ? inputs with { AdapterAvailable = false }
                : inputs with
                {
                    AdapterAvailable = true,
                    ClassicSupported = adapter.IsClassicSupported,
                    LowEnergySupported = adapter.IsLowEnergySupported,
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("SetupHealth.AdapterFailed", exception);
            return inputs with { AdapterFailure = DescribeFailure(exception) };
        }
    }

    private async Task<SetupHealthInputs> ObserveHfpPresenceAsync(SetupHealthInputs inputs, CancellationToken cancellationToken)
    {
        bool? typePresent = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            typePresent = ApiInformation.IsTypePresent("Windows.ApplicationModel.Calls.PhoneLineTransportDevice");
            if (typePresent == false)
            {
                // Tipo ausente: a contagem nao foi observada, entao fica desconhecida em vez de zero.
                return inputs with { HfpTypePresent = false, HfpTransportDeviceCount = null };
            }

            var selector = PhoneLineTransportDevice.GetDeviceSelector();
            var devices = await DeviceInformation.FindAllAsync(selector);
            return inputs with { HfpTypePresent = true, HfpTransportDeviceCount = devices.Count };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("SetupHealth.HfpEnumerationFailed", exception);
            // O que ja foi observado (presenca do tipo) e preservado junto com a falha.
            return inputs with
            {
                HfpTypePresent = typePresent,
                HfpEnumerationFailure = DescribeFailure(exception),
            };
        }
    }

    /// <summary>APPMODEL_ERROR_NO_PACKAGE: o processo nao tem identidade de pacote (documentado).</summary>
    private const int NoPackageIdentityHResult = unchecked((int)0x80073D54);

    private static SetupHealthInputs ObservePackageIdentity(SetupHealthInputs inputs)
    {
        try
        {
            var package = global::Windows.ApplicationModel.Package.Current;
            return inputs with { PackageIdentity = $"MSIX {package.Id.Name} {package.Id.Version} ({package.Id.Architecture})" };
        }
        catch (Exception exception) when (exception.HResult == NoPackageIdentityHResult)
        {
            // Execução sem identidade de pacote é um estado válido, não um erro a reportar.
            return inputs with { PackageIdentity = "sem identidade de pacote (execução não empacotada)" };
        }
        catch (Exception exception)
        {
            // Qualquer outra falha é reportada como falha, nunca como ausência de identidade.
            return inputs with { PackageIdentityFailure = DescribeFailure(exception) };
        }
    }
}
