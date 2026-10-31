using System.Runtime.InteropServices;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT.Interop;

namespace BTHaven_App;

/// <summary>
/// Painel que o icone da bandeja abre: dispositivos conectados, emparelhados que estao
/// desconectados e a bateria de cada um. E uma janela sem barra de titulo, fora da barra de
/// tarefas e do Alt+Tab, encostada no canto da bandeja. Fecha ao perder o foco, a menos que o
/// usuario o fixe. Os dados vem do <see cref="DeviceHub"/>; a janela nao consulta nada.
/// </summary>
public sealed partial class HubFlyoutWindow : Window
{
    private const int WidthDip = 420;
    private const int MarginDip = 12;
    // Palpite inicial da moldura da janela (borda em cima e embaixo); depois do primeiro layout o
    // valor real e medido por MeasureChrome, porque a moldura depende do tema e do DPI.
    private const double InitialChromeDip = 2;
    // Dois cliques seguidos no icone (um fecha por perda de foco, o outro abre) nao podem
    // reabrir o painel que o primeiro acabou de fechar.
    private const long ReopenGuardMilliseconds = 350;

    private static readonly TraceDiagnosticLogger Logger = TraceDiagnosticLogger.Instance;

    private readonly Func<DeviceRowViewModel, bool, Task> toggleMedia;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly IntPtr hwnd;
    private DisplayArea? anchorArea;
    private bool pinned;
    private bool allowClose;
    private double chromeDip = InitialChromeDip;
    private double scale = 1d;
    private readonly ReopenGuard reopenGuard = new(ReopenGuardMilliseconds);

