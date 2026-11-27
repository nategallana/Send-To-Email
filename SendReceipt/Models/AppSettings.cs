using SendReceipt.Services;

namespace SendReceipt.Models;

/// <summary>
/// Application configuration persisted per terminal in LocalAppData.
/// </summary>
public sealed class AppSettings
{
    public string WatchFolderPath { get; set; } = @"C:\Restrnt\ImageInv";
    public string SentReceiptsFolderPath { get; set; } = AppPaths.GetDefaultSentReceiptsFolder();
    public bool AutoPopupOnNewReceipt { get; set; } = false;
    public bool EnableGlobalHotkey { get; set; } = true;
    public string HotkeyGesture { get; set; } = "Ctrl+Shift+E";
    public bool StartWithWindows { get; set; } = false;

    public string SmtpProviderPreset { get; set; } = "Gmail";
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    public bool SmtpUseSsl { get; set; } = true;
    public string SenderDisplayName { get; set; } = "Store Receipt";
    public string SenderEmail { get; set; } = string.Empty;
    public string EncryptedSmtpPassword { get; set; } = string.Empty;

    public string EmailSubjectTemplate { get; set; } = "Your Official Receipt - Order #{OrderNo}";
    public string EmailBodyTemplate { get; set; } =
        "Thank you for your purchase!\n\nPlease find attached your official receipt image ({FileName}) for Order #{OrderNo}.";

    public int AutoRetryIntervalSeconds { get; set; } = 60;
    public int MaxRetryAttempts { get; set; } = 20;
}
