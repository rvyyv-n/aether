using Aether.Core.Playback;
using Xunit;

namespace Aether.Core.Tests;

public class VideoViewportFitTests
{
    [Theory]
    [InlineData(0, 1080, 1280, 720)]
    [InlineData(1920, 0, 1280, 720)]
    [InlineData(1920, 1080, 0, 720)]
    [InlineData(1920, 1080, 1280, -10)]
    public void Invalid_Dimensions_Return_NaN(int videoWidth, int videoHeight, double hostWidth, double hostHeight)
    {
        (double width, double height) = VideoViewportFit.Compute(videoWidth, videoHeight, hostWidth, hostHeight);
        Assert.True(double.IsNaN(width));
        Assert.True(double.IsNaN(height));
    }

    [Fact]
    public void Letterbox_Fits_Width_And_Centers_Height()
    {
        (double width, double height) = VideoViewportFit.Compute(1920, 1080, 1000, 1000);
        Assert.Equal(1000, width);
        Assert.Equal(562, height);
    }

    [Fact]
    public void Pillarbox_Fits_Height_And_Centers_Width()
    {
        (double width, double height) = VideoViewportFit.Compute(1080, 1920, 1000, 1000);
        Assert.Equal(562, width);
        Assert.Equal(1000, height);
    }

    [Fact]
    public void Hairline_Gap_Within_Tolerance_Snaps_To_Host()
    {
        // 16:9 scaled into 1280x722 produces 1280x720 -> 2 DIP gap snaps to 722.
        (double width, double height) = VideoViewportFit.Compute(1920, 1080, 1280, 722);
        Assert.Equal(1280, width);
        Assert.Equal(722, height);

        // 3 DIP gap stays fitted (not stretched).
        (double width3, double height3) = VideoViewportFit.Compute(1920, 1080, 1280, 723);
        Assert.Equal(1280, width3);
        Assert.Equal(720, height3);
    }
}
