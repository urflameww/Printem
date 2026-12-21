using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Printem.Core;

namespace Printem.Services;

/// <summary>
/// Sheet imposition engine supporting 1/2/4-up grids, auto-orientation,
/// duplex binding gutters, prepress marks (crop, bleed, fold, borders),
/// and preview margin/bleed guides.
/// </summary>
public sealed class ImpositionEngine : IImpositionEngine
{
    private const double DipPerInch = 96.0;
    private const double PointsPerInch = 72.0;

    private static readonly Pen GuideMarginPen = CreateFrozenPen(Color.FromRgb(218, 224, 232), 0.8);
    private static readonly Pen GuideGutterPen = CreateFrozenPen(Color.FromRgb(138, 180, 248), 0.8, DashStyles.Dash);
    private static readonly Pen BorderPen = CreateFrozenPen(Color.FromRgb(195, 195, 195), 0.9);
    private static readonly Pen BleedPen = CreateFrozenPen(Color.FromRgb(110, 155, 215), 0.6, DashStyles.Dash);
    private static readonly Pen CropPen = CreateFrozenPen(Color.FromRgb(55, 55, 55), 0.65);
    private static readonly Pen FoldPen = CreateFrozenPen(Color.FromRgb(95, 95, 95), 0.65, DashStyles.Dash);

    public DrawingVisual ComposeSheet(
        IReadOnlyList<BitmapSource> slides,
        Size pageSizeDip,
        Rect imageableAreaDip,
        ImpositionSettings settings,
        bool isBackSide,
        bool showGuides)
    {
        ArgumentNullException.ThrowIfNull(slides);
        ArgumentNullException.ThrowIfNull(settings);

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);

