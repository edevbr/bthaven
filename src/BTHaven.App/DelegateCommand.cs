using System.Windows.Input;

namespace BTHaven_App;

// ICommand minimo para o clique esquerdo do icone da bandeja, que so aceita comandos.
internal sealed class DelegateCommand(Action execute) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => execute();
}
