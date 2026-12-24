using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Printem.Core;
using Printem.Providers;
using Printem.Services;
using Printem.Views;

namespace Printem.ViewModels;

/// <summary>
/// Primary MVVM coordinator for Printem: manages multi-source batch documents,
/// print job settings with inline validation, named presets, viewport-prioritized
/// async preview rendering, preflight analysis, and print/export execution.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable, IDisposable
{
    private const double DipPerInch = 96.0;
    private const double PointsPerInch = 72.0;
    private const int PreviewRenderDpi = 135;
    private const int ThumbnailRenderDpi = 48;
    private const int MaxPreviewCacheEntries = 96;
    private const int MaxRecentFiles = 10;
    private const double MinZoom = 0.25;
    private const double MaxZoom = 2.50;

    private readonly IAppLogger _logger;
    private readonly PrintSourceRegistry _sourceRegistry;
    private readonly IRasterPipeline _rasterPipeline;
    private readonly IImpositionEngine _impositionEngine;
    private readonly IPreflightService _preflightService;
    private readonly IPresetStore _presetStore;
    private readonly ISpoolerService _spoolerService;
    private readonly OsIntegrationService _osIntegration;

    private readonly object _previewCacheLock = new();
    private readonly Dictionary<(int Revision, int PageIndex), BitmapSource> _previewPageCache = new();
    private readonly LinkedList<(int Revision, int PageIndex)> _previewCacheOrder = new();

    private BatchDocumentSource _activeBatch;
    private int _batchRevision;
    private IReadOnlyList<int> _selectedPageIndices = Array.Empty<int>();
    private PrinterMediaBounds _currentPaperBounds;
    private PrintPreset? _selectedPreset;
    private string _presetNameInput = string.Empty;
    private BatchItemViewModel? _selectedBatchItem;

    private CancellationTokenSource? _previewDebounceCts;
    private CancellationTokenSource? _previewRenderCts;
    private CancellationTokenSource? _jobCts;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private volatile bool _disposed;
    private string _lastPreviewStructureKey = string.Empty;

    private int _currentSheetIndex;
    private int _firstVisibleSheetIndex;
    private int _lastVisibleSheetIndex;

    private bool _isBusy;
    private double _jobProgress;
    private string _statusMessage = "Ready — Drop files or open a document.";
    private string? _lastErrorMessage;
    private string? _lastExportedFilePath;

    // App & UX preferences
    private bool _isDarkTheme = true;
    private bool _closeToTray;
    private bool _launchAtStartup;
    private bool _startMinimizedInTray = true;
    private bool _suppressStartupSideEffect;

    // Preview ergonomics
    private double _previewZoom = 0.85;
    private bool _isSplitBeforeAfter;
    private double _splitRatio = 0.5;
    private bool _showMarginGuides = true;
    private bool _showBleedOverlay;

    // PrintJobSettings fields
    private string _printerName = string.Empty;
    private string _pageRangeExpr = "all";
    private string? _pageRangeError;
    private string _pageRangeSummary = "Open a document to select pages";
    private int _copies = 1;
    private string _copiesText = "1";
    private string? _copiesError;
    private int _qualityDpi = 300;
    private bool _blackAndWhite;
    private string _paperSize = "A4";
    private int _pagesPerSheet = 2;
    private ScaleMode _scaleMode = ScaleMode.FitPaper;
    private bool _twoSided;
    private DuplexEdge _duplexEdge = DuplexEdge.LongEdge;
    private bool _convertDarkSlides;
    private int _whiteClipThreshold = 215;
    private double _contrast = 1.5;
    private double _brightness;
    private bool _drawBorders;
    private bool _drawCropMarks;
    private bool _drawBleedMarks;
    private bool _drawFoldMarks;
    private double _bleedPt = 9.0;
    private string? _bleedPtError;
    private double _duplexGutterDip;
    private string? _duplexGutterError;
    private bool _autoOrientLandscape = true;
    private bool _askPreferencesBeforePrint;

    public MainViewModel(
        IAppLogger logger,
        PrintSourceRegistry sourceRegistry,
        IRasterPipeline rasterPipeline,
        IImpositionEngine impositionEngine,
        IPreflightService preflightService,
        IPresetStore presetStore,
        ISpoolerService spoolerService,
        OsIntegrationService osIntegration)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sourceRegistry = sourceRegistry ?? throw new ArgumentNullException(nameof(sourceRegistry));
        _rasterPipeline = rasterPipeline ?? throw new ArgumentNullException(nameof(rasterPipeline));
        _impositionEngine = impositionEngine ?? throw new ArgumentNullException(nameof(impositionEngine));
        _preflightService = preflightService ?? throw new ArgumentNullException(nameof(preflightService));
        _presetStore = presetStore ?? throw new ArgumentNullException(nameof(presetStore));
        _spoolerService = spoolerService ?? throw new ArgumentNullException(nameof(spoolerService));
        _osIntegration = osIntegration ?? throw new ArgumentNullException(nameof(osIntegration));

        _activeBatch = new BatchDocumentSource(logger: _logger);
        _currentPaperBounds = CreateDefaultPaperBounds(string.Empty, _paperSize);

        Presets.CollectionChanged += OnPresetsCollectionChanged;
        PreflightWarnings.CollectionChanged += OnPreflightCollectionChanged;

        OpenFilesCommand = new AsyncRelayCommand(
            async ct =>
            {
                if (PickOpenFilesAsync is null) return;
                IEnumerable<string>? files = await PickOpenFilesAsync();
                if (files is not null)
                {
                    await OpenFilesAsync(files, appendToBatch: false, ct);
                }
            },
            () => !IsBusy,
            HandleCommandError);

        AddFilesCommand = new AsyncRelayCommand(
            async ct =>
            {
                if (PickOpenFilesAsync is null) return;
                IEnumerable<string>? files = await PickOpenFilesAsync();
                if (files is not null)
                {
                    await OpenFilesAsync(files, appendToBatch: true, ct);
                }
            },
            () => !IsBusy,
            HandleCommandError);

        CloseDocumentCommand = new RelayCommand(
            CloseDocument,
            () => !IsBusy && HasActiveDocument,
            HandleCommandError);

        PrintCommand = new AsyncRelayCommand(
            async _ =>
            {
                Func<IntPtr> hwndProvider = GetOwnerHwnd ?? (() => IntPtr.Zero);
                await PrintAsync(hwndProvider);
            },
            () => CanPrint,
            HandleCommandError);

        ExportPdfCommand = new AsyncRelayCommand(
            async _ =>
            {
                Func<string?> savePicker = PickExportPath ?? (() => null);
                Func<string, bool> overwriteConfirm = ConfirmOverwrite ?? (_ => true);
                await ExportPdfAsync(savePicker, overwriteConfirm);
            },
            () => CanExportPdf,
            HandleCommandError);

        CancelActiveJobCommand = new RelayCommand(
            CancelActiveJob,
            () => IsBusy,
            HandleCommandError);

        RefreshPrintersCommand = new AsyncRelayCommand(
            RefreshPrintersAsync,
            () => !IsBusy,
            HandleCommandError);

        SelectAllPagesCommand = new RelayCommand(
            () => PageRangeExpr = "all",
            () => !IsBusy,
            HandleCommandError);

        PrevSheetCommand = new RelayCommand(
            () => GoToSheet(CurrentSheetIndex - 1),
            () => CanGoPrevSheet,
            HandleCommandError);

        NextSheetCommand = new RelayCommand(
            () => GoToSheet(CurrentSheetIndex + 1),
            () => CanGoNextSheet,
            HandleCommandError);

        ZoomInCommand = new RelayCommand(
            () => PreviewZoom = Math.Min(MaxZoom, PreviewZoom + 0.15),
            () => PreviewZoom < MaxZoom - 0.001,
            HandleCommandError);

        ZoomOutCommand = new RelayCommand(
            () => PreviewZoom = Math.Max(MinZoom, PreviewZoom - 0.15),
            () => PreviewZoom > MinZoom + 0.001,
            HandleCommandError);

        ResetZoomCommand = new RelayCommand(
            () => PreviewZoom = 1.0,
            null,
            HandleCommandError);

        ToggleSplitBeforeAfterCommand = new RelayCommand(
            () => IsSplitBeforeAfter = !IsSplitBeforeAfter,
            null,
            HandleCommandError);

        ToggleMarginGuidesCommand = new RelayCommand(
            () => ShowMarginGuides = !ShowMarginGuides,
            null,
            HandleCommandError);

        ToggleThemeCommand = new RelayCommand(
            () => IsDarkTheme = !IsDarkTheme,
            null,
            HandleCommandError);

        ResetToDefaultsCommand = new RelayCommand(
            ResetToDefaults,
            () => !IsBusy,
            HandleCommandError);

        MoveBatchItemUpCommand = new RelayCommand<BatchItemViewModel>(
            item => MoveBatchItemUp(item ?? SelectedBatchItem),
            item => CanMoveBatchItemUp(item ?? SelectedBatchItem),
            HandleCommandError);

        MoveBatchItemDownCommand = new RelayCommand<BatchItemViewModel>(
            item => MoveBatchItemDown(item ?? SelectedBatchItem),
            item => CanMoveBatchItemDown(item ?? SelectedBatchItem),
            HandleCommandError);

        RemoveBatchItemCommand = new AsyncRelayCommand<BatchItemViewModel>(
            item => RemoveBatchItemAsync(item ?? SelectedBatchItem),
            item => !IsBusy && (item ?? SelectedBatchItem) is not null,
            HandleCommandError);

        RevealInExplorerCommand = new RelayCommand<string>(
            path =>
            {
                string? target = !string.IsNullOrWhiteSpace(path) ? path : LastExportedFilePath ?? SelectedBatchItem?.FilePath;
                if (!string.IsNullOrWhiteSpace(target))
                {
                    _osIntegration.RevealInExplorer(target);
                }
            },
            path => !string.IsNullOrWhiteSpace(path) || !string.IsNullOrWhiteSpace(LastExportedFilePath) || SelectedBatchItem is not null,
            HandleCommandError);

        SavePresetCommand = new AsyncRelayCommand(
            _ => SavePreset(PresetNameInput),
            () => !IsBusy && !string.IsNullOrWhiteSpace(PresetNameInput),
            HandleCommandError);

        ApplyPresetCommand = new RelayCommand<PrintPreset>(
            preset => ApplyPreset(preset ?? SelectedPreset),
            preset => !IsBusy && (preset ?? SelectedPreset) is not null,
            HandleCommandError);

        RenamePresetCommand = new AsyncRelayCommand(
            _ => RenamePreset(SelectedPreset, PresetNameInput),
            () => !IsBusy && SelectedPreset is not null && !string.IsNullOrWhiteSpace(PresetNameInput),
            HandleCommandError);

        OverwritePresetCommand = new AsyncRelayCommand(
            _ => OverwritePreset(SelectedPreset),
            () => !IsBusy && SelectedPreset is not null,
            HandleCommandError);

        DeletePresetCommand = new AsyncRelayCommand<PrintPreset>(
            preset => DeletePreset(preset ?? SelectedPreset),
            preset => !IsBusy && (preset ?? SelectedPreset) is not null,
            HandleCommandError);

        ClearRecentFilesCommand = new AsyncRelayCommand(
            async ct =>
            {
                RecentFiles.Clear();
                await PersistSettingsAsync(ct);
            },
            () => RecentFiles.Count > 0,
            HandleCommandError);

        OpenRecentFileCommand = new AsyncRelayCommand<string>(
            async (path, ct) =>
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await OpenFilesAsync(new[] { path }, appendToBatch: false, ct);
                }
            },
            path => !IsBusy && !string.IsNullOrWhiteSpace(path),
            HandleCommandError);

        SetPagesPerSheetCommand = new RelayCommand<int>(
            count => PagesPerSheet = count is 1 or 4 ? count : 2,
            _ => !IsBusy,
            HandleCommandError);

        ToggleTwoSidedCommand = new RelayCommand(
            () => TwoSided = !TwoSided,
            () => !IsBusy,
            HandleCommandError);

        ToggleConvertDarkSlidesCommand = new RelayCommand(
            () => ConvertDarkSlides = !ConvertDarkSlides,
            () => !IsBusy,
            HandleCommandError);

        RegisterPdfOpenerCommand = new RelayCommand(
            RegisterAsPdfOpener,
            null,
            HandleCommandError);

        UnregisterPdfOpenerCommand = new RelayCommand(
            UnregisterPdfOpener,
            () => IsPdfOpenerRegistered,
            HandleCommandError);

        OpenDefaultPdfSettingsCommand = new RelayCommand(
            OpenDefaultPdfSettings,
            null,
            HandleCommandError);

        CommandPaletteActions = BuildCommandPaletteActions();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // UI Callback Delegates for dialogs / window handles
    public Func<Task<IEnumerable<string>?>>? PickOpenFilesAsync { get; set; }
    public Func<string?>? PickExportPath { get; set; }
    public Func<string, bool>? ConfirmOverwrite { get; set; }
    public Func<IntPtr>? GetOwnerHwnd { get; set; }
    public Action<bool>? ThemeChangedCallback { get; set; }

    // Option Lists for XAML ComboBoxes
    public IReadOnlyList<string> AvailablePaperSizes { get; } = ["A4", "Letter", "A5", "Legal"];
    public IReadOnlyList<ScaleMode> AvailableScaleModes { get; } = [ScaleMode.FitPaper, ScaleMode.FitPrintable, ScaleMode.ActualSize];
    public IReadOnlyList<DuplexEdge> AvailableDuplexEdges { get; } = [DuplexEdge.LongEdge, DuplexEdge.ShortEdge];
    public IReadOnlyList<int> AvailableDpis { get; } = [150, 250, 300, 400, 600];

    // Collections
    public ObservableCollection<BatchItemViewModel> BatchItems { get; } = new();
    public ObservableCollection<BatchItemViewModel> BatchQueue => BatchItems;
    public ObservableCollection<string> RecentFiles { get; } = new();
    public ObservableCollection<string> Printers { get; } = new();
    public ObservableCollection<PrintPreset> Presets { get; } = new();
    public ObservableCollection<PreviewSheetItem> PreviewSheets { get; } = new();
    public ObservableCollection<PreflightWarning> PreflightWarnings { get; } = new();

    public IReadOnlyList<CommandPaletteItem> CommandPaletteActions { get; }

    // Commands
    public ICommand OpenFilesCommand { get; }
    public ICommand AddFilesCommand { get; }
    public ICommand CloseDocumentCommand { get; }
    public ICommand ClearQueueCommand => CloseDocumentCommand;
    public ICommand PrintCommand { get; }
    public ICommand ExportPdfCommand { get; }
    public ICommand CancelActiveJobCommand { get; }
    public ICommand CancelJobCommand => CancelActiveJobCommand;
    public ICommand RefreshPrintersCommand { get; }
    public ICommand SelectAllPagesCommand { get; }
    public ICommand PrevSheetCommand { get; }
    public ICommand PreviousSheetCommand => PrevSheetCommand;
    public ICommand NextSheetCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand ResetZoomCommand { get; }
    public ICommand ToggleSplitBeforeAfterCommand { get; }
    public ICommand ToggleMarginGuidesCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand ResetToDefaultsCommand { get; }
    public ICommand ResetSettingsCommand => ResetToDefaultsCommand;
    public ICommand MoveBatchItemUpCommand { get; }
    public ICommand MoveQueueItemUpCommand => MoveBatchItemUpCommand;
    public ICommand MoveBatchItemDownCommand { get; }
    public ICommand MoveQueueItemDownCommand => MoveBatchItemDownCommand;
    public ICommand RemoveBatchItemCommand { get; }
    public ICommand RemoveQueueItemCommand => RemoveBatchItemCommand;
    public ICommand RevealInExplorerCommand { get; }
    public ICommand SavePresetCommand { get; }
    public ICommand ApplyPresetCommand { get; }
    public ICommand LoadPresetCommand => ApplyPresetCommand;
    public ICommand RenamePresetCommand { get; }
    public ICommand OverwritePresetCommand { get; }
    public ICommand DeletePresetCommand { get; }
    public ICommand ClearRecentFilesCommand { get; }
    public ICommand OpenRecentFileCommand { get; }
    public ICommand SetPagesPerSheetCommand { get; }
    public ICommand ToggleTwoSidedCommand { get; }
    public ICommand ToggleConvertDarkSlidesCommand { get; }
    public ICommand RegisterPdfOpenerCommand { get; }
    public ICommand UnregisterPdfOpenerCommand { get; }
    public ICommand OpenDefaultPdfSettingsCommand { get; }

    public bool IsPdfOpenerRegistered => _osIntegration.IsPdfOpenerRegistered();
    public string PdfOpenerStatusText => IsPdfOpenerRegistered
        ? "Registered for .pdf ('Open with' & Default Apps)"
        : "Not yet registered as a Windows PDF opener";

    // Document / Batch State
    public BatchDocumentSource ActiveBatch => _activeBatch;
    public string DataDirectory => _presetStore.DataDirectory;
    public string SupportedFileDialogFilter => BuildOpenFileFilter();
    public int TotalSourcePages => _activeBatch.PageCount;
    public bool HasActiveDocument => BatchItems.Count > 0;
    public bool HasDocument => HasActiveDocument;
    public bool HasNoPresets => Presets.Count == 0;
    public bool HasPreflightWarnings => PreflightWarnings.Count > 0;
    public string PreflightHeader => PreflightWarnings.Count == 0 ? "Preflight Warnings" : $"Preflight Warnings ({PreflightWarnings.Count})";
    public IReadOnlyList<int> SelectedPageIndices => _selectedPageIndices;
    public int SelectedPageCount => _selectedPageIndices.Count;
    public string TotalPagesText => $"Pages: {TotalSourcePages}";
    public string SelectedPagesText => $"Selected: {SelectedPageCount}";

    public int TotalSheets
    {
        get
        {
            if (_selectedPageIndices.Count == 0)
            {
                return 0;
            }

            int perSheet = NormalizePagesPerSheet(_pagesPerSheet);
            return (_selectedPageIndices.Count + perSheet - 1) / perSheet;
        }
    }

    public string ActiveDocumentTitle
    {
        get
        {
            if (BatchItems.Count == 0)
            {
                return "No document loaded";
            }

            if (BatchItems.Count == 1)
            {
                return BatchItems[0].DisplayName;
            }

            return $"{BatchItems.Count} files in batch";
        }
    }

    public string ActiveDocumentPath => BatchItems.FirstOrDefault()?.FilePath ?? string.Empty;

    public string ActiveDocumentMeta =>
        BatchItems.Count == 0
            ? string.Empty
            : $"{TotalSourcePages}p · {TotalSheets} sheet{(TotalSheets == 1 ? string.Empty : "s")}";

    public string SuggestedExportFileName
    {
        get
        {
            if (BatchItems.Count == 0)
            {
                return "printem_export.pdf";
            }

            string stem = Path.GetFileNameWithoutExtension(BatchItems[0].DisplayName);
            if (string.IsNullOrWhiteSpace(stem))
            {
                stem = "printem";
            }

            return $"{stem}_print_ready.pdf";
        }
    }

    public BatchItemViewModel? SelectedBatchItem
    {
        get => _selectedBatchItem;
        set
        {
            if (SetField(ref _selectedBatchItem, value))
            {
                OnPropertyChanged(nameof(SelectedQueueItem));
                RaiseAllCommandStates();
            }
        }
    }

    public BatchItemViewModel? SelectedQueueItem
    {
        get => SelectedBatchItem;
        set => SelectedBatchItem = value;
    }

    public PrintPreset? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetField(ref _selectedPreset, value))
            {
                if (value is not null && string.IsNullOrWhiteSpace(_presetNameInput))
                {
                    PresetNameInput = value.Name;
                }
                RaiseAllCommandStates();
            }
        }
    }

    public string PresetNameInput
    {
        get => _presetNameInput;
        set
        {
            if (SetField(ref _presetNameInput, value ?? string.Empty))
            {
                RaiseAllCommandStates();
            }
        }
    }

    // Busy / Status / Error State
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                OnPropertyChanged(nameof(CanCancelJob));
                RaiseAllCommandStates();
            }
        }
    }

    public bool CanCancelJob => IsBusy;
    public bool CanPrint => !IsBusy && HasActiveDocument && TotalSourcePages > 0 && !HasValidationErrors && _selectedPageIndices.Count > 0 && !string.IsNullOrWhiteSpace(_printerName);
    public bool CanExportPdf => !IsBusy && HasActiveDocument && TotalSourcePages > 0 && !HasValidationErrors && _selectedPageIndices.Count > 0;
    public bool HasBatchItemErrors => BatchItems.Any(b => b.HasRangeError);
    public bool HasValidationErrors => HasCopiesError || HasPageRangeError || HasBleedPtError || HasDuplexGutterError || HasBatchItemErrors;

    public double JobProgress
    {
        get => _jobProgress;
        private set => SetField(ref _jobProgress, Math.Clamp(value, 0.0, 100.0));
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public string? LastErrorMessage
    {
        get => _lastErrorMessage;
        private set => SetField(ref _lastErrorMessage, value);
    }

    public string? LastExportedFilePath
    {
        get => _lastExportedFilePath;
        private set
        {
            if (SetField(ref _lastExportedFilePath, value))
            {
                RaiseAllCommandStates();
            }
        }
    }

    // OS / Theme Ergonomics
    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (SetField(ref _isDarkTheme, value))
            {
                ThemeChangedCallback?.Invoke(value);
            }
        }
    }

    public bool CloseToTray
    {
        get => _closeToTray;
        set => SetField(ref _closeToTray, value);
    }

    public bool StartMinimizedInTray
    {
        get => _startMinimizedInTray;
        set
        {
            if (SetField(ref _startMinimizedInTray, value) &&
                !_suppressStartupSideEffect &&
                _launchAtStartup)
            {
                if (_osIntegration.SetStartupEnabled(true, value, out string? error))
                {
                    StatusMessage = value
                        ? "Startup updated: launches silently in tray."
                        : "Startup updated: opens window on PC start.";
                }
                else
                {
                    LastErrorMessage = error ?? "Could not update startup mode.";
                }
            }
        }
    }

    /// <summary>
    /// Bound to explicit user toggle. Never mutates registry during startup initialization.
    /// </summary>
    public bool LaunchAtStartup
    {
        get => _launchAtStartup;
        set
        {
            if (_launchAtStartup == value)
            {
                return;
            }

            if (_suppressStartupSideEffect)
            {
                SetField(ref _launchAtStartup, value);
                return;
            }

            if (_osIntegration.SetStartupEnabled(value, _startMinimizedInTray, out string? error))
            {
                SetField(ref _launchAtStartup, value);
                StatusMessage = value
                    ? (_startMinimizedInTray ? "Enabled lightweight tray launch at Windows startup." : "Enabled window launch at Windows startup.")
                    : "Disabled launch at Windows startup.";
            }
            else
            {
                LastErrorMessage = error ?? "Could not update Windows startup setting.";
                StatusMessage = $"Startup setting failed: {LastErrorMessage}";
                OnPropertyChanged(nameof(LaunchAtStartup));
            }
        }
    }

    public void RegisterAsPdfOpener()
    {
        if (_osIntegration.RegisterAsPdfOpener(out string? error))
        {
            StatusMessage = "Registered Printem for .pdf ('Open with' & Windows Default Apps).";
        }
        else
        {
            LastErrorMessage = error ?? "Failed registering PDF opener.";
            StatusMessage = $"PDF registration failed: {LastErrorMessage}";
        }
        NotifyPdfOpenerChanged();
    }

    public void UnregisterPdfOpener()
    {
        if (_osIntegration.UnregisterPdfOpener(out string? error))
        {
            StatusMessage = "Unregistered Printem PDF associations.";
        }
        else
        {
            LastErrorMessage = error ?? "Failed unregistering PDF opener.";
            StatusMessage = $"Unregister failed: {LastErrorMessage}";
        }
        NotifyPdfOpenerChanged();
    }

    public void OpenDefaultPdfSettings()
    {
        if (_osIntegration.OpenDefaultPdfSettings(out string? error))
        {
            StatusMessage = "Opened Windows Default Apps for .pdf — choose Printem as default.";
        }
        else
        {
            LastErrorMessage = error ?? "Could not open Windows Default Apps.";
            StatusMessage = $"Settings launch failed: {LastErrorMessage}";
        }
        NotifyPdfOpenerChanged();
    }

    private void NotifyPdfOpenerChanged()
    {
        OnPropertyChanged(nameof(IsPdfOpenerRegistered));
        OnPropertyChanged(nameof(PdfOpenerStatusText));
        RaiseAllCommandStates();
    }

    // Preview Navigation & Ergonomics
    public int CurrentSheetIndex
    {
        get => _currentSheetIndex;
        set
        {
            int clamped = TotalSheets <= 0 ? 0 : Math.Clamp(value, 0, TotalSheets - 1);
            if (SetField(ref _currentSheetIndex, clamped))
            {
                OnPropertyChanged(nameof(CanGoPrevSheet));
                OnPropertyChanged(nameof(CanGoNextSheet));
                OnPropertyChanged(nameof(SheetNavigationText));
                OnPropertyChanged(nameof(SheetCounterText));
                RaiseAllCommandStates();
            }
        }
    }

    public void SetCurrentSheetFromScroll(int sheetIndex)
    {
        int clamped = TotalSheets <= 0 ? 0 : Math.Clamp(sheetIndex, 0, TotalSheets - 1);
        if (_currentSheetIndex != clamped)
        {
            _currentSheetIndex = clamped;
            OnPropertyChanged(nameof(CanGoPrevSheet));
            OnPropertyChanged(nameof(CanGoNextSheet));
            OnPropertyChanged(nameof(SheetNavigationText));
            OnPropertyChanged(nameof(SheetCounterText));
            RaiseAllCommandStates();
        }
    }

    public bool CanGoPrevSheet => TotalSheets > 0 && CurrentSheetIndex > 0;
    public bool CanGoNextSheet => TotalSheets > 0 && CurrentSheetIndex < TotalSheets - 1;

    public string SheetCounterText =>
        TotalSheets <= 0 ? "Sheet 0 / 0" : $"Sheet {CurrentSheetIndex + 1} / {TotalSheets}";

    public string SheetNavigationText
    {
        get
        {
            if (TotalSheets <= 0)
            {
                return HasActiveDocument
                    ? "Preview — Enter a valid page range"
                    : "Preview — No document loaded";
            }

            int perSheet = NormalizePagesPerSheet(_pagesPerSheet);
            int start = CurrentSheetIndex * perSheet;
            int end = Math.Min(_selectedPageIndices.Count, start + perSheet);
            var nums = new List<string>(end - start);
            for (int i = start; i < end; i++)
            {
                nums.Add((_selectedPageIndices[i] + 1).ToString(CultureInfo.InvariantCulture));
            }

            return $"Sheet {CurrentSheetIndex + 1} / {TotalSheets}  (Slides {string.Join(", ", nums)})";
        }
    }

    public double PreviewZoom
    {
        get => _previewZoom;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, MinZoom, MaxZoom) : 0.85;
            if (Math.Abs(_previewZoom - clamped) > 0.001)
            {
                _previewZoom = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ZoomPercent));
                OnPropertyChanged(nameof(PreviewZoomPercentText));
                UpdatePreviewSheetDisplaySizes();
                RaiseAllCommandStates();
            }
        }
    }

    public double ZoomPercent
    {
        get => Math.Round(_previewZoom * 100.0);
        set => PreviewZoom = value / 100.0;
    }

    public string PreviewZoomPercentText => $"{Math.Round(_previewZoom * 100.0):F0}%";

    public bool IsSplitBeforeAfter
    {
        get => _isSplitBeforeAfter;
        set
        {
            if (SetField(ref _isSplitBeforeAfter, value))
            {
                OnPropertyChanged(nameof(IsSplitPreviewEnabled));
                SchedulePreviewUpdate();
            }
        }
    }

    public bool IsSplitPreviewEnabled
    {
        get => IsSplitBeforeAfter;
        set => IsSplitBeforeAfter = value;
    }

    public double SplitRatio
    {
        get => _splitRatio;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.5;
            if (Math.Abs(_splitRatio - clamped) > 0.001)
            {
                _splitRatio = clamped;
                OnPropertyChanged();
                foreach (PreviewSheetItem sheet in PreviewSheets)
                {
                    sheet.SplitRatio = clamped;
                }
            }
        }
    }

    public bool ShowMarginGuides
    {
        get => _showMarginGuides;
        set
        {
            if (SetField(ref _showMarginGuides, value))
            {
                OnPropertyChanged(nameof(ShowMarginOverlay));
                SchedulePreviewUpdate();
            }
        }
    }

    public bool ShowMarginOverlay
    {
        get => ShowMarginGuides;
        set => ShowMarginGuides = value;
    }

    public bool ShowBleedOverlay
    {
        get => _showBleedOverlay;
        set
        {
            if (SetField(ref _showBleedOverlay, value))
            {
                UpdatePreviewSheetDisplaySizes();
            }
        }
    }

    // Printer & Bounds
    public string PrinterName
    {
        get => _printerName;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetField(ref _printerName, normalized))
            {
                OnPropertyChanged(nameof(SelectedPrinter));
                OnPropertyChanged(nameof(CanPrint));
                RaiseAllCommandStates();
                _ = RefreshPaperBoundsAndPreviewAsync();
            }
        }
    }

    public string SelectedPrinter
    {
        get => PrinterName;
        set => PrinterName = value;
    }

    public double BasePageWidthDip => _currentPaperBounds.PageSizeDip.Width;
    public double BasePageHeightDip => _currentPaperBounds.PageSizeDip.Height;

    public PrinterMediaBounds CurrentPaperBounds
    {
        get => _currentPaperBounds;
        private set
        {
            if (SetField(ref _currentPaperBounds, value))
            {
                OnPropertyChanged(nameof(BasePageWidthDip));
                OnPropertyChanged(nameof(BasePageHeightDip));
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
                UpdatePreviewSheetDisplaySizes();
            }
        }
    }

    public string PrinterBoundsSummary => PrinterMetricsText;

    public string PrinterMetricsText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_printerName))
            {
                return $"Paper: {_paperSize} · No printer selected (using safe fallback bounds)";
            }

            Size page = _currentPaperBounds.PageSizeDip;
            Rect area = _currentPaperBounds.ImageableAreaDip;
            double widthMm = page.Width / DipPerInch * 25.4;
            double heightMm = page.Height / DipPerInch * 25.4;
            double leftMm = area.Left / DipPerInch * 25.4;
            double topMm = area.Top / DipPerInch * 25.4;
            double rightMm = Math.Max(0.0, (page.Width - area.Right) / DipPerInch * 25.4);
            double bottomMm = Math.Max(0.0, (page.Height - area.Bottom) / DipPerInch * 25.4);
            string color = _blackAndWhite ? "B&W" : "Colour";
            string duplex = _twoSided
                ? (_duplexEdge == DuplexEdge.ShortEdge ? "2-sided (short)" : "2-sided (long)")
                : "1-sided";

            return $"{widthMm:F0}×{heightMm:F0} mm · {color} · {duplex} · Copies: {_copies}\n" +
                   $"Margins L {leftMm:F1} / T {topMm:F1} / R {rightMm:F1} / B {bottomMm:F1} mm";
        }
    }

    // PrintJobSettings Properties with Inline Validation
    public string PageRangeExpr
    {
        get => _pageRangeExpr;
        set
        {
            string next = value ?? string.Empty;
            if (SetField(ref _pageRangeExpr, next))
            {
                OnPropertyChanged(nameof(PageRangeText));
                OnPropertyChanged(nameof(IsAllPages));
                OnPropertyChanged(nameof(IsCustomPageRange));
                OnPropertyChanged(nameof(IsCustomPages));
                RevalidatePageRangeAndSchedulePreview();
            }
        }
    }

    public string PageRangeText
    {
        get => PageRangeExpr;
        set => PageRangeExpr = value;
    }

    public bool IsAllPages
    {
        get => string.Equals(_pageRangeExpr.Trim(), "all", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value)
            {
                PageRangeExpr = "all";
            }
        }
    }

    public bool IsCustomPageRange
    {
        get => !IsAllPages;
        set
        {
            if (!value)
            {
                PageRangeExpr = "all";
            }
            else if (IsAllPages)
            {
                PageRangeExpr = TotalSourcePages > 0 ? $"1-{TotalSourcePages}" : "1";
            }
        }
    }

    public bool IsCustomPages
    {
        get => IsCustomPageRange;
        set => IsCustomPageRange = value;
    }

    public string? PageRangeError
    {
        get => _pageRangeError;
        private set
        {
            if (SetField(ref _pageRangeError, value))
            {
                OnPropertyChanged(nameof(HasPageRangeError));
                OnPropertyChanged(nameof(HasValidationErrors));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                RaiseAllCommandStates();
            }
        }
    }

    public bool HasPageRangeError => !string.IsNullOrEmpty(_pageRangeError);

    public string PageRangeSummary
    {
        get => _pageRangeSummary;
        private set
        {
            if (SetField(ref _pageRangeSummary, value))
            {
                OnPropertyChanged(nameof(PageRangeValidationMessage));
            }
        }
    }

    public string PageRangeValidationMessage => PageRangeSummary;

    public int Copies
    {
        get => _copies;
        set
        {
            int clamped = Math.Clamp(value, 1, 99);
            string asText = clamped.ToString(CultureInfo.InvariantCulture);
            bool changed = SetField(ref _copies, clamped);
            if (!string.Equals(_copiesText, asText, StringComparison.Ordinal))
            {
                _copiesText = asText;
                OnPropertyChanged(nameof(CopiesText));
            }
            CopiesError = null;
            if (changed)
            {
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
            }
        }
    }

    public string CopiesText
    {
        get => _copiesText;
        set
        {
            string next = value ?? string.Empty;
            if (!SetField(ref _copiesText, next))
            {
                return;
            }

            if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed is >= 1 and <= 99)
            {
                _copies = parsed;
                OnPropertyChanged(nameof(Copies));
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
                CopiesError = null;
            }
            else
            {
                CopiesError = "Enter 1..99";
            }
        }
    }

    public string? CopiesError
    {
        get => _copiesError;
        private set
        {
            if (SetField(ref _copiesError, value))
            {
                OnPropertyChanged(nameof(HasCopiesError));
                OnPropertyChanged(nameof(HasValidationErrors));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                RaiseAllCommandStates();
            }
        }
    }

    public bool HasCopiesError => !string.IsNullOrEmpty(_copiesError);

    public int QualityDpi
    {
        get => _qualityDpi;
        set
        {
            int clamped = Math.Clamp(value, 72, 1200);
            if (SetField(ref _qualityDpi, clamped))
            {
                RefreshPreflightWarnings();
            }
        }
    }

    public bool BlackAndWhite
    {
        get => _blackAndWhite;
        set
        {
            if (SetField(ref _blackAndWhite, value))
            {
                OnPropertyChanged(nameof(IsColorMode));
                OnPropertyChanged(nameof(ForceGrayscale));
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
                SchedulePreviewUpdate();
            }
        }
    }

    public bool IsColorMode
    {
        get => !_blackAndWhite;
        set => BlackAndWhite = !value;
    }

    public bool ForceGrayscale
    {
        get => BlackAndWhite;
        set => BlackAndWhite = value;
    }

    public string PaperSize
    {
        get => _paperSize;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "A4" : value.Trim();
            if (SetField(ref _paperSize, normalized))
            {
                OnPropertyChanged(nameof(PaperSizeName));
                _ = RefreshPaperBoundsAndPreviewAsync();
            }
        }
    }

    public string PaperSizeName
    {
        get => PaperSize;
        set => PaperSize = value;
    }

    public int PagesPerSheet
    {
        get => _pagesPerSheet;
        set
        {
            int normalized = NormalizePagesPerSheet(value);
            if (SetField(ref _pagesPerSheet, normalized))
            {
                OnPropertyChanged(nameof(Is1Up));
                OnPropertyChanged(nameof(Is2Up));
                OnPropertyChanged(nameof(Is4Up));
                OnPropertyChanged(nameof(ActiveDocumentMeta));
                UpdatePageSelectionSummary();
                SchedulePreviewUpdate();
            }
        }
    }

    public bool Is1Up
    {
        get => _pagesPerSheet == 1;
        set { if (value) PagesPerSheet = 1; }
    }

    public bool Is2Up
    {
        get => _pagesPerSheet == 2;
        set { if (value) PagesPerSheet = 2; }
    }

    public bool Is4Up
    {
        get => _pagesPerSheet == 4;
        set { if (value) PagesPerSheet = 4; }
    }

    public ScaleMode ScaleMode
    {
        get => _scaleMode;
        set
        {
            if (SetField(ref _scaleMode, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public bool TwoSided
    {
        get => _twoSided;
        set
        {
            if (SetField(ref _twoSided, value))
            {
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
                SchedulePreviewUpdate();
            }
        }
    }

    public DuplexEdge DuplexEdge
    {
        get => _duplexEdge;
        set
        {
            if (SetField(ref _duplexEdge, value))
            {
                OnPropertyChanged(nameof(PrinterMetricsText));
                OnPropertyChanged(nameof(PrinterBoundsSummary));
            }
        }
    }

    public bool ConvertDarkSlides
    {
        get => _convertDarkSlides;
        set
        {
            if (SetField(ref _convertDarkSlides, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public int WhiteClipThreshold
    {
        get => _whiteClipThreshold;
        set
        {
            int clamped = Math.Clamp(value, 1, 255);
            if (SetField(ref _whiteClipThreshold, clamped))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public double Contrast
    {
        get => _contrast;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.1, 4.0) : 1.5;
            if (Math.Abs(_contrast - clamped) > 0.001)
            {
                _contrast = clamped;
                OnPropertyChanged();
                SchedulePreviewUpdate();
            }
        }
    }

    public double Brightness
    {
        get => _brightness;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, -128.0, 128.0) : 0.0;
            if (Math.Abs(_brightness - clamped) > 0.01)
            {
                _brightness = clamped;
                OnPropertyChanged();
                SchedulePreviewUpdate();
            }
        }
    }

    public bool DrawBorders
    {
        get => _drawBorders;
        set
        {
            if (SetField(ref _drawBorders, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public bool DrawCropMarks
    {
        get => _drawCropMarks;
        set
        {
            if (SetField(ref _drawCropMarks, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public bool DrawBleedMarks
    {
        get => _drawBleedMarks;
        set
        {
            if (SetField(ref _drawBleedMarks, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public bool DrawFoldMarks
    {
        get => _drawFoldMarks;
        set
        {
            if (SetField(ref _drawFoldMarks, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public bool AutoOrientLandscape
    {
        get => _autoOrientLandscape;
        set
        {
            if (SetField(ref _autoOrientLandscape, value))
            {
                SchedulePreviewUpdate();
            }
        }
    }

    public double BleedPt
    {
        get => _bleedPt;
        set
        {
            if (Math.Abs(_bleedPt - value) <= 0.001)
            {
                return;
            }

            _bleedPt = value;
            OnPropertyChanged();

            if (!double.IsFinite(value) || value < 0.0 || value > 36.0)
            {
                BleedPtError = "Bleed must be between 0 and 36 pt.";
            }
            else
            {
                BleedPtError = null;
                UpdatePreviewSheetDisplaySizes();
                SchedulePreviewUpdate();
            }
        }
    }

    public string? BleedPtError
    {
        get => _bleedPtError;
        private set
        {
            if (SetField(ref _bleedPtError, value))
            {
                OnPropertyChanged(nameof(HasBleedPtError));
                OnPropertyChanged(nameof(HasValidationErrors));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                RaiseAllCommandStates();
            }
        }
    }

    public bool HasBleedPtError => !string.IsNullOrEmpty(_bleedPtError);

    public double DuplexGutterDip
    {
        get => _duplexGutterDip;
        set
        {
            if (Math.Abs(_duplexGutterDip - value) <= 0.001)
            {
                return;
            }

            _duplexGutterDip = value;
            OnPropertyChanged();

            if (!double.IsFinite(value) || value < 0.0 || value > 72.0)
            {
                DuplexGutterError = "Duplex gutter must be between 0 and 72 DIP.";
            }
            else
            {
                DuplexGutterError = null;
                SchedulePreviewUpdate();
            }
        }
    }

    public string? DuplexGutterError
    {
        get => _duplexGutterError;
        private set
        {
            if (SetField(ref _duplexGutterError, value))
            {
                OnPropertyChanged(nameof(HasDuplexGutterError));
                OnPropertyChanged(nameof(HasValidationErrors));
                OnPropertyChanged(nameof(CanPrint));
                OnPropertyChanged(nameof(CanExportPdf));
                RaiseAllCommandStates();
            }
        }
    }

    public bool HasDuplexGutterError => !string.IsNullOrEmpty(_duplexGutterError);

    public bool AskPreferencesBeforePrint
    {
        get => _askPreferencesBeforePrint;
        set => SetField(ref _askPreferencesBeforePrint, value);
    }

    // ------------------------------------------------------------------
    // Initialization & Persistence
    // ------------------------------------------------------------------

    public void ApplyAppSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        RecentFiles.Clear();
        foreach (string path in settings.RecentFiles.Take(MaxRecentFiles))
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                RecentFiles.Add(path);
            }
        }

        _isDarkTheme = settings.IsDarkTheme;
        OnPropertyChanged(nameof(IsDarkTheme));

        CloseToTray = settings.CloseToTray;

        _suppressStartupSideEffect = true;
        try
        {
            StartMinimizedInTray = settings.StartMinimizedInTray;
            LaunchAtStartup = _osIntegration.IsStartupEnabled();
        }
        finally
        {
            _suppressStartupSideEffect = false;
        }

        PopulatePrintersSync(settings.LastPrinterName);
        ApplyPrintJobSettings(settings.LastJobSettings, preservePrinter: true);

        _ = LoadPresetsAndBoundsAsync(_lifetimeCts.Token);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            AppSettings settings = await _presetStore.LoadSettingsAsync(ct);
            ApplyAppSettings(settings);
            await LoadPresetsInternalAsync(ct);
            await RefreshPaperBoundsAsync(ct);
            RefreshPreflightWarnings();
        }
        catch (OperationCanceledException)
        {
            // Cancelled during startup
        }
        catch (Exception ex)
        {
            _logger.LogError("MainViewModel", "Failed to initialize application state.", ex);
            LastErrorMessage = ex.Message;
            StatusMessage = $"Initialization warning: {ex.Message}";
        }
    }

    private async Task LoadPresetsAndBoundsAsync(CancellationToken ct)
    {
        try
        {
            await LoadPresetsInternalAsync(ct);
            await RefreshPaperBoundsAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Cancelled during shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning("MainViewModel", "Background preset/bounds initialization warning.", ex);
        }
    }

    private async Task LoadPresetsInternalAsync(CancellationToken ct)
    {
        IReadOnlyList<PrintPreset> presets = await _presetStore.LoadPresetsAsync(ct);
        if (_disposed || ct.IsCancellationRequested ||
            Application.Current?.Dispatcher?.HasShutdownStarted == true)
        {
            return;
        }

        Presets.Clear();
        foreach (PrintPreset preset in presets)
        {
            Presets.Add(preset);
        }
        SelectedPreset = Presets.FirstOrDefault();
    }

    public Task SaveAppSettingsAsync(
        double windowLeft,
        double windowTop,
        double windowWidth,
        double windowHeight,
        bool isMaximized,
        CancellationToken ct = default) =>
        PersistSettingsAsync(windowLeft, windowTop, windowWidth, windowHeight, isMaximized, ct);

    public async Task PersistSettingsAsync(
        double? windowLeft = null,
        double? windowTop = null,
        double? windowWidth = null,
        double? windowHeight = null,
        bool? isMaximized = null,
        CancellationToken ct = default)
    {
        try
        {
            // Snapshot UI-bound state before any await so continuations never need the UI thread.
            bool isDarkTheme = IsDarkTheme;
            bool closeToTray = CloseToTray;
            bool launchAtStartup = LaunchAtStartup;
            bool startMinimizedInTray = StartMinimizedInTray;
            List<string> recentFiles = RecentFiles.Take(MaxRecentFiles).ToList();
            string printerName = PrinterName;
            PrintJobSettings jobSettings = BuildPrintJobSettings();

            AppSettings existing = await _presetStore.LoadSettingsAsync(ct).ConfigureAwait(false);
            var updated = existing with
            {
                IsDarkTheme = isDarkTheme,
                CloseToTray = closeToTray,
                LaunchAtStartup = launchAtStartup,
                StartMinimizedInTray = startMinimizedInTray,
                WindowLeft = windowLeft ?? existing.WindowLeft,
                WindowTop = windowTop ?? existing.WindowTop,
                WindowWidth = windowWidth ?? existing.WindowWidth,
                WindowHeight = windowHeight ?? existing.WindowHeight,
                IsMaximized = isMaximized ?? existing.IsMaximized,
                RecentFiles = recentFiles,
                LastPrinterName = string.IsNullOrWhiteSpace(printerName) ? existing.LastPrinterName : printerName,
                LastJobSettings = jobSettings
            };

            await _presetStore.SaveSettingsAsync(updated, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignored on shutdown cancellation
        }
        catch (Exception ex)
        {
            _logger.LogWarning("MainViewModel", "Failed to persist application settings.", ex);
        }
    }

    public Task PersistSettingsAsync(CancellationToken ct) =>
        PersistSettingsAsync(null, null, null, null, null, ct);

    public PrintJobSettings BuildPrintJobSettings()
    {
        return new PrintJobSettings
        {
            PrinterName = _printerName,
            PageRangeExpr = string.IsNullOrWhiteSpace(_pageRangeExpr) ? "all" : _pageRangeExpr.Trim(),
            Copies = _copies,
            BlackAndWhite = _blackAndWhite,
            TwoSided = _twoSided,
            DuplexEdge = _duplexEdge,
            QualityDpi = _qualityDpi,
            AskPreferencesBeforePrint = _askPreferencesBeforePrint,
            Imposition = new ImpositionSettings
            {
                PaperSizeName = _paperSize,
                PagesPerSheet = _pagesPerSheet,
                ScaleMode = _scaleMode,
                DrawBorders = _drawBorders,
                DrawCropMarks = _drawCropMarks,
                DrawBleedMarks = _drawBleedMarks,
                DrawFoldMarks = _drawFoldMarks,
                BleedPt = Math.Clamp(_bleedPt, 0.0, 36.0),
                DuplexGutterDip = Math.Clamp(_duplexGutterDip, 0.0, 72.0),
                AutoOrientLandscape = _autoOrientLandscape
            },
            Raster = new RasterSettings
            {
                ConvertDarkSlides = _convertDarkSlides,
                ForceGrayscale = _blackAndWhite,
                WhiteClipThreshold = _whiteClipThreshold,
                Contrast = _contrast,
                Brightness = _brightness
            }
        };
    }

    public void ApplyPrintJobSettings(PrintJobSettings settings, bool preservePrinter = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!preservePrinter && !string.IsNullOrWhiteSpace(settings.PrinterName))
        {
            _printerName = settings.PrinterName;
            OnPropertyChanged(nameof(PrinterName));
            OnPropertyChanged(nameof(SelectedPrinter));
        }

        _pageRangeExpr = string.IsNullOrWhiteSpace(settings.PageRangeExpr) ? "all" : settings.PageRangeExpr;
        OnPropertyChanged(nameof(PageRangeExpr));
        OnPropertyChanged(nameof(PageRangeText));
        OnPropertyChanged(nameof(IsAllPages));
        OnPropertyChanged(nameof(IsCustomPageRange));
        OnPropertyChanged(nameof(IsCustomPages));

        _copies = Math.Clamp(settings.Copies, 1, 99);
        _copiesText = _copies.ToString(CultureInfo.InvariantCulture);
        _copiesError = null;
        OnPropertyChanged(nameof(Copies));
        OnPropertyChanged(nameof(CopiesText));
        OnPropertyChanged(nameof(CopiesError));
        OnPropertyChanged(nameof(HasCopiesError));

        _qualityDpi = Math.Clamp(settings.QualityDpi, 72, 1200);
        OnPropertyChanged(nameof(QualityDpi));

        _blackAndWhite = settings.BlackAndWhite || settings.Raster.ForceGrayscale;
        OnPropertyChanged(nameof(BlackAndWhite));
        OnPropertyChanged(nameof(IsColorMode));
        OnPropertyChanged(nameof(ForceGrayscale));

        _twoSided = settings.TwoSided;
        _duplexEdge = settings.DuplexEdge;
        _askPreferencesBeforePrint = settings.AskPreferencesBeforePrint;
        OnPropertyChanged(nameof(TwoSided));
        OnPropertyChanged(nameof(DuplexEdge));
        OnPropertyChanged(nameof(AskPreferencesBeforePrint));

        _paperSize = string.IsNullOrWhiteSpace(settings.Imposition.PaperSizeName) ? "A4" : settings.Imposition.PaperSizeName;
        _pagesPerSheet = NormalizePagesPerSheet(settings.Imposition.PagesPerSheet);
        _scaleMode = settings.Imposition.ScaleMode;
        _drawBorders = settings.Imposition.DrawBorders;
        _drawCropMarks = settings.Imposition.DrawCropMarks;
        _drawBleedMarks = settings.Imposition.DrawBleedMarks;
        _drawFoldMarks = settings.Imposition.DrawFoldMarks;
        _autoOrientLandscape = settings.Imposition.AutoOrientLandscape;
        _bleedPt = Math.Clamp(settings.Imposition.BleedPt, 0.0, 36.0);
        _bleedPtError = null;
        _duplexGutterDip = Math.Clamp(settings.Imposition.DuplexGutterDip, 0.0, 72.0);
        _duplexGutterError = null;

        OnPropertyChanged(nameof(PaperSize));
        OnPropertyChanged(nameof(PaperSizeName));
        OnPropertyChanged(nameof(PagesPerSheet));
        OnPropertyChanged(nameof(Is1Up));
        OnPropertyChanged(nameof(Is2Up));
        OnPropertyChanged(nameof(Is4Up));
        OnPropertyChanged(nameof(ScaleMode));
        OnPropertyChanged(nameof(DrawBorders));
        OnPropertyChanged(nameof(DrawCropMarks));
        OnPropertyChanged(nameof(DrawBleedMarks));
        OnPropertyChanged(nameof(DrawFoldMarks));
        OnPropertyChanged(nameof(AutoOrientLandscape));
        OnPropertyChanged(nameof(BleedPt));
        OnPropertyChanged(nameof(BleedPtError));
        OnPropertyChanged(nameof(HasBleedPtError));
        OnPropertyChanged(nameof(DuplexGutterDip));
        OnPropertyChanged(nameof(DuplexGutterError));
        OnPropertyChanged(nameof(HasDuplexGutterError));

        _convertDarkSlides = settings.Raster.ConvertDarkSlides;
        _whiteClipThreshold = Math.Clamp(settings.Raster.WhiteClipThreshold, 1, 255);
        _contrast = Math.Clamp(settings.Raster.Contrast, 0.1, 4.0);
        _brightness = Math.Clamp(settings.Raster.Brightness, -128.0, 128.0);

        OnPropertyChanged(nameof(ConvertDarkSlides));
        OnPropertyChanged(nameof(WhiteClipThreshold));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(Brightness));

        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(PrinterMetricsText));
        OnPropertyChanged(nameof(PrinterBoundsSummary));

        RevalidatePageRangeAndSchedulePreview();
        _ = RefreshPaperBoundsAndPreviewAsync();
    }

    // ------------------------------------------------------------------
    // File Opening & BatchDocumentSource Management
    // ------------------------------------------------------------------

    public bool CanOpenFile(string filePath) => _sourceRegistry.CanOpen(filePath);

    public Task OpenFilesAsync(IEnumerable<string> filePaths) =>
        OpenFilesAsync(filePaths, appendToBatch: false, CancellationToken.None);

    public Task EnqueueFilesAsync(IEnumerable<string> filePaths) =>
        OpenFilesAsync(filePaths, appendToBatch: true, CancellationToken.None);

    public async Task OpenFilesAsync(
        IEnumerable<string> filePaths,
        bool appendToBatch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        if (IsBusy)
        {
            return;
        }

        List<string> paths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p.Trim('"')))
            .ToList();

        if (paths.Count == 0)
        {
            return;
        }

        CancelPreviewRender();

        if (!appendToBatch)
        {
            await ResetBatchSourceAsync();
        }

        int addedCount = 0;
        var errors = new List<string>();
        var addedSources = new List<(string Id, IDocumentSource Source)>();

        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();

            if (!File.Exists(path))
            {
                string msg = $"File not found: {path}";
                _logger.LogWarning("OpenFiles", msg);
                errors.Add(msg);
                continue;
            }

            try
            {
                IDocumentSource source = await _sourceRegistry.OpenAsync(path, ct);
                if (source.PageCount <= 0)
                {
                    await source.DisposeAsync();
                    errors.Add($"'{Path.GetFileName(path)}' contains 0 pages.");
                    continue;
                }

                BatchSourceItem added = _activeBatch.AddItem(source);
                addedSources.Add((added.Id, source));
                AddRecentFile(path);
                addedCount++;
                _logger.LogInfo("OpenFiles", $"Loaded '{path}' ({source.PageCount} page(s), {source.Kind}).");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError("OpenFiles", $"Failed to open '{path}'.", ex);
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        SyncBatchItemsFromSource();
        InvalidatePreviewCache();

        if (addedCount > 0)
        {
            _currentSheetIndex = 0;
            LastErrorMessage = errors.Count > 0 ? string.Join(" | ", errors) : null;
            StatusMessage = errors.Count == 0
                ? $"Loaded {addedCount} file(s) · {TotalSourcePages} total page(s)."
                : $"Loaded {addedCount} file(s) with {errors.Count} warning(s): {errors[0]}";
            _ = PersistSettingsAsync(ct);
            _ = LoadThumbnailsAsync(addedSources, ct);
        }
        else if (errors.Count > 0)
        {
            LastErrorMessage = string.Join(" | ", errors);
            StatusMessage = errors[0];
        }

        RevalidatePageRangeAndSchedulePreview();
    }

    private async Task LoadThumbnailsAsync(IReadOnlyList<(string Id, IDocumentSource Source)> sources, CancellationToken ct)
    {
        foreach (var (id, source) in sources)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                BitmapSource thumb = await source.RenderPageAsync(0, ThumbnailRenderDpi, ct);
                if (!thumb.IsFrozen && thumb.CanFreeze)
                {
                    thumb.Freeze();
                }

                BatchItemViewModel? vm = BatchItems.FirstOrDefault(b => b.Id == id);
                if (vm is not null)
                {
                    vm.Thumbnail = thumb;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Thumbnails", $"Failed to render thumbnail for '{source.DisplayName}'.", ex);
            }
        }
    }

    public bool CanMoveBatchItemUp(BatchItemViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return false;
        }

        int idx = BatchItems.IndexOf(item);
        return idx > 0;
    }

    public bool CanMoveBatchItemDown(BatchItemViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return false;
        }

        int idx = BatchItems.IndexOf(item);
        return idx >= 0 && idx < BatchItems.Count - 1;
    }

    public void MoveBatchItemUp(BatchItemViewModel? item)
    {
        if (!CanMoveBatchItemUp(item) || item is null)
        {
            return;
        }

        int idx = BatchItems.IndexOf(item);
        if (idx > 0 && _activeBatch.MoveItem(idx, idx - 1))
        {
            SyncBatchItemsFromSource(preserveSelectedId: item.Id);
            InvalidatePreviewCache();
            RevalidatePageRangeAndSchedulePreview();
        }
    }

    public void MoveBatchItemDown(BatchItemViewModel? item)
    {
        if (!CanMoveBatchItemDown(item) || item is null)
        {
            return;
        }

        int idx = BatchItems.IndexOf(item);
        if (idx >= 0 && idx < BatchItems.Count - 1 && _activeBatch.MoveItem(idx, idx + 1))
        {
            SyncBatchItemsFromSource(preserveSelectedId: item.Id);
            InvalidatePreviewCache();
            RevalidatePageRangeAndSchedulePreview();
        }
    }

    public async Task RemoveBatchItemAsync(BatchItemViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return;
        }

        CancelPreviewRender();
        bool removed = await _activeBatch.RemoveItemAsync(item.Id);
        if (removed)
        {
            SyncBatchItemsFromSource();
            InvalidatePreviewCache();
            StatusMessage = BatchItems.Count == 0
                ? "Closed all documents."
                : $"Removed '{item.DisplayName}'.";
            RevalidatePageRangeAndSchedulePreview();
        }
    }

    public void SetBatchItemRangeOverride(BatchItemViewModel item, string? customRangeExpr)
    {
        ArgumentNullException.ThrowIfNull(item);

        PageRangeParseResult parsed = _activeBatch.SetItemRange(item.Id, customRangeExpr);
        item.RangeError = parsed.Error;
        item.SelectedPageCount = parsed.Error is null ? parsed.ZeroBasedIndices.Count : 0;

        InvalidatePreviewCache();
        NotifyBatchStateChanged();
        RevalidatePageRangeAndSchedulePreview();
    }

    public void CloseDocument()
    {
        if (IsBusy)
        {
            return;
        }

        CancelPreviewRender();
        _previewDebounceCts?.Cancel();

        BatchDocumentSource oldBatch = _activeBatch;
        _activeBatch = new BatchDocumentSource(logger: _logger);
        _ = DisposeSourceSafelyAsync(oldBatch);

        BatchItems.Clear();
        SelectedBatchItem = null;
        InvalidatePreviewCache();
        _selectedPageIndices = Array.Empty<int>();
        _currentSheetIndex = 0;
        _lastPreviewStructureKey = string.Empty;
        PreviewSheets.Clear();
        PreflightWarnings.Clear();
        PageRangeError = null;
        PageRangeSummary = "Open a document to select pages";
        StatusMessage = "Closed document.";

        NotifyBatchStateChanged();
    }

    private async Task ResetBatchSourceAsync()
    {
        BatchDocumentSource oldBatch = _activeBatch;
        _activeBatch = new BatchDocumentSource(logger: _logger);
        await oldBatch.DisposeAsync();
    }

    private async Task DisposeSourceSafelyAsync(IAsyncDisposable source)
    {
        try
        {
            await source.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("BatchSource", "Error disposing previous batch document source.", ex);
        }
    }

    private void SyncBatchItemsFromSource(string? preserveSelectedId = null)
    {
        string? targetSelectionId = preserveSelectedId ?? SelectedBatchItem?.Id;
        var existingThumbnails = BatchItems
            .Where(b => b.Thumbnail is not null)
            .ToDictionary(b => b.Id, b => b.Thumbnail);

        BatchItems.Clear();
        foreach (BatchSourceItem item in _activeBatch.Items)
        {
            var vm = new BatchItemViewModel(
                item.ToEntry(),
                item.SelectedPageIndices.Count,
                item.RangeError,
                SetBatchItemRangeOverride);
            if (existingThumbnails.TryGetValue(item.Id, out BitmapSource? thumb))
            {
                vm.Thumbnail = thumb;
            }
            BatchItems.Add(vm);
        }

        SelectedBatchItem = targetSelectionId is not null
            ? BatchItems.FirstOrDefault(b => b.Id == targetSelectionId) ?? BatchItems.FirstOrDefault()
            : BatchItems.FirstOrDefault();

        NotifyBatchStateChanged();
    }

    private void NotifyBatchStateChanged()
    {
        OnPropertyChanged(nameof(ActiveBatch));
        OnPropertyChanged(nameof(TotalSourcePages));
        OnPropertyChanged(nameof(TotalPagesText));
        OnPropertyChanged(nameof(HasActiveDocument));
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ActiveDocumentTitle));
        OnPropertyChanged(nameof(ActiveDocumentPath));
        OnPropertyChanged(nameof(ActiveDocumentMeta));
        OnPropertyChanged(nameof(SuggestedExportFileName));
        OnPropertyChanged(nameof(SelectedPageIndices));
        OnPropertyChanged(nameof(SelectedPageCount));
        OnPropertyChanged(nameof(SelectedPagesText));
        OnPropertyChanged(nameof(TotalSheets));
        OnPropertyChanged(nameof(HasBatchItemErrors));
        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(CanPrint));
        OnPropertyChanged(nameof(CanExportPdf));
        OnPropertyChanged(nameof(SheetNavigationText));
        OnPropertyChanged(nameof(SheetCounterText));
        OnPropertyChanged(nameof(HasPreflightWarnings));
        RaiseAllCommandStates();
    }

    private void AddRecentFile(string fullPath)
    {
        for (int i = RecentFiles.Count - 1; i >= 0; i--)
        {
            if (string.Equals(RecentFiles[i], fullPath, StringComparison.OrdinalIgnoreCase))
            {
                RecentFiles.RemoveAt(i);
            }
        }

        RecentFiles.Insert(0, fullPath);
        while (RecentFiles.Count > MaxRecentFiles)
        {
            RecentFiles.RemoveAt(RecentFiles.Count - 1);
        }
    }

    // ------------------------------------------------------------------
    // Named Presets Workflow
    // ------------------------------------------------------------------

    public async Task<bool> SavePreset(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            StatusMessage = "Preset name cannot be empty.";
            return false;
        }

        var preset = new PrintPreset(
            Id: Guid.NewGuid().ToString("N"),
            Name: trimmed,
            UpdatedAt: DateTimeOffset.UtcNow,
            Settings: BuildPrintJobSettings());

        Presets.Add(preset);
        SelectedPreset = preset;

        if (await TryPersistPresetsAsync())
        {
            StatusMessage = $"Saved preset '{trimmed}'.";
            _logger.LogInfo("Presets", $"Saved preset '{trimmed}'.");
            return true;
        }

        return false;
    }

    public void ApplyPreset(PrintPreset? preset)
    {
        if (preset is null)
        {
            return;
        }

        SelectedPreset = preset;
        PresetNameInput = preset.Name;
        ApplyPrintJobSettings(preset.Settings, preservePrinter: string.IsNullOrWhiteSpace(preset.Settings.PrinterName));
        StatusMessage = $"Applied preset '{preset.Name}'.";
        _logger.LogInfo("Presets", $"Applied preset '{preset.Name}'.");
    }

    public async Task<bool> RenamePreset(PrintPreset? preset, string newName)
    {
        if (preset is null)
        {
            return false;
        }

        string trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            StatusMessage = "Preset name cannot be empty.";
            return false;
        }

        int idx = Presets.IndexOf(preset);
        if (idx < 0)
        {
            return false;
        }

        PrintPreset renamed = preset with { Name = trimmed, UpdatedAt = DateTimeOffset.UtcNow };
        Presets[idx] = renamed;
        if (SelectedPreset == preset)
        {
            SelectedPreset = renamed;
        }

        if (await TryPersistPresetsAsync())
        {
            StatusMessage = $"Renamed preset to '{trimmed}'.";
            return true;
        }

        return false;
    }

    public async Task<bool> OverwritePreset(PrintPreset? preset)
    {
        if (preset is null)
        {
            return false;
        }

        int idx = Presets.IndexOf(preset);
        if (idx < 0)
        {
            return false;
        }

        PrintPreset updated = preset with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Settings = BuildPrintJobSettings()
        };

        Presets[idx] = updated;
        SelectedPreset = updated;

        if (await TryPersistPresetsAsync())
        {
            StatusMessage = $"Updated preset '{updated.Name}'.";
            _logger.LogInfo("Presets", $"Overwrote preset '{updated.Name}'.");
            return true;
        }

        return false;
    }

    public async Task<bool> DeletePreset(PrintPreset? preset)
    {
        if (preset is null)
        {
            return false;
        }

        if (!Presets.Remove(preset))
        {
            return false;
        }

        if (SelectedPreset == preset)
        {
            SelectedPreset = Presets.FirstOrDefault();
        }

        if (await TryPersistPresetsAsync())
        {
            StatusMessage = $"Deleted preset '{preset.Name}'.";
            _logger.LogInfo("Presets", $"Deleted preset '{preset.Name}'.");
            return true;
        }

        return false;
    }

    public void ResetToDefaults()
    {
        SelectedPreset = null;
        ApplyPrintJobSettings(PrintJobSettings.CreateNeutralDefaults(), preservePrinter: true);
        StatusMessage = "Reset print settings to neutral defaults.";
        _logger.LogInfo("Presets", "Reset print settings to neutral defaults.");
    }

    private async Task<bool> TryPersistPresetsAsync()
    {
        try
        {
            await _presetStore.SavePresetsAsync(Presets.ToList());
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError("Presets", "Failed to save presets to disk.", ex);
            LastErrorMessage = ex.Message;
            StatusMessage = $"Could not save presets: {ex.Message}";
            return false;
        }
    }

    private void OnPresetsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasNoPresets));
    }

    private void OnPreflightCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPreflightWarnings));
        OnPropertyChanged(nameof(PreflightHeader));
    }

    // ------------------------------------------------------------------
    // Printers, Driver Preferences & Paper Bounds
    // ------------------------------------------------------------------

    public bool ShowDriverPreferences(IntPtr ownerHwnd)
    {
        if (string.IsNullOrWhiteSpace(_printerName))
        {
            StatusMessage = "Select a target printer before opening driver preferences.";
            return false;
        }

        PrintJobSettings current = BuildPrintJobSettings();
        if (_spoolerService.ShowDriverPreferences(ownerHwnd, _printerName, current, out PrintJobSettings updated, out string? error))
        {
            ApplyPrintJobSettings(updated, preservePrinter: true);
            StatusMessage = $"Updated driver preferences for {_printerName}.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            LastErrorMessage = error;
            StatusMessage = $"Driver preferences error: {error}";
        }

        return false;
    }

    private void PopulatePrintersSync(string? preferredPrinter)
    {
        IReadOnlyList<string> list = _spoolerService.GetPrinters();
        Printers.Clear();
        foreach (string name in list)
        {
            Printers.Add(name);
        }

        if (!string.IsNullOrWhiteSpace(preferredPrinter) &&
            Printers.Any(p => string.Equals(p, preferredPrinter, StringComparison.OrdinalIgnoreCase)))
        {
            _printerName = Printers.First(p => string.Equals(p, preferredPrinter, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            string defaultName = _spoolerService.GetDefaultPrinterName();
            _printerName = !string.IsNullOrWhiteSpace(defaultName)
                ? defaultName
                : Printers.FirstOrDefault() ?? string.Empty;
        }

        OnPropertyChanged(nameof(PrinterName));
        OnPropertyChanged(nameof(SelectedPrinter));
        OnPropertyChanged(nameof(CanPrint));
    }

    public async Task RefreshPrintersAsync(CancellationToken ct = default)
    {
        IReadOnlyList<string> list = await Task.Run(() => _spoolerService.GetPrinters(), ct);
        string current = _printerName;

        Printers.Clear();
        foreach (string name in list)
        {
            Printers.Add(name);
        }

        if (!string.IsNullOrWhiteSpace(current) &&
            Printers.Any(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase)))
        {
            _printerName = Printers.First(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            string defaultName = await Task.Run(() => _spoolerService.GetDefaultPrinterName(), ct);
            _printerName = !string.IsNullOrWhiteSpace(defaultName)
                ? defaultName
                : Printers.FirstOrDefault() ?? string.Empty;
        }

        OnPropertyChanged(nameof(PrinterName));
        OnPropertyChanged(nameof(SelectedPrinter));
        OnPropertyChanged(nameof(CanPrint));
        await RefreshPaperBoundsAsync(ct);
        RaiseAllCommandStates();
    }

    private async Task RefreshPaperBoundsAndPreviewAsync()
    {
        await RefreshPaperBoundsAsync(CancellationToken.None);
        SchedulePreviewUpdate();
    }

    private async Task RefreshPaperBoundsAsync(CancellationToken ct)
    {
        try
        {
            PrinterMediaBounds bounds = await _spoolerService.GetPaperBoundsAsync(
                _printerName, BuildPrintJobSettings(), ct);
            CurrentPaperBounds = bounds;
            RefreshPreflightWarnings();
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spooler", "Failed querying paper bounds; using fallback dimensions.", ex);
            CurrentPaperBounds = CreateDefaultPaperBounds(_printerName, _paperSize);
        }
    }

    // ------------------------------------------------------------------
    // Page Selection & Preview Orchestration
    // ------------------------------------------------------------------

    private void RevalidatePageRangeAndSchedulePreview()
    {
        if (!HasActiveDocument)
        {
            _selectedPageIndices = Array.Empty<int>();
            PageRangeError = null;
            PageRangeSummary = "Open a document to select pages";
            CurrentSheetIndex = 0;
            NotifyPageSelectionChanged();
            SchedulePreviewUpdate();
            return;
        }

        if (TotalSourcePages <= 0)
        {
            _selectedPageIndices = Array.Empty<int>();
            PageRangeError = HasBatchItemErrors ? "Fix batch item page range override." : "Document has no selected pages.";
            PageRangeSummary = PageRangeError;
            CurrentSheetIndex = 0;
            NotifyPageSelectionChanged();
            SchedulePreviewUpdate();
            return;
        }

        PageRangeParseResult parsed = PageRangeParser.Parse(_pageRangeExpr, TotalSourcePages);
        if (parsed.Error is not null)
        {
            _selectedPageIndices = Array.Empty<int>();
            PageRangeError = parsed.Error;
            PageRangeSummary = parsed.Error;
            CurrentSheetIndex = 0;
            NotifyPageSelectionChanged();
            SchedulePreviewUpdate();
            return;
        }

        _selectedPageIndices = parsed.ZeroBasedIndices;
        PageRangeError = null;
        UpdatePageSelectionSummary();
        NotifyPageSelectionChanged();
        SchedulePreviewUpdate();
    }

    private void UpdatePageSelectionSummary()
    {
        if (!HasActiveDocument || HasPageRangeError)
        {
            return;
        }

        int sheets = TotalSheets;
        PageRangeSummary =
            $"{_selectedPageIndices.Count} of {TotalSourcePages} pages · {sheets} sheet{(sheets == 1 ? string.Empty : "s")}";

        if (CurrentSheetIndex >= sheets)
        {
            CurrentSheetIndex = Math.Max(0, sheets - 1);
        }
        else
        {
            OnPropertyChanged(nameof(TotalSheets));
            OnPropertyChanged(nameof(ActiveDocumentMeta));
            OnPropertyChanged(nameof(SheetNavigationText));
            OnPropertyChanged(nameof(SheetCounterText));
            OnPropertyChanged(nameof(CanGoPrevSheet));
            OnPropertyChanged(nameof(CanGoNextSheet));
        }
    }

    private void NotifyPageSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedPageIndices));
        OnPropertyChanged(nameof(SelectedPageCount));
        OnPropertyChanged(nameof(SelectedPagesText));
        OnPropertyChanged(nameof(TotalSheets));
        OnPropertyChanged(nameof(ActiveDocumentMeta));
        OnPropertyChanged(nameof(SheetNavigationText));
        OnPropertyChanged(nameof(SheetCounterText));
        OnPropertyChanged(nameof(CanGoPrevSheet));
        OnPropertyChanged(nameof(CanGoNextSheet));
        OnPropertyChanged(nameof(CanPrint));
        OnPropertyChanged(nameof(CanExportPdf));
        RaiseAllCommandStates();
    }

    public void GoToSheet(int sheetIndex)
    {
        if (TotalSheets <= 0)
        {
            return;
        }

        CurrentSheetIndex = Math.Clamp(sheetIndex, 0, TotalSheets - 1);
    }

    public void SetVisibleSheetRange(int firstVisibleIndex, int lastVisibleIndex)
    {
        if (TotalSheets <= 0)
        {
            _firstVisibleSheetIndex = 0;
            _lastVisibleSheetIndex = 0;
            return;
        }

        _firstVisibleSheetIndex = Math.Clamp(firstVisibleIndex, 0, TotalSheets - 1);
        _lastVisibleSheetIndex = Math.Clamp(Math.Max(firstVisibleIndex, lastVisibleIndex), 0, TotalSheets - 1);
    }

    public void SchedulePreviewUpdate()
    {
        _previewDebounceCts?.Cancel();
        _previewDebounceCts?.Dispose();
        var debounceCts = new CancellationTokenSource();
        _previewDebounceCts = debounceCts;

        _ = DebounceAndRenderPreviewAsync(debounceCts.Token);
    }

    private async Task DebounceAndRenderPreviewAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(35, ct);
            if (!ct.IsCancellationRequested)
            {
                await RenderPreviewAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer setting change
        }
    }

    public async Task RenderPreviewAsync()
    {
        CancelPreviewRender();

        if (!HasActiveDocument || _selectedPageIndices.Count == 0)
        {
            PreviewSheets.Clear();
            _lastPreviewStructureKey = string.Empty;
            RefreshPreflightWarnings();
            return;
        }

        var cts = new CancellationTokenSource();
        _previewRenderCts = cts;
        CancellationToken ct = cts.Token;

        PrintJobSettings settings = BuildPrintJobSettings();
        PrinterMediaBounds bounds = _currentPaperBounds;
        IReadOnlyList<int> pages = _selectedPageIndices.ToArray();
        int perSheet = NormalizePagesPerSheet(settings.Imposition.PagesPerSheet);
        int totalSheets = (pages.Count + perSheet - 1) / perSheet;

        double dispW = Math.Round(bounds.PageSizeDip.Width * _previewZoom);
        double dispH = Math.Round(bounds.PageSizeDip.Height * _previewZoom);
        Thickness marginThickness = ComputeMarginOverlayThickness(bounds, dispW, dispH);
        Thickness bleedThickness = ComputeBleedOverlayThickness(bounds, dispW, dispH, settings.Imposition.BleedPt);

        string structureKey =
            $"{_batchRevision}|{perSheet}|{bounds.PageSizeDip.Width:F0}x{bounds.PageSizeDip.Height:F0}|{string.Join(',', pages)}";

        if (!string.Equals(_lastPreviewStructureKey, structureKey, StringComparison.Ordinal) ||
            PreviewSheets.Count != totalSheets)
        {
            _lastPreviewStructureKey = structureKey;
            PreviewSheets.Clear();

            for (int s = 0; s < totalSheets; s++)
            {
                int start = s * perSheet;
                int end = Math.Min(pages.Count, start + perSheet);
                var slideNums = new List<string>(end - start);
                for (int i = start; i < end; i++)
                {
                    slideNums.Add((pages[i] + 1).ToString(CultureInfo.InvariantCulture));
                }

                bool isBackSide = settings.TwoSided && (s % 2 == 1);
                PreviewSheets.Add(new PreviewSheetItem(
                    sheetIndex: s,
                    caption: $"Sheet {s + 1} / {totalSheets}  ·  Slides {string.Join(", ", slideNums)}",
                    placeholderText: $"Rendering sheet {s + 1}...",
                    displayWidth: dispW,
                    displayHeight: dispH,
                    splitRatio: _splitRatio,
                    marginGuideThickness: marginThickness,
                    bleedGuideThickness: bleedThickness,
                    isBackSide: isBackSide));
            }
        }
        else
        {
            for (int s = 0; s < PreviewSheets.Count; s++)
            {
                PreviewSheets[s].UpdateLayoutGeometry(
                    dispW, dispH, _splitRatio, marginThickness, bleedThickness, settings.TwoSided && (s % 2 == 1));
            }
        }

        RefreshPreflightWarnings();

        List<int> renderOrder = BuildViewportPriorityOrder(totalSheets);
        byte[]? lut = settings.Raster.ConvertDarkSlides
            ? _rasterPipeline.BuildLut(settings.Raster)
            : null;
        bool includeBefore = _isSplitBeforeAfter;
        bool showGuides = _showMarginGuides;
        int batchRevision = _batchRevision;
        BatchDocumentSource batch = _activeBatch;

        const double previewScale = 1.15;
        int pxW = Math.Max(100, (int)Math.Round(bounds.PageSizeDip.Width * previewScale));
        int pxH = Math.Max(100, (int)Math.Round(bounds.PageSizeDip.Height * previewScale));

        try
        {
            foreach (int sheetIdx in renderOrder)
            {
                ct.ThrowIfCancellationRequested();

                int start = sheetIdx * perSheet;
                int end = Math.Min(pages.Count, start + perSheet);
                var rawSlides = new List<BitmapSource>(end - start);
                var processedSlides = new List<BitmapSource>(end - start);

                for (int i = start; i < end; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int pageIdx = pages[i];
                    BitmapSource raw = await GetCachedPreviewPageAsync(batch, batchRevision, pageIdx, ct);
                    rawSlides.Add(raw);
                    processedSlides.Add(await Task.Run(() => _rasterPipeline.Process(raw, settings.Raster, lut), ct));
                }

                ct.ThrowIfCancellationRequested();
                bool isBackSide = settings.TwoSided && (sheetIdx % 2 == 1);

                BitmapSource afterSheet = await RenderSheetVisualAsync(
                    processedSlides,
                    bounds.PageSizeDip,
                    bounds.ImageableAreaDip,
                    settings.Imposition,
                    isBackSide,
                    showGuides,
                    pxW,
                    pxH,
                    previewScale,
                    ct);

                BitmapSource? beforeSheet = null;
                if (includeBefore)
                {
                    beforeSheet = await RenderSheetVisualAsync(
                        rawSlides,
                        bounds.PageSizeDip,
                        bounds.ImageableAreaDip,
                        settings.Imposition,
                        isBackSide,
                        showGuides,
                        pxW,
                        pxH,
                        previewScale,
                        ct);
                }

                if (sheetIdx < PreviewSheets.Count && !ct.IsCancellationRequested)
                {
                    PreviewSheets[sheetIdx].Image = afterSheet;
                    PreviewSheets[sheetIdx].BeforeImage = beforeSheet;
                }

                if (Application.Current?.Dispatcher is not null)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }

            RefreshPreflightWarnings();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer preview request
        }
        catch (Exception ex)
        {
            _logger.LogError("Preview", "Preview rendering failed.", ex);
            LastErrorMessage = ex.Message;
            StatusMessage = $"Preview warning: {ex.Message}";
        }
    }

    private List<int> BuildViewportPriorityOrder(int totalSheets)
    {
        var added = new HashSet<int>();
        var order = new List<int>(totalSheets);

        int focus = Math.Clamp(_currentSheetIndex, 0, Math.Max(0, totalSheets - 1));
        int visStart = Math.Clamp(Math.Min(focus, _firstVisibleSheetIndex), 0, Math.Max(0, totalSheets - 1));
        int visEnd = Math.Clamp(Math.Max(focus, _lastVisibleSheetIndex), 0, Math.Max(0, totalSheets - 1));

        void TryAdd(int idx)
        {
            if (idx >= 0 && idx < totalSheets && added.Add(idx))
            {
                order.Add(idx);
            }
        }

        TryAdd(focus);
        for (int offset = 1; visStart <= focus - offset || focus + offset <= visEnd; offset++)
        {
            if (focus + offset <= visEnd) TryAdd(focus + offset);
            if (focus - offset >= visStart) TryAdd(focus - offset);
        }

        for (int offset = 1; order.Count < totalSheets; offset++)
        {
            TryAdd(visEnd + offset);
            TryAdd(visStart - offset);
        }

        return order;
    }

    /// <summary>
    /// Releases cached raster preview bitmaps when hidden to tray so background memory stays minimal.
    /// </summary>
    public void ReleasePreviewMemory()
    {
        _previewDebounceCts?.Cancel();
        _previewRenderCts?.Cancel();

        lock (_previewCacheLock)
        {
            _previewPageCache.Clear();
            _previewCacheOrder.Clear();
        }

        foreach (PreviewSheetItem sheet in PreviewSheets)
        {
            sheet.Image = null;
            sheet.BeforeImage = null;
        }

        _osIntegration.TrimBackgroundMemory();
    }

    /// <summary>
    /// Re-renders preview sheets when returning from tray if preview bitmaps were released.
    /// </summary>
    public void RestorePreviewIfNeeded()
    {
        if (HasActiveDocument && PreviewSheets.Any(s => s.Image is null))
        {
            SchedulePreviewUpdate();
        }
    }

    private async Task<BitmapSource> GetCachedPreviewPageAsync(
        BatchDocumentSource batch,
        int batchRevision,
        int pageIndex,
        CancellationToken ct)
    {
        var key = (batchRevision, pageIndex);
        lock (_previewCacheLock)
        {
            if (_previewPageCache.TryGetValue(key, out BitmapSource? cached))
            {
                _previewCacheOrder.Remove(key);
                _previewCacheOrder.AddLast(key);
                return cached;
            }
        }

        BitmapSource rendered = await batch.RenderPageAsync(pageIndex, PreviewRenderDpi, ct);
        if (!rendered.IsFrozen && rendered.CanFreeze)
        {
            rendered.Freeze();
        }

        lock (_previewCacheLock)
        {
            if (!_previewPageCache.ContainsKey(key))
            {
                _previewPageCache[key] = rendered;
                _previewCacheOrder.AddLast(key);

                while (_previewCacheOrder.Count > MaxPreviewCacheEntries)
                {
                    (int Revision, int PageIndex) oldest = _previewCacheOrder.First!.Value;
                    _previewCacheOrder.RemoveFirst();
                    _previewPageCache.Remove(oldest);
                }
            }

            return _previewPageCache[key];
        }
    }

    private async Task<BitmapSource> RenderSheetVisualAsync(
        IReadOnlyList<BitmapSource> slides,
        Size pageSizeDip,
        Rect imageableAreaDip,
        ImpositionSettings imposition,
        bool isBackSide,
        bool showGuides,
        int pxW,
        int pxH,
        double previewScale,
        CancellationToken ct)
    {
        BitmapSource RenderOnCurrentThread()
        {
            ct.ThrowIfCancellationRequested();
            DrawingVisual visual = _impositionEngine.ComposeSheet(
                slides, pageSizeDip, imageableAreaDip, imposition, isBackSide, showGuides);
            var rtb = new RenderTargetBitmap(
                pxW, pxH, DipPerInch * previewScale, DipPerInch * previewScale, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }

        Dispatcher? appDispatcher = Application.Current?.Dispatcher;
        if (appDispatcher is not null && !appDispatcher.CheckAccess())
        {
            if (appDispatcher.HasShutdownStarted || appDispatcher.HasShutdownFinished)
            {
                throw new OperationCanceledException(ct);
            }

            return await appDispatcher.InvokeAsync(RenderOnCurrentThread, DispatcherPriority.Background, ct);
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return RenderOnCurrentThread();
        }

        var tcs = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(RenderOnCurrentThread());
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        sta.IsBackground = true;
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return await tcs.Task.WaitAsync(ct);
    }

    public void RefreshPreflightWarnings()
    {
        PreflightWarnings.Clear();

        if (!HasActiveDocument || _selectedPageIndices.Count == 0)
        {
            OnPropertyChanged(nameof(HasPreflightWarnings));
            OnPropertyChanged(nameof(PreflightHeader));
            return;
        }

        try
        {
            PrintJobSettings settings = BuildPrintJobSettings();
            int sampleCount = Math.Min(25, _selectedPageIndices.Count);
            var samples = new List<(int PageIndex, PageSizePoints Size, BitmapSource? Sample)>(sampleCount);

            lock (_previewCacheLock)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    int pageIdx = _selectedPageIndices[i];
                    _previewPageCache.TryGetValue((_batchRevision, pageIdx), out BitmapSource? sample);
                    PageSizePoints size = sample is not null
                        ? new PageSizePoints(sample.PixelWidth * PointsPerInch / Math.Max(72.0, sample.DpiX),
                                             sample.PixelHeight * PointsPerInch / Math.Max(72.0, sample.DpiY))
                        : new PageSizePoints(_currentPaperBounds.PageSizeDip.Width * PointsPerInch / DipPerInch,
                                             _currentPaperBounds.PageSizeDip.Height * PointsPerInch / DipPerInch);
                    samples.Add((pageIdx, size, sample));
                }
            }

            IReadOnlyList<PreflightWarning> warnings = _preflightService.Analyze(samples, settings, _currentPaperBounds);
            foreach (PreflightWarning warning in warnings)
            {
                PreflightWarnings.Add(warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Preflight", "Preflight analysis failed.", ex);
        }

        OnPropertyChanged(nameof(HasPreflightWarnings));
        OnPropertyChanged(nameof(PreflightHeader));
    }

    private void UpdatePreviewSheetDisplaySizes()
    {
        double dispW = Math.Round(_currentPaperBounds.PageSizeDip.Width * _previewZoom);
        double dispH = Math.Round(_currentPaperBounds.PageSizeDip.Height * _previewZoom);
        Thickness marginThickness = ComputeMarginOverlayThickness(_currentPaperBounds, dispW, dispH);
        Thickness bleedThickness = ComputeBleedOverlayThickness(_currentPaperBounds, dispW, dispH, _bleedPt);

        foreach (PreviewSheetItem sheet in PreviewSheets)
        {
            sheet.UpdateLayoutGeometry(dispW, dispH, _splitRatio, marginThickness, bleedThickness, sheet.IsBackSide);
        }
    }

    private static Thickness ComputeMarginOverlayThickness(PrinterMediaBounds bounds, double dispW, double dispH)
    {
        double scaleX = bounds.PageSizeDip.Width > 0 ? dispW / bounds.PageSizeDip.Width : 1.0;
        double scaleY = bounds.PageSizeDip.Height > 0 ? dispH / bounds.PageSizeDip.Height : 1.0;
        Rect area = bounds.ImageableAreaDip;

        double left = Math.Max(0.0, area.Left * scaleX);
        double top = Math.Max(0.0, area.Top * scaleY);
        double right = Math.Max(0.0, (bounds.PageSizeDip.Width - area.Right) * scaleX);
        double bottom = Math.Max(0.0, (bounds.PageSizeDip.Height - area.Bottom) * scaleY);
        return new Thickness(left, top, right, bottom);
    }

    private static Thickness ComputeBleedOverlayThickness(PrinterMediaBounds bounds, double dispW, double dispH, double bleedPt)
    {
        Thickness margin = ComputeMarginOverlayThickness(bounds, dispW, dispH);
        double scaleX = bounds.PageSizeDip.Width > 0 ? dispW / bounds.PageSizeDip.Width : 1.0;
        double scaleY = bounds.PageSizeDip.Height > 0 ? dispH / bounds.PageSizeDip.Height : 1.0;
        double bleedDip = Math.Max(0.0, bleedPt) * DipPerInch / PointsPerInch;

        return new Thickness(
            Math.Max(0.0, margin.Left - bleedDip * scaleX),
            Math.Max(0.0, margin.Top - bleedDip * scaleY),
            Math.Max(0.0, margin.Right - bleedDip * scaleX),
            Math.Max(0.0, margin.Bottom - bleedDip * scaleY));
    }

    private void InvalidatePreviewCache()
    {
        _batchRevision++;
        lock (_previewCacheLock)
        {
            _previewPageCache.Clear();
            _previewCacheOrder.Clear();
        }
    }

    private void CancelPreviewRender()
    {
        _previewRenderCts?.Cancel();
        _previewRenderCts?.Dispose();
        _previewRenderCts = null;
    }

    // ------------------------------------------------------------------
    // Print & PDF Export Execution
    // ------------------------------------------------------------------

    public async Task PrintAsync(Func<IntPtr> getHwnd)
    {
        ArgumentNullException.ThrowIfNull(getHwnd);

        if (IsBusy)
        {
            return;
        }

        if (!HasActiveDocument || _selectedPageIndices.Count == 0)
        {
            StatusMessage = "Open a document and select valid pages before printing.";
            return;
        }

        if (HasValidationErrors)
        {
            StatusMessage = "Fix validation errors before printing.";
            return;
        }

        if (string.IsNullOrWhiteSpace(_printerName))
        {
            StatusMessage = "Select a target Windows printer first.";
            return;
        }

        PrintJobSettings settings = BuildPrintJobSettings();

        if (settings.AskPreferencesBeforePrint)
        {
            IntPtr hwnd = getHwnd();
            bool accepted = _spoolerService.ShowDriverPreferences(
                hwnd,
                settings.PrinterName,
                settings,
                out PrintJobSettings updatedSettings,
                out string? prefError);

            if (!accepted)
            {
                if (!string.IsNullOrWhiteSpace(prefError))
                {
                    _logger.LogWarning("Print", $"Driver preferences dialog failed: {prefError}");
                    StatusMessage = $"Printer preferences warning: {prefError}";
                }
                else
                {
                    StatusMessage = "Print cancelled at printer preferences.";
                    return;
                }
            }
            else
            {
                ApplyPrintJobSettings(updatedSettings, preservePrinter: true);
                settings = BuildPrintJobSettings();
            }
        }

        _jobCts?.Dispose();
        _jobCts = new CancellationTokenSource();
        CancellationToken ct = _jobCts.Token;

        IsBusy = true;
        JobProgress = 0;
        LastErrorMessage = null;
        StatusMessage = $"Printing {_selectedPageIndices.Count} page(s) to {settings.PrinterName}...";

        var progress = new Progress<(int Current, int Total, string Message)>(p =>
        {
            JobProgress = p.Total > 0 ? Math.Clamp(p.Current * 100.0 / p.Total, 0.0, 100.0) : 0.0;
            StatusMessage = p.Message;
        });

        try
        {
            await _spoolerService.PrintAsync(_activeBatch, _selectedPageIndices.ToArray(), settings, progress, ct);
            JobProgress = 100;
            StatusMessage = $"Printed {TotalSheets} sheet(s) to {settings.PrinterName}.";
        }
        catch (OperationCanceledException)
        {
            JobProgress = 0;
            StatusMessage = "Print job cancelled.";
            _logger.LogInfo("Print", "Print job cancelled by user.");
        }
        catch (Exception ex)
        {
            JobProgress = 0;
            LastErrorMessage = ex.Message;
            StatusMessage = $"Print error: {ex.Message}";
            _logger.LogError("Print", $"Print job failed for '{settings.PrinterName}'.", ex);
        }
        finally
        {
            _jobCts?.Dispose();
            _jobCts = null;
            IsBusy = false;
        }
    }

    public Task ExportPdfAsync(string outputPath) =>
        ExportPdfAsync(() => outputPath, _ => true);

    public async Task ExportPdfAsync(Func<string?> pickSavePath, Func<string, bool> confirmOverwrite)
    {
        ArgumentNullException.ThrowIfNull(pickSavePath);
        ArgumentNullException.ThrowIfNull(confirmOverwrite);

        if (IsBusy)
        {
            return;
        }

        if (!HasActiveDocument || _selectedPageIndices.Count == 0)
        {
            StatusMessage = "Open a document and select valid pages before exporting.";
            return;
        }

        if (HasValidationErrors)
        {
            StatusMessage = "Fix validation errors before exporting PDF.";
            return;
        }

        string? outputPath = pickSavePath();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        string resolvedOut = Path.GetFullPath(outputPath);
        if (File.Exists(resolvedOut) && !confirmOverwrite(resolvedOut))
        {
            StatusMessage = "PDF export cancelled.";
            return;
        }

        PrintJobSettings settings = BuildPrintJobSettings();

        _jobCts?.Dispose();
        _jobCts = new CancellationTokenSource();
        CancellationToken ct = _jobCts.Token;

        IsBusy = true;
        JobProgress = 0;
        LastErrorMessage = null;
        StatusMessage = $"Exporting {TotalSheets} sheet(s) to PDF...";

        var progress = new Progress<(int Current, int Total, string Message)>(p =>
        {
            JobProgress = p.Total > 0 ? Math.Clamp(p.Current * 100.0 / p.Total, 0.0, 100.0) : 0.0;
            StatusMessage = p.Message;
        });

        try
        {
            await _spoolerService.ExportPdfAsync(
                _activeBatch, _selectedPageIndices.ToArray(), settings, resolvedOut, progress, ct);
            JobProgress = 100;
            LastExportedFilePath = resolvedOut;
            StatusMessage = $"Exported PDF: {Path.GetFileName(resolvedOut)}";
        }
        catch (OperationCanceledException)
        {
            JobProgress = 0;
            StatusMessage = "PDF export cancelled.";
            _logger.LogInfo("PdfExport", "PDF export cancelled by user.");
        }
        catch (Exception ex)
        {
            JobProgress = 0;
            LastErrorMessage = ex.Message;
            StatusMessage = $"PDF export error: {ex.Message}";
            _logger.LogError("PdfExport", $"PDF export failed for '{resolvedOut}'.", ex);
        }
        finally
        {
            _jobCts?.Dispose();
            _jobCts = null;
            IsBusy = false;
        }
    }

    public void CancelActiveJob()
    {
        if (!IsBusy || _jobCts is null)
        {
            return;
        }

        _jobCts.Cancel();
        StatusMessage = "Cancelling active job...";
    }

    public bool CanCloseSafely() => !IsBusy;

    public string BuildOpenFileFilter() => _sourceRegistry.GetSupportedFileDialogFilter();

    // ------------------------------------------------------------------
    // Command Palette Actions (Ctrl+K)
    // ------------------------------------------------------------------

    private IReadOnlyList<CommandPaletteItem> BuildCommandPaletteActions() => new List<CommandPaletteItem>
    {
        new("file.open", "Open Document(s)...", "File", "Ctrl+O", OpenFilesCommand),
        new("file.add", "Add Files to Batch...", "File", "Ctrl+Shift+O", AddFilesCommand),
        new("file.close", "Close Document", "File", "Ctrl+W", CloseDocumentCommand),
        new("print.run", "Print Now", "Print", "Ctrl+P", PrintCommand),
        new("print.export", "Export Converted PDF...", "Print", "Ctrl+S", ExportPdfCommand),
        new("print.cancel", "Cancel Active Job", "Print", "Esc", CancelActiveJobCommand),
        new("print.refresh", "Refresh Printers", "Print", "F5", RefreshPrintersCommand),
        new("view.next", "Next Sheet", "View", "Right", NextSheetCommand),
        new("view.prev", "Previous Sheet", "View", "Left", PrevSheetCommand),
        new("view.zoomin", "Zoom In", "View", "Ctrl++", ZoomInCommand),
        new("view.zoomout", "Zoom Out", "View", "Ctrl+-", ZoomOutCommand),
        new("view.zoomreset", "Reset Zoom (100%)", "View", "Ctrl+0", ResetZoomCommand),
        new("view.split", "Toggle Split Before/After Preview", "View", "B", ToggleSplitBeforeAfterCommand),
        new("view.guides", "Toggle Margin & Gutter Guides", "View", "G", ToggleMarginGuidesCommand),
        new("view.theme", "Toggle Dark / Light Theme", "View", "Ctrl+T", ToggleThemeCommand),
        new("layout.1up", "Layout: 1 Slide per Sheet", "Layout", "", SetPagesPerSheetCommand, 1),
        new("layout.2up", "Layout: 2 Slides per Sheet", "Layout", "", SetPagesPerSheetCommand, 2),
        new("layout.4up", "Layout: 4 Slides per Sheet", "Layout", "", SetPagesPerSheetCommand, 4),
        new("layout.duplex", "Toggle Two-Sided (Duplex)", "Layout", "", ToggleTwoSidedCommand),
        new("raster.dark", "Toggle Convert Dark Slides", "Raster", "", ToggleConvertDarkSlidesCommand),
        new("preset.reset", "Reset Settings to Defaults", "Presets", "", ResetToDefaultsCommand),
        new("file.reveal", "Reveal Last Exported PDF in Explorer", "File", "", RevealInExplorerCommand)
    };

    // ------------------------------------------------------------------
    // Helpers & Disposal
    // ------------------------------------------------------------------

    private void HandleCommandError(Exception ex)
    {
        _logger.LogError("Command", "Unhandled command execution failure.", ex);
        LastErrorMessage = ex.Message;
        StatusMessage = $"Error: {ex.Message}";
    }

    private void RaiseAllCommandStates()
    {
        (OpenFilesCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (AddFilesCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CloseDocumentCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (PrintCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ExportPdfCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelActiveJobCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RefreshPrintersCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (SelectAllPagesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (PrevSheetCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (NextSheetCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ZoomInCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ZoomOutCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MoveBatchItemUpCommand as RelayCommand<BatchItemViewModel>)?.RaiseCanExecuteChanged();
        (MoveBatchItemDownCommand as RelayCommand<BatchItemViewModel>)?.RaiseCanExecuteChanged();
        (RemoveBatchItemCommand as AsyncRelayCommand<BatchItemViewModel>)?.RaiseCanExecuteChanged();
        (RevealInExplorerCommand as RelayCommand<string>)?.RaiseCanExecuteChanged();
        (SavePresetCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ApplyPresetCommand as RelayCommand<PrintPreset>)?.RaiseCanExecuteChanged();
        (RenamePresetCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OverwritePresetCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (DeletePresetCommand as AsyncRelayCommand<PrintPreset>)?.RaiseCanExecuteChanged();
        (ClearRecentFilesCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenRecentFileCommand as AsyncRelayCommand<string>)?.RaiseCanExecuteChanged();
        (RegisterPdfOpenerCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (UnregisterPdfOpenerCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static int NormalizePagesPerSheet(int value) => value switch
    {
        1 => 1,
        4 => 4,
        _ => 2
    };

    private static PrinterMediaBounds CreateDefaultPaperBounds(string printerName, string paperSizeName)
    {
        Size page = paperSizeName.Trim().ToUpperInvariant() switch
        {
            "LETTER" => new Size(8.5 * DipPerInch, 11.0 * DipPerInch),
            "A5" => new Size(148.0 / 25.4 * DipPerInch, 210.0 / 25.4 * DipPerInch),
            "LEGAL" => new Size(8.5 * DipPerInch, 14.0 * DipPerInch),
            _ => new Size(210.0 / 25.4 * DipPerInch, 297.0 / 25.4 * DipPerInch)
        };

        var area = new Rect(13.0, 12.0, Math.Max(10.0, page.Width - 26.0), Math.Max(10.0, page.Height - 31.0));
        return new PrinterMediaBounds(printerName, page, area, UsedDriverCapabilities: false, FallbackReason: "Pending query");
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        _previewDebounceCts?.Cancel();
        _previewDebounceCts?.Dispose();
        _previewDebounceCts = null;

        CancelPreviewRender();

        _jobCts?.Cancel();
        _jobCts?.Dispose();
        _jobCts = null;

        _ = DisposeSourceSafelyAsync(_activeBatch);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        _previewDebounceCts?.Cancel();
        _previewDebounceCts?.Dispose();
        _previewDebounceCts = null;

        CancelPreviewRender();

        _jobCts?.Cancel();
        _jobCts?.Dispose();
        _jobCts = null;

        await _activeBatch.DisposeAsync();
    }
}

/// <summary>
/// UI-bindable wrapper around a BatchSourceEntry supporting thumbnails and per-item page range overrides.
/// </summary>
public sealed class BatchItemViewModel : INotifyPropertyChanged
{
    private readonly Action<BatchItemViewModel, string?> _onRangeCommitted;
    private string _customRangeExpr;
    private string? _rangeError;
    private int _selectedPageCount;
    private BitmapSource? _thumbnail;

    public BatchItemViewModel(
        BatchSourceEntry entry,
        int selectedPageCount,
        string? rangeError,
        Action<BatchItemViewModel, string?> onRangeCommitted)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _onRangeCommitted = onRangeCommitted ?? throw new ArgumentNullException(nameof(onRangeCommitted));
        _customRangeExpr = entry.CustomRangeExpr ?? "all";
        _selectedPageCount = selectedPageCount;
        _rangeError = rangeError;
    }

    public BatchSourceEntry Entry { get; }
    public string Id => Entry.Id;
    public string FilePath => Entry.FilePath;
    public string DisplayName => Entry.DisplayName;
    public SourceKind Kind => Entry.Kind;
    public int PageCount => Entry.PageCount;

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }
    }

    public int SelectedPageCount
    {
        get => _selectedPageCount;
        set
        {
            if (_selectedPageCount != value)
            {
                _selectedPageCount = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedPageCount)));
            }
        }
    }

    public string CustomRangeExpr
    {
        get => _customRangeExpr;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_customRangeExpr, next, StringComparison.Ordinal))
            {
                return;
            }

            _customRangeExpr = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CustomRangeExpr)));
            _onRangeCommitted(this, next);
        }
    }

    public string? RangeError
    {
        get => _rangeError;
        set
        {
            if (!string.Equals(_rangeError, value, StringComparison.Ordinal))
            {
                _rangeError = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RangeError)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasRangeError)));
            }
        }
    }

    public bool HasRangeError => !string.IsNullOrEmpty(_rangeError);

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Observable preview sheet item supporting before/after split comparison, overlays, and dynamic zoom sizing.
/// </summary>
public sealed class PreviewSheetItem : INotifyPropertyChanged
{
    private BitmapSource? _image;
    private BitmapSource? _beforeImage;
    private double _displayWidth;
    private double _displayHeight;
    private double _splitRatio;
    private Thickness _marginGuideThickness;
    private Thickness _bleedGuideThickness;
    private bool _isBackSide;

