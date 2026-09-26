namespace BTHaven_App;

// Qual ação o botão de áudio A2DP oferece. Sem texto e sem tipos de UI: a cópia local fica
// na página e o comportamento (precedência, retry, indisponibilidade) fica testável.
internal enum MediaAudioActionKind
{
    /// <summary>Um alvo A2DP confirmado pode ser ativado.</summary>
    Activate,

    /// <summary>Sem alvo confirmado: repetir a descoberta é a ação disponível.</summary>
    Rediscover,

    /// <summary>O dispositivo não expõe áudio A2DP e nada pode ser repetido.</summary>
    Unavailable,
}

internal static class MediaAudioActionState
{
    public static (MediaAudioActionKind Kind, bool Enabled) Resolve(
        bool hasConfirmedTarget,
        bool supportsMedia,
        bool allowRediscovery,
        bool disposed)
    {
        // Um alvo único devolvido pelo seletor oficial é evidência direta e vence a ausência
        // de categoria de áudio informada pelo Windows; sem alvo, a reconsulta continua
        // disponível para dispositivos de mídia e também depois de uma falha de consulta.
        var canRediscover = supportsMedia || allowRediscovery;
        var kind = hasConfirmedTarget
            ? MediaAudioActionKind.Activate
            : canRediscover
                ? MediaAudioActionKind.Rediscover
                : MediaAudioActionKind.Unavailable;
        return (kind, kind != MediaAudioActionKind.Unavailable && !disposed);
    }
}
