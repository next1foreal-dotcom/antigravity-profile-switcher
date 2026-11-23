using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class SharedWorkspaceLinkerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakePrimaryHome;
    private readonly string _profilesRoot;

    public SharedWorkspaceLinkerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgLinkerTests_" + Guid.NewGuid().ToString("N"));
        _fakePrimaryHome = Path.Combine(_tempRoot, "PrimaryUser");
        _profilesRoot = Path.Combine(_tempRoot, "Profiles");

        Directory.CreateDirectory(Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversations"));
        Directory.CreateDirectory(Path.Combine(_fakePrimaryHome, ".gemini", "config", "projects"));
        Directory.CreateDirectory(Path.Combine(_fakePrimaryHome, ".gemini", "skills"));

        File.WriteAllText(
            Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversations", "primary-chat.db"),
            "primary-history");
        File.WriteAllText(
            Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversation_summaries.db"),
            "sqlite-summary-index");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            SharedWorkspaceLinker.UnlinkAllJunctionsUnder(_tempRoot);
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void EnableSharedMode_LinksChatsAndConfig_RescuesExistingChats_PreservesAuthToken()
    {
        var acc2Root = Path.Combine(_profilesRoot, "Acc2");
        Directory.CreateDirectory(Path.Combine(acc2Root, ".gemini", "antigravity", "conversations"));
        File.WriteAllText(Path.Combine(acc2Root, ".gemini", "jetski-standalone-oauth-token"), "acc2-secret-token");
        File.WriteAllText(
            Path.Combine(acc2Root, ".gemini", "antigravity", "conversations", "acc2-existing-chat.db"),
            "acc2-chat-data");

        var acc2 = AccountProfile.CreateIsolated("acc2", "Acc2", "Work", "#38BDF8", acc2Root);
        var linker = new SharedWorkspaceLinker(_fakePrimaryHome);

        linker.EnableSharedMode(acc2);

        Assert.True(linker.IsSharedModeEnabled(acc2));
        // Token of Acc2 is still isolated and untouched
        Assert.Equal("acc2-secret-token", File.ReadAllText(acc2.GetOAuthMarkerPath()));
        // Primary chat is visible inside Acc2
        Assert.True(File.Exists(Path.Combine(acc2Root, ".gemini", "antigravity", "conversations", "primary-chat.db")));
        // Pre-existing Acc2 chat was rescued into shared conversations!
        Assert.True(File.Exists(Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversations", "acc2-existing-chat.db")));

        // Creating a chat from Acc2 immediately appears in PrimaryHome!
        File.WriteAllText(
            Path.Combine(acc2Root, ".gemini", "antigravity", "conversations", "live-shared-chat.db"),
            "new-msg");
        Assert.True(File.Exists(Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversations", "live-shared-chat.db")));
    }

    [Fact]
    public void DeleteLinkedProfile_NeverDeletesPrimarySharedChats()
    {
        var acc3Root = Path.Combine(_profilesRoot, "Acc3");
        Directory.CreateDirectory(acc3Root);
        var acc3 = AccountProfile.CreateIsolated("acc3", "Acc3", "Test", "#10B981", acc3Root);

        var linker = new SharedWorkspaceLinker(_fakePrimaryHome);
        linker.EnableSharedMode(acc3);
        Assert.True(linker.IsSharedModeEnabled(acc3));

        // Unlink safely and delete Acc3 folder
        SharedWorkspaceLinker.UnlinkAllJunctionsUnder(acc3Root);
        Directory.Delete(acc3Root, recursive: true);

        Assert.False(Directory.Exists(acc3Root));
        // Primary chats MUST still be 100% intact!
        Assert.True(File.Exists(Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversations", "primary-chat.db")));
        Assert.True(File.Exists(Path.Combine(_fakePrimaryHome, ".gemini", "antigravity", "conversation_summaries.db")));
    }
}
