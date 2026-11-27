using System.IO;
using System.Windows.Media;

namespace SendReceipt.Models;

/// <summary>
/// Represents a discovered wBox receipt JPEG in the watch folder.
/// </summary>
public sealed class ReceiptImageItem : ObservableObject
{
    private string _status = "NEW";
    private string _lastRecipientEmail = string.Empty;
    private string _archivedPath = string.Empty;

    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string OrderNo { get; init; } = string.Empty;
    public DateTime CapturedAt { get; init; }

    public string Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusBadgeBackground));
                OnPropertyChanged(nameof(StatusBadgeForeground));
            }
        }
    }

    public string LastRecipientEmail
    {
        get => _lastRecipientEmail;
        set
        {
            if (SetProperty(ref _lastRecipientEmail, value))
            {
                OnPropertyChanged(nameof(LastRecipientSummary));
            }
        }
    }

    public string ArchivedPath
    {
        get => _archivedPath;
        set => SetProperty(ref _archivedPath, value);
    }

    public string DisplayOrder => string.IsNullOrWhiteSpace(OrderNo)
        ? Path.GetFileNameWithoutExtension(FileName)
        : $"Order #{OrderNo}";

    public string CapturedAtDisplay => CapturedAt.ToString("yyyy-MM-dd HH:mm:ss");

    public string LastRecipientSummary => string.IsNullOrWhiteSpace(LastRecipientEmail)
        ? "Not sent yet"
        : $"Last: {LastRecipientEmail}";

    public string StatusLabel => Status.ToUpperInvariant() switch
    {
        "SENT" => "SENT",
        "PENDING" => "QUEUED",
        "FAILED" => "RETRYING",
        _ => "NEW"
    };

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

internal static class StatusColors
{
    public static readonly Brush SentBackground = FreezeBrush("#DCFCE7");
    public static readonly Brush SentForeground = FreezeBrush("#15803D");
    public static readonly Brush PendingBackground = FreezeBrush("#FEF3C7");
    public static readonly Brush PendingForeground = FreezeBrush("#B45309");
    public static readonly Brush FailedBackground = FreezeBrush("#FEE2E2");
    public static readonly Brush FailedForeground = FreezeBrush("#B91C1C");
    public static readonly Brush NewBackground = FreezeBrush("#DBEAFE");
    public static readonly Brush NewForeground = FreezeBrush("#1D4ED8");

    private static Brush FreezeBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
