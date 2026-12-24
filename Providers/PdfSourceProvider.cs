using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Document source provider for PDF files using PDFsharp (per-page CropBox/MediaBox point sizes)
/// and Docnet.Core / PDFium (thread-safe locked off-UI rasterization).
/// </summary>
public sealed class PdfSourceProvider : IPrintSourceProvider
{
    internal static readonly object PdfiumLock = new();

    private static readonly string[] Extensions = [".pdf"];
    private readonly IAppLogger? _logger;

    public PdfSourceProvider(IAppLogger? logger = null)
    {
        _logger = logger;
    }

    public string Name => "PDF Documents";
    public SourceKind Kind => SourceKind.Pdf;
    public IReadOnlyList<string> SupportedExtensions => Extensions;
    public bool IsAvailable => true;
    public string? AvailabilityNote => null;

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string ext = Path.GetExtension(filePath);
        return ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    public Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"PDF file not found: '{fullPath}'.", fullPath);

        return Task.Run<IDocumentSource>(() =>
        {
            ct.ThrowIfCancellationRequested();

            List<PageSizePoints>? pdfSharpSizes = TryReadPdfSharpPageSizes(fullPath);

            int pageCount;
            List<PageSizePoints> pageSizes;

            lock (PdfiumLock)
            {
                ct.ThrowIfCancellationRequested();
                using var docReader = DocLib.Instance.GetDocReader(fullPath, new PageDimensions(1.0));
                pageCount = docReader.GetPageCount();

                if (pageCount <= 0)
                    throw new InvalidDataException($"PDF '{Path.GetFileName(fullPath)}' contains no pages.");

                if (pdfSharpSizes != null && pdfSharpSizes.Count == pageCount)
                {
                    pageSizes = pdfSharpSizes;
                }
                else
                {
                    if (pdfSharpSizes != null)
                    {
                        _logger?.LogWarning(
                            "PdfSourceProvider",
                            $"PDFsharp page count ({pdfSharpSizes.Count}) differed from PDFium ({pageCount}) for '{Path.GetFileName(fullPath)}'; falling back to PDFium dimensions.");
                    }

                    pageSizes = new List<PageSizePoints>(pageCount);
                    for (int i = 0; i < pageCount; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var pageReader = docReader.GetPageReader(i);
                        double wPt = pageReader.GetPageWidth();
                        double hPt = pageReader.GetPageHeight();
                        if (wPt <= 0 || hPt <= 0)
                        {
                            wPt = 595.28;
                            hPt = 841.89;
                        }
                        pageSizes.Add(new PageSizePoints(wPt, hPt));
                    }
                }
            }

            _logger?.LogInfo("PdfSourceProvider", $"Opened '{Path.GetFileName(fullPath)}' ({pageCount} pages).");
            return new PdfDocumentSource(fullPath, pageSizes, _logger);
        }, ct);
    }

    private List<PageSizePoints>? TryReadPdfSharpPageSizes(string fullPath)
    {
        try
        {
            // PdfDocumentOpenMode.InformationOnly is obsolete/unimplemented in PDFsharp 6.1.1; Import is read-only for inspecting page boxes.
            using var doc = PdfReader.Open(fullPath, PdfDocumentOpenMode.Import);
            if (doc.PageCount <= 0)
                return null;

            var sizes = new List<PageSizePoints>(doc.PageCount);
            for (int i = 0; i < doc.PageCount; i++)
            {
                PdfPage page = doc.Pages[i];
                sizes.Add(ExtractPageSizePoints(page));
            }
            return sizes;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                "PdfSourceProvider",
                $"PDFsharp could not read page boxes for '{Path.GetFileName(fullPath)}'; falling back to Docnet dimensions.",
                ex);
            return null;
        }
    }

    private static PageSizePoints ExtractPageSizePoints(PdfPage page)
    {
        double widthPt;
        double heightPt;

        if (!page.CropBox.IsEmpty && page.CropBox.Width > 0 && page.CropBox.Height > 0)
        {
            widthPt = page.CropBox.Width;
            heightPt = page.CropBox.Height;
        }
        else if (!page.MediaBox.IsEmpty && page.MediaBox.Width > 0 && page.MediaBox.Height > 0)
        {
            widthPt = page.MediaBox.Width;
            heightPt = page.MediaBox.Height;
        }
        else
        {
            widthPt = page.Width.Point;
            heightPt = page.Height.Point;
        }

        int normalizedRotate = ((page.Rotate % 360) + 360) % 360;
        if (normalizedRotate == 90 || normalizedRotate == 270)
        {
            (widthPt, heightPt) = (heightPt, widthPt);
        }

        if (widthPt <= 0 || heightPt <= 0)
            return new PageSizePoints(595.28, 841.89);

        return new PageSizePoints(widthPt, heightPt);
    }

    private sealed class PdfDocumentSource : IDocumentSource
    {
        private readonly string _filePath;
        private readonly IReadOnlyList<PageSizePoints> _pageSizes;
        private readonly IAppLogger? _logger;
        private volatile bool _disposed;

        public PdfDocumentSource(string filePath, IReadOnlyList<PageSizePoints> pageSizes, IAppLogger? logger)
        {
            Id = Guid.NewGuid().ToString("N");
            _filePath = filePath;
            _pageSizes = pageSizes;
            _logger = logger;
            DisplayName = Path.GetFileName(filePath);
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string? SourcePath => _filePath;
        public SourceKind Kind => SourceKind.Pdf;
        public int PageCount => _pageSizes.Count;

        public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pageSizes.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pageSizes.Count - 1}.");

            return Task.FromResult(_pageSizes[pageIndex]);
        }

        public Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pageSizes.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pageSizes.Count - 1}.");

            int clampedDpi = Math.Clamp(dpi, 36, 1200);
            PageSizePoints size = _pageSizes[pageIndex];

            int targetW = Math.Max(16, (int)Math.Round(size.WidthPt * clampedDpi / 72.0));
            int targetH = Math.Max(16, (int)Math.Round(size.HeightPt * clampedDpi / 72.0));
            int dimOne = Math.Min(targetW, targetH);
            int dimTwo = Math.Max(targetW, targetH);

            return Task.Run<BitmapSource>(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();

                byte[] rawBgra;
                int width;
                int height;

                lock (PdfiumLock)
                {
                    ct.ThrowIfCancellationRequested();
                    using var docReader = DocLib.Instance.GetDocReader(_filePath, new PageDimensions(dimOne, dimTwo));
                    using var pageReader = docReader.GetPageReader(pageIndex);
                    width = pageReader.GetPageWidth();
                    height = pageReader.GetPageHeight();
                    rawBgra = pageReader.GetImage();
                }

                ct.ThrowIfCancellationRequested();

                if (width <= 0 || height <= 0 || rawBgra.Length < width * height * 4)
                {
                    _logger?.LogError("PdfSourceProvider", $"PDFium returned invalid raster buffer ({width}x{height}, {rawBgra.Length} bytes) for '{DisplayName}' page {pageIndex}.");
                    throw new InvalidOperationException($"Failed to rasterize page {pageIndex + 1} of '{DisplayName}'.");
                }

                var wb = new WriteableBitmap(width, height, clampedDpi, clampedDpi, PixelFormats.Bgra32, null);
                wb.WritePixels(new Int32Rect(0, 0, width, height), rawBgra, width * 4, 0);
                wb.Freeze();
                return wb;
            }, ct);
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
