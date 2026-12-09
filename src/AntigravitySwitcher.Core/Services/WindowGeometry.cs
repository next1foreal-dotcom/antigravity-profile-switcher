namespace AntigravitySwitcher.Core.Services;

/// <summary>A rectangle in physical pixels (Win32 RECT layout: right/bottom are exclusive).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>Where a maximized window goes, expressed as WM_GETMINMAXINFO wants it.</summary>
public readonly record struct MaxPlacement(int X, int Y, int Width, int Height);

public static class WindowGeometry
{
    /// <summary>
    /// Maximized bounds for a borderless (WindowStyle=None) window: exactly the monitor's work area,
    /// so the taskbar stays visible and nothing overhangs the screen edge. The position is relative to
    /// the monitor's top-left corner, as MINMAXINFO.ptMaxPosition requires.
    /// </summary>
    public static MaxPlacement MaximizedPlacement(PixelRect monitor, PixelRect work) =>
        new(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height);
}
