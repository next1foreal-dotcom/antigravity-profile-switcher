using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class UiScaleTests
{
    [Theory]
    [InlineData(660, 690, 1.0)]      // design size
    [InlineData(560, 520, 1.0)]      // minimum window: never shrinks below the design scale
    [InlineData(1400, 600, 1.0)]     // wide but short: height decides
    [InlineData(1280, 800, 1.159)]   // 800/690
    [InlineData(1920, 1032, 1.496)]  // 1080p maximized (work area): 1032/690
    [InlineData(2560, 1392, 1.8)]    // 4K @150% maximized: capped
    [InlineData(5000, 5000, 1.8)]
    public void Scale_GrowsWithTheWindow_BoundByTheTighterAxis_AndCapped(double w, double h, double expected)
    {
        Assert.Equal(expected, UiScale.For(w, h), 3);
    }

    [Theory]
    [InlineData(2560, 1392, 860, 1.619)]   // 4K maximized with 6 accounts: zoom only as far as everything still fits
    [InlineData(1920, 1032, 860, 1.2)]     // 1080p maximized, 6 accounts
    [InlineData(2560, 1392, 600, 1.8)]     // short content never zooms past the design-height rule
    [InlineData(1920, 1032, 600, 1.496)]
    [InlineData(660, 690, 1200, 1.0)]      // never shrinks below 1: small windows scroll as before
    [InlineData(1920, 1032, double.NaN, 1.496)]
    [InlineData(1920, 1032, 0, 1.496)]
    public void Scale_LeavesRoomForAllRows_WhenThePageReportsTallerContent(double w, double h, double content, double expected)
    {
        Assert.Equal(expected, UiScale.For(w, h, content), 3);
    }

    [Fact]
    public void Scale_IsMonotonic_SoResizingNeverJumpsBackwards()
    {
        double last = 0;
        for (int h = 400; h <= 1600; h += 7)
        {
            var s = UiScale.For(3000, h);
            Assert.True(s >= last);
            last = s;
        }
    }
}
