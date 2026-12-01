using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Serilog;
using SendReceipt.Models;
using SendReceipt.Services;

namespace SendReceipt.ViewModels;

/// <summary>
/// Coordinates receipt watching, preview loading, email validation/sending, SENT RECEIPTS archive, queue history, and settings.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    public const int MinPreviewZoomPercent = 40;
    public const int MaxPreviewZoomPercent = 300;

    private readonly SettingsService _settingsService;
    private readonly SqliteLedgerService _ledger;
    private readonly ReceiptWatcherService _watcher;
    private readonly SmtpEmailService _smtp;
    private readonly SentReceiptArchiveService _archive;
    private readonly RetryQueueWorker _retryWorker;
    private readonly AutoStartupService _autoStartup;
    private readonly GlobalHotkeyService _hotkeyService;

    private readonly List<ReceiptImageItem> _allReceipts = [];

    private AppSettings _settings = new();
    private ReceiptImageItem? _selectedReceipt;
    private ImageSource? _previewImageSource;
    private int _previewZoomPercent = 100;
    private string _receiptSearchText = string.Empty;
    private string _customerEmailInput = string.Empty;
    private bool _isSuggestionsOpen;
    private int _selectedTabIndex;

    private string _statusMessage = "Ready";
    private bool _isStatusError;
    private bool _isBusy;
    private string _watchFolderStatus = "Initializing...";
    private int _pendingQueueCount;
    private string _resolvedSentReceiptsFolder = string.Empty;

    private string _historyFilter = "All";
    private EmailDispatchRecord? _selectedDispatchRecord;
    private bool _startupSettingsLoaded;
    private int _previewLoadVersion;

    // Settings editor fields
    private string _settingsWatchFolder = string.Empty;
    private string _settingsSentReceiptsFolder = string.Empty;
    private bool _settingsAutoPopup;
    private bool _settingsEnableHotkey = true;
    private string _settingsHotkeyGesture = "Ctrl+Shift+E";
    private bool _settingsStartWithWindows;
    private string _settingsSmtpPreset = "Gmail";
    private string _settingsSmtpHost = "smtp.gmail.com";
    private int _settingsSmtpPort = 587;
    private bool _settingsSmtpUseSsl = true;
    private string _settingsSenderDisplayName = "Store Receipt";
    private string _settingsSenderEmail = string.Empty;
    private string _settingsSubjectTemplate = string.Empty;
    private string _settingsBodyTemplate = string.Empty;
    private string _settingsTestRecipient = string.Empty;
    private string _settingsStatusMessage = string.Empty;
    private bool _settingsStatusIsError;
    private string _smtpPresetHint = string.Empty;
    private bool _hasSavedPassword;
    private string _hotkeyRegistrationStatus = string.Empty;

    public event EventHandler? FocusEmailInputRequested;
    public event EventHandler? RequestShowWindow;
    public event EventHandler? RequestHideToTray;
    public event EventHandler<(string Title, string Message, bool IsError)>? BalloonNotificationRequested;
    public event EventHandler<string>? SavedPasswordLoaded;

    public MainViewModel(
        SettingsService settingsService,
        SqliteLedgerService ledger,
        ReceiptWatcherService watcher,
        SmtpEmailService smtp,
        SentReceiptArchiveService archive,
        RetryQueueWorker retryWorker,
        AutoStartupService autoStartup,
        GlobalHotkeyService hotkeyService)
    {
        _settingsService = settingsService;
        _ledger = ledger;
        _watcher = watcher;
        _smtp = smtp;
        _archive = archive;
        _retryWorker = retryWorker;
        _autoStartup = autoStartup;
        _hotkeyService = hotkeyService;

        _watcher.ReceiptCaptured += OnWatcherReceiptCaptured;
        _watcher.WatchFolderStatusChanged += (_, msg) => RunOnUi(() => WatchFolderStatus = msg);
        _retryWorker.QueueUpdated += async (_, _) => await RefreshHistoryAndCountsAsync();

        SendReceiptCommand = new AsyncRelayCommand(SendSelectedReceiptAsync, () => SelectedReceipt is not null && !IsBusy);
        RefreshCommand = new AsyncRelayCommand(RefreshAllAsync);
        HideToTrayCommand = new RelayCommand(() => RequestHideToTray?.Invoke(this, EventArgs.Empty));
        OpenSentReceiptsFolderCommand = new RelayCommand(OpenSentReceiptsFolder);
        ZoomInCommand = new RelayCommand(() => PreviewZoomPercent = Math.Min(MaxPreviewZoomPercent, PreviewZoomPercent + 20));
        ZoomOutCommand = new RelayCommand(() => PreviewZoomPercent = Math.Max(MinPreviewZoomPercent, PreviewZoomPercent - 20));
        ZoomResetCommand = new RelayCommand(() => PreviewZoomPercent = 100);
        SelectEmailSuggestionCommand = new RelayCommand(param =>
        {
            if (param is string email)
            {
                _customerEmailInput = email;
                OnPropertyChanged(nameof(CustomerEmailInput));
                IsSuggestionsOpen = false;
                FocusEmailInputRequested?.Invoke(this, EventArgs.Empty);
            }
        });

        RetrySelectedCommand = new AsyncRelayCommand(RetrySelectedDispatchAsync, () => SelectedDispatchRecord is not null);
        RetryAllPendingCommand = new AsyncRelayCommand(RetryAllPendingAsync);

        ApplySmtpPresetCommand = new RelayCommand(param =>
        {
            if (param is string preset)
            {
                ApplySmtpPreset(preset);
            }
        });
        SaveSettingsCommand = new RelayCommand(_ => { }); // Bound via MainWindow with PasswordBox parameter or direct call
        SendTestEmailCommand = new RelayCommand(_ => { });
    }

    public ObservableCollection<ReceiptImageItem> FilteredReceipts { get; } = [];
    public ObservableCollection<string> EmailSuggestions { get; } = [];
    public ObservableCollection<EmailDispatchRecord> DispatchHistory { get; } = [];

    public IReadOnlyList<string> HistoryFilterOptions { get; } = ["All", "Pending / Failed", "Sent"];
    public IReadOnlyList<string> AvailableHotkeys => GlobalHotkeyService.AvailableGestures;

    public AsyncRelayCommand SendReceiptCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand HideToTrayCommand { get; }
    public RelayCommand OpenSentReceiptsFolderCommand { get; }
    public RelayCommand ZoomInCommand { get; }
    public RelayCommand ZoomOutCommand { get; }
    public RelayCommand ZoomResetCommand { get; }
    public RelayCommand SelectEmailSuggestionCommand { get; }
    public AsyncRelayCommand RetrySelectedCommand { get; }
    public AsyncRelayCommand RetryAllPendingCommand { get; }
    public RelayCommand ApplySmtpPresetCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand SendTestEmailCommand { get; }

    public ReceiptImageItem? SelectedReceipt
    {
        get => _selectedReceipt;
        set
        {
            if (SetProperty(ref _selectedReceipt, value))
            {
                LoadPreviewImage(value?.FilePath);
                SendReceiptCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(HasSelectedReceipt));
                OnPropertyChanged(nameof(HasNoSelectedReceipt));
            }
        }
    }

    public bool HasSelectedReceipt => SelectedReceipt is not null;
    public bool HasNoSelectedReceipt => SelectedReceipt is null;

    public ImageSource? PreviewImageSource
    {
        get => _previewImageSource;
        private set => SetProperty(ref _previewImageSource, value);
    }

    public int PreviewZoomPercent
    {
        get => _previewZoomPercent;
        set
        {
            int clamped = Math.Clamp(value, MinPreviewZoomPercent, MaxPreviewZoomPercent);
            if (SetProperty(ref _previewZoomPercent, clamped))
            {
                OnPropertyChanged(nameof(PreviewDisplayWidth));
                OnPropertyChanged(nameof(PreviewZoomLabel));
            }
        }
    }

    public static double CalculatePinchZoomPercent(double currentZoomPercent, double scaleFactor)
    {
        if (double.IsNaN(scaleFactor) || double.IsInfinity(scaleFactor) || scaleFactor <= 0)
        {
            return Math.Clamp(currentZoomPercent, MinPreviewZoomPercent, MaxPreviewZoomPercent);
        }

        return Math.Clamp(currentZoomPercent * scaleFactor, MinPreviewZoomPercent, MaxPreviewZoomPercent);
    }

    public double PreviewDisplayWidth => Math.Round(300.0 * _previewZoomPercent / 100.0);
    public string PreviewZoomLabel => $"{_previewZoomPercent}%";

    public string ReceiptSearchText
    {
        get => _receiptSearchText;
        set
        {
            if (SetProperty(ref _receiptSearchText, value))
            {
                OnPropertyChanged(nameof(IsReceiptSearchEmpty));
                ApplyReceiptFilter(preserveSelection: true);
            }
        }
    }

    public bool IsReceiptSearchEmpty => string.IsNullOrEmpty(_receiptSearchText);

    public string CustomerEmailInput
    {
        get => _customerEmailInput;
        set
        {
            if (SetProperty(ref _customerEmailInput, value))
            {
                _ = RefreshEmailSuggestionsAsync(value);
            }
        }
    }

    public bool IsSuggestionsOpen
    {
        get => _isSuggestionsOpen;
        set => SetProperty(ref _isSuggestionsOpen, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public bool IsStatusError
    {
        get => _isStatusError;
        set => SetProperty(ref _isStatusError, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                SendReceiptCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string WatchFolderStatus
    {
        get => _watchFolderStatus;
        set => SetProperty(ref _watchFolderStatus, value);
    }

    public int PendingQueueCount
    {
        get => _pendingQueueCount;
        set
        {
            if (SetProperty(ref _pendingQueueCount, value))
            {
                OnPropertyChanged(nameof(QueueBadgeText));
                OnPropertyChanged(nameof(HasPendingQueue));
            }
        }
    }

    public bool HasPendingQueue => PendingQueueCount > 0;
    public string QueueBadgeText => PendingQueueCount > 0 ? $"{PendingQueueCount} Queued" : "Queue Clear";

    public string ResolvedSentReceiptsFolder
    {
        get => _resolvedSentReceiptsFolder;
        private set => SetProperty(ref _resolvedSentReceiptsFolder, value);
    }

    public string HistoryFilter
    {
        get => _historyFilter;
        set
        {
            if (SetProperty(ref _historyFilter, value))
            {
                _ = RefreshHistoryAndCountsAsync();
            }
        }
    }

    public EmailDispatchRecord? SelectedDispatchRecord
    {
        get => _selectedDispatchRecord;
        set
        {
            if (SetProperty(ref _selectedDispatchRecord, value))
            {
                RetrySelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SettingsWatchFolder
    {
        get => _settingsWatchFolder;
        set => SetProperty(ref _settingsWatchFolder, value);
    }

    public string SettingsSentReceiptsFolder
    {
        get => _settingsSentReceiptsFolder;
        set => SetProperty(ref _settingsSentReceiptsFolder, value);
    }

    public bool SettingsAutoPopup
    {
        get => _settingsAutoPopup;
        set => SetProperty(ref _settingsAutoPopup, value);
    }

    public bool SettingsEnableHotkey
    {
        get => _settingsEnableHotkey;
        set => SetProperty(ref _settingsEnableHotkey, value);
    }

    public string SettingsHotkeyGesture
    {
        get => _settingsHotkeyGesture;
        set => SetProperty(ref _settingsHotkeyGesture, value);
    }

    public bool SettingsStartWithWindows
    {
        get => _settingsStartWithWindows;
        set => SetProperty(ref _settingsStartWithWindows, value);
    }

    public string SettingsSmtpPreset
    {
        get => _settingsSmtpPreset;
        set => SetProperty(ref _settingsSmtpPreset, value);
    }

    public string SettingsSmtpHost
    {
        get => _settingsSmtpHost;
        set => SetProperty(ref _settingsSmtpHost, value);
    }

    public int SettingsSmtpPort
    {
        get => _settingsSmtpPort;
        set => SetProperty(ref _settingsSmtpPort, value);
    }

    public bool SettingsSmtpUseSsl
    {
        get => _settingsSmtpUseSsl;
        set => SetProperty(ref _settingsSmtpUseSsl, value);
    }

    public string SettingsSenderDisplayName
    {
        get => _settingsSenderDisplayName;
        set => SetProperty(ref _settingsSenderDisplayName, value);
    }

    public string SettingsSenderEmail
    {
        get => _settingsSenderEmail;
        set => SetProperty(ref _settingsSenderEmail, value);
    }

    public string SettingsSubjectTemplate
    {
        get => _settingsSubjectTemplate;
        set => SetProperty(ref _settingsSubjectTemplate, value);
    }

    public string SettingsBodyTemplate
    {
        get => _settingsBodyTemplate;
        set => SetProperty(ref _settingsBodyTemplate, value);
    }

    public string SettingsTestRecipient
    {
        get => _settingsTestRecipient;
        set => SetProperty(ref _settingsTestRecipient, value);
    }

    public string SettingsStatusMessage
    {
        get => _settingsStatusMessage;
        set => SetProperty(ref _settingsStatusMessage, value);
    }

    public bool SettingsStatusIsError
    {
        get => _settingsStatusIsError;
        set => SetProperty(ref _settingsStatusIsError, value);
    }

    public string SmtpPresetHint
    {
        get => _smtpPresetHint;
        set => SetProperty(ref _smtpPresetHint, value);
    }

    public bool HasSavedPassword
    {
        get => _hasSavedPassword;
        set
        {
            if (SetProperty(ref _hasSavedPassword, value))
            {
                OnPropertyChanged(nameof(SavedPasswordStatusText));
            }
        }
    }

    public string SavedPasswordStatusText => HasSavedPassword
        ? "Password saved locally (Windows DPAPI encrypted)."
        : "Not configured yet. Enter your SMTP password or App Password.";

    public string GetDecryptedSmtpPassword() => CredentialProtector.Unprotect(_settings.EncryptedSmtpPassword);

    public string HotkeyRegistrationStatus
    {
        get => _hotkeyRegistrationStatus;
        set => SetProperty(ref _hotkeyRegistrationStatus, value);
    }

    public string CurrentExePath => AppPaths.GetExecutablePath();

    public string ExePathLengthSummary
    {
        get
        {
            int len = CurrentExePath.Length;
            return len <= 32
                ? $"{len} / 32 chars (Fits wBox limit)"
                : $"{len} / 32 chars (Too long for wBox — deploy to e.g. C:\\SendMail\\SendReceipt.exe)";
        }
    }

    public bool IsExePathWithinWBoxLimit => CurrentExePath.Length <= 32;

    public AppSettings CurrentSettings => _settings;

    public void LoadStartupSettings()
    {
        if (_startupSettingsLoaded)
        {
            return;
        }

        _startupSettingsLoaded = true;
        _settings = _settingsService.Load();
        if (_autoStartup.IsAutoStartEnabled())
        {
            _settings.StartWithWindows = true;
        }

        LoadSettingsIntoEditor(_settings);
        ResolvedSentReceiptsFolder = _archive.ResolveAndEnsureBaseFolder(_settings.SentReceiptsFolderPath);
        ApplyGlobalHotkey();
        _watcher.StartWatching(_settings.WatchFolderPath, ResolvedSentReceiptsFolder);

        StatusMessage = string.IsNullOrWhiteSpace(_settings.WatchFolderPath)
            ? "Watch folder is not configured yet. Open '3. Settings' to select a receipt folder."
            : "Loading receipts...";
    }

    public async Task InitializeAsync()
    {
        LoadStartupSettings();

        await _ledger.InitializeAsync();

        await Task.WhenAll(
            ScanAndSyncWatchFolderAsync(),
            RefreshHistoryAndCountsAsync(),
            RefreshEmailSuggestionsAsync(string.Empty));

        _retryWorker.Start();

        SelectedReceipt ??= FilteredReceipts.FirstOrDefault();
        StatusMessage = string.IsNullOrWhiteSpace(_settings.WatchFolderPath)
            ? "Watch folder is not configured yet. Open '3. Settings' to select a receipt folder."
            : "Ready";
    }

    public async Task ActivateLatestForOperatorAsync()
    {
        await ScanAndSyncWatchFolderAsync();
        RunOnUi(() =>
        {
            ReceiptSearchText = string.Empty;
            SelectedTabIndex = 0;
            SelectedReceipt = FilteredReceipts.FirstOrDefault();
            IsStatusError = false;
            StatusMessage = SelectedReceipt is not null
                ? $"Ready to email {SelectedReceipt.DisplayOrder} ({SelectedReceipt.FileName})."
                : $"No receipt JPEGs found yet in {_settings.WatchFolderPath}.";
            RequestShowWindow?.Invoke(this, EventArgs.Empty);
            FocusEmailInputRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    public async Task TriggerEodSyncAsync()
    {
        int sent = await _retryWorker.ProcessQueueOnceAsync();
        await RefreshAllAsync();
        if (sent > 0)
        {
            BalloonNotificationRequested?.Invoke(
                this,
                ("wBox Send-To-Email", $"End-of-Day sweep delivered {sent} queued receipt(s).", false));
        }
    }

    public async Task RefreshAllAsync()
    {
        await ScanAndSyncWatchFolderAsync();
        await RefreshHistoryAndCountsAsync();
    }

    public async Task RefreshEmailSuggestionsAsync(string query)
    {
        try
        {
            IReadOnlyList<string> matches = await _ledger.SearchCustomerEmailsAsync(query, 8);
            RunOnUi(() =>
            {
                EmailSuggestions.Clear();
                foreach (string email in matches)
                {
                    EmailSuggestions.Add(email);
                }

                string trimmed = (query ?? string.Empty).Trim();
                if (EmailSuggestions.Count == 0 ||
                    (EmailSuggestions.Count == 1 && EmailSuggestions[0].Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    IsSuggestionsOpen = false;
                }
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed querying customer email suggestions.");
        }
    }

    public void SaveSettings(string? newPlainPassword)
    {
        if (!SmtpEmailService.IsValidEmail(SettingsSenderEmail) && !string.IsNullOrWhiteSpace(SettingsSenderEmail))
        {
            SettingsStatusIsError = true;
            SettingsStatusMessage = "Sender Email format looks invalid.";
            return;
        }

        if (SettingsSmtpPort <= 0 || SettingsSmtpPort > 65535)
        {
            SettingsStatusIsError = true;
            SettingsStatusMessage = "SMTP Port must be between 1 and 65535.";
            return;
        }

        string encryptedPassword = !string.IsNullOrEmpty(newPlainPassword)
            ? CredentialProtector.Protect(newPlainPassword)
            : _settings.EncryptedSmtpPassword;

        var updated = new AppSettings
        {
            WatchFolderPath = SettingsWatchFolder?.Trim() ?? string.Empty,
            SentReceiptsFolderPath = string.IsNullOrWhiteSpace(SettingsSentReceiptsFolder)
                ? AppPaths.GetDefaultSentReceiptsFolder()
                : SettingsSentReceiptsFolder.Trim(),
            AutoPopupOnNewReceipt = SettingsAutoPopup,
            EnableGlobalHotkey = SettingsEnableHotkey,
            HotkeyGesture = string.IsNullOrWhiteSpace(SettingsHotkeyGesture) ? "Ctrl+Shift+E" : SettingsHotkeyGesture.Trim(),
            StartWithWindows = SettingsStartWithWindows,
            SmtpProviderPreset = SettingsSmtpPreset,
            SmtpHost = SettingsSmtpHost.Trim(),
            SmtpPort = SettingsSmtpPort,
            SmtpUseSsl = SettingsSmtpUseSsl,
            SenderDisplayName = SettingsSenderDisplayName.Trim(),
            SenderEmail = SettingsSenderEmail.Trim(),
            EncryptedSmtpPassword = encryptedPassword,
            EmailSubjectTemplate = SettingsSubjectTemplate,
            EmailBodyTemplate = SettingsBodyTemplate,
            AutoRetryIntervalSeconds = _settings.AutoRetryIntervalSeconds,
            MaxRetryAttempts = _settings.MaxRetryAttempts
        };

        _settingsService.Save(updated);
        _settings = updated;
        HasSavedPassword = !string.IsNullOrEmpty(_settings.EncryptedSmtpPassword);

        ResolvedSentReceiptsFolder = _archive.ResolveAndEnsureBaseFolder(_settings.SentReceiptsFolderPath);
        _autoStartup.SetAutoStart(_settings.StartWithWindows);
        ApplyGlobalHotkey();

        _watcher.StartWatching(_settings.WatchFolderPath, ResolvedSentReceiptsFolder);
        _ = RefreshAllAsync();

        SettingsStatusIsError = false;
        SettingsStatusMessage = $"Settings saved. SENT RECEIPTS folder: {ResolvedSentReceiptsFolder}";
    }

    public async Task SendTestEmailAsync(string? newPlainPassword)
    {
        string testRecipient = string.IsNullOrWhiteSpace(SettingsTestRecipient)
            ? SettingsSenderEmail
            : SettingsTestRecipient.Trim();

        string effectivePassword = !string.IsNullOrEmpty(newPlainPassword)
            ? newPlainPassword
            : CredentialProtector.Unprotect(_settings.EncryptedSmtpPassword);

        var draftSettings = new AppSettings
        {
            SmtpHost = SettingsSmtpHost.Trim(),
            SmtpPort = SettingsSmtpPort,
            SmtpUseSsl = SettingsSmtpUseSsl,
            SenderDisplayName = SettingsSenderDisplayName.Trim(),
            SenderEmail = SettingsSenderEmail.Trim()
        };

        IsBusy = true;
        SettingsStatusIsError = false;
        SettingsStatusMessage = $"Sending test email to {testRecipient}...";

        try
        {
            await _smtp.SendTestEmailAsync(draftSettings, effectivePassword, testRecipient);
            SettingsStatusIsError = false;
            SettingsStatusMessage = $"Test email delivered to {testRecipient}!";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SMTP test email failed.");
            SettingsStatusIsError = true;
            SettingsStatusMessage = $"SMTP test failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ApplySmtpPreset(string preset)
    {
        SettingsSmtpPreset = preset;
        var (host, port, ssl, hint) = SmtpEmailService.GetPresetDefaults(preset);
        if (!string.IsNullOrEmpty(host))
        {
            SettingsSmtpHost = host;
        }
        SettingsSmtpPort = port;
        SettingsSmtpUseSsl = ssl;
        SmtpPresetHint = hint;
    }

    public void OpenSentReceiptsFolder()
    {
        try
        {
            string folder = _archive.ResolveAndEnsureBaseFolder(_settings.SentReceiptsFolderPath);
            ResolvedSentReceiptsFolder = folder;
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to open SENT RECEIPTS folder: {ex.Message}";
            IsStatusError = true;
        }
    }

    private async Task SendSelectedReceiptAsync()
    {
        if (SelectedReceipt is null)
        {
            IsStatusError = true;
            StatusMessage = "Select a receipt JPEG first.";
            return;
        }

        string email = CustomerEmailInput.Trim();
        if (!SmtpEmailService.IsValidEmail(email))
        {
            IsStatusError = true;
            StatusMessage = "Please enter a valid customer email address (e.g. customer@gmail.com).";
            FocusEmailInputRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        IsBusy = true;
        IsStatusError = false;
        IsSuggestionsOpen = false;
        StatusMessage = $"Sending {SelectedReceipt.FileName} to {email}...";

        try
        {
            var (sentImmediately, msg, _) = await _retryWorker.DispatchNowOrQueueAsync(SelectedReceipt, email);
            IsStatusError = !sentImmediately;
            StatusMessage = msg;

            await RefreshHistoryAndCountsAsync();
            await RefreshEmailSuggestionsAsync(string.Empty);

            if (sentImmediately)
            {
                CustomerEmailInput = string.Empty;
                BalloonNotificationRequested?.Invoke(
                    this,
                    ("Receipt Emailed", $"{SelectedReceipt.DisplayOrder} sent to {email}", false));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RetrySelectedDispatchAsync()
    {
        if (SelectedDispatchRecord is null)
        {
            return;
        }

        await _ledger.RequeueEmailAsync(
            SelectedDispatchRecord.Id,
            SelectedDispatchRecord.ReceiptPath,
            SelectedDispatchRecord.RecipientEmail);

        int sent = await _retryWorker.ProcessQueueOnceAsync();
        await RefreshAllAsync();
        StatusMessage = sent > 0
            ? $"Resent {SelectedDispatchRecord.RecipientEmail} successfully."
            : "Retry attempted — check Last Error column for details.";
        IsStatusError = sent == 0;
    }

    private async Task RetryAllPendingAsync()
    {
        IReadOnlyList<EmailDispatchRecord> allFailed = await _ledger.GetDispatchHistoryAsync("PENDING_OR_FAILED", 200);
        foreach (EmailDispatchRecord record in allFailed.Where(r => r.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase)))
        {
            await _ledger.RequeueEmailAsync(record.Id, record.ReceiptPath, record.RecipientEmail);
        }

        int sent = await _retryWorker.ProcessQueueOnceAsync();
        await RefreshAllAsync();
        StatusMessage = sent > 0
            ? $"Delivered {sent} queued receipt(s)."
            : "No queued emails could be delivered yet.";
        IsStatusError = false;
    }

    private async Task ScanAndSyncWatchFolderAsync()
    {
        string watchFolder = _settings.WatchFolderPath;
        string archiveFolder = ResolvedSentReceiptsFolder;

        IReadOnlyList<ReceiptImageItem> diskItems = await Task.Run(() =>
            _watcher.ScanExisting(watchFolder, archiveFolder));

        if (diskItems.Count > 0)
        {
            await _ledger.UpsertReceiptsBatchAsync(diskItems);
        }

        var activePaths = new HashSet<string>(
            diskItems.Select(d => d.FilePath),
            StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<ReceiptImageItem> merged = await _ledger.GetRecentReceiptsAsync(250);
        var activeReceipts = merged
            .Where(item => activePaths.Contains(item.FilePath))
            .OrderByDescending(item => item.CapturedAt)
            .ThenByDescending(item => item.OrderNo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        RunOnUi(() =>
        {
            string? selectedPath = SelectedReceipt?.FilePath;
            _allReceipts.Clear();
            _allReceipts.AddRange(activeReceipts);
            ApplyReceiptFilter(preserveSelection: true, preferredPath: selectedPath);
        });
    }

    private async Task RefreshHistoryAndCountsAsync()
    {
        string filterKey = HistoryFilter switch
        {
            "Sent" => "SENT",
            "Pending / Failed" => "PENDING_OR_FAILED",
            _ => "ALL"
        };

        IReadOnlyList<EmailDispatchRecord> records = await _ledger.GetDispatchHistoryAsync(filterKey, 250);
        int pendingCount = await _ledger.GetPendingCountAsync();

        RunOnUi(() =>
        {
            DispatchHistory.Clear();
            foreach (EmailDispatchRecord r in records)
            {
                DispatchHistory.Add(r);
            }
            PendingQueueCount = pendingCount;
        });
    }

    private async void OnWatcherReceiptCaptured(object? sender, ReceiptImageItem item)
    {
        try
        {
            await _ledger.UpsertReceiptAsync(item);
            bool shouldAutoPopup = _settings.AutoPopupOnNewReceipt &&
                                   await _ledger.TryClaimAutoPromptAsync(item.FilePath, item.OrderNo);

            await ScanAndSyncWatchFolderAsync();

            RunOnUi(() =>
            {
                if (shouldAutoPopup)
                {
                    SelectedTabIndex = 0;
                    ReceiptSearchText = string.Empty;
                    SelectedReceipt = _allReceipts.FirstOrDefault(r =>
                        r.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase)) ?? _allReceipts.FirstOrDefault();
                    StatusMessage = $"New receipt printed: {item.DisplayOrder}. Enter customer email.";
                    IsStatusError = false;
                    RequestShowWindow?.Invoke(this, EventArgs.Empty);
                    FocusEmailInputRequested?.Invoke(this, EventArgs.Empty);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error handling newly captured receipt {FilePath}", item.FilePath);
        }
    }

    private void ApplyReceiptFilter(bool preserveSelection, string? preferredPath = null)
    {
        string? targetPath = preserveSelection ? (preferredPath ?? SelectedReceipt?.FilePath) : null;
        string search = ReceiptSearchText.Trim();

        FilteredReceipts.Clear();
        foreach (ReceiptImageItem item in _allReceipts)
        {
            if (string.IsNullOrEmpty(search) ||
                item.OrderNo.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.FileName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.LastRecipientEmail.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                FilteredReceipts.Add(item);
            }
        }

        if (!string.IsNullOrEmpty(targetPath))
        {
            SelectedReceipt = FilteredReceipts.FirstOrDefault(r =>
                r.FilePath.Equals(targetPath, StringComparison.OrdinalIgnoreCase))
                ?? FilteredReceipts.FirstOrDefault();
        }
        else
        {
            SelectedReceipt = FilteredReceipts.FirstOrDefault();
        }
    }

    private void LoadPreviewImage(string? filePath)
    {
        int version = Interlocked.Increment(ref _previewLoadVersion);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            PreviewImageSource = null;
            return;
        }

        _ = Task.Run(() =>
        {
            if (!File.Exists(filePath))
            {
                if (Volatile.Read(ref _previewLoadVersion) == version)
                {
                    RunOnUi(() => PreviewImageSource = null);
                }
                return;
            }

            try
            {
                byte[] bytes;
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    bytes = new byte[fs.Length];
                    fs.ReadExactly(bytes);
                }

                using var ms = new MemoryStream(bytes);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.StreamSource = ms;
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();

                if (Volatile.Read(ref _previewLoadVersion) == version)
                {
                    RunOnUi(() =>
                    {
                        if (Volatile.Read(ref _previewLoadVersion) == version)
                        {
                            PreviewImageSource = bi;
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed loading receipt JPEG preview for {Path}", filePath);
                if (Volatile.Read(ref _previewLoadVersion) == version)
                {
                    RunOnUi(() => PreviewImageSource = null);
                }
            }
        });
    }

    private void LoadSettingsIntoEditor(AppSettings s)
    {
        SettingsWatchFolder = s.WatchFolderPath;
        SettingsSentReceiptsFolder = s.SentReceiptsFolderPath;
        SettingsAutoPopup = s.AutoPopupOnNewReceipt;
        SettingsEnableHotkey = s.EnableGlobalHotkey;
        SettingsHotkeyGesture = s.HotkeyGesture;
        SettingsStartWithWindows = s.StartWithWindows;
        SettingsSmtpPreset = s.SmtpProviderPreset;
        SettingsSmtpHost = s.SmtpHost;
        SettingsSmtpPort = s.SmtpPort;
        SettingsSmtpUseSsl = s.SmtpUseSsl;
        SettingsSenderDisplayName = s.SenderDisplayName;
        SettingsSenderEmail = s.SenderEmail;
        SettingsSubjectTemplate = s.EmailSubjectTemplate;
        SettingsBodyTemplate = s.EmailBodyTemplate;
        SettingsTestRecipient = s.SenderEmail;
        HasSavedPassword = !string.IsNullOrEmpty(s.EncryptedSmtpPassword);
        SmtpPresetHint = SmtpEmailService.GetPresetDefaults(s.SmtpProviderPreset).Hint;
        SavedPasswordLoaded?.Invoke(this, GetDecryptedSmtpPassword());
    }

    private void ApplyGlobalHotkey()
    {
        var (_, msg) = _hotkeyService.ApplyGesture(_settings.EnableGlobalHotkey, _settings.HotkeyGesture);
        HotkeyRegistrationStatus = msg;
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }

    public void Dispose()
    {
        _watcher.ReceiptCaptured -= OnWatcherReceiptCaptured;
    }
}
