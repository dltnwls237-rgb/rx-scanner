using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RxScanner.Models;
using SkiaSharp;

namespace RxScanner.Services;

/// <summary>
/// 100% offline Korean OCR engine powered by chrisryugj/kordoc (MIT, PP-OCRv5 Korean ONNX on local CPU).
/// Runs a single persistent local Node.js sidecar worker with KORDOC_OFFLINE=1 so:
/// - ZERO external network traffic ever occurs during prescription OCR.
/// - ZERO patient images are ever written to temp files (PNG bytes travel strictly over in-memory stdin/stdout pipes).
/// - ONNX sessions stay warm in memory (~0.4-1.0s per prescription instead of cold-starting Node every scan).
/// Automatically falls back to Windows.Media.Ocr if Node.js or kordoc models are not installed.
/// </summary>
public sealed class KordocOcrService : IDisposable
{
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly string? _workerScriptPath;
    private readonly string? _kordocDir;
    private Process? _workerProcess;
    private int _nextReqId;
    private bool _disposed;

    public string? WorkerScriptPath => _workerScriptPath;
    public bool IsModelCached { get; private set; }
    /// <summary>
    /// 2026-12-10 약사님 결정: kordoc은 이 약국 PC에서 한 장에 17~25초 걸려 쓰지 않는다(윈도 글자 읽기만 사용).
    /// 다시 쓰려면 false로 바꾼다.
    /// </summary>
    public const bool DisabledByPharmacist = true;

    public bool IsAvailable => !DisabledByPharmacist && _workerScriptPath is not null && IsModelCached;
    public string StatusDescription { get; private set; } = "미설치 (Windows OCR 사용 중)";

    public KordocOcrService()
    {
        _workerScriptPath = LocateWorkerScript();
        _kordocDir = _workerScriptPath is not null ? Path.GetDirectoryName(_workerScriptPath) : null;
        RefreshAvailability();
    }

    public void RefreshAvailability()
    {
        if (DisabledByPharmacist)
        {
            IsModelCached = false;
            StatusDescription = "사용 안 함 (느려서 윈도 글자 읽기만 사용, 2026-12-10)";
            return;
        }
        if (_workerScriptPath is null || _kordocDir is null)
        {
            IsModelCached = false;
            StatusDescription = "kordoc 미설치 (setup-kordoc.bat 실행 시 PP-OCRv5 활성화)";
            return;
        }

        string kordocPkg = Path.Combine(_kordocDir, "node_modules", "kordoc", "dist", "index.js");
        string modelFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "kordoc", "models", "ppocr", "rec_korean.onnx");

        bool hasPkg = File.Exists(kordocPkg);
        IsModelCached = hasPkg && File.Exists(modelFile);

