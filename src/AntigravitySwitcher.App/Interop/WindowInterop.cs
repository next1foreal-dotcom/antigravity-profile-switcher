using System.Runtime.InteropServices;
using AntigravitySwitcher.Core.Services;

namespace AntigravitySwitcher.App.Interop;

/// <summary>Win32 pieces for maximizing a borderless window onto the monitor work area.</summary>
internal static class WindowInterop
{
    public const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    /// <summary>Physical-pixel bounds of the monitor nearest to <paramref name="hwnd"/> and of its work area.</summary>
    public static bool TryGetMonitorAreas(IntPtr hwnd, out PixelRect monitor, out PixelRect work)
    {
        monitor = default;
        work = default;
        var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero)
            return false;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMon, ref info))
            return false;

        monitor = new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
        work = new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        return true;
    }

    /// <summary>Writes the maximized position/size into the MINMAXINFO at <paramref name="lParam"/>; track sizes are untouched.</summary>
    public static void WriteMaxPlacement(IntPtr lParam, MaxPlacement placement)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.ptMaxPosition.X = placement.X;
        mmi.ptMaxPosition.Y = placement.Y;
        mmi.ptMaxSize.X = placement.Width;
        mmi.ptMaxSize.Y = placement.Height;
        Marshal.StructureToPtr(mmi, lParam, false);
    }
}
