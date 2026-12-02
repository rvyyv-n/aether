namespace Aether.Core.Playback.Streams;

/// <summary>Resource keys for presenting a <see cref="StreamFailureReason"/> on the home screen.</summary>
public readonly record struct StreamFailureKeys(string TitleKey, string SubtitleKey, bool FallbackToDetail = false);

/// <summary>Maps yt-dlp / stream resolution failure reasons to localization keys.</summary>
public static class StreamFailureMessages
{
    public static StreamFailureKeys For(StreamFailureReason reason) => reason switch
    {
        StreamFailureReason.PrivateVideo => new("Stream_UnavailableTitle", "Stream_UnavailablePrivate"),
        StreamFailureReason.Offline => new("Stream_OfflineTitle", "Stream_OfflineMessage"),
        StreamFailureReason.SignInRequired => new("Stream_SignInRequiredTitle", "Stream_SignInRequiredMessage"),
        StreamFailureReason.RegionBlocked => new("Stream_RegionBlockedTitle", "Stream_RegionBlockedMessage"),
        StreamFailureReason.LiveNotStarted => new("Stream_LiveNotStartedTitle", "Stream_LiveNotStartedMessage"),
        StreamFailureReason.SiteNotSupported => new("Stream_SiteNotSupportedTitle", "Stream_SiteNotSupportedMessage"),
        StreamFailureReason.YtDlpMissing => new("Stream_UnavailableTitle", "Settings_Streaming_YtDlpMissing"),
        _ => new("Stream_UnavailableTitle", "Stream_UnavailableTitle", FallbackToDetail: true),
    };
}
