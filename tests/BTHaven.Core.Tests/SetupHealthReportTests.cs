using BTHaven.Core.Audio;
using BTHaven.Core.Diagnostics;

namespace BTHaven.Core.Tests;

public sealed class SetupHealthReportTests
{
    [Fact]
    public void Nothing_observed_is_reported_as_not_assessed_and_never_as_success()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs());

        Assert.DoesNotContain(report.Lines, line => line.Status == SetupHealthStatus.Observed);
        Assert.All(
            report.Lines.Where(line => line.Section == SetupHealthReportBuilder.SystemSection),
            line => Assert.Equal(SetupHealthStatus.NotAssessed, line.Status));
        Assert.Contains(
            report.Lines,
            line => line.Section == SetupHealthReportBuilder.AdapterSection
                && line.Status == SetupHealthStatus.NotAssessed
                && line.Value == SetupHealthReportBuilder.NotObserved);
        Assert.False(report.HasFailure);
    }

    [Fact]
    public void System_lines_report_what_was_given_and_mark_what_was_not()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            OperatingSystem = "Windows 11",
            Runtime = ".NET 10",
            Architecture = "X64",
        });

        Assert.Equal("Windows 11", Line(report, "Sistema operacional").Value);
        Assert.Equal("X64", Line(report, "Arquitetura").Value);
        Assert.Equal(SetupHealthStatus.Observed, Line(report, "Sistema operacional").Status);
        Assert.Equal(SetupHealthStatus.NotAssessed, Line(report, "Pacote").Status);
        Assert.Equal(SetupHealthReportBuilder.NotObserved, Line(report, "Pacote").Value);
    }

    [Fact]
    public void Adapter_lines_distinguish_absent_unavailable_and_failed()
    {
        var observed = Line(SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            AdapterAvailable = true,
            ClassicSupported = true,
            LowEnergySupported = false,
        }), "Adaptador padrão");
        Assert.Equal(SetupHealthStatus.Observed, observed.Status);
        Assert.Contains("Classic: sim", observed.Value, StringComparison.Ordinal);
        Assert.Contains("LE: não", observed.Value, StringComparison.Ordinal);

        var unavailable = Line(SetupHealthReportBuilder.Build(new SetupHealthInputs { AdapterAvailable = false }), "Adaptador padrão");
        Assert.Equal(SetupHealthStatus.Unavailable, unavailable.Status);

        var failed = SetupHealthReportBuilder.Build(new SetupHealthInputs { AdapterFailure = "COMException" });
        Assert.Equal(SetupHealthStatus.Failed, Line(failed, "Adaptador padrão").Status);
        Assert.True(failed.HasFailure);
        Assert.Contains("COMException", Line(failed, "Adaptador padrão").Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Audio_endpoints_are_not_assessed_until_the_enumeration_ran()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs());

        Assert.Equal(SetupHealthStatus.NotAssessed, Line(report, "Endpoints").Status);
        Assert.DoesNotContain(report.Lines, line => line.Label == "Saída (render)");
    }

    [Fact]
    public void Audio_lines_report_counts_the_default_endpoint_and_the_signal_non_claim()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            AudioObserved = true,
            RenderEndpoints =
            [
                new AudioEndpointModel { Id = "render-1", Name = "Fones", Direction = AudioEndpointDirection.Render, IsDefault = true, IsActive = true },
                new AudioEndpointModel { Id = "render-2", Name = "Monitor", Direction = AudioEndpointDirection.Render, IsActive = true },
            ],
            CaptureEndpoints =
            [
                new AudioEndpointModel { Id = "capture-1", Name = "Microfone", Direction = AudioEndpointDirection.Capture, IsActive = true },
            ],
        });

        var render = Line(report, "Saída (render)");
        Assert.Equal(SetupHealthStatus.Observed, render.Status);
        Assert.Contains("2 endpoint(s)", render.Value, StringComparison.Ordinal);
        Assert.Contains("padrão observado: Fones", render.Value, StringComparison.Ordinal);
        Assert.Contains("1 endpoint(s)", Line(report, "Entrada (capture)").Value, StringComparison.Ordinal);

        var signal = Line(report, "Atividade de sinal");
        Assert.Equal(SetupHealthStatus.NotAssessed, signal.Status);
        Assert.Contains("mede o primeiro som", signal.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Audio_without_a_default_endpoint_says_so_instead_of_picking_one()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            AudioObserved = true,
            RenderEndpoints = [new AudioEndpointModel { Id = "render-1", Name = "Fones", Direction = AudioEndpointDirection.Render, IsActive = true }],
        });

        Assert.Contains("padrão não observado", Line(report, "Saída (render)").Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void One_failed_endpoint_direction_keeps_the_other_direction_observation(bool renderFailed, bool captureFailed)
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            AudioObserved = true,
            RenderEndpointFailure = renderFailed ? "COMException (0x80004005)" : null,
            CaptureEndpointFailure = captureFailed ? "COMException (0x80004005)" : null,
            RenderEndpoints = renderFailed
                ? []
                : [new AudioEndpointModel { Id = "render-1", Name = "Fones", Direction = AudioEndpointDirection.Render, IsDefault = true, IsActive = true }],
            CaptureEndpoints = captureFailed
                ? []
                : [new AudioEndpointModel { Id = "capture-1", Name = "Microfone", Direction = AudioEndpointDirection.Capture, IsActive = true }],
        });

        var render = Line(report, "Saída (render)");
        var capture = Line(report, "Entrada (capture)");

        Assert.Equal(renderFailed ? SetupHealthStatus.Failed : SetupHealthStatus.Observed, render.Status);
        Assert.Equal(captureFailed ? SetupHealthStatus.Failed : SetupHealthStatus.Observed, capture.Status);
        if (renderFailed)
        {
            Assert.Contains("falha ao enumerar", render.Value, StringComparison.Ordinal);
            Assert.Contains("1 endpoint(s)", capture.Value, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("falha ao enumerar", capture.Value, StringComparison.Ordinal);
            Assert.Contains("1 endpoint(s)", render.Value, StringComparison.Ordinal);
        }

        // A linha que nao pode ser afirmada continua no relatorio.
        Assert.Equal(SetupHealthStatus.NotAssessed, Line(report, "Atividade de sinal").Status);
        Assert.True(report.HasFailure);
    }

    [Fact]
    public void A2dp_lines_stay_not_assessed_until_discovery_ran()
    {
        var notConsulted = SetupHealthReportBuilder.Build(new SetupHealthInputs());
        Assert.Equal(SetupHealthStatus.NotAssessed, Line(notConsulted, "Descoberta de alvos").Status);
        Assert.Equal(SetupHealthStatus.NotAssessed, Line(notConsulted, "Estado do receptor de áudio").Status);

        var empty = SetupHealthReportBuilder.Build(new SetupHealthInputs { A2dpDiscoveryConsulted = true });
        Assert.Equal(SetupHealthStatus.Unavailable, Line(empty, "Descoberta de alvos").Status);

        var found = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            A2dpDiscoveryConsulted = true,
            A2dpTargetCount = 2,
            A2dpState = MediaAudioSinkState.Opened,
        });
        Assert.Equal(SetupHealthStatus.Observed, Line(found, "Descoberta de alvos").Status);
        Assert.Equal("Opened", Line(found, "Estado do receptor de áudio").Value);

        var failed = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            A2dpFailure = "HRESULT 0x80070005",
            A2dpState = MediaAudioSinkState.Opened,
        });
        Assert.Equal(SetupHealthStatus.Failed, Line(failed, "Descoberta de alvos").Status);
        Assert.True(failed.HasFailure);
        // A falha na descoberta nao apaga o estado real do sink, que foi observado por outro caminho.
        Assert.Equal("Opened", Line(failed, "Estado do receptor de áudio").Value);
        Assert.Equal(SetupHealthStatus.Observed, Line(failed, "Estado do receptor de áudio").Status);
    }

    [Fact]
    public void Hfp_stages_are_reported_independently()
    {
        // A enumeracao observou transportes, mas a operacao explicita nao rodou: continua gated.
        var gated = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpTypePresent = true,
            HfpTransportDeviceCount = 1,
        });
        var enumeration = Line(gated, "Enumeração do transporte");
        var activation = Line(gated, "Acesso/registro explícito");
        Assert.Equal(SetupHealthStatus.Observed, enumeration.Status);
        Assert.Contains("1 transporte(s)", enumeration.Value, StringComparison.Ordinal);
        Assert.Equal(SetupHealthStatus.Gated, activation.Status);
        Assert.Contains("não avaliado", activation.Value, StringComparison.Ordinal);
        Assert.Contains("pede a permissão ao Windows", activation.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("sucesso", activation.Value, StringComparison.OrdinalIgnoreCase);
        Assert.False(gated.HasFailure);

        // Falha de enumeracao nao contamina a etapa explicita, que segue gated.
        var enumerationFailed = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpEnumerationFailure = "COMException (0x80004005)",
        });
        var failedEnumeration = Line(enumerationFailed, "Enumeração do transporte");
        Assert.Equal(SetupHealthStatus.Failed, failedEnumeration.Status);
        Assert.Contains("0x80004005", failedEnumeration.Value, StringComparison.Ordinal);
        Assert.Equal(SetupHealthStatus.Gated, Line(enumerationFailed, "Acesso/registro explícito").Status);

        // Observacao parcial: a presenca do tipo, ja observada, aparece junto com a falha.
        var partial = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpTypePresent = true,
            HfpEnumerationFailure = "COMException (0x80004005)",
        });
        var partialLine = Line(partial, "Enumeração do transporte");
        Assert.Equal(SetupHealthStatus.Failed, partialLine.Status);
        Assert.Contains("PhoneLineTransportDevice presente", partialLine.Value, StringComparison.Ordinal);

        // Uma negativa real da operacao explicita e um resultado observado, nao uma falha nossa.
        var denied = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpTypePresent = true,
            HfpTransportDeviceCount = 1,
            HfpActivationResult = "AccessDenied (0x80070005)",
        });
        Assert.Equal(SetupHealthStatus.Observed, Line(denied, "Acesso/registro explícito").Status);
        Assert.Contains("AccessDenied", Line(denied, "Acesso/registro explícito").Value, StringComparison.Ordinal);

        // Falha da operacao explicita e rotulada como tal, nunca como enumeracao.
        var activationFailed = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpTypePresent = true,
            HfpTransportDeviceCount = 1,
            HfpActivationFailure = "UnauthorizedAccessException (0x80070005)",
        });
        var failedLine = Line(activationFailed, "Acesso/registro explícito");
        Assert.Equal(SetupHealthStatus.Failed, failedLine.Status);
        Assert.Contains("operação explícita", failedLine.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("enumeração", failedLine.Value, StringComparison.Ordinal);
        Assert.Equal(SetupHealthStatus.Observed, Line(activationFailed, "Enumeração do transporte").Status);
        Assert.True(activationFailed.HasFailure);

        // A falha da etapa explicita tem precedencia sobre um resultado anterior mais antigo.
        var both = SetupHealthReportBuilder.Build(new SetupHealthInputs
        {
            HfpActivationResult = "AccessDenied (0x80070005)",
            HfpActivationFailure = "UnauthorizedAccessException (0x80070005)",
        });
        Assert.Equal(SetupHealthStatus.Failed, Line(both, "Acesso/registro explícito").Status);
    }

    [Theory]
    [InlineData("fresh (0x80004005)", true, "cached (0x80070005)", "fresh (0x80004005)")]
    [InlineData(null, true, "cached (0x80070005)", null)]
    [InlineData(null, false, "cached (0x80070005)", "cached (0x80070005)")]
    [InlineData(null, false, null, null)]
    public void Fresh_hfp_observation_supersedes_a_cached_enumeration_failure(
        string? observedFailure,
        bool observationSucceeded,
        string? cachedFailure,
        string? expected)
    {
        Assert.Equal(expected, SetupHealthReportBuilder.ResolveHfpEnumerationFailure(observedFailure, observationSucceeded, cachedFailure));
    }

    [Fact]
    public void Package_identity_failure_is_reported_as_failure_not_as_absence()
    {
        var failed = SetupHealthReportBuilder.Build(new SetupHealthInputs { PackageIdentityFailure = "COMException (0x80070005)" });
        var line = Line(failed, "Pacote");

        Assert.Equal(SetupHealthStatus.Failed, line.Status);
        Assert.Contains("0x80070005", line.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("não empacotada", line.Value, StringComparison.Ordinal);
        Assert.True(failed.HasFailure);

        var absent = SetupHealthReportBuilder.Build(new SetupHealthInputs { PackageIdentity = "sem identidade de pacote (execução não empacotada)" });
        Assert.Equal(SetupHealthStatus.Observed, Line(absent, "Pacote").Status);
        Assert.False(absent.HasFailure);
    }

    [Fact]
    public void Report_keeps_every_line_inside_a_known_section_and_describes_statuses()
    {
        var report = SetupHealthReportBuilder.Build(new SetupHealthInputs { AdapterAvailable = false });

        var sections = new[]
        {
            SetupHealthReportBuilder.SystemSection,
            SetupHealthReportBuilder.AdapterSection,
            SetupHealthReportBuilder.AudioSection,
            SetupHealthReportBuilder.A2dpSection,
            SetupHealthReportBuilder.HfpSection,
        };
        Assert.All(report.Lines, line => Assert.Contains(line.Section, sections));
        Assert.All(report.Lines, line => Assert.False(string.IsNullOrWhiteSpace(line.Label)));
        Assert.All(report.Lines, line => Assert.False(string.IsNullOrWhiteSpace(line.Value)));

        Assert.Equal("observado", SetupHealthStatusText.Describe(SetupHealthStatus.Observed));
        Assert.Equal("indisponível", SetupHealthStatusText.Describe(SetupHealthStatus.Unavailable));
        Assert.Equal("não avaliado", SetupHealthStatusText.Describe(SetupHealthStatus.NotAssessed));
        Assert.Equal("bloqueado (gate)", SetupHealthStatusText.Describe(SetupHealthStatus.Gated));
        Assert.Equal("falha", SetupHealthStatusText.Describe(SetupHealthStatus.Failed));
    }

    private static SetupHealthLine Line(SetupHealthReport report, string label) =>
        Assert.Single(report.Lines, line => line.Label == label);
}
