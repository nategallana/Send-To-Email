using System.IO;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text.RegularExpressions;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Validates customer emails and sends raw .jpg receipt attachments via SMTP/STARTTLS.
/// </summary>
public sealed partial class SmtpEmailService
{
    [GeneratedRegex(@"^[^@\s<>]+@[^@\s<>]+\.[^@\s<>]{2,}$", RegexOptions.Compiled)]
    private static partial Regex EmailFormatRegex();

    public static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        string trimmed = email.Trim();
        if (trimmed.Contains("..") || !EmailFormatRegex().IsMatch(trimmed))
        {
            return false;
        }

        return MailAddress.TryCreate(trimmed, out MailAddress? parsed) &&
               string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase);
    }

    public static (string Host, int Port, bool UseSsl, string Hint) GetPresetDefaults(string presetName)
    {
        return presetName switch
        {
            "Gmail" => ("smtp.gmail.com", 587, true, "Gmail requires 2-Step Verification + a 16-character Google App Password."),
            "Microsoft365" => ("smtp.office365.com", 587, true, "Use your Microsoft 365 / Outlook address and password (or App Password if MFA is enabled)."),
            _ => (string.Empty, 587, true, "Enter your mail server hostname and STARTTLS port (usually 587 or 25).")
        };
    }

    public static MailMessage BuildReceiptMailMessage(
        AppSettings settings,
        string receiptPath,
        string orderNo,
        string recipientEmail)
    {
        if (!File.Exists(receiptPath))
        {
            throw new FileNotFoundException("Receipt JPEG file does not exist.", receiptPath);
        }

        if (!IsValidEmail(settings.SenderEmail))
        {
            throw new InvalidOperationException("Sender Email is not configured or invalid. Check Settings.");
        }

        if (!IsValidEmail(recipientEmail))
        {
            throw new ArgumentException("Please enter a valid customer email address.", nameof(recipientEmail));
        }

        string fileName = Path.GetFileName(receiptPath);
        string safeOrder = string.IsNullOrWhiteSpace(orderNo) ? Path.GetFileNameWithoutExtension(receiptPath) : orderNo;

        string subject = ExpandTemplate(
            string.IsNullOrWhiteSpace(settings.EmailSubjectTemplate) ? "Your Official Receipt - Order #{OrderNo}" : settings.EmailSubjectTemplate,
            safeOrder,
            fileName);

        string body = ExpandTemplate(
            string.IsNullOrWhiteSpace(settings.EmailBodyTemplate)
                ? "Thank you for your purchase!\n\nPlease find attached your official receipt image ({FileName}) for Order #{OrderNo}."
                : settings.EmailBodyTemplate,
            safeOrder,
            fileName);

        var from = string.IsNullOrWhiteSpace(settings.SenderDisplayName)
            ? new MailAddress(settings.SenderEmail.Trim())
            : new MailAddress(settings.SenderEmail.Trim(), settings.SenderDisplayName.Trim());

        var message = new MailMessage(from, new MailAddress(recipientEmail.Trim()))
        {
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };

        // Read into MemoryStream so sending never locks wBox's original .jpg file.
        byte[] imageBytes;
        using (var fs = new FileStream(receiptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            imageBytes = new byte[fs.Length];
            fs.ReadExactly(imageBytes);
        }

        var ms = new MemoryStream(imageBytes);
        var attachment = new Attachment(ms, fileName, MediaTypeNames.Image.Jpeg);
        attachment.ContentDisposition!.DispositionType = DispositionTypeNames.Attachment;
        attachment.ContentDisposition.FileName = fileName;
        message.Attachments.Add(attachment);

        return message;
    }

    public async Task SendReceiptAsync(
        AppSettings settings,
        string smtpPassword,
        string receiptPath,
        string orderNo,
        string recipientEmail,
        CancellationToken ct = default)
    {
        ValidateSmtpSettings(settings, smtpPassword);
        using MailMessage message = BuildReceiptMailMessage(settings, receiptPath, orderNo, recipientEmail);
        await SendMessageAsync(settings, smtpPassword, message, ct);
    }

    public async Task SendTestEmailAsync(
        AppSettings settings,
        string smtpPassword,
        string testRecipientEmail,
        CancellationToken ct = default)
    {
        ValidateSmtpSettings(settings, smtpPassword);
        if (!IsValidEmail(testRecipientEmail))
        {
            throw new ArgumentException("Please enter a valid Test Recipient email address.", nameof(testRecipientEmail));
        }

        var from = string.IsNullOrWhiteSpace(settings.SenderDisplayName)
            ? new MailAddress(settings.SenderEmail.Trim())
            : new MailAddress(settings.SenderEmail.Trim(), settings.SenderDisplayName.Trim());

        using var message = new MailMessage(from, new MailAddress(testRecipientEmail.Trim()))
        {
            Subject = "wBox Send-To-Email — SMTP Test Successful",
            Body = $"This is a test email from wBox Send-To-Email on {Environment.MachineName} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}.\n\nYour SMTP sender configuration is working properly.",
            IsBodyHtml = false
        };

        await SendMessageAsync(settings, smtpPassword, message, ct);
    }

    private static void ValidateSmtpSettings(AppSettings settings, string smtpPassword)
    {
        if (string.IsNullOrWhiteSpace(settings.SmtpHost))
        {
            throw new InvalidOperationException("SMTP Host is not configured. Open Settings to configure your sender account.");
        }

        if (settings.SmtpPort <= 0 || settings.SmtpPort > 65535)
        {
            throw new InvalidOperationException("SMTP Port must be between 1 and 65535.");
        }

        if (!IsValidEmail(settings.SenderEmail))
        {
            throw new InvalidOperationException("Sender Email is invalid or empty. Open Settings to configure it.");
        }

        if (string.IsNullOrEmpty(smtpPassword))
        {
            throw new InvalidOperationException("SMTP Password / App Password is empty. Enter it in Settings.");
        }
    }

    private static async Task SendMessageAsync(
        AppSettings settings,
        string smtpPassword,
        MailMessage message,
        CancellationToken ct)
    {
        using var client = new SmtpClient(settings.SmtpHost.Trim(), settings.SmtpPort)
        {
            EnableSsl = settings.SmtpUseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(settings.SenderEmail.Trim(), smtpPassword),
            Timeout = 20000
        };

        await client.SendMailAsync(message, ct);
    }

    private static string ExpandTemplate(string template, string orderNo, string fileName)
    {
        return template
            .Replace("{OrderNo}", orderNo, StringComparison.OrdinalIgnoreCase)
            .Replace("{FileName}", fileName, StringComparison.OrdinalIgnoreCase);
    }
}
