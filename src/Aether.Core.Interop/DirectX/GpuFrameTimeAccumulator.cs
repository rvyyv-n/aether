using System;
using System.Threading;

namespace Aether.Core.Interop.DirectX;

/// <summary>Bitflags attributing what happened on the render thread during a GPU-timed frame.</summary>
[Flags]
public enum GpuFrameFlags : ushort
{
    None = 0,
    NewVideoFrame = 1 << 0,
    SwapChainResized = 1 << 1,
    VideoCacheAllocated = 1 << 2,
    VideoCacheUsed = 1 << 3,
    BlurActive = 1 << 4,
    BlurTargetsAllocated = 1 << 5,
    BlurFirstDraw = 1 << 6,
    DirectToBackBuffer = 1 << 7,
    CaptureReadback = 1 << 8,
}

/// <summary>Zero-allocation per-frame render-thread metadata attached to a D3D11 GPU timer slot.</summary>
public readonly record struct GpuFrameTelemetry(
    long FrameIndex,
    GpuFrameFlags Flags,
    double CpuMpvMilliseconds,
    double CpuBlurMilliseconds,
    double CpuFlushMilliseconds,
    double CpuResizeMilliseconds,
    int BlurCardCount);

/// <summary>Captured steady-state GPU frame spike (&gt;16 ms) with its render-thread attribution.</summary>
public readonly record struct GpuSpikeSample(
    long FrameIndex,
    double GpuMilliseconds,
    GpuFrameFlags Flags,
    double CpuMpvMilliseconds,
    double CpuBlurMilliseconds,
    double CpuFlushMilliseconds,
    double CpuResizeMilliseconds,
    int BlurCardCount);

/// <summary>Summary of steady-state GPU spike attribution captured when spike diagnostics are enabled.</summary>
public sealed record GpuSpikeReport(
    long TotalSpikesOver16Ms,
    long TotalSpikesOver20Ms,
    long SpikesWithResize,
    long SpikesWithBlurActive,
    long SpikesWithBlurAlloc,
    long SpikesWithBlurFirstDraw,
    long SpikesWithCacheAlloc,
    long SpikesWithCacheUsed,
    long SpikesWithDirectPath,
    long SpikesWithNewVideoFrame,
    long SpikesRedrawOnly,
    GpuFrameTelemetry ColdFirstFrameTelemetry,
    IReadOnlyList<GpuSpikeSample> RecentSpikes)
{
    public static GpuSpikeReport Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, default, []);
}

/// <summary>
/// Immutable GPU frame-time statistics snapshot separating frame #1 cold initialization
/// from steady-state frame execution samples.
/// </summary>
public readonly record struct GpuFrameTimeSnapshot(
    double ColdFirstFrameMilliseconds,
    long SteadyStateSampleCount,
    double AverageMilliseconds,
    double P50Milliseconds,
    double P95Milliseconds,
    double P99Milliseconds,
    double MaxMilliseconds,
    long SpikesOver16Ms,
    long SpikesOver20Ms,
    bool BufferWrapped)
{
    public static GpuFrameTimeSnapshot Empty => new(
        ColdFirstFrameMilliseconds: -1.0,
        SteadyStateSampleCount: 0,
        AverageMilliseconds: -1.0,
        P50Milliseconds: -1.0,
        P95Milliseconds: -1.0,
        P99Milliseconds: -1.0,
        MaxMilliseconds: -1.0,
        SpikesOver16Ms: 0,
        SpikesOver20Ms: 0,
        BufferWrapped: false);

    public long TotalSampleCount => SteadyStateSampleCount + (ColdFirstFrameMilliseconds >= 0 ? 1 : 0);
}

/// <summary>
/// Fixed-capacity, zero-allocation GPU frame-time sample accumulator for the render thread.
/// Separates frame #1 cold pipeline initialization from steady-state samples so percentiles
/// and spike counts reflect real playback pacing.
/// </summary>
public sealed class GpuFrameTimeAccumulator
{
    public const int DefaultCapacity = 8192;
    public const int DefaultSpikeCapacity = 64;
    public const double Spike16ThresholdMs = 16.0;
    public const double Spike20ThresholdMs = 20.0;

