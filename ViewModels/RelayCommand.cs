using System.Windows.Input;

namespace Printem.ViewModels;

/// <summary>
/// Synchronous ICommand implementation with optional error routing.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private EventHandler? _canExecuteChanged;

    public RelayCommand(Action execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        try
        {
            _execute();
        }
        catch (Exception ex) when (_onError is not null)
        {
            _onError(ex);
        }
    }

    public void RaiseCanExecuteChanged()
    {
        _canExecuteChanged?.Invoke(this, EventArgs.Empty);
        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>
/// Generic synchronous ICommand implementation with optional error routing.
/// </summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private EventHandler? _canExecuteChanged;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null, Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(ConvertParameter(parameter)) ?? true;

    public void Execute(object? parameter)
    {
        T? typed = ConvertParameter(parameter);
        if (_canExecute is not null && !_canExecute(typed))
        {
            return;
        }

        try
        {
            _execute(typed);
        }
        catch (Exception ex) when (_onError is not null)
        {
            _onError(ex);
        }
    }

    public void RaiseCanExecuteChanged()
    {
        _canExecuteChanged?.Invoke(this, EventArgs.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    private static T? ConvertParameter(object? parameter)
    {
        if (parameter is T typed)
        {
            return typed;
        }

        if (parameter is null)
        {
            return default;
        }

        return (T?)Convert.ChangeType(parameter, typeof(T));
    }
}

/// <summary>
/// Asynchronous ICommand implementation preventing unintended re-entrancy and routing exceptions.
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<CancellationToken, Task> _executeAsync;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private readonly bool _allowConcurrent;
    private int _isExecuting;
    private CancellationTokenSource? _activeCts;
    private EventHandler? _canExecuteChanged;

    public AsyncRelayCommand(
        Func<Task> executeAsync,
        Func<bool>? canExecute = null,
        Action<Exception>? onError = null,
        bool allowConcurrent = false)
        : this(_ => executeAsync(), canExecute, onError, allowConcurrent)
    {
        ArgumentNullException.ThrowIfNull(executeAsync);
    }

    public AsyncRelayCommand(
        Func<CancellationToken, Task> executeAsync,
        Func<bool>? canExecute = null,
        Action<Exception>? onError = null,
        bool allowConcurrent = false)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecute = canExecute;
        _onError = onError;
        _allowConcurrent = allowConcurrent;
    }

    public bool IsExecuting => Volatile.Read(ref _isExecuting) != 0;

    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter)
    {
        if (!_allowConcurrent && IsExecuting)
        {
            return false;
        }

        return _canExecute?.Invoke() ?? true;
    }

    public async void Execute(object? parameter)
    {
        await ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        if (!_allowConcurrent && Interlocked.Exchange(ref _isExecuting, 1) == 1)
        {
            return;
        }

        if (_allowConcurrent)
        {
            Interlocked.Increment(ref _isExecuting);
        }

        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        RaiseCanExecuteChanged();

        try
        {
            await _executeAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelled by user or superseded by another operation.
        }
        catch (Exception ex) when (_onError is not null)
        {
            _onError(ex);
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }

            if (_allowConcurrent)
            {
                Interlocked.Decrement(ref _isExecuting);
            }
            else
            {
                Interlocked.Exchange(ref _isExecuting, 0);
            }

            RaiseCanExecuteChanged();
        }
    }

    public void Cancel()
    {
        _activeCts?.Cancel();
    }

    public void RaiseCanExecuteChanged()
    {
        _canExecuteChanged?.Invoke(this, EventArgs.Empty);
        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>
/// Generic asynchronous ICommand implementation with optional error routing.
/// </summary>
public sealed class AsyncRelayCommand<T> : ICommand
{
    private readonly Func<T?, CancellationToken, Task> _executeAsync;
    private readonly Func<T?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private readonly bool _allowConcurrent;
    private int _isExecuting;
    private EventHandler? _canExecuteChanged;

    public AsyncRelayCommand(
        Func<T?, Task> executeAsync,
        Func<T?, bool>? canExecute = null,
        Action<Exception>? onError = null,
        bool allowConcurrent = false)
        : this((arg, _) => executeAsync(arg), canExecute, onError, allowConcurrent)
    {
        ArgumentNullException.ThrowIfNull(executeAsync);
    }

    public AsyncRelayCommand(
        Func<T?, CancellationToken, Task> executeAsync,
        Func<T?, bool>? canExecute = null,
        Action<Exception>? onError = null,
        bool allowConcurrent = false)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _canExecute = canExecute;
        _onError = onError;
        _allowConcurrent = allowConcurrent;
    }

    public bool IsExecuting => Volatile.Read(ref _isExecuting) != 0;

    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter)
    {
        if (!_allowConcurrent && IsExecuting)
        {
            return false;
        }

        return _canExecute?.Invoke(ConvertParameter(parameter)) ?? true;
    }

    public async void Execute(object? parameter)
    {
        await ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter = null)
    {
        T? typed = ConvertParameter(parameter);
        if (!CanExecute(parameter))
        {
            return;
        }

        if (!_allowConcurrent && Interlocked.Exchange(ref _isExecuting, 1) == 1)
        {
            return;
        }

        if (_allowConcurrent)
        {
            Interlocked.Increment(ref _isExecuting);
        }

        RaiseCanExecuteChanged();

        try
        {
            await _executeAsync(typed, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation.
        }
        catch (Exception ex) when (_onError is not null)
        {
            _onError(ex);
        }
        finally
        {
            if (_allowConcurrent)
            {
                Interlocked.Decrement(ref _isExecuting);
            }
            else
            {
                Interlocked.Exchange(ref _isExecuting, 0);
            }

            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged()
    {
        _canExecuteChanged?.Invoke(this, EventArgs.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    private static T? ConvertParameter(object? parameter)
    {
        if (parameter is T typed)
        {
            return typed;
        }

        if (parameter is null)
        {
            return default;
        }

        return (T?)Convert.ChangeType(parameter, typeof(T));
    }
}
