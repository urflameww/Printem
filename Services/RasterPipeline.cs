using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Printem.Core;

namespace Printem.Services;

/// <summary>
/// Raster pixel pipeline for grayscale conversion, dark-slide inversion,
/// brightness/contrast adjustment, and white-clipping.
/// </summary>
public sealed class RasterPipeline : IRasterPipeline
{
    public byte[] BuildLut(RasterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int clip = Math.Clamp(settings.WhiteClipThreshold, 1, 255);
        double contrast = Math.Max(0.1, settings.Contrast);
        double brightness = settings.Brightness;
        var lut = new byte[256];

        for (int v = 0; v < 256; v++)
        {
            if (v >= clip)
            {
                lut[v] = 255;
            }
            else
            {
                double adjusted = 128.0 + (v - 128.0) * contrast + brightness;
                lut[v] = (byte)Math.Clamp((int)Math.Round(adjusted), 0, 255);
            }
        }

        return lut;
    }

    public BitmapSource Process(BitmapSource source, RasterSettings settings, byte[]? precomputedLut = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.ConvertDarkSlides && !settings.ForceGrayscale)
        {
            return source;
        }

        BitmapSource bgraSource = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int width = bgraSource.PixelWidth;
        int height = bgraSource.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return source;
        }

        int stride = width * 4;
        var pixels = new byte[height * stride];
        bgraSource.CopyPixels(pixels, stride, 0);

        bool invert = settings.ConvertDarkSlides;
        byte[]? lut = invert
            ? (precomputedLut ?? BuildLut(settings))
            : precomputedLut;

        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];

            int gray = (77 * r + 150 * g + 29 * b + 128) >> 8;
            if (invert)
            {
                gray = 255 - gray;
            }

            byte output = lut != null
                ? lut[Math.Clamp(gray, 0, 255)]
                : (byte)Math.Clamp(gray, 0, 255);

            pixels[i] = output;
            pixels[i + 1] = output;
            pixels[i + 2] = output;
            pixels[i + 3] = 255;
        }

        double dpiX = bgraSource.DpiX > 0 ? bgraSource.DpiX : 96.0;
        double dpiY = bgraSource.DpiY > 0 ? bgraSource.DpiY : 96.0;

        var result = new WriteableBitmap(width, height, dpiX, dpiY, PixelFormats.Bgra32, null);
        result.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        result.Freeze();
        return result;
    }
}
