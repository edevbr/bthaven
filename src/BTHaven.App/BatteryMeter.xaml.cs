using BTHaven.Core.Battery;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

/// <summary>
/// Barra de bateria compacta: o contorno e a cor vem do nivel, o preenchimento da fracao. Sem
/// leitura (Unknown) so o contorno aparece, esmaecido - nunca uma barra que sugira um valor.
/// </summary>
public sealed partial class BatteryMeter : UserControl
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
        nameof(Fraction), typeof(double), typeof(BatteryMeter),
        new PropertyMetadata(0d, (d, _) => ((BatteryMeter)d).Apply()));

    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(BatteryLevel), typeof(BatteryMeter),
        new PropertyMetadata(BatteryLevel.Unknown, (d, _) => ((BatteryMeter)d).Apply()));

    public BatteryMeter()
    {
        InitializeComponent();
        Loaded += (_, _) => Apply();
    }

    public double Fraction
    {
        get => (double)GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public BatteryLevel Level
    {
        get => (BatteryLevel)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    private void Apply()
    {
        FillScale.ScaleX = Math.Clamp(Fraction, 0d, 1d);
        VisualStateManager.GoToState(this, Level switch
        {
            BatteryLevel.Low => "Low",
            BatteryLevel.Critical => "Critical",
            BatteryLevel.Unknown => "Unknown",
            _ => "Normal",
        }, useTransitions: false);
    }
}
