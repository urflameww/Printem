using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Xps.Packaging;
using Microsoft.Win32;
using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Adapter provider for HTML files (.html, .htm). Probes for Microsoft Edge (msedge.exe)
/// and WebView2 runtime; when Edge headless printing is available, converts HTML to a temporary
/// PDF and delegates rasterization to <see cref="PdfSourceProvider"/>.
/// </summary>
public sealed class HtmlSourceProvider : IPrintSourceProvider
{
    private static readonly string[] Extensions = [".html", ".htm"];
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private readonly PdfSourceProvider _pdfProvider;
    private readonly IAppLogger? _logger;
    private readonly string? _edgeExePath;
    private readonly bool _webView2Detected;

    public HtmlSourceProvider(PdfSourceProvider? pdfProvider = null, IAppLogger? logger = null)
    {
        _pdfProvider = pdfProvider ?? new PdfSourceProvider(logger);
        _logger = logger;

        (_edgeExePath, _webView2Detected) = DetectEdgeAndWebView2(_logger);
        if (_edgeExePath != null)
        {
            IsAvailable = true;
            AvailabilityNote = $"Microsoft Edge headless HTML adapter ready ({_edgeExePath}).";
        }
        else if (_webView2Detected)
        {
            IsAvailable = false;
            AvailabilityNote =
                "WebView2 runtime is installed, but Microsoft Edge (msedge.exe) was not found for headless HTML-to-PDF conversion. " +
                "Install Microsoft Edge or export the page to PDF from your browser.";
        }
        else
        {
            IsAvailable = false;
            AvailabilityNote =
                "Microsoft Edge (msedge.exe) and WebView2 runtime were not found. " +
                "Install Microsoft Edge to enable direct HTML printing.";
        }
    }

    public HtmlSourceProvider(IAppLogger? logger, PdfSourceProvider? pdfProvider = null)
        : this(pdfProvider, logger)
    {
    }

    public string Name => "HTML Documents";
    public SourceKind Kind => SourceKind.Html;
    public IReadOnlyList<string> SupportedExtensions => Extensions;
    public bool IsAvailable { get; }
    public string? AvailabilityNote { get; }

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExtensionSet.Contains(ext);
    }

    public async Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsAvailable || _edgeExePath == null)
            throw new NotSupportedException(AvailabilityNote ?? "HTML printing adapter is unavailable.");

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"HTML file not found: '{fullPath}'.", fullPath);

        string tempDir = ExternalAdapterHelper.CreateTempWorkDir("html");
        string tempPdf = Path.Combine(tempDir, "converted.pdf");
        string tempProfileDir = Path.Combine(tempDir, "edge-profile");
        Directory.CreateDirectory(tempProfileDir);

        try
        {
            string fileUri = new Uri(fullPath).AbsoluteUri;
            var args = new[]
            {
                "--headless",
                "--disable-gpu",
                "--no-first-run",
                "--no-default-browser-check",
                "--no-pdf-header-footer",
                $"--user-data-dir={tempProfileDir}",
                $"--print-to-pdf={tempPdf}",
                fileUri
            };

            var result = await ExternalAdapterHelper.RunProcessAsync(
                _edgeExePath,
                args,
                TimeSpan.FromSeconds(45),
                ct,
                _logger).ConfigureAwait(false);

            if (!File.Exists(tempPdf) || new FileInfo(tempPdf).Length == 0)
            {
                throw new InvalidOperationException(
                    $"Microsoft Edge failed to convert '{Path.GetFileName(fullPath)}' to PDF (exit {result.ExitCode}). {result.Stderr}".Trim());
            }

            IDocumentSource pdfSource = await _pdfProvider.OpenAsync(tempPdf, ct).ConfigureAwait(false);
            _logger?.LogInfo("HtmlSourceProvider", $"Converted '{Path.GetFileName(fullPath)}' via Edge headless ({pdfSource.PageCount} page(s)).");
            return new TempConvertedDocumentSource(fullPath, SourceKind.Html, pdfSource, tempDir, _logger);
        }
        catch
        {
            ExternalAdapterHelper.TryDeleteDirectory(tempDir, _logger);
            throw;
        }
    }

    private static (string? EdgeExe, bool WebView2Present) DetectEdgeAndWebView2(IAppLogger? logger)
    {
        string? edgeExe = null;
        bool webView2 = false;

        try
        {
            string[] candidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe")
            ];

            edgeExe = candidates.FirstOrDefault(File.Exists)
                ?? ExternalAdapterHelper.FindOnRegistryAppPaths("msedge.exe", logger)
                ?? ExternalAdapterHelper.FindOnPath("msedge.exe", logger);

            webView2 = DetectWebView2Runtime(logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("HtmlSourceProvider", "Error probing Microsoft Edge / WebView2 availability.", ex);
        }

        return (edgeExe, webView2);
    }

    private static bool DetectWebView2Runtime(IAppLogger? logger)
    {
        const string webView2Guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        string[] subKeys =
        [
            $@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{webView2Guid}",
            $@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{webView2Guid}"
        ];

        try
        {
            foreach (string subKey in subKeys)
            {
                using var hklm = Registry.LocalMachine.OpenSubKey(subKey);
                if (hklm?.GetValue("pv") is string pv1 && !string.IsNullOrWhiteSpace(pv1))
                    return true;

                using var hkcu = Registry.CurrentUser.OpenSubKey(subKey);
                if (hkcu?.GetValue("pv") is string pv2 && !string.IsNullOrWhiteSpace(pv2))
                    return true;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("HtmlSourceProvider", "Could not query WebView2 registry keys.", ex);
        }

        return false;
    }
}