    public PreviewSheetItem(
        int sheetIndex,
        string caption,
        string placeholderText,
        double displayWidth,
        double displayHeight,
        double splitRatio = 0.5,
        Thickness marginGuideThickness = default,
        Thickness bleedGuideThickness = default,
        bool isBackSide = false)
    {
        SheetIndex = sheetIndex;
        Caption = caption;
        PlaceholderText = placeholderText;
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        _splitRatio = Math.Clamp(splitRatio, 0.0, 1.0);
        _marginGuideThickness = marginGuideThickness;
        _bleedGuideThickness = bleedGuideThickness;
        _isBackSide = isBackSide;
    }

    public int SheetIndex { get; }
    public string Caption { get; }
    public string PlaceholderText { get; }

    public double DisplayWidth
    {
        get => _displayWidth;
        set
        {
            if (Math.Abs(_displayWidth - value) > 0.1)
            {
                _displayWidth = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayWidth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitWidthDip)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitThumbLeft)));
            }
        }
    }

    public double DisplayHeight
    {
        get => _displayHeight;
        set
        {
            if (Math.Abs(_displayHeight - value) > 0.1)
            {
                _displayHeight = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayHeight)));
            }
        }
    }

    public double SplitRatio
    {
        get => _splitRatio;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_splitRatio - clamped) > 0.001)
            {
                _splitRatio = clamped;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitRatio)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitWidthDip)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitThumbLeft)));
            }
        }
    }

    public double SplitWidthDip => Math.Max(0.0, _displayWidth * _splitRatio);
    public double SplitThumbLeft => Math.Max(0.0, SplitWidthDip - 7.0);

    public Thickness MarginGuideThickness
    {
        get => _marginGuideThickness;
        set
        {
            if (_marginGuideThickness != value)
            {
                _marginGuideThickness = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MarginGuideThickness)));
            }
        }
    }

    public Thickness BleedGuideThickness
    {
        get => _bleedGuideThickness;
        set
        {
            if (_bleedGuideThickness != value)
            {
                _bleedGuideThickness = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BleedGuideThickness)));
            }
        }
    }

    public bool IsBackSide
    {
        get => _isBackSide;
        set
        {
            if (_isBackSide != value)
            {
                _isBackSide = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBackSide)));
            }
        }
    }

    public BitmapSource? Image
    {
        get => _image;
        set
        {
            if (!ReferenceEquals(_image, value))
            {
                _image = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AfterImage)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasImage)));
            }
        }
    }

    public BitmapSource? AfterImage => _image;

    public BitmapSource? BeforeImage
    {
        get => _beforeImage;
        set
        {
            if (!ReferenceEquals(_beforeImage, value))
            {
                _beforeImage = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BeforeImage)));
            }
        }
    }

    public bool HasImage => _image is not null;

    public void UpdateLayoutGeometry(
        double displayWidth,
        double displayHeight,
        double splitRatio,
        Thickness marginGuideThickness,
        Thickness bleedGuideThickness,
        bool isBackSide)
    {
        DisplayWidth = displayWidth;
        DisplayHeight = displayHeight;
        SplitRatio = splitRatio;
        MarginGuideThickness = marginGuideThickness;
        BleedGuideThickness = bleedGuideThickness;
        IsBackSide = isBackSide;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
