using System.IO;
using System.Windows;
using Serilog;
using SendReceipt.Services;
using SendReceipt.ViewModels;
using SendReceipt.Views;

namespace SendReceipt;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private SingleInstanceIpcService? _ipcService;
    private ReceiptWatcherService? _watcher;
    private RetryQueueWorker? _retryWorker;
    private GlobalHotkeyService? _hotkeyService;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool startInBackground = e.Args.Any(a =>
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        bool isEodTrigger = e.Args.Any(a =>
            a.Equals("--eod", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/eod", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, SingleInstanceIpcService.MutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            if (!startInBackground)
            {
                string command = isEodTrigger
                    ? SingleInstanceIpcService.CommandEodSync
                    : SingleInstanceIpcService.CommandShowLatest;
                SingleInstanceIpcService.TrySignalExistingInstance(command);
            }

            Shutdown();
            return;
        }

        SetupGlobalExceptionHandling();

        string logDir = AppPaths.GetLogsDirectory();
        Directory.CreateDirectory(logDir);
        string logFilePath = Path.Combine(logDir, "sendreceipt-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                logFilePath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                buffered: true,
                flushToDiskInterval: TimeSpan.FromSeconds(2))
            .CreateLogger();

        Log.Information("wBox Send-To-Email starting from {ExePath}", AppPaths.GetExecutablePath());

        try
        {
            Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var settingsService = new SettingsService();
            var ledger = new SqliteLedgerService();
            var smtp = new SmtpEmailService();
            var archive = new SentReceiptArchiveService();
            var autoStartup = new AutoStartupService();

            _watcher = new ReceiptWatcherService();
            _retryWorker = new RetryQueueWorker(ledger, smtp, archive, () => _viewModel?.CurrentSettings ?? settingsService.Load());
            _hotkeyService = new GlobalHotkeyService();

            _viewModel = new MainViewModel(
                settingsService,
                ledger,
                _watcher,
                smtp,
                archive,
                _retryWorker,
                autoStartup,
                _hotkeyService);

            _mainWindow = new MainWindow(_viewModel);
            Current.MainWindow = _mainWindow;

            // Ensure HWND exists even when started in tray mode so TaskbarIcon & GlobalHotkey work immediately.
            _hotkeyService.AttachWindow(_mainWindow);
            _hotkeyService.HotkeyPressed += async (_, _) => await _viewModel.ActivateLatestForOperatorAsync();

            _ipcService = new SingleInstanceIpcService();
            _ipcService.StartServer(cmd =>
            {
                Dispatcher.InvokeAsync(async () =>
                {
                    if (_viewModel is null)
                    {
                        return;
                    }

                    if (cmd.Equals(SingleInstanceIpcService.CommandEodSync, StringComparison.OrdinalIgnoreCase))
                    {
                        await _viewModel.TriggerEodSyncAsync();
                    }
                    else
                    {
                        await _viewModel.ActivateLatestForOperatorAsync();
                    }
                });
            });

            // Load lightweight local settings and show the window (or hide to tray) immediately
            // before running asynchronous SQLite and watch-folder I/O.
            _viewModel.LoadStartupSettings();

            if (startInBackground)
            {
                _mainWindow.HideToTray();
                Log.Information("Started quietly in System Tray (--background).");
            }
            else
            {
                _mainWindow.OpenFromTray();
            }

            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application startup failed.");
            MessageBox.Show(
                $"SendReceipt failed to start:\n\n{ex.Message}\n\nLogs: {logDir}",
                "SendReceipt Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void SetupGlobalExceptionHandling()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI dispatcher exception.");
            args.Handled = true;
            MessageBox.Show(
                $"Unexpected error:\n\n{args.Exception.Message}\n\nThe tray app will continue running.",
                "SendReceipt Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                Log.Fatal(ex, "Unhandled AppDomain exception.");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved background task exception.");
            args.SetObserved();
        };
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_retryWorker is not null)
            {
                await _retryWorker.StopAsync();
                _retryWorker.Dispose();
            }

            _ipcService?.Dispose();
            _watcher?.Dispose();
            _hotkeyService?.Dispose();
            _viewModel?.Dispose();
            _mainWindow?.DisposeTrayIcon();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error during shutdown cleanup.");
        }
        finally
        {
            if (_singleInstanceMutex is not null)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch
                {
                }
                _singleInstanceMutex.Dispose();
            }

            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }
}
