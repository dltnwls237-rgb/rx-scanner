using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RxScanner.Services;

/// <summary>
/// 밴플러스(유팜 VAN Plus 포스) 기록 파일을 지켜보다가, 유팜에서 찍힌 바코드를 알려 준다 (2026-12-02 약사 요청).
/// 리더기·COM 포트는 건드리지 않고 파일을 읽기만 한다(밴플러스가 계속 쓰는 중이어도 됨).
/// 켜는 순간부터 새로 적힌 줄만 본다. 날짜가 바뀌면 그날 파일로 옮겨 간다.
/// 바코드 줄 말고는(조제·결제·손님 정보) 읽어서 버린다.
/// </summary>
public sealed class VanPlusLogWatcher : IDisposable
{
    private readonly string _root;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private string? _path;
    private long _position;
    private byte[] _partial = [];
    private bool _disposed;
    private bool _busy;

    public VanPlusLogWatcher(string root)
    {
        _root = string.IsNullOrWhiteSpace(root) ? @"C:\LitePOS" : root.Trim();
        _timer = new System.Threading.Timer(_ => Tick(), null, 0, 300);
    }

    // "UP >>> VanPlus : None / 8806427070921" 줄의 바코드만. 조제·결제·손님 정보 줄은 걸리지 않는다.
    private static readonly Regex ScanLine = new(
        @"UP >>> VanPlus : None / (?<code>[0-9A-Za-z\u001D]{8,60})\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string? TryParseBarcode(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var m = ScanLine.Match(line.TrimEnd('\r', '\n'));
        return m.Success ? m.Groups["code"].Value : null;
    }

    public event Action<string>? BarcodeReceived;

    public event Action<string>? StatusChanged;

    public string Status { get; private set; } = "확인 중…";

    private void Tick()
    {
        lock (_gate)
        {
            if (_disposed || _busy)
            {
                return;
            }

            _busy = true;
        }

        try
        {
            Poll();
        }
        catch
        {
            // 파일을 잠깐 못 읽어도 다음 번에 다시 읽는다
        }
        finally
        {
            lock (_gate)
            {
                _busy = false;
            }
        }
    }

    private void Poll()
    {
        if (!Directory.Exists(_root))
        {
            SetStatus($"밴플러스 폴더 {_root}를 찾지 못했어요.");
            return;
        }

        var today = Path.Combine(_root, "Log", DateTime.Now.ToString("yyyyMM"), DateTime.Now.ToString("yyyyMMdd") + "_SendLog.txt");
        if (!string.Equals(today, _path, StringComparison.OrdinalIgnoreCase))
        {
            // 처음 켰을 때는 이미 있던 줄을 건너뛰고(끝부터), 날이 바뀐 새 파일은 처음부터 읽는다.
            var firstStart = _path is null;
            _path = today;
            _partial = [];
            _position = firstStart && File.Exists(today) ? new FileInfo(today).Length : 0;
        }

        if (!File.Exists(_path))
        {
            SetStatus("연결됨: 오늘 밴플러스 기록 파일이 아직 없어요(밴플러스를 켜면 생겨요).");
            return;
        }

        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < _position)
        {
            _position = 0; // 파일이 새로 만들어졌으면 처음부터
            _partial = [];
        }

        SetStatus("연결됨: 밴플러스에서 찍힌 바코드를 받고 있어요.");
        if (fs.Length == _position)
        {
            return;
        }

        fs.Seek(_position, SeekOrigin.Begin);
        var chunk = new byte[fs.Length - _position];
        var read = 0;
        while (read < chunk.Length)
        {
            var n = fs.Read(chunk, read, chunk.Length - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        _position += read;
        var data = new byte[_partial.Length + read];
        Buffer.BlockCopy(_partial, 0, data, 0, _partial.Length);
        Buffer.BlockCopy(chunk, 0, data, _partial.Length, read);

        // 끝난 줄(\n)까지만 읽고, 쓰는 중인 마지막 줄은 다음 번에.
        var lastNewline = Array.LastIndexOf(data, (byte)'\n');
        if (lastNewline < 0)
        {
            _partial = data;
            return;
        }

        _partial = data[(lastNewline + 1)..];
        var text = Encoding.UTF8.GetString(data, 0, lastNewline + 1);
        foreach (var line in text.Split('\n'))
        {
            var code = TryParseBarcode(line);
            if (code is not null)
            {
                BarcodeReceived?.Invoke(code);
            }
        }
    }

    private void SetStatus(string status)
    {
        if (Status == status)
        {
            return;
        }

        Status = status;
        StatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }
}
