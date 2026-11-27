using System.IO;
using System.Windows.Media;

namespace SendReceipt.Models;

/// <summary>
/// Represents a persisted dispatch job in the SQLite queue/history ledger.
/// </summary>
public sealed class EmailDispatchRecord
{
    public long Id { get; init; }
    public string ReceiptPath { get; init; } = string.Empty;
    public string ArchivedPath { get; init; } = string.Empty;
    public string OrderNo { get; init; } = string.Empty;
    public string RecipientEmail { get; init; } = string.Empty;
    public string Status { get; init; } = "PENDING";
    public int AttemptCount { get; init; }
    public string LastError { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime? SentAt { get; init; }

    public string FileName => string.IsNullOrWhiteSpace(ReceiptPath)
        ? string.Empty
        : Path.GetFileName(ReceiptPath);

    public string ArchivedFileName => string.IsNullOrWhiteSpace(ArchivedPath)
        ? "-"
        : Path.GetFileName(ArchivedPath);

    public string CreatedAtDisplay => CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");
    public string SentAtDisplay => SentAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-";

    public Brush StatusBadgeBackground => Status.ToUpperInvariant() switch
    {
        "SENT" => StatusColors.SentBackground,
        "PENDING" => StatusColors.PendingBackground,
        "FAILED" => StatusColors.FailedBackground,
        _ => StatusColors.NewBackground
    };

    public Brush StatusBadgeForeground => Status.ToUpperInvariant() switch
    {
        "SENT" => StatusColors.SentForeground,
        "PENDING" => StatusColors.PendingForeground,
        "FAILED" => StatusColors.FailedForeground,
        _ => StatusColors.NewForeground
    };
}
