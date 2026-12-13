using AlexisScreenPro.Core;
using AlexisScreenPro.Interfaces;
using AlexisScreenPro.Models;
using System.Diagnostics;

namespace AlexisScreenPro.Services;

/// <summary>
/// Owns every file-system interaction for capture output. Uses an atomic
/// in-memory snapshot cache backed by write-through updates and a debounced
/// FileSystemWatcher so UI queries avoid repeated disk enumeration.
/// </summary>
public sealed class FileManagementService : DisposableBase, IFileManagementService
{
    public const long MinimumValidRecordingBytes = 1024;
    private static readonly TimeSpan WatcherDebounceWindow = TimeSpan.FromMilliseconds(350);

    private readonly ILogService? _log;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly object _watcherSync = new();

    private IReadOnlyList<RecordingFileInfo>? _cachedRecordings;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;

    public FileManagementService()
        : this(log: null)
    {
    }

    public FileManagementService(ILogService? log)
    {
        _log = log;
    }

    public string OutputDirectory => AppPaths.OutputDirectory;

    public string LogFilePath => AppPaths.LogFilePath;

    public void Initialize()
    {
        ThrowIfDisposed();
        AppPaths.EnsureOutputDirectory();
        CleanupAbandonedPartials();
        InvalidateRecordingsCache();
        StartDirectoryWatcher();
    }

    public string CreateRecordingFilePath(string? suffix = null)
    {
        ThrowIfDisposed();
        AppPaths.EnsureOutputDirectory();

        var cleanSuffix = SanitizeSuffix(suffix);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        var baseName = $"AlexisScreenPro_{stamp}{cleanSuffix}";

        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var name = attempt == 0 ? baseName : $"{baseName}_{attempt + 1}";
            var path = Path.Combine(OutputDirectory, name + AppConstants.RecordingExtension);
            if (!File.Exists(path))
            {
                return path;
            }
        }

