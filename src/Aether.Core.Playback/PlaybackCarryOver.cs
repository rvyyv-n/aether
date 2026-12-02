using Aether.Core.Playback.Tracks;

namespace Aether.Core.Playback;

/// <summary>
/// Captures where playback was when the engine restarted so the new libmpv core can restore local playback,
/// resolved web streams (<see cref="OriginalWebLink"/>), or a file sitting paused at EOF (<see cref="IsAtEnd"/>)
/// without unpausing or prematurely advancing the queue.
/// </summary>
public sealed record PlaybackCarryOver(
    string? Path,
    double? Position,
    bool Paused,
    double Volume,
    double Speed,
    bool Looping,
    TrackChoices? Tracks,
    string? OriginalWebLink = null,
    bool IsAtEnd = false,
    double Duration = 0)
{
    private const double EofSeekBackoffSeconds = 0.1;

    /// <summary>True when restart should re-resolve the original web page URL instead of reopening an expiring CDN link.</summary>
    public bool ShouldResolveStream => OriginalWebLink is { Length: > 0 } link && WebLink.IsValid(link);

    /// <summary>
    /// Captures restart state from the current <see cref="PlayerState"/> and pending-open context.
    /// A file resting at EOF (<c>eof-reached</c> + <c>keep-open</c>) is always carried over paused and with a
    /// safe start timestamp slightly inside the file duration so the new core holds the final frame instead of
    /// seeking past EOF or firing a spurious file-end event.
    /// </summary>
    public static PlaybackCarryOver Capture(
        in PlayerState state,
        bool isLooping,
        string? currentPath,
        string? pendingPath,
        string? originalWebLink,
        TrackChoices? tracks)
    {
        string? path = pendingPath ?? currentPath;
        bool hasLoadedVideo = pendingPath is null
            && state.Status is PlaybackStatus.Playing or PlaybackStatus.Paused or PlaybackStatus.Ended;
        bool isAtEnd = hasLoadedVideo && state.IsAtEnd;
        bool paused = hasLoadedVideo && (state.IsPaused || isAtEnd);
        double duration = hasLoadedVideo && double.IsFinite(state.Duration) && state.Duration > 0 ? state.Duration : 0;
        double? position = hasLoadedVideo ? ComputeStartPosition(state.Position, duration, isAtEnd) : null;
        string? validWebLink = originalWebLink is { Length: > 0 } link && WebLink.IsValid(link) ? link : null;

        return new PlaybackCarryOver(
            Path: path,
            Position: position,
            Paused: paused,
            Volume: state.Volume,
            Speed: state.Speed,
            Looping: isLooping,
            Tracks: tracks,
            OriginalWebLink: validWebLink,
            IsAtEnd: isAtEnd,
            Duration: duration);
    }

    internal static double ComputeStartPosition(double rawPosition, double duration, bool isAtEnd)
    {
        double pos = double.IsFinite(rawPosition) && rawPosition > 0 ? rawPosition : 0;
        if (!isAtEnd)
        {
            return duration > 0 ? Math.Min(pos, duration) : pos;
        }

        if (duration > 0)
        {
            double safeEnd = Math.Max(0, duration - EofSeekBackoffSeconds);
            return pos <= 0 || pos >= safeEnd ? safeEnd : pos;
        }

        return pos;
    }
}
