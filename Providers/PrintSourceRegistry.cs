using System.IO;
using System.Windows.Media.Imaging;
using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Ordered registry of <see cref="IPrintSourceProvider"/> instances that routes files
/// to the appropriate document source provider and builds OpenFileDialog filters.
/// </summary>
public sealed class PrintSourceRegistry
{
    private readonly IAppLogger? _logger;

    public PrintSourceRegistry(IEnumerable<IPrintSourceProvider> providers, IAppLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        Providers = providers.ToList().AsReadOnly();
        _logger = logger;
    }

    public IReadOnlyList<IPrintSourceProvider> Providers { get; }

    public IPrintSourceProvider? FindProvider(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        foreach (var provider in Providers)
        {
            if (provider.CanHandle(filePath))
                return provider;
        }

        return null;
    }

    public bool CanOpen(string filePath) => FindProvider(filePath) != null;

    public async Task<IDocumentSource> OpenAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be empty.", nameof(filePath));

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"File not found: '{fullPath}'.", fullPath);

        var provider = FindProvider(fullPath);
        if (provider == null)
        {
            string ext = Path.GetExtension(fullPath);
            throw new NotSupportedException(
                string.IsNullOrEmpty(ext)
                    ? "Unsupported file format (no extension)."
                    : $"Unsupported file format '{ext}'.");
        }

        _logger?.LogInfo("SourceRegistry", $"Opening '{Path.GetFileName(fullPath)}' via {provider.Name}.");
        return await provider.OpenAsync(fullPath, ct).ConfigureAwait(false);
    }

    public string GetSupportedFileDialogFilter()
    {
        var allPatterns = new List<string>();
        var perProviderFilters = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in Providers)
        {
            if (!provider.IsAvailable || provider.SupportedExtensions.Count == 0)
                continue;

            var patterns = new List<string>();
            foreach (string ext in provider.SupportedExtensions)
            {
                string normalized = ext.StartsWith('.') ? $"*{ext}" : $"*.{ext}";
                patterns.Add(normalized);
                if (seen.Add(normalized))
                    allPatterns.Add(normalized);
            }

            if (patterns.Count > 0)
            {
                string joined = string.Join(";", patterns);
                perProviderFilters.Add($"{provider.Name} ({joined})|{joined}");
            }
        }

        var parts = new List<string>();
        if (allPatterns.Count > 0)
            parts.Add($"All Supported Files|{string.Join(";", allPatterns)}");

        parts.AddRange(perProviderFilters);
        parts.Add("All Files (*.*)|*.*");
        return string.Join("|", parts);
    }
}

public sealed record BatchPageLocation(
    IDocumentSource Source,
    int LocalPageIndex,
    int ItemIndex,
    string ItemId);

public sealed class BatchSourceItem
{
    public BatchSourceItem(
        string id,
        IDocumentSource source,
        string pageRangeExpr,
        IReadOnlyList<int> selectedPageIndices,
        string? rangeError)
    {
        Id = id;
        Source = source;
        PageRangeExpr = pageRangeExpr;
        SelectedPageIndices = selectedPageIndices;
        RangeError = rangeError;
    }

    public string Id { get; }
    public IDocumentSource Source { get; }
    public string PageRangeExpr { get; internal set; }
    public IReadOnlyList<int> SelectedPageIndices { get; internal set; }
    public string? RangeError { get; internal set; }

    public BatchSourceEntry ToEntry() => new(
        Id,
        Source.SourcePath ?? string.Empty,
        Source.DisplayName,
        Source.Kind,
        Source.PageCount,
        PageRangeExpr);
}

/// <summary>
/// Combines multiple <see cref="IDocumentSource"/> instances with per-item custom page ranges
/// into a single virtual <see cref="IDocumentSource"/> supporting reordering and removal.
/// </summary>
public sealed class BatchDocumentSource : IDocumentSource
{
    private readonly object _sync = new();
    private readonly List<BatchSourceItem> _items = new();
    private readonly IAppLogger? _logger;
    private bool _disposed;

    public BatchDocumentSource(string? displayName = null, IAppLogger? logger = null)
    {
        Id = Guid.NewGuid().ToString("N");
        _customDisplayName = displayName;
        _logger = logger;
    }

    private readonly string? _customDisplayName;

