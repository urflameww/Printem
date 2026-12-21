using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Document source provider for plain text, Markdown, logs, and source code files.
/// Paginates wrapped monospace text onto virtual A4-proportioned pages using WPF
/// <see cref="FormattedText"/> and <see cref="DrawingVisual"/> on an STA worker thread.
/// </summary>
public sealed class TextCodeSourceProvider : IPrintSourceProvider
{
    private static readonly string[] Extensions =
    [
        ".txt", ".md", ".markdown", ".cs", ".py", ".js", ".ts",
        ".json", ".xml", ".yaml", ".yml", ".cpp", ".h", ".java",
        ".rs", ".go", ".sql", ".csv", ".log"
    ];

    private static readonly HashSet<string> ExtensionSet =
        new(Extensions, StringComparer.OrdinalIgnoreCase);

    private readonly IAppLogger? _logger;

    public TextCodeSourceProvider(TextCodeRenderOptions? options = null, IAppLogger? logger = null)
    {
        Options = options ?? new TextCodeRenderOptions();
        _logger = logger;
    }

    public TextCodeSourceProvider(IAppLogger? logger, TextCodeRenderOptions? options = null)
        : this(options, logger)
    {
    }

    public TextCodeRenderOptions Options { get; set; }

    public string Name => "Text & Source Code";
    public SourceKind Kind => SourceKind.TextCode;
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
            throw new FileNotFoundException($"File not found: '{fullPath}'.", fullPath);

        string content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        TextCodeRenderOptions snapshotOptions = Options;

        var doc = await RunOnStaAsync(() => TextCodeDocumentSource.Create(fullPath, content, snapshotOptions), ct)
            .ConfigureAwait(false);

