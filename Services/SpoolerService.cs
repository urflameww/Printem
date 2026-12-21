using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Printing;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Xps;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Printem.Core;
using PrintJobSettings = Printem.Core.PrintJobSettings;

namespace Printem.Services;

/// <summary>
/// Windows print spooler and PDF export service with streaming per-sheet
/// rendering, native driver PrintTicket/DEVMODE integration, and single
/// per-job STA worker PDF export.
/// </summary>
public sealed class SpoolerService : ISpoolerService
{
    private const double DipPerInch = 96.0;
    private const double MmPerInch = 25.4;

    private readonly IRasterPipeline _rasterPipeline;
    private readonly IImpositionEngine _impositionEngine;
    private readonly IAppLogger _logger;

    private readonly object _ticketLock = new();
    private readonly Dictionary<string, PrintTicket> _driverTickets = new(StringComparer.OrdinalIgnoreCase);

    public SpoolerService(
        IRasterPipeline rasterPipeline,
        IImpositionEngine impositionEngine,
        IAppLogger logger)
    {
        _rasterPipeline = rasterPipeline ?? throw new ArgumentNullException(nameof(rasterPipeline));
        _impositionEngine = impositionEngine ?? throw new ArgumentNullException(nameof(impositionEngine));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<string> GetPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            var queues = server.GetPrintQueues(new[]
            {
                EnumeratedPrintQueueTypes.Local,
                EnumeratedPrintQueueTypes.Connections
            });

            var result = new List<string>();
            foreach (PrintQueue pq in queues)
            {
                try
                {
                    result.Add(pq.FullName);
                }
                finally
                {
                    pq.Dispose();
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spooler", "Failed to enumerate Windows printers.", ex);
            return Array.Empty<string>();
        }
    }

    public string GetDefaultPrinterName()
    {
        try
        {
            using var server = new LocalPrintServer();
            try
            {
                using PrintQueue defQueue = server.DefaultPrintQueue;
                if (!string.IsNullOrWhiteSpace(defQueue?.FullName))
                {
                    return defQueue.FullName;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Spooler", "DefaultPrintQueue lookup failed; falling back to first enumerated printer.", ex);
            }

            var queues = server.GetPrintQueues(new[]
            {
                EnumeratedPrintQueueTypes.Local,
                EnumeratedPrintQueueTypes.Connections
            });

            foreach (PrintQueue pq in queues)
            {
                try
                {
                    string fallbackName = pq.FullName;
                    _logger.LogInfo("Spooler", $"Using first available printer as default: '{fallbackName}'.");
                    return fallbackName;
                }
                finally
                {
                    pq.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spooler", "Failed to resolve default or fallback printer.", ex);
        }

        return string.Empty;
    }

    public Task<PrinterMediaBounds> GetPaperBoundsAsync(
        string printerName,
        PrintJobSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ct.ThrowIfCancellationRequested();

        return Task.Run(() => QueryPaperBounds(printerName, settings, ct), ct);
    }

    private PrinterMediaBounds QueryPaperBounds(
        string printerName,
        PrintJobSettings settings,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Size fallbackSize = GetFallbackPaperSizeDip(settings.Imposition.PaperSizeName);
        var fallbackArea = new Rect(
            13.0,
            12.0,
            Math.Max(10.0, fallbackSize.Width - 26.0),
            Math.Max(10.0, fallbackSize.Height - 31.0));

        if (string.IsNullOrWhiteSpace(printerName))
        {
            return new PrinterMediaBounds(
                string.Empty,
                fallbackSize,
                fallbackArea,
                UsedDriverCapabilities: false,
                FallbackReason: "No printer selected.");
        }

        try
        {
            using var server = new LocalPrintServer();
            using PrintQueue? queue = FindPrintQueue(server, printerName);
            if (queue == null)
            {
                string reason = $"Printer '{printerName}' not found.";
                _logger.LogWarning("Spooler", reason);
                return new PrinterMediaBounds(
                    printerName,
                    fallbackSize,
                    fallbackArea,
                    UsedDriverCapabilities: false,
                    FallbackReason: reason);
            }

            PrintTicket ticket = BuildPrintTicket(queue, settings);
            PrintCapabilities caps = queue.GetPrintCapabilities(ticket);

            Size pageSize = fallbackSize;
            bool hasSize = caps.OrientedPageMediaWidth is double w &&
                           caps.OrientedPageMediaHeight is double h &&
                           w > 100.0 && h > 100.0;
            if (hasSize)
            {
                pageSize = new Size(caps.OrientedPageMediaWidth!.Value, caps.OrientedPageMediaHeight!.Value);
            }

            if (caps.PageImageableArea != null &&
                caps.PageImageableArea.ExtentWidth > 50.0 &&
                caps.PageImageableArea.ExtentHeight > 50.0)
            {
                var area = caps.PageImageableArea;
                var rect = new Rect(area.OriginWidth, area.OriginHeight, area.ExtentWidth, area.ExtentHeight);
                return new PrinterMediaBounds(
                    queue.FullName,
                    pageSize,
                    rect,
                    UsedDriverCapabilities: true,
                    FallbackReason: null);
            }

            const string missingAreaReason = "Driver did not report a valid PageImageableArea.";
            _logger.LogWarning("Spooler", $"{queue.FullName}: {missingAreaReason}");
            return new PrinterMediaBounds(
                queue.FullName,
                pageSize,
                fallbackArea,
                UsedDriverCapabilities: false,
                FallbackReason: missingAreaReason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spooler", $"Failed querying PrintCapabilities for '{printerName}'.", ex);
            return new PrinterMediaBounds(
                printerName,
                fallbackSize,
                fallbackArea,
                UsedDriverCapabilities: false,
                FallbackReason: ex.Message);
        }
    }

    public bool ShowDriverPreferences(
        IntPtr ownerHwnd,
        string printerName,
        PrintJobSettings settings,
        out PrintJobSettings updatedSettings,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        updatedSettings = settings;
        error = null;

        if (string.IsNullOrWhiteSpace(printerName))
        {
            error = "No printer selected.";
            return false;
        }

        try
        {
            PrintTicket baseTicket;
            using (var server = new LocalPrintServer())
            using (PrintQueue? queue = FindPrintQueue(server, printerName))
            {
                if (queue == null)
                {
                    error = $"Printer '{printerName}' could not be opened.";
                    _logger.LogError("Spooler", error);
                    return false;
                }
                baseTicket = BuildPrintTicket(queue, settings);
            }

            if (!WinSpoolInterop.ShowPrinterPreferences(
                    ownerHwnd,
                    printerName,
                    baseTicket,
                    out PrintTicket? driverTicket,
                    out error))
            {
                if (!string.IsNullOrWhiteSpace(error))
                {
                    _logger.LogError("Spooler", $"ShowDriverPreferences failed for '{printerName}': {error}");
                }
                return false;
            }

            if (driverTicket == null)
            {
                error = "Driver returned an empty PrintTicket.";
                _logger.LogError("Spooler", error);
                return false;
            }

            lock (_ticketLock)
            {
                _driverTickets[printerName] = driverTicket.Clone();
            }

            updatedSettings = MergeTicketIntoSettings(settings, driverTicket);
            _logger.LogInfo("Spooler", $"Updated driver preferences for '{printerName}'.");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError("Spooler", $"ShowDriverPreferences exception for '{printerName}'.", ex);
            return false;
        }
    }

    public async Task PrintAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(pageIndices);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(progress);

        if (pageIndices.Count == 0)
        {
            throw new ArgumentException("No pages selected to print.", nameof(pageIndices));
        }

        if (string.IsNullOrWhiteSpace(settings.PrinterName))
        {
            throw new InvalidOperationException("No target printer selected.");
        }

        ct.ThrowIfCancellationRequested();

        PrinterMediaBounds bounds = await GetPaperBoundsAsync(settings.PrinterName, settings, ct);
        byte[]? lut = settings.Raster.ConvertDarkSlides
            ? _rasterPipeline.BuildLut(settings.Raster)
            : null;

        int perSheet = ImpositionEngine.NormalizePagesPerSheet(settings.Imposition.PagesPerSheet);
        int totalSheets = (pageIndices.Count + perSheet - 1) / perSheet;
        progress.Report((0, totalSheets, $"Preparing {totalSheets} sheet(s) for {settings.PrinterName}..."));
        _logger.LogInfo("Spooler", $"Starting streaming print job: {pageIndices.Count} page(s), {totalSheets} sheet(s) -> '{settings.PrinterName}' at {settings.QualityDpi} DPI.");

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA &&
            SynchronizationContext.Current is DispatcherSynchronizationContext)
        {
            await SpoolOnCurrentStaAsync(source, pageIndices, settings, bounds, lut, progress, ct);
        }
        else
        {
            await SpoolOnDedicatedStaAsync(source, pageIndices, settings, bounds, lut, progress, ct);
        }
    }

    private async Task SpoolOnCurrentStaAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        PrinterMediaBounds bounds,
        byte[]? lut,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct)
    {
        using var server = new LocalPrintServer();
        using PrintQueue queue = FindPrintQueue(server, settings.PrinterName)
            ?? throw new InvalidOperationException($"Printer '{settings.PrinterName}' is unavailable.");

        PrintTicket ticket = BuildPrintTicket(queue, settings);
        using var paginator = new StreamingSlidesPaginator(
            source,
            pageIndices,
            settings,
            bounds.PageSizeDip,
            bounds.ImageableAreaDip,
            _rasterPipeline,
            _impositionEngine,
            _logger,
            lut,
            progress,
            ct);

        XpsDocumentWriter writer = PrintQueue.CreateXpsDocumentWriter(queue);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;

        writer.WritingProgressChanged += (_, args) =>
        {
            if (paginator.PageCount > 0)
            {
                int current = Math.Clamp(args.Number, 0, paginator.PageCount);
                progress.Report((current, paginator.PageCount,
                    $"Spooling sheet {current} / {paginator.PageCount} to {queue.FullName}..."));
            }
        };

        writer.WritingCompleted += (_, args) =>
        {
            if (args.Error != null)
            {
                tcs.TrySetException(args.Error);
            }
            else if (args.Cancelled)
            {
                tcs.TrySetCanceled(ct.IsCancellationRequested ? ct : CancellationToken.None);
            }
            else
            {
                tcs.TrySetResult(true);
            }
        };

        using CancellationTokenRegistration cancelReg = ct.Register(() =>
        {
            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    writer.CancelAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Spooler", "writer.CancelAsync() raised an error during cancellation.", ex);
                }
            });
        });

