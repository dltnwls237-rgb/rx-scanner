using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace RxScanner.Services;

/// <summary>
/// Universal, zero-dependency 64-bit TWAIN 2.x scanner driver (uses system twaindsm.dll).
/// Automatically detects network & USB TWAIN pharmacy scanners (Epson L5290/Scan 2, Fujitsu fi/ScanSnap,
/// Canon DR, Brother, HP, Samsung, etc.) without needing manufacturer-specific SDKs.
/// </summary>
public sealed class TwainScannerService
{
    private const ushort DG_CONTROL = 0x0001;
    private const ushort DG_IMAGE = 0x0002;
    private const uint DF_APP2 = 0x10000000;
    private const uint DF_DSM2 = 0x20000000;

    private const ushort DAT_CAPABILITY = 0x0001;
    private const ushort DAT_EVENT = 0x0002;
    private const ushort DAT_IDENTITY = 0x0003;
    private const ushort DAT_PARENT = 0x0004;
    private const ushort DAT_PENDINGXFERS = 0x0005;
    private const ushort DAT_USERINTERFACE = 0x0009;
    private const ushort DAT_IMAGENATIVEXFER = 0x0104;

    private const ushort MSG_GET = 0x0001;
    private const ushort MSG_SET = 0x0006;
    private const ushort MSG_GETFIRST = 0x0004;
    private const ushort MSG_GETNEXT = 0x0005;
    private const ushort MSG_OPENDSM = 0x0301;
    private const ushort MSG_CLOSEDSM = 0x0302;
    private const ushort MSG_OPENDS = 0x0401;
    private const ushort MSG_CLOSEDS = 0x0402;
    private const ushort MSG_DISABLEDS = 0x0501;
    private const ushort MSG_ENABLEDS = 0x0502;
    private const ushort MSG_PROCESSEVENT = 0x0601;
    private const ushort MSG_ENDXFER = 0x0701;
    private const ushort MSG_RESET = 0x0007;
    private const ushort MSG_XFERREADY = 0x0101;
    private const ushort MSG_CLOSEDSREQ = 0x0102;
    private const ushort MSG_CLOSEDSOK = 0x0103;

    private const ushort TWRC_SUCCESS = 0;
    private const ushort TWRC_DSEVENT = 4;
    private const ushort TWRC_XFERDONE = 6;
    private const ushort TWRC_ENDOFLIST = 7;

    private const ushort TWON_ONEVALUE = 5;
    private const ushort TWTY_UINT16 = 0x0004;
    private const ushort TWTY_BOOL = 0x0006;
    private const ushort TWTY_FIX32 = 0x0007;

    private const ushort CAP_XFERCOUNT = 0x0001;
    private const ushort CAP_FEEDERENABLED = 0x1002;
    private const ushort CAP_AUTOFEED = 0x1007;
    private const ushort ICAP_PIXELTYPE = 0x0101;
    private const ushort ICAP_UNITS = 0x0102;
    private const ushort ICAP_XRESOLUTION = 0x1118;
    private const ushort ICAP_YRESOLUTION = 0x1119;

