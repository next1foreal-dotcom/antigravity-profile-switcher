using System.Reflection;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class VersionWiringTests
{
    // Directory.Build.props applies to every project (App included), so the
    // referenced Core assembly proves the shared Version property is wired;
    // the WPF App assembly can't be referenced from this net8.0 test project.
    [Fact]
    public void Assembly_InformationalVersion_IsNotTheDefault100()
    {
        var core = typeof(AntigravitySwitcher.Core.Services.SwitcherEngine).Assembly;
        var info = core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var version = info.Split('+')[0];

        Assert.False(string.IsNullOrEmpty(version));
        Assert.False(version.StartsWith("1.0.0"), $"informational version was '{info}'");
        Assert.NotEqual(new Version(1, 0, 0, 0), core.GetName().Version);
    }
}
