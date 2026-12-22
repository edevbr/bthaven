using BTHaven.Core.Audio;

namespace BTHaven.Core.Diagnostics;

public enum SetupHealthStatus
{
    /// <summary>A value was read from Windows.</summary>
    Observed,

    /// <summary>The observation ran and reported nothing available.</summary>
    Unavailable,

    /// <summary>Nothing was asked yet, so nothing can be claimed.</summary>
    NotAssessed,

    /// <summary>A documented gate (HFP access) was not exercised by this surface.</summary>
    Gated,

    /// <summary>The observation itself failed.</summary>
    Failed,
}

public sealed record SetupHealthLine
{
    public required string Section { get; init; }
    public required string Label { get; init; }
    public required string Value { get; init; }
    public required SetupHealthStatus Status { get; init; }
}

public sealed record SetupHealthReport
{
    public required IReadOnlyList<SetupHealthLine> Lines { get; init; }

    public bool HasFailure => Lines.Any(line => line.Status == SetupHealthStatus.Failed);
}

/// <summary>
/// Everything the setup/health report is allowed to look at. Every member is optional on purpose:
/// a missing value means "not observed", which the builder reports as such instead of filling in a
/// guess or a success.
/// <para>
/// The HFP members belong to two different stages and must not be conflated.
/// <see cref="HfpTypePresent"/>, <see cref="HfpTransportDeviceCount"/> and
/// <see cref="HfpEnumerationFailure"/> describe the passive enumeration, which this report may run
/// itself. <see cref="HfpActivationResult"/> and <see cref="HfpActivationFailure"/> only ever come
/// from an explicit user-triggered access/registration run (including a denial the platform
/// returned); the report never runs RequestAccessAsync or RegisterApp, so it stays gated until such
/// a result exists.
/// </para>
/// </summary>
public sealed record SetupHealthInputs
{
    public string? OperatingSystem { get; init; }
    public string? Runtime { get; init; }
    public string? Architecture { get; init; }
    public string? PackageIdentity { get; init; }

    /// <summary>Set only when reading the package identity failed for a reason other than "no identity".</summary>
    public string? PackageIdentityFailure { get; init; }

    public bool? AdapterAvailable { get; init; }
    public bool? ClassicSupported { get; init; }
    public bool? LowEnergySupported { get; init; }
    public string? AdapterFailure { get; init; }

    /// <summary>True once the endpoint enumeration actually ran in this session.</summary>
    public bool AudioObserved { get; init; }
    public IReadOnlyList<AudioEndpointModel> RenderEndpoints { get; init; } = [];
    public IReadOnlyList<AudioEndpointModel> CaptureEndpoints { get; init; } = [];

    /// <summary>Per-direction failure, so one direction failing never hides the other one.</summary>
    public string? RenderEndpointFailure { get; init; }
    public string? CaptureEndpointFailure { get; init; }

    public bool A2dpDiscoveryConsulted { get; init; }
    public int A2dpTargetCount { get; init; }
    public MediaAudioSinkState? A2dpState { get; init; }
    public string? A2dpFailure { get; init; }

    public bool? HfpTypePresent { get; init; }
    public int? HfpTransportDeviceCount { get; init; }

    /// <summary>Failure of the passive enumeration (type presence and transport discovery).</summary>
    public string? HfpEnumerationFailure { get; init; }

    /// <summary>Result of an explicit access/registration run in this session; null means "not assessed".</summary>
    public string? HfpActivationResult { get; init; }

    /// <summary>Failure of the explicit access/registration run (never the passive enumeration).</summary>
    public string? HfpActivationFailure { get; init; }
}

/// <summary>
/// Builds the setup/health report from observations only. Each line states what was actually seen;
/// nothing is reported as working because a call was not made, and the HFP row stays gated until
/// the explicit HFP button produced a result.
/// </summary>
public static class SetupHealthReportBuilder
{
    public const string SystemSection = "Sistema";
    public const string AdapterSection = "Adaptador Bluetooth";
    public const string AudioSection = "Áudio";
    public const string A2dpSection = "A2DP";
    public const string HfpSection = "HFP";

    public const string NotObserved = "não observado";

    /// <summary>
    /// Picks the HFP enumeration failure to report. A fresh observation supersedes a cached one, so
    /// a successful enumeration clears an older selection-refresh failure; the cached failure is
    /// only used when the fresh observation saw nothing at all.
    /// </summary>
    public static string? ResolveHfpEnumerationFailure(string? observedFailure, bool observationSucceeded, string? cachedFailure) =>
        observedFailure ?? (observationSucceeded ? null : cachedFailure);

    public static SetupHealthReport Build(SetupHealthInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var lines = new List<SetupHealthLine>();
        AddSystem(lines, inputs);
        AddAdapter(lines, inputs);
        AddAudio(lines, inputs);
        AddA2dp(lines, inputs);
        AddHfp(lines, inputs);
        return new SetupHealthReport { Lines = lines };
    }

