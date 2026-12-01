using System.IO;
using System.Net.Mime;
using Microsoft.Data.Sqlite;
using SendReceipt.Models;
using SendReceipt.Services;
using SendReceipt.ViewModels;
using Xunit;

namespace SendReceipt.Tests;

public sealed class SendReceiptTests : IDisposable
{
    private readonly string _tempRoot;

    public SendReceiptTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SendReceiptTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void ReceiptFilenameParser_IgnoresSigFiles_AndExcludesSentReceiptsFolder()
    {
        string sentFolder = Path.Combine(_tempRoot, "SENT RECEIPTS");
        Assert.True(ReceiptFilenameParser.IsSupportedReceiptImagePath(@"C:\Restrnt\ImageInv\20260626\000000000001-153929.jpg", sentFolder));
        Assert.True(ReceiptFilenameParser.IsSupportedReceiptImagePath(@"C:\Restrnt\ImageInv\20260626\000000000001-153929.JPEG", sentFolder));

        Assert.False(ReceiptFilenameParser.IsSupportedReceiptImagePath(@"C:\Restrnt\ImageInv\20260626\000000000001-153929.jpg.SIG", sentFolder));
        Assert.False(ReceiptFilenameParser.IsSupportedReceiptImagePath(@"C:\Restrnt\ImageInv\20260626\000000000001-153929.tmp", sentFolder));
        Assert.False(ReceiptFilenameParser.IsSupportedReceiptImagePath(Path.Combine(sentFolder, "20260626", "000000000001-153929_user.jpg"), sentFolder));
    }

    [Fact]
    public void ReceiptFilenameParser_ParsesImageInvOrderAndTimestamp_AndZreportTimestamp()
    {
        string imageInvPath = @"C:\Restrnt\ImageInv\20260626\000000000006-160407.jpg";
        ReceiptImageItem parsed = ReceiptFilenameParser.Parse(imageInvPath, new DateTime(2026, 6, 26, 0, 0, 0));

        Assert.Equal("000000000006", parsed.OrderNo);
        Assert.Equal("000000000006-160407.jpg", parsed.FileName);
        Assert.Equal(new DateTime(2026, 6, 26, 16, 4, 7), parsed.CapturedAt);

        string siPrefixedPath = @"C:\Restrnt\ImageInv\20261029\SI0003199217-142250.jpg";
        ReceiptImageItem siParsed = ReceiptFilenameParser.Parse(siPrefixedPath, new DateTime(2026, 10, 29, 0, 0, 0));
        Assert.Equal("SI0003199217", siParsed.OrderNo);
        Assert.Equal(new DateTime(2026, 10, 29, 14, 22, 50), siParsed.CapturedAt);

        string zreportPath = @"C:\Restrnt\Zreports\20220301091741.jpg";
        ReceiptImageItem zParsed = ReceiptFilenameParser.Parse(zreportPath);
        Assert.Equal("20220301091741", zParsed.OrderNo);
        Assert.Equal(new DateTime(2022, 3, 1, 9, 17, 41), zParsed.CapturedAt);
    }

    [Fact]
    public void CredentialProtector_AndSettingsService_RoundTripCleanly()
    {
        const string secret = "my-google-app-password-1234";
        string encrypted = CredentialProtector.Protect(secret);

        Assert.NotEqual(secret, encrypted);
        Assert.Equal(secret, CredentialProtector.Unprotect(encrypted));
        Assert.Equal(string.Empty, CredentialProtector.Unprotect("not-valid-base64!!!"));

        string settingsFile = Path.Combine(_tempRoot, "settings.json");
        var service = new SettingsService(settingsFile);
        Assert.Equal(string.Empty, service.Load().WatchFolderPath);

        var original = new AppSettings
        {
            WatchFolderPath = @"C:\Restrnt\Zreports",
            SentReceiptsFolderPath = Path.Combine(_tempRoot, "SENT RECEIPTS"),
            SenderEmail = "store@example.com",
            EncryptedSmtpPassword = encrypted,
            SmtpPort = 587
        };

        service.Save(original);
        AppSettings loaded = service.Load();

        Assert.Equal(@"C:\Restrnt\Zreports", loaded.WatchFolderPath);
        Assert.Equal("store@example.com", loaded.SenderEmail);
        Assert.Equal(secret, CredentialProtector.Unprotect(loaded.EncryptedSmtpPassword));
    }

