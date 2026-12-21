using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace Printem.Views;

public sealed record CommandPaletteItem(
    string Id,
    string Title,
    string Category,
    string Shortcut,
    ICommand Command,
    object? Parameter = null);

public partial class CommandPaletteWindow : Window, INotifyPropertyChanged
{
    private readonly IReadOnlyList<CommandPaletteItem> _allCommands;
    private string _filterText = string.Empty;
    private CommandPaletteItem? _selectedCommand;

    public CommandPaletteWindow(IEnumerable<CommandPaletteItem> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _allCommands = commands.ToList();

        InitializeComponent();
        DataContext = this;

        ApplyFilter();
        Loaded += (_, _) =>
        {
            TxtFilter.Focus();
            TxtFilter.SelectAll();
        };
    }

    public ObservableCollection<CommandPaletteItem> FilteredCommands { get; } = new();

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (string.Equals(_filterText, value, StringComparison.Ordinal))
                return;

            _filterText = value ?? string.Empty;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public CommandPaletteItem? SelectedCommand
    {
        get => _selectedCommand;
        set
        {
            if (Equals(_selectedCommand, value))
                return;

            _selectedCommand = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void ApplyFilter()
    {
        string query = _filterText.Trim();
        FilteredCommands.Clear();

        foreach (CommandPaletteItem item in _allCommands)
        {
            if (string.IsNullOrEmpty(query) ||
                item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Shortcut.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(item);
            }
        }

        SelectedCommand = FilteredCommands.FirstOrDefault();
    }

    private void ExecuteSelectedAndClose()
    {
        if (SelectedCommand is null)
            return;

        if (SelectedCommand.Command.CanExecute(SelectedCommand.Parameter))
        {
            DialogResult = true;
            Close();
            SelectedCommand.Command.Execute(SelectedCommand.Parameter);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelectedAndClose();
            e.Handled = true;
        }
    }

    private void TxtFilter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (FilteredCommands.Count == 0)
            return;

        if (e.Key == Key.Down)
        {
            int next = Math.Min(FilteredCommands.Count - 1, LstCommands.SelectedIndex + 1);
            LstCommands.SelectedIndex = next;
            LstCommands.ScrollIntoView(LstCommands.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            int prev = Math.Max(0, LstCommands.SelectedIndex - 1);
            LstCommands.SelectedIndex = prev;
            LstCommands.ScrollIntoView(LstCommands.SelectedItem);
            e.Handled = true;
        }
    }

    private void LstCommands_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ExecuteSelectedAndClose();
    }

    private void LstCommands_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (LstCommands.SelectedItem is CommandPaletteItem)
        {
            ExecuteSelectedAndClose();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