    public string Id { get; }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_customDisplayName))
                return _customDisplayName;

            lock (_sync)
            {
                if (_items.Count == 1)
                    return _items[0].Source.DisplayName;
                return $"Batch ({_items.Count} files, {GetTotalPageCountLocked()} pages)";
            }
        }
    }

    public string? SourcePath => null;

    public SourceKind Kind
    {
        get
        {
            lock (_sync)
            {
                return _items.Count > 0 ? _items[0].Source.Kind : SourceKind.Pdf;
            }
        }
    }

    public int PageCount
    {
        get
        {
            lock (_sync)
            {
                return GetTotalPageCountLocked();
            }
        }
    }

    public IReadOnlyList<BatchSourceItem> Items
    {
        get
        {
            lock (_sync)
            {
                return _items.ToList().AsReadOnly();
            }
        }
    }

    public IReadOnlyList<BatchSourceEntry> GetEntries()
    {
        lock (_sync)
        {
            return _items.Select(i => i.ToEntry()).ToList().AsReadOnly();
        }
    }

    public BatchSourceItem AddItem(IDocumentSource source, string? pageRangeExpr = "all")
    {
        ArgumentNullException.ThrowIfNull(source);

        string effectiveExpr = string.IsNullOrWhiteSpace(pageRangeExpr) ? "all" : pageRangeExpr.Trim();
        var parsed = PageRangeParser.Parse(effectiveExpr, source.PageCount);

        var item = new BatchSourceItem(
            Guid.NewGuid().ToString("N"),
            source,
            effectiveExpr,
            parsed.Error == null ? parsed.ZeroBasedIndices : Array.Empty<int>(),
            parsed.Error);

        lock (_sync)
        {
            ThrowIfDisposedLocked();
            _items.Add(item);
        }

        return item;
    }

    public PageRangeParseResult SetItemRange(string itemId, string? pageRangeExpr)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            int index = _items.FindIndex(i => i.Id == itemId);
            if (index < 0)
                return new PageRangeParseResult(Array.Empty<int>(), $"Batch item '{itemId}' not found.");
            return SetItemRangeLocked(index, pageRangeExpr);
        }
    }

    public PageRangeParseResult SetItemRange(int index, string? pageRangeExpr)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (index < 0 || index >= _items.Count)
                return new PageRangeParseResult(Array.Empty<int>(), $"Batch index {index} is out of range.");
            return SetItemRangeLocked(index, pageRangeExpr);
        }
    }

    public bool MoveItem(int oldIndex, int newIndex)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (oldIndex < 0 || oldIndex >= _items.Count || newIndex < 0 || newIndex >= _items.Count)
                return false;
            if (oldIndex == newIndex)
                return true;

            var item = _items[oldIndex];
            _items.RemoveAt(oldIndex);
            _items.Insert(newIndex, item);
            return true;
        }
    }

    public bool MoveItem(string itemId, int newIndex)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            int oldIndex = _items.FindIndex(i => i.Id == itemId);
            if (oldIndex < 0 || newIndex < 0 || newIndex >= _items.Count)
                return false;
            if (oldIndex == newIndex)
                return true;

            var item = _items[oldIndex];
            _items.RemoveAt(oldIndex);
            _items.Insert(newIndex, item);
            return true;
        }
    }

    public bool RemoveItem(int index, bool disposeSource = true)
    {
        BatchSourceItem? removed;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (index < 0 || index >= _items.Count)
                return false;
            removed = _items[index];
            _items.RemoveAt(index);
        }

        if (disposeSource)
            DisposeSourceDetached(removed.Source);

        return true;
    }

    public bool RemoveItem(string itemId, bool disposeSource = true)
    {
        BatchSourceItem? removed;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            int index = _items.FindIndex(i => i.Id == itemId);
            if (index < 0)
                return false;
            removed = _items[index];
            _items.RemoveAt(index);
        }

        if (disposeSource)
            DisposeSourceDetached(removed.Source);

        return true;
    }

    public async Task<bool> RemoveItemAsync(string itemId, bool disposeSource = true)
    {
        BatchSourceItem? removed;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            int index = _items.FindIndex(i => i.Id == itemId);
            if (index < 0)
                return false;
            removed = _items[index];
            _items.RemoveAt(index);
        }

        if (disposeSource)
        {
            try
            {
                await removed.Source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("BatchDocumentSource", $"Error disposing removed source '{removed.Source.DisplayName}'.", ex);
            }
        }

        return true;
    }

    public BatchPageLocation GetItemForPage(int globalPageIndex)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (globalPageIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(globalPageIndex), globalPageIndex, "Page index cannot be negative.");

            int offset = 0;
            for (int itemIdx = 0; itemIdx < _items.Count; itemIdx++)
            {
                var item = _items[itemIdx];
                int count = item.SelectedPageIndices.Count;
                if (globalPageIndex < offset + count)
                {
                    int localIdx = item.SelectedPageIndices[globalPageIndex - offset];
                    return new BatchPageLocation(item.Source, localIdx, itemIdx, item.Id);
                }
                offset += count;
            }

            throw new ArgumentOutOfRangeException(
                nameof(globalPageIndex),
                globalPageIndex,
                $"Global page index {globalPageIndex} exceeds batch page count ({offset}).");
        }
    }

    public Task<PageSizePoints> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var loc = GetItemForPage(pageIndex);
        return loc.Source.GetPageSizeAsync(loc.LocalPageIndex, ct);
    }

    public Task<BitmapSource> RenderPageAsync(int pageIndex, int dpi, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var loc = GetItemForPage(pageIndex);
        return loc.Source.RenderPageAsync(loc.LocalPageIndex, dpi, ct);
    }

    public async ValueTask DisposeAsync()
    {
        List<IDocumentSource> sourcesToDispose;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            sourcesToDispose = _items.Select(i => i.Source).Distinct().ToList();
            _items.Clear();
        }

        foreach (var source in sourcesToDispose)
        {
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("BatchDocumentSource", $"Error disposing source '{source.DisplayName}'.", ex);
            }
        }
    }

    private PageRangeParseResult SetItemRangeLocked(int index, string? pageRangeExpr)
    {
        var item = _items[index];
        string effectiveExpr = string.IsNullOrWhiteSpace(pageRangeExpr) ? "all" : pageRangeExpr.Trim();
        var parsed = PageRangeParser.Parse(effectiveExpr, item.Source.PageCount);

        item.PageRangeExpr = effectiveExpr;
        item.RangeError = parsed.Error;
        item.SelectedPageIndices = parsed.Error == null ? parsed.ZeroBasedIndices : Array.Empty<int>();
        return parsed;
    }

    private int GetTotalPageCountLocked()
    {
        int total = 0;
        foreach (var item in _items)
            total += item.SelectedPageIndices.Count;
        return total;
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void DisposeSourceDetached(IDocumentSource source)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("BatchDocumentSource", $"Error disposing removed source '{source.DisplayName}'.", ex);
            }
        });
    }
}
