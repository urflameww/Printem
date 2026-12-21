namespace Printem.Core;

public enum SourceKind
{
    Pdf,
    Image,
    TextCode,
    Html,
    Office,
    Xps
}

public enum ScaleMode
{
    FitPaper,
    FitPrintable,
    ActualSize
}

public enum DuplexEdge
{
    LongEdge,
    ShortEdge
}

public enum PreflightSeverity
{
    Info,
    Warning,
    Error
}

public sealed record PageSizePoints(double WidthPt, double HeightPt);

public sealed record PageRangeParseResult(IReadOnlyList<int> ZeroBasedIndices, string? Error);

public sealed record ImpositionSettings
{
    public string PaperSizeName { get; init; } = "A4";
    public int PagesPerSheet { get; init; } = 2;
    public ScaleMode ScaleMode { get; init; } = ScaleMode.FitPaper;
    public bool DrawBorders { get; init; } = false;
    public bool DrawCropMarks { get; init; } = false;
    public bool DrawBleedMarks { get; init; } = false;
    public bool DrawFoldMarks { get; init; } = false;
    public double BleedPt { get; init; } = 9.0;
    public double DuplexGutterDip { get; init; } = 0.0;
    public bool AutoOrientLandscape { get; init; } = true;
}

public sealed record RasterSettings
{
    public bool ConvertDarkSlides { get; init; } = false;
    public bool ForceGrayscale { get; init; } = false;
    public int WhiteClipThreshold { get; init; } = 215;
    public double Contrast { get; init; } = 1.5;
    public double Brightness { get; init; } = 0.0;
}

public sealed record PrintJobSettings
{
    public string PrinterName { get; init; } = "";
    public string PageRangeExpr { get; init; } = "all";
    public int Copies { get; init; } = 1;
    public bool BlackAndWhite { get; init; } = false;
    public bool TwoSided { get; init; } = false;
    public DuplexEdge DuplexEdge { get; init; } = DuplexEdge.LongEdge;
    public int QualityDpi { get; init; } = 300;
    public bool AskPreferencesBeforePrint { get; init; } = false;
    public ImpositionSettings Imposition { get; init; } = new();
    public RasterSettings Raster { get; init; } = new();

    public static PrintJobSettings CreateNeutralDefaults() => new();
}

public sealed record PrintPreset(
    string Id,
    string Name,
    DateTimeOffset UpdatedAt,
    PrintJobSettings Settings);

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public bool IsDarkTheme { get; init; } = true;
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public double WindowWidth { get; init; } = 1280;
    public double WindowHeight { get; init; } = 840;
    public bool IsMaximized { get; init; }
    public bool CloseToTray { get; init; }
    public bool LaunchAtStartup { get; init; }
    public bool StartMinimizedInTray { get; init; } = true;
    public List<string> RecentFiles { get; init; } = new();
    public string? LastPrinterName { get; init; }
    public PrintJobSettings LastJobSettings { get; init; } = PrintJobSettings.CreateNeutralDefaults();
}

public sealed record PreflightWarning(
    PreflightSeverity Severity,
    string Code,
    string Message,
    int? PageIndex = null);

public sealed record PrinterMediaBounds(
    string PrinterName,
    System.Windows.Size PageSizeDip,
    System.Windows.Rect ImageableAreaDip,
    bool UsedDriverCapabilities,
    string? FallbackReason);

public sealed record BatchSourceEntry(
    string Id,
    string FilePath,
    string DisplayName,
    SourceKind Kind,
    int PageCount,
    string? CustomRangeExpr = null);

public sealed record TextCodeRenderOptions
{
    public bool ShowLineNumbers { get; init; } = true;
    public bool ShowHeaderFooter { get; init; } = true;
    public bool SyntaxTint { get; init; } = true;
    public double FontSizePt { get; init; } = 9.5;
}