        if (IsModelCached)
            StatusDescription = "kordoc PP-OCRv5 Korean (100% 오프라인)";
        else if (hasPkg)
            StatusDescription = "kordoc 모델 미다운로드 (setup-kordoc.bat 실행 필요)";
        else
            StatusDescription = "kordoc 패키지 미설치 (setup-kordoc.bat 실행 필요)";
    }

    /// <summary>
    /// Pre-starts the persistent offline Node worker in the background at app startup so ONNX sessions are warm.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        RefreshAvailability();
        if (!IsAvailable) return;

        await _ioLock.WaitAsync(ct);
        try
        {
            if (await EnsureWorkerStartedLockedAsync(ct))
            {
                int reqId = Interlocked.Increment(ref _nextReqId);
                string warmPayload = JsonSerializer.Serialize(new { id = reqId, warmup = true });
                await _workerProcess!.StandardInput.WriteLineAsync(warmPayload.AsMemory(), ct);
                await _workerProcess.StandardInput.FlushAsync(ct);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                await _workerProcess.StandardOutput.ReadLineAsync(cts.Token);
            }
        }
        catch
        {
            // Graceful fallback to Windows.Media.Ocr
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<OcrLayoutResult?> RecognizeAsync(
        byte[] imageBytes,
        int detLongSide = 1280,
        CancellationToken ct = default)
    {
        if (!IsAvailable || imageBytes is null || imageBytes.Length == 0)
            return null;

        // Read actual input PNG/JPEG pixel dimensions so returned boxes align 1:1 with input coordinates
        int inputWidth = 0, inputHeight = 0;
        try
        {
            using var infoStream = new MemoryStream(imageBytes);
            using var codec = SKCodec.Create(infoStream);
            if (codec is not null)
            {
                inputWidth = codec.Info.Width;
                inputHeight = codec.Info.Height;
            }
        }
        catch { }

        await _ioLock.WaitAsync(ct);
        try
        {
            if (!await EnsureWorkerStartedLockedAsync(ct))
                return null;

            int reqId = Interlocked.Increment(ref _nextReqId);
            string payload = JsonSerializer.Serialize(new
            {
                id = reqId,
                pngBase64 = Convert.ToBase64String(imageBytes),
                detLongSide
            });

            await _workerProcess!.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
            await _workerProcess.StandardInput.FlushAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            string? responseLine = await _workerProcess.StandardOutput.ReadLineAsync(timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                KillWorkerLocked();
                return null;
            }

            using var doc = JsonDocument.Parse(responseLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            {
                return null;
            }

            int pageW = root.TryGetProperty("width", out var wp) ? wp.GetInt32() : inputWidth;
            int pageH = root.TryGetProperty("height", out var hp) ? hp.GetInt32() : inputHeight;
            double angle = root.TryGetProperty("angle", out var ap) ? ap.GetDouble() : 0.0;

            int targetW = inputWidth > 0 ? inputWidth : pageW;
            int targetH = inputHeight > 0 ? inputHeight : pageH;
            double scaleX = (pageW > 0 && targetW > 0) ? (double)targetW / pageW : 1.0;
            double scaleY = (pageH > 0 && targetH > 0) ? (double)targetH / pageH : 1.0;

            var layout = new OcrLayoutResult
            {
                ImageWidth = targetW,
                ImageHeight = targetH,
                TextAngle = angle,
                LanguageTag = "kordoc-ppocrv5-ko"
            };

            if (root.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var ln in linesEl.EnumerateArray())
                {
                    string lineText = ln.TryGetProperty("text", out var tp) ? (tp.GetString() ?? string.Empty).Trim() : string.Empty;
                    if (string.IsNullOrEmpty(lineText)) continue;

                    double lx = (ln.TryGetProperty("x", out var xp) ? xp.GetDouble() : 0) * scaleX;
                    double ly = (ln.TryGetProperty("y", out var yp) ? yp.GetDouble() : 0) * scaleY;
                    double lw = (ln.TryGetProperty("w", out var lwp) ? lwp.GetDouble() : 0) * scaleX;
                    double lh = (ln.TryGetProperty("h", out var lhp) ? lhp.GetDouble() : 0) * scaleY;

                    var words = new List<OcrWordBox>();
                    if (ln.TryGetProperty("words", out var wordsEl) && wordsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var w in wordsEl.EnumerateArray())
                        {
                            string wt = w.TryGetProperty("text", out var wtp) ? (wtp.GetString() ?? string.Empty).Trim() : string.Empty;
                            if (string.IsNullOrEmpty(wt)) continue;
                            words.Add(new OcrWordBox
                            {
                                Text = wt,
                                X = (w.TryGetProperty("x", out var wxp) ? wxp.GetDouble() : 0) * scaleX,
                                Y = (w.TryGetProperty("y", out var wyp) ? wyp.GetDouble() : 0) * scaleY,
                                Width = Math.Max(1, (w.TryGetProperty("w", out var wwp) ? wwp.GetDouble() : 1) * scaleX),
                                Height = Math.Max(1, (w.TryGetProperty("h", out var whp) ? whp.GetDouble() : 1) * scaleY)
                            });
                        }
                    }

                    if (words.Count == 0)
                    {
                        words.Add(new OcrWordBox
                        {
                            Text = lineText,
                            X = lx,
                            Y = ly,
                            Width = Math.Max(1, lw),
                            Height = Math.Max(1, lh)
                        });
                    }

                    layout.Lines.Add(new OcrLineBox
                    {
                        Text = lineText,
                        X = lx,
                        Y = ly,
                        Width = Math.Max(1, lw),
                        Height = Math.Max(1, lh),
                        Words = words
                    });
                }
            }

            layout.Lines = layout.Lines
                .OrderBy(l => l.CenterY)
                .ThenBy(l => l.X)
                .ToList();

            return layout;
        }
        catch
        {
            KillWorkerLocked();
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<bool> EnsureWorkerStartedLockedAsync(CancellationToken ct)
    {
        if (_disposed || _workerScriptPath is null || _kordocDir is null) return false;
        if (_workerProcess is { HasExited: false }) return true;

        KillWorkerLocked();

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            Arguments = $"\"{_workerScriptPath}\"",
            WorkingDirectory = _kordocDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        // Strictly block any outbound network calls in kordoc worker!
        psi.Environment["KORDOC_OFFLINE"] = "1";

        var proc = Process.Start(psi);
        if (proc is null) return false;

        // Drain stderr asynchronously so buffer never deadlocks
        _ = Task.Run(async () =>
        {
            try
            {
                while (!proc.HasExited)
                {
                    var line = await proc.StandardError.ReadLineAsync();
                    if (line is null) break;
                }
            }
            catch { }
        });

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startCts.CancelAfter(TimeSpan.FromSeconds(10));

        string? readyLine = await proc.StandardOutput.ReadLineAsync(startCts.Token);
        if (string.IsNullOrWhiteSpace(readyLine) || !readyLine.Contains("\"ready\":true", StringComparison.Ordinal))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            return false;
        }

        _workerProcess = proc;
        return true;
    }

    private void KillWorkerLocked()
    {
        if (_workerProcess is not null)
        {
            try
            {
                if (!_workerProcess.HasExited)
                    _workerProcess.Kill(entireProcessTree: true);
            }
            catch { }
            try { _workerProcess.Dispose(); } catch { }
            _workerProcess = null;
        }
    }

    private static string? LocateWorkerScript()
    {
        // Search from AppContext.BaseDirectory upward (handles bin/Debug/net8.0-windows... AND published layouts)
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "tools", "kordoc", "kordoc_worker.mjs");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "tools", "kordoc", "kordoc_worker.mjs");
        return File.Exists(cwdCandidate) ? cwdCandidate : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        KillWorkerLocked();
        _ioLock.Dispose();
    }
}
