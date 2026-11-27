using System.Collections.Concurrent;
using System.IO;
using Serilog;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Watches wBox ImageInv/Zreports (.jpg) and pre-10.6 EJournalReceipt (EJournal *.txt) directories.
/// Automatically separates Z-Reading / EOD .txt files into "Z-READINGS &amp; EOD" while keeping customer
/// EJournal files untouched in place and rendering individual OR# receipts to JPEG.
/// </summary>
public sealed class ReceiptWatcherService : IDisposable
{
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly EJournalReceiptService _eJournalService;
    private FileSystemWatcher? _watcher;
    private string _currentWatchFolder = string.Empty;
    private string? _excludedArchiveFolder;
    private bool _disposed;

    public ReceiptWatcherService(EJournalReceiptService? eJournalService = null)
    {
        _eJournalService = eJournalService ?? new EJournalReceiptService();
    }

    public event EventHandler<ReceiptImageItem>? ReceiptCaptured;
    public event EventHandler<string>? WatchFolderStatusChanged;

    public string CurrentWatchFolder => _currentWatchFolder;

    public IReadOnlyList<ReceiptImageItem> ScanExisting(string watchFolder, string? excludedArchiveFolder = null, int maxFiles = 200)
    {
        var results = new List<ReceiptImageItem>();
        if (string.IsNullOrWhiteSpace(watchFolder) || !Directory.Exists(watchFolder))
        {
            return results;
        }

        try
        {
            // 1. Scan direct JPEG receipts (wBox 10.6+ ImageInv / Zreports)
            var jpgFiles = Directory.EnumerateFiles(watchFolder, "*.*", SearchOption.AllDirectories)
                .Where(path => !IsInsideExcludedSubfolder(watchFolder, path) &&
                               ReceiptFilenameParser.IsSupportedReceiptImagePath(path, excludedArchiveFolder))
                .Select(path => new FileInfo(path))
                .Where(fi => fi.Exists && fi.Length > 0);

            foreach (FileInfo fi in jpgFiles)
            {
                results.Add(ReceiptFilenameParser.Parse(fi.FullName, fi.LastWriteTime));
            }

            // 2. Scan EJournal *.txt files (wBox < 10.6 EJournalReceipt):
            //    Separates pure Z-Readings/EODs into <WatchFolder>\Z-READINGS & EOD,
            //    leaves customer EJournal .txt files in place, and extracts individual OR# receipts.
            var eJournalFiles = Directory.EnumerateFiles(watchFolder, "EJournal*.txt", SearchOption.AllDirectories)
                .Where(path => !IsInsideExcludedSubfolder(watchFolder, path) &&
                               EJournalReceiptService.IsCandidateEJournalTextFile(path, excludedArchiveFolder))
                .ToList();

            foreach (string txtPath in eJournalFiles)
            {
                IReadOnlyList<ReceiptImageItem> extracted = _eJournalService.ProcessEJournalFile(txtPath);
                results.AddRange(extracted);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error scanning watch folder {WatchFolder}", watchFolder);
        }

        return results
            .OrderByDescending(r => r.CapturedAt)
            .ThenByDescending(r => r.OrderNo, StringComparer.OrdinalIgnoreCase)
            .Take(maxFiles)
            .ToList();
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
        if (_disposed || IsInsideExcludedSubfolder(_currentWatchFolder, fullPath))
        {
            return;
        }

        bool isJpg = ReceiptFilenameParser.IsSupportedReceiptImagePath(fullPath, _excludedArchiveFolder);
        bool isEJournal = !isJpg && EJournalReceiptService.IsCandidateEJournalTextFile(fullPath, _excludedArchiveFolder);

        if (!isJpg && !isEJournal)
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

                if (isJpg)
                {
                    var fi = new FileInfo(fullPath);
                    var item = ReceiptFilenameParser.Parse(fullPath, fi.LastWriteTime);
                    ReceiptCaptured?.Invoke(this, item);
                }
                else if (isEJournal)
                {
                    IReadOnlyList<ReceiptImageItem> extracted = _eJournalService.ProcessEJournalFile(fullPath);
                    ReceiptImageItem? newest = extracted
                        .OrderByDescending(r => r.CapturedAt)
                        .FirstOrDefault();

                    if (newest is not null)
                    {
                        ReceiptCaptured?.Invoke(this, newest);
                    }
                }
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

    private static bool IsInsideExcludedSubfolder(string watchFolder, string path)
    {
        string relative = string.IsNullOrWhiteSpace(watchFolder)
            ? path
            : Path.GetRelativePath(watchFolder, path);

        string[] segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        // Only check subfolder segments (all segments except the filename itself)
        for (int i = 0; i < segments.Length - 1; i++)
        {
            string seg = segments[i];
            if (seg.Equals(EJournalReceiptService.ZReadingsFolderName, StringComparison.OrdinalIgnoreCase) ||
                seg.Equals(AppPaths.SentReceiptsFolderName, StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("Temp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> WaitForFileReadyAsync(string path)
    {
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
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (stream.Length > 0)
                    {
                        return true;
                    }
                }
            }
            catch (IOException)
            {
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
