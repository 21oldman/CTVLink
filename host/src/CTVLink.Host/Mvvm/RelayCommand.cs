using System.Windows.Input;

namespace CTVLink.Host.Mvvm;

/// <summary>同步/异步命令。异步命令执行期间自动禁用，防止重复点击。</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Func<Task>? _async;
    private readonly Action? _sync;
    private readonly Func<bool>? _can;
    private bool _running;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _sync = execute;
        _can = canExecute;
    }

    public RelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _async = execute;
        _can = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_running && (_can?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        if (_async is null)
        {
            _sync!();
            return;
        }

        _running = true;
        RaiseCanExecuteChanged();
        try
        {
            await _async();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[command] {ex}");
        }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