        _logger?.LogInfo("TextCodeSourceProvider", $"Opened '{Path.GetFileName(fullPath)}' ({doc.PageCount} page(s)).");
        return doc;
    }

    internal static Task<T> RunOnStaAsync<T>(Func<T> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                T result = action();
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
            Name = "Printem.TextCodeSta"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private sealed class TextCodeDocumentSource : IDocumentSource
    {
        private const double A4WidthPt = 210.0 / 25.4 * 72.0;   // 595.2756 pt
        private const double A4HeightPt = 297.0 / 25.4 * 72.0;  // 841.8898 pt
        private const double A4WidthDip = A4WidthPt * 96.0 / 72.0;
        private const double A4HeightDip = A4HeightPt * 96.0 / 72.0;
        private const double MarginDip = 40.0;

        private static readonly PageSizePoints A4PageSize = new(A4WidthPt, A4HeightPt);

        private static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas, Courier New");
        private static readonly Typeface MonoTypeface = new(MonoFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface HeaderTypeface = new(new FontFamily("Segoe UI, Arial"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static readonly Brush DefaultTextBrush = CreateFrozenBrush(30, 41, 59);
        private static readonly Brush MutedBrush = CreateFrozenBrush(100, 116, 139);
        private static readonly Brush DividerBrush = CreateFrozenBrush(203, 213, 225);
        private static readonly Brush GutterBgBrush = CreateFrozenBrush(248, 250, 252);
        private static readonly Brush CommentBrush = CreateFrozenBrush(5, 150, 105);
        private static readonly Brush StringBrush = CreateFrozenBrush(180, 83, 9);
        private static readonly Brush KeywordBrush = CreateFrozenBrush(29, 78, 216);
        private static readonly Brush NumberBrush = CreateFrozenBrush(124, 58, 237);

        private static readonly Pen DividerPen = CreateFrozenPen(DividerBrush, 0.75);

        private readonly string _filePath;
        private readonly string _extension;
        private readonly TextCodeRenderOptions _options;
        private readonly IReadOnlyList<IReadOnlyList<VisualLine>> _pages;
        private readonly double _fontSizeDip;
        private readonly double _lineHeightDip;
        private readonly double _gutterWidthDip;
        private volatile bool _disposed;

        private TextCodeDocumentSource(
            string filePath,
            string extension,
            TextCodeRenderOptions options,
            IReadOnlyList<IReadOnlyList<VisualLine>> pages,
            double fontSizeDip,
            double lineHeightDip,
            double gutterWidthDip)
        {
            Id = Guid.NewGuid().ToString("N");
            _filePath = filePath;
            _extension = extension;
            _options = options;
            _pages = pages;
            _fontSizeDip = fontSizeDip;
            _lineHeightDip = lineHeightDip;
            _gutterWidthDip = gutterWidthDip;
            DisplayName = Path.GetFileName(filePath);
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string? SourcePath => _filePath;
        public SourceKind Kind => SourceKind.TextCode;
        public int PageCount => _pages.Count;

        public static TextCodeDocumentSource Create(string fullPath, string content, TextCodeRenderOptions options)
        {
            string ext = Path.GetExtension(fullPath);
            double fontSizePt = Math.Clamp(options.FontSizePt, 6.0, 20.0);
            double fontSizeDip = fontSizePt * 96.0 / 72.0;
            double lineHeightDip = Math.Ceiling(fontSizeDip * 1.4);

            string[] rawLines = SplitNormalizedLines(content);
            int totalLines = rawLines.Length;
            int lineDigits = Math.Max(3, totalLines.ToString(CultureInfo.InvariantCulture).Length);

            var probeFt = new FormattedText(
                "MMMMMMMMMM",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                fontSizeDip,
                DefaultTextBrush,
                1.0);
            double charWidthDip = Math.Max(4.0, probeFt.Width / 10.0);

            double gutterWidthDip = options.ShowLineNumbers
                ? (lineDigits + 1.5) * charWidthDip + 12.0
                : 0.0;

            double headerDip = options.ShowHeaderFooter ? 26.0 : 0.0;
            double footerDip = options.ShowHeaderFooter ? 24.0 : 0.0;

            double contentWidthDip = Math.Max(120.0, A4WidthDip - (MarginDip * 2) - gutterWidthDip);
            double contentHeightDip = Math.Max(120.0, A4HeightDip - (MarginDip * 2) - headerDip - footerDip);

            int maxCharsPerLine = Math.Max(20, (int)Math.Floor(contentWidthDip / charWidthDip));
            int linesPerPage = Math.Max(1, (int)Math.Floor(contentHeightDip / lineHeightDip));

            List<VisualLine> visualLines = BuildVisualLines(rawLines, ext, maxCharsPerLine, options.SyntaxTint);

            var pages = new List<IReadOnlyList<VisualLine>>();
            for (int i = 0; i < visualLines.Count; i += linesPerPage)
            {
                int count = Math.Min(linesPerPage, visualLines.Count - i);
                pages.Add(visualLines.GetRange(i, count));
            }

            if (pages.Count == 0)
            {
                pages.Add([new VisualLine(1, string.Empty, Array.Empty<SyntaxSpan>())]);
            }

            return new TextCodeDocumentSource(
                fullPath,
                ext,
                options,
                pages,
                fontSizeDip,
                lineHeightDip,
                gutterWidthDip);
        }

        public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pages.Count - 1}.");

            return Task.FromResult(A4PageSize);
        }

        public Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            if ((uint)pageIndex >= (uint)_pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"Page index must be between 0 and {_pages.Count - 1}.");

            int clampedDpi = Math.Clamp(dpi, 36, 1200);
            IReadOnlyList<VisualLine> lines = _pages[pageIndex];
            int totalPages = _pages.Count;

            return RunOnStaAsync<BitmapSource>(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();

                int pixelW = Math.Max(64, (int)Math.Round(A4WidthPt / 72.0 * clampedDpi));
                int pixelH = Math.Max(64, (int)Math.Round(A4HeightPt / 72.0 * clampedDpi));
                double pixelsPerDip = Math.Max(1.0, clampedDpi / 96.0);

                var visual = new DrawingVisual();
                using (DrawingContext dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, A4WidthDip, A4HeightDip));

                    double topY = MarginDip;
                    double bottomY = A4HeightDip - MarginDip;

                    if (_options.ShowHeaderFooter)
                    {
                        var headerLeft = new FormattedText(
                            DisplayName,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            HeaderTypeface,
                            11.5,
                            DefaultTextBrush,
                            pixelsPerDip);

                        var headerRight = new FormattedText(
                            _extension.TrimStart('.').ToUpperInvariant(),
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            MonoTypeface,
                            10.0,
                            MutedBrush,
                            pixelsPerDip);

                        dc.DrawText(headerLeft, new Point(MarginDip, topY));
                        dc.DrawText(headerRight, new Point(A4WidthDip - MarginDip - headerRight.Width, topY + 1.5));
                        dc.DrawLine(DividerPen, new Point(MarginDip, topY + 19.0), new Point(A4WidthDip - MarginDip, topY + 19.0));

                        topY += 26.0;
                        bottomY -= 24.0;

                        dc.DrawLine(DividerPen, new Point(MarginDip, bottomY + 4.0), new Point(A4WidthDip - MarginDip, bottomY + 4.0));
                        var footerText = new FormattedText(
                            $"Page {pageIndex + 1} of {totalPages}",
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            HeaderTypeface,
                            10.0,
                            MutedBrush,
                            pixelsPerDip);
                        dc.DrawText(footerText, new Point(A4WidthDip - MarginDip - footerText.Width, bottomY + 8.0));
                    }

                    if (_options.ShowLineNumbers && _gutterWidthDip > 0)
                    {
                        double gutterHeight = Math.Max(0.0, bottomY - topY);
                        dc.DrawRectangle(
                            GutterBgBrush,
                            null,
                            new Rect(MarginDip, topY, _gutterWidthDip - 6.0, gutterHeight));
                        dc.DrawLine(
                            DividerPen,
                            new Point(MarginDip + _gutterWidthDip - 6.0, topY),
                            new Point(MarginDip + _gutterWidthDip - 6.0, bottomY));
                    }

                    double textStartX = MarginDip + _gutterWidthDip;
                    double y = topY + 2.0;

                    foreach (VisualLine vline in lines)
                    {
                        if (vline.LineNumber is int ln && _options.ShowLineNumbers && _gutterWidthDip > 0)
                        {
                            var numFt = new FormattedText(
                                ln.ToString(CultureInfo.InvariantCulture),
                                CultureInfo.InvariantCulture,
                                FlowDirection.LeftToRight,
                                MonoTypeface,
                                _fontSizeDip * 0.92,
                                MutedBrush,
                                pixelsPerDip);

                            double numX = MarginDip + _gutterWidthDip - 12.0 - numFt.Width;
                            dc.DrawText(numFt, new Point(Math.Max(MarginDip + 2.0, numX), y + (_fontSizeDip * 0.05)));
                        }

                        if (vline.Text.Length > 0)
                        {
                            var lineFt = new FormattedText(
                                vline.Text,
                                CultureInfo.InvariantCulture,
                                FlowDirection.LeftToRight,
                                MonoTypeface,
                                _fontSizeDip,
                                DefaultTextBrush,
                                pixelsPerDip);

                            if (_options.SyntaxTint && vline.Spans.Count > 0)
                            {
                                foreach (SyntaxSpan span in vline.Spans)
                                {
                                    if (span.Start >= 0 && span.Length > 0 && span.Start + span.Length <= vline.Text.Length)
                                        lineFt.SetForegroundBrush(span.Brush, span.Start, span.Length);
                                }
                            }

                            dc.DrawText(lineFt, new Point(textStartX, y));
                        }

                        y += _lineHeightDip;
                    }
                }

                var rtb = new RenderTargetBitmap(pixelW, pixelH, clampedDpi, clampedDpi, PixelFormats.Pbgra32);
                rtb.Render(visual);
                rtb.Freeze();
                return rtb;
            }, ct);
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }

        private static string[] SplitNormalizedLines(string content)
        {
            if (string.IsNullOrEmpty(content))
                return [string.Empty];

            string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            return normalized.Split('\n');
        }

        private static List<VisualLine> BuildVisualLines(
            string[] rawLines,
            string extension,
            int maxCharsPerLine,
            bool syntaxTint)
        {
            var result = new List<VisualLine>(rawLines.Length);
            bool inBlockComment = false;
            var lang = SyntaxRules.ForExtension(extension);

            for (int lineIdx = 0; lineIdx < rawLines.Length; lineIdx++)
            {
                string expanded = ExpandTabs(rawLines[lineIdx]);
                IReadOnlyList<SyntaxSpan> lineSpans = syntaxTint
                    ? TokenizeLine(expanded, lang, ref inBlockComment)
                    : Array.Empty<SyntaxSpan>();

                if (expanded.Length <= maxCharsPerLine)
                {
                    result.Add(new VisualLine(lineIdx + 1, expanded, lineSpans));
                    continue;
                }

                int offset = 0;
                bool isFirstSegment = true;
                while (offset < expanded.Length)
                {
                    int remaining = expanded.Length - offset;
                    int take = Math.Min(maxCharsPerLine, remaining);

                    if (remaining > maxCharsPerLine)
                    {
                        int minBreak = (int)(maxCharsPerLine * 0.65);
                        int lastSpace = expanded.LastIndexOf(' ', offset + take - 1, take - minBreak);
                        if (lastSpace > offset)
                            take = lastSpace - offset + 1;
                    }

                    string slice = expanded.Substring(offset, take);
                    IReadOnlyList<SyntaxSpan> sliceSpans = SliceSpans(lineSpans, offset, take);
                    result.Add(new VisualLine(isFirstSegment ? lineIdx + 1 : null, slice, sliceSpans));

                    offset += take;
                    isFirstSegment = false;
                }
            }

            return result;
        }

        private static string ExpandTabs(string line)
        {
            if (!line.Contains('\t'))
                return line;

            var sb = new StringBuilder(line.Length + 8);
            int col = 0;
            foreach (char ch in line)
            {
                if (ch == '\t')
                {
                    int spaces = 4 - (col % 4);
                    sb.Append(' ', spaces);
                    col += spaces;
                }
                else
                {
                    sb.Append(ch);
                    col++;
                }
            }
            return sb.ToString();
        }

        private static IReadOnlyList<SyntaxSpan> SliceSpans(IReadOnlyList<SyntaxSpan> spans, int offset, int length)
        {
            if (spans.Count == 0)
                return Array.Empty<SyntaxSpan>();

            int end = offset + length;
            List<SyntaxSpan>? sliced = null;

            foreach (var span in spans)
            {
                int spanEnd = span.Start + span.Length;
                int overlapStart = Math.Max(offset, span.Start);
                int overlapEnd = Math.Min(end, spanEnd);
                if (overlapEnd > overlapStart)
                {
                    sliced ??= new List<SyntaxSpan>();
                    sliced.Add(new SyntaxSpan(overlapStart - offset, overlapEnd - overlapStart, span.Brush));
                }
            }

            return sliced ?? (IReadOnlyList<SyntaxSpan>)Array.Empty<SyntaxSpan>();
        }

        private static IReadOnlyList<SyntaxSpan> TokenizeLine(string line, SyntaxRules rules, ref bool inBlockComment)
        {
            if (line.Length == 0)
                return Array.Empty<SyntaxSpan>();

            var spans = new List<SyntaxSpan>();
            int i = 0;

            if (rules.IsMarkdown && line.TrimStart().StartsWith('#'))
            {
                spans.Add(new SyntaxSpan(0, line.Length, KeywordBrush));
                return spans;
            }

            if (inBlockComment && rules.BlockCommentEnd != null)
            {
                int endIdx = line.IndexOf(rules.BlockCommentEnd, StringComparison.Ordinal);
                if (endIdx < 0)
                {
                    spans.Add(new SyntaxSpan(0, line.Length, CommentBrush));
                    return spans;
                }

                int commentLen = endIdx + rules.BlockCommentEnd.Length;
                spans.Add(new SyntaxSpan(0, commentLen, CommentBrush));
                inBlockComment = false;
                i = commentLen;
            }

            while (i < line.Length)
            {
                if (rules.LineCommentPrefix != null &&
                    line.AsSpan(i).StartsWith(rules.LineCommentPrefix, StringComparison.Ordinal))
                {
                    spans.Add(new SyntaxSpan(i, line.Length - i, CommentBrush));
                    break;
                }

                if (rules.BlockCommentStart != null &&
                    rules.BlockCommentEnd != null &&
                    line.AsSpan(i).StartsWith(rules.BlockCommentStart, StringComparison.Ordinal))
                {
                    int searchFrom = i + rules.BlockCommentStart.Length;
                    int closeIdx = line.IndexOf(rules.BlockCommentEnd, searchFrom, StringComparison.Ordinal);
                    if (closeIdx < 0)
                    {
                        spans.Add(new SyntaxSpan(i, line.Length - i, CommentBrush));
                        inBlockComment = true;
                        break;
                    }

                    int len = closeIdx + rules.BlockCommentEnd.Length - i;
                    spans.Add(new SyntaxSpan(i, len, CommentBrush));
                    i += len;
                    continue;
                }

                char c = line[i];

                if (rules.EnableStrings && (c == '"' || (c == '\'' && rules.SingleQuoteStrings)))
                {
                    int start = i;
                    i++;
                    while (i < line.Length)
                    {
                        if (line[i] == '\\' && i + 1 < line.Length)
                        {
                            i += 2;
                            continue;
                        }
                        if (line[i] == c)
                        {
                            i++;
                            break;
                        }
                        i++;
                    }
                    spans.Add(new SyntaxSpan(start, i - start, StringBrush));
                    continue;
                }

                if (char.IsDigit(c) && (i == 0 || !IsIdentChar(line[i - 1])))
                {
                    int start = i;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '.' || line[i] == '_'))
                        i++;
                    spans.Add(new SyntaxSpan(start, i - start, NumberBrush));
                    continue;
                }

                if (IsIdentStart(c))
                {
                    int start = i;
                    while (i < line.Length && IsIdentChar(line[i]))
                        i++;

                    string word = line.Substring(start, i - start);
                    if (rules.Keywords.Contains(word))
                        spans.Add(new SyntaxSpan(start, i - start, KeywordBrush));
                    continue;
                }

                i++;
            }

            return spans;
        }

        private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';
        private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static Pen CreateFrozenPen(Brush brush, double thickness)
        {
            var pen = new Pen(brush, thickness);
            pen.Freeze();
            return pen;
        }

        private sealed record VisualLine(int? LineNumber, string Text, IReadOnlyList<SyntaxSpan> Spans);
        private sealed record SyntaxSpan(int Start, int Length, Brush Brush);

        private sealed record SyntaxRules(
            string? LineCommentPrefix,
            string? BlockCommentStart,
            string? BlockCommentEnd,
            bool EnableStrings,
            bool SingleQuoteStrings,
            bool IsMarkdown,
            HashSet<string> Keywords)
        {
            private static readonly HashSet<string> EmptyKeywords = new(StringComparer.Ordinal);

            private static readonly HashSet<string> CStyleKeywords = new(StringComparer.Ordinal)
            {
                "abstract", "as", "async", "await", "bool", "break", "byte", "case", "catch", "char",
                "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
                "enum", "export", "extends", "false", "finally", "float", "fn", "for", "foreach", "from",
                "func", "function", "if", "impl", "implements", "import", "in", "int", "interface",
                "internal", "is", "let", "long", "match", "mut", "namespace", "new", "null", "nullptr",
                "object", "override", "package", "private", "protected", "pub", "public", "readonly",
                "record", "return", "sealed", "short", "static", "string", "struct", "switch", "this",
                "throw", "true", "try", "type", "typeof", "uint", "ulong", "using", "var", "virtual",
                "void", "while", "yield"
            };

            private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
            {
                "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
                "elif", "else", "except", "False", "finally", "for", "from", "global", "if", "import",
                "in", "is", "lambda", "None", "nonlocal", "not", "or", "pass", "raise", "return",
                "True", "try", "while", "with", "yield"
            };

            private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
            {
                "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE",
                "CREATE", "TABLE", "ALTER", "DROP", "JOIN", "INNER", "LEFT", "RIGHT", "ON", "GROUP",
                "BY", "ORDER", "ASC", "DESC", "HAVING", "LIMIT", "AS", "AND", "OR", "NOT", "NULL",
                "IS", "IN", "DISTINCT", "UNION", "CASE", "WHEN", "THEN", "ELSE", "END"
            };

            private static readonly HashSet<string> DataKeywords = new(StringComparer.OrdinalIgnoreCase)
            {
                "true", "false", "null"
            };

            public static SyntaxRules ForExtension(string ext) => ext.ToLowerInvariant() switch
            {
                ".cs" or ".js" or ".ts" or ".cpp" or ".h" or ".java" or ".rs" or ".go" =>
                    new("//", "/*", "*/", true, true, false, CStyleKeywords),
                ".py" =>
                    new("#", null, null, true, true, false, PythonKeywords),
                ".sql" =>
                    new("--", "/*", "*/", true, true, false, SqlKeywords),
                ".json" =>
                    new(null, null, null, true, false, false, DataKeywords),
                ".yaml" or ".yml" =>
                    new("#", null, null, true, true, false, DataKeywords),
                ".xml" =>
                    new(null, "<!--", "-->", true, true, false, EmptyKeywords),
                ".md" or ".markdown" =>
                    new(null, null, null, false, false, true, EmptyKeywords),
                _ =>
                    new(null, null, null, false, false, false, EmptyKeywords)
            };
        }
    }
}
