using CS2Sync.Core.Scanning;

namespace CS2Sync.Core.Tests;

public class GlobAndScopeTests
{
    [Theory]
    [InlineData("Saves/**", "Saves/7656/City.cok", true)]
    [InlineData("Saves/**", "saves/7656/City.cok", true)]
    [InlineData("Saves/**", "SavesX/a", false)]
    [InlineData("*.coc", "Settings.coc", true)]
    [InlineData("*.coc", "Mods/x/Settings.coc", false)]
    [InlineData("**/*.log", "Player.log", true)]
    [InlineData("**/*.log", "Mods/a/b.log", true)]
    [InlineData(".cache/Mods/mods_subscribed/**", ".cache/Mods/mods_subscribed/75863_2/a.dll", true)]
    [InlineData("Mods/a?c/*", "Mods/abc/x", true)]
    [InlineData("Mods/a?c/*", "Mods/abc/x/y", false)]
    public void GlobMatches(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new Glob(pattern).IsMatch(path));

    [Fact]
    public void DefaultScopesCoverSavesAndModsButNotLogsOrCache()
    {
        var f = ScopeFilter.Create(Scopes.DefaultEnabledIds);
        Assert.True(f.Matches("Saves/76561198000000000/My City.cok"));
        Assert.True(f.Matches("Saves/76561198000000000/My City.cok.cid"));
        Assert.True(f.Matches(".cache/Mods/mods_subscribed/75863_2/Mod.dll"));
        Assert.True(f.Matches(".cache/Mods/playsets_metadata/abc"));
        Assert.True(f.Matches("Mods/.Disabled/Mod.dll"));
        Assert.True(f.Matches("ModsSettings/Foo/settings.coc"));
        Assert.False(f.Matches("Player.log"));
        Assert.False(f.Matches("Mods/Foo/debug.log"));
        Assert.False(f.Matches(".cache/Other/x"));
        Assert.False(f.Matches("Settings.coc"));
        Assert.False(f.Matches("Saves/1/City.cok.cs2sync.tmp"));
    }

    [Fact]
    public void CustomIncludesAreHonored()
    {
        var f = ScopeFilter.Create(["saves"], ["Screenshots/**"]);
        Assert.True(f.Matches("Screenshots/a.png"));
        Assert.False(f.Matches("Mods/a"));
    }
}
