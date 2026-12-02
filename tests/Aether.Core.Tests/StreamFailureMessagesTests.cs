using System.Xml.Linq;
using Aether.Core.Playback.Streams;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

public class StreamFailureMessagesTests
{
    [Fact]
    public void Every_Reason_Maps_To_Existing_Resource_Keys()
    {
        var doc = XDocument.Load(RepoPath.Get("src", "Aether.App", "Strings", "en-us", "Resources.resw"));
        var reswKeys = doc.Root!.Elements("data")
            .Select(d => (string)d.Attribute("name")!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (StreamFailureReason reason in Enum.GetValues<StreamFailureReason>())
        {
            StreamFailureKeys keys = StreamFailureMessages.For(reason);
            Assert.Contains(keys.TitleKey, reswKeys);
            Assert.Contains(keys.SubtitleKey, reswKeys);
            Assert.Equal(reason is StreamFailureReason.None or StreamFailureReason.Unknown, keys.FallbackToDetail);
        }
    }

    [Theory]
    [InlineData(StreamFailureReason.PrivateVideo, "Stream_UnavailableTitle", "Stream_UnavailablePrivate", false)]
    [InlineData(StreamFailureReason.Offline, "Stream_OfflineTitle", "Stream_OfflineMessage", false)]
    [InlineData(StreamFailureReason.SignInRequired, "Stream_SignInRequiredTitle", "Stream_SignInRequiredMessage", false)]
    [InlineData(StreamFailureReason.RegionBlocked, "Stream_RegionBlockedTitle", "Stream_RegionBlockedMessage", false)]
    [InlineData(StreamFailureReason.LiveNotStarted, "Stream_LiveNotStartedTitle", "Stream_LiveNotStartedMessage", false)]
    [InlineData(StreamFailureReason.SiteNotSupported, "Stream_SiteNotSupportedTitle", "Stream_SiteNotSupportedMessage", false)]
    [InlineData(StreamFailureReason.YtDlpMissing, "Stream_UnavailableTitle", "Settings_Streaming_YtDlpMissing", false)]
    [InlineData(StreamFailureReason.Unknown, "Stream_UnavailableTitle", "Stream_UnavailableTitle", true)]
    public void For_Returns_Expected_Keys(
        StreamFailureReason reason, string expectedTitle, string expectedSubtitle, bool expectedFallback)
    {
        StreamFailureKeys keys = StreamFailureMessages.For(reason);
        Assert.Equal(expectedTitle, keys.TitleKey);
        Assert.Equal(expectedSubtitle, keys.SubtitleKey);
        Assert.Equal(expectedFallback, keys.FallbackToDetail);
    }
}
