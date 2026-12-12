using System.Runtime.InteropServices;
using System.Windows.Interop;
using RxScanner.Services;

namespace RxScanner.Automation;

/// <summary>
/// 키보드 방식 리더기를 "뒤에서" 받는다 (Windows 장치별 입력, Raw Input).
/// 약국 프로그램이 앞에 떠 있어도 키 입력을 장치마다 같이 보고, 아주 빠른 글자 + Enter를 바코드로 알아본다.
/// 키 입력을 가로채지 않으므로 앞에 떠 있는 약국 프로그램에도 그대로 들어간다.
/// (라벨 프로그램 SmartLabelStudio의 같은 코드를 옮겨 옴. 프로그램이 흉내 낸 키 입력은 받지 않으므로 유팜 자동 입력과 섞이지 않는다.)
/// </summary>
public sealed class RawKeyboardListener : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const ushort RI_KEY_BREAK = 1;

    private readonly KeyboardScanDecoder _decoder = new();
    private readonly Dictionary<IntPtr, string> _names = new();
    private HwndSource? _source;

    public bool RegisterFailed { get; private set; }

    /// <summary>바코드를 받으면 (값, 장치 이름, 라벨 프로그램 창이 앞에 있었는지).</summary>
    public event Action<string, string, bool>? BarcodeReceived;

    /// <summary>UI 스레드에서 부른다.</summary>
    public void Start()
    {
        if (_source is not null)
        {
            return;
        }

        var p = new HwndSourceParameters("RxScanner.RawKeyboard")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE: 화면에 안 보이는 창
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);

        var device = new RAWINPUTDEVICE
        {
            UsagePage = 0x01,
            Usage = 0x06, // 키보드
            Flags = RIDEV_INPUTSINK,
            Target = _source.Handle
        };
        if (!RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            RegisterFailed = true;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_INPUT)
        {
            return IntPtr.Zero;
        }

        try
        {
            Handle(lParam);
        }
        catch
        {
            // 키 하나를 못 읽어도 계속 받는다
        }

        return IntPtr.Zero;
    }

    private void Handle(IntPtr hRawInput)
    {
        var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = 0;
        GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, headerSize) != size)
            {
                return;
            }

            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            if (header.Type != RIM_TYPEKEYBOARD || header.Device == IntPtr.Zero)
            {
                return; // 프로그램이 흉내 낸 키 입력(장치 없음)은 무시
            }

            var kb = Marshal.PtrToStructure<RAWKEYBOARD>(buffer + (int)headerSize);
            var name = DeviceName(header.Device);
            var code = _decoder.Push(name, kb.VKey, (kb.Flags & RI_KEY_BREAK) != 0, DateTime.UtcNow);
            if (code is not null)
            {
                BarcodeReceived?.Invoke(code, name, OurWindowIsActive());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private string DeviceName(IntPtr device)
    {
        if (_names.TryGetValue(device, out var name))
        {
            return name;
        }

        uint chars = 0;
        GetRawInputDeviceInfo(device, RIDI_DEVICENAME, IntPtr.Zero, ref chars);
        name = device.ToString();
        if (chars > 0)
        {
            var buf = Marshal.AllocHGlobal((int)chars * 2);
            try
            {
                if (GetRawInputDeviceInfo(device, RIDI_DEVICENAME, buf, ref chars) > 0)
                {
                    name = Marshal.PtrToStringUni(buf) ?? name;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        _names[device] = name;
        return name;
    }

    private static bool OurWindowIsActive()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    public void Dispose()
    {
        if (_source is null)
        {
            return;
        }

        var device = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_REMOVE, Target = IntPtr.Zero };
        RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        _source.RemoveHook(WndProc);
        _source.Dispose();
        _source = null;
    }

    /// <summary>장치 이름을 짧게 보여 줄 때 (VID/PID 부분).</summary>
    public static string ShortName(string device)
    {
        var i = device.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        if (i < 0)
        {
            return device.Length > 40 ? device[..40] + "…" : device;
        }

        var end = device.IndexOf('#', i);
        return end > i ? device[i..end] : device[i..];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref uint size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