    private static void AddSystem(List<SetupHealthLine> lines, SetupHealthInputs inputs)
    {
        Add(lines, SystemSection, "Sistema operacional", inputs.OperatingSystem);
        Add(lines, SystemSection, "Runtime", inputs.Runtime);
        Add(lines, SystemSection, "Arquitetura", inputs.Architecture);
        if (inputs.PackageIdentityFailure is { } failure)
        {
            // Uma falha inesperada nao pode ser apresentada como ausencia de identidade.
            lines.Add(new SetupHealthLine
            {
                Section = SystemSection,
                Label = "Pacote",
                Value = $"falha ao consultar a identidade de pacote: {failure}",
                Status = SetupHealthStatus.Failed,
            });
        }
        else
        {
            Add(lines, SystemSection, "Pacote", inputs.PackageIdentity);
        }
    }

    private static void AddAdapter(List<SetupHealthLine> lines, SetupHealthInputs inputs)
    {
        if (inputs.AdapterFailure is { } failure)
        {
            lines.Add(new SetupHealthLine
            {
                Section = AdapterSection,
                Label = "Adaptador padrão",
                Value = $"falha ao consultar: {failure}",
                Status = SetupHealthStatus.Failed,
            });
            return;
        }

        lines.Add(inputs.AdapterAvailable switch
        {
            null => new SetupHealthLine
            {
                Section = AdapterSection,
                Label = "Adaptador padrão",
                Value = NotObserved,
                Status = SetupHealthStatus.NotAssessed,
            },
            false => new SetupHealthLine
            {
                Section = AdapterSection,
                Label = "Adaptador padrão",
                Value = "nenhum adaptador Bluetooth padrão foi retornado",
                Status = SetupHealthStatus.Unavailable,
            },
            true => new SetupHealthLine
            {
                Section = AdapterSection,
                Label = "Adaptador padrão",
                Value = $"disponível, Classic: {YesNo(inputs.ClassicSupported)}, LE: {YesNo(inputs.LowEnergySupported)}",
                Status = SetupHealthStatus.Observed,
            },
        });
    }

    private static void AddAudio(List<SetupHealthLine> lines, SetupHealthInputs inputs)
    {
        if (!inputs.AudioObserved)
        {
            lines.Add(new SetupHealthLine
            {
                Section = AudioSection,
                Label = "Endpoints",
                Value = "não enumerados nesta sessão; a atualização da lista executa a enumeração real",
                Status = SetupHealthStatus.NotAssessed,
            });
        }
        else
        {
            // Cada direção é reportada por si: uma falha de render não esconde a contagem real de
            // capture nem vice-versa, e a direção que falhou é nomeada.
            lines.Add(inputs.RenderEndpointFailure is { } renderFailure
                ? new SetupHealthLine
                {
                    Section = AudioSection,
                    Label = "Saída (render)",
                    Value = $"falha ao enumerar: {renderFailure}",
                    Status = SetupHealthStatus.Failed,
                }
                : new SetupHealthLine
                {
                    Section = AudioSection,
                    Label = "Saída (render)",
                    Value = $"{inputs.RenderEndpoints.Count} endpoint(s) ativo(s), "
                        + (inputs.RenderEndpoints.FirstOrDefault(endpoint => endpoint.IsDefault) is { } defaultRender
                            ? $"padrão observado: {defaultRender.Name}"
                            : "padrão não observado"),
                    Status = SetupHealthStatus.Observed,
                });

            lines.Add(inputs.CaptureEndpointFailure is { } captureFailure
                ? new SetupHealthLine
                {
                    Section = AudioSection,
                    Label = "Entrada (capture)",
                    Value = $"falha ao enumerar: {captureFailure}",
                    Status = SetupHealthStatus.Failed,
                }
                : new SetupHealthLine
                {
                    Section = AudioSection,
                    Label = "Entrada (capture)",
                    Value = $"{inputs.CaptureEndpoints.Count} endpoint(s) ativo(s)",
                    Status = SetupHealthStatus.Observed,
                });
        }

        // The endpoint list says which devices Windows exposes, not whether audio is flowing. The
        // first-sound measurement runs after each open and is written to the log only.
        lines.Add(new SetupHealthLine
        {
            Section = AudioSection,
            Label = "Atividade de sinal",
            Value = "não faz parte deste relatório; depois de abrir o áudio, o app mede o primeiro som na saída padrão e grava só nos Logs. Endpoint ativo ou padrão não indica som",
            Status = SetupHealthStatus.NotAssessed,
        });
    }

