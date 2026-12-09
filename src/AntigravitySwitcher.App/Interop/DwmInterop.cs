using System.Runtime.InteropServices;

namespace AntigravitySwitcher.App.Interop;

internal static class DwmInterop
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Windows 11 Desktop Acrylic

    public const uint WM_CLOSE = 0x0010;
    public const uint WM_NCLBUTTONDOWN = 0x00A1;
    public static readonly IntPtr HTCAPTION = new(2);
    public const int SW_RESTORE = 9;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static void BeginNativeWindowDrag(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
    }

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(
        IntPtr hObj,
        int nIndex,
        [Out] char[] pvInfo,
        uint nLength,
        out uint lpnLengthNeeded);

    public static string GetCurrentDesktopSafeName()
    {
        try
        {
            const int UOI_NAME = 2;
            var hDesk = GetThreadDesktop(GetCurrentThreadId());
            if (hDesk != IntPtr.Zero)
            {
                var buf = new char[256];
                if (GetUserObjectInformationW(hDesk, UOI_NAME, buf, (uint)(buf.Length * sizeof(char)), out _))
                {
                    var raw = new string(buf).TrimEnd('\0');
                    var sanitized = new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                    if (!string.IsNullOrWhiteSpace(sanitized))
                        return sanitized;
                }
            }
        }
        catch
        {
        }
        return "Default";
    }

    public static void ApplyWindows11DarkRoundedFrame(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            int darkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            int roundPreference = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPreference, sizeof(int));

            int backdropType = DWMSBT_TRANSIENTWINDOW;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, sizeof(int));

            // Neutral graphite hairline border (#2A2D34 -> R=0x2A, G=0x2D, B=0x34 -> 0x00342D2A)
            int borderColorRef = 0x00342D2A;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
        }
        catch
        {
            // Older Windows builds silently ignore unsupported DWM attributes
        }
    }

    /// <summary>
    /// Matches the native frame (dark-mode flag + 1px DWM border) to the page theme.
    /// Border colours are the joyboi fill-hover step of each look: blackboard #262626, whiteboard #ECEBE7.
    /// </summary>
    public static void ApplyFrameTheme(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            int darkMode = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            // COLORREF is 0x00BBGGRR.
            int borderColorRef = dark ? 0x00262626 : 0x00E7EBEC;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
        }
        catch
        {
        }
    }

    public static List<IntPtr> FindTopLevelWindowsForProcess(int processId)
    {
        var handles = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;

            GetWindowThreadProcessId(hWnd, out uint winPid);
            if (winPid == (uint)processId)
            {
                handles.Add(hWnd);
            }
            return true;
        }, IntPtr.Zero);
        return handles;
    }
}
