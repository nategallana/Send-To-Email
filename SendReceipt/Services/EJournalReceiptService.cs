using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Serilog;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Parses wBox (&lt; 10.6) EJournalReceipt text files, separates Z-Readings/EOD reports into a dedicated
/// "Z-READINGS &amp; EOD" folder while leaving customer EJournal files in place, and renders individual
/// customer OR# blocks into thermal receipt JPEGs for preview, emailing, and archiving.
/// </summary>
public sealed partial class EJournalReceiptService
{
    public const string ZReadingsFolderName = "Z-READINGS & EOD";

    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static readonly string[] ReceiptDateTimeFormats =
    [
        "MM/dd/yyyy hh:mm:ss tt",
        "M/d/yyyy hh:mm:ss tt",
        "MM/dd/yyyy h:mm:ss tt",
        "M/d/yyyy h:mm:ss tt",
        "MM/dd/yyyy HH:mm:ss",
        "M/d/yyyy HH:mm:ss"
    ];

    private readonly string _cacheRootDirectory;
    private readonly ConcurrentDictionary<string, CachedEJournalFile> _processedFilesCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedEJournalFile(
        DateTime LastWriteTimeUtc,
        long Length,
        IReadOnlyList<ReceiptImageItem> Items);

    [GeneratedRegex(@"^EJournal\s+\d{8}\s*-\s*\d{8}\.txt$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DateRangeFileNameRegex();

    [GeneratedRegex(@"^EJournal\s+(?<date>\d{8})\.txt$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SingleDateFileNameRegex();

    [GeneratedRegex(@"^\s*\((?<seq>\d+)\)\s*$", RegexOptions.Compiled)]
    private static partial Regex SequenceHeaderLineRegex();

    [GeneratedRegex(@"^\s*(?:OR#|SI\s*#|INV\s*#|Order\s*#)\s*:?\s*(?<or>[A-Za-z0-9\-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OrNumberLineRegex();

    [GeneratedRegex(@"^\s*(?<date>\d{1,2}/\d{1,2}/\d{4})\s+(?<time>\d{1,2}:\d{2}:\d{2}\s*(?:AM|PM)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DateAndTimeLineRegex();

    [GeneratedRegex(@"END OF DAY REPORT|Z\s*Reading|\[Checks Summary\]|Reset Counter\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ZReadingMarkerRegex();

    [GeneratedRegex(@"^\s*\(VOID\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VoidMarkerLineRegex();

    public EJournalReceiptService(string? cacheRootDirectory = null)
    {
        _cacheRootDirectory = string.IsNullOrWhiteSpace(cacheRootDirectory)
            ? Path.Combine(AppPaths.GetAppDataDirectory(), "EJournalCache")
            : cacheRootDirectory;
    }

    public static bool IsCandidateEJournalTextFile(string? filePath, string? excludedArchiveFolder = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string fileName = Path.GetFileName(filePath);
        if (!fileName.StartsWith("EJournal", StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? parentDir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            string parentName = Path.GetFileName(parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (parentName.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                parentName.Equals(ZReadingsFolderName, StringComparison.OrdinalIgnoreCase) ||
                parentName.Equals(AppPaths.SentReceiptsFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(excludedArchiveFolder))
        {
            try
            {
                string fullFile = Path.GetFullPath(filePath);
                string fullExcl = Path.GetFullPath(excludedArchiveFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullFile.StartsWith(fullExcl, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch
            {
            }
        }

        return true;
    }

    /// <summary>
    /// Processes a single EJournal .txt file:
    /// - If it is a pure Z-Reading / EOD report file, moves it into &lt;EJournalFolder&gt;\Z-READINGS &amp; EOD.
    /// - If it contains customer receipts (OR#), leaves the file untouched in place, extracts each OR# block,
    ///   and renders a thermal receipt .jpg image for preview and emailing.
    /// </summary>
    public IReadOnlyList<ReceiptImageItem> ProcessEJournalFile(string txtFilePath)
    {
        var extractedItems = new List<ReceiptImageItem>();
        if (!IsCandidateEJournalTextFile(txtFilePath))
        {
            return extractedItems;
        }

        var fi = new FileInfo(txtFilePath);
        if (!fi.Exists)
        {
            return extractedItems;
        }

        string fileName = fi.Name;
        string parentDir = fi.DirectoryName ?? AppPaths.GetExecutableDirectory();
        string zReadingsDir = Path.Combine(parentDir, ZReadingsFolderName);

        // 1. Date-range files (e.g. "EJournal 09162026 - 10152026.txt") are always Z-Reading / EOD exports.
        if (DateRangeFileNameRegex().IsMatch(fileName))
        {
            MoveFileToZReadingsFolder(txtFilePath, zReadingsDir);
            return extractedItems;
        }

        // Fast path: reuse parsed items if the EJournal .txt file has not changed and its cached JPEGs exist.
        if (_processedFilesCache.TryGetValue(fi.FullName, out CachedEJournalFile? cached) &&
            cached.LastWriteTimeUtc == fi.LastWriteTimeUtc &&
            cached.Length == fi.Length &&
            cached.Items.Count > 0 &&
            cached.Items.All(item => File.Exists(item.FilePath)))
        {
            return cached.Items;
        }

        string content;
        try
        {
            using var fs = new FileStream(txtFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.Latin1, detectEncodingFromByteOrderMarks: true);
            content = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to read EJournal file {Path}", txtFilePath);
            return extractedItems;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return extractedItems;
        }

        DateTime fallbackFileDate = TryParseFileDate(fileName) ?? fi.LastWriteTime.Date;
        IReadOnlyList<EJournalCustomerBlock> customerBlocks = ExtractCustomerBlocks(content, fallbackFileDate);

        // 2. If the file has zero customer OR# receipts and contains Z-Reading / EOD markers, move it to Z-READINGS & EOD.
        if (customerBlocks.Count == 0)
        {
            if (ZReadingMarkerRegex().IsMatch(content))
            {
                MoveFileToZReadingsFolder(txtFilePath, zReadingsDir);
            }
            return extractedItems;
        }

        // 3. Customer receipt EJournal file: leave the original .txt file in place!
        //    Render each individual customer OR# block into a cached .jpg image.
        foreach (EJournalCustomerBlock block in customerBlocks)
        {
            try
            {
                string dateFolder = block.CapturedAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                string timeToken = block.CapturedAt.ToString("HHmmss", CultureInfo.InvariantCulture);
                string safeOr = SentReceiptArchiveService.SanitizeFileToken(block.OrderNo);
                string jpgFileName = $"{safeOr}-{timeToken}.jpg";

                string targetDir = Path.Combine(_cacheRootDirectory, dateFolder);
                Directory.CreateDirectory(targetDir);
                string jpgPath = Path.Combine(targetDir, jpgFileName);

                var jpgInfo = new FileInfo(jpgPath);
                if (!jpgInfo.Exists || jpgInfo.Length == 0)
                {
                    RenderReceiptTextToJpeg(block.Lines, jpgPath);
                }

                extractedItems.Add(new ReceiptImageItem
                {
                    FilePath = jpgPath,
                    FileName = jpgFileName,
                    OrderNo = block.OrderNo,
                    CapturedAt = block.CapturedAt,
                    Status = "NEW"
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed rendering EJournal receipt OR# {OrderNo} from {File}", block.OrderNo, txtFilePath);
            }
        }

        if (extractedItems.Count > 0)
        {
            _processedFilesCache[fi.FullName] = new CachedEJournalFile(fi.LastWriteTimeUtc, fi.Length, extractedItems);
        }

        return extractedItems;
    }

    public static IReadOnlyList<EJournalCustomerBlock> ExtractCustomerBlocks(string content, DateTime fallbackDate)
    {
        var results = new List<EJournalCustomerBlock>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return results;
        }

        string[] rawLines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var rawBlocks = new List<List<string>>();
        List<string>? currentBlock = null;

        foreach (string line in rawLines)
        {
            if (SequenceHeaderLineRegex().IsMatch(line))
            {
                if (currentBlock is not null && currentBlock.Count > 0)
                {
                    rawBlocks.Add(currentBlock);
                }
                currentBlock = [line];
            }
            else
            {
                currentBlock ??= [];
                currentBlock.Add(line);
            }
        }

        if (currentBlock is not null && currentBlock.Count > 0)
        {
            rawBlocks.Add(currentBlock);
        }

        int seqFallbackSeconds = 1;
        foreach (List<string> lines in rawBlocks)
        {
            // Cut off any trailing Z-Reading block if one was appended after the last customer receipt.
            var cleanedLines = new List<string>(lines.Count);
            foreach (string line in lines)
            {
                if (line.Contains("END OF DAY REPORT", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Z Reading", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                cleanedLines.Add(line);
            }

            string joined = string.Join('\n', cleanedLines);
            if (ZReadingMarkerRegex().IsMatch(joined))
            {
                continue;
            }

            if (cleanedLines.Any(l => VoidMarkerLineRegex().IsMatch(l)))
            {
                continue;
            }

            string? orderNo = null;
            DateTime? capturedAt = null;

            foreach (string line in cleanedLines)
            {
                if (orderNo is null)
                {
                    Match orMatch = OrNumberLineRegex().Match(line);
                    if (orMatch.Success)
                    {
                        orderNo = orMatch.Groups["or"].Value.Trim();
                    }
                }

                if (capturedAt is null)
                {
                    Match dtMatch = DateAndTimeLineRegex().Match(line);
                    if (dtMatch.Success)
                    {
                        string combined = $"{dtMatch.Groups["date"].Value.Trim()} {dtMatch.Groups["time"].Value.Trim()}";
                        if (DateTime.TryParseExact(
                                combined,
                                ReceiptDateTimeFormats,
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AllowWhiteSpaces,
                                out DateTime parsedDt))
                        {
                            capturedAt = parsedDt;
                        }
                        else if (DateTime.TryParse(combined, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsedDt))
                        {
                            capturedAt = parsedDt;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(orderNo))
            {
                continue;
            }

            // Trim leading/trailing blank lines
            while (cleanedLines.Count > 0 && string.IsNullOrWhiteSpace(cleanedLines[0]))
            {
                cleanedLines.RemoveAt(0);
            }
            while (cleanedLines.Count > 0 && string.IsNullOrWhiteSpace(cleanedLines[^1]))
            {
                cleanedLines.RemoveAt(cleanedLines.Count - 1);
            }

            DateTime effectiveTimestamp = capturedAt ?? fallbackDate.Date.AddSeconds(seqFallbackSeconds++);
            results.Add(new EJournalCustomerBlock(orderNo, effectiveTimestamp, cleanedLines));
        }

        return results;
    }

    public static void RenderReceiptTextToJpeg(IReadOnlyList<string> lines, string outputJpegPath)
    {
        const int paddingX = 24;
        const int paddingY = 24;
        const int minWidth = 420;

        using var font = CreateMonospaceFont(10.5f);
        int lineHeight;
        int maxLineWidth = 0;

        using (var probeBmp = new Bitmap(1, 1))
        using (var probeG = Graphics.FromImage(probeBmp))
        {
            probeG.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            lineHeight = (int)Math.Ceiling(font.GetHeight(probeG)) + 3;

            foreach (string line in lines)
            {
                string expanded = line.Replace("\t", "    ");
                SizeF size = probeG.MeasureString(expanded, font, PointF.Empty, StringFormat.GenericTypographic);
                int w = (int)Math.Ceiling(size.Width);
                if (w > maxLineWidth)
                {
                    maxLineWidth = w;
                }
            }
        }

        int width = Math.Max(minWidth, maxLineWidth + (paddingX * 2));
        int height = Math.Max(200, (lines.Count * lineHeight) + (paddingY * 2));

        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.White);

            using var borderPen = new Pen(Color.FromArgb(228, 228, 231), 1f);
            g.DrawRectangle(borderPen, 0, 0, width - 1, height - 1);

            using var textBrush = new SolidBrush(Color.FromArgb(24, 24, 27));
            float y = paddingY;
            foreach (string rawLine in lines)
            {
                string line = rawLine.Replace("\t", "    ");
                g.DrawString(line, font, textBrush, paddingX, y, StringFormat.GenericTypographic);
                y += lineHeight;
            }
        }

        string? dir = Path.GetDirectoryName(outputJpegPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (JpegCodec is not null)
        {
            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
            bitmap.Save(outputJpegPath, JpegCodec, encoderParams);
        }
        else
        {
            bitmap.Save(outputJpegPath, ImageFormat.Jpeg);
        }
    }

    private static void MoveFileToZReadingsFolder(string sourcePath, string zReadingsDir)
    {
        try
        {
            Directory.CreateDirectory(zReadingsDir);
            string fileName = Path.GetFileName(sourcePath);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string destPath = Path.Combine(zReadingsDir, fileName);

            int counter = 2;
            while (File.Exists(destPath))
            {
                destPath = Path.Combine(zReadingsDir, $"{stem}_{counter}{ext}");
                counter++;
            }

            File.Move(sourcePath, destPath);
            Log.Information("Separated Z-Reading / EOD file {Source} -> {Dest}", sourcePath, destPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not move Z-Reading file {Source} to {Folder}", sourcePath, zReadingsDir);
        }
    }

    private static DateTime? TryParseFileDate(string fileName)
    {
        Match m = SingleDateFileNameRegex().Match(fileName);
        if (m.Success &&
            DateTime.TryParseExact(m.Groups["date"].Value, "MMddyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
        {
            return dt;
        }

        return null;
    }

    private static Font CreateMonospaceFont(float sizePoints)
    {
        try
        {
            return new Font("Consolas", sizePoints, FontStyle.Regular, GraphicsUnit.Point);
        }
        catch
        {
            return new Font(FontFamily.GenericMonospace, sizePoints, FontStyle.Regular, GraphicsUnit.Point);
        }
    }
}

public sealed record EJournalCustomerBlock(
    string OrderNo,
    DateTime CapturedAt,
    IReadOnlyList<string> Lines);
