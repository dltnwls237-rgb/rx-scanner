using System.Text.Json;
using RxScanner.Models;

namespace RxScanner.Services;

public sealed class SettingsService
{
    private readonly string _settingsPath;
    private readonly object _lock = new();
    private AppSettings _current;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public SettingsService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(AppContext.BaseDirectory, "local_settings.json");
        _current = LoadInternal();
    }

    public AppSettings Get()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(_current);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
    }

    public AppSettings Update(AppSettings updated)
    {
        lock (_lock)
        {
            // Enforce safety bounds
            updated.TargetProgram = updated.TargetProgram?.ToLowerInvariant() is "pmplus20" ? "pmplus20" : "upharm";
            updated.KeystrokeDelayMs = Math.Clamp(updated.KeystrokeDelayMs, 15, 500);
            updated.NeverAutoSave = true; // Safety invariant: pharmacist always reviews & presses F12 manually
            if (updated.EnableScannerWatch && string.IsNullOrWhiteSpace(updated.ScannerWatchFolder))
            {
                updated.ScannerWatchFolder = new AppSettings().ScannerWatchFolder;
            }
            _current = updated;
            SaveInternal(_current);
            return Get();
        }
    }

    private AppSettings LoadInternal()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                if (loaded.EnableScannerWatch && string.IsNullOrWhiteSpace(loaded.ScannerWatchFolder))
                {
                    loaded.ScannerWatchFolder = new AppSettings().ScannerWatchFolder;
                }
                return loaded;
            }
        }
        catch
        {
            // Fall back to safe defaults
        }

        return new AppSettings();
    }

    private void SaveInternal(AppSettings settings)
    {
        string? dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOptions));
    }
}