        writer.WriteAsync(paginator, ticket);
        await tcs.Task;

        progress.Report((paginator.PageCount, paginator.PageCount,
            $"Printed {paginator.PageCount} sheet(s) to {queue.FullName}."));
        _logger.LogInfo("Spooler", $"Completed print job ({paginator.PageCount} sheet(s)) on '{queue.FullName}'.");
    }

    private Task SpoolOnDedicatedStaAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        PrinterMediaBounds bounds,
        byte[]? lut,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct)
    {
        var outerTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var staThread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

                dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await SpoolOnCurrentStaAsync(source, pageIndices, settings, bounds, lut, progress, ct);
                        outerTcs.TrySetResult(true);
                    }
                    catch (OperationCanceledException oce)
                    {
                        outerTcs.TrySetCanceled(oce.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        outerTcs.TrySetException(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }
                });

                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                outerTcs.TrySetException(ex);
            }
        });

        staThread.IsBackground = true;
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        return outerTcs.Task;
    }

    public async Task ExportPdfAsync(
        IDocumentSource source,
        IReadOnlyList<int> pageIndices,
        PrintJobSettings settings,
        string outputPath,
        IProgress<(int Current, int Total, string Message)> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(pageIndices);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(progress);

        if (pageIndices.Count == 0)
        {
            throw new ArgumentException("No pages selected to export.", nameof(pageIndices));
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
        }

        ct.ThrowIfCancellationRequested();

        PrinterMediaBounds bounds = await GetPaperBoundsAsync(settings.PrinterName, settings, ct);
        byte[]? lut = settings.Raster.ConvertDarkSlides
            ? _rasterPipeline.BuildLut(settings.Raster)
            : null;

        int perSheet = ImpositionEngine.NormalizePagesPerSheet(settings.Imposition.PagesPerSheet);
        int totalSheets = (pageIndices.Count + perSheet - 1) / perSheet;
        int exportDpi = Math.Clamp(settings.QualityDpi, 72, 300);
        double scale = exportDpi / DipPerInch;
        int sheetPxW = Math.Max(200, (int)Math.Round(bounds.PageSizeDip.Width * scale));
        int sheetPxH = Math.Max(200, (int)Math.Round(bounds.PageSizeDip.Height * scale));
        PageSize pdfSharpSize = MapToPdfSharpPageSize(settings.Imposition.PaperSizeName);

        string fullOutPath = Path.GetFullPath(outputPath);
        string outDir = Path.GetDirectoryName(fullOutPath) ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(outDir);
        string tempPath = Path.Combine(outDir, $".{Path.GetFileName(fullOutPath)}.{Guid.NewGuid():N}.tmp");

        _logger.LogInfo("PdfExport", $"Starting PDF export: {pageIndices.Count} page(s), {totalSheets} sheet(s) -> '{fullOutPath}' ({exportDpi} DPI).");

        using var workQueue = new BlockingCollection<SheetRenderRequest>();
        Thread staWorker = StartSingleStaComposeWorker(
            workQueue,
            bounds.PageSizeDip,
            bounds.ImageableAreaDip,
            settings.Imposition,
            sheetPxW,
            sheetPxH,
            exportDpi,
            ct);

        try
        {
            using var outDoc = new PdfDocument();

            for (int sheetIdx = 0; sheetIdx < totalSheets; sheetIdx++)
            {
                ct.ThrowIfCancellationRequested();

                int start = sheetIdx * perSheet;
                int end = Math.Min(pageIndices.Count, start + perSheet);
                var slides = new List<BitmapSource>(end - start);

                for (int i = start; i < end; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    BitmapSource raw = await source.RenderPageAsync(pageIndices[i], settings.QualityDpi, ct);
                    slides.Add(_rasterPipeline.Process(raw, settings.Raster, lut));
                }

                bool isBackSide = settings.TwoSided && (sheetIdx % 2 == 1);
                var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                workQueue.Add(new SheetRenderRequest(slides, isBackSide, tcs), ct);

                byte[] pngBytes = await tcs.Task.WaitAsync(ct);

                PdfPage pdfPage = outDoc.AddPage();
                pdfPage.Size = pdfSharpSize;
                using XGraphics gfx = XGraphics.FromPdfPage(pdfPage);
                using var ms = new MemoryStream(pngBytes, 0, pngBytes.Length, writable: false, publiclyVisible: true);
                using XImage xImg = XImage.FromStream(ms);
                gfx.DrawImage(xImg, 0, 0, pdfPage.Width.Point, pdfPage.Height.Point);

                int done = sheetIdx + 1;
                progress.Report((done, totalSheets, $"Exported sheet {done} / {totalSheets}..."));
            }

            ct.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                outDoc.Save(tempPath);
                ct.ThrowIfCancellationRequested();
                File.Move(tempPath, fullOutPath, overwrite: true);
            }, ct);

            _logger.LogInfo("PdfExport", $"Completed PDF export to '{fullOutPath}'.");
        }
        finally
        {
            workQueue.CompleteAdding();
            if (!staWorker.Join(TimeSpan.FromSeconds(5)))
            {
                _logger.LogWarning("PdfExport", "STA compose worker did not exit within 5 seconds.");
            }

            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("PdfExport", $"Failed to clean up temporary file '{tempPath}'.", ex);
                }
            }
        }
    }

    private Thread StartSingleStaComposeWorker(
        BlockingCollection<SheetRenderRequest> workQueue,
        Size pageSizeDip,
        Rect imageableAreaDip,
        ImpositionSettings imposition,
        int sheetPxW,
        int sheetPxH,
        int exportDpi,
        CancellationToken ct)
    {
        var thread = new Thread(() =>
        {
            foreach (SheetRenderRequest req in workQueue.GetConsumingEnumerable())
            {
                if (ct.IsCancellationRequested)
                {
                    req.Completion.TrySetCanceled(ct);
                    continue;
                }

                try
                {
                    DrawingVisual visual = _impositionEngine.ComposeSheet(
                        req.Slides,
                        pageSizeDip,
                        imageableAreaDip,
                        imposition,
                        req.IsBackSide,
                        showGuides: false);

                    var rtb = new RenderTargetBitmap(sheetPxW, sheetPxH, exportDpi, exportDpi, PixelFormats.Pbgra32);
                    rtb.Render(visual);

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    req.Completion.TrySetResult(ms.ToArray());
                }
                catch (Exception ex)
                {
                    req.Completion.TrySetException(ex);
                }
            }
        });

        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    private PrintTicket BuildPrintTicket(PrintQueue queue, PrintJobSettings settings)
    {
        PrintTicket ticket;
        lock (_ticketLock)
        {
            if (_driverTickets.TryGetValue(queue.FullName, out PrintTicket? cached))
            {
                ticket = cached.Clone();
            }
            else
            {
                ticket = CloneDefaultTicketSafe(queue);
            }
        }

        ticket.PageMediaSize = new PageMediaSize(MapToPageMediaSizeName(settings.Imposition.PaperSizeName));
        ticket.PageOrientation = System.Printing.PageOrientation.Portrait;
        ticket.CopyCount = Math.Clamp(settings.Copies, 1, 999);
        ticket.OutputColor = settings.BlackAndWhite ? OutputColor.Monochrome : OutputColor.Color;
        ticket.Duplexing = settings.TwoSided
            ? (settings.DuplexEdge == DuplexEdge.ShortEdge ? Duplexing.TwoSidedShortEdge : Duplexing.TwoSidedLongEdge)
            : Duplexing.OneSided;

        return ticket;
    }

    private PrintTicket CloneDefaultTicketSafe(PrintQueue queue)
    {
        try
        {
            return queue.DefaultPrintTicket?.Clone() ?? new PrintTicket();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Spooler", $"DefaultPrintTicket unavailable for '{queue.FullName}'; using blank PrintTicket.", ex);
            return new PrintTicket();
        }
    }

    private static PrintJobSettings MergeTicketIntoSettings(PrintJobSettings settings, PrintTicket ticket)
    {
        bool bw = ticket.OutputColor == OutputColor.Monochrome
            ? true
            : ticket.OutputColor == OutputColor.Color
                ? false
                : settings.BlackAndWhite;

        int copies = ticket.CopyCount is int c && c >= 1 ? c : settings.Copies;

        bool twoSided = settings.TwoSided;
        DuplexEdge duplexEdge = settings.DuplexEdge;
        if (ticket.Duplexing == Duplexing.OneSided)
        {
            twoSided = false;
        }
        else if (ticket.Duplexing == Duplexing.TwoSidedLongEdge)
        {
            twoSided = true;
            duplexEdge = DuplexEdge.LongEdge;
        }
        else if (ticket.Duplexing == Duplexing.TwoSidedShortEdge)
        {
            twoSided = true;
            duplexEdge = DuplexEdge.ShortEdge;
        }

        string paperSize = ticket.PageMediaSize?.PageMediaSizeName switch
        {
            PageMediaSizeName.ISOA4 => "A4",
            PageMediaSizeName.NorthAmericaLetter => "Letter",
            PageMediaSizeName.ISOA5 => "A5",
            PageMediaSizeName.NorthAmericaLegal => "Legal",
            _ => settings.Imposition.PaperSizeName
        };

        return settings with
        {
            BlackAndWhite = bw,
            Copies = copies,
            TwoSided = twoSided,
            DuplexEdge = duplexEdge,
            Imposition = settings.Imposition with { PaperSizeName = paperSize }
        };
    }

    private static PrintQueue? FindPrintQueue(LocalPrintServer server, string printerName)
    {
        var queues = server.GetPrintQueues(new[]
        {
            EnumeratedPrintQueueTypes.Local,
            EnumeratedPrintQueueTypes.Connections
        });

        PrintQueue? match = null;
        foreach (PrintQueue pq in queues)
        {
            if (match == null && pq.FullName.Equals(printerName, StringComparison.OrdinalIgnoreCase))
            {
                match = pq;
            }
            else
            {
                pq.Dispose();
            }
        }
        return match;
    }

    private static PageMediaSizeName MapToPageMediaSizeName(string paperSizeName) =>
        paperSizeName?.Trim().ToUpperInvariant() switch
        {
            "LETTER" => PageMediaSizeName.NorthAmericaLetter,
            "A5" => PageMediaSizeName.ISOA5,
            "LEGAL" => PageMediaSizeName.NorthAmericaLegal,
            _ => PageMediaSizeName.ISOA4
        };

    private static PageSize MapToPdfSharpPageSize(string paperSizeName) =>
        paperSizeName?.Trim().ToUpperInvariant() switch
        {
            "LETTER" => PageSize.Letter,
            "A5" => PageSize.A5,
            "LEGAL" => PageSize.Legal,
            _ => PageSize.A4
        };

    private static Size GetFallbackPaperSizeDip(string paperSizeName) =>
        paperSizeName?.Trim().ToUpperInvariant() switch
        {
            "LETTER" => new Size(8.5 * DipPerInch, 11.0 * DipPerInch),
            "A5" => new Size(148.0 / MmPerInch * DipPerInch, 210.0 / MmPerInch * DipPerInch),
            "LEGAL" => new Size(8.5 * DipPerInch, 14.0 * DipPerInch),
            _ => new Size(210.0 / MmPerInch * DipPerInch, 297.0 / MmPerInch * DipPerInch)
        };

    private sealed record SheetRenderRequest(
        IReadOnlyList<BitmapSource> Slides,
        bool IsBackSide,
        TaskCompletionSource<byte[]> Completion);

    /// <summary>
    /// On-demand streaming paginator with bounded 1-sheet lookahead so high-DPI
    /// jobs never hold all rendered slide bitmaps in memory simultaneously.
    /// </summary>
    private sealed class StreamingSlidesPaginator : DocumentPaginator, IDisposable
    {
        private readonly IDocumentSource _source;
        private readonly IReadOnlyList<int> _pageIndices;
        private readonly PrintJobSettings _settings;
        private readonly Rect _imageableAreaDip;
        private readonly IRasterPipeline _rasterPipeline;
        private readonly IImpositionEngine _impositionEngine;
        private readonly IAppLogger _logger;
        private readonly byte[]? _lut;
        private readonly IProgress<(int Current, int Total, string Message)> _progress;
        private readonly CancellationToken _ct;
        private readonly int _perSheet;
        private Size _pageSizeDip;

        private int _prefetchedSheet = -1;
        private Task<IReadOnlyList<BitmapSource>>? _prefetchTask;

        public StreamingSlidesPaginator(
            IDocumentSource source,
            IReadOnlyList<int> pageIndices,
            PrintJobSettings settings,
            Size pageSizeDip,
            Rect imageableAreaDip,
            IRasterPipeline rasterPipeline,
            IImpositionEngine impositionEngine,
            IAppLogger logger,
            byte[]? lut,
            IProgress<(int Current, int Total, string Message)> progress,
            CancellationToken ct)
        {
            _source = source;
            _pageIndices = pageIndices;
            _settings = settings;
            _pageSizeDip = pageSizeDip;
            _imageableAreaDip = imageableAreaDip;
            _rasterPipeline = rasterPipeline;
            _impositionEngine = impositionEngine;
            _logger = logger;
            _lut = lut;
            _progress = progress;
            _ct = ct;
            _perSheet = ImpositionEngine.NormalizePagesPerSheet(settings.Imposition.PagesPerSheet);
        }

        public override bool IsPageCountValid => true;

        public override int PageCount =>
            _pageIndices.Count == 0 ? 0 : (_pageIndices.Count + _perSheet - 1) / _perSheet;

        public override Size PageSize
        {
            get => _pageSizeDip;
            set => _pageSizeDip = value;
        }

        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int pageNumber)
        {
            _ct.ThrowIfCancellationRequested();

            IReadOnlyList<BitmapSource> slides;
            if (_prefetchedSheet == pageNumber && _prefetchTask != null)
            {
                Task<IReadOnlyList<BitmapSource>> task = _prefetchTask;
                _prefetchTask = null;
                _prefetchedSheet = -1;
                slides = task.GetAwaiter().GetResult();
            }
            else
            {
                ObservePendingPrefetch();
                slides = Task.Run(() => RenderSheetSlidesAsync(pageNumber), _ct).GetAwaiter().GetResult();
            }

            // Bounded 1-sheet lookahead
            int nextSheet = pageNumber + 1;
            if (nextSheet < PageCount && !_ct.IsCancellationRequested)
            {
                _prefetchedSheet = nextSheet;
                _prefetchTask = Task.Run(() => RenderSheetSlidesAsync(nextSheet), _ct);
            }

            _progress.Report((pageNumber + 1, PageCount, $"Composing sheet {pageNumber + 1} / {PageCount}..."));

            bool isBackSide = _settings.TwoSided && (pageNumber % 2 == 1);
            DrawingVisual visual = _impositionEngine.ComposeSheet(
                slides,
                _pageSizeDip,
                _imageableAreaDip,
                _settings.Imposition,
                isBackSide,
                showGuides: false);

            var fullRect = new Rect(0, 0, _pageSizeDip.Width, _pageSizeDip.Height);
            return new DocumentPage(visual, _pageSizeDip, fullRect, _imageableAreaDip);
        }

        private async Task<IReadOnlyList<BitmapSource>> RenderSheetSlidesAsync(int sheetIndex)
        {
            int start = sheetIndex * _perSheet;
            int end = Math.Min(_pageIndices.Count, start + _perSheet);
            var slides = new List<BitmapSource>(end - start);

            for (int i = start; i < end; i++)
            {
                _ct.ThrowIfCancellationRequested();
                BitmapSource raw = await _source.RenderPageAsync(_pageIndices[i], _settings.QualityDpi, _ct)
                    .ConfigureAwait(false);
                slides.Add(_rasterPipeline.Process(raw, _settings.Raster, _lut));
            }

            return slides;
        }

        private void ObservePendingPrefetch()
        {
            if (_prefetchTask == null) return;

            Task<IReadOnlyList<BitmapSource>> pending = _prefetchTask;
            _prefetchTask = null;
            _prefetchedSheet = -1;

            _ = pending.ContinueWith(
                t =>
                {
                    if (t.IsFaulted && t.Exception != null)
                    {
                        _logger.LogWarning("Spooler", "Discarded prefetch sheet failed.", t.Exception.GetBaseException());
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            ObservePendingPrefetch();
        }
    }

    private static class WinSpoolInterop
    {
        private const int DM_OUT_BUFFER = 2;
        private const int DM_IN_PROMPT = 4;
        private const int DM_IN_BUFFER = 8;
        private const int IDOK = 1;
        private const int IDCANCEL = 2;

        [DllImport("winspool.drv", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern int DocumentProperties(
            IntPtr hwnd,
            IntPtr hPrinter,
            string pDeviceName,
            IntPtr pDevModeOutput,
            IntPtr pDevModeInput,
            int fMode);

        public static bool ShowPrinterPreferences(
            IntPtr hwnd,
            string printerName,
            PrintTicket currentTicket,
            out PrintTicket? updatedTicket,
            out string? error)
        {
            updatedTicket = null;
            error = null;

            if (!OpenPrinter(printerName, out IntPtr hPrinter, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"OpenPrinter failed ({err}): {new Win32Exception(err).Message}";
                return false;
            }

            IntPtr pIn = IntPtr.Zero;
            IntPtr pOut = IntPtr.Zero;

            try
            {
                using var converter = new PrintTicketConverter(printerName, PrintTicketConverter.MaxPrintSchemaVersion);
                byte[] devModeIn = converter.ConvertPrintTicketToDevMode(currentTicket, BaseDevModeType.UserDefault);

                int driverSize = DocumentProperties(hwnd, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (driverSize <= 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    error = $"DocumentProperties size query failed ({err}): {new Win32Exception(err).Message}";
                    return false;
                }

                int bufSize = Math.Max(driverSize, devModeIn.Length);
                pIn = Marshal.AllocHGlobal(bufSize);
                pOut = Marshal.AllocHGlobal(bufSize);
                Marshal.Copy(devModeIn, 0, pIn, devModeIn.Length);

                int result = DocumentProperties(
                    hwnd,
                    hPrinter,
                    printerName,
                    pOut,
                    pIn,
                    DM_IN_BUFFER | DM_OUT_BUFFER | DM_IN_PROMPT);

                if (result == IDOK)
                {
                    byte[] devModeOut = new byte[driverSize];
                    Marshal.Copy(pOut, devModeOut, 0, driverSize);
                    updatedTicket = converter.ConvertDevModeToPrintTicket(devModeOut);
                    return true;
                }

                if (result == IDCANCEL)
                {
                    return false;
                }

                int lastErr = Marshal.GetLastWin32Error();
                error = $"DocumentProperties returned {result} ({lastErr}): {new Win32Exception(lastErr).Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
                if (pOut != IntPtr.Zero) Marshal.FreeHGlobal(pOut);
                ClosePrinter(hPrinter);
            }
        }
    }
}