        using DrawingContext dc = visual.RenderOpen();

        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, pageSizeDip.Width, pageSizeDip.Height));

        double gutter = Math.Max(0.0, settings.DuplexGutterDip);
        double usableAreaWidth = Math.Max(10.0, imageableAreaDip.Width - gutter);
        double areaLeft = isBackSide ? imageableAreaDip.Left : imageableAreaDip.Left + gutter;
        var workingArea = new Rect(
            areaLeft,
            imageableAreaDip.Top,
            usableAreaWidth,
            Math.Max(10.0, imageableAreaDip.Height));

        if (showGuides)
        {
            dc.DrawRectangle(null, GuideMarginPen, imageableAreaDip);
            if (gutter > 0.0)
            {
                double gutterX = isBackSide
                    ? imageableAreaDip.Right - gutter
                    : imageableAreaDip.Left + gutter;
                dc.DrawLine(
                    GuideGutterPen,
                    new Point(gutterX, imageableAreaDip.Top),
                    new Point(gutterX, imageableAreaDip.Bottom));
            }
        }

        int perSheet = NormalizePagesPerSheet(settings.PagesPerSheet);
        int cols = perSheet == 4 ? 2 : 1;
        int rows = perSheet == 1 ? 1 : 2;

        ComputeGridMetrics(workingArea, cols, rows, settings.ScaleMode,
            out double pad, out double gap, out double slotW, out double slotH);

        double bleedDip = Math.Max(0.0, settings.BleedPt) * DipPerInch / PointsPerInch;
        int count = Math.Min(slides.Count, cols * rows);

        for (int idx = 0; idx < count; idx++)
        {
            int row = idx / cols;
            int col = idx % cols;

            double slotX = workingArea.Left + pad + col * (slotW + gap);
            double slotY = workingArea.Top + pad + row * (slotH + gap);

            BitmapSource slide = slides[idx];

            if (settings.AutoOrientLandscape)
            {
                bool slideLandscape = slide.PixelWidth > slide.PixelHeight;
                bool slotLandscape = slotW > slotH;
                if (slideLandscape != slotLandscape)
                {
                    var rotated = new TransformedBitmap(slide, new RotateTransform(-90));
                    rotated.Freeze();
                    slide = rotated;
                }
            }

            (double targetW, double targetH) = ComputeTargetSize(slide, slotW, slotH, settings.ScaleMode);

            double destX = slotX + (slotW - targetW) / 2.0;
            double destY = slotY + (slotH - targetH) / 2.0;
            var destRect = new Rect(destX, destY, targetW, targetH);

            dc.DrawImage(slide, destRect);

            if (settings.DrawBorders)
            {
                dc.DrawRectangle(null, BorderPen, destRect);
            }

            if ((settings.DrawBleedMarks || showGuides) && settings.DrawBleedMarks && bleedDip > 0.0)
            {
                var bleedRect = new Rect(
                    destRect.Left - bleedDip,
                    destRect.Top - bleedDip,
                    destRect.Width + bleedDip * 2.0,
                    destRect.Height + bleedDip * 2.0);
                dc.DrawRectangle(null, BleedPen, bleedRect);
            }

            if (settings.DrawCropMarks)
            {
                DrawCornerCropMarks(dc, destRect, pageSizeDip, settings.DrawBleedMarks ? bleedDip : 0.0);
            }
        }

        if (settings.DrawFoldMarks && (perSheet == 2 || perSheet == 4))
        {
            DrawSheetFoldMarks(dc, workingArea, pageSizeDip, perSheet);
        }

        return visual;
    }

    internal static int NormalizePagesPerSheet(int pagesPerSheet) => pagesPerSheet switch
    {
        1 => 1,
        4 => 4,
        _ => 2
    };

    internal static void ComputeGridMetrics(
        Rect workingArea,
        int cols,
        int rows,
        ScaleMode scaleMode,
        out double pad,
        out double gap,
        out double slotW,
        out double slotH)
    {
        pad = scaleMode == ScaleMode.FitPaper
            ? 3.0
            : Math.Max(4.0, workingArea.Width * 0.014);
        gap = scaleMode == ScaleMode.FitPaper
            ? Math.Max(4.0, workingArea.Width * 0.012)
            : Math.Max(6.0, workingArea.Width * 0.018);

        double usableW = Math.Max(10.0, workingArea.Width - 2.0 * pad);
        double usableH = Math.Max(10.0, workingArea.Height - 2.0 * pad);
        slotW = Math.Max(10.0, (usableW - gap * (cols - 1)) / cols);
        slotH = Math.Max(10.0, (usableH - gap * (rows - 1)) / rows);
    }

    internal static (double TargetW, double TargetH) ComputeTargetSize(
        BitmapSource slide,
        double slotW,
        double slotH,
        ScaleMode scaleMode)
    {
        if (scaleMode == ScaleMode.ActualSize)
        {
            double nativeW = slide.PixelWidth * DipPerInch / Math.Max(72.0, slide.DpiX);
            double nativeH = slide.PixelHeight * DipPerInch / Math.Max(72.0, slide.DpiY);
            double clamp = Math.Min(1.0, Math.Min(slotW / Math.Max(1.0, nativeW), slotH / Math.Max(1.0, nativeH)));
            return (nativeW * clamp, nativeH * clamp);
        }

        double fit = Math.Min(slotW / Math.Max(1, slide.PixelWidth), slotH / Math.Max(1, slide.PixelHeight));
        return (slide.PixelWidth * fit, slide.PixelHeight * fit);
    }

    private static void DrawCornerCropMarks(DrawingContext dc, Rect trimRect, Size pageSizeDip, double bleedDip)
    {
        const double tickLen = 10.0;
        double offset = bleedDip > 0.0 ? Math.Max(2.0, bleedDip) : 2.0;

        double left = trimRect.Left;
        double right = trimRect.Right;
        double top = trimRect.Top;
        double bottom = trimRect.Bottom;

        // Top-left
        DrawClampedLine(dc, pageSizeDip, left - offset - tickLen, top, left - offset, top, CropPen);
        DrawClampedLine(dc, pageSizeDip, left, top - offset - tickLen, left, top - offset, CropPen);

        // Top-right
        DrawClampedLine(dc, pageSizeDip, right + offset, top, right + offset + tickLen, top, CropPen);
        DrawClampedLine(dc, pageSizeDip, right, top - offset - tickLen, right, top - offset, CropPen);

        // Bottom-left
        DrawClampedLine(dc, pageSizeDip, left - offset - tickLen, bottom, left - offset, bottom, CropPen);
        DrawClampedLine(dc, pageSizeDip, left, bottom + offset, left, bottom + offset + tickLen, CropPen);

        // Bottom-right
        DrawClampedLine(dc, pageSizeDip, right + offset, bottom, right + offset + tickLen, bottom, CropPen);
        DrawClampedLine(dc, pageSizeDip, right, bottom + offset, right, bottom + offset + tickLen, CropPen);
    }

    private static void DrawSheetFoldMarks(DrawingContext dc, Rect workingArea, Size pageSizeDip, int perSheet)
    {
        const double tickLen = 10.0;
        double midY = workingArea.Top + workingArea.Height / 2.0;

        // Horizontal fold ticks on left and right edges (2-up and 4-up)
        DrawClampedLine(dc, pageSizeDip, workingArea.Left, midY, workingArea.Left + tickLen, midY, FoldPen);
        DrawClampedLine(dc, pageSizeDip, workingArea.Right - tickLen, midY, workingArea.Right, midY, FoldPen);

        if (perSheet == 4)
        {
            double midX = workingArea.Left + workingArea.Width / 2.0;
            // Vertical fold ticks on top and bottom edges
            DrawClampedLine(dc, pageSizeDip, midX, workingArea.Top, midX, workingArea.Top + tickLen, FoldPen);
            DrawClampedLine(dc, pageSizeDip, midX, workingArea.Bottom - tickLen, midX, workingArea.Bottom, FoldPen);
        }
    }

    private static void DrawClampedLine(
        DrawingContext dc,
        Size bounds,
        double x1,
        double y1,
        double x2,
        double y2,
        Pen pen)
    {
        double cx1 = Math.Clamp(x1, 0.0, bounds.Width);
        double cy1 = Math.Clamp(y1, 0.0, bounds.Height);
        double cx2 = Math.Clamp(x2, 0.0, bounds.Width);
        double cy2 = Math.Clamp(y2, 0.0, bounds.Height);

        if (Math.Abs(cx2 - cx1) > 0.1 || Math.Abs(cy2 - cy1) > 0.1)
        {
            dc.DrawLine(pen, new Point(cx1, cy1), new Point(cx2, cy2));
        }
    }

    private static Pen CreateFrozenPen(Color color, double thickness, DashStyle? dashStyle = null)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        if (dashStyle != null)
        {
            pen.DashStyle = dashStyle;
        }
        pen.Freeze();
        return pen;
    }
}
