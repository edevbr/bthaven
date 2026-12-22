using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using BTHaven.Core.Battery;
using BTHaven.Core.Devices;

namespace BTHaven_App;

/// <summary>
/// Um dispositivo como o hub o enxerga: o modelo observado, a telemetria de bateria e se o audio
/// de midia esta ativo para ele. O hub nao consulta nada por conta propria.
/// </summary>
public sealed record HubDevice(
    BluetoothDeviceModel Model,
    BatteryTelemetryEntry? Telemetry,
    bool MediaActive,
    BluetoothDevicePreference Preference);

/// <summary>
/// Visao do flyout: "Conectados" e "Emparelhados" (os que estao desconectados). Ao contrario da
/// lista da janela principal, ela ignora filtro e busca - o painel mostra sempre o mesmo
/// panorama. Cada dispositivo mantem uma unica linha, entao o estado "ocupado" de um switch
/// sobrevive a reconciliacoes e a mudancas de grupo. Sem tipos de UI: roda no dispatcher, mas e
/// testavel sem ele.
/// </summary>
public sealed class DeviceHub : INotifyPropertyChanged
{
    private readonly Dictionary<string, DeviceRowViewModel> rows = new(StringComparer.OrdinalIgnoreCase);
    private string summary = "Nenhum dispositivo emparelhado";
    private DateTimeOffset lastChangedAt = DateTimeOffset.Now;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DeviceRowViewModel> Connected { get; } = [];

    public ObservableCollection<DeviceRowViewModel> Paired { get; } = [];

    public string Summary { get => summary; private set => Set(ref summary, value); }

    public bool HasConnected => Connected.Count > 0;

    public bool HasPaired => Paired.Count > 0;

    public int ConnectedCount => Connected.Count;

    public int PairedCount => Paired.Count;

    /// <summary>Momento da ultima mudanca observada (inventario ou bateria).</summary>
    public DateTimeOffset LastChangedAt { get => lastChangedAt; private set => Set(ref lastChangedAt, value); }

    /// <summary>Procura a linha pelo id, em qualquer grupo.</summary>
    public bool TryGetRow(string deviceId, out DeviceRowViewModel row) => rows.TryGetValue(deviceId, out row!);

    /// <summary>
    /// Reconcilia as duas listas com a ordem recebida (ja ordenada por quem chama). Um dispositivo
    /// pertence a "Conectados" quando o Windows o reporta conectado ou quando o audio de midia
    /// esta ativo; os demais emparelhados ficam em "Emparelhados". Dispositivos nao emparelhados e
    /// desconectados nao entram.
    /// </summary>
    public void Synchronize(IReadOnlyList<HubDevice> ordered, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ordered);

        var connected = new List<DeviceRowViewModel>();
        var paired = new List<DeviceRowViewModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var item in ordered)
        {
            var model = item.Model;
            var isConnected = model.IsConnected || item.MediaActive;
            if (!isConnected && !model.IsPaired)
            {
                continue;
            }

            if (!rows.TryGetValue(model.Id, out var row))
            {
                row = new DeviceRowViewModel(model, item.Telemetry, item.MediaActive, item.Preference);
                rows[model.Id] = row;
            }
            else
            {
                changed |= row.Update(model, item.Telemetry, item.MediaActive, item.Preference);
            }

            seen.Add(model.Id);
            (isConnected ? connected : paired).Add(row);
        }

        foreach (var stale in rows.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            rows.Remove(stale);
        }

        changed |= !Connected.SequenceEqual(connected) || !Paired.SequenceEqual(paired);
        Reconcile(Connected, connected);
        Reconcile(Paired, paired);
        Summary = BuildSummary(connected.Count, connected.Count + paired.Count);
        // Typing in the search box also lands here; only an observed change moves the stamp.
        if (changed)
        {
            LastChangedAt = now;
        }

        NotifyCounts();
    }

    /// <summary>Atualiza so a linha afetada por uma leitura de bateria, sem reordenar nada.</summary>
    public void UpdateTelemetry(HubDevice item, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!rows.TryGetValue(item.Model.Id, out var row))
        {
            return;
        }

        row.Update(item.Model, item.Telemetry, item.MediaActive, item.Preference);
        LastChangedAt = now;
    }

    internal static string BuildSummary(int connected, int total) => total switch
    {
        0 => "Nenhum dispositivo emparelhado",
        _ => $"{connected} {(connected == 1 ? "conectado" : "conectados")}, {total} {(total == 1 ? "emparelhado" : "emparelhados")}",
    };

    /// <summary>"Atualizado agora", "há 12 s", "há 3 min" e, depois de uma hora, o horario.</summary>
    public static string FormatUpdated(DateTimeOffset lastChangedAt, DateTimeOffset now)
    {
        var elapsed = now - lastChangedAt;
        return elapsed.TotalSeconds switch
        {
            < 2 => "Atualizado agora",
            < 60 => $"Atualizado há {(int)elapsed.TotalSeconds} s",
            < 3600 => $"Atualizado há {(int)elapsed.TotalMinutes} min",
            _ => $"Atualizado às {lastChangedAt.ToLocalTime():HH:mm}",
        };
    }

    // Atualiza no lugar: remove o que saiu, insere o que chegou e move o que mudou de posicao,
    // para o ItemsControl nao recriar linhas (perderia foco e o progresso de um switch ocupado).
    private static void Reconcile(ObservableCollection<DeviceRowViewModel> target, IReadOnlyList<DeviceRowViewModel> ordered)
    {
        var retained = new HashSet<DeviceRowViewModel>(ordered);
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!retained.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < ordered.Count; index++)
        {
            var row = ordered[index];
            if (index < target.Count && ReferenceEquals(target[index], row))
            {
                continue;
            }

            var currentIndex = target.IndexOf(row);
            if (currentIndex < 0)
            {
                target.Insert(index, row);
            }
            else
            {
                target.Move(currentIndex, index);
            }
        }
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(HasConnected));
        OnPropertyChanged(nameof(HasPaired));
        OnPropertyChanged(nameof(ConnectedCount));
        OnPropertyChanged(nameof(PairedCount));
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