    [Fact]
    public void SentReceiptArchiveService_CopiesWithoutModifyingOriginal_AndHandlesCollisions()
    {
        string sourceJpg = Path.Combine(_tempRoot, "000000000001-153929.jpg");
        byte[] sampleBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
        File.WriteAllBytes(sourceJpg, sampleBytes);

        string archiveRoot = Path.Combine(_tempRoot, "SENT RECEIPTS");
        var archiveService = new SentReceiptArchiveService();
        var fixedDate = new DateTime(2026, 11, 26, 14, 30, 0);

        string copy1 = archiveService.ArchiveSentReceipt(sourceJpg, "customer@gmail.com", archiveRoot, fixedDate);
        string copy2 = archiveService.ArchiveSentReceipt(sourceJpg, "customer@gmail.com", archiveRoot, fixedDate);

        Assert.True(File.Exists(sourceJpg)); // Original in wBox folder must remain untouched
        Assert.True(File.Exists(copy1));
        Assert.True(File.Exists(copy2));
        Assert.NotEqual(copy1, copy2);
        Assert.Contains("20261126", copy1);
        Assert.Equal(sampleBytes, File.ReadAllBytes(copy1));
    }

    [Fact]
    public async Task SqliteLedgerService_SupportsQueueAutocompleteAndReprintDeduplication()
    {
        string dbPath = Path.Combine(_tempRoot, "test_ledger.db");
        var ledger = new SqliteLedgerService(dbPath);
        await ledger.InitializeAsync();

        var originalReceipt = new ReceiptImageItem
        {
            FilePath = @"C:\Restrnt\ImageInv\20260626\000000000001-153929.jpg",
            FileName = "000000000001-153929.jpg",
            OrderNo = "000000000001",
            CapturedAt = new DateTime(2026, 6, 26, 15, 39, 29)
        };
        var reprintReceipt = new ReceiptImageItem
        {
            FilePath = @"C:\Restrnt\ImageInv\20260626\000000000001-153930.jpg",
            FileName = "000000000001-153930.jpg",
            OrderNo = "000000000001",
            CapturedAt = new DateTime(2026, 6, 26, 15, 39, 30)
        };

        await ledger.UpsertReceiptsBatchAsync([originalReceipt, reprintReceipt]);

        // First claim for OrderNo 000000000001 succeeds; reprint for same OrderNo is suppressed.
        Assert.True(await ledger.TryClaimAutoPromptAsync(originalReceipt.FilePath, originalReceipt.OrderNo));
        Assert.False(await ledger.TryClaimAutoPromptAsync(reprintReceipt.FilePath, reprintReceipt.OrderNo));

        long queueId = await ledger.EnqueueEmailAsync(originalReceipt.FilePath, originalReceipt.OrderNo, "juan.delacruz@example.com");
        Assert.Equal(1, await ledger.GetPendingCountAsync());

        IReadOnlyList<string> suggestions = await ledger.SearchCustomerEmailsAsync("juan");
        Assert.Contains("juan.delacruz@example.com", suggestions);

        string archivedPath = @"C:\SendMail\SENT RECEIPTS\20260626\000000000001-153929_juan.jpg";
        await ledger.MarkEmailSentAsync(queueId, originalReceipt.FilePath, "juan.delacruz@example.com", archivedPath);
        Assert.Equal(0, await ledger.GetPendingCountAsync());

        IReadOnlyList<EmailDispatchRecord> history = await ledger.GetDispatchHistoryAsync("SENT");
        Assert.Single(history);
        Assert.Equal("SENT", history[0].Status);
        Assert.Equal(archivedPath, history[0].ArchivedPath);
    }

