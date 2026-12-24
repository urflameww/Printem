using System.IO;
using System.Windows;
using System.Windows.Threading;
using Printem.Core;
using Printem.Providers;
using Printem.Services;
using Printem.ViewModels;

namespace Printem;

public partial class App : Application
{
    private AppLogger? _logger;
    private JsonPresetStore? _presetStore;
    private OsIntegrationService? _osIntegration;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private AppSettings? _initialSettings;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _logger = new AppLogger();
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Ensure ShutdownMode stays explicit so lightweight --tray mode and hide-to-tray work reliably
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        bool startInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        List<string> initialFiles = ExtractExistingFiles(e.Args);

        try
        {
            _osIntegration = new OsIntegrationService(_logger);

            // Single-instance check: if Printem is already running (e.g. from startup tray),
            // forward clicked PDF paths and exit immediately with zero duplicate footprint.
            if (_osIntegration.TryAcquireOrForwardToExisting(e.Args))
            {
                _osIntegration.Dispose();
                _osIntegration = null;
                Shutdown(0);
                return;
            }

            _presetStore = new JsonPresetStore(_logger);
            _initialSettings = Task.Run(() => _presetStore.LoadSettingsAsync()).GetAwaiter().GetResult();
            ApplyTheme(_initialSettings.IsDarkTheme);

            InitializeTrayIcon();
            _osIntegration.StartSingleInstancePipeServer(OnPipeArgsReceived);

            if (startInTray && initialFiles.Count == 0)
            {
                // Lazy tray startup: defer heavy window/view-model/PDFium/spooler allocation
                // until user opens a PDF or restores the window from the tray.
                _osIntegration.TrimBackgroundMemory();
                return;
            }

            MainWindow window = EnsureMainWindowCreated();
            if (initialFiles.Count > 0)
            {
                window.Loaded += async (_, _) => await OpenInitialFilesAsync(window, initialFiles);
            }
            window.Show();
        }
        catch (Exception ex)
        {
            _logger.LogError("Startup", "Fatal error during application composition.", ex);
            MessageBox.Show(
                $"Printem failed to initialize:\n{ex.Message}",
                "Printem",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private MainWindow EnsureMainWindowCreated()
    {
        if (_mainWindow is not null)
        {
            return _mainWindow;
        }

        if (_logger is null || _presetStore is null || _osIntegration is null)
        {
            throw new InvalidOperationException("Core application services are not initialized.");
        }

        AppSettings settings = _initialSettings ?? Task.Run(() => _presetStore.LoadSettingsAsync()).GetAwaiter().GetResult();

        IPrintSourceProvider[] providers =
        {
            new PdfSourceProvider(_logger),
            new ImageSourceProvider(_logger),
            new TextCodeSourceProvider(_logger),
            new HtmlSourceProvider(_logger),
            new OfficeSourceProvider(_logger),
            new XpsSourceProvider(_logger)
        };

        var sourceRegistry = new PrintSourceRegistry(providers, _logger);
        var rasterPipeline = new RasterPipeline();
        var impositionEngine = new ImpositionEngine();
        var preflightService = new PreflightService();
        var spoolerService = new SpoolerService(rasterPipeline, impositionEngine, _logger);

        _mainViewModel = new MainViewModel(
            _logger,
            sourceRegistry,
            rasterPipeline,
            impositionEngine,
            preflightService,
            _presetStore,
            spoolerService,
            _osIntegration);

        _mainViewModel.ApplyAppSettings(settings);

        var mainWindow = new MainWindow(_mainViewModel, _osIntegration, _logger);
        _osIntegration.ApplyWindowBounds(
            mainWindow,
            settings.WindowLeft,
            settings.WindowTop,
            settings.WindowWidth,
            settings.WindowHeight,
            settings.IsMaximized);

        mainWindow.Closed += (_, _) => _mainWindow = null;
        _mainWindow = mainWindow;
        MainWindow = mainWindow;
        return mainWindow;
    }

    private void InitializeTrayIcon()
    {
        if (_osIntegration is null)
        {
            return;
        }

        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/printem_logo.ico");
            var res = GetResourceStream(iconUri);
            if (res?.Stream is null)
            {
                return;
            }

            _osIntegration.CreateTrayIcon(
                res.Stream,
                onShow: () => DispatchIfAlive(() => RestoreOrCreateMainWindow()),
                onOpenFile: () => DispatchIfAlive(() =>
                {
                    MainWindow window = RestoreOrCreateMainWindow();
                    window.PromptAndOpenFiles();
                }),
                onExit: () => DispatchIfAlive(RequestApplicationExit));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Startup", "Failed to create system tray icon.", ex);
        }
    }

    private MainWindow RestoreOrCreateMainWindow()
    {
        MainWindow window = EnsureMainWindowCreated();
        window.RestoreFromTray();
        return window;
    }

    private void DispatchIfAlive(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = Dispatcher.InvokeAsync(action);
        }
    }

    private void OnPipeArgsReceived(IReadOnlyList<string> args)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        List<string> files = ExtractExistingFiles(args);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            MainWindow window = RestoreOrCreateMainWindow();
            if (files.Count > 0 && _mainViewModel is not null)
            {
                await OpenInitialFilesAsync(window, files);
            }
        });
    }

    private async Task OpenInitialFilesAsync(MainWindow window, IReadOnlyList<string> files)
    {
        if (_mainViewModel is null || files.Count == 0)
        {
            return;
        }

        try
        {
            await _mainViewModel.OpenFilesAsync(files, appendToBatch: _mainViewModel.HasActiveDocument);
        }
        catch (Exception ex)
        {
            _logger?.LogError("Startup", "Failed to open file(s).", ex);
            MessageBox.Show(
                window,
                $"Could not open file(s):\n{ex.Message}",
                "Printem",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RequestApplicationExit()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.QuitApplication();
            return;
        }

        Shutdown(0);
    }

    private static List<string> ExtractExistingFiles(IEnumerable<string> args) =>
        args.Where(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith("--", StringComparison.Ordinal))
            .Select(a => a.Trim('"'))
            .Where(File.Exists)
            .ToList();

    public void ApplyTheme(bool isDark)
    {
        var themeUri = new Uri(
            isDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml",
            UriKind.Relative);

        var newDict = new ResourceDictionary { Source = themeUri };
        if (Resources.MergedDictionaries.Count > 0)
        {
            Resources.MergedDictionaries[0] = newDict;
        }
        else
        {
            Resources.MergedDictionaries.Add(newDict);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;

        try
        {
            (_mainViewModel as IDisposable)?.Dispose();
            _osIntegration?.Dispose();
            _presetStore?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Shutdown", "Error while disposing application services.", ex);
        }

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError("UnhandledException", "Unhandled UI dispatcher exception.", e.Exception);
        MessageBox.Show(
            MainWindow,
            $"An unexpected error occurred:\n{e.Exception.Message}\n\nDetails were logged to:\n{_logger?.LogFilePath}",
            "Printem",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
