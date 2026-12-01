using Aether.Core.Playback;
using Xunit;

namespace Aether.Core.Tests;

public sealed class MediaPathsTests
{
    [Fact]
    public void ToNativePath_LongLocalPathWithRelativeSegments_CanonicalizesBeforePrefixing()
    {
        string segment = new('a', 60);
        string raw = $@"C:/media/{segment}/./{segment}/redundant/../{segment}/{segment}/clip.mp4";
        Assert.True(raw.Length >= 248);

        string native = MediaPaths.ToNativePath(raw);
        string expectedCanonical = $@"C:\media\{segment}\{segment}\{segment}\{segment}\clip.mp4";

        Assert.StartsWith(@"\\?\", native, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\.\", native, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\..\", native, StringComparison.Ordinal);
        Assert.DoesNotContain('/', native);
        Assert.Equal(@"\\?\" + expectedCanonical, native);
        Assert.Equal(expectedCanonical, MediaPaths.ToDisplayPath(native));
    }

    [Fact]
    public void ToNativePath_LongLocalPathCollapsingBelowThreshold_ReturnsCanonicalWithoutExtendedPrefix()
    {
        string junk = new('x', 80);
        string raw = $@"C:\media\{junk}\..\{junk}\..\{junk}\..\clip.mp4";
        Assert.True(raw.Length >= 248);

        string native = MediaPaths.ToNativePath(raw);

        Assert.Equal(@"C:\media\clip.mp4", native);
        Assert.False(native.StartsWith(@"\\?\", StringComparison.Ordinal));
    }

    [Fact]
    public void ToNativePath_LongUncPathWithRelativeSegments_CanonicalizesBeforeUncPrefixing()
    {
        string segment = new('b', 60);
        string raw = $@"\\fileserver\share\{segment}\.\{segment}\temp\..\{segment}\{segment}\movie.mkv";
        Assert.True(raw.Length >= 248);

        string native = MediaPaths.ToNativePath(raw);
        string expectedCanonical = $@"\\fileserver\share\{segment}\{segment}\{segment}\{segment}\movie.mkv";

        Assert.StartsWith(@"\\?\UNC\fileserver\share\", native, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\.\", native, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\..\", native, StringComparison.Ordinal);
        Assert.Equal(expectedCanonical, MediaPaths.ToDisplayPath(native));
    }

    [Theory]
    [InlineData(@"C:\Videos\clip.mp4")]
    [InlineData(@"relative\folder\clip.mp4")]
    [InlineData(@"\\.\pipe\aether")]
    [InlineData(@"\\?\C:\already\prefixed\clip.mp4")]
    public void ToNativePath_ShortRelativeDeviceOrPrefixedPaths_ReturnedUnchanged(string input)
    {
        Assert.Equal(input, MediaPaths.ToNativePath(input));
    }

    [Fact]
    public void ToNativePath_LongHttpUrl_ReturnedUnchanged()
    {
        string url = "https://example.com/watch/" + new string('z', 260) + "/stream.m3u8";
        Assert.Equal(url, MediaPaths.ToNativePath(url));
    }
}
