using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Printem.Core;
using Printem.Services;
using Printem.ViewModels;
using Printem.Views;

namespace Printem;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly OsIntegrationService _osIntegration;
    private readonly IAppLogger _logger;

    private bool _isInspectorCollapsed;
    private bool _allowClose;
    private bool _shownTrayBalloon;
    private bool _suppressScrollSync;

    public MainWindow(
        MainViewModel viewModel,
        OsIntegrationService osIntegration,
        IAppLogger logger)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _osIntegration = osIntegration ?? throw new ArgumentNullException(nameof(osIntegration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        InitializeComponent();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;

        InitializeWindowIcon();
        ApplyTheme(_viewModel.IsDarkTheme);

        SourceInitialized += (_, _) => ApplyTitleBarTheme(_viewModel.IsDarkTheme);
        Loaded += (_, _) => ApplyTheme(_viewModel.IsDarkTheme);
    }

    // ------------------------------------------------------------------
    // Icons, Tray & Theme
    // ------------------------------------------------------------------

    private void InitializeWindowIcon()
    {
        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/printem_logo.ico");
            var res = Application.GetResourceStream(iconUri);
            if (res?.Stream is null)
            {
                return;
            }

            using var mem = new MemoryStream();
            res.Stream.CopyTo(mem);
            mem.Position = 0;

            Icon = BitmapFrame.Create(mem, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("MainWindow", "Failed to initialize application icon.", ex);
        }
    }

    public void PromptAndOpenFiles() => OpenFilesWithDialog();

    public void RestoreFromTray()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        void RestoreCore()
        {
            if (!IsVisible)
            {
                Show();
            }
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            _viewModel.RestorePreviewIfNeeded();
            Activate();
            Focus();
        }

        if (Dispatcher.CheckAccess())
        {
            RestoreCore();
        }
        else
        {
            _ = Dispatcher.InvokeAsync(RestoreCore);
        }
    }

    public void QuitApplication()
    {
        _allowClose = true;
        Close();
    }

    private void ApplyTheme(bool isDark)
    {
        if (Application.Current is App app)
        {
            app.ApplyTheme(isDark);
        }

        BtnThemeToggle.Content = isDark ? "Light" : "Dark";
        ApplyTitleBarTheme(isDark);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void ApplyTitleBarTheme(bool isDark)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int value = isDark ? 1 : 0;
        int hr = DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
        if (hr != 0)
        {
            _logger.LogInfo("Theme", $"DwmSetWindowAttribute returned 0x{hr:X8} (non-fatal on older Windows builds).");
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.IsDarkTheme))
        {
            if (Dispatcher.CheckAccess())
            {
                ApplyTheme(_viewModel.IsDarkTheme);
            }
            else
            {
                _ = Dispatcher.InvokeAsync(() => ApplyTheme(_viewModel.IsDarkTheme));
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentSheetIndex))
        {
            if (Dispatcher.CheckAccess())
            {
                ScrollToSheet(_viewModel.CurrentSheetIndex);
            }
            else
            {
                _ = Dispatcher.InvokeAsync(() => ScrollToSheet(_viewModel.CurrentSheetIndex));
            }
        }
    }

    // ------------------------------------------------------------------
    // Top Command Bar & Inspector Actions
    // ------------------------------------------------------------------

    private void BtnToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _isInspectorCollapsed = !_isInspectorCollapsed;
        InspectorColumn.Width = new GridLength(_isInspectorCollapsed ? 0 : 360);
        InspectorDividerColumn.Width = new GridLength(_isInspectorCollapsed ? 0 : 1);
        InspectorRail.Visibility = _isInspectorCollapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e) => OpenFilesWithDialog();

    private void BtnAddFilesToQueue_Click(object sender, RoutedEventArgs e) => OpenFilesWithDialog(enqueueOnly: true);

    private async void OpenFilesWithDialog(bool enqueueOnly = false)
    {
        var dlg = new OpenFileDialog
        {
            Title = enqueueOnly ? "Add File(s) to Print Queue" : "Open Document(s)",
            Multiselect = true,
            Filter = _viewModel.SupportedFileDialogFilter
        };

        if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0)
        {
            return;
        }

        try
        {
            if (enqueueOnly)
            {
                await _viewModel.EnqueueFilesAsync(dlg.FileNames);
            }
            else
            {
                await _viewModel.OpenFilesAsync(dlg.FileNames);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("FileOpen", "Failed to open selected file(s).", ex);
            MessageBox.Show(this, $"Failed to open file(s):\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnExportPdf_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasDocument)
        {
            MessageBox.Show(this, "Open a document before exporting to PDF.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export Imposed PDF",
            Filter = "PDF Files (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            FileName = _viewModel.SuggestedExportFileName
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await _viewModel.ExportPdfAsync(dlg.FileName);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInfo("Export", "PDF export cancelled by user.");
        }
        catch (Exception ex)
        {
            _logger.LogError("Export", "Failed to export imposed PDF.", ex);
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.IsDarkTheme = !_viewModel.IsDarkTheme;
    }

    private void BtnCommandPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        var items = new List<CommandPaletteItem>
        {
            new("open", "Open Document(s)...", "File", "Ctrl+O", new RelayCommand(() => OpenFilesWithDialog())),
            new("export", "Export Imposed PDF...", "File", "Ctrl+S", new RelayCommand(() => BtnExportPdf_Click(this, new RoutedEventArgs()), () => _viewModel.HasDocument && !_viewModel.IsBusy)),
            new("print", "Print Document", "File", "Ctrl+P", _viewModel.PrintCommand),
            new("close-doc", "Close Document / Clear Queue", "File", "Ctrl+W", _viewModel.ClearQueueCommand),
            new("cancel-job", "Cancel Active Job", "Job", "Esc", _viewModel.CancelJobCommand),
            new("reset", "Reset Job Settings to Defaults", "Settings", "", _viewModel.ResetSettingsCommand),
            new("toggle-theme", "Toggle Dark / Light Theme", "View", "", new RelayCommand(() => _viewModel.IsDarkTheme = !_viewModel.IsDarkTheme)),
            new("toggle-inspector", "Toggle Inspector Rail", "View", "", new RelayCommand(() => BtnToggleInspector_Click(this, new RoutedEventArgs()))),
            new("zoom-fit", "Zoom Preview to Fit", "View", "", new RelayCommand(ZoomToFit)),
            new("zoom-100", "Zoom Preview to 100%", "View", "", new RelayCommand(() => _viewModel.ZoomPercent = 100)),
            new("toggle-split", "Toggle Before / After Split Preview", "View", "", new RelayCommand(() => _viewModel.IsSplitPreviewEnabled = !_viewModel.IsSplitPreviewEnabled)),
            new("toggle-margins", "Toggle Printable-Margin Overlay", "Prepress", "", new RelayCommand(() => _viewModel.ShowMarginOverlay = !_viewModel.ShowMarginOverlay)),
            new("toggle-bleed", "Toggle Bleed Box Overlay", "Prepress", "", new RelayCommand(() => _viewModel.ShowBleedOverlay = !_viewModel.ShowBleedOverlay)),
            new("prev-sheet", "Previous Preview Sheet", "Navigate", "Left", _viewModel.PreviousSheetCommand),
            new("next-sheet", "Next Preview Sheet", "Navigate", "Right", _viewModel.NextSheetCommand),
            new("refresh-printers", "Refresh Printers", "Printer", "", _viewModel.RefreshPrintersCommand),
            new("reveal-data", "Reveal Data & Logs Folder", "App", "", new RelayCommand(() => _osIntegration.RevealInExplorer(_viewModel.DataDirectory))),
            new("default-pdf", "Set as Default PDF Opener...", "OS", "", _viewModel.OpenDefaultPdfSettingsCommand),
            new("reg-pdf", "Register in Windows 'Open with'", "OS", "", _viewModel.RegisterPdfOpenerCommand),
            new("unreg-pdf", "Unregister PDF File Association", "OS", "", _viewModel.UnregisterPdfOpenerCommand),
            new("quit", "Quit Printem", "App", "Ctrl+Q", new RelayCommand(QuitApplication))
        };

        var palette = new CommandPaletteWindow(items) { Owner = this };
        palette.ShowDialog();
    }

    private void BtnDriverPreferences_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _viewModel.ShowDriverPreferences(hwnd);
    }

    private void BtnRevealDataFolder_Click(object sender, RoutedEventArgs e)
    {
        _osIntegration.RevealInExplorer(_viewModel.DataDirectory);
    }

    // ------------------------------------------------------------------
    // Drag-and-Drop
    // ------------------------------------------------------------------

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(f => File.Exists(f) && _viewModel.CanOpenFile(f)))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return;
        }

        List<string> supported = files.Where(f => File.Exists(f) && _viewModel.CanOpenFile(f)).ToList();
        if (supported.Count == 0)
        {
            MessageBox.Show(this, "No supported document files were dropped.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            await _viewModel.OpenFilesAsync(supported);
        }
        catch (Exception ex)
        {
            _logger.LogError("DragDrop", "Failed to open dropped file(s).", ex);
            MessageBox.Show(this, $"Failed to open dropped file(s):\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ------------------------------------------------------------------
    // Preview Canvas: Zoom, Pan, Scroll & Split Slider
    // ------------------------------------------------------------------

    private void BtnZoomFit_Click(object sender, RoutedEventArgs e) => ZoomToFit();

    private void BtnZoomActual_Click(object sender, RoutedEventArgs e) => _viewModel.ZoomPercent = 100;

    private void ZoomToFit()
    {
        double viewportW = Math.Max(120, PreviewScrollViewer.ViewportWidth - 64);
        double viewportH = Math.Max(120, PreviewScrollViewer.ViewportHeight - 108);
        double pageW = Math.Max(100, _viewModel.BasePageWidthDip);
        double pageH = Math.Max(100, _viewModel.BasePageHeightDip);

        double scale = Math.Min(viewportW / pageW, viewportH / pageH);
        double zoomPct = Math.Clamp(Math.Round(scale * 100.0 / 5.0) * 5.0, 25.0, 200.0);
        _viewModel.ZoomPercent = zoomPct;
    }

    private void SplitThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double sheetWidth = Math.Max(100.0, _viewModel.BasePageWidthDip * (_viewModel.ZoomPercent / 100.0));
        double deltaRatio = e.HorizontalChange / sheetWidth;
        _viewModel.SplitRatio = Math.Clamp(_viewModel.SplitRatio + deltaRatio, 0.02, 0.98);
    }

    private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            double step = e.Delta > 0 ? 10.0 : -10.0;
            _viewModel.ZoomPercent = Math.Clamp(_viewModel.ZoomPercent + step, 25.0, 200.0);
            e.Handled = true;
        }
    }

    private void ScrollToSheet(int sheetIndex)
    {
        if (sheetIndex < 0 || sheetIndex >= PreviewSheetsItemsControl.Items.Count)
        {
            return;
        }

        if (PreviewSheetsItemsControl.ItemContainerGenerator.ContainerFromIndex(sheetIndex) is FrameworkElement container)
        {
            _suppressScrollSync = true;
            try
            {
                Point offset = container.TransformToAncestor(PreviewSheetsItemsControl).Transform(new Point(0, 0));
                PreviewScrollViewer.ScrollToVerticalOffset(Math.Max(0, offset.Y - 12));
            }
            finally
            {
                _suppressScrollSync = false;
            }
        }
    }

    private void PreviewScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_suppressScrollSync || PreviewSheetsItemsControl.Items.Count == 0)
        {
            return;
        }

        double probeY = PreviewScrollViewer.VerticalOffset + Math.Min(120.0, PreviewScrollViewer.ViewportHeight * 0.25);
        int detected = 0;

        for (int i = 0; i < PreviewSheetsItemsControl.Items.Count; i++)
        {
            if (PreviewSheetsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
            {
                continue;
            }

            Point pos = container.TransformToAncestor(PreviewSheetsItemsControl).Transform(new Point(0, 0));
            if (probeY >= pos.Y)
            {
                detected = i;
            }
        }

        if (detected != _viewModel.CurrentSheetIndex)
        {
            _viewModel.SetCurrentSheetFromScroll(detected);
        }
    }

    // ------------------------------------------------------------------
    // Keyboard Shortcuts
    // ------------------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool typingInTextBox = Keyboard.FocusedElement is TextBoxBase;

        if (ctrl && e.Key == Key.O)
        {
            OpenFilesWithDialog();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.S)
        {
            BtnExportPdf_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.P)
        {
            if (_viewModel.PrintCommand.CanExecute(null))
            {
                _viewModel.PrintCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.K)
        {
            OpenCommandPalette();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.W)
        {
            if (_viewModel.ClearQueueCommand.CanExecute(null))
            {
                _viewModel.ClearQueueCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Q)
        {
            QuitApplication();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel.IsBusy)
        {
            if (_viewModel.CancelJobCommand.CanExecute(null))
            {
                _viewModel.CancelJobCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (!typingInTextBox && e.Key == Key.Left)
        {
            if (_viewModel.PreviousSheetCommand.CanExecute(null))
            {
                _viewModel.PreviousSheetCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (!typingInTextBox && e.Key == Key.Right)
        {
            if (_viewModel.NextSheetCommand.CanExecute(null))
            {
                _viewModel.NextSheetCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------
    // Window State, Closing Guard & Bounds Persistence
    // ------------------------------------------------------------------

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _viewModel.CloseToTray && _osIntegration.HasTrayIcon)
        {
            Hide();
            _viewModel.ReleasePreviewMemory();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_viewModel.IsBusy)
        {
            MessageBoxResult confirm = MessageBox.Show(
                this,
                "A print or export job is currently active. Cancel it and close Printem?",
                Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                _allowClose = false;
                e.Cancel = true;
                return;
            }

            if (_viewModel.CancelJobCommand.CanExecute(null))
            {
                _viewModel.CancelJobCommand.Execute(null);
            }
        }

        PersistWindowBounds();

        if (!_allowClose && _viewModel.CloseToTray && _osIntegration.HasTrayIcon)
        {
            e.Cancel = true;
            Hide();
            _viewModel.ReleasePreviewMemory();
            if (!_shownTrayBalloon)
            {
                _shownTrayBalloon = true;
                _osIntegration.ShowTrayBalloon(
                    "Printem",
                    "Minimized to system tray (cached preview memory released). Right-click to Exit.");
            }
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        base.OnClosed(e);
        Application.Current?.Shutdown();
    }

    private void PersistWindowBounds()
    {
        try
        {
            bool isMaximized = WindowState == WindowState.Maximized;
            Rect bounds = WindowState != WindowState.Normal && RestoreBounds != Rect.Empty
                ? RestoreBounds
                : new Rect(Left, Top, Width, Height);

            if (!double.IsFinite(bounds.Left) ||
                !double.IsFinite(bounds.Top) ||
                !double.IsFinite(bounds.Width) || bounds.Width <= 0 ||
                !double.IsFinite(bounds.Height) || bounds.Height <= 0)
            {
                return;
            }

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Task saveTask = _viewModel.SaveAppSettingsAsync(
                bounds.Left, bounds.Top, bounds.Width, bounds.Height, isMaximized, timeoutCts.Token);

            if (!saveTask.Wait(TimeSpan.FromSeconds(2)))
            {
                timeoutCts.Cancel();
                _logger.LogWarning("Shutdown", "Timed out waiting to persist window bounds on close.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Shutdown", "Failed to persist window bounds and AppSettings on close.", ex);
        }
    }
}
