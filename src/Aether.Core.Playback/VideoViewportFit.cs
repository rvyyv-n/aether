namespace Aether.Core.Playback;

/// <summary>Aspect-preserving viewport fit for the video surface inside its host container.</summary>
public static class VideoViewportFit
{
    /// <summary>
    /// The window keeps the video's shape only to the whole pixel, so a fitted side can come out a pixel short and
    /// leave a hairline of backdrop at the edge. Within this tolerance it snaps to the host's full size.
    /// </summary>
    public const double SnapToleranceDips = 2.0;

    public static (double Width, double Height) Compute(int videoWidth, int videoHeight, double hostWidth, double hostHeight)
    {
        if (videoWidth <= 0 || videoHeight <= 0 || hostWidth <= 0 || hostHeight <= 0)
        {
            return (double.NaN, double.NaN);
        }

        double scale = Math.Min(hostWidth / videoWidth, hostHeight / videoHeight);
        double width = SnapToHost(Math.Round(videoWidth * scale), hostWidth);
        double height = SnapToHost(Math.Round(videoHeight * scale), hostHeight);
        return (width, height);
    }

    public static double SnapToHost(double fitted, double host) =>
        host - fitted <= SnapToleranceDips ? host : fitted;
}