    private static void AddA2dp(List<SetupHealthLine> lines, SetupHealthInputs inputs)
    {
        if (inputs.A2dpFailure is { } failure)
        {
            lines.Add(new SetupHealthLine
            {
                Section = A2dpSection,
                Label = "Descoberta de alvos",
                Value = $"falha na consulta: {failure}",
                Status = SetupHealthStatus.Failed,
            });
        }
        else if (!inputs.A2dpDiscoveryConsulted)
        {
            lines.Add(new SetupHealthLine
            {
                Section = A2dpSection,
                Label = "Descoberta de alvos",
                Value = "não consultada nesta sessão; a ação de áudio ou uma seleção de dispositivo executa a consulta real",
                Status = SetupHealthStatus.NotAssessed,
            });
        }
        else
        {
            lines.Add(new SetupHealthLine
            {
                Section = A2dpSection,
                Label = "Descoberta de alvos",
                Value = inputs.A2dpTargetCount == 0
                    ? "consulta executada: nenhum alvo A2DP exposto pelo Windows"
                    : $"consulta executada: {inputs.A2dpTargetCount} alvo(s) A2DP exposto(s)",
                Status = inputs.A2dpTargetCount == 0 ? SetupHealthStatus.Unavailable : SetupHealthStatus.Observed,
            });
        }

        lines.Add(new SetupHealthLine
        {
            Section = A2dpSection,
            Label = "Estado do receptor de áudio",
            Value = inputs.A2dpState is { } state ? state.ToString() : NotObserved,
            Status = inputs.A2dpState is null ? SetupHealthStatus.NotAssessed : SetupHealthStatus.Observed,
        });
    }

    private static void AddHfp(List<SetupHealthLine> lines, SetupHealthInputs inputs)
    {
        // Dois estagios independentes: a enumeracao passiva (que este relatorio pode executar) e a
        // operacao explicita de acesso/registro, que so a acao do usuario dispara e que o Windows
        // pode negar. Uma falha de um estagio nunca e rotulada como o outro.
        lines.Add(inputs.HfpEnumerationFailure is { } enumerationFailure
            ? new SetupHealthLine
            {
                Section = HfpSection,
                Label = "Enumeração do transporte",
                Value = $"falha na enumeração: {enumerationFailure}"
                    + (inputs.HfpTypePresent is null ? string.Empty : $", {TypePresence(inputs.HfpTypePresent)}"),
                Status = SetupHealthStatus.Failed,
            }
            : new SetupHealthLine
            {
                Section = HfpSection,
                Label = "Enumeração do transporte",
                Value = $"{TypePresence(inputs.HfpTypePresent)}, {TransportCount(inputs.HfpTransportDeviceCount)}",
                Status = inputs.HfpTypePresent is null && inputs.HfpTransportDeviceCount is null
                    ? SetupHealthStatus.NotAssessed
                    : SetupHealthStatus.Observed,
            });

        if (inputs.HfpActivationFailure is { } activationFailure)
        {
            lines.Add(new SetupHealthLine
            {
                Section = HfpSection,
                Label = "Acesso/registro explícito",
                Value = $"falha na operação explícita: {activationFailure}",
                Status = SetupHealthStatus.Failed,
            });
            return;
        }

        lines.Add(inputs.HfpActivationResult is { } result
            ? new SetupHealthLine
            {
                Section = HfpSection,
                Label = "Acesso/registro explícito",
                Value = $"resultado da execução explícita: {result}",
                Status = SetupHealthStatus.Observed,
            }
            : new SetupHealthLine
            {
                Section = HfpSection,
                Label = "Acesso/registro explícito",
                Value = "não avaliado; o botão Verificar chamadas pede a permissão ao Windows, que pode negar",
                Status = SetupHealthStatus.Gated,
            });
    }

    private static string TypePresence(bool? typePresent) => typePresent switch
    {
        true => "PhoneLineTransportDevice presente",
        false => "PhoneLineTransportDevice ausente",
        _ => "tipo não verificado",
    };

    private static string TransportCount(int? count) => count is { } value
        ? $"{value} transporte(s) observado(s) na enumeração"
        : "enumeração não executada";

    private static void Add(List<SetupHealthLine> lines, string section, string label, string? value) =>
        lines.Add(new SetupHealthLine
        {
            Section = section,
            Label = label,
            Value = string.IsNullOrWhiteSpace(value) ? NotObserved : value,
            Status = string.IsNullOrWhiteSpace(value) ? SetupHealthStatus.NotAssessed : SetupHealthStatus.Observed,
        });

    private static string YesNo(bool? value) => value switch
    {
        true => "sim",
        false => "não",
        _ => "não observado",
    };
}

/// <summary>Single pt-BR wording for the status column, so the UI and the report agree.</summary>
public static class SetupHealthStatusText
{
    public static string Describe(SetupHealthStatus status) => status switch
    {
        SetupHealthStatus.Observed => "observado",
        SetupHealthStatus.Unavailable => "indisponível",
        SetupHealthStatus.NotAssessed => "não avaliado",
        SetupHealthStatus.Gated => "bloqueado (gate)",
        SetupHealthStatus.Failed => "falha",
        _ => "desconhecido",
    };
}
