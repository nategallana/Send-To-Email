using System.IO;

namespace SendReceipt.Services;

/// <summary>
/// Resolves local data, log, executable, and portable SENT RECEIPTS folder paths safely in single-file deployments.
/// </summary>
public static class AppPaths
{
    public const string AppFolderName = "wBoxSendToEmail";
    public const string SentReceiptsFolderName = "SENT RECEIPTS";

    public static string GetAppDataDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);
    }

    public static string GetSettingsFilePath() => Path.Combine(GetAppDataDirectory(), "settings.json");

    public static string GetDatabaseFilePath() => Path.Combine(GetAppDataDirectory(), "send_receipt.db");

    public static string GetLogsDirectory() => Path.Combine(GetAppDataDirectory(), "logs");

    public static string GetExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            if (processPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = Path.ChangeExtension(processPath, ".exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            return processPath;
        }

        string? mainModule = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        return mainModule ?? Path.Combine(AppContext.BaseDirectory, "SendReceipt.exe");
    }

    public static string GetExecutableDirectory()
    {
        string exePath = GetExecutablePath();
        string? dir = Path.GetDirectoryName(exePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            return dir;
        }

        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string GetDefaultSentReceiptsFolder()
    {
        string baseDir = GetExecutableDirectory();
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return Path.Combine(GetAppDataDirectory(), SentReceiptsFolderName);
        }

        return Path.Combine(baseDir, SentReceiptsFolderName);
    }

    public static string GetFallbackSentReceiptsFolder()
    {
        return Path.Combine(GetAppDataDirectory(), SentReceiptsFolderName);
    }
}
