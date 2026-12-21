using System.Windows;
using System.Windows.Media.Imaging;
using Printem.Core;

namespace Printem.Services;

/// <summary>
/// Pre-flight analyzer checking effective source DPI at imposed slot size,
/// dark-slide white-clip aggressiveness, bleed/hardware margin collisions,
/// duplex gutter slot narrowing, fallback driver bounds, and large high-DPI batches.
/// </summary>
public sealed class PreflightService : IPreflightService
{
    private const double DipPerInch = 96.0;
    private const double PointsPerInch = 72.0;
    private const double MinSafeEffectiveDpi = 120.0;
    private const double MinSafeSlotWidthDip = 144.0; // 1.5 inches

    public IReadOnlyList<PreflightWarning> Analyze(
        IReadOnlyList<(int PageIndex, PageSizePoints Size, BitmapSource? Sample)> pages,
        PrintJobSettings settings,
        PrinterMediaBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(bounds);

        var warnings = new List<PreflightWarning>();

        // 1. Fallback driver bounds
        if (!bounds.UsedDriverCapabilities)
        {
            string reason = string.IsNullOrWhiteSpace(bounds.FallbackReason)
                ? "Printer driver capabilities unavailable; using fallback paper bounds."
                : $"Using fallback paper bounds: {bounds.FallbackReason}";
            warnings.Add(new PreflightWarning(PreflightSeverity.Info, "FALLBACK_BOUNDS", reason));
        }

        // 2. Aggressive white-clip
        if (settings.Raster.ConvertDarkSlides && settings.Raster.WhiteClipThreshold < 165)
        {
            warnings.Add(new PreflightWarning(
                PreflightSeverity.Warning,
                "AGGRESSIVE_WHITE_CLIP",
                $"White clip threshold ({settings.Raster.WhiteClipThreshold}) is below 165 and may clip light slide text or diagrams."));
        }

        // 3. Large batch / high DPI
        if (pages.Count > 40 && settings.QualityDpi >= 400)
        {
            warnings.Add(new PreflightWarning(
                PreflightSeverity.Warning,
                "LARGE_HIGH_DPI_BATCH",
                $"Large batch ({pages.Count} pages at {settings.QualityDpi} DPI) may take longer to rasterize and spool."));
        }

        // Compute layout geometry matching ImpositionEngine
        ImpositionSettings imp = settings.Imposition;
        int perSheet = ImpositionEngine.NormalizePagesPerSheet(imp.PagesPerSheet);
        int cols = perSheet == 4 ? 2 : 1;
        int rows = perSheet == 1 ? 1 : 2;

        double gutter = Math.Max(0.0, imp.DuplexGutterDip);
        var fullArea = new Rect(
            bounds.ImageableAreaDip.Left,
            bounds.ImageableAreaDip.Top,
            Math.Max(10.0, bounds.ImageableAreaDip.Width),
            Math.Max(10.0, bounds.ImageableAreaDip.Height));
        var gutterArea = new Rect(
            bounds.ImageableAreaDip.Left + gutter,
            bounds.ImageableAreaDip.Top,
            Math.Max(10.0, bounds.ImageableAreaDip.Width - gutter),
            Math.Max(10.0, bounds.ImageableAreaDip.Height));

        ImpositionEngine.ComputeGridMetrics(fullArea, cols, rows, imp.ScaleMode,
            out _, out _, out double baseSlotW, out _);
        ImpositionEngine.ComputeGridMetrics(gutterArea, cols, rows, imp.ScaleMode,
            out _, out _, out double slotW, out double slotH);

        // 4. Margin/bleed collision & duplex gutter check
        if (imp.DrawBleedMarks && imp.BleedPt > 0.0)
        {
            double leftMarginDip = bounds.ImageableAreaDip.Left;
            double topMarginDip = bounds.ImageableAreaDip.Top;
            double rightMarginDip = Math.Max(0.0, bounds.PageSizeDip.Width - bounds.ImageableAreaDip.Right);
            double bottomMarginDip = Math.Max(0.0, bounds.PageSizeDip.Height - bounds.ImageableAreaDip.Bottom);
            double minMarginDip = Math.Min(Math.Min(leftMarginDip, rightMarginDip), Math.Min(topMarginDip, bottomMarginDip));
            double minMarginPt = minMarginDip * PointsPerInch / DipPerInch;

            if (imp.BleedPt > minMarginPt)
            {
                warnings.Add(new PreflightWarning(
                    PreflightSeverity.Warning,
                    "BLEED_MARGIN_COLLISION",
                    $"Bleed ({imp.BleedPt:F1} pt) exceeds minimum hardware margin ({minMarginPt:F1} pt) and may clip on physical print."));
            }
        }

        if (gutter > 0.0 && (slotW < MinSafeSlotWidthDip || slotW < baseSlotW * 0.70))
        {
            warnings.Add(new PreflightWarning(
                PreflightSeverity.Warning,
                "GUTTER_SLOT_REDUCTION",
                $"Duplex gutter ({gutter:F0} DIP) narrows each slide slot to {slotW:F0} DIP."));
        }

        // 5. Low effective source DPI per page
        foreach (var (pageIndex, size, sample) in pages)
        {
            double srcPxW;
            double srcPxH;
            double srcDpiX;
            double srcDpiY;

            if (sample != null && sample.PixelWidth > 0 && sample.PixelHeight > 0)
            {
                srcPxW = sample.PixelWidth;
                srcPxH = sample.PixelHeight;
                srcDpiX = sample.DpiX > 0 ? sample.DpiX : DipPerInch;
                srcDpiY = sample.DpiY > 0 ? sample.DpiY : DipPerInch;
            }
            else if (size.WidthPt > 0 && size.HeightPt > 0)
            {
                srcDpiX = Math.Max(72, settings.QualityDpi);
                srcDpiY = srcDpiX;
                srcPxW = (size.WidthPt / PointsPerInch) * srcDpiX;
                srcPxH = (size.HeightPt / PointsPerInch) * srcDpiY;
            }
            else
            {
                continue;
            }

            if (imp.AutoOrientLandscape)
            {
                bool slideLandscape = srcPxW > srcPxH;
                bool slotLandscape = slotW > slotH;
                if (slideLandscape != slotLandscape)
                {
                    (srcPxW, srcPxH) = (srcPxH, srcPxW);
                    (srcDpiX, srcDpiY) = (srcDpiY, srcDpiX);
                }
            }

            double targetW;
            double targetH;
            if (imp.ScaleMode == ScaleMode.ActualSize)
            {
                double nativeW = srcPxW * DipPerInch / Math.Max(72.0, srcDpiX);
                double nativeH = srcPxH * DipPerInch / Math.Max(72.0, srcDpiY);
                double clamp = Math.Min(1.0, Math.Min(slotW / Math.Max(1.0, nativeW), slotH / Math.Max(1.0, nativeH)));
                targetW = nativeW * clamp;
                targetH = nativeH * clamp;
            }
            else
            {
                double fit = Math.Min(slotW / Math.Max(1.0, srcPxW), slotH / Math.Max(1.0, srcPxH));
                targetW = srcPxW * fit;
                targetH = srcPxH * fit;
            }

            double targetInchesW = Math.Max(0.01, targetW / DipPerInch);
            double targetInchesH = Math.Max(0.01, targetH / DipPerInch);
            double effectiveDpi = Math.Min(srcPxW / targetInchesW, srcPxH / targetInchesH);

            if (effectiveDpi < MinSafeEffectiveDpi)
            {
                warnings.Add(new PreflightWarning(
                    PreflightSeverity.Warning,
                    "LOW_EFFECTIVE_DPI",
                    $"Page {pageIndex + 1} effective resolution is ~{effectiveDpi:F0} DPI at the imposed slot size (below {MinSafeEffectiveDpi:F0} DPI).",
                    pageIndex));
            }
        }

        return warnings;
    }
}
