using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace BTHaven_App;

// WinUI 3 nao tem DataStateTrigger (XamlCompiler WMC0001); a visibilidade dos
// TextBlocks de status alternam a foreground ThemeResource apropriada no XAML.
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ^ parameter is "invert" ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