/// <summary>
/// Adapter provider for Office documents (.docx, .xlsx, .pptx, .odt) using headless LibreOffice
/// (<c>soffice.exe</c>) to convert into a temporary PDF wrapped by <see cref="PdfSourceProvider"/>.
/// </summary>
public sealed class OfficeSourceProvider : IPrintSourceProvider
{
    private static readonly string[] Extensions = [".docx", ".xlsx", ".pptx", ".odt"];
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private readonly PdfSourceProvider _pdfProvider;
    private readonly IAppLogger? _logger;
    private readonly string? _sofficeExePath;

    public OfficeSourceProvider(PdfSourceProvider? pdfProvider = null, IAppLogger? logger = null)
    {
        _pdfProvider = pdfProvider ?? new PdfSourceProvider(logger);
        _logger = logger;
        _sofficeExePath = DetectLibreOffice(_logger);

        if (_sofficeExePath != null)
        {
            IsAvailable = true;
            AvailabilityNote = $"LibreOffice headless Office adapter ready ({_sofficeExePath}).";
        }
        else
        {
            IsAvailable = false;
            AvailabilityNote =
                "LibreOffice (soffice.exe) was not found on PATH or in Program Files. " +
                "Install LibreOffice (https://www.libreoffice.org/) to enable direct .docx, .xlsx, .pptx, and .odt printing.";
        }
    }

    public OfficeSourceProvider(IAppLogger? logger, PdfSourceProvider? pdfProvider = null)
        : this(pdfProvider, logger)
    {
    }

    public string Name => "Office Documents";
    public SourceKind Kind => SourceKind.Office;
    public IReadOnlyList<string> SupportedExtensions => Extensions;
    public bool IsAvailable { get; }
    public string? AvailabilityNote { get; }

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExtensionSet.Contains(ext);
    }

    public async Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsAvailable || _sofficeExePath == null)
            throw new NotSupportedException(AvailabilityNote ?? "LibreOffice Office adapter is unavailable.");

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Office document not found: '{fullPath}'.", fullPath);

        string tempDir = ExternalAdapterHelper.CreateTempWorkDir("office");
        string tempProfileDir = Path.Combine(tempDir, "lo-profile");
        Directory.CreateDirectory(tempProfileDir);

        try
        {
            string profileUri = new Uri(tempProfileDir).AbsoluteUri;
            var args = new[]
            {
                "--headless",
                "--norestore",
                "--invisible",
                $"-env:UserInstallation={profileUri}",
                "--convert-to",
                "pdf",
                "--outdir",
                tempDir,
                fullPath
            };

            var result = await ExternalAdapterHelper.RunProcessAsync(
                _sofficeExePath,
                args,
                TimeSpan.FromSeconds(90),
                ct,
                _logger).ConfigureAwait(false);

            string expectedPdf = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(fullPath) + ".pdf");
            string? actualPdf = File.Exists(expectedPdf)
                ? expectedPdf
                : Directory.EnumerateFiles(tempDir, "*.pdf").FirstOrDefault();

            if (actualPdf == null || new FileInfo(actualPdf).Length == 0)
            {
                throw new InvalidOperationException(
                    $"LibreOffice failed to convert '{Path.GetFileName(fullPath)}' to PDF (exit {result.ExitCode}). {result.Stderr}".Trim());
            }

            IDocumentSource pdfSource = await _pdfProvider.OpenAsync(actualPdf, ct).ConfigureAwait(false);
            _logger?.LogInfo("OfficeSourceProvider", $"Converted '{Path.GetFileName(fullPath)}' via LibreOffice ({pdfSource.PageCount} page(s)).");
            return new TempConvertedDocumentSource(fullPath, SourceKind.Office, pdfSource, tempDir, _logger);
        }
        catch
        {
            ExternalAdapterHelper.TryDeleteDirectory(tempDir, _logger);
            throw;
        }
    }

    private static string? DetectLibreOffice(IAppLogger? logger)
    {
        try
        {
            string[] candidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LibreOffice", "program", "soffice.exe")
            ];

            string? found = candidates.FirstOrDefault(File.Exists);
            if (found != null)
                return found;

            found = ExternalAdapterHelper.FindOnRegistryAppPaths("soffice.exe", logger);
            if (found != null)
                return found;

            return ExternalAdapterHelper.FindOnPath("soffice.exe", logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("OfficeSourceProvider", "Error probing LibreOffice availability.", ex);
            return null;
        }
    }
}

