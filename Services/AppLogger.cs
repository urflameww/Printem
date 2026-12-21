using System.Diagnostics;
using System.IO;
using System.Text;
using Printem.Core;

namespace Printem.Services;

/// <summary>
/// Thread-safe rotating file logger with an in-memory bounded ring buffer.
/// </summary>
public sealed class AppLogger : IAppLogger
{
    private const long DefaultMaxFileBytes = 2L * 1024 * 1024;
    private const int DefaultMaxArchiveFiles = 3;
    private const int DefaultRingCapacity = 500;

    private readonly object _sync = new();
    private readonly Queue<string> _ringBuffer;
    private readonly int _ringCapacity;
    private readonly long _maxFileBytes;
    private readonly int _maxArchiveFiles;
    private string? _lastIoError;

    public string LogFilePath { get; }

    public AppLogger(
        string? logFilePath = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxArchiveFiles = DefaultMaxArchiveFiles,
        int ringCapacity = DefaultRingCapacity)
    {
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        if (maxArchiveFiles < 0) throw new ArgumentOutOfRangeException(nameof(maxArchiveFiles));
        if (ringCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(ringCapacity));

        _maxFileBytes = maxFileBytes;
        _maxArchiveFiles = maxArchiveFiles;
        _ringCapacity = ringCapacity;
        _ringBuffer = new Queue<string>(ringCapacity);

        if (string.IsNullOrWhiteSpace(logFilePath))
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            LogFilePath = Path.Combine(appData, "Printem", "logs", "printem.log");
        }
        else
        {
            LogFilePath = logFilePath;
        }
    }

    public void LogInfo(string area, string message) =>
        WriteEntry("INFO", area, message, null);

    public void LogWarning(string area, string message, Exception? ex = null) =>
        WriteEntry("WARN", area, message, ex);

    public void LogError(string area, string message, Exception? ex = null) =>
        WriteEntry("ERROR", area, message, ex);

    public IReadOnlyList<string> GetRecentLines(int max = 100)
    {
        if (max <= 0)
        {
            return Array.Empty<string>();
        }

        lock (_sync)
        {
            if (_ringBuffer.Count == 0)
            {
                return Array.Empty<string>();
            }

            if (max >= _ringBuffer.Count)
            {
                return _ringBuffer.ToArray();
            }

            var skip = _ringBuffer.Count - max;
            var result = new string[max];
            var i = 0;
            foreach (var line in _ringBuffer)
            {
                if (i >= skip)
                {
                    result[i - skip] = line;
                }
                i++;
            }
            return result;
        }
    }

    private void WriteEntry(string level, string area, string message, Exception? ex)
    {
        var safeArea = string.IsNullOrWhiteSpace(area) ? "General" : area.Trim();
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
        var entry = ex is null
            ? $"{timestamp} [{level}] [{safeArea}] {message}"
            : $"{timestamp} [{level}] [{safeArea}] {message}{Environment.NewLine}{ex}";

        lock (_sync)
        {
            AppendToRingBuffer(entry);
            TryWriteToDisk(entry);
        }
    }

    private void AppendToRingBuffer(string line)
    {
        if (_ringBuffer.Count >= _ringCapacity)
        {
            _ringBuffer.Dequeue();
        }
        _ringBuffer.Enqueue(line);
    }

    private void TryWriteToDisk(string entry)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            RotateIfNeeded();
            File.AppendAllText(LogFilePath, entry + Environment.NewLine, Encoding.UTF8);
            _lastIoError = null;
        }
        catch (Exception ioEx) when (ioEx is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ReportIoFailure(ioEx);
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(LogFilePath))
        {
            return;
        }

        var info = new FileInfo(LogFilePath);
        if (info.Length < _maxFileBytes)
        {
            return;
        }

        if (_maxArchiveFiles == 0)
        {
            File.Delete(LogFilePath);
            return;
        }

        var oldest = $"{LogFilePath}.{_maxArchiveFiles}";
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _maxArchiveFiles - 1; i >= 1; i--)
        {
            var source = $"{LogFilePath}.{i}";
            var target = $"{LogFilePath}.{i + 1}";
            if (File.Exists(source))
            {
                File.Move(source, target, overwrite: true);
            }
        }

        File.Move(LogFilePath, $"{LogFilePath}.1", overwrite: true);
    }

    private void ReportIoFailure(Exception ioEx)
    {
        var diagnostic = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [WARN] [AppLogger] Disk log write failed for '{LogFilePath}': {ioEx.Message}";
        Trace.WriteLine(diagnostic);

        // Avoid flooding the in-memory ring buffer with identical consecutive I/O failures.
        if (!string.Equals(_lastIoError, ioEx.Message, StringComparison.Ordinal))
        {
            _lastIoError = ioEx.Message;
            AppendToRingBuffer(diagnostic);
        }
    }
}
