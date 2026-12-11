using System.Collections.Concurrent;
using System.Threading.Channels;

namespace RxScanner.Services;

public sealed record ScannerWatcherStatus(
    bool Enabled,
    bool Watching,
    string Folder,
    int ProcessedCount,
    string LastError);

/// <summary>
/// Watches a local scanner output folder (e.g. C:\RxScanner_Inbox) in real time and automatically
/// feeds newly scanned prescription files (PDF/JPG/PNG/BMP/TIFF/WEBP) into the 100% offline ScanPipelineService.
/// Compatible with all physical pharmacy scanners (Fujitsu ScanSnap/fi, Canon, Epson, Brother, HP, MFPs).
/// </summary>
public sealed class ScannerFolderWatcherService : BackgroundService
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp"
    };

    private readonly SettingsService _settingsService;
    private readonly ScanPipelineService _pipeline;
    private readonly ILogger<ScannerFolderWatcherService> _logger;

    private readonly object _watcherLock = new();
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, DateTime> _recentlyQueued = new(StringComparer.OrdinalIgnoreCase);

    // 이미 처리한 파일(경로+크기+수정 시각). 스캐너 프로그램이 파일을 잡고 있어 지우지 못해도 다시 입력하지 않게.
    private readonly ConcurrentDictionary<string, string> _processedSignatures = new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private string _activeFolder = string.Empty;
    private bool _enabled;
    private bool _watching;
    private int _processedCount;
    private string _lastError = string.Empty;

    public ScannerFolderWatcherService(
        SettingsService settingsService,
        ScanPipelineService pipeline,
        ILogger<ScannerFolderWatcherService> logger)
    {
        _settingsService = settingsService;
        _pipeline = pipeline;
        _logger = logger;
    }

    public ScannerWatcherStatus GetStatus()
    {
        lock (_watcherLock)
        {
            return new ScannerWatcherStatus(_enabled, _watching, _activeFolder, _processedCount, _lastError);
        }
    }

    public void ReloadFromSettings()
    {
        var s = _settingsService.Get();
        lock (_watcherLock)
        {
            DisposeWatcherLocked();
            _enabled = s.EnableScannerWatch;
            _activeFolder = ResolveWatchFolderShortcut((s.ScannerWatchFolder ?? string.Empty).Trim());
            _lastError = string.Empty;
            _watching = false;

            if (!_enabled)
                return;

            if (string.IsNullOrWhiteSpace(_activeFolder))
            {
                _lastError = "스캐너 수신 폴더 경로가 비어 있습니다. 경로를 입력하고 '적용'을 눌러 주세요.";
                return;
            }

            // 2026-12-11: '다운로드'처럼 이름만 넣으면 프로그램 폴더 안에 같은 이름의 빈 폴더를 만들어 그곳을 감시했다
            // (스캔 파일을 못 가져감). 전체 경로만 받는다.
            if (!Path.IsPathRooted(_activeFolder))
            {
                _lastError = $"'{_activeFolder}'처럼 이름만 넣으면 찾지 못합니다. 전체 경로를 넣어 주세요. (예: C:\\Users\\이름\\Downloads\\처방전스캔)";
                return;
            }
            // 다운로드·문서·바탕화면 폴더 자체는 다른 파일도 많아서, 그 안의 PDF·사진을 전부 처방전으로 읽고 정리(이동)해 버릴 수 있다.
            if (IsBusyUserFolder(_activeFolder))
            {
                _lastError = "다운로드·문서·바탕화면 폴더 자체는 다른 파일까지 처방전으로 읽고 옮겨 버릴 수 있어 쓸 수 없습니다. 그 안에 '처방전스캔' 같은 새 폴더를 만들어 그 경로를 넣어 주세요.";
                return;
            }

            // Prevent infinite loop if watch folder is the same as or inside CaptureSaveFolder
            string saveFolder = (s.CaptureSaveFolder ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(saveFolder))
            {
                try
                {
                    string fullWatch = Path.GetFullPath(_activeFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string fullSave = Path.GetFullPath(saveFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (fullWatch.Equals(fullSave, StringComparison.OrdinalIgnoreCase) ||
                        fullSave.StartsWith(fullWatch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastError = "스캐너 수신 폴더와 처방전 보관 폴더는 서로 다른 폴더로 지정해 주세요.";
                        return;
                    }
                }
                catch { }
            }

            try
            {
                Directory.CreateDirectory(_activeFolder);
                var fsw = new FileSystemWatcher(_activeFolder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                    InternalBufferSize = 32768
                };

                fsw.Created += (_, e) => EnqueueCandidate(e.FullPath);
                fsw.Renamed += (_, e) => EnqueueCandidate(e.FullPath);
                fsw.Error += (_, e) =>
                {
                    _logger.LogWarning(e.GetException(), "Scanner folder watcher reported an OS buffer error; fallback scan active.");
                };
                fsw.EnableRaisingEvents = true;

                _watcher = fsw;
                _watching = true;
                _logger.LogInformation("Scanner folder auto-watch active: {Folder}", _activeFolder);
            }
            catch (Exception ex)
            {
                _lastError = $"감시 폴더 초기화 실패: {ex.Message}";
                _watching = false;
                _logger.LogWarning(ex, "Failed to start scanner folder watcher.");
            }
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Initialize watcher synchronously before Kestrel opens so the first /api/status call never sees a startup race
        ReloadFromSettings();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Background fallback poller (every 2s) for scanner drivers/SMB shares that skip FileSystemWatcher events
        _ = Task.Run(() => PollFallbackLoopAsync(stoppingToken), stoppingToken);

        await foreach (string filePath in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessInboxFileAsync(filePath, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scanner inbox processing failed for a scanned file.");
            }
        }
    }

    private async Task PollFallbackLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct);
                string folder;
                bool active;
                lock (_watcherLock)
                {
                    folder = _activeFolder;
                    active = _watching;
                }

                if (!active || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    continue;

                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    EnqueueCandidate(file);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch { }
        }
    }

    private void EnqueueCandidate(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;

        string name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name) || name.StartsWith('.') || name.StartsWith('~'))
            return;

        string ext = Path.GetExtension(name);
        if (!SupportedExtensions.Contains(ext))
            return;

        if (_processedSignatures.TryGetValue(fullPath, out var doneSig) && doneSig == SignatureOf(fullPath))
        {
            TryDeleteQuietly(fullPath); // 남아 있으면 조용히 다시 지워 봄
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (_recentlyQueued.TryGetValue(fullPath, out var prev) && (now - prev).TotalSeconds < 6)
            return;

        _recentlyQueued[fullPath] = now;
        _queue.Writer.TryWrite(fullPath);
    }

    private async Task ProcessInboxFileAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath)) return;
        if (_processedSignatures.TryGetValue(filePath, out var doneSig) && doneSig == SignatureOf(filePath)) return;

        // 스캐너 프로그램이 파일을 다 쓸 때까지 기다림.
        // 예전에는 '다른 프로그램이 전혀 안 잡고 있을 때(독점 열기)'만 읽어서, 엡손 스캔처럼 다음 스캔 때까지
        // 파일을 잡고 있는 프로그램이면 앞 처방전이 다음 스캔 때에야 입력되었음.
        // 이제는 같이 열어서 읽고, 파일 끝(PDF %%EOF, JPG FFD9, PNG IEND)과 크기가 그대로인지로 다 쓴 것을 확인.
        byte[]? rawBytes = await WaitForCompleteFileAsync(filePath, ct);
        if (rawBytes is null)
        {
            _logger.LogWarning("Timed out waiting for scanner to finish writing file.");
            return;
        }
        if (rawBytes.Length < 100) return;

        string signature = SignatureOf(filePath);
        _processedSignatures[filePath] = signature;

        string ext = Path.GetExtension(filePath);
        var payload = await _pipeline.ProcessScanAsync(rawBytes, ext, sourceLabel: "scanner", ct);
        Interlocked.Increment(ref _processedCount);

        // Clean up inbox file so it is never re-processed
        var settings = _settingsService.Get();
        bool archivedSafely = !string.IsNullOrWhiteSpace(payload.Prescription.SavedFilePath) &&
                              File.Exists(payload.Prescription.SavedFilePath);

        if (settings.DeleteProcessedScannerFiles && archivedSafely)
        {
            TryDeleteWithRetry(filePath);
        }
        else
        {
            MoveToProcessedSubfolder(filePath, payload.Prescription.ScanId, ext);
        }

        // Prune old dedup entries
        DateTime cutoff = DateTime.UtcNow.AddMinutes(-2);
        foreach (var kv in _recentlyQueued)
        {
            if (kv.Value < cutoff) _recentlyQueued.TryRemove(kv.Key, out _);
        }
        foreach (var kv in _processedSignatures)
        {
            if (!File.Exists(kv.Key)) _processedSignatures.TryRemove(kv.Key, out _);
        }
    }

    private static string SignatureOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static async Task<byte[]?> WaitForCompleteFileAsync(string filePath, CancellationToken ct)
    {
        long prevLen = -1;
        int stableCount = 0;

        for (int attempt = 0; attempt < 200; attempt++) // 최대 약 16초
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(filePath)) return null;

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                long len = fs.Length;
                if (len > 0)
                {
                    if (len == prevLen) stableCount++; else stableCount = 0;
                    prevLen = len;

                    if (stableCount >= 1)
                    {
                        var buffer = new byte[len];
                        int read = 0;
                        while (read < len)
                        {
                            int n = await fs.ReadAsync(buffer.AsMemory(read, (int)(len - read)), ct);
                            if (n == 0) break;
                            read += n;
                        }
                        if (read == len && (LooksComplete(buffer, filePath) || stableCount >= 4))
                            return buffer;
                    }
                }
            }
            catch (IOException) { stableCount = 0; }
            catch (UnauthorizedAccessException) { stableCount = 0; }

            await Task.Delay(80, ct);
        }

        return null;
    }

    /// <summary>파일 끝 표시로 다 쓴 파일인지 확인 (PDF %%EOF, JPEG FFD9, PNG IEND). 그 밖의 형식은 크기만 봄.</summary>
    public static bool LooksComplete(byte[] data, string path)
    {
        if (data.Length < 16) return false;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        int tailLen = Math.Min(2048, data.Length);
        ReadOnlySpan<byte> tail = data.AsSpan(data.Length - tailLen);
        switch (ext)
        {
            case ".pdf":
                return tail.IndexOf("%%EOF"u8) >= 0;
            case ".jpg":
            case ".jpeg":
                for (int i = tail.Length - 1; i >= 1 && i >= tail.Length - 64; i--)
                    if (tail[i - 1] == 0xFF && tail[i] == 0xD9) return true;
                return false;
            case ".png":
                return tail.IndexOf("IEND"u8) >= 0;
            default:
                return false; // 크기가 여러 번 그대로면 받아들임
        }
    }

    private static void TryDeleteQuietly(string filePath)
    {
        try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
    }

    private static void TryDeleteWithRetry(string filePath)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
                return;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
    }

    private static void MoveToProcessedSubfolder(string filePath, string scanId, string ext)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir)) return;

            string doneDir = Path.Combine(dir, "_processed");
            Directory.CreateDirectory(doneDir);

            // Use PII-free filename when moving to _processed
            string safeName = $"RX_{DateTime.Now:yyyyMMdd_HHmmss}_{scanId}{ext}";
            string dest = Path.Combine(doneDir, safeName);
            File.Move(filePath, dest, overwrite: true);
        }
        catch { }
    }

    private static bool IsBusyUserFolder(string folder)
    {
        try
        {
            string full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var busy = new[]
            {
                home,
                Path.Combine(home, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            };
            return busy.Where(b => !string.IsNullOrWhiteSpace(b))
                .Any(b => full.Equals(b.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public static string ResolveWatchFolderShortcut(string raw)
    {
        string clean = (raw ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(clean)) return string.Empty;
        if (clean.Equals("문서", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("내 문서", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Documents", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
        if (clean.Equals("다운로드", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Downloads", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        if (clean.Equals("바탕화면", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Desktop", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }
        return clean;
    }

    private void DisposeWatcherLocked()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    public override void Dispose()
    {
        lock (_watcherLock)
        {
            DisposeWatcherLocked();
        }
        base.Dispose();
    }
}