/// <summary>
/// Native WPF document source provider for XPS / OpenXPS files (.xps, .oxps) using
/// <see cref="XpsDocument"/> and <see cref="DocumentPaginator"/> on a dedicated STA thread.
/// </summary>
public sealed class XpsSourceProvider : IPrintSourceProvider
{
    private static readonly string[] Extensions = [".xps", ".oxps"];
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private readonly IAppLogger? _logger;

    public XpsSourceProvider(IAppLogger? logger = null)
    {
        _logger = logger;
    }

    public string Name => "XPS Documents";
    public SourceKind Kind => SourceKind.Xps;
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

    public async Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"XPS file not found: '{fullPath}'.", fullPath);

        var source = await XpsDocumentSource.OpenAsync(fullPath, _logger, ct).ConfigureAwait(false);
        _logger?.LogInfo("XpsSourceProvider", $"Opened '{Path.GetFileName(fullPath)}' ({source.PageCount} page(s)).");
        return source;
    }

    private sealed class XpsDocumentSource : IDocumentSource
    {
        private readonly string _filePath;
        private readonly IReadOnlyList<PageSizePoints> _pageSizes;
        private readonly IAppLogger? _logger;
        private readonly Thread _staThread;
        private readonly Dispatcher _staDispatcher;
        private XpsDocument? _xpsDocument;
        private DocumentPaginator? _paginator;
        private volatile bool _disposed;

        private XpsDocumentSource(
            string filePath,
            IReadOnlyList<PageSizePoints> pageSizes,
            Thread staThread,
            Dispatcher staDispatcher,
            XpsDocument xpsDocument,
            DocumentPaginator paginator,
            IAppLogger? logger)
        {
            Id = Guid.NewGuid().ToString("N");
            _filePath = filePath;
            _pageSizes = pageSizes;
            _staThread = staThread;
            _staDispatcher = staDispatcher;
            _xpsDocument = xpsDocument;
            _paginator = paginator;
            _logger = logger;
            DisplayName = Path.GetFileName(filePath);
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string? SourcePath => _filePath;
        public SourceKind Kind => SourceKind.Xps;
        public int PageCount => _pageSizes.Count;

        public static async Task<XpsDocumentSource> OpenAsync(string fullPath, IAppLogger? logger, CancellationToken ct)
        {
            var readyTcs = new TaskCompletionSource<(Thread Thread, Dispatcher Dispatcher)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var staThread = new Thread(() =>
            {
                try
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    readyTcs.TrySetResult((Thread.CurrentThread, dispatcher));
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    readyTcs.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = $"Printem.XpsSta.{Path.GetFileName(fullPath)}"
            };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            (Thread thread, Dispatcher dispatcher) = await readyTcs.Task.ConfigureAwait(false);

            try
            {
                return await dispatcher.InvokeAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();

                    XpsDocument xpsDoc;
                    try
                    {
                        xpsDoc = new XpsDocument(fullPath, FileAccess.Read);
                    }
                    catch (Exception ex) when (Path.GetExtension(fullPath).Equals(".oxps", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException(
                            $"Could not open OpenXPS file '{Path.GetFileName(fullPath)}' natively in WPF. Convert it to .xps or .pdf first.",
                            ex);
                    }

                    try
                    {
                        FixedDocumentSequence? seq = xpsDoc.GetFixedDocumentSequence();
                        if (seq == null)
                            throw new InvalidDataException($"XPS '{Path.GetFileName(fullPath)}' contains no fixed document sequence.");

                        DocumentPaginator paginator = seq.DocumentPaginator;
                        paginator.ComputePageCount();

                        int count = paginator.PageCount;
                        if (count <= 0)
                            throw new InvalidDataException($"XPS '{Path.GetFileName(fullPath)}' contains no pages.");

                        var sizes = new List<PageSizePoints>(count);
                        for (int i = 0; i < count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            using DocumentPage docPage = paginator.GetPage(i);
                            double wPt = docPage.Size.Width > 0 ? docPage.Size.Width * 72.0 / 96.0 : 595.28;
                            double hPt = docPage.Size.Height > 0 ? docPage.Size.Height * 72.0 / 96.0 : 841.89;
                            sizes.Add(new PageSizePoints(wPt, hPt));
                        }

                        return new XpsDocumentSource(fullPath, sizes, thread, dispatcher, xpsDoc, paginator, logger);
                    }
                    catch
                    {
                        xpsDoc.Close();
                        throw;
                    }
                }, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
            }
            catch
            {
                dispatcher.InvokeShutdown();
                throw;
            }
        }

        public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pageSizes.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pageSizes.Count - 1}.");

            return Task.FromResult(_pageSizes[pageIndex]);
        }

        public async Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pageSizes.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pageSizes.Count - 1}.");

            int clampedDpi = Math.Clamp(dpi, 36, 1200);

            return await _staDispatcher.InvokeAsync<BitmapSource>(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed || _paginator == null, this);
                ct.ThrowIfCancellationRequested();

                using DocumentPage docPage = _paginator.GetPage(pageIndex);
                Size sizeDip = docPage.Size;
                if (sizeDip.Width <= 0 || sizeDip.Height <= 0)
                {
                    PageSizePoints pt = _pageSizes[pageIndex];
                    sizeDip = new Size(pt.WidthPt * 96.0 / 72.0, pt.HeightPt * 96.0 / 72.0);
                }

                int pixelW = Math.Max(16, (int)Math.Round(sizeDip.Width * clampedDpi / 96.0));
                int pixelH = Math.Max(16, (int)Math.Round(sizeDip.Height * clampedDpi / 96.0));

                var bg = new DrawingVisual();
                using (DrawingContext dc = bg.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, sizeDip.Width, sizeDip.Height));
                }

                var rtb = new RenderTargetBitmap(pixelW, pixelH, clampedDpi, clampedDpi, PixelFormats.Pbgra32);
                rtb.Render(bg);
                if (docPage.Visual != null)
                    rtb.Render(docPage.Visual);
                rtb.Freeze();
                return rtb;
            }, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                await _staDispatcher.InvokeAsync(() =>
                {
                    _paginator = null;
                    _xpsDocument?.Close();
                    _xpsDocument = null;
                }).Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("XpsSourceProvider", $"Error closing XPS document '{DisplayName}'.", ex);
            }
            finally
            {
                _staDispatcher.InvokeShutdown();
            }
        }
    }
}