        return Path.Combine(
            OutputDirectory,
            $"AlexisScreenPro_{stamp}_{Guid.NewGuid():N}{AppConstants.RecordingExtension}");
    }

    /// <summary>
    /// Write-through cache update invoked when a recording finishes saving so
    /// the recent recordings list updates immediately without a directory scan.
    /// </summary>
    /// <summary>
    /// Write-through cache update invoked when a recording finishes saving so
    /// the recent recordings list updates immediately without a directory scan.
    /// </summary>
    public void NotifyRecordingSaved(string filePath)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(filePath) || !IsInsideOutputDirectory(filePath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < MinimumValidRecordingBytes)
            {
                return;
            }

            var entry = new RecordingFileInfo(
                info.FullName,
                info.Name,
                info.Length,
                info.LastWriteTimeUtc);

            var existing = Volatile.Read(ref _cachedRecordings);
            if (existing is null)
            {
                return;
            }

            var updated = new List<RecordingFileInfo>(existing.Count + 1) { entry };
            foreach (var item in existing)
            {
                if (!string.Equals(item.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(item);
                }
            }

            Volatile.Write(ref _cachedRecordings, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InvalidateRecordingsCache();
        }
    }

    public void InvalidateRecordingsCache()
    {
        Volatile.Write(ref _cachedRecordings, null);
    }

    public async Task<IReadOnlyList<RecordingFileInfo>> GetRecentRecordingsAsync(
        int maximumCount = 4,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (maximumCount <= 0)
        {
            return [];
        }

        var snapshot = Volatile.Read(ref _cachedRecordings);
        if (snapshot is not null)
        {
            return snapshot.Count <= maximumCount
                ? snapshot
                : snapshot.Take(maximumCount).ToArray();
        }

        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = Volatile.Read(ref _cachedRecordings);
            if (snapshot is not null)
            {
                return snapshot.Count <= maximumCount
                    ? snapshot
                    : snapshot.Take(maximumCount).ToArray();
            }

            var rebuilt = await Task.Run(
                () => ScanDirectorySnapshot(cancellationToken),
                cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _cachedRecordings, rebuilt);
            return rebuilt.Count <= maximumCount
                ? rebuilt
                : rebuilt.Take(maximumCount).ToArray();
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public long GetFileSizeSafe(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    public bool TryOpenOutputDirectory(out string? error)
    {
        error = null;
        try
        {
            AppPaths.EnsureOutputDirectory();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{OutputDirectory}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryOpenFile(string filePath, out string? error)
    {
        error = null;
        if (!IsInsideOutputDirectory(filePath))
        {
            error = "The requested file is outside the Alexis Screen Pro capture folder.";
            return false;
        }

        if (!File.Exists(filePath))
        {
            InvalidateRecordingsCache();
            error = "That recording no longer exists.";
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    public void TryDeletePartialFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !IsInsideOutputDirectory(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                InvalidateRecordingsCache();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked partial file is harmless and can be removed next launch.
            _ = ex;
        }
    }

    private IReadOnlyList<RecordingFileInfo> ScanDirectorySnapshot(CancellationToken cancellationToken)
    {
        var directory = OutputDirectory;
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var results = new List<RecordingFileInfo>();
        try
        {
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*" + AppConstants.RecordingExtension, SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var length = file.Length;
                    if (length < MinimumValidRecordingBytes)
                    {
                        continue;
                    }

                    results.Add(new RecordingFileInfo(
                        file.FullName,
                        file.Name,
                        length,
                        file.LastWriteTimeUtc));
                }
                catch (IOException)
                {
                    // File vanished between enumeration and inspection.
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore files we cannot inspect.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _log?.Warn($"Recording directory scan encountered a transient error: {ex.Message}");
        }

        return results;
    }

    private void StartDirectoryWatcher()
    {
        lock (_watcherSync)
        {
            if (_watcher is not null || IsDisposed)
            {
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher(OutputDirectory, "*" + AppConstants.RecordingExtension)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    InternalBufferSize = 32 * 1024
                };

                watcher.Created += OnOutputDirectoryChanged;
                watcher.Deleted += OnOutputDirectoryChanged;
                watcher.Renamed += OnOutputDirectoryChanged;
                watcher.Changed += OnOutputDirectoryChanged;
                watcher.Error += OnOutputDirectoryWatcherError;
                watcher.EnableRaisingEvents = true;

                _watcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log?.Warn($"FileSystemWatcher could not be started for {OutputDirectory}: {ex.Message}");
            }
        }
    }

    private void OnOutputDirectoryChanged(object sender, FileSystemEventArgs e)
    {
        ScheduleDebouncedInvalidation();
    }

    private void OnOutputDirectoryWatcherError(object sender, ErrorEventArgs e)
    {
        // InternalBufferOverflowException means events were dropped under burst I/O;
        // immediately drop the cached snapshot so the next read reconciles from disk.
        _log?.Warn($"FileSystemWatcher buffer overflow detected; invalidating recording cache: {e.GetException().Message}");
        InvalidateRecordingsCache();
    }

    private void ScheduleDebouncedInvalidation()
    {
        if (IsDisposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _debounceCts, cts)?.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(WatcherDebounceWindow, cts.Token).ConfigureAwait(false);
                InvalidateRecordingsCache();
            }
            catch (OperationCanceledException)
            {
                // Coalesced into a newer file-system event.
            }
            finally
            {
                Interlocked.CompareExchange(ref _debounceCts, null, cts);
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void CleanupAbandonedPartials()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(
                         OutputDirectory,
                         "AlexisScreenPro_*.mp4",
                         SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (new FileInfo(file).Length < MinimumValidRecordingBytes)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file still owned by a dying capture process can wait.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Housekeeping must never prevent startup.
        }
    }

    private bool IsInsideOutputDirectory(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetFullPath(OutputDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string SanitizeSuffix(string? suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(suffix
            .Where(character => !invalid.Contains(character) && character is not '.' and not ' ')
            .Take(24)
            .ToArray());

        return string.IsNullOrEmpty(cleaned) ? string.Empty : "_" + cleaned;
    }

    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        if (disposing)
        {
            Interlocked.Exchange(ref _debounceCts, null)?.Cancel();

            lock (_watcherSync)
            {
                if (_watcher is not null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Created -= OnOutputDirectoryChanged;
                    _watcher.Deleted -= OnOutputDirectoryChanged;
                    _watcher.Renamed -= OnOutputDirectoryChanged;
                    _watcher.Changed -= OnOutputDirectoryChanged;
                    _watcher.Error -= OnOutputDirectoryWatcherError;
                    _watcher.Dispose();
                    _watcher = null;
                }
            }

            _indexLock.Dispose();
        }

        base.Dispose(disposing);
    }
