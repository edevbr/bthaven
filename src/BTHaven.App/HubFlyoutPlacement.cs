namespace BTHaven_App;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

/// <summary>
/// Onde o flyout fica na tela, em pixels fisicos. A borda da barra de tarefas sai da diferenca
/// entre a area util e os limites do monitor; com a barra oculta automaticamente as duas
/// coincidem e a barra e tratada como inferior, a posicao padrao do Windows 11. O painel encosta
/// no canto da bandeja e cresce para dentro da tela.
/// </summary>
public static class HubFlyoutPlacement
{
    public static TaskbarEdge DetectTaskbarEdge(PixelRect workArea, PixelRect monitor)
    {
        if (workArea.Bottom < monitor.Bottom) return TaskbarEdge.Bottom;
        if (workArea.Y > monitor.Y) return TaskbarEdge.Top;
        if (workArea.X > monitor.X) return TaskbarEdge.Left;
        if (workArea.Right < monitor.Right) return TaskbarEdge.Right;
        return TaskbarEdge.Bottom;
    }

    public static PixelRect Compute(PixelRect workArea, PixelRect monitor, int width, int height, int margin)
    {
        var maxWidth = Math.Max(1, workArea.Width - 2 * margin);
        var maxHeight = Math.Max(1, workArea.Height - 2 * margin);
        var w = Math.Clamp(width, 1, maxWidth);
        var h = Math.Clamp(height, 1, maxHeight);

        var edge = DetectTaskbarEdge(workArea, monitor);
        var x = edge == TaskbarEdge.Left ? workArea.X + margin : workArea.Right - w - margin;
        var y = edge == TaskbarEdge.Top ? workArea.Y + margin : workArea.Bottom - h - margin;
        return new PixelRect(x, y, w, h);
    }
}

/// <summary>
/// Evita que o mesmo clique feche e reabra o painel: clicar no icone tira o foco do flyout (que se
/// esconde) e logo em seguida dispara o clique do icone (que alternaria de volta). Enquanto nada
/// foi escondido por perda de foco, nada fica bloqueado - sem valor sentinela que estoure a conta.
/// </summary>
public sealed class ReopenGuard(long windowMilliseconds)
{
    private long? lastAutoHide;

    public void NoteAutoHide(long nowMilliseconds) => lastAutoHide = nowMilliseconds;

    public bool IsBlocked(long nowMilliseconds) =>
        lastAutoHide is long hidden && nowMilliseconds - hidden <= windowMilliseconds;
}
