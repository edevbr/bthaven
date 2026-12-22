using BTHaven.Core.Devices;

namespace BTHaven_App;

// Decide se a consulta de capacidades (alvo A2DP, transporte HFP, volume remoto) e a
// correlação de alvos continuam valendo para o dispositivo selecionado. Entram na
// comparação apenas os campos que a descoberta usa: categoria, emparelhamento, presença,
// os bits de elegibilidade (mídia/chamadas), os endpoints e a identidade que a correlação
// aceita (ContainerId, endereço e nome). Mudanças apenas de bateria, por exemplo, não
// repetem a descoberta.
internal static class DeviceCapabilityProvenance
{
    private const BluetoothCapabilities EligibilityMask =
        BluetoothCapabilities.MediaAudio | BluetoothCapabilities.PhoneCalls;

    public static bool IsSame(BluetoothDeviceModel previous, BluetoothDeviceModel current) =>
        IsSameExceptConnection(previous, current)
        && previous.IsPresent == current.IsPresent
        && IsSameConnection(previous, current);

    /// <summary>
    /// Only the link moved (connected, present, endpoints up or down): the phone transport and the
    /// remote volume found before still describe the device.
    /// </summary>
    public static bool IsSameExceptConnection(BluetoothDeviceModel previous, BluetoothDeviceModel current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        return previous.Category == current.Category
            && previous.IsPaired == current.IsPaired
            && (previous.Capabilities & EligibilityMask) == (current.Capabilities & EligibilityMask)
            && EqualsIdentity(previous.ContainerId, current.ContainerId)
            && EqualsIdentity(previous.Address, current.Address)
            && EqualsIdentity(previous.Name, current.Name);
    }

    public static bool IsSameConnection(BluetoothDeviceModel previous, BluetoothDeviceModel current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        if (previous.IsConnected != current.IsConnected
            || previous.Endpoints.Count != current.Endpoints.Count)
        {
            return false;
        }

        var previousPreferred = BluetoothEndpointSelection.SelectPreferredConnection(previous);
        var currentPreferred = BluetoothEndpointSelection.SelectPreferredConnection(current);
        if (!SameId(previousPreferred?.Id, currentPreferred?.Id)
            || previousPreferred?.Transport != currentPreferred?.Transport)
        {
            return false;
        }

        return previous.Endpoints.All(previousEndpoint => current.Endpoints.Any(currentEndpoint =>
            SameId(previousEndpoint.Id, currentEndpoint.Id)
            && previousEndpoint.Transport == currentEndpoint.Transport
            && previousEndpoint.IsConnected == currentEndpoint.IsConnected
            && previousEndpoint.IsPresent == currentEndpoint.IsPresent));
    }

    // A correlação de alvos compara identidade sem diferenciar maiúsculas; o valor bruto
    // ainda entra na comparação para que uma identidade descoberta (null -> valor) invalide
    // o alvo A2DP/HFP guardado.
    private static bool EqualsIdentity(string? previous, string? current) =>
        string.Equals(previous, current, StringComparison.OrdinalIgnoreCase);

    private static bool SameId(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
