using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Printem.Core;

public interface IAppLogger
{
    string LogFilePath { get; }

    void LogInfo(string area, string message);
    void LogWarning(string area, string message, Exception? ex = null);
    void LogError(string area, string message, Exception? ex = null);
    IReadOnlyList<string> GetRecentLines(int max = 100);
}

public interface IDocumentSource : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    string? SourcePath { get; }
    SourceKind Kind { get; }
    int PageCount { get; }

    Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default);
    Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default);
}

public interface IPrintSourceProvider
{
    string Name { get; }
    SourceKind Kind { get; }
    IReadOnlyList<string> SupportedExtensions { get; }
    bool IsAvailable { get; }
    string? AvailabilityNote { get; }

    bool CanHandle(string filePath);
    Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default);
}

public interface IRasterPipeline
{
    byte[] BuildLut(RasterSettings settings);
    BitmapSource Process(BitmapSource source, RasterSettings settings, byte[]? precomputedLut = null);
}

public interface IImpositionEngine
{
    DrawingVisual ComposeSheet(
        IReadOnlyList<BitmapSource> slides,
        Size pageSizeDip,
        Rect imageableAreaDip,
        ImpositionSettings settings,
        bool isBackSide,
        bool showGuides);
}

public interface IPreflightService
{
    IReadOnlyList<PreflightWarning> Analyze(
        IReadOnlyList<(int PageIndex, PageSizePoints Size, BitmapSource? Sample)> pages,
        PrintJobSettings settings,
        PrinterMediaBounds bounds);
}

public interface IPresetStore
{
    string DataDirectory { get; }

    Task<AppSettings> LoadSettingsAsync(CancellationToken ct = default);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken ct = default);
    Task<IReadOnlyList<PrintPreset>> LoadPresetsAsync(CancellationToken ct = default);
    Task SavePresetsAsync(IReadOnlyList<PrintPreset> presets, CancellationToken ct = default);
}

public interface ISpoolerService
{
    IReadOnlyList<string> GetPrinters();
    string GetDefaultPrinterName();
    Task<PrinterMediaBounds> GetPaperBoundsAsync(string printerName, PrintJobSettings settings, CancellationToken ct = default);
    bool ShowDriverPreferences(IntPtr ownerHwnd, string printerName, PrintJobSettings settings, out PrintJobSettings updatedSettings, out string? error);

    Task PrintAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct);

    Task ExportPdfAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        string outputPath,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct);
}
