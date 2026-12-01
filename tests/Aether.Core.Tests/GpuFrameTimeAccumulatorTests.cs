using System;
using Aether.Core.Interop.DirectX;
using Xunit;

namespace Aether.Core.Tests;

public class GpuFrameTimeAccumulatorTests
{
    [Fact]
    public void Constructor_RejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GpuFrameTimeAccumulator(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GpuFrameTimeAccumulator(-5));
    }

    [Fact]
    public void EmptyAccumulator_ReturnsEmptySnapshot()
    {
        var acc = new GpuFrameTimeAccumulator(16);
        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();

        Assert.Equal(-1.0, snap.ColdFirstFrameMilliseconds);
        Assert.Equal(0, snap.SteadyStateSampleCount);
        Assert.Equal(0, snap.TotalSampleCount);
        Assert.Equal(-1.0, snap.AverageMilliseconds);
        Assert.Equal(-1.0, snap.P50Milliseconds);
        Assert.Equal(-1.0, snap.P95Milliseconds);
        Assert.Equal(-1.0, snap.P99Milliseconds);
        Assert.Equal(-1.0, snap.MaxMilliseconds);
        Assert.Equal(0, snap.SpikesOver16Ms);
        Assert.Equal(0, snap.SpikesOver20Ms);
        Assert.False(snap.BufferWrapped);
    }

    [Fact]
    public void SingleSample_PopulatesColdFirstFrameOnly()
    {
        var acc = new GpuFrameTimeAccumulator(16);
        acc.Record(74.5);

        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();
        Assert.Equal(74.5, snap.ColdFirstFrameMilliseconds, precision: 6);
        Assert.Equal(0, snap.SteadyStateSampleCount);
        Assert.Equal(1, snap.TotalSampleCount);
        Assert.Equal(-1.0, snap.AverageMilliseconds);
        Assert.Equal(-1.0, snap.P50Milliseconds);
        Assert.Equal(-1.0, snap.P95Milliseconds);
        Assert.Equal(-1.0, snap.P99Milliseconds);
        Assert.Equal(-1.0, snap.MaxMilliseconds);
        Assert.Equal(0, snap.SpikesOver16Ms);
        Assert.Equal(0, snap.SpikesOver20Ms);
    }

    [Fact]
    public void SeparatesColdFirstFrameFromSteadyStatePercentilesAndSpikes()
    {
        var acc = new GpuFrameTimeAccumulator(256);

        // Cold frame #1 spike must NOT pollute steady-state avg, percentiles, max, or spike counts.
        acc.Record(85.0);

        // 100 steady-state samples: 1..98 are 1.0..9.8 ms (step 0.1), sample 99 is 17.5 ms, sample 100 is 24.0 ms.
        double expectedSum = 0;
        for (int i = 1; i <= 98; i++)
        {
            double v = i * 0.1;
            acc.Record(v);
            expectedSum += v;
        }
        acc.Record(17.5);
        acc.Record(24.0);
        expectedSum += 17.5 + 24.0;

        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();
        Assert.Equal(85.0, snap.ColdFirstFrameMilliseconds, precision: 6);
        Assert.Equal(100, snap.SteadyStateSampleCount);
        Assert.Equal(101, snap.TotalSampleCount);
        Assert.Equal(expectedSum / 100.0, snap.AverageMilliseconds, precision: 6);
        Assert.Equal(5.0, snap.P50Milliseconds, precision: 6);
        Assert.Equal(9.5, snap.P95Milliseconds, precision: 6);
        Assert.Equal(17.5, snap.P99Milliseconds, precision: 6);
        Assert.Equal(24.0, snap.MaxMilliseconds, precision: 6);
        Assert.Equal(2, snap.SpikesOver16Ms);
        Assert.Equal(1, snap.SpikesOver20Ms);
        Assert.False(snap.BufferWrapped);
    }

    [Fact]
    public void InvalidSamples_AreIgnored()
    {
        var acc = new GpuFrameTimeAccumulator(16);
        acc.Record(double.NaN);
        acc.Record(double.PositiveInfinity);
        acc.Record(double.NegativeInfinity);
        acc.Record(-1.0);

        Assert.Equal(0, acc.CreateSnapshot().TotalSampleCount);

        acc.Record(42.0); // valid cold frame #1
        acc.Record(double.NaN);
        acc.Record(-0.5);
        acc.Record(3.0); // valid steady frame

        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();
        Assert.Equal(42.0, snap.ColdFirstFrameMilliseconds, precision: 6);
        Assert.Equal(1, snap.SteadyStateSampleCount);
        Assert.Equal(3.0, snap.P50Milliseconds, precision: 6);
        Assert.Equal(3.0, snap.P99Milliseconds, precision: 6);
    }

    [Fact]
    public void SpikeBoundaries_AreStrictlyGreaterThanThreshold()
    {
        var acc = new GpuFrameTimeAccumulator(16);
        acc.Record(90.0); // cold frame #1
        acc.Record(16.0); // NOT > 16
        acc.Record(16.001); // > 16, not > 20
        acc.Record(20.0); // > 16, NOT > 20
        acc.Record(20.001); // > 16 and > 20

        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();
        Assert.Equal(3, snap.SpikesOver16Ms);
        Assert.Equal(1, snap.SpikesOver20Ms);
    }

    [Fact]
    public void RingWraparound_KeepsExactGlobalTotalsAndRecentWindowPercentiles()
    {
        var acc = new GpuFrameTimeAccumulator(capacity: 4);
        acc.Record(100.0); // cold frame #1
        // Older steady samples (will be overwritten in ring, but kept in global avg/max/spikes)
        acc.Record(25.0);
        acc.Record(18.0);
        // Most recent 4 steady samples retained in ring
        acc.Record(2.0);
        acc.Record(4.0);
        acc.Record(6.0);
        acc.Record(8.0);

        GpuFrameTimeSnapshot snap = acc.CreateSnapshot();
        Assert.Equal(100.0, snap.ColdFirstFrameMilliseconds, precision: 6);
        Assert.Equal(6, snap.SteadyStateSampleCount);
        Assert.Equal((25.0 + 18.0 + 2.0 + 4.0 + 6.0 + 8.0) / 6.0, snap.AverageMilliseconds, precision: 6);
        Assert.Equal(25.0, snap.MaxMilliseconds, precision: 6);
        Assert.Equal(2, snap.SpikesOver16Ms);
        Assert.Equal(1, snap.SpikesOver20Ms);
        Assert.True(snap.BufferWrapped);
        // Percentiles over the 4-element window [2, 4, 6, 8]
        Assert.Equal(4.0, snap.P50Milliseconds, precision: 6);
        Assert.Equal(8.0, snap.P95Milliseconds, precision: 6);
        Assert.Equal(8.0, snap.P99Milliseconds, precision: 6);
    }

    [Fact]
    public void RecordHotPath_ZeroAllocations_Over5000Samples()
    {
        var acc = new GpuFrameTimeAccumulator(capacity: 1024);
        // Warm up JIT
        for (int i = 0; i < 10; i++)
        {
            acc.Record(3.5);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5000; i++)
        {
            acc.Record((i % 25) + 0.25);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }

    [Fact]
    public void SpikeAttribution_TracksCausesAndPreservesOrder_WithZeroHotPathAllocations()
    {
        var acc = new GpuFrameTimeAccumulator(capacity: 64, trackSpikes: true, spikeCapacity: 4);
        Assert.True(acc.TracksSpikes);

        // Cold frame #1 spike must NOT count toward steady-state spike attribution.
        acc.Record(90.0, new GpuFrameTelemetry(1, GpuFrameFlags.NewVideoFrame | GpuFrameFlags.DirectToBackBuffer, 80.0, 0, 0.5, 0, 0));

        acc.Record(3.0, new GpuFrameTelemetry(2, GpuFrameFlags.NewVideoFrame | GpuFrameFlags.DirectToBackBuffer, 0.4, 0, 0.05, 0, 0));
        acc.Record(18.5, new GpuFrameTelemetry(3, GpuFrameFlags.NewVideoFrame | GpuFrameFlags.SwapChainResized | GpuFrameFlags.BlurActive | GpuFrameFlags.BlurTargetsAllocated | GpuFrameFlags.BlurFirstDraw | GpuFrameFlags.VideoCacheAllocated | GpuFrameFlags.VideoCacheUsed, 8.0, 1.5, 0.2, 0.9, 1));
        acc.Record(22.0, new GpuFrameTelemetry(4, GpuFrameFlags.BlurActive | GpuFrameFlags.VideoCacheUsed, 0.2, 0.1, 0.05, 0, 2));

        GpuSpikeReport report = acc.CreateSpikeReport();
        Assert.Equal(2, report.TotalSpikesOver16Ms);
        Assert.Equal(1, report.TotalSpikesOver20Ms);
        Assert.Equal(1, report.SpikesWithResize);
        Assert.Equal(2, report.SpikesWithBlurActive);
        Assert.Equal(1, report.SpikesWithBlurAlloc);
        Assert.Equal(1, report.SpikesWithBlurFirstDraw);
        Assert.Equal(1, report.SpikesWithCacheAlloc);
        Assert.Equal(2, report.SpikesWithCacheUsed);
        Assert.Equal(0, report.SpikesWithDirectPath);
        Assert.Equal(1, report.SpikesWithNewVideoFrame);
        Assert.Equal(1, report.SpikesRedrawOnly);
        Assert.Equal(1, report.ColdFirstFrameTelemetry.FrameIndex);
        Assert.Equal(2, report.RecentSpikes.Count);
        Assert.Equal(3, report.RecentSpikes[0].FrameIndex);
        Assert.Equal(4, report.RecentSpikes[1].FrameIndex);

        // Verify zero allocations on hot path with spike recording enabled.
        var telemetry = new GpuFrameTelemetry(10, GpuFrameFlags.NewVideoFrame | GpuFrameFlags.DirectToBackBuffer, 0.5, 0, 0.05, 0, 0);
        acc.Record(25.0, in telemetry);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
        {
            acc.Record((i % 25) + 0.25, in telemetry);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);
    }
}
