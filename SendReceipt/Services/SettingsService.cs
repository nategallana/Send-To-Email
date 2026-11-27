using System.IO;
using System.Text.Json;
using Serilog;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// Reads and atomically persists terminal settings in JSON format.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _settingsFilePath;

    public SettingsService(string? settingsFilePath = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? AppPaths.GetSettingsFilePath()
            : settingsFilePath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return new AppSettings();
            }

            string json = File.ReadAllText(_settingsFilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is null)
            {
                return new AppSettings();
            }

            if (string.IsNullOrWhiteSpace(loaded.WatchFolderPath))
            {
                loaded.WatchFolderPath = @"C:\Restrnt\ImageInv";
            }

            if (string.IsNullOrWhiteSpace(loaded.SentReceiptsFolderPath))
            {
                loaded.SentReceiptsFolderPath = AppPaths.GetDefaultSentReceiptsFolder();
            }

            if (loaded.SmtpPort <= 0)
            {
                loaded.SmtpPort = 587;
            }

            if (string.IsNullOrWhiteSpace(loaded.HotkeyGesture))
            {
                loaded.HotkeyGesture = "Ctrl+Shift+E";
            }

            return loaded;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading settings from {Path}; falling back to defaults.", _settingsFilePath);
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        string? directory = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = _settingsFilePath + ".tmp";
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _settingsFilePath, overwrite: true);
    }
}
