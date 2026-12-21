using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Document source provider for raster images including multi-frame TIFF and GIF files.
/// Decodes all frames off-UI with <see cref="BitmapCacheOption.OnLoad"/> and exposes true point sizes.
/// </summary>
public sealed class ImageSourceProvider : IPrintSourceProvider
{
    private static readonly string[] Extensions =
        [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".gif"];

    private static readonly HashSet<string> ExtensionSet =
        new(Extensions, StringComparer.OrdinalIgnoreCase);

    private readonly IAppLogger? _logger;

    public ImageSourceProvider(IAppLogger? logger = null)
    {
        _logger = logger;
    }

    public string Name => "Images";
    public SourceKind Kind => SourceKind.Image;
    public IReadOnlyList<string> SupportedExtensions => Extensions;
    public bool IsAvailable => true;
    public string? AvailabilityNote => null;

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExtensionSet.Contains(ext);
    }

    public Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Image file not found: '{fullPath}'.", fullPath);

        return Task.Run<IDocumentSource>(() =>
        {
            ct.ThrowIfCancellationRequested();

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
                throw new InvalidDataException($"Image '{Path.GetFileName(fullPath)}' contains no readable frames.");

            var pages = new List<(BitmapSource Bitmap, PageSizePoints Size)>(decoder.Frames.Count);

            foreach (BitmapFrame rawFrame in decoder.Frames)
            {
                ct.ThrowIfCancellationRequested();

                BitmapSource normalized = NormalizeFrame(rawFrame, fullPath);
                double dpiX = IsValidDpi(normalized.DpiX) ? normalized.DpiX : 96.0;
                double dpiY = IsValidDpi(normalized.DpiY) ? normalized.DpiY : 96.0;

                double widthPt = Math.Max(1.0, normalized.PixelWidth * 72.0 / dpiX);
                double heightPt = Math.Max(1.0, normalized.PixelHeight * 72.0 / dpiY);

                pages.Add((normalized, new PageSizePoints(widthPt, heightPt)));
            }

            _logger?.LogInfo("ImageSourceProvider", $"Opened '{Path.GetFileName(fullPath)}' ({pages.Count} frame(s)).");
            return new ImageDocumentSource(fullPath, pages);
        }, ct);
    }

    private BitmapSource NormalizeFrame(BitmapFrame frame, string fullPath)
    {
        BitmapSource current = frame;

        double rotationAngle = ReadExifRotationDegrees(frame, fullPath);
        if (rotationAngle != 0.0)
        {
            var rotated = new TransformedBitmap(current, new RotateTransform(rotationAngle));
            rotated.Freeze();
            current = rotated;
        }

        if (current.Format != PixelFormats.Bgra32)
        {
            var converted = new FormatConvertedBitmap(current, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            current = converted;
        }
        else if (!current.IsFrozen)
        {
            current.Freeze();
        }

        return current;
    }

    private double ReadExifRotationDegrees(BitmapFrame frame, string fullPath)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta &&
                meta.ContainsQuery("System.Photo.Orientation"))
            {
                object? value = meta.GetQuery("System.Photo.Orientation");
                if (value is ushort orientation)
                {
                    return orientation switch
                    {
                        3 => 180.0,
                        6 => 90.0,
                        8 => 270.0,
                        _ => 0.0
                    };
                }
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException)
        {
            _logger?.LogWarning("ImageSourceProvider", $"Could not read EXIF orientation for '{Path.GetFileName(fullPath)}'.", ex);
        }

        return 0.0;
    }

    private static bool IsValidDpi(double dpi) =>
        !double.IsNaN(dpi) && !double.IsInfinity(dpi) && dpi > 1.0 && dpi < 20000.0;

    private sealed class ImageDocumentSource : IDocumentSource
    {
        private readonly string _filePath;
        private List<(BitmapSource Bitmap, PageSizePoints Size)> _pages;
        private volatile bool _disposed;

        public ImageDocumentSource(string filePath, List<(BitmapSource Bitmap, PageSizePoints Size)> pages)
        {
            Id = Guid.NewGuid().ToString("N");
            _filePath = filePath;
            _pages = pages;
            DisplayName = Path.GetFileName(filePath);
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string? SourcePath => _filePath;
        public SourceKind Kind => SourceKind.Image;
        public int PageCount => _pages.Count;

        public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pages.Count - 1}.");

            return Task.FromResult(_pages[pageIndex].Size);
        }

        public Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pages.Count - 1}.");

            return Task.FromResult(_pages[pageIndex].Bitmap);
        }

        public ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                _pages = new List<(BitmapSource Bitmap, PageSizePoints Size)>();
            }
            return ValueTask.CompletedTask;
        }
    }
}
