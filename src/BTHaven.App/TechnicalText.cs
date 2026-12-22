namespace BTHaven_App;

/// <summary>
/// The one pt-BR wording for the state, status and reason values that Windows and the services
/// report as identifiers. The log keeps the original value; only the screen is translated.
/// </summary>
internal static class TechnicalText
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Unknown"] = "desconhecido",
        ["Unspecified"] = "não informado",

        // A2DP connection, open result and sink states.
        ["Disabled"] = "desligado",
        ["Starting"] = "iniciando",
        ["Started"] = "pronto",
        ["Opening"] = "abrindo",
        ["Opened"] = "aberto",
        ["Closed"] = "fechado",
        ["Success"] = "sucesso",
        ["Failed"] = "falha",
        ["RequestTimedOut"] = "tempo esgotado",
        ["UnknownFailure"] = "falha desconhecida",
        ["cancelled"] = "cancelado",
        ["Canceled"] = "cancelado",
        ["unexpected"] = "encerrado pelo celular ou pelo Windows",
        ["incomingConnection"] = "substituído por uma conexão do celular",
        ["Superseded"] = "substituído por outra conexão",
        ["generationChanged"] = "substituído por outra conexão",
        ["notOpened"] = "o áudio não estava aberto",
        ["disposed"] = "serviço encerrado",
        ["TryCreateFromId returned null"] = "o Windows não criou a conexão",

        // Permissions and phone transport.
        ["Allowed"] = "permitido",
        ["AccessDenied"] = "acesso negado",
        ["DeniedBySystem"] = "negado pelo Windows",
        ["DeniedByUser"] = "negado pelo usuário",
        ["NotSupported"] = "não suportado",
        ["RegistrationFailed"] = "registro não confirmado",
        ["ConnectionFailed"] = "conexão não concluída",
        ["Exception"] = "erro",
        ["CanRouteToLocalDevice"] = "o áudio pode vir para este computador",
        ["CannotRouteToLocalDevice"] = "o áudio não pode vir para este computador",

        // Device, watcher and inspection states.
        ["Connected"] = "conectado",
        ["Disconnected"] = "desconectado",
        ["Present"] = "presente",
        ["PairedPresent"] = "emparelhado, presente",
        ["PairedDisconnected"] = "emparelhado, desconectado",
        ["Removed"] = "removido",
        ["Created"] = "criado",
        ["EnumerationCompleted"] = "lista concluída",
        ["Stopping"] = "parando",
        ["Stopped"] = "parado",
        ["Aborted"] = "interrompido",
        ["Observed"] = "observado",
        ["Discovered"] = "encontrado",
        ["Available"] = "disponível",
        ["NotAvailable"] = "indisponível",
        ["Unavailable"] = "indisponível",
        ["NotExposed"] = "não exposto",
        ["NotConfigured"] = "não configurado",
        ["NotRequested"] = "não consultado",
        ["Loading"] = "consultando",
        ["Ambiguous"] = "ambíguo",
        ["SkippedNotConnected"] = "não consultado, aparelho desconectado",
        ["Unreachable"] = "fora de alcance",
        ["ProtocolError"] = "erro de protocolo",
        ["AssociationEndpoint"] = "Associação",
        ["BluetoothClassic"] = "Bluetooth Classic",
        ["BluetoothLE"] = "Bluetooth LE",
        ["Classic"] = "Bluetooth Classic",
        ["LowEnergy"] = "Bluetooth LE",
        ["DualMode"] = "Bluetooth Classic + LE",

        // Battery confidence and the reasons a battery value is missing.
        ["Low"] = "baixa",
        ["Medium"] = "média",
        ["High"] = "alta",
        ["No connected Low Energy endpoint"] = "sem conexão Bluetooth LE",
        ["The device did not answer in time"] = "o aparelho não respondeu a tempo",
        ["Battery Service was not returned"] = "o aparelho não oferece o serviço de bateria",
        ["Battery Level characteristic did not return a usable value"] = "o aparelho não devolveu um valor válido",
        ["No endpoint reference"] = "sem endpoint para consultar",
        ["Properties exposed no usable percentage or charging state"] = "o Windows não informou nível nem carga",
        ["No endpoint exposed a usable percentage or charging state"] = "o Windows não informou nível nem carga",
        ["No trustworthy battery value was returned."] = "Nenhum valor confiável de bateria foi devolvido.",
        ["No official A2DP target matched this device."] = "Nenhum alvo A2DP do Windows corresponde a este dispositivo.",
        ["No PhoneLineTransportDevice matched this device."] = "Nenhum transporte de chamadas do Windows corresponde a este dispositivo.",

        ["Render"] = "saída",
        ["Capture"] = "entrada",
    };

    /// <summary>A value without a label is shown as it came, so a new Windows code is never hidden.</summary>
    public static string Describe(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "desconhecido" : Labels.GetValueOrDefault(value, value);

    public static string YesNo(bool? value) => value switch
    {
        true => "sim",
        false => "não",
        _ => "desconhecido",
    };
}
