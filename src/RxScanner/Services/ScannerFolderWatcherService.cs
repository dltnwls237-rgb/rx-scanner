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

        DateTime now = DateTime.UtcNow;
        if (_recentlyQueued.TryGetValue(fullPath, out var prev) && (now - prev).TotalSeconds < 6)
            return;

        _recentlyQueued[fullPath] = now;
        _queue.Writer.TryWrite(fullPath);
    }

    private async Task ProcessInboxFileAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath)) return;

        // Wait until the scanner software finishes writing & releases file lock
        if (!await WaitForFileReadyAsync(filePath, ct))
        {
            _logger.LogWarning("Timed out waiting for scanner to finish writing file.");
            return;
        }

        if (!File.Exists(filePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(filePath, ct);
        if (rawBytes.Length < 100) return;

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
    }

    private static async Task<bool> WaitForFileReadyAsync(string filePath, CancellationToken ct)
    {
        long prevLen = -1;
        int stableCount = 0;

        for (int attempt = 0; attempt < 150; attempt++) // up to ~12 seconds
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(filePath)) return false;

            try
            {
                var info = new FileInfo(filePath);
                long curLen = info.Length;
                if (curLen > 0)
                {
                    // Probe exclusive read access (throws IOException while scanner still holds write handle)
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        if (curLen == prevLen)
                        {
                            stableCount++;
                            if (stableCount >= 1) return true;
                        }
                        else
                        {
                            stableCount = 0;
                        }
                    }
                    prevLen = curLen;
                }
            }
            catch (IOException)
            {
                stableCount = 0;
            }
            catch (UnauthorizedAccessException)
            {
                stableCount = 0;
            }

            await Task.Delay(80, ct);
        }

        return false;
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
