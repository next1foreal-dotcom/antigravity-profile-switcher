using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class PrivacyMaskTests
{
    [Theory]
    [InlineData("alex.sample@example.com", "al•••••@e•••.com")]
    [InlineData("ab@mail.example.co.uk", "a•••••@m•••.uk")]
    [InlineData("a@x.io", "•••••@x•••.io")]
    [InlineData("Work Account", "W••••")]
    [InlineData("张三的号", "张••••")]
    [InlineData("  spaced@outlook.com ", "sp•••••@o•••.com")]
    [InlineData("", "")]
    public void MaskName_HidesAllButTheFirstCharacters_WithFixedLengthDots(string raw, string expected)
    {
        Assert.Equal(expected, PrivacyMask.MaskName(raw));
    }

    [Fact]
    public void MaskName_Null_IsEmpty() => Assert.Equal("", PrivacyMask.MaskName(null));

    [Fact]
    public void MaskName_DoesNotLeakLength()
    {
        Assert.Equal(PrivacyMask.MaskName("abcdefghijklmnop@gmail.com").Length, PrivacyMask.MaskName("abc@gmail.com").Length);
    }

    [Fact]
    public void MaskText_ReplacesEveryEmailAndEveryKnownName()
    {
        var text = @"Isolated Vault (alex.sample@example.com); path C:\Vault\other.person@outlook.com\UserData is locked by Work Account";
        var masked = PrivacyMask.MaskText(text, new[] { "Work Account" });

        Assert.DoesNotContain("alex.sample", masked);
        Assert.DoesNotContain("other.person", masked);
        Assert.DoesNotContain("Work Account", masked);
        Assert.Contains("al•••••@e•••.com", masked);
        Assert.Contains("Isolated Vault (", masked);          // the rest of the sentence stays readable
        Assert.Contains("is locked by", masked);
    }

    [Fact]
    public void MaskText_LeavesTextWithoutAccountsAlone()
    {
        Assert.Equal("Access denied (0x5)", PrivacyMask.MaskText("Access denied (0x5)", new[] { "Work" , "" }));
    }

    [Fact]
    public void MaskSubtitle_KeepsBoilerplateWording_ButMasksATypedNoteWhole()
    {
        var profiles = new[] { AccountProfile.CreateIsolated("bob", "Bob", "Bob's work laptop", "#000", @"C:\V\bob") };
        Assert.Equal("B••••", PrivacyMask.MaskSubtitle("Bob's work laptop", profiles));
        // masked whole by rule, not only because the note happens to be a known literal of a listed profile
        Assert.Equal("B••••", PrivacyMask.MaskSubtitle("Bob's work laptop", Array.Empty<AccountProfile>()));
        Assert.Equal("Isolated Vault (B••••)", PrivacyMask.MaskSubtitle("Isolated Vault (Bob)", profiles));
        Assert.Equal("Default Windows Profile", PrivacyMask.MaskSubtitle("Default Windows Profile", profiles));
        Assert.Equal("", PrivacyMask.MaskSubtitle(null, profiles));
    }

    [Fact]
    public void MaskText_ForProfiles_ReplacesVaultPathsAndEmailDerivedIds()
    {
        var profiles = new[] { AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "", "#000", @"C:\Vault\alex.sample@example.com") };
        var masked = PrivacyMask.MaskText(@"Profile 'alex-sample-example-com' at C:\Vault\alex.sample@example.com\UserData is locked", profiles);
        Assert.Equal(@"Profile 'al•••••@e•••.com' at al•••••@e•••.com\UserData is locked", masked);
    }

    [Fact]
    public void KeepOriginalIfMasked_RefusesToSaveTheMaskedFormOverTheRealValue()
    {
        Assert.Equal("alex.sample@example.com", PrivacyMask.KeepOriginalIfMasked("al•••••@e•••.com", "alex.sample@example.com", "al•••••@e•••.com"));
        Assert.Equal("New name", PrivacyMask.KeepOriginalIfMasked("New name", "alex.sample@example.com", "al•••••@e•••.com"));
        Assert.Equal("", PrivacyMask.KeepOriginalIfMasked("", "", ""));
    }

    [Fact]
    public void AliasId_IsStableOpaqueAndDistinct()
    {
        var a = PrivacyMask.AliasId("alex-sample-example-com");
        Assert.Equal(a, PrivacyMask.AliasId("alex-sample-example-com"));
        Assert.StartsWith("p-", a);
        Assert.DoesNotContain("example", a);
        Assert.DoesNotContain("alex.sample", a);
        Assert.NotEqual(a, PrivacyMask.AliasId("other-gmail-com"));
    }

    [Fact]
    public void ResolveId_MapsAliasBackToTheRealId_AndPassesRealIdsThrough()
    {
        var profiles = new[]
        {
            AccountProfile.CreateDefault(),
            AccountProfile.CreateIsolated("alex-sample-example-com", "alex.sample@example.com", "", "#000", @"C:\V\d"),
        };
        Assert.Equal("alex-sample-example-com", PrivacyMask.ResolveId(PrivacyMask.AliasId("alex-sample-example-com"), profiles));
        Assert.Equal("default", PrivacyMask.ResolveId(PrivacyMask.AliasId("default"), profiles));
        Assert.Equal("alex-sample-example-com", PrivacyMask.ResolveId("alex-sample-example-com", profiles));
        Assert.Equal("unknown", PrivacyMask.ResolveId("unknown", profiles));
        Assert.Null(PrivacyMask.ResolveId(null, profiles));
    }

    // Reference values from the page's FNV-1a in ui.html (avatarSlots), computed with node.
    [Theory]
    [InlineData("default", 2470140894u)]
    [InlineData("du-gmail-com", 4243603789u)]
    [InlineData("账号a", 1379521489u)]
    [InlineData("a😀b", 1315131858u)]
    public void AvatarSeed_MatchesThePageHash_SoColoursSurviveAliasing(string id, uint expected)
    {
        Assert.Equal(expected, PrivacyMask.AvatarSeed(id));
    }

    [Fact]
    public void TrayLabel_MasksTheNameOnlyInPrivacyMode()
    {
        var s = HostStrings.English;
        Assert.Equal("● alex.sample@example.com  (Running)", PrivacyMask.TrayLabel("alex.sample@example.com", true, s, privacy: false));
        Assert.Equal("● al•••••@e•••.com  (Running)", PrivacyMask.TrayLabel("alex.sample@example.com", true, s, privacy: true));
        Assert.Equal("○ W••••", PrivacyMask.TrayLabel("Work Account", false, s, privacy: true));
    }
}
