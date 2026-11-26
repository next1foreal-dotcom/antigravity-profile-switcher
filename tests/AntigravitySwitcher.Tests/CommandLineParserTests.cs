using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class CommandLineParserTests
{
    [Theory]
    [InlineData("\"C:\\Users\\tpay3\\AppData\\Local\\Programs\\antigravity\\Antigravity.exe\" ", false)]
    [InlineData("\"C:\\App\\Antigravity.exe\" --user-data-dir=\"C:\\AntigravityProfiles\\Acc2\\UserData\"", false)]
    [InlineData("\"C:\\App\\Antigravity.exe\" --type=renderer --user-data-dir=\"C:\\Acc2\"", true)]
    [InlineData("\"C:\\App\\Antigravity.exe\" --type=gpu-process", true)]
    [InlineData("\"C:\\App\\Antigravity.exe\" --import=file:///C:/Users/tpay3/.gemini/antigravity/lib/node_modules/sidecar_sdk/register_loader.js dist/server.cjs", true)]
    [InlineData("\"C:\\App\\Antigravity.exe\" sidecars/biomolecular_structure_viewer/dist/mcp_entry.cjs", true)]
    public void IsChildProcess_DistinguishesMainFromElectronSubprocesses(string cmdLine, bool expected)
    {
        Assert.Equal(expected, CommandLineParser.IsChildProcess(cmdLine));
    }

    [Theory]
    [InlineData("\"C:\\App\\Antigravity.exe\" ", null)]
    [InlineData("\"C:\\App\\Antigravity.exe\" --user-data-dir=\"C:\\AntigravityProfiles\\Acc2\\UserData\"", "C:\\AntigravityProfiles\\Acc2\\UserData")]
    [InlineData("\"C:\\App\\Antigravity.exe\" --user-data-dir=\"C:\\AntigravityProfiles\\Acc2\\UserData\\\\\"", "C:\\AntigravityProfiles\\Acc2\\UserData")]
    [InlineData("\"C:\\App\\Antigravity.exe\" --user-data-dir=C:\\Profiles\\Work\\UserData --new-window", "C:\\Profiles\\Work\\UserData")]
    public void ExtractUserDataDir_ParsesQuotedAndUnquotedPaths(string cmdLine, string? expected)
    {
        Assert.Equal(expected, CommandLineParser.ExtractUserDataDir(cmdLine));
    }

    [Fact]
    public void MatchProfileId_MapsDefaultAndIsolatedProfilesCaseInsensitively()
    {
        var profiles = new List<AccountProfile>
        {
            AccountProfile.CreateDefault(),
            AccountProfile.CreateIsolated("acc2", "Acc2", "Secondary", "#38BDF8", @"C:\AntigravityProfiles\Acc2"),
            AccountProfile.CreateIsolated("work", "Work", "Office", "#10B981", @"C:\AntigravityProfiles\Work"),
        };

        Assert.Equal("default", CommandLineParser.MatchProfileId(
            "\"C:\\Users\\tpay3\\AppData\\Local\\Programs\\antigravity\\Antigravity.exe\" ", profiles));

        Assert.Equal("acc2", CommandLineParser.MatchProfileId(
            "\"C:\\App\\Antigravity.exe\"  --user-data-dir=\"c:\\antigravityprofiles\\acc2\\userdata\\\"", profiles));

        Assert.Equal("work", CommandLineParser.MatchProfileId(
            "\"C:\\App\\Antigravity.exe\" --user-data-dir=\"C:\\AntigravityProfiles\\Work\\UserData\"", profiles));
    }

    [Fact]
    public void LaunchSpecBuilder_AddsRemoteDebuggingFlag_WhenSkinEnabled()
    {
        var defaultProfile = AccountProfile.CreateDefault();
        var isolatedProfile = AccountProfile.CreateIsolated("work", "Work", "", "#38BDF8", @"C:\Profiles\Work");

        var vanillaDefault = LaunchSpecBuilder.Build(defaultProfile, @"C:\App\Antigravity.exe", enableRemoteDebugging: false);
        Assert.Equal(string.Empty, vanillaDefault.Arguments);

        var skinDefault = LaunchSpecBuilder.Build(defaultProfile, @"C:\App\Antigravity.exe", enableRemoteDebugging: true);
        Assert.Equal("--remote-debugging-port=0", skinDefault.Arguments);

        var skinIsolated = LaunchSpecBuilder.Build(isolatedProfile, @"C:\App\Antigravity.exe", enableRemoteDebugging: true);
        Assert.Equal("--user-data-dir=\"C:\\Profiles\\Work\\UserData\" --remote-debugging-port=0", skinIsolated.Arguments);
    }
}