    public HubFlyoutWindow(DeviceHub hub, Func<DeviceRowViewModel, bool, Task> toggleMedia)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(toggleMedia);
        Hub = hub;
        this.toggleMedia = toggleMedia;
        InitializeComponent();
        // Window nao e FrameworkElement (sem x:Bind nem DataContext proprio): o hub vira o
        // DataContext da raiz e o XAML usa {Binding}, como a lista principal.
        Root.DataContext = hub;
        hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Closing += AppWindow_Closing;
        Activated += HubFlyoutWindow_Activated;
        clock.Tick += (_, _) => UpdateStamp();
        Hub.Connected.CollectionChanged += (_, _) => FitToContent();
        Hub.Paired.CollectionChanged += (_, _) => FitToContent();
    }

    public DeviceHub Hub { get; }

    public bool IsOpen { get; private set; }

    public event EventHandler? OpenMainRequested;

    public event EventHandler? DiagnosticsRequested;

    public void Toggle()
    {
        if (IsOpen)
        {
            Hide();
        }
        else if (!reopenGuard.IsBlocked(Environment.TickCount64))
        {
            Show();
        }
    }

    public void Show()
    {
        anchorArea = DisplayAreaAtCursor();
        // A partir da segunda abertura a lista ja tem medida e nao muda de tamanho, entao o
        // SizeChanged nao dispara: usar a ultima medida (a estimativa so vale antes do 1o layout).
        Place(heightDip: MeasureHeightDip());
        AppWindow.Show(activateWindow: true);
        Activate();
        SetForegroundWindow(hwnd);
        IsOpen = true;
        UpdateStamp();
        clock.Start();
        Logger.Info("App.Hub.Shown", new Dictionary<string, object?>
        {
            ["connected"] = Hub.ConnectedCount,
            ["paired"] = Hub.PairedCount,
        });
    }

    public void Hide()
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        clock.Stop();
        AppWindow.Hide();
        Logger.Info("App.Hub.Hidden");
    }

    /// <summary>Fecha de vez, no encerramento do app; antes disso Fechar so esconde.</summary>
    public void Shutdown()
    {
        allowClose = true;
        clock.Stop();
        IsOpen = false;
        Close();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Alt+F4 no painel esconde em vez de destruir a janela que a bandeja reabre depois.
        if (allowClose)
        {
            return;
        }

        args.Cancel = true;
        Hide();
    }

    private void HubFlyoutWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        Logger.Debug("App.Hub.Activation", new Dictionary<string, object?>
        {
            ["state"] = args.WindowActivationState.ToString(),
            ["open"] = IsOpen,
            ["pinned"] = pinned,
        });
        if (args.WindowActivationState == WindowActivationState.Deactivated && IsOpen && !pinned)
        {
            reopenGuard.NoteAutoHide(Environment.TickCount64);
            Hide();
        }
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        pinned = PinButton.IsChecked == true;
        PinGlyph.Glyph = pinned ? "" : "";
        var label = pinned ? "Desafixar painel" : "Fixar painel";
        ToolTipService.SetToolTip(PinButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PinButton, label);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    private void Diagnostics_Click(object sender, RoutedEventArgs e) =>
        DiagnosticsRequested?.Invoke(this, EventArgs.Empty);

    private void OpenMain_Click(object sender, RoutedEventArgs e) =>
        OpenMainRequested?.Invoke(this, EventArgs.Empty);

    private void MediaToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: DeviceRowViewModel row } toggle)
        {
            _ = toggleMedia(row, toggle.IsOn);
        }
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeviceRowViewModel row })
        {
            _ = toggleMedia(row, true);
        }
    }

    private void ListStack_SizeChanged(object sender, SizeChangedEventArgs e) => FitToContent();

    private void UpdateStamp() =>
        UpdatedText.Text = DeviceHub.FormatUpdated(Hub.LastChangedAt, DateTimeOffset.Now);

    // A janela cresce e encolhe com a lista, ancorada no canto da bandeja. A altura vem do que
    // a lista realmente mediu (o ScrollViewer a mede sem limite), mais cabecalho e rodape; o
    // Compute limita ao que cabe na tela e o resto rola.
    private void FitToContent()
    {
        if (!IsOpen)
        {
            return;
        }

        Place(MeasureHeightDip());
    }

    private double MeasureHeightDip()
    {
        var content = HeaderBar.ActualHeight + ListStack.ActualHeight + FooterBar.ActualHeight;
        return content > 0 ? content + chromeDip : EstimateHeightDip();
    }

    // Antes do primeiro layout nao ha medidas: estimativa pelas linhas de 56 DIP, so para a janela
    // nao aparecer minuscula; o SizeChanged logo depois a ajusta.
    private int EstimateHeightDip() =>
        56 + 2 * 34 + 12 + 56 * Math.Max(1, Hub.ConnectedCount + Hub.PairedCount) + 44;

    private void Place(double heightDip)
    {
        var area = anchorArea ?? DisplayArea.Primary;
        // Mover antes para o monitor certo: o DPI da janela segue o monitor onde ela esta.
        AppWindow.Move(new PointInt32(area.WorkArea.X, area.WorkArea.Y));
        scale = Math.Max(1d, GetDpiForWindow(hwnd) / 96d);
        var rect = HubFlyoutPlacement.Compute(
            ToPixelRect(area.WorkArea),
            ToPixelRect(area.OuterBounds),
            width: (int)Math.Ceiling(WidthDip * scale),
            height: (int)Math.Ceiling(heightDip * scale),
            margin: (int)Math.Ceiling(MarginDip * scale));
        AppWindow.MoveAndResize(new RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
        // Depois do layout da nova altura, confere quanto a janela tem alem da area de conteudo.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, MeasureChrome);
    }

    // Moldura = altura da janela - altura da area de conteudo (a raiz). Se diferir do que a
    // altura calculada supos, a lista ficaria alguns pixels cortada (ou sobraria espaco): corrige
    // uma vez e reposiciona. Nao itera: a moldura nao muda com o conteudo.
    private void MeasureChrome()
    {
        if (!IsOpen || Root.ActualHeight <= 0)
        {
            return;
        }

        var measured = Math.Max(0d, AppWindow.Size.Height / scale - Root.ActualHeight);
        Logger.Debug("App.Hub.Fit", new Dictionary<string, object?>
        {
            ["windowDip"] = Math.Round(AppWindow.Size.Height / scale, 1),
            ["clientDip"] = Math.Round(Root.ActualHeight, 1),
            ["chromeDip"] = Math.Round(measured, 1),
            ["contentDip"] = Math.Round(HeaderBar.ActualHeight + ListStack.ActualHeight + FooterBar.ActualHeight, 1),
        });
        if (Math.Abs(measured - chromeDip) > 0.5)
        {
            chromeDip = measured;
            FitToContent();
        }
    }

    private static PixelRect ToPixelRect(RectInt32 rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static DisplayArea DisplayAreaAtCursor() =>
        GetCursorPos(out var cursor)
            ? DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Primary)
            : DisplayArea.Primary;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
