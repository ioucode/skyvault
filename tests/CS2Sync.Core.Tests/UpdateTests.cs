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
}
