using BTHaven.Core.Devices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace BTHaven_App;

// O filtro continua sendo um unico valor de BluetoothDeviceFilter. Os chips (Conectados, Todos) e
// o menu "Mais filtros" apenas o exibem e o alteram; nenhum controle e a fonte da verdade.
public sealed partial class MainPage
{
    // A primeira abertura nao deve parecer vazia quando o telefone esta emparelhado mas nao
    // conectado no momento. "Todos" mostra o inventario e os chips continuam permitindo focar
    // nos conectados com um clique.
    private BluetoothDeviceFilter currentFilter = BluetoothDeviceFilter.All;

    private BluetoothDeviceFilter GetSelectedFilter() => currentFilter;

    private void FilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && Enum.TryParse<BluetoothDeviceFilter>(tag, out var filter))
        {
            ApplyFilter(filter);
            return;
        }

        UpdateFilterVisuals();
    }

    private void MoreFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } && Enum.TryParse<BluetoothDeviceFilter>(tag, out var filter))
        {
            ApplyFilter(filter);
            return;
        }

        UpdateFilterVisuals();
    }

    private void ApplyFilter(BluetoothDeviceFilter filter)
    {
        var changed = filter != currentFilter;
        currentFilter = filter;
        // Mesmo sem mudanca: um clique num chip ja marcado o desmarcaria, e o chip deve voltar.
        UpdateFilterVisuals();
        if (!changed)
        {
            return;
        }

        logger.Info("App.Filter.Changed", new Dictionary<string, object?>
        {
            ["filter"] = filter.ToString(),
        });
        if (loaded && !disposed)
        {
            RefreshRows();
            RefreshVisibleBatteryTelemetry(onlyMissing: true);
        }
    }

    private void UpdateFilterVisuals()
    {
        FilterConnectedChip.IsChecked = currentFilter == BluetoothDeviceFilter.Connected;
        FilterAllChip.IsChecked = currentFilter == BluetoothDeviceFilter.All;

        string? moreLabel = null;
        if (MoreFiltersButton.Flyout is MenuFlyout menu)
        {
            foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>())
            {
                var selected = string.Equals(item.Tag?.ToString(), currentFilter.ToString(), StringComparison.Ordinal);
                item.IsChecked = selected;
                if (selected)
                {
                    moreLabel = item.Text;
                }
            }
        }

        // Quando o filtro ativo vive no menu, o botao diz qual e, em vez de "Mais filtros".
        MoreFiltersButton.Content = moreLabel ?? "Mais filtros";
    }
}