    private const ushort TWPT_GRAY = 1;
    private const ushort TWPT_RGB = 2;
    private const ushort TWUN_INCHES = 0;

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_VERSION
    {
        public ushort MajorNum;
        public ushort MinorNum;
        public ushort Language;
        public ushort Country;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)]
        public byte[] Info;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_IDENTITY
    {
        public uint Id;
        public TW_VERSION Version;
        public ushort ProtocolMajor;
        public ushort ProtocolMinor;
        public uint SupportedGroups;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)]
        public byte[] Manufacturer;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)]
        public byte[] ProductFamily;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)]
        public byte[] ProductName;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_USERINTERFACE
    {
        public ushort ShowUI;
        public ushort ModalUI;
        public IntPtr hParent;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_EVENT
    {
        public IntPtr pEvent;
        public ushort TWMessage;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_CAPABILITY
    {
        public ushort Cap;
        public ushort ConType;
        public IntPtr hContainer;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_ONEVALUE
    {
        public ushort ItemType;
        public uint Item;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct TW_PENDINGXFERS
    {
        public ushort Count;
        public uint EOJ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Parent(ref TW_IDENTITY origin, IntPtr dest, ushort dg, ushort dat, ushort msg, ref IntPtr data);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Identity(ref TW_IDENTITY origin, IntPtr dest, ushort dg, ushort dat, ushort msg, ref TW_IDENTITY data);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Cap(ref TW_IDENTITY origin, ref TW_IDENTITY dest, ushort dg, ushort dat, ushort msg, ref TW_CAPABILITY data);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Ui(ref TW_IDENTITY origin, ref TW_IDENTITY dest, ushort dg, ushort dat, ushort msg, ref TW_USERINTERFACE data);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Event(ref TW_IDENTITY origin, ref TW_IDENTITY dest, ushort dg, ushort dat, ushort msg, ref TW_EVENT data);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Xfer(ref TW_IDENTITY origin, ref TW_IDENTITY dest, ushort dg, ushort dat, ushort msg, ref IntPtr hBitmap);

    [DllImport("twaindsm.dll", EntryPoint = "DSM_Entry", CallingConvention = CallingConvention.StdCall)]
    private static extern ushort DSM_Entry_Pending(ref TW_IDENTITY origin, ref TW_IDENTITY dest, ushort dg, ushort dat, ushort msg, ref TW_PENDINGXFERS data);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    public static bool IsAvailable()
    {
        if (NativeLibrary.TryLoad("twaindsm.dll", out IntPtr h))
        {
            NativeLibrary.Free(h);
            return true;
        }
        return false;
    }

    public static List<WiaScannerInfo> ListSourcesOnSta()
    {
        var results = new List<WiaScannerInfo>();
        if (!IsAvailable()) return results;

        IntPtr hwnd = CreateWindowEx(0, "STATIC", "RxScannerTwainHost", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return results;

        var appId = CreateAppIdentity();
        bool dsmOpen = false;
        try
        {
            IntPtr parent = hwnd;
            if (DSM_Entry_Parent(ref appId, IntPtr.Zero, DG_CONTROL, DAT_PARENT, MSG_OPENDSM, ref parent) != TWRC_SUCCESS)
                return results;
            dsmOpen = true;

            var src = CreateEmptyIdentity();
            ushort rc = DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_GETFIRST, ref src);
            while (rc == TWRC_SUCCESS)
            {
                string prod = ReadAscii(src.ProductName);
                string mfg = ReadAscii(src.Manufacturer);
                if (!string.IsNullOrWhiteSpace(prod))
                {
                    results.Add(new WiaScannerInfo("twain:" + prod, prod, string.IsNullOrWhiteSpace(mfg) ? "TWAIN" : mfg));
                }
                src = CreateEmptyIdentity();
                rc = DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_GETNEXT, ref src);
            }
        }
        catch { }
        finally
        {
            if (dsmOpen)
            {
                IntPtr parent = hwnd;
                try { DSM_Entry_Parent(ref appId, IntPtr.Zero, DG_CONTROL, DAT_PARENT, MSG_CLOSEDSM, ref parent); } catch { }
            }
            DestroyWindow(hwnd);
        }

        return results;
    }

    public static WiaScanOutput ScanSinglePageOnSta(
        string productName,
        int dpi,
        string colorMode,
        string sourceMode,
        CancellationToken ct)
    {
        if (!IsAvailable())
            throw new InvalidOperationException("64비트 TWAIN 드라이버 관리자(twaindsm.dll)를 찾을 수 없습니다.");

        IntPtr hwnd = CreateWindowEx(0, "STATIC", "RxScannerTwainScan", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException("TWAIN 메시지 창을 생성하지 못했습니다.");

        var appId = CreateAppIdentity();
        var dsId = CreateEmptyIdentity();
        bool dsmOpen = false;
        bool dsOpen = false;
        bool dsEnabled = false;

        try
        {
            IntPtr parent = hwnd;
            if (DSM_Entry_Parent(ref appId, IntPtr.Zero, DG_CONTROL, DAT_PARENT, MSG_OPENDSM, ref parent) != TWRC_SUCCESS)
                throw new InvalidOperationException("TWAIN 데이터 소스 관리자(OPENDSM)를 열지 못했습니다.");
            dsmOpen = true;

            // Locate matching TWAIN source by ProductName (or first source if empty)
            bool found = false;
            var cand = CreateEmptyIdentity();
            ushort rc = DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_GETFIRST, ref cand);
            while (rc == TWRC_SUCCESS)
            {
                string name = ReadAscii(cand.ProductName);
                if (string.IsNullOrWhiteSpace(productName) ||
                    name.Equals(productName, StringComparison.OrdinalIgnoreCase))
                {
                    dsId = cand;
                    found = true;
                    break;
                }
                cand = CreateEmptyIdentity();
                rc = DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_GETNEXT, ref cand);
            }

            if (!found)
                throw new InvalidOperationException($"TWAIN 스캐너('{productName}')를 찾지 못했습니다.");

            string activeName = ReadAscii(dsId.ProductName);

            if (DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_OPENDS, ref dsId) != TWRC_SUCCESS)
                throw new InvalidOperationException($"스캐너({activeName})를 열지 못했습니다. 전원·Wi-Fi 연결과 다른 스캔 앱 실행 여부를 확인해 주세요.");
            dsOpen = true;

            // Configure single page, inch units, DPI, color/gray, and feeder/flatbed preference
            SetCapOneValue(ref appId, ref dsId, CAP_XFERCOUNT, TWTY_UINT16, 1);
            SetCapOneValue(ref appId, ref dsId, ICAP_UNITS, TWTY_UINT16, TWUN_INCHES);
            SetCapOneValue(ref appId, ref dsId, ICAP_PIXELTYPE, TWTY_UINT16, colorMode == "gray" ? TWPT_GRAY : TWPT_RGB);
            SetCapFix32(ref appId, ref dsId, ICAP_XRESOLUTION, (short)dpi);
            SetCapFix32(ref appId, ref dsId, ICAP_YRESOLUTION, (short)dpi);

            string usedSourceLabel = "자동";
            if (sourceMode == "adf")
            {
                SetCapOneValue(ref appId, ref dsId, CAP_FEEDERENABLED, TWTY_BOOL, 1);
                SetCapOneValue(ref appId, ref dsId, CAP_AUTOFEED, TWTY_BOOL, 1);
                usedSourceLabel = "ADF";
            }
            else if (sourceMode == "flatbed")
            {
                SetCapOneValue(ref appId, ref dsId, CAP_FEEDERENABLED, TWTY_BOOL, 0);
                usedSourceLabel = "평판";
            }

            // Enable headless scan (ShowUI = 0)
            var ui = new TW_USERINTERFACE { ShowUI = 0, ModalUI = 0, hParent = hwnd };
            if (DSM_Entry_Ui(ref appId, ref dsId, DG_CONTROL, DAT_USERINTERFACE, MSG_ENABLEDS, ref ui) != TWRC_SUCCESS)
            {
                throw new InvalidOperationException($"스캐너({activeName}) 시작 실패. 용지가 올려져 있는지 또는 다른 스캔 앱이 열려 있는지 확인해 주세요.");
            }
            dsEnabled = true;

            // Pump Windows messages until MSG_XFERREADY or timeout (90 seconds — allows 400/600 DPI Wi-Fi scans)
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            byte[]? jpegBytes = null;

            IntPtr msgBuf = Marshal.AllocHGlobal(Marshal.SizeOf<MSG>());
            try
            {
                while (DateTime.UtcNow < deadline && jpegBytes is null)
                {
                    ct.ThrowIfCancellationRequested();

                    while (PeekMessage(out MSG winMsg, IntPtr.Zero, 0, 0, 1))
                    {
                        Marshal.StructureToPtr(winMsg, msgBuf, false);
                        var twEvent = new TW_EVENT { pEvent = msgBuf, TWMessage = 0 };
                        ushort evRc = DSM_Entry_Event(ref appId, ref dsId, DG_CONTROL, DAT_EVENT, MSG_PROCESSEVENT, ref twEvent);

                        if (evRc == TWRC_DSEVENT)
                        {
                            if (twEvent.TWMessage == MSG_XFERREADY)
                            {
                                IntPtr hDib = IntPtr.Zero;
                                ushort xferRc = DSM_Entry_Xfer(ref appId, ref dsId, DG_IMAGE, DAT_IMAGENATIVEXFER, MSG_GET, ref hDib);

                                var pending = new TW_PENDINGXFERS();
                                DSM_Entry_Pending(ref appId, ref dsId, DG_CONTROL, DAT_PENDINGXFERS, MSG_ENDXFER, ref pending);
                                if (pending.Count != 0)
                                {
                                    DSM_Entry_Pending(ref appId, ref dsId, DG_CONTROL, DAT_PENDINGXFERS, MSG_RESET, ref pending);
                                }

                                if ((xferRc == TWRC_XFERDONE || xferRc == TWRC_SUCCESS) && hDib != IntPtr.Zero)
                                {
                                    try
                                    {
                                        jpegBytes = ConvertDibHandleToJpeg(hDib);
                                    }
                                    finally
                                    {
                                        GlobalFree(hDib);
                                    }
                                    break;
                                }
                                throw new InvalidOperationException("스캐너에서 이미지 데이터를 전송받지 못했습니다.");
                            }
                            else if (twEvent.TWMessage is MSG_CLOSEDSREQ or MSG_CLOSEDSOK)
                            {
                                throw new InvalidOperationException("스캐너 작업이 취소되었거나 용지가 없습니다.");
                            }
                        }
                        else
                        {
                            TranslateMessage(ref winMsg);
                            DispatchMessage(ref winMsg);
                        }
                    }

                    if (jpegBytes is null) Thread.Sleep(15);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(msgBuf);
            }

            if (jpegBytes is null || jpegBytes.Length == 0)
                throw new InvalidOperationException("스캐너 응답 시간이 초과되었습니다(90초). 스캐너 전원과 용지를 확인해 주세요.");

            return new WiaScanOutput(jpegBytes, ".jpg", activeName, dpi, usedSourceLabel);
        }
        finally
        {
            if (dsEnabled)
            {
                var ui = new TW_USERINTERFACE { ShowUI = 0, ModalUI = 0, hParent = hwnd };
                try { DSM_Entry_Ui(ref appId, ref dsId, DG_CONTROL, DAT_USERINTERFACE, MSG_DISABLEDS, ref ui); } catch { }
            }
            if (dsOpen)
            {
                try { DSM_Entry_Identity(ref appId, IntPtr.Zero, DG_CONTROL, DAT_IDENTITY, MSG_CLOSEDS, ref dsId); } catch { }
            }
            if (dsmOpen)
            {
                IntPtr parent = hwnd;
                try { DSM_Entry_Parent(ref appId, IntPtr.Zero, DG_CONTROL, DAT_PARENT, MSG_CLOSEDSM, ref parent); } catch { }
            }
            DestroyWindow(hwnd);
        }
    }

    private static byte[] ConvertDibHandleToJpeg(IntPtr hDib)
    {
        IntPtr ptr = GlobalLock(hDib);
        if (ptr == IntPtr.Zero)
            throw new InvalidOperationException("스캔 이미지 메모리 잠금 실패");

        try
        {
            var bmi = Marshal.PtrToStructure<BITMAPINFOHEADER>(ptr);
            int headerSize = (int)bmi.biSize;
            int colorCount = bmi.biClrUsed > 0
                ? (int)bmi.biClrUsed
                : (bmi.biBitCount <= 8 ? (1 << bmi.biBitCount) : 0);
            int paletteSize = colorCount * 4;
            int pixelOffset = 14 + headerSize + paletteSize;

            ulong dibBytes = GlobalSize(hDib).ToUInt64();
            int stride = (((bmi.biWidth * bmi.biBitCount) + 31) / 32) * 4;
            int computedImgSize = stride * Math.Abs(bmi.biHeight);
            int rawDibLen = dibBytes > 0
                ? (int)Math.Min(dibBytes, (ulong)(headerSize + paletteSize + Math.Max((int)bmi.biSizeImage, computedImgSize)))
                : headerSize + paletteSize + Math.Max((int)bmi.biSizeImage, computedImgSize);

            byte[] bmpFile = new byte[14 + rawDibLen];
            // 14-byte BITMAPFILEHEADER
            bmpFile[0] = (byte)'B';
            bmpFile[1] = (byte)'M';
            BitConverter.GetBytes(bmpFile.Length).CopyTo(bmpFile, 2);
            BitConverter.GetBytes(pixelOffset).CopyTo(bmpFile, 10);
            Marshal.Copy(ptr, bmpFile, 14, rawDibLen);

            using var skBmp = SKBitmap.Decode(bmpFile)
                ?? throw new InvalidOperationException("스캔된 DIB 이미지를 디코딩할 수 없습니다.");
            using var img = SKImage.FromBitmap(skBmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 94);
            return encoded.ToArray();
        }
        finally
        {
            GlobalUnlock(hDib);
        }
    }

    private static void SetCapOneValue(ref TW_IDENTITY appId, ref TW_IDENTITY dsId, ushort cap, ushort itemType, uint value)
    {
        IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)Marshal.SizeOf<TW_ONEVALUE>());
        if (hMem == IntPtr.Zero) return;
        try
        {
            IntPtr p = GlobalLock(hMem);
            if (p != IntPtr.Zero)
            {
                Marshal.StructureToPtr(new TW_ONEVALUE { ItemType = itemType, Item = value }, p, false);
                GlobalUnlock(hMem);
            }
            var twCap = new TW_CAPABILITY { Cap = cap, ConType = TWON_ONEVALUE, hContainer = hMem };
            DSM_Entry_Cap(ref appId, ref dsId, DG_CONTROL, DAT_CAPABILITY, MSG_SET, ref twCap);
        }
        catch { }
        finally
        {
            GlobalFree(hMem);
        }
    }

    private static void SetCapFix32(ref TW_IDENTITY appId, ref TW_IDENTITY dsId, ushort cap, short whole)
    {
        uint packed = (ushort)whole; // Frac = 0 -> upper 16 bits are 0
        SetCapOneValue(ref appId, ref dsId, cap, TWTY_FIX32, packed);
    }

    private static TW_IDENTITY CreateAppIdentity() => new()
    {
        Id = 0,
        Version = new TW_VERSION { MajorNum = 1, MinorNum = 0, Language = 13, Country = 82, Info = PadAscii34("1.0") },
        ProtocolMajor = 2,
        ProtocolMinor = 3,
        SupportedGroups = DG_CONTROL | DG_IMAGE | DF_APP2,
        Manufacturer = PadAscii34("RxScanner"),
        ProductFamily = PadAscii34("RxScanner"),
        ProductName = PadAscii34("RxScanner")
    };

    private static TW_IDENTITY CreateEmptyIdentity() => new()
    {
        Version = new TW_VERSION { Info = new byte[34] },
        Manufacturer = new byte[34],
        ProductFamily = new byte[34],
        ProductName = new byte[34]
    };

    private static byte[] PadAscii34(string text)
    {
        var buf = new byte[34];
        byte[] src = Encoding.ASCII.GetBytes(text);
        Array.Copy(src, buf, Math.Min(src.Length, 33));
        return buf;
    }

    private static string ReadAscii(byte[]? buf)
    {
        if (buf is null) return string.Empty;
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return Encoding.Default.GetString(buf, 0, len).Trim();
    }
}
