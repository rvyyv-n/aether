using System;
using System.Threading;

namespace Aether.Core.Interop.DirectX;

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
    public const double Spike16ThresholdMs = 16.0;
    public const double Spike20ThresholdMs = 20.0;

    private readonly Lock _gate = new();
    private readonly double[] _ring;
    private bool _hasColdFirst;
    private double _coldFirstMs = -1.0;
    private long _steadyCount;
    private double _steadySum;
    private double _steadyMax;
    private long _spikesOver16;
    private long _spikesOver20;
    private int _writeIndex;
    private int _bufferedCount;

    public GpuFrameTimeAccumulator(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _ring = new double[capacity];
    }

    public int Capacity => _ring.Length;

    /// <summary>Records one completed GPU frame duration in milliseconds. Zero allocations.</summary>
    public void Record(double milliseconds)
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
            }
            if (milliseconds > Spike20ThresholdMs)
            {
                _spikesOver20++;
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
