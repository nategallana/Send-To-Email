using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Filters and parses wBox ImageInv / Zreports JPEG receipt filenames (including alphanumeric prefixes like SI0003199217-142250.jpg).
/// </summary> 
public static partial class ReceiptFilenameParser
{
    [GeneratedRegex(@"^(?<order>[A-Za-z]{0,4}\d{4,16})-(?<time>\d{6})$", RegexOptions.Compiled)]
    private static partial Regex OrderAndTimeRegex();

    [GeneratedRegex(@"^(?<stamp>\d{14})$", RegexOptions.Compiled)]
    private static partial Regex CompactTimestampRegex();

    [GeneratedRegex(@"^(?<date>\d{8})$", RegexOptions.Compiled)]
    private static partial Regex DateFolderRegex();

    public static bool IsSupportedReceiptImagePath(string? filePath, string? excludedArchiveFolder = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.EndsWith(".SIG", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".TMP", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string ext = Path.GetExtension(fileName);
        if (!ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(excludedArchiveFolder))
        {
            string normalizedFile = NormalizePathForPrefix(filePath);
            string normalizedExcluded = NormalizePathForPrefix(excludedArchiveFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (normalizedFile.StartsWith(normalizedExcluded, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static ReceiptImageItem Parse(string filePath, DateTime? fallbackTimestamp = null)
    {
        string fileName = Path.GetFileName(filePath);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        DateTime fallback = fallbackTimestamp ?? (File.Exists(filePath) ? File.GetLastWriteTime(filePath) : DateTime.Now);

        string orderNo = stem;
        DateTime capturedAt = fallback;

        Match orderTimeMatch = OrderAndTimeRegex().Match(stem);
        if (orderTimeMatch.Success)
        {
            orderNo = orderTimeMatch.Groups["order"].Value;
            string timePart = orderTimeMatch.Groups["time"].Value;
            DateTime baseDate = TryParseParentFolderDate(filePath) ?? fallback.Date;

            if (TimeSpan.TryParseExact(timePart, "hhmmss", CultureInfo.InvariantCulture, out TimeSpan tod))
            {
                capturedAt = baseDate.Date.Add(tod);
            }
        }
        else
        {
            Match compactMatch = CompactTimestampRegex().Match(stem);
            if (compactMatch.Success &&
                DateTime.TryParseExact(compactMatch.Groups["stamp"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
            {
                capturedAt = parsed;
            }
        }

        return new ReceiptImageItem
        {
            FilePath = filePath,
            FileName = fileName,
            OrderNo = orderNo,
            CapturedAt = capturedAt,
            Status = "NEW"
        };
    }

    private static DateTime? TryParseParentFolderDate(string filePath)
    {
        string? parentDir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return null;
        }

        string folderName = Path.GetFileName(parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (DateFolderRegex().IsMatch(folderName) &&
            DateTime.TryParseExact(folderName, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return date;
        }

        return null;
    }

    private static string NormalizePathForPrefix(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
