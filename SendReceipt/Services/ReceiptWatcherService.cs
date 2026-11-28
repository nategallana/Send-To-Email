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
            string? normalizedExcludedPrefix = null;
            if (!string.IsNullOrWhiteSpace(excludedArchiveFolder))
            {
                try
                {
                    normalizedExcludedPrefix = Path.GetFullPath(excludedArchiveFolder)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                }
                catch
                {
                }
            }

            var eJournalFiles = new List<string>();
            var pendingDirs = new Stack<DirectoryInfo>();
            pendingDirs.Push(new DirectoryInfo(watchFolder));

            // Single-pass directory traversal that prunes excluded subdirectories up-front
            // and reuses WIN32_FIND_DATA metadata via DirectoryInfo.EnumerateFiles.
            while (pendingDirs.Count > 0)
            {
                DirectoryInfo currentDir = pendingDirs.Pop();

                IEnumerable<DirectoryInfo> subDirs;
                try
                {
                    subDirs = currentDir.EnumerateDirectories();
                }
                catch
                {
                    continue;
                }

                foreach (DirectoryInfo subDir in subDirs)
                {
                    if (IsExcludedDirectoryName(subDir.Name))
                    {
                        continue;
                    }

                    if (normalizedExcludedPrefix is not null)
                    {
                        string subDirWithSlash = subDir.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;
                        if (subDirWithSlash.StartsWith(normalizedExcludedPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    pendingDirs.Push(subDir);
                }

                IEnumerable<FileInfo> files;
                try
                {
                    files = currentDir.EnumerateFiles();
                }
                catch
                {
                    continue;
                }

                foreach (FileInfo fi in files)
                {
                    string fullPath = fi.FullName;
                    if (normalizedExcludedPrefix is not null &&
                        fullPath.StartsWith(normalizedExcludedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ReceiptFilenameParser.IsSupportedReceiptImagePath(fullPath))
                    {
                        if (fi.Length > 0)
                        {
                            results.Add(ReceiptFilenameParser.Parse(fullPath, fi.LastWriteTime));
                        }
                    }
                    else if (EJournalReceiptService.IsCandidateEJournalTextFile(fullPath))
                    {
                        eJournalFiles.Add(fullPath);
                    }
                }
            }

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

    private static bool IsExcludedDirectoryName(string folderName)
    {
        return folderName.Equals(EJournalReceiptService.ZReadingsFolderName, StringComparison.OrdinalIgnoreCase) ||
               folderName.Equals(AppPaths.SentReceiptsFolderName, StringComparison.OrdinalIgnoreCase) ||
               folderName.Equals("Temp", StringComparison.OrdinalIgnoreCase);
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
            if (IsExcludedDirectoryName(segments[i]))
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
