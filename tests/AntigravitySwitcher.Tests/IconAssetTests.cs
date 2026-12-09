using Xunit;

namespace AntigravitySwitcher.Tests;

public class IconAssetTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string Assets = Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "Assets");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AntigravitySwitcher.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void AppIco_CarriesEveryShellSize_PngOnlyAt256()
    {
        var bytes = File.ReadAllBytes(Path.Combine(Assets, "app.ico"));
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2));
        int count = BitConverter.ToUInt16(bytes, 4);

        var sizes = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int e = 6 + 16 * i;
            int w = bytes[e] == 0 ? 256 : bytes[e];
            int offset = BitConverter.ToInt32(bytes, e + 12);
            bool png = bytes[offset] == 0x89 && bytes[offset + 1] == (byte)'P' && bytes[offset + 2] == (byte)'N' && bytes[offset + 3] == (byte)'G';
            // 256 is PNG-compressed; small frames stay 32-bit BMP so every icon loader (tray, Alt+Tab) can read them.
            Assert.Equal(w >= 256, png);
            if (!png) Assert.Equal(32, BitConverter.ToUInt16(bytes, offset + 14));
            sizes.Add(w);
        }
        Assert.Equal(new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 }, sizes.OrderBy(x => x));
    }

    [Fact]
    public void LogoPng_Is512Square()
    {
        var b = File.ReadAllBytes(Path.Combine(Assets, "logo.png"));
        int w = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
        int h = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
        Assert.Equal((512, 512), (w, h));
    }

    [Fact]
    public void TrayAsksForTheSmallIconFrame_InsteadOfDownscalingTheLargeOne()
    {
        var tray = File.ReadAllText(Path.Combine(RepoRoot, "src", "AntigravitySwitcher.App", "Services", "TrayIconService.cs"));
        Assert.Contains("SystemInformation.SmallIconSize", tray);
    }

    [Fact]
    public void IconSourcesLiveInTheRepo()
    {
        foreach (var f in new[] { "generate.py", "icon.svg", "icon-mid.svg", "icon-small.svg" })
            Assert.True(File.Exists(Path.Combine(RepoRoot, "assets-src", "icon", f)), f);
    }
}
