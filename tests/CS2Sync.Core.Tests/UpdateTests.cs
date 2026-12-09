using CS2Sync.Core.Update;

namespace CS2Sync.Core.Tests;

public class UpdateTests
{
    [Fact]
    public void ParsesServerLatest()
    {
        var sha = new string('A', 64);
        var u = ReleaseFeed.ParseLatest($$"""{"available":true,"version":"0.3.1","sha256":"{{sha}}","size":123,"notes":"修复若干问题","published":1}""");
        Assert.NotNull(u);
        Assert.Equal((new Version(0, 3, 1), new string('a', 64), 123L, "修复若干问题"), (u!.Version, u.Sha256, u.Size, u.Notes));
    }

    [Fact]
    public void NoReleaseYet() => Assert.Null(ReleaseFeed.ParseLatest("""{"available":false}"""));

    [Fact]
    public void RejectsMalformedChecksum() =>
        Assert.Throws<InvalidDataException>(() => ReleaseFeed.ParseLatest("""{"available":true,"version":"1.0.0","sha256":"xyz","size":1}"""));

    [Theory]
    [InlineData("0.3.1", "0.3.0.0", true)]
    [InlineData("0.3.0", "0.3.0.0", false)]
    [InlineData("0.2.9", "0.3.0.0", false)]
    [InlineData("0.10.0", "0.9.9.0", true)]
    public void ComparesVersions(string latest, string current, bool newer) =>
        Assert.Equal(newer, ReleaseFeed.IsNewer(Version.Parse(latest), Version.Parse(current)));

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("v2.0.0-beta.1", "2.0.0")]
    public void ParsesTags(string tag, string expected) => Assert.Equal(Version.Parse(expected), ReleaseFeed.ParseVersion(tag));

    [Fact]
    public void ParsesGitHubLatestRelease()
    {
        var sha = new string('B', 64);
        var json = $$"""
        {
          "tag_name": "v0.3.1",
          "draft": false,
          "prerelease": false,
          "body": "Release notes",
          "assets": [
            { "name": "SkyVault.exe", "size": 50000000, "browser_download_url": "https://example.com/SkyVault.exe", "digest": "sha256:{{sha}}" },
            { "name": "SkyVault.exe.sha256", "size": 80, "browser_download_url": "https://example.com/SkyVault.exe.sha256" }
          ]
        }
        """;
        var meta = ReleaseFeed.ParseGitHubLatest(json);
        Assert.NotNull(meta);
        Assert.Equal(new Version(0, 3, 1), meta!.Version);
        Assert.Equal("https://example.com/SkyVault.exe", meta.ExeUrl);
        Assert.Equal("https://example.com/SkyVault.exe.sha256", meta.Sha256Url);
        Assert.Equal(new string('b', 64), meta.DigestSha256);
        Assert.Equal(50000000L, meta.Size);
        Assert.Equal("Release notes", meta.Notes);
    }

    [Fact]
    public void SkipsPrereleaseAndDraft()
    {
        var sha = new string('a', 64);
        var json = $$"""{"tag_name":"v0.4.0","prerelease":true,"assets":[{"name":"SkyVault.exe","size":10,"browser_download_url":"https://x/a","digest":"sha256:{{sha}}"}]}""";
        Assert.Null(ReleaseFeed.ParseGitHubLatest(json));
    }

    [Fact]
    public void ParsesSha256File()
    {
        var sha = new string('C', 64);
        Assert.Equal(new string('c', 64), ReleaseFeed.ParseSha256File($"{sha}  SkyVault.exe\r\n"));
        Assert.Throws<InvalidDataException>(() => ReleaseFeed.ParseSha256File("not-a-hash SkyVault.exe"));
    }
}
