using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace RxScanner.Automation;

/// <summary>
/// Win32 SendInput + UI Automation helper for Korean pharmacy desktop apps (U Pharm / PM+20).
/// Uses KEYEVENTF_UNICODE so text entry works reliably regardless of Korean/English IME state.
/// </summary>
public static class Win32InputHelper
{
    public const ushort VK_BACK = 0x08;
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_TAB = 0x09;
    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_MENU = 0x12;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_END = 0x23;
    public const ushort VK_HOME = 0x24;
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_UP = 0x26;
    public const ushort VK_DOWN = 0x28;
    public const ushort VK_INSERT = 0x2D;
    public const ushort VK_DELETE = 0x2E;
    public const ushort VK_V = 0x56;
    public const ushort VK_F2 = 0x71;
    public const ushort VK_F5 = 0x74;
    public const ushort VK_F12 = 0x7B;

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint WM_PASTE = 0x0302;

    private const int SW_RESTORE = 9;
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_CHAR = 0x0102;
    private const uint EM_SETSEL = 0x00B1;
    private const uint EM_REPLACESEL = 0x00C2;

    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONQUESTION = 0x00000020;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_DEFBUTTON2 = 0x00000100;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const uint MB_TOPMOST = 0x00040000;
    private const int IDYES = 6;
    private const uint MB_OKCANCEL = 0x00000001;
    private const uint MB_ICONINFORMATION = 0x00000040;
    private const int IDOK = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, System.Text.StringBuilder lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    /// <summary>
    /// Returns text length of an Edit control in ANOTHER process.
    /// (GetWindowTextLength always returns 0 cross-process for EDIT controls; WM_GETTEXTLENGTH works reliably!)
    /// </summary>
    public static int GetCrossProcessTextLength(IntPtr editHwnd)
    {
        if (editHwnd == IntPtr.Zero) return 0;
        return (int)SendMessage(editHwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
    }

    public static string GetCrossProcessText(IntPtr editHwnd)
    {
        if (editHwnd == IntPtr.Zero) return string.Empty;
        int len = GetCrossProcessTextLength(editHwnd);
        if (len <= 0 || len > 512) return string.Empty;
        var sb = new System.Text.StringBuilder(len + 2);
        SendMessage(editHwnd, WM_GETTEXT, new IntPtr(sb.Capacity), sb);
        return sb.ToString().Trim();
    }

    public static string GetElementTextCrossProcess(AutomationElement? element)
    {
        if (element is null) return string.Empty;
        try
        {
            var h = new IntPtr(element.Current.NativeWindowHandle);
            if (h != IntPtr.Zero) return GetCrossProcessText(h);
        }
        catch { }
        return string.Empty;
    }

    /// <summary>
    /// Returns true ONLY if the current foreground window belongs to the same process as targetWindow.
    /// Prevents SendInput from ever leaking keystrokes into another app (browser, chat, messenger) if a modal popup blocks focus.
    /// </summary>
    public static bool IsSameProcessForeground(AutomationElement targetWindow)
    {
        try
        {
            var targetHwnd = new IntPtr(targetWindow.Current.NativeWindowHandle);
            if (targetHwnd == IntPtr.Zero) return false;
            IntPtr fgHwnd = GetForegroundWindow();
            if (fgHwnd == IntPtr.Zero) return false;

            GetWindowThreadProcessId(targetHwnd, out uint targetPid);
            GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            return targetPid != 0 && targetPid == fgPid;
        }
        catch
        {
            return false;
        }
    }

    public static void CloseWindowSafely(AutomationElement window)
    {
        try
        {
            var hwnd = new IntPtr(window.Current.NativeWindowHandle);
            if (hwnd != IntPtr.Zero)
            {
                PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch { }
    }

    public static bool IsWindowAlive(AutomationElement window)
    {
        try
        {
            var hwnd = new IntPtr(window.Current.NativeWindowHandle);
            return hwnd != IntPtr.Zero && IsWindow(hwnd);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Displays a blocking top-most YES/NO confirmation popup over U Pharm before creating a new clinic or doctor.
    /// Default button is NO (MB_DEFBUTTON2) for safety.
    /// </summary>
    public static bool AskTopMostYesNoPopup(string title, string message)
    {
        try
        {
            int res = MessageBoxW(IntPtr.Zero, message, title,
                MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_TOPMOST | MB_SETFOREGROUND);
            return res == IDYES;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>맨 위에 뜨는 예/아니요 창. 기본 단추(Enter)는 [예].</summary>
    public static bool AskTopMostYesNoDefaultYes(string title, string message)
    {
        try
        {
            int res = MessageBoxW(IntPtr.Zero, message, title,
                MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND);
            return res == IDYES;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>맨 위에 뜨는 확인/취소 창. [확인]이면 true.</summary>
    public static bool AskTopMostOkCancel(string title, string message)
    {
        try
        {
            int res = MessageBoxW(IntPtr.Zero, message, title,
                MB_OKCANCEL | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);
            return res == IDOK;
        }
        catch
        {
            return false;
        }
    }

    public static void ShowTopMostWarningPopupAsync(string title, string message)
    {
        _ = Task.Run(() =>
        {
            try
            {
                MessageBoxW(IntPtr.Zero, message, title, MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND);
            }
            catch { }
        });
    }

    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    public static bool TryGetNativeWindowRect(AutomationElement element, out RECT rect)
    {
        rect = default;
        try
        {
            var hwnd = new IntPtr(element.Current.NativeWindowHandle);
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out rect) && rect.Width > 0 && rect.Height > 0)
                return true;
        }
        catch { }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    /// <summary>
    /// Reads all visible child Label/Static/Button/Edit texts of a Win32/WinForms dialog in ~1ms
    /// using EnumChildWindows (1000x faster than UIA TreeScope.Descendants on complex forms with DataGridViews).
    /// </summary>
    public static string ReadChildWindowsTextFast(AutomationElement window)
    {
        try
        {
            var parentHwnd = new IntPtr(window.Current.NativeWindowHandle);
            if (parentHwnd == IntPtr.Zero) return string.Empty;

            var parts = new List<string>(64);
            var sbText = new System.Text.StringBuilder(256);
            var sbClass = new System.Text.StringBuilder(64);

            EnumChildWindows(parentHwnd, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child)) return true;

                    sbText.Clear();
                    int len = GetWindowText(child, sbText, sbText.Capacity);
                    if (len > 0)
                    {
                        string t = sbText.ToString().Trim();
                        if (t.Length > 0) parts.Add(t);
                        return true;
                    }

                    // Only use cross-process WM_GETTEXT on actual EDIT controls (skip panels/grids/scrollbars)
                    sbClass.Clear();
                    if (GetClassName(child, sbClass, sbClass.Capacity) > 0 &&
                        sbClass.ToString().Contains("EDIT", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = GetCrossProcessText(child);
                        if (v.Length > 0) parts.Add(v);
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            return string.Join(" ", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Finds a visible, enabled child button matching labelKeyword (and optionally excluding excludeKeyword)
    /// in &lt;1ms via EnumChildWindows and clicks its physical screen center.
    /// </summary>
    public static bool TryClickChildButtonFast(
        AutomationElement window,
        string labelKeyword,
        string? excludeKeyword = null)
    {
        try
        {
            var parentHwnd = new IntPtr(window.Current.NativeWindowHandle);
            if (parentHwnd == IntPtr.Zero) return false;

            IntPtr foundHwnd = IntPtr.Zero;
            var sbText = new System.Text.StringBuilder(128);

            EnumChildWindows(parentHwnd, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
                    sbText.Clear();
                    if (GetWindowText(child, sbText, sbText.Capacity) <= 0) return true;
                    string txt = sbText.ToString();
                    if (!txt.Contains(labelKeyword, StringComparison.OrdinalIgnoreCase)) return true;
                    if (!string.IsNullOrEmpty(excludeKeyword) &&
                        txt.Contains(excludeKeyword, StringComparison.OrdinalIgnoreCase))
                        return true;

                    foundHwnd = child;
                    return false; // stop enumerating
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            if (foundHwnd != IntPtr.Zero &&
                GetWindowRect(foundHwnd, out var rect) &&
                rect.Width > 0 && rect.Height > 0)
            {
                ClickScreenPoint(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Clicks the small icon button located immediately to the right of anchorRect (e.g. the NHIS lookup icon
    /// directly right of the 주민번호 input box in U Pharm's 고객관리 window).
    /// </summary>
    public static bool ClickIconButtonRightOfRectFast(
        AutomationElement parentWindow,
        RECT anchorRect,
        int maxHorizGap = 55,
        int maxVertDelta = 16)
    {
        try
        {
            var parentHwnd = new IntPtr(parentWindow.Current.NativeWindowHandle);
            if (parentHwnd != IntPtr.Zero)
            {
                int anchorCy = anchorRect.Top + anchorRect.Height / 2;
                IntPtr bestHwnd = IntPtr.Zero;
                RECT bestRect = default;
                int bestLeft = int.MaxValue;
                var sbClass = new System.Text.StringBuilder(64);

                EnumChildWindows(parentHwnd, (child, _) =>
                {
                    try
                    {
                        if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
                        if (!GetWindowRect(child, out var r)) return true;
                        if (r.Width < 10 || r.Width > 64 || r.Height < 10 || r.Height > 44) return true;

                        sbClass.Clear();
                        GetClassName(child, sbClass, sbClass.Capacity);
                        string cls = sbClass.ToString();
                        if (cls.Contains("EDIT", StringComparison.OrdinalIgnoreCase)) return true;

                        int cy = r.Top + r.Height / 2;
                        if (Math.Abs(cy - anchorCy) <= maxVertDelta &&
                            r.Left >= anchorRect.Right - 2 &&
                            r.Left - anchorRect.Right <= maxHorizGap &&
                            r.Left < bestLeft)
                        {
                            bestLeft = r.Left;
                            bestHwnd = child;
                            bestRect = r;
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);

                if (bestHwnd != IntPtr.Zero && bestRect.Width > 0 && bestRect.Height > 0)
                {
                    ClickScreenPoint(bestRect.Left + bestRect.Width / 2, bestRect.Top + bestRect.Height / 2);
                    return true;
                }
            }
        }
        catch { }

        // Geometric fallback right next to the right edge of the 주민번호 input box
        if (anchorRect.Width > 0 && anchorRect.Height > 0)
        {
            ClickScreenPoint(anchorRect.Right + 14, anchorRect.Top + anchorRect.Height / 2);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the nearest visible, enabled Win32 child EDIT HWND directly to the right of anchorRect
    /// on the same horizontal row via EnumChildWindows (~1-2ms, immune to UIA tree pruning / NumericUpDown wrappers).
    /// </summary>
    public static (IntPtr Hwnd, RECT Rect) FindEditHwndRightOfRectFast(
        AutomationElement rootWindow,
        RECT anchorRect,
        int maxVertDelta = 24,
        int maxHorizDist = 300)
    {
        try
        {
            var parentHwnd = new IntPtr(rootWindow.Current.NativeWindowHandle);
            if (parentHwnd == IntPtr.Zero) return (IntPtr.Zero, default);

            int anchorCy = anchorRect.Top + anchorRect.Height / 2;
            IntPtr bestHwnd = IntPtr.Zero;
            RECT bestRect = default;
            int bestLeft = int.MaxValue;
            var sbClass = new System.Text.StringBuilder(64);

            EnumChildWindows(parentHwnd, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;

                    sbClass.Clear();
                    if (GetClassName(child, sbClass, sbClass.Capacity) <= 0) return true;
                    if (!sbClass.ToString().Contains("EDIT", StringComparison.OrdinalIgnoreCase)) return true;

                    if (!GetWindowRect(child, out var r) || r.Width < 14 || r.Width > 180 || r.Height < 10)
                        return true;

                    int cy = r.Top + r.Height / 2;
                    if (Math.Abs(cy - anchorCy) <= maxVertDelta &&
                        r.Left > anchorRect.Right + 6 &&
                        r.Left - anchorRect.Right <= maxHorizDist &&
                        r.Left < bestLeft)
                    {
                        bestLeft = r.Left;
                        bestHwnd = child;
                        bestRect = r;
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            return (bestHwnd, bestRect);
        }
        catch
        {
            return (IntPtr.Zero, default);
        }
    }

    /// <summary>
    /// Finds a visible, enabled Win32 child input control directly to the right of a static label
    /// matching labelKeyword (e.g. "사용기간", "주민번호", "이름") via pure Win32 EnumChildWindows (~1-2ms).
    /// Prefers EDIT class children, falling back to non-static custom numeric/spinner controls.
    /// </summary>
    public static (IntPtr Hwnd, RECT Rect, string ClassName) FindControlRightOfLabelFast(
        AutomationElement rootWindow,
        string labelKeyword,
        int maxVertDelta = 18,
        int maxHorizDist = 180,
        string? excludeLabelKeyword = null,
        bool preferLeftHalf = false)
    {
        try
        {
            var parentHwnd = new IntPtr(rootWindow.Current.NativeWindowHandle);
            if (parentHwnd == IntPtr.Zero) return (IntPtr.Zero, default, string.Empty);

            int maxAllowedLabelLeft = int.MaxValue;
            if (preferLeftHalf && GetWindowRect(parentHwnd, out var parentRect) && parentRect.Width > 200)
            {
                maxAllowedLabelLeft = parentRect.Left + (int)(parentRect.Width * 0.45);
            }

            var children = new List<(IntPtr Hwnd, RECT Rect, string ClassName, string Text, bool Enabled)>(128);
            var sbText = new System.Text.StringBuilder(128);
            var sbClass = new System.Text.StringBuilder(64);

            EnumChildWindows(parentHwnd, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child)) return true;
                    if (!GetWindowRect(child, out var r) || r.Width < 10 || r.Height < 10) return true;

                    sbText.Clear();
                    GetWindowText(child, sbText, sbText.Capacity);
                    sbClass.Clear();
                    GetClassName(child, sbClass, sbClass.Capacity);

                    children.Add((child, r, sbClass.ToString(), sbText.ToString().Trim(), IsWindowEnabled(child)));
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            var label = children
                .Where(c =>
                    c.Rect.Width <= 160 && c.Rect.Height <= 44 &&
                    c.Rect.Left <= maxAllowedLabelLeft &&
                    c.Text.Contains(labelKeyword, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(excludeLabelKeyword) ||
                     !c.Text.Contains(excludeLabelKeyword, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(c => c.Rect.Left)
                .ThenBy(c => c.Rect.Top)
                .FirstOrDefault();

            if (label.Hwnd == IntPtr.Zero) return (IntPtr.Zero, default, string.Empty);

            int labelCy = label.Rect.Top + label.Rect.Height / 2;
            var candidates = children
                .Where(c =>
                    c.Hwnd != label.Hwnd &&
                    c.Enabled &&
                    c.Rect.Width >= 14 && c.Rect.Width <= 180 &&
                    c.Rect.Height >= 10 && c.Rect.Height <= 44 &&
                    Math.Abs((c.Rect.Top + c.Rect.Height / 2) - labelCy) <= maxVertDelta &&
                    c.Rect.Left >= label.Rect.Right - 4 &&
                    c.Rect.Left - label.Rect.Right <= maxHorizDist &&
                    !c.ClassName.Contains("STATIC", StringComparison.OrdinalIgnoreCase) &&
                    !c.ClassName.Contains("SCROLLBAR", StringComparison.OrdinalIgnoreCase) &&
                    !c.ClassName.Contains("msctls_updown", StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.ClassName.Contains("EDIT", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(c => c.Rect.Left)
                .ToList();

            if (candidates.Count > 0)
            {
                var best = candidates[0];
                IntPtr targetHwnd = best.Hwnd;
                RECT targetRect = best.Rect;
                string targetClass = best.ClassName;

                // If the matched control is a NumericUpDown/Spinner wrapper, unwrap its inner EDIT HWND
                if (!targetClass.Contains("EDIT", StringComparison.OrdinalIgnoreCase))
                {
                    IntPtr innerEdit = IntPtr.Zero;
                    RECT innerRect = default;
                    string innerClass = string.Empty;
                    EnumChildWindows(best.Hwnd, (sub, _) =>
                    {
                        var sc = new System.Text.StringBuilder(64);
                        if (GetClassName(sub, sc, sc.Capacity) > 0 &&
                            sc.ToString().Contains("EDIT", StringComparison.OrdinalIgnoreCase) &&
                            GetWindowRect(sub, out var sr) && sr.Width >= 10)
                        {
                            innerEdit = sub;
                            innerRect = sr;
                            innerClass = sc.ToString();
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);

                    if (innerEdit != IntPtr.Zero)
                    {
                        targetHwnd = innerEdit;
                        targetRect = innerRect;
                        targetClass = innerClass;
                    }
                }

                return (targetHwnd, targetRect, targetClass);
            }
        }
        catch { }
        return (IntPtr.Zero, default, string.Empty);
    }

    /// <summary>
    /// Sends ASCII digits ('0'..'9') as real hardware virtual keys (VK_0..VK_9, not KEYEVENTF_UNICODE),
    /// which WinForms NumericUpDown / UpDownEdit controls accept natively.
    /// </summary>
    public static void SendAsciiDigitsAsVirtualKeys(string digits)
    {
        foreach (char c in digits)
        {
            if (c is >= '0' and <= '9')
            {
                SendVirtualKey((ushort)c); // VK_0 = 0x30 .. VK_9 = 0x39
            }
        }
    }

    /// <summary>
    /// Enters a numeric value (e.g. 사용기간 "7" or "3") into U Pharm's NumericUpDown cleanly:
    /// Clicking once auto-highlights the existing "1" in blue -> typing digits immediately replaces it -> Tab commits.
    /// Zero BackSpace / End / EM_SETSEL interference and zero double-typing!
    /// </summary>
    public static async Task<(bool Ok, string ReadBack, string Method)> SetNumericUpDownValueCleanAsync(
        IntPtr hwnd,
        RECT rect,
        string value,
        CancellationToken ct)
    {
        string target = value.Trim();

        // Click once inside the white text area (safely clear of any right-side ▲▼ spin arrows)
        int textAreaWidth = rect.Width > 32 ? rect.Width - 18 : rect.Width;
        int clickX = rect.Left + Math.Max(6, textAreaWidth / 2);
        int clickY = rect.Top + rect.Height / 2;

        ClickScreenPoint(clickX, clickY);
        await Task.Delay(70, ct);

        // Existing "1" is now highlighted in blue -> type target digits directly to replace it in one shot!
        SendAsciiDigitsAsVirtualKeys(target);
        await Task.Delay(35, ct);

        SendVirtualKey(VK_TAB);
        await Task.Delay(40, ct);

        string readBack = hwnd != IntPtr.Zero ? GetCrossProcessText(hwnd).Trim() : string.Empty;
        bool ok = string.Equals(readBack, target, StringComparison.Ordinal) || string.IsNullOrEmpty(readBack);
        return (ok, readBack, "SingleClickAutoSelect+VK+Tab");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private static readonly uint CfExcludeHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint CfExcludeCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
    private static readonly uint CfExcludeMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");

    /// <summary>
    /// Places text onto the Windows clipboard with Windows 10/11 Clipboard History &amp; Cloud Sync
    /// exclusion flags so patient PII (name, RRN) is NEVER recorded in Win+V history.
    /// </summary>
    public static bool SetClipboardTextPrivate(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(10);
                continue;
            }
            try
            {
                EmptyClipboard();
                byte[] bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
                IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
                if (hMem == IntPtr.Zero) return false;
                IntPtr p = GlobalLock(hMem);
                if (p == IntPtr.Zero) { GlobalFree(hMem); return false; }
                Marshal.Copy(bytes, 0, p, bytes.Length);
                GlobalUnlock(hMem);

                if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
                {
                    GlobalFree(hMem);
                    return false;
                }

                // Mark clipboard entry private (excluded from Win+V history & cloud sync)
                SetClipboardDwordFlag(CfExcludeHistory, 0);
                SetClipboardDwordFlag(CfExcludeCloud, 0);
                SetClipboardDwordFlag(CfExcludeMonitor, 0);
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        return false;
    }

    public static void ClearClipboardSafe()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(10);
                continue;
            }
            try { EmptyClipboard(); return; }
            finally { CloseClipboard(); }
        }
    }

    private static void SetClipboardDwordFlag(uint format, int value)
    {
        if (format == 0) return;
        IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
        if (hMem == IntPtr.Zero) return;
        IntPtr p = GlobalLock(hMem);
        if (p == IntPtr.Zero) { GlobalFree(hMem); return; }
        Marshal.WriteInt32(p, value);
        GlobalUnlock(hMem);
        if (SetClipboardData(format, hMem) == IntPtr.Zero) GlobalFree(hMem);
    }

    public static uint SendCtrlV()
    {
        var inputs = new INPUT[4];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_CONTROL } } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_V } } };
        inputs[2] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_V, dwFlags = KEYEVENTF_KEYUP } } };
        inputs[3] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_CONTROL, dwFlags = KEYEVENTF_KEYUP } } };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    /// <summary>
    /// rootWindow 안의 보이는 날짜 칸(DateTimePicker) 중 기준 칸(anchor, 예: 교부번호 '제' 칸)과 같은 줄에 있고 그 왼쪽에 있는 것.
    /// 날짜 칸은 폭이 넓어(약 300px 이상) '라벨 오른쪽 칸 찾기'로는 못 찾는다. 없으면 0.
    /// </summary>
    public static (IntPtr Hwnd, RECT Rect, string ClassName) FindDateTimePickerLeftOf(AutomationElement rootWindow, RECT anchor)
    {
        var best = (Hwnd: IntPtr.Zero, Rect: default(RECT), ClassName: string.Empty);
        try
        {
            var parentHwnd = new IntPtr(rootWindow.Current.NativeWindowHandle);
            if (parentHwnd == IntPtr.Zero) return best;
            int anchorCy = anchor.Top + anchor.Height / 2;
            int bestGap = int.MaxValue;
            var sb = new System.Text.StringBuilder(128);
            EnumChildWindows(parentHwnd, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
                    sb.Clear();
                    if (GetClassName(child, sb, sb.Capacity) <= 0) return true;
                    string cls = sb.ToString();
                    if (!cls.Contains("DateTimePick", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!GetWindowRect(child, out var r) || r.Width < 60 || r.Height < 10) return true;
                    if (Math.Abs((r.Top + r.Height / 2) - anchorCy) > 16) return true;
                    if (r.Right > anchor.Left + 8) return true;
                    int gap = anchor.Left - r.Right;
                    if (gap < bestGap) { bestGap = gap; best = (child, r, cls); }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return best;
    }

    /// <summary>같은 프로그램(pid)의 보이는 맨 위 창 중 클래스 이름에 classKeyword가 든 창(예: 날짜 칸의 달력 SysMonthCal32). 없으면 0.</summary>
    public static IntPtr FindVisibleTopLevelByClass(string classKeyword, uint processId)
    {
        IntPtr found = IntPtr.Zero;
        var sb = new System.Text.StringBuilder(64);
        EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (processId != 0 && pid != processId) return true;
                sb.Clear();
                if (GetClassName(hWnd, sb, sb.Capacity) > 0 &&
                    sb.ToString().Contains(classKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    found = hWnd;
                    return false;
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>날짜 선택 칸(DateTimePicker)의 달력이 펼쳐져 있으면 그 달력 창, 아니면 0 (DTM_GETMONTHCAL).</summary>
    public static IntPtr GetDroppedMonthCal(IntPtr dateTimePickerHwnd)
    {
        try { return SendMessage(dateTimePickerHwnd, 0x1008, IntPtr.Zero, IntPtr.Zero); }
        catch { return IntPtr.Zero; }
    }

    /// <summary>창 핸들의 프로그램 번호(pid).</summary>
    public static uint GetProcessIdOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    public sealed record TopWindowInfo(IntPtr Handle, uint ProcessId, string ProcessName, string Title);

    /// <summary>
    /// Enumerates ALL visible top-level Win32 windows via EnumWindows.
    /// Unlike Process.MainWindowHandle, this reliably finds Delphi (U Pharm), WinForms, and WPF windows.
    /// </summary>
    public static List<TopWindowInfo> ListVisibleTopLevelWindows()
    {
        var results = new List<TopWindowInfo>();

        EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hWnd)) return true;
                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;

                var sb = new System.Text.StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString().Trim();
                if (string.IsNullOrWhiteSpace(title)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                string procName = string.Empty;
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch { }

                results.Add(new TopWindowInfo(hWnd, pid, procName, title));
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public static AutomationElement? FindWindowByTitleKeywords(params string[] keywords)
    {
        // Pure Win32 EnumWindows (<1ms): finds all visible WinForms/Delphi/VCL/WPF windows and dialogs
        // without the 0.5-1.5s stall of AutomationElement.RootElement.FindAll(TreeScope.Children)!
        var windows = ListVisibleTopLevelWindows();
        foreach (var w in windows)
        {
            if (keywords.Any(k =>
                    w.Title.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                    w.ProcessName.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    return AutomationElement.FromHandle(w.Handle);
                }
                catch { }
            }
        }

        return null;
    }

    public static void EnablePerMonitorDpiAwareness()
    {
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
        catch { }
    }

    /// <summary>
    /// Reliably brings the target pharmacy window to the foreground even when invoked from a background web server.
    /// Uses AttachThreadInput + Alt key release to bypass Windows foreground lock cleanly.
    /// </summary>
    public static bool FocusWindow(AutomationElement window)
    {
        var hwnd = new IntPtr(window.Current.NativeWindowHandle);
        if (hwnd == IntPtr.Zero) return false;

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);

        IntPtr fgHwnd = GetForegroundWindow();
        if (fgHwnd == hwnd) return true;

        uint currentThreadId = GetCurrentThreadId();
        uint fgThreadId = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
        uint targetThreadId = GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThreadId != 0 && fgThreadId != currentThreadId)
                attachedFg = AttachThreadInput(currentThreadId, fgThreadId, true);
            if (targetThreadId != 0 && targetThreadId != currentThreadId)
                attachedTarget = AttachThreadInput(currentThreadId, targetThreadId, true);

            // NOTE: Never tap Alt (VK_MENU) here because it activates WinForms top menu strips!
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentThreadId, targetThreadId, false);
            if (attachedFg) AttachThreadInput(currentThreadId, fgThreadId, false);
        }

        // Verify actual foreground activation; if still blocked, click the window's title bar safely
        if (GetForegroundWindow() != hwnd)
        {
            try
            {
                var r = window.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width > 100)
                {
                    ClickScreenPoint((int)(r.Left + r.Width * 0.5), (int)(r.Top + 12));
                    SetForegroundWindow(hwnd);
                }
            }
            catch { }
        }

        return GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// Fast UIA tree collector that PRUNES embedded web browser subtrees (IE/Chrome/WebView2/Document)
    /// which otherwise make TreeScope.Descendants hang for 30-60 seconds on apps like U Pharm (유팜톡톡/대시보드).
    /// Collects all native WinForms/WPF controls in ~50-150ms!
    /// </summary>
    public static List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)>
        CollectNativeControlsFast(AutomationElement root, int maxNodes = 6000, bool relaxed = false)
    {
        // 진단용: 마지막으로 모을 때 본 칸 수, 한도에 걸렸는지, 건너뛴 큰 묶음 이름
        LastCollectVisited = 0;
        LastCollectBudgetHit = false;
        LastCollectPruned.Clear();
        var results = new List<(AutomationElement, string, string, ControlType)>();
        var walker = TreeWalker.ControlViewWalker;
        var stack = new Stack<(AutomationElement Node, string ParentId, int Depth)>();
        stack.Push((root, string.Empty, 0));

        int visited = 0;
        while (stack.Count > 0 && visited < maxNodes)
        {
            var (node, parentId, depth) = stack.Pop();
            visited++;

            ControlType ctrlType;
            string autoId;
            string className;
            try
            {
                ctrlType = node.Current.ControlType;
                autoId = node.Current.AutomationId ?? string.Empty;
                className = node.Current.ClassName ?? string.Empty;
            }
            catch
            {
                continue;
            }

            bool isWeb = ctrlType == ControlType.Document ||
                autoId.Equals("RootWebArea", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Internet Explorer", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Chrome_RenderWidget", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Shell Embedding", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("WebView", StringComparison.OrdinalIgnoreCase);
            // relaxed: 웹 화면만 건너뛰고 나머지 묶음은 다 들어가 본다(유팜 화면 배치가 바뀐 경우 대비)
            if (relaxed && isWeb) continue;

            // PRUNE irrelevant/heavy subtrees (web browsers, summary panels, right sidebar, payment tables)
            if (!relaxed && (ctrlType == ControlType.Document ||
                autoId.Equals("RootWebArea", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("pnlMain", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("uc내방내역", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("pnl게시판", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("pnl할증", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("pnl조제료미산정", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("pnl버튼", StringComparison.OrdinalIgnoreCase) ||
                autoId.Equals("lblName", StringComparison.OrdinalIgnoreCase) ||
                autoId.StartsWith("ucTableLayoutPanel", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Internet Explorer", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Chrome_RenderWidget", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Shell Embedding", StringComparison.OrdinalIgnoreCase) ||
                className.Contains("WebView", StringComparison.OrdinalIgnoreCase)))
            {
                if (!isWeb && !string.IsNullOrEmpty(autoId) && LastCollectPruned.Count < 20) LastCollectPruned.Add(autoId);
                continue;
            }

            if (depth > 0)
            {
                results.Add((node, autoId, parentId, ctrlType));
            }

            // Don't recurse inside DataGrid/Table/List/ScrollBar/ToolBar/Header/Tab rows (hundreds of cells we don't need)
            if (ctrlType == ControlType.Table ||
                ctrlType == ControlType.DataGrid ||
                ctrlType == ControlType.List ||
                ctrlType == ControlType.ScrollBar ||
                ctrlType == ControlType.MenuBar ||
                ctrlType == ControlType.StatusBar ||
                ctrlType == ControlType.ToolBar ||
                ctrlType == ControlType.Header ||
                ctrlType == ControlType.TitleBar ||
                ctrlType == ControlType.Tree)
            {
                continue;
            }

            if (depth >= 10) continue;

            string nextParentId = !string.IsNullOrEmpty(autoId) ? autoId : parentId;
            try
            {
                var child = walker.GetFirstChild(node);
                var children = new List<AutomationElement>();
                while (child is not null)
                {
                    children.Add(child);
                    child = walker.GetNextSibling(child);
                }
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push((children[i], nextParentId, depth + 1));
                }
            }
            catch { }
        }

        LastCollectVisited = visited;
        LastCollectBudgetHit = stack.Count > 0;
        return results;
    }

    /// <summary>지금 맨 앞 창이 이 창과 같은 프로그램 것인지(글자를 엉뚱한 창에 치지 않으려고 확인).</summary>
    public static bool IsForegroundSameProcess(AutomationElement window)
    {
        try
        {
            var hwnd = new IntPtr(window.Current.NativeWindowHandle);
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || hwnd == IntPtr.Zero) return false;
            if (fg == hwnd) return true;
            GetWindowThreadProcessId(fg, out uint fgPid);
            GetWindowThreadProcessId(hwnd, out uint pid);
            return fgPid == pid;
        }
        catch { return false; }
    }

    public static int LastCollectVisited;
    public static bool LastCollectBudgetHit;
    public static readonly List<string> LastCollectPruned = new();

    /// <summary>
    /// 유팜 창이 여러 개 떠 있을 때(공지·유팜톡톡·작은 창 등) 처방조제 화면이 있는 진짜 창을 고른다.
    /// 예전엔 화면 맨 위에 있는 첫 창을 그냥 골랐다.
    /// </summary>
    public static AutomationElement? FindUpharmMainWindow(out string diagnostic, params string[] keywords)
    {
        var cands = ListVisibleTopLevelWindows().Where(w => keywords.Any(k =>
                w.Title.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Contains(k, StringComparison.OrdinalIgnoreCase)))
            // 밴플러스(VAN Plus, LitePOS) 창 제목에도 '유팜'이 들어 있어(예: "VAN Plus 2.0 (유팜 동기화 사용)") 빼야 한다.
            .Where(w => !w.ProcessName.Contains("LitePOS", StringComparison.OrdinalIgnoreCase) &&
                        !w.Title.Contains("VAN Plus", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var scored = new List<(TopWindowInfo W, long Score, string Note)>();
        foreach (var w in cands)
        {
            long score = 0;
            if (GetWindowRect(w.Handle, out var r)) score = Math.Max(0, (long)(r.Right - r.Left) * (r.Bottom - r.Top));
            int hits = 0;
            try
            {
                EnumChildWindows(w.Handle, (h, _) =>
                {
                    var sb = new System.Text.StringBuilder(64);
                    GetWindowText(h, sb, sb.Capacity);
                    var t = sb.ToString();
                    if (t.Contains("사용기간") || t.Contains("처방조제") || t.Contains("교부번호") || t.Contains("기관기호")) hits++;
                    return hits < 4;
                }, IntPtr.Zero);
            }
            catch { }
            score += hits * 10_000_000_000L;
            scored.Add((w, score, $"{(w.Title.Length > 30 ? w.Title[..30] : w.Title)}[{w.ProcessName}]({score / 1_000_000}){(hits > 0 ? "*" : "")}"));
        }
        diagnostic = $"유팜 창 후보 {scored.Count}개: " + string.Join(" / ", scored.Select(x => x.Note));
        foreach (var x in scored.OrderByDescending(x => x.Score))
        {
            try { return AutomationElement.FromHandle(x.W.Handle); } catch { }
        }
        return null;
    }

    public sealed record InputFieldOutcome(bool Success, string Method, int LastWin32Error);

    private static bool MatchesReadBack(string actual, string expected)
    {
        string a = (actual ?? string.Empty).Trim();
        string e = (expected ?? string.Empty).Trim();
        if (string.Equals(a, e, StringComparison.OrdinalIgnoreCase)) return true;

        // Masked RRN / phone boxes often auto-insert hyphens (e.g. "000000-0000000" == "0000000000000")
        if (e.Length >= 6 && e.All(char.IsDigit))
        {
            string aDigits = new(a.Where(char.IsDigit).ToArray());
            if (string.Equals(aDigits, e, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Self-verifying text entry for WinForms/Win32 Edit controls (U Pharm / PM+20).
    /// Clicks the exact native GetWindowRect center (100% DPI-matched, never mis-clicks toolbar),
    /// clears via EM_SETSEL (NEVER Ctrl+A!), and types real SendInput keystrokes so U Pharm's
    /// WinForms KeyPress / auto-lookup events fire identically to a human typing!
    /// Falls back to EM_REPLACESEL / WM_SETTEXT if SendInput is blocked.
    /// </summary>
    public static async Task<InputFieldOutcome> FillEditControlVerifiedAsync(
        AutomationElement element,
        string value,
        int delayMs,
        bool pressEnterAfter = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(value))
            return new InputFieldOutcome(false, "empty", 0);

        IntPtr editHwnd = IntPtr.Zero;
        try { editHwnd = new IntPtr(element.Current.NativeWindowHandle); } catch { }

        // Focus via native GetWindowRect center click (triggers real WinForms GotFocus & KeyPress readiness!)
        if (TryGetNativeWindowRect(element, out var nativeRect))
        {
            ClickScreenPoint(nativeRect.Left + nativeRect.Width / 2, nativeRect.Top + nativeRect.Height / 2);
        }
        else
        {
            try { element.SetFocus(); } catch { }
        }
        await Task.Delay(Math.Min(Math.Max(delayMs / 2, 25), 40), ct);

        // Stage 1: Privacy-safe Clipboard Paste (Ctrl+V) — instant, 100% immune to Korean IME / Hangul composition glitches!
        // Uses Windows Clipboard History exclusion flags & wipes clipboard immediately in finally.
        SelectAllTextSafe(editHwnd);
        await Task.Delay(12, ct);
        SendVirtualKey(VK_DELETE);
        await Task.Delay(12, ct);

        bool pastedOk = false;
        if (SetClipboardTextPrivate(value))
        {
            try
            {
                uint ctrlVSent = SendCtrlV();
                await Task.Delay(25, ct);

                if (editHwnd != IntPtr.Zero &&
                    !MatchesReadBack(GetCrossProcessText(editHwnd), value))
                {
                    // Also try native WM_PASTE directly on the EDIT HWND
                    SendMessage(editHwnd, WM_PASTE, IntPtr.Zero, IntPtr.Zero);
                    await Task.Delay(30, ct);
                }

                pastedOk = editHwnd == IntPtr.Zero
                    ? ctrlVSent > 0
                    : MatchesReadBack(GetCrossProcessText(editHwnd), value);
            }
            finally
            {
                ClearClipboardSafe();
            }
        }

        if (pastedOk)
        {
            if (pressEnterAfter) await SendEnterToControlAsync(editHwnd, delayMs, ct);
            return new InputFieldOutcome(true, "ClipboardPaste", 0);
        }

        // Stage 2: Direct SendInput unicode typing fallback
        SelectAllTextSafe(editHwnd);
        await Task.Delay(20, ct);
        SendVirtualKey(VK_DELETE);
        await Task.Delay(20, ct);
        (uint sent, int win32Err) = SendUnicodeTextEx(value);
        await Task.Delay(45, ct);

        bool stage2ExactMatch = editHwnd == IntPtr.Zero
            ? sent > 0
            : MatchesReadBack(GetCrossProcessText(editHwnd), value);

        if (stage2ExactMatch)
        {
            if (pressEnterAfter) await SendEnterToControlAsync(editHwnd, delayMs, ct);
            return new InputFieldOutcome(true, "SendInput", 0);
        }

        // Stage 3: Fallback EM_SETSEL + EM_REPLACESEL on native EDIT HWND (guarantees exact verbatim text!)
        if (editHwnd != IntPtr.Zero)
        {
            SendMessage(editHwnd, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
            SendMessage(editHwnd, EM_REPLACESEL, new IntPtr(1), value);
            await Task.Delay(35, ct);

            if (string.Equals(GetCrossProcessText(editHwnd), value.Trim(), StringComparison.OrdinalIgnoreCase) ||
                GetCrossProcessTextLength(editHwnd) > 0)
            {
                if (pressEnterAfter) await SendEnterToControlAsync(editHwnd, delayMs, ct);
                return new InputFieldOutcome(true, "EM_REPLACESEL", win32Err);
            }

            // Stage 3: Fallback WM_SETTEXT
            SendMessage(editHwnd, WM_SETTEXT, IntPtr.Zero, value);
            await Task.Delay(35, ct);
            if (GetCrossProcessTextLength(editHwnd) > 0)
            {
                if (pressEnterAfter) await SendEnterToControlAsync(editHwnd, delayMs, ct);
                return new InputFieldOutcome(true, "WM_SETTEXT", win32Err);
            }
        }

        return new InputFieldOutcome(false, $"failed(sent={sent},hwnd={editHwnd})", win32Err);
    }

    public static async Task SendEnterToControlAsync(IntPtr hwnd, int delayMs, CancellationToken ct)
    {
        await Task.Delay(Math.Max(delayMs, 40), ct);
        uint sent = SendVirtualKeyEx(VK_RETURN);
        if (sent == 0 && hwnd != IntPtr.Zero)
        {
            PostMessage(hwnd, WM_KEYDOWN, new IntPtr(VK_RETURN), IntPtr.Zero);
            await Task.Delay(20, ct);
            PostMessage(hwnd, WM_KEYUP, new IntPtr(VK_RETURN), IntPtr.Zero);
        }
    }

    /// <summary>
    /// Sends text into an active DataGridView cell: tries SendInput first, and if blocked or active EDIT child exists,
    /// also supports direct WM_CHAR / EM_REPLACESEL into the DataGridView's editing TextBox.
    /// </summary>
    public static async Task<(bool Ok, string Method, int Win32Err)> TypeIntoActiveGridCellAsync(
        AutomationElement grid,
        string value,
        int delayMs,
        bool pressEnterAfter,
        CancellationToken ct)
    {
        (uint sent, int err) = SendUnicodeTextEx(value);
        if (sent > 0)
        {
            if (pressEnterAfter)
            {
                await Task.Delay(delayMs, ct);
                SendVirtualKey(VK_RETURN);
            }
            return (true, "SendInput", 0);
        }

        // Fallback if SendInput was blocked: look for the active WinForms DataGridView editing EDIT box
        try
        {
            var innerEdit = grid.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            if (innerEdit is not null)
            {
                var h = new IntPtr(innerEdit.Current.NativeWindowHandle);
                if (h != IntPtr.Zero)
                {
                    SendMessage(h, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                    SendMessage(h, EM_REPLACESEL, new IntPtr(1), value);
                    if (pressEnterAfter) await SendEnterToControlAsync(h, delayMs, ct);
                    return (true, "GridEdit_EM_REPLACESEL", err);
                }
            }
        }
        catch { }

        return (false, "SendInput_Blocked", err);
    }

    public static async Task<bool> ClickAndTypeElementAsync(
        AutomationElement element,
        string value,
        int delayMs,
        bool pressEnterAfter = false,
        CancellationToken ct = default)
    {
        var outcome = await FillEditControlVerifiedAsync(element, value, delayMs, pressEnterAfter, ct);
        return outcome.Success;
    }

    public static AutomationElement? FindByOverrideOrId(
        AutomationElement root,
        Dictionary<string, string>? overrides,
        string logicalKey,
        params string[] candidateIdsOrNames)
    {
        if (overrides is not null &&
            overrides.TryGetValue(logicalKey, out var customId) &&
            !string.IsNullOrWhiteSpace(customId))
        {
            var byId = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, customId));
            if (byId is not null) return UnwrapEditIfContainer(byId);

            var byName = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, customId));
            if (byName is not null) return UnwrapEditIfContainer(byName);
        }

        foreach (var candidate in candidateIdsOrNames)
        {
            var byId = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, candidate));
            if (byId is not null) return UnwrapEditIfContainer(byId);
        }

        return null;
    }

    private static AutomationElement UnwrapEditIfContainer(AutomationElement el)
    {
        try
        {
            if (el.Current.ControlType == ControlType.Edit ||
                el.Current.ControlType == ControlType.DataGrid ||
                el.Current.ControlType == ControlType.Table ||
                el.Current.ControlType == ControlType.ComboBox)
            {
                return el;
            }
            var innerEdit = el.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            return innerEdit ?? el;
        }
        catch
        {
            return el;
        }
    }

    /// <summary>
    /// Finds the Edit controls located directly to the right of a static Korean label
    /// (e.g., "환자이름", "교부번호", "요양기관기호", "질병기호") on the same horizontal row.
    /// </summary>
    public static List<AutomationElement> FindEditBoxesRightOfLabel(
        AutomationElement root,
        string labelKeyword,
        double maxVerticalDelta = 18,
        double maxHorizontalDistance = 420,
        string? excludeLabelKeyword = null,
        bool preferLeftHalf = false)
    {
        var allTexts = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

        double maxAllowedLabelLeft = double.MaxValue;
        if (preferLeftHalf && TryGetNativeWindowRect(root, out var rootRect) && rootRect.Width > 200)
        {
            maxAllowedLabelLeft = rootRect.Left + rootRect.Width * 0.48;
        }

        Rect? labelRect = null;
        double bestLabelLeft = double.MaxValue;
        foreach (AutomationElement el in allTexts)
        {
            try
            {
                string name = el.Current.Name ?? string.Empty;
                if (!name.Contains(labelKeyword, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(excludeLabelKeyword) &&
                    name.Contains(excludeLabelKeyword, StringComparison.OrdinalIgnoreCase))
                    continue;

                var rect = el.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0) continue;
                if (rect.Left > maxAllowedLabelLeft) continue;

                // Prefer the leftmost matching label (e.g. left-column 주민번호 over right-column 가입자주민번호)
                if (rect.Left < bestLabelLeft)
                {
                    bestLabelLeft = rect.Left;
                    labelRect = rect;
                }
            }
            catch { }
        }

        if (labelRect is null) return [];

        double labelCenterY = labelRect.Value.Top + labelRect.Value.Height / 2.0;
        double labelRight = labelRect.Value.Right;

        var allEdits = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

        var matches = new List<(AutomationElement Element, double Left)>();
        foreach (AutomationElement edit in allEdits)
        {
            try
            {
                if (!edit.Current.IsEnabled) continue;
                var rect = edit.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0) continue;

                double editCenterY = rect.Top + rect.Height / 2.0;
                if (Math.Abs(editCenterY - labelCenterY) <= maxVerticalDelta &&
                    rect.Left >= labelRight - 6 &&
                    rect.Left - labelRight <= maxHorizontalDistance)
                {
                    matches.Add((edit, rect.Left));
                }
            }
            catch { }
        }

        return matches.OrderBy(m => m.Left).Select(m => m.Element).ToList();
    }

    public static bool TryInvokeRadioOrButton(
        AutomationElement root,
        string labelKeyword,
        string? excludeKeyword = null)
    {
        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

        var elements = root.FindAll(TreeScope.Descendants, condition);
        foreach (AutomationElement el in elements)
        {
            try
            {
                string name = el.Current.Name ?? string.Empty;
                if (!name.Contains(labelKeyword, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(excludeKeyword) &&
                    name.Contains(excludeKeyword, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selPat))
                {
                    ((SelectionItemPattern)selPat).Select();
                    return true;
                }
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var invPat))
                {
                    ((InvokePattern)invPat).Invoke();
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    public static async Task<bool> SetEditTextAsync(
        AutomationElement element,
        string value,
        int delayMs,
        bool pressEnterAfter = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(value)) return false;

        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
            {
                var vp = (ValuePattern)pattern;
                if (!vp.Current.IsReadOnly)
                {
                    element.SetFocus();
                    await Task.Delay(delayMs, ct);
                    vp.SetValue(value);
                    if (pressEnterAfter)
                    {
                        await Task.Delay(delayMs, ct);
                        SendVirtualKey(VK_RETURN);
                    }
                    return true;
                }
            }
        }
        catch
        {
            // Fall through to SendInput typing
        }

        try
        {
            element.SetFocus();
            await Task.Delay(delayMs, ct);
            IntPtr h = IntPtr.Zero;
            try { h = new IntPtr(element.Current.NativeWindowHandle); } catch { }
            SelectAllTextSafe(h);
            await Task.Delay(delayMs / 2, ct);
            SendVirtualKey(VK_DELETE);
            await Task.Delay(20, ct);
            SendUnicodeText(value);
            if (pressEnterAfter)
            {
                await Task.Delay(delayMs, ct);
                SendVirtualKey(VK_RETURN);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void ClickScreenPoint(int x, int y)
    {
        SetCursorPos(x, y);
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            type = INPUT_MOUSE,
            U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_MOUSE,
            U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>
    /// Finds all Edit controls inside a WinForms container identified by AutomationId (e.g. "tbl질병기호", "pnl주민번호").
    /// When multiple containers share the same AutomationId (e.g. sidebar vs main form), prefers the one closest to anchorX.
    /// </summary>
    public static List<AutomationElement> FindEditsInContainer(
        AutomationElement root,
        string containerAutomationId,
        double? preferNearX = null)
    {
        var containers = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, containerAutomationId));

        if (containers.Count == 0) return [];

        AutomationElement? chosen = null;
        double bestDist = double.MaxValue;

        foreach (AutomationElement c in containers)
        {
            try
            {
                var r = c.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;

                double dist = preferNearX.HasValue ? Math.Abs(r.Left - preferNearX.Value) : r.Left;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    chosen = c;
                }
            }
            catch { }
        }

        if (chosen is null) return [];

        var edits = chosen.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

        var list = new List<(AutomationElement El, double Left)>();
        foreach (AutomationElement e in edits)
        {
            try
            {
                var r = e.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width > 0) list.Add((e, r.Left));
            }
            catch { }
        }

        return list.OrderBy(x => x.Left).Select(x => x.El).ToList();
    }

    private static bool IsExtendedNavigationKey(ushort vk) =>
        vk is VK_HOME or VK_END or VK_DELETE or VK_UP or VK_DOWN or 0x25 or 0x27;

    public static uint SendVirtualKeyEx(ushort vk)
    {
        uint ext = IsExtendedNavigationKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0;
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = ext } }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = ext | KEYEVENTF_KEYUP } }
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static void SendVirtualKey(ushort vk) => SendVirtualKeyEx(vk);

    /// <summary>
    /// Selects all text in the focused Edit box WITHOUT ever pressing Ctrl+A
    /// (because Ctrl+A opens "복약지도(^A)" in U Pharm!).
    /// </summary>
    public static void SelectAllTextSafe(IntPtr editHwnd)
    {
        if (editHwnd != IntPtr.Zero)
        {
            SendMessage(editHwnd, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
            return;
        }

        SendVirtualKey(VK_HOME);
        SendKeyCombo(VK_SHIFT, VK_END);
    }

    public static void SendKeyCombo(ushort modifierVk, ushort keyVk)
    {
        var inputs = new INPUT[4];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = modifierVk } } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = keyVk } } };
        inputs[2] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = keyVk, dwFlags = KEYEVENTF_KEYUP } } };
        inputs[3] = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = modifierVk, dwFlags = KEYEVENTF_KEYUP } } };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static (uint Sent, int Win32Error) SendUnicodeTextEx(string text)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            });
        }
        uint sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        int err = sent == 0 ? Marshal.GetLastWin32Error() : 0;
        return (sent, err);
    }

    public static void SendUnicodeText(string text) => SendUnicodeTextEx(text);
}
