using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class WindowGeometryTests
{
    [Fact]
    public void Maximized_FillsWorkArea_LeavingBottomTaskbarVisible()
    {
        var monitor = new PixelRect(0, 0, 1920, 1080);
        var work = new PixelRect(0, 0, 1920, 1032);

        var p = WindowGeometry.MaximizedPlacement(monitor, work);

        Assert.Equal((0, 0, 1920, 1032), (p.X, p.Y, p.Width, p.Height));
    }

    [Fact]
    public void Maximized_PositionIsRelativeToItsMonitor_OnASecondaryScreenWithLeftTaskbar()
    {
        // MINMAXINFO.ptMaxPosition is relative to the monitor's top-left, not the virtual desktop.
        var monitor = new PixelRect(1920, -200, 4480, 1240);
        var work = new PixelRect(1982, -200, 4480, 1240);

        var p = WindowGeometry.MaximizedPlacement(monitor, work);

        Assert.Equal((62, 0, 2498, 1440), (p.X, p.Y, p.Width, p.Height));
    }

    [Fact]
    public void Maximized_TopTaskbar_ShiftsTheWindowDown()
    {
        var monitor = new PixelRect(0, 0, 2560, 1440);
        var work = new PixelRect(0, 48, 2560, 1440);

        var p = WindowGeometry.MaximizedPlacement(monitor, work);

        Assert.Equal((0, 48, 2560, 1392), (p.X, p.Y, p.Width, p.Height));
    }
}
