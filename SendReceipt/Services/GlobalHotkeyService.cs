using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Serilog;

namespace SendReceipt.Services;

/// <summary>
/// Registers a system-wide Windows hotkey (e.g. Ctrl+Shift+E) so cashiers can summon the app over full-screen wBox.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x5742; // "WB"

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private HwndSource? _hwndSource;
    private IntPtr _windowHandle;
    private bool _isRegistered;

    public event EventHandler? HotkeyPressed;

    public static IReadOnlyList<string> AvailableGestures { get; } =
    [
        "Ctrl+Shift+E",
        "Ctrl+Alt+E",
        "Ctrl+Shift+R",
        "F11",
        "F12"
    ];

    public void AttachWindow(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _windowHandle = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_windowHandle);
        _hwndSource?.AddHook(WndProc);
    }

    public (bool Success, string Message) ApplyGesture(bool enabled, string? gesture)
    {
        Unregister();

        if (!enabled)
        {
            return (true, "Global hotkey disabled.");
        }

        if (_windowHandle == IntPtr.Zero)
        {
            return (false, "Window handle not initialized.");
        }

        if (!TryParseGesture(gesture, out uint modifiers, out uint virtualKey))
        {
            return (false, $"Invalid hotkey gesture: {gesture}");
        }

        bool registered = RegisterHotKey(_windowHandle, HotkeyId, modifiers | ModNoRepeat, virtualKey);
        if (!registered)
        {
            int err = Marshal.GetLastWin32Error();
            Log.Warning("RegisterHotKey failed for {Gesture} (Win32 error {Error}).", gesture, err);
            return (false, $"Could not register {gesture} (already in use by another app).");
        }

        _isRegistered = true;
        Log.Information("Global hotkey {Gesture} registered.", gesture);
        return (true, $"Global hotkey active: {gesture}");
    }

    public static bool TryParseGesture(string? gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        string[] parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        string keyPart = parts[^1];
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                default:
                    return false;
            }
        }

        if (!Enum.TryParse<Key>(keyPart, ignoreCase: true, out Key wpfKey) || wpfKey == Key.None)
        {
            return false;
        }

        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
        return virtualKey != 0;
    }

    private void Unregister()
    {
        if (_isRegistered && _windowHandle != IntPtr.Zero)
        {
            UnregisterHotKey(_windowHandle, HotkeyId);
            _isRegistered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
