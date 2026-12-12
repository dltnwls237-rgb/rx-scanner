using System.Text;

namespace RxScanner.Services;

/// <summary>
/// 키보드 방식 리더기를 "뒤에서" 받을 때 쓰는 해석기.
/// Windows의 장치별 키 입력(Raw Input)을 장치마다 따로 받아, 아주 빠르게 이어진 글자 + Enter를
/// 바코드 한 개로 본다. 사람이 손으로 치는 글자는 글자 사이가 느려서 바코드로 보지 않는다.
/// 키 코드(VK)는 Windows 값 그대로 받는다(Windows 쪽 코드 없이 시험할 수 있게).
/// </summary>
public sealed class KeyboardScanDecoder
{
    private sealed class DeviceState
    {
        public readonly StringBuilder Buffer = new();
        public bool Shift;
        public DateTime FirstAt;
        public DateTime LastAt;
    }

    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxGapMs;
    private readonly int _minLength;

    /// <param name="maxGapMs">글자 사이 최대 간격. 리더기는 보통 10~30ms, 사람은 80ms 이상.</param>
    /// <param name="minLength">바코드로 볼 최소 글자 수.</param>
    public KeyboardScanDecoder(int maxGapMs = 60, int minLength = 6)
    {
        _maxGapMs = maxGapMs;
        _minLength = minLength;
    }

    /// <summary>키 하나를 넣는다. 바코드가 끝났으면 그 값을 돌려준다.</summary>
    /// <param name="device">장치 이름(같은 장치에서 온 키끼리만 이어 붙인다).</param>
    /// <param name="vkey">Windows 가상 키 코드.</param>
    /// <param name="keyUp">키를 뗀 것이면 true.</param>
    public string? Push(string device, int vkey, bool keyUp, DateTime now)
    {
        if (!_devices.TryGetValue(device, out var s))
        {
            s = new DeviceState();
            _devices[device] = s;
        }

        if (vkey is 0x10 or 0xA0 or 0xA1) // Shift
        {
            s.Shift = !keyUp;
            return null;
        }

        if (keyUp)
        {
            return null;
        }

        if (s.Buffer.Length > 0 && (now - s.LastAt).TotalMilliseconds > _maxGapMs)
        {
            // 너무 오래 쉬었다: 앞 글자들은 사람이 친 것으로 보고 버린다.
            s.Buffer.Clear();
        }

        if (vkey is 0x0D or 0x09) // Enter, Tab
        {
            var length = s.Buffer.Length;
            var code = s.Buffer.ToString();
            var span = (s.LastAt - s.FirstAt).TotalMilliseconds;
            s.Buffer.Clear();
            if (length < _minLength || (now - s.LastAt).TotalMilliseconds > _maxGapMs)
            {
                return null;
            }

            // 글자 사이 평균 간격도 빨라야 한다(복사·붙여넣기 같은 한 번에 들어온 글자도 통과).
            var avgGap = length > 1 ? span / (length - 1) : 0;
            return avgGap <= _maxGapMs ? code : null;
        }

        var ch = ToChar(vkey, s.Shift);
        if (ch is null)
        {
            s.Buffer.Clear();
            return null;
        }

        if (s.Buffer.Length == 0)
        {
            s.FirstAt = now;
        }

        s.Buffer.Append(ch.Value);
        s.LastAt = now;
        return null;
    }

    /// <summary>바코드에 나오는 글자만 바꾼다. 나머지 키(방향키·Ctrl 등)는 null.</summary>
    public static char? ToChar(int vkey, bool shift)
    {
        if (vkey is >= 0x30 and <= 0x39)
        {
            return shift ? ")!@#$%^&*("[vkey - 0x30] : (char)vkey;
        }

        if (vkey is >= 0x60 and <= 0x69)
        {
            return (char)('0' + (vkey - 0x60));
        }

        if (vkey is >= 0x41 and <= 0x5A)
        {
            return shift ? (char)vkey : char.ToLowerInvariant((char)vkey);
        }

        return vkey switch
        {
            0x20 => ' ',
            0x6D or 0xBD => shift && vkey == 0xBD ? '_' : '-',
            0x6E or 0xBE => '.',
            0x6F or 0xBF => '/',
            0x6B => '+',
            0xBB => shift ? '+' : '=',
            0xBA => shift ? ':' : ';',
            0xBC => ',',
            _ => null
        };
    }
}
