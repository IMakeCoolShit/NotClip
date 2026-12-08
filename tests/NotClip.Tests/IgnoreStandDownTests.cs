using System.Runtime.Versioning;
using NotClip.Core;
using NotClip.Platform;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins that NotClip's input hooks are out whenever an ignored app (a game) is in front, and back once it isn't.</summary>
[SupportedOSPlatform("windows")]
public sealed class IgnoreStandDownTests
{
    [WindowsFact]
    public void StartingWithAnIgnoredAppInFront_InstallsNothing()
    {
        var installs = 0;
        using var standDown = new IgnoreStandDown(() => ++installs > 0, () => { }, "test", () => true);
        Assert.Equal(0, installs);
    }

    [WindowsFact]
    public void IgnoredAppComesToFront_RemovesTheHooks_AndPutsThemBackAfter()
    {
        var ignored = false;
        var installed = false;
        using var standDown = new IgnoreStandDown(() => installed = true, () => installed = false, "test", () => ignored);
        Assert.True(installed);

        ignored = true;
        standDown.Update();
        Assert.False(installed);

        ignored = false;
        standDown.Update();
        Assert.True(installed);
    }

    [WindowsFact]
    public void Dispose_RemovesTheHooks()
    {
        var installed = false;
        var standDown = new IgnoreStandDown(() => installed = true, () => installed = false, "test", () => false);
        standDown.Dispose();
        Assert.False(installed);
    }

    [WindowsFact]
    public void AProgramWindowsHasNotRecordedAsAGame_IsNotOne()
    {
        Assert.False(WindowsGameCheck.IsGame(@"C:\Windows\System32\notepad.exe"));
    }
}

/// <summary>Pins who the ignore list leaves alone: games by themselves, apps added, nothing taken off.</summary>
public sealed class IgnoreListTests
{
    private const string GAME = @"C:\Games\Game.exe";
    private const string APP = @"C:\Apps\App.exe";

    [Fact]
    public void Decides_GamesAddedAndTakenOff()
    {
        try
        {
            IgnoreList.Configure(new AppSettings());
            Assert.True(IgnoreList.IsIgnored(GAME, isGame: true));
            Assert.False(IgnoreList.IsIgnored(APP, isGame: false));

            var version = IgnoreList.Version;
            IgnoreList.Configure(new AppSettings { IgnoredApps = [APP], AllowedGames = [GAME] });
            Assert.True(IgnoreList.Version > version);
            Assert.False(IgnoreList.IsIgnored(GAME, isGame: true));
            Assert.True(IgnoreList.IsIgnored(APP.ToUpperInvariant(), isGame: false));
        }
        finally
        {
            IgnoreList.Configure(new AppSettings());
        }
    }
}