internal sealed class TempConvertedDocumentSource : IDocumentSource
{
    private readonly string _originalPath;
    private readonly IDocumentSource _inner;
    private readonly string _tempDir;
    private readonly IAppLogger? _logger;
    private volatile bool _disposed;

    public TempConvertedDocumentSource(
        string originalPath,
        SourceKind kind,
        IDocumentSource inner,
        string tempDir,
        IAppLogger? logger)
    {
        Id = Guid.NewGuid().ToString("N");
        _originalPath = originalPath;
        Kind = kind;
        _inner = inner;
        _tempDir = tempDir;
        _logger = logger;
        DisplayName = Path.GetFileName(originalPath);
    }

    public string Id { get; }
    public string DisplayName { get; }
    public string? SourcePath => _originalPath;
    public SourceKind Kind { get; }
    public int PageCount => _inner.PageCount;

    public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inner.GetPageSizeAsync(pageIndex, ct);
    }

    public Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inner.RenderPageAsync(pageIndex, dpi, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("ExternalAdapter", $"Error disposing inner converted source for '{DisplayName}'.", ex);
        }
        finally
        {
            ExternalAdapterHelper.TryDeleteDirectory(_tempDir, _logger);
        }
    }
}

internal static class ExternalAdapterHelper
{
    public static string CreateTempWorkDir(string prefix)
    {
        string dir = Path.Combine(
            Path.GetTempPath(),
            "Printem",
            $"{prefix}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryDeleteDirectory(string path, IAppLogger? logger)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("ExternalAdapter", $"Failed to clean up temp directory '{path}'.", ex);
        }
    }

    public static string? FindOnPath(string exeName, IAppLogger? logger)
    {
        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnv))
                return null;

            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir))
                    continue;

                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("ExternalAdapter", $"Failed searching PATH for '{exeName}'.", ex);
        }

        return null;
    }

    public static string? FindOnRegistryAppPaths(string exeName, IAppLogger? logger)
    {
        string subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
        try
        {
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                using var key = root.OpenSubKey(subKey);
                if (key?.GetValue(null) is string val)
                {
                    string cleaned = val.Trim().Trim('"');
                    if (File.Exists(cleaned))
                        return cleaned;
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("ExternalAdapter", $"Failed querying App Paths for '{exeName}'.", ex);
        }

        return null;
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        IAppLogger? logger)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{fileName}'.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process, logger);
            if (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                throw new TimeoutException($"Process '{Path.GetFileName(fileName)}' timed out after {timeout.TotalSeconds:F0}s.");
            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, stdout, stderr);
    }

    private static void TryKillProcessTree(Process process, IAppLogger? logger)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("ExternalAdapter", "Failed to kill timed-out/cancelled converter process.", ex);
        }
    }
}
