using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;
using SendReceipt.ViewModels;

namespace SendReceipt.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _isExplicitExit;
    private double _activePinchZoomPercent = 100;
    private bool _isManipulatingPreview;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        _viewModel.FocusEmailInputRequested += (_, _) => FocusCustomerEmailInput();
        _viewModel.RequestShowWindow += (_, _) => OpenFromTray();
        _viewModel.RequestHideToTray += (_, _) => HideToTray();
        _viewModel.SavedPasswordLoaded += (_, pwd) => SmtpPasswordBox.Password = pwd ?? string.Empty;
        Loaded += (_, _) =>
        {
            string savedPwd = _viewModel.GetDecryptedSmtpPassword();
            if (!string.IsNullOrEmpty(savedPwd) && string.IsNullOrEmpty(SmtpPasswordBox.Password))
            {
                SmtpPasswordBox.Password = savedPwd;
            }
        };
        _viewModel.BalloonNotificationRequested += (_, info) =>
        {
            TrayIcon.ShowBalloonTip(
                info.Title,
                info.Message,
                info.IsError ? BalloonIcon.Warning : BalloonIcon.Info);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        FitToScreenWorkArea();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnClosing(e);
    }

    public void OpenFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // Brief Topmost pulse ensures we rise reliably over full-screen wBox POS windows.
        Topmost = true;
        Activate();
        Topmost = false;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, 9);
            SetForegroundWindow(hwnd);
        }

        FocusCustomerEmailInput();
    }

    public void HideToTray()
    {
        _viewModel.IsSuggestionsOpen = false;
        ShowInTaskbar = false;
        Hide();
    }

    public void DisposeTrayIcon()
    {
        try
        {
            TrayIcon.Dispose();
        }
        catch
        {
        }
    }

    private void FocusCustomerEmailInput()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_viewModel.SelectedTabIndex == 0 && IsVisible)
            {
                CustomerEmailTextBox.Focus();
                Keyboard.Focus(CustomerEmailTextBox);
                CustomerEmailTextBox.SelectAll();
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void FitToScreenWorkArea()
    {
        Rect workArea = SystemParameters.WorkArea;
        if (Width > workArea.Width)
        {
            Width = Math.Max(MinWidth, workArea.Width - 16);
        }
        if (Height > workArea.Height)
        {
            Height = Math.Max(MinHeight, workArea.Height - 16);
        }

        Left = Math.Max(workArea.Left, workArea.Left + (workArea.Width - Width) / 2);
        Top = Math.Max(workArea.Top, workArea.Top + (workArea.Height - Height) / 2);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsSuggestionsOpen)
            {
                _viewModel.IsSuggestionsOpen = false;
            }
            else
            {
                HideToTray();
            }
            e.Handled = true;
        }
    }

    private void CustomerEmailTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _ = _viewModel.RefreshEmailSuggestionsAsync(_viewModel.CustomerEmailInput);
        if (_viewModel.EmailSuggestions.Count > 0)
        {
            _viewModel.IsSuggestionsOpen = true;
        }
    }

    private void CustomerEmailTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!CustomerEmailTextBox.IsKeyboardFocusWithin)
            {
                _viewModel.IsSuggestionsOpen = false;
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void CustomerEmailTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.IsSuggestionsOpen = false;
            if (_viewModel.SendReceiptCommand.CanExecute(null))
            {
                _viewModel.SendReceiptCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key != Key.Escape && _viewModel.EmailSuggestions.Count > 0)
        {
            _viewModel.IsSuggestionsOpen = true;
        }
    }

    private void EmailSuggestionList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedItem is string email)
        {
            _viewModel.SelectEmailSuggestionCommand.Execute(email);
        }
    }

    private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Delta > 0)
            {
                _viewModel.ZoomInCommand.Execute(null);
            }
            else if (e.Delta < 0)
            {
                _viewModel.ZoomOutCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    private void PreviewScrollViewer_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        if (!_viewModel.HasSelectedReceipt || IsInsideScrollBar(e.OriginalSource as DependencyObject))
        {
            return;
        }

        e.ManipulationContainer = PreviewScrollViewer;
        e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
        _activePinchZoomPercent = _viewModel.PreviewZoomPercent;
        _isManipulatingPreview = true;
        e.Handled = true;
    }

    private void PreviewScrollViewer_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        if (!_isManipulatingPreview || !_viewModel.HasSelectedReceipt)
        {
            return;
        }

        Vector scaleVec = e.DeltaManipulation.Scale;
        double scaleFactor = (scaleVec.X + scaleVec.Y) * 0.5;
        Vector translation = e.DeltaManipulation.Translation;

        double targetH = PreviewScrollViewer.HorizontalOffset - translation.X;
        double targetV = PreviewScrollViewer.VerticalOffset - translation.Y;

        bool hasScale = scaleFactor > 0 && Math.Abs(scaleFactor - 1.0) > 0.001;
        if (hasScale)
        {
            double oldWidth = ReceiptPreviewImage.ActualWidth;
            Point imgTopLeft = ReceiptPreviewImage.TranslatePoint(new Point(0, 0), PreviewScrollViewer);

            _activePinchZoomPercent = MainViewModel.CalculatePinchZoomPercent(_activePinchZoomPercent, scaleFactor);
            int newZoomPercent = (int)Math.Round(_activePinchZoomPercent);

            if (newZoomPercent != _viewModel.PreviewZoomPercent)
            {
                _viewModel.PreviewZoomPercent = newZoomPercent;
                PreviewScrollViewer.UpdateLayout();

                double newWidth = ReceiptPreviewImage.ActualWidth;
                if (oldWidth > 0 && newWidth > 0)
                {
                    double ratio = newWidth / oldWidth;
                    Point origin = e.ManipulationOrigin;
                    double relX = origin.X - imgTopLeft.X;
                    double relY = origin.Y - imgTopLeft.Y;

                    targetH = (relX * ratio) - origin.X - translation.X;
                    targetV = (relY * ratio) - origin.Y - translation.Y;
                }
            }
        }

        PreviewScrollViewer.ScrollToHorizontalOffset(Math.Clamp(targetH, 0, PreviewScrollViewer.ScrollableWidth));
        PreviewScrollViewer.ScrollToVerticalOffset(Math.Clamp(targetV, 0, PreviewScrollViewer.ScrollableHeight));
        e.Handled = true;
    }

    private void PreviewScrollViewer_ManipulationInertiaStarting(object sender, ManipulationInertiaStartingEventArgs e)
    {
        if (!_isManipulatingPreview)
        {
            return;
        }

        e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
        e.Handled = true;
    }

    private void PreviewScrollViewer_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
    {
        _isManipulatingPreview = false;
    }

    private void PreviewScrollViewer_ManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e)
    {
        // Prevent the entire WPF window from bouncing when touch-panning past receipt edges on POS screens.
        e.Handled = true;
    }

    private static bool IsInsideScrollBar(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ScrollBar)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void BrowseWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select wBox Receipt Watch Folder",
            InitialDirectory = System.IO.Directory.Exists(_viewModel.SettingsWatchFolder)
                ? _viewModel.SettingsWatchFolder
                : @"C:\"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.SettingsWatchFolder = dialog.FolderName;
        }
    }

    private void BrowseSentReceiptsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select SENT RECEIPTS Archive Folder",
            InitialDirectory = System.IO.Directory.Exists(_viewModel.SettingsSentReceiptsFolder)
                ? _viewModel.SettingsSentReceiptsFolder
                : AppContext.BaseDirectory
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.SettingsSentReceiptsFolder = dialog.FolderName;
        }
    }

    private void PresetImageInv_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SettingsWatchFolder = @"C:\Restrnt\ImageInv";
    }

    private void PresetEJournal_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SettingsWatchFolder = @"C:\Restrnt\EJournalReceipt";
    }

    private void PresetZreports_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SettingsWatchFolder = @"C:\Restrnt\Zreports";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SaveSettings(SmtpPasswordBox.Password);
    }

    private async void SendTestEmail_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.SendTestEmailAsync(SmtpPasswordBox.Password);
    }

    private void TrayOpen_Click(object sender, RoutedEventArgs e)
    {
        OpenFromTray();
    }

    private async void TrayOpenLatest_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.ActivateLatestForOperatorAsync();
    }

    private void TrayOpenSentFolder_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenSentReceiptsFolder();
    }

    private async void TrayRetryNow_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.TriggerEodSyncAsync();
    }

    private void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        _isExplicitExit = true;
        DisposeTrayIcon();
        Application.Current.Shutdown();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
