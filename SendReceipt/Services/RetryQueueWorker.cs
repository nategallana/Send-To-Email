using Serilog;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Background queue worker that dispatches pending receipt emails and archives delivered copies into SENT RECEIPTS.
/// </summary>
public sealed class RetryQueueWorker : IDisposable
{
    private readonly SqliteLedgerService _ledger;
    private readonly SmtpEmailService _smtp;
    private readonly SentReceiptArchiveService _archive;
    private readonly Func<AppSettings> _getSettings;
    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _workerTask;

    public event EventHandler? QueueUpdated;

    public RetryQueueWorker(
        SqliteLedgerService ledger,
        SmtpEmailService smtp,
        SentReceiptArchiveService archive,
        Func<AppSettings> getSettings)
    {
        _ledger = ledger;
        _smtp = smtp;
        _archive = archive;
        _getSettings = getSettings;
    }

    public void Start()
    {
        if (_workerTask is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _workerTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        if (_workerTask is not null)
        {
            try
            {
                await _workerTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
        _cts = null;
        _workerTask = null;
    }

    public Task<int> ProcessQueueOnceAsync(CancellationToken ct = default)
    {
        return ProcessQueueInternalAsync(ct);
    }

    public async Task<(bool SentImmediately, string StatusMessage, string? ArchivedPath)> DispatchNowOrQueueAsync(
        ReceiptImageItem receipt,
        string recipientEmail,
        CancellationToken ct = default)
    {
        string cleanEmail = recipientEmail.Trim();
        long queueId = await _ledger.EnqueueEmailAsync(receipt.FilePath, receipt.OrderNo, cleanEmail, ct);

        AppSettings settings = _getSettings();
        string password = CredentialProtector.Unprotect(settings.EncryptedSmtpPassword);

        try
        {
            await _smtp.SendReceiptAsync(settings, password, receipt.FilePath, receipt.OrderNo, cleanEmail, ct);
            string archivedPath = _archive.ArchiveSentReceipt(receipt.FilePath, cleanEmail, settings.SentReceiptsFolderPath);
            await _ledger.MarkEmailSentAsync(queueId, receipt.FilePath, cleanEmail, archivedPath, ct);

            receipt.Status = "SENT";
            receipt.LastRecipientEmail = cleanEmail;
            receipt.ArchivedPath = archivedPath;
            QueueUpdated?.Invoke(this, EventArgs.Empty);

            return (true, $"Sent to {cleanEmail} and saved to SENT RECEIPTS.", archivedPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Immediate send failed for {File} -> {Recipient}; queued for background retry.", receipt.FileName, cleanEmail);
            await _ledger.MarkEmailAttemptFailedAsync(queueId, receipt.FilePath, cleanEmail, ex.Message, settings.MaxRetryAttempts, ct);

            receipt.Status = "PENDING";
            receipt.LastRecipientEmail = cleanEmail;
            QueueUpdated?.Invoke(this, EventArgs.Empty);

            return (false, $"Queued for retry ({ex.Message}).", null);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int intervalSeconds = Math.Clamp(_getSettings().AutoRetryIntervalSeconds, 15, 3600);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct);
                await ProcessQueueInternalAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unexpected error during retry queue sweep.");
            }
        }
    }

    private async Task<int> ProcessQueueInternalAsync(CancellationToken ct)
    {
        await _sweepLock.WaitAsync(ct);
        int sentCount = 0;
        try
        {
            IReadOnlyList<EmailDispatchRecord> pending = await _ledger.GetPendingEmailsAsync(ct);
            if (pending.Count == 0)
            {
                return 0;
            }

            AppSettings settings = _getSettings();
            string password = CredentialProtector.Unprotect(settings.EncryptedSmtpPassword);

            foreach (EmailDispatchRecord job in pending)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await _smtp.SendReceiptAsync(settings, password, job.ReceiptPath, job.OrderNo, job.RecipientEmail, ct);
                    string archivedPath = _archive.ArchiveSentReceipt(job.ReceiptPath, job.RecipientEmail, settings.SentReceiptsFolderPath);
                    await _ledger.MarkEmailSentAsync(job.Id, job.ReceiptPath, job.RecipientEmail, archivedPath, ct);
                    sentCount++;
                    Log.Information("Retry worker sent queued receipt {OrderNo} -> {Recipient}", job.OrderNo, job.RecipientEmail);
                }
                catch (Exception ex)
                {
                    await _ledger.MarkEmailAttemptFailedAsync(job.Id, job.ReceiptPath, job.RecipientEmail, ex.Message, settings.MaxRetryAttempts, ct);
                    Log.Warning(ex, "Retry attempt failed for queue #{Id} ({Recipient})", job.Id, job.RecipientEmail);
                }
            }

            QueueUpdated?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _sweepLock.Release();
        }

        return sentCount;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _sweepLock.Dispose();
    }
}
