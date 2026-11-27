using System.IO;
using System.Text;
using Serilog;

namespace SendReceipt.Services;

/// <summary>
/// Manages the SENT RECEIPTS archive folder, safely copying sent receipt JPEGs without modifying wBox originals.
/// </summary>
public sealed class SentReceiptArchiveService
{
    public string ResolveAndEnsureBaseFolder(string? configuredFolderPath)
    {
        string primary = string.IsNullOrWhiteSpace(configuredFolderPath)
            ? AppPaths.GetDefaultSentReceiptsFolder()
            : configuredFolderPath.Trim();

        try
        {
            Directory.CreateDirectory(primary);
            return primary;
        }
        catch (Exception ex)
        {
            string fallback = AppPaths.GetFallbackSentReceiptsFolder();
            Log.Warning(ex, "Unable to create SENT RECEIPTS folder at {Primary}; falling back to {Fallback}.", primary, fallback);
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public string ArchiveSentReceipt(
        string sourceReceiptPath,
        string recipientEmail,
        string? configuredFolderPath,
        DateTime? sentAt = null)
    {
        if (!File.Exists(sourceReceiptPath))
        {
            throw new FileNotFoundException("Original receipt image could not be found for archiving.", sourceReceiptPath);
        }

        string rootFolder = ResolveAndEnsureBaseFolder(configuredFolderPath);
        string dateFolderName = (sentAt ?? DateTime.Now).ToString("yyyyMMdd");
        string targetDir = Path.Combine(rootFolder, dateFolderName);
        Directory.CreateDirectory(targetDir);

        string stem = Path.GetFileNameWithoutExtension(sourceReceiptPath);
        string ext = Path.GetExtension(sourceReceiptPath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".jpg";
        }

        string safeRecipient = SanitizeFileToken(recipientEmail);
        string baseName = $"{stem}_{safeRecipient}";
        string destinationPath = Path.Combine(targetDir, baseName + ext);

        int counter = 2;
        while (File.Exists(destinationPath))
        {
            destinationPath = Path.Combine(targetDir, $"{baseName}_{counter}{ext}");
            counter++;
        }

        using (var src = new FileStream(sourceReceiptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }

        return destinationPath;
    }

    public static string SanitizeFileToken(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return "recipient";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch))
            {
                sb.Append('_');
            }
            else if (ch == '@')
            {
                sb.Append("_at_");
            }
            else
            {
                sb.Append(ch);
            }
        }

        string cleaned = sb.ToString();
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }
}
