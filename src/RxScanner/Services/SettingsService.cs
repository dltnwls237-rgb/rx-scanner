using System.Security.Cryptography;
using System.Text;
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

    // Fixed app-specific entropy so another program's DPAPI blob cannot be swapped in by accident.
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("RxScanner.EncryptionPassphrase.v1");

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
            updated.NeverAutoSave = true; // Safety invariant: final 저장/완료(F12) of the prescription is always pressed by the pharmacist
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

                bool hadPlainPassphrase = !string.IsNullOrEmpty(loaded.EncryptionPassphrase);
                if (!hadPlainPassphrase && !string.IsNullOrEmpty(loaded.EncryptionPassphraseProtected))
                {
                    loaded.EncryptionPassphrase = UnprotectPassphrase(loaded.EncryptionPassphraseProtected);
                }

                if (hadPlainPassphrase)
                {
                    // Migrate older settings files that stored the passphrase as plain text.
                    SaveInternal(loaded);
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

        // Never write the passphrase in plain text: store only the DPAPI-protected form.
        var onDisk = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings)) ?? new AppSettings();
        onDisk.EncryptionPassphraseProtected = string.IsNullOrEmpty(settings.EncryptionPassphrase)
            ? string.Empty
            : ProtectPassphrase(settings.EncryptionPassphrase);
        onDisk.EncryptionPassphrase = string.Empty;

        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(onDisk, JsonOptions));
    }

    private static string ProtectPassphrase(string passphrase)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("암호화 비밀번호 보호(DPAPI)는 Windows에서만 지원됩니다.");
        byte[] protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(passphrase), DpapiEntropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    private static string UnprotectPassphrase(string protectedBase64)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return string.Empty;
            byte[] plain = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedBase64), DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            // Different Windows user / PC: the pharmacist must re-enter the passphrase in settings.
            return string.Empty;
        }
    }
}
