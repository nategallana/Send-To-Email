using System.Collections.Concurrent;
using System.IO;
using Serilog;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Watches wBox ImageInv/Zreports directories for new JPEG receipts while ignoring .SIG files and handling write locks.
/// </summary>
public sealed class ReceiptWatcherService : IDisposable
{
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private string _currentWatchFolder = string.Empty;
    private string? _excludedArchiveFolder;
    private bool _disposed;

    public event EventHandler<ReceiptImageItem>? ReceiptCaptured;
    public event EventHandler<string>? WatchFolderStatusChanged;

    public string CurrentWatchFolder => _currentWatchFolder;

    public IReadOnlyList<ReceiptImageItem> ScanExisting(string watchFolder, string? excludedArchiveFolder = null, int maxDaysBack = 14, int maxFiles = 150)
    {
        var results = new List<ReceiptImageItem>();
        if (string.IsNullOrWhiteSpace(watchFolder) || !Directory.Exists(watchFolder))
        {
            return results;
        }

        DateTime cutoff = DateTime.Today.AddDays(-Math.Max(1, maxDaysBack));

        try
        {
            var candidates = Directory.EnumerateFiles(watchFolder, "*.*", SearchOption.AllDirectories)
                .Where(path => ReceiptFilenameParser.IsSupportedReceiptImagePath(path, excludedArchiveFolder))
                .Select(path => new FileInfo(path))
                .Where(fi => fi.Exists && fi.Length > 0 && fi.LastWriteTime >= cutoff)
                .OrderByDescending(fi => fi.LastWriteTime)
                .Take(maxFiles);

            foreach (FileInfo fi in candidates)
            {
                results.Add(ReceiptFilenameParser.Parse(fi.FullName, fi.LastWriteTime));
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error scanning watch folder {WatchFolder}", watchFolder);
        }

        return results;
    }

    public void StartWatching(string watchFolder, string? excludedArchiveFolder = null)
    {
        StopWatching();

        _currentWatchFolder = watchFolder?.Trim() ?? string.Empty;
        _excludedArchiveFolder = excludedArchiveFolder;

        if (string.IsNullOrWhiteSpace(_currentWatchFolder))
        {
            WatchFolderStatusChanged?.Invoke(this, "Watch folder is not configured.");
            return;
        }

        if (!Directory.Exists(_currentWatchFolder))
        {
            try
            {
                Directory.CreateDirectory(_currentWatchFolder);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Watch folder {Folder} does not exist and could not be created.", _currentWatchFolder);
                WatchFolderStatusChanged?.Invoke(this, $"Folder missing: {_currentWatchFolder}");
                return;
            }
        }

        _watcher = new FileSystemWatcher(_currentWatchFolder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 32768
        };

        _watcher.Created += OnFileChanged;
        _watcher.Changed += OnFileChanged;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = true;

        WatchFolderStatusChanged?.Invoke(this, $"Watching: {_currentWatchFolder}");
        Log.Information("ReceiptWatcher started on {WatchFolder}", _currentWatchFolder);
    }

    public void StopWatching()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileChanged;
            _watcher.Changed -= OnFileChanged;
            _watcher.Renamed -= OnFileRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        ScheduleProcessFile(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        ScheduleProcessFile(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Exception ex = e.GetException();
        Log.Warning(ex, "FileSystemWatcher error on {Folder}", _currentWatchFolder);
        WatchFolderStatusChanged?.Invoke(this, $"Watcher warning: {ex.Message}");
    }

    private void ScheduleProcessFile(string fullPath)
    {
        if (_disposed || !ReceiptFilenameParser.IsSupportedReceiptImagePath(fullPath, _excludedArchiveFolder))
        {
            return;
        }

        if (!_inFlight.TryAdd(fullPath, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                bool ready = await WaitForFileReadyAsync(fullPath);
                if (!ready || _disposed)
                {
                    return;
                }

                var fi = new FileInfo(fullPath);
                var item = ReceiptFilenameParser.Parse(fullPath, fi.LastWriteTime);
                ReceiptCaptured?.Invoke(this, item);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed processing newly detected receipt {Path}", fullPath);
            }
            finally
            {
                _inFlight.TryRemove(fullPath, out _);
            }
        });
    }

    private static async Task<bool> WaitForFileReadyAsync(string path)
    {
        // Initial short settle delay so wDesktop.exe finishes writing and creating .SIG.
        await Task.Delay(350);

        for (int attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                var fi = new FileInfo(path);
                if (fi.Length > 0)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    if (stream.Length > 0)
                    {
                        return true;
                    }
                }
            }
            catch (IOException)
            {
                // File still locked by printer/POS writer.
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            await Task.Delay(250);
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopWatching();
    }
}
