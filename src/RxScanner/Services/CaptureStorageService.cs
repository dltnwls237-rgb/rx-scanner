using System.Security.Cryptography;
using System.Text;
using RxScanner.Models;

namespace RxScanner.Services;

/// <summary>
/// Saves captured prescription photos to a user-specified local folder (or cloud-synced folder).
/// Filenames NEVER include patient names or RRNs.
/// Supports optional AES-256-GCM local encryption (.rxenc) for safe cloud backup.
/// </summary>
public sealed class CaptureStorageService
{
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("RXENC01!");
    private const int SaltLength = 16;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int Pbkdf2Iterations = 100_000;

    private readonly object _seqLock = new();

    public (int NextNumber, string TodayFolder, string PreviewFileName, bool WillEncrypt, bool MissingPassphrase)
        PeekNextSequence(AppSettings settings)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        string dayDir = Path.Combine(ResolveBaseDir(settings), today);

        bool wantsEncrypt = settings.EncryptSavedImages;
        bool hasPassphrase = !string.IsNullOrWhiteSpace(settings.EncryptionPassphrase);
        bool willEncrypt = wantsEncrypt && hasPassphrase;

        int nextNo = ComputeNextAvailableNumber(dayDir, today, settings);
        string preview = willEncrypt ? $"{today}\\{nextNo:D4}.jpg.rxenc" : $"{today}\\{nextNo:D4}.jpg";
        return (nextNo, today, preview, willEncrypt, wantsEncrypt && !hasPassphrase);
    }

    public async Task<(string SavedPath, bool Encrypted, string? EncryptionNotice, int UsedSequenceNumber)> SaveCaptureAsync(
        byte[] rawBytes,
        string originalExtension,
        string scanId,
        AppSettings settings,
        CancellationToken ct = default)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        string dayDir = Path.Combine(ResolveBaseDir(settings), today);
        Directory.CreateDirectory(dayDir);

        string safeExt = SanitizeExtension(originalExtension);
        bool wantsEncrypt = settings.EncryptSavedImages;
        bool hasPassphrase = !string.IsNullOrWhiteSpace(settings.EncryptionPassphrase);
        bool shouldEncrypt = wantsEncrypt && hasPassphrase;
        string? notice = (wantsEncrypt && !hasPassphrase)
            ? "암호화 저장이 켜져 있으나 암호화 비밀번호가 비어 있어 일반 파일로 저장되었습니다. 설정에서 비밀번호를 입력하고 적용해 주세요."
            : null;

        string targetPath;
        int usedNo;
        lock (_seqLock)
        {
            int nextNo = ComputeNextAvailableNumber(dayDir, today, settings);
            string suffix = shouldEncrypt ? $"{safeExt}.rxenc" : safeExt;
            targetPath = Path.Combine(dayDir, $"{nextNo:D4}{suffix}");
            while (File.Exists(targetPath) || HasAnyFileWithNumber(dayDir, nextNo))
            {
                nextNo++;
                targetPath = Path.Combine(dayDir, $"{nextNo:D4}{suffix}");
            }
            usedNo = nextNo;
            // Reserve the sequential slot atomically so parallel scans never collide
            using (File.Create(targetPath)) { }
        }

        if (shouldEncrypt)
        {
            byte[] encrypted = EncryptAesGcm(rawBytes, settings.EncryptionPassphrase);
            await File.WriteAllBytesAsync(targetPath, encrypted, ct);
            return (targetPath, true, notice, usedNo);
        }
        else
        {
            await File.WriteAllBytesAsync(targetPath, rawBytes, ct);
            return (targetPath, false, notice, usedNo);
        }
    }

    private static string ResolveBaseDir(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.CaptureSaveFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "RxScanner_Captures")
            : settings.CaptureSaveFolder.Trim().Trim('"');

    private static int ComputeNextAvailableNumber(string dayDir, string today, AppSettings settings)
    {
        if (settings.NextCaptureSequenceNumber is int forcedNo &&
            forcedNo >= 1 &&
            string.Equals(settings.NextCaptureSequenceDate, today, StringComparison.Ordinal))
        {
            int candidate = forcedNo;
            while (HasAnyFileWithNumber(dayDir, candidate))
            {
                candidate++;
            }
            return candidate;
        }

        return GetNextSequentialNumber(dayDir);
    }

    private static bool HasAnyFileWithNumber(string dayDir, int seqNo)
    {
        if (!Directory.Exists(dayDir)) return false;
        string prefix = $"{seqNo:D4}.";
        foreach (string path in Directory.EnumerateFiles(dayDir))
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int GetNextSequentialNumber(string dayDir)
    {
        int maxNum = 0;
        if (!Directory.Exists(dayDir)) return 1;

        foreach (string path in Directory.EnumerateFiles(dayDir))
        {
            string name = Path.GetFileName(path);
            int dot = name.IndexOf('.');
            string stem = dot > 0 ? name[..dot] : name;
            if (stem.Length >= 1 && stem.Length <= 6 && stem.All(char.IsDigit) &&
                int.TryParse(stem, out int n) && n > maxNum)
            {
                maxNum = n;
            }
        }
        return maxNum + 1;
    }

    public static byte[] EncryptAesGcm(byte[] plaintext, string passphrase)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        byte[] key = DeriveKey(passphrase, salt);

        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, MagicHeader);
        }

        CryptographicOperations.ZeroMemory(key);

        byte[] output = new byte[MagicHeader.Length + SaltLength + NonceLength + TagLength + ciphertext.Length];
        int offset = 0;
        Buffer.BlockCopy(MagicHeader, 0, output, offset, MagicHeader.Length); offset += MagicHeader.Length;
        Buffer.BlockCopy(salt, 0, output, offset, SaltLength); offset += SaltLength;
        Buffer.BlockCopy(nonce, 0, output, offset, NonceLength); offset += NonceLength;
        Buffer.BlockCopy(tag, 0, output, offset, TagLength); offset += TagLength;
        Buffer.BlockCopy(ciphertext, 0, output, offset, ciphertext.Length);
        return output;
    }

    public static byte[] DecryptAesGcm(byte[] encryptedBlob, string passphrase)
    {
        int headerLen = MagicHeader.Length + SaltLength + NonceLength + TagLength;
        if (encryptedBlob.Length < headerLen || !encryptedBlob.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            throw new CryptographicException("유효한 암호화 파일(.rxenc) 형식이 아닙니다.");

        int offset = MagicHeader.Length;
        byte[] salt = encryptedBlob.AsSpan(offset, SaltLength).ToArray(); offset += SaltLength;
        byte[] nonce = encryptedBlob.AsSpan(offset, NonceLength).ToArray(); offset += NonceLength;
        byte[] tag = encryptedBlob.AsSpan(offset, TagLength).ToArray(); offset += TagLength;
        byte[] ciphertext = encryptedBlob.AsSpan(offset).ToArray();

        byte[] key = DeriveKey(passphrase, salt);
        byte[] plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, MagicHeader);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);

    private static string SanitizeExtension(string ext)
    {
        string clean = (ext ?? ".jpg").Trim().ToLowerInvariant();
        return clean is ".jpg" or ".jpeg" or ".png" or ".pdf" or ".bmp" or ".tif" or ".tiff" or ".webp" ? clean : ".jpg";
    }
}