    private readonly Lock _gate = new();
    private readonly double[] _ring;
    private readonly GpuSpikeSample[]? _spikes;
    private bool _hasColdFirst;
    private double _coldFirstMs = -1.0;
    private GpuFrameTelemetry _coldFirstTelemetry;
    private long _steadyCount;
    private double _steadySum;
    private double _steadyMax;
    private long _spikesOver16;
    private long _spikesOver20;
    private long _spikesWithResize;
    private long _spikesWithBlurActive;
    private long _spikesWithBlurAlloc;
    private long _spikesWithBlurFirstDraw;
    private long _spikesWithCacheAlloc;
    private long _spikesWithCacheUsed;
    private long _spikesWithDirectPath;
    private long _spikesWithNewVideoFrame;
    private long _spikesRedrawOnly;
    private int _writeIndex;
    private int _bufferedCount;
    private int _spikeWriteIndex;
    private int _spikeBufferedCount;

    public GpuFrameTimeAccumulator(int capacity = DefaultCapacity, bool trackSpikes = false, int spikeCapacity = DefaultSpikeCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _ring = new double[capacity];
        if (trackSpikes)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(spikeCapacity, 1);
            _spikes = new GpuSpikeSample[spikeCapacity];
        }
    }

    public int Capacity => _ring.Length;

    public bool TracksSpikes => _spikes is not null;

    /// <summary>Records one completed GPU frame duration in milliseconds. Zero allocations.</summary>
    public void Record(double milliseconds) => Record(milliseconds, default);

    /// <summary>Records one completed GPU frame duration with render-thread attribution metadata. Zero allocations.</summary>
    public void Record(double milliseconds, in GpuFrameTelemetry telemetry)
    {
        if (double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds < 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_hasColdFirst)
            {
                _hasColdFirst = true;
                _coldFirstMs = milliseconds;
                _coldFirstTelemetry = telemetry;
                return;
            }

            _steadyCount++;
            _steadySum += milliseconds;
            if (_steadyCount == 1 || milliseconds > _steadyMax)
            {
                _steadyMax = milliseconds;
            }
            if (milliseconds > Spike16ThresholdMs)
            {
                _spikesOver16++;
                if (milliseconds > Spike20ThresholdMs)
                {
                    _spikesOver20++;
                }
                if (_spikes is not null)
                {
                    RecordSpikeLocked(milliseconds, in telemetry);
                }
            }

            _ring[_writeIndex] = milliseconds;
            _writeIndex++;
            if (_writeIndex == _ring.Length)
            {
                _writeIndex = 0;
            }
            if (_bufferedCount < _ring.Length)
            {
                _bufferedCount++;
            }
        }
    }

    private void RecordSpikeLocked(double milliseconds, in GpuFrameTelemetry telemetry)
    {
        GpuFrameFlags flags = telemetry.Flags;
        if ((flags & GpuFrameFlags.SwapChainResized) != 0) _spikesWithResize++;
        if ((flags & GpuFrameFlags.BlurActive) != 0) _spikesWithBlurActive++;
        if ((flags & GpuFrameFlags.BlurTargetsAllocated) != 0) _spikesWithBlurAlloc++;
        if ((flags & GpuFrameFlags.BlurFirstDraw) != 0) _spikesWithBlurFirstDraw++;
        if ((flags & GpuFrameFlags.VideoCacheAllocated) != 0) _spikesWithCacheAlloc++;
        if ((flags & GpuFrameFlags.VideoCacheUsed) != 0) _spikesWithCacheUsed++;
        if ((flags & GpuFrameFlags.DirectToBackBuffer) != 0) _spikesWithDirectPath++;
        if ((flags & GpuFrameFlags.NewVideoFrame) != 0)
        {
            _spikesWithNewVideoFrame++;
        }
        else if (flags != GpuFrameFlags.None)
        {
            _spikesRedrawOnly++;
        }

        GpuSpikeSample[] spikes = _spikes!;
        spikes[_spikeWriteIndex] = new GpuSpikeSample(
            telemetry.FrameIndex,
            milliseconds,
            flags,
            telemetry.CpuMpvMilliseconds,
            telemetry.CpuBlurMilliseconds,
            telemetry.CpuFlushMilliseconds,
            telemetry.CpuResizeMilliseconds,
            telemetry.BlurCardCount);
        _spikeWriteIndex++;
        if (_spikeWriteIndex == spikes.Length)
        {
            _spikeWriteIndex = 0;
        }
        if (_spikeBufferedCount < spikes.Length)
        {
            _spikeBufferedCount++;
        }
    }

    /// <summary>
    /// Creates an attribution report for steady-state spikes captured while <see cref="TracksSpikes"/> is enabled.
    /// Allocates a copy of the spike ring; call only off the render hot path (e.g., on shutdown).
    /// </summary>
    public GpuSpikeReport CreateSpikeReport()
    {
        lock (_gate)
        {
            if (_spikes is null)
            {
                return GpuSpikeReport.Empty;
            }

            GpuSpikeSample[] list;
            if (_spikeBufferedCount == 0)
            {
                list = [];
            }
            else
            {
                list = new GpuSpikeSample[_spikeBufferedCount];
                int start = _spikeBufferedCount == _spikes.Length ? _spikeWriteIndex : 0;
                for (int i = 0; i < _spikeBufferedCount; i++)
                {
                    list[i] = _spikes[(start + i) % _spikes.Length];
                }
            }

            return new GpuSpikeReport(
                _spikesOver16,
                _spikesOver20,
                _spikesWithResize,
                _spikesWithBlurActive,
                _spikesWithBlurAlloc,
                _spikesWithBlurFirstDraw,
                _spikesWithCacheAlloc,
                _spikesWithCacheUsed,
                _spikesWithDirectPath,
                _spikesWithNewVideoFrame,
                _spikesRedrawOnly,
                _coldFirstTelemetry,
                list);
        }
    }

    /// <summary>
    /// Computes an exact snapshot of cold-first-frame and steady-state percentiles.
    /// Allocates a temporary sort buffer once; call only off the render hot path (e.g., on shutdown).
    /// </summary>
    public GpuFrameTimeSnapshot CreateSnapshot()
    {
        bool hasColdFirst;
        double coldFirstMs;
        long steadyCount;
        double steadySum;
        double steadyMax;
        long spikesOver16;
        long spikesOver20;
        double[]? copy = null;

        lock (_gate)
        {
            hasColdFirst = _hasColdFirst;
            coldFirstMs = _coldFirstMs;
            steadyCount = _steadyCount;
            steadySum = _steadySum;
            steadyMax = _steadyMax;
            spikesOver16 = _spikesOver16;
            spikesOver20 = _spikesOver20;
            if (_bufferedCount > 0)
            {
                copy = new double[_bufferedCount];
                Array.Copy(_ring, 0, copy, 0, _bufferedCount);
            }
        }

        if (copy is null || steadyCount == 0)
        {
            return new GpuFrameTimeSnapshot(
                ColdFirstFrameMilliseconds: hasColdFirst ? coldFirstMs : -1.0,
                SteadyStateSampleCount: 0,
                AverageMilliseconds: -1.0,
                P50Milliseconds: -1.0,
                P95Milliseconds: -1.0,
                P99Milliseconds: -1.0,
                MaxMilliseconds: -1.0,
                SpikesOver16Ms: 0,
                SpikesOver20Ms: 0,
                BufferWrapped: false);
        }

        Array.Sort(copy);
        return new GpuFrameTimeSnapshot(
            ColdFirstFrameMilliseconds: coldFirstMs,
            SteadyStateSampleCount: steadyCount,
            AverageMilliseconds: steadySum / steadyCount,
            P50Milliseconds: Percentile(copy, 0.50),
            P95Milliseconds: Percentile(copy, 0.95),
            P99Milliseconds: Percentile(copy, 0.99),
            MaxMilliseconds: steadyMax,
            SpikesOver16Ms: spikesOver16,
            SpikesOver20Ms: spikesOver20,
            BufferWrapped: steadyCount > _ring.Length);
    }

    internal static double Percentile(ReadOnlySpan<double> sorted, double quantile)
    {
        if (sorted.IsEmpty)
        {
            return -1.0;
        }
        int index = (int)Math.Ceiling(quantile * sorted.Length) - 1;
        if (index < 0)
        {
            index = 0;
        }
        else if (index >= sorted.Length)
        {
            index = sorted.Length - 1;
        }
        return sorted[index];
    }
}
