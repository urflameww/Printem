using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Printem.Core;

namespace Printem.Services;

/// <summary>
/// Persists Printem application settings and user-defined print presets as versioned JSON files
/// under %APPDATA%\Printem using atomic writes and corrupt-file recovery.
/// </summary>
public sealed class JsonPresetStore : IPresetStore, IDisposable
{
    public const int SchemaVersion = 1;

    private const string AppFolderName = "Printem";
    private const string SettingsFileName = "settings.json";
    private const string PresetsFileName = "presets.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IAppLogger _logger;
    private readonly string _dataDirectory;
    private readonly string _settingsPath;
    private readonly string _presetsPath;
    private readonly SemaphoreSlim _settingsLock = new(1, 1);
    private readonly SemaphoreSlim _presetsLock = new(1, 1);
    private bool _disposed;

    public JsonPresetStore(IAppLogger logger, string? dataDirectory = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
            ? GetDefaultDataDirectory()
            : Path.GetFullPath(dataDirectory);
        _settingsPath = Path.Combine(_dataDirectory, SettingsFileName);
        _presetsPath = Path.Combine(_dataDirectory, PresetsFileName);
    }

    public string DataDirectory => _dataDirectory;

    public string SettingsFilePath => _settingsPath;

    public string PresetsFilePath => _presetsPath;

    public static string GetDefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        await _settingsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            var read = await TryReadEnvelopeAsync<SettingsEnvelope>(_settingsPath, cancellationToken)
                .ConfigureAwait(false);

            if (read.IsCorrupt)
            {
                BackupCorruptFile(_settingsPath, read.ErrorMessage ?? "Invalid JSON.");
                return new AppSettings();
            }

            if (read.ReadFailed || read.Value is null)
            {
                return new AppSettings();
            }

            if (read.Value.SchemaVersion != SchemaVersion || read.Value.Settings is null)
            {
                BackupCorruptFile(
                    _settingsPath,
                    $"Unsupported or incomplete settings schema (SchemaVersion={read.Value.SchemaVersion}).");
                return new AppSettings();
            }

            return read.Value.Settings;
        }
        finally
        {
            _settingsLock.Release();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var envelope = new SettingsEnvelope
        {
            SchemaVersion = SchemaVersion,
            Settings = settings
        };

        await _settingsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(_settingsPath, envelope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _settingsLock.Release();
        }
    }

    public async Task<IReadOnlyList<PrintPreset>> LoadPresetsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        await _presetsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_presetsPath))
            {
                return Array.Empty<PrintPreset>();
            }

            var read = await TryReadEnvelopeAsync<PresetsEnvelope>(_presetsPath, cancellationToken)
                .ConfigureAwait(false);

            if (read.IsCorrupt)
            {
                BackupCorruptFile(_presetsPath, read.ErrorMessage ?? "Invalid JSON.");
                return Array.Empty<PrintPreset>();
            }

            if (read.ReadFailed || read.Value is null)
            {
                return Array.Empty<PrintPreset>();
            }

            if (read.Value.SchemaVersion != SchemaVersion || read.Value.Presets is null)
            {
                BackupCorruptFile(
                    _presetsPath,
                    $"Unsupported or incomplete presets schema (SchemaVersion={read.Value.SchemaVersion}).");
                return Array.Empty<PrintPreset>();
            }

            PrintPreset[] presets = read.Value.Presets
                .Where(p => p is not null)
                .Select(p => p!)
                .ToArray();

            return presets.Length == 0 ? Array.Empty<PrintPreset>() : presets;
        }
        finally
        {
            _presetsLock.Release();
        }
    }

    public Task SavePresetsAsync(IReadOnlyList<PrintPreset> presets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presets);
        return SavePresetsInternalAsync(presets, cancellationToken);
    }

    public Task SavePresetsAsync(IEnumerable<PrintPreset> presets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presets);
        return SavePresetsInternalAsync(presets, cancellationToken);
    }

    public async Task ResetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await SaveSettingsAsync(new AppSettings(), cancellationToken).ConfigureAwait(false);
    }

    private async Task SavePresetsInternalAsync(
        IEnumerable<PrintPreset> presets,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        List<PrintPreset?> list = presets
            .Where(p => p is not null)
            .Cast<PrintPreset?>()
            .ToList();

        var envelope = new PresetsEnvelope
        {
            SchemaVersion = SchemaVersion,
            Presets = list
        };

        await _presetsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(_presetsPath, envelope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _presetsLock.Release();
        }
    }

    private async Task<ReadResult<T>> TryReadEnvelopeAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);

            T? envelope = await JsonSerializer.DeserializeAsync<T>(
                stream,
                SerializerOptions,
                cancellationToken).ConfigureAwait(false);

            return envelope is null
                ? ReadResult<T>.Corrupt("JSON document deserialized to null.")
                : ReadResult<T>.Success(envelope);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            return ReadResult<T>.Corrupt(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return ReadResult<T>.Corrupt(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Persistence", $"Failed to read '{path}': {ex.Message}", ex);
            return ReadResult<T>.Failure();
        }
    }

    private async Task WriteAtomicAsync<T>(
        string targetPath,
        T payload,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_dataDirectory);
        string fileName = Path.GetFileName(targetPath);
        string tempPath = Path.Combine(_dataDirectory, $"{fileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, payload, SerializerOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteTempFile(tempPath);
            _logger.LogError("Persistence", $"Failed to write '{targetPath}': {ex.Message}", ex);
            throw;
        }
    }

    private void BackupCorruptFile(string targetPath, string reason)
    {
        string stem = Path.GetFileNameWithoutExtension(targetPath);
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ");
        string backupPath = Path.Combine(_dataDirectory, $"{stem}.corrupt.{timestamp}.json");

        try
        {
            if (File.Exists(targetPath))
            {
                File.Move(targetPath, backupPath, overwrite: true);
                _logger.LogWarning(
                    "Persistence",
                    $"Corrupt JSON detected in '{targetPath}' ({reason}). Backed up to '{backupPath}' and reverted to defaults.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Persistence",
                $"Corrupt JSON detected in '{targetPath}' ({reason}), and backup to '{backupPath}' failed: {ex.Message}. Reverting to defaults.");
        }
    }

    private void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Persistence", $"Failed to delete temporary file '{tempPath}': {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settingsLock.Dispose();
        _presetsLock.Dispose();
    }

    private sealed class SettingsEnvelope
    {
        public int SchemaVersion { get; set; } = JsonPresetStore.SchemaVersion;

        public AppSettings? Settings { get; set; }
    }

    private sealed class PresetsEnvelope
    {
        public int SchemaVersion { get; set; } = JsonPresetStore.SchemaVersion;

        public List<PrintPreset?>? Presets { get; set; }
    }

    private readonly struct ReadResult<T> where T : class
    {
        private ReadResult(T? value, bool isCorrupt, bool readFailed, string? errorMessage)
        {
            Value = value;
            IsCorrupt = isCorrupt;
            ReadFailed = readFailed;
            ErrorMessage = errorMessage;
        }

        public T? Value { get; }
        public bool IsCorrupt { get; }
        public bool ReadFailed { get; }
        public string? ErrorMessage { get; }

        public static ReadResult<T> Success(T value) => new(value, false, false, null);
        public static ReadResult<T> Corrupt(string errorMessage) => new(null, true, false, errorMessage);
        public static ReadResult<T> Failure() => new(null, false, true, null);
    }
}
