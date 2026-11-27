using Microsoft.Win32;
using Serilog;

namespace SendReceipt.Services;

/// <summary>
/// Manages Windows startup registration (HKCU Run) launching silently with --background.
/// </summary>
public sealed class AutoStartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "wBoxSendToEmail";

    public bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            var value = key?.GetValue(AppName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed reading Windows auto-start registry key.");
            return false;
        }
    }

    public void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                return;
            }

            if (enable)
            {
                string exePath = AppPaths.GetExecutablePath();
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppName, $"\"{exePath}\" --background");
                    Log.Information("Windows auto-start registered for {ExePath}", exePath);
                }
            }
            else
            {
                key.DeleteValue(AppName, false);
                Log.Information("Windows auto-start unregistered.");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed updating Windows auto-start registry entry.");
        }
    }
}