    [Fact]
    public void SmtpEmailService_ValidatesEmails_AndBuildsNonLockingRawJpgAttachment()
    {
        Assert.True(SmtpEmailService.IsValidEmail("customer.name@gmail.com"));
        Assert.True(SmtpEmailService.IsValidEmail("cashier+test@company.com.ph"));
        Assert.False(SmtpEmailService.IsValidEmail(""));
        Assert.False(SmtpEmailService.IsValidEmail("not-an-email"));
        Assert.False(SmtpEmailService.IsValidEmail("missing-tld@localhost"));
        Assert.False(SmtpEmailService.IsValidEmail("double..dot@gmail.com"));

        string jpgPath = Path.Combine(_tempRoot, "000000000005-160255.jpg");
        byte[] payload = [0xFF, 0xD8, 0xFF, 0xDB, 0x01, 0x02, 0x03, 0xFF, 0xD9];
        File.WriteAllBytes(jpgPath, payload);

        var settings = new AppSettings
        {
            SenderDisplayName = "wBox Store",
            SenderEmail = "store@example.com",
            EmailSubjectTemplate = "Receipt #{OrderNo}",
            EmailBodyTemplate = "Attached: {FileName} for #{OrderNo}"
        };

        using var message = SmtpEmailService.BuildReceiptMailMessage(settings, jpgPath, "000000000005", "buyer@example.com");

        Assert.False(message.IsBodyHtml);
        Assert.Equal("Receipt #000000000005", message.Subject);
        Assert.Equal("Attached: 000000000005-160255.jpg for #000000000005", message.Body);
        Assert.Single(message.Attachments);
        Assert.Equal("000000000005-160255.jpg", message.Attachments[0].Name);
        Assert.Equal(MediaTypeNames.Image.Jpeg, message.Attachments[0].ContentType.MediaType);

        // Verify source JPEG on disk is NOT locked while MailMessage is alive.
        using var checkWriteLock = new FileStream(jpgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(payload.Length, checkWriteLock.Length);
    }

    [Fact]
    public void GlobalHotkeyService_ParsesConfiguredGestures()
    {
        Assert.True(GlobalHotkeyService.TryParseGesture("Ctrl+Shift+E", out uint mods, out uint vk));
        Assert.NotEqual(0u, mods);
        Assert.NotEqual(0u, vk);

        Assert.True(GlobalHotkeyService.TryParseGesture("F11", out uint fMods, out uint fVk));
        Assert.Equal(0u, fMods);
        Assert.NotEqual(0u, fVk);

        Assert.False(GlobalHotkeyService.TryParseGesture("", out _, out _));
        Assert.False(GlobalHotkeyService.TryParseGesture("InvalidMod+Z", out _, out _));
    }

    [Fact]
    public void EJournalReceiptService_SeparatesZReadingsIntoFolder_KeepsCustomerReceiptsInPlace_AndRendersJpegs()
    {
        string eJournalDir = Path.Combine(_tempRoot, "EJournalReceipt");
        string cacheDir = Path.Combine(_tempRoot, "EJournalCache");
        Directory.CreateDirectory(eJournalDir);

        string dateRangeZFile = Path.Combine(eJournalDir, "EJournal 10012026 - 10312026.txt");
        File.WriteAllText(dateRangeZFile, "END OF DAY REPORT\nZ Reading\nReset Counter = 0\n");

        string singleDateZFile = Path.Combine(eJournalDir, "EJournal 11222026.txt");
        File.WriteAllText(singleDateZFile, "COCO FRESH TEA & JUICE\nEND OF DAY REPORT\nZ Reading\n[Checks Summary]\nReset Counter = 0\n");

        string customerEJournalFile = Path.Combine(eJournalDir, "EJournal 06262026.txt");
        File.WriteAllText(customerEJournalFile, """
                              (6)                   

                    COCO FRESH TEA & JUICE          
                      TOBISTRO FOODS INC            
                 VAT REG TIN 000-000-000-00000      

            OR#: 000006 
            Cashier: TECHNICAL               Guest:1
            06/26/2026                   04:04:07 PM
            ________________________________________
            1    CoCo Coffee [R]                 100
            ________________________________________
               SubTotal                       100.00
               Amount Due                     100.00
               CASH                           100.00
                Thank you! Please come again!

                              (7)                   

                    COCO FRESH TEA & JUICE          
            OR#: 000007 
            Cashier: TECHNICAL               Guest:1
            06/26/2026                   04:04:59 PM
            ________________________________________
            1    CoCo Coffee w/ Pearl [R]        110
               Amount Due                     110.00
                Thank you! Please come again!
            """);

        var watcher = new ReceiptWatcherService(new EJournalReceiptService(cacheDir));
        IReadOnlyList<ReceiptImageItem> items = watcher.ScanExisting(eJournalDir);

        // 1. Z-Reading files moved into "Z-READINGS & EOD"
        string zFolder = Path.Combine(eJournalDir, EJournalReceiptService.ZReadingsFolderName);
        Assert.False(File.Exists(dateRangeZFile));
        Assert.False(File.Exists(singleDateZFile));
        Assert.True(File.Exists(Path.Combine(zFolder, "EJournal 10012026 - 10312026.txt")));
        Assert.True(File.Exists(Path.Combine(zFolder, "EJournal 11222026.txt")));

        // 2. Customer receipt EJournal file remained in place and did NOT move
        Assert.True(File.Exists(customerEJournalFile));

        // 3. Individual OR# receipts extracted and rendered as .jpg images
        Assert.Equal(2, items.Count);
        Assert.Equal("000007", items[0].OrderNo);
        Assert.Equal("000006", items[1].OrderNo);
        Assert.True(File.Exists(items[0].FilePath));
        Assert.True(File.Exists(items[1].FilePath));
        Assert.True(new FileInfo(items[0].FilePath).Length > 1000);
    }

    [Fact]
    public void MainViewModel_CalculatePinchZoomPercent_ScalesAndClampsWithinBounds()
    {
        Assert.Equal(125.0, MainViewModel.CalculatePinchZoomPercent(100.0, 1.25), precision: 3);
        Assert.Equal(80.0, MainViewModel.CalculatePinchZoomPercent(100.0, 0.8), precision: 3);
        Assert.Equal(MainViewModel.MaxPreviewZoomPercent, MainViewModel.CalculatePinchZoomPercent(250.0, 2.0));
        Assert.Equal(MainViewModel.MinPreviewZoomPercent, MainViewModel.CalculatePinchZoomPercent(60.0, 0.2));
        Assert.Equal(100.0, MainViewModel.CalculatePinchZoomPercent(100.0, double.NaN));
        Assert.Equal(100.0, MainViewModel.CalculatePinchZoomPercent(100.0, 0.0));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
