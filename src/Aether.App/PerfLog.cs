using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Rendering;

namespace Aether_App;

/// <summary>
/// Startup and playback timings for <c>tools/measure-performance.ps1</c>. Off unless the <c>AETHER_PERF_LOG</c>
/// environment variable names a file; then each milestone appends one <c>key=value</c> line to it.
/// Startup milestones are buffered in memory until the first rendered frame so disk I/O never skews startup timings.
/// Nothing here runs on a render frame path.
/// </summary>
internal static class PerfLog
{
    private const double Megabyte = 1024.0 * 1024.0;

    private static readonly string? s_path = Environment.GetEnvironmentVariable("AETHER_PERF_LOG");
    private static readonly bool s_useDefaultSettings = s_path is not null
        && string.Equals(Environment.GetEnvironmentVariable("AETHER_PERF_DEFAULT_SETTINGS"), "1", StringComparison.Ordinal);
    private static readonly string? s_hwdecOverride = s_useDefaultSettings
        ? Environment.GetEnvironmentVariable("AETHER_PERF_HWDEC")
        : null;
    private static readonly string? s_presetOverride = s_useDefaultSettings
        ? Environment.GetEnvironmentVariable("AETHER_PERF_PRESET")
        : null;
    private static readonly string? s_customMpvOverride = s_useDefaultSettings
        ? Environment.GetEnvironmentVariable("AETHER_PERF_MPV_OPTS")
        : null;
    private static readonly Lock s_gate = new();
    private static readonly StringBuilder? s_startupBuffer = s_path is not null ? new StringBuilder(512) : null;
    private static readonly bool s_anchored;
    private static readonly long s_anchorTimestamp;
    private static readonly double s_anchorElapsedMs;
    private static int s_windowShown;
    private static bool s_startupFlushed;

    static PerfLog()
    {
        if (s_path is not null)
        {
            using Process process = Process.GetCurrentProcess();
            s_anchorTimestamp = Stopwatch.GetTimestamp();
            s_anchorElapsedMs = Math.Max(0.0, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds);
            s_anchored = true;
        }
    }

    public static bool IsEnabled => s_path is not null;

    /// <summary>
    /// Opt-in isolated default-settings mode for deterministic benchmarks (<c>AETHER_PERF_DEFAULT_SETTINGS=1</c>,
    /// honored only while <c>AETHER_PERF_LOG</c> is set). Uses in-memory storage so user settings on disk are never touched.
    /// </summary>
    public static bool UseDefaultSettings => s_useDefaultSettings;

    /// <summary>Optional <c>video.hwdec</c> override (<c>AETHER_PERF_HWDEC</c>) honored only in isolated perf mode.</summary>
    public static string? HwdecOverride => s_hwdecOverride;

    /// <summary>Optional <c>video.qualityPreset</c> override (<c>AETHER_PERF_PRESET</c>) honored only in isolated perf mode.</summary>
    public static string? PresetOverride => s_presetOverride;

    /// <summary>Optional newline/semicolon-separated custom mpv options (<c>AETHER_PERF_MPV_OPTS</c>) honored only in isolated perf mode.</summary>
    public static string? CustomMpvOverride => s_customMpvOverride;

    /// <summary>Milliseconds since the process started, using a single QPC anchor for monotonic sub-ms phase deltas.</summary>
    private static double SinceProcessStart() =>
        s_anchored
            ? s_anchorElapsedMs + Stopwatch.GetElapsedTime(s_anchorTimestamp).TotalMilliseconds
            : 0.0;

    /// <summary>Records how long the process took to reach <paramref name="milestone"/>.</summary>
    public static void Mark(string milestone, bool flushImmediately = false)
    {
        if (s_path is null)
        {
            return;
        }

        string line = string.Concat(milestone, "=", SinceProcessStart().ToString("F1", CultureInfo.InvariantCulture));
        WriteLine(line, flushImmediately);
    }

    /// <summary>The first frame the window draws: the moment the user sees it, plus startup memory footprint.</summary>
    public static void MarkWindowShown()
    {
        if (s_path is null || Interlocked.Exchange(ref s_windowShown, 1) != 0)
        {
            return;
        }

        string elapsed = SinceProcessStart().ToString("F1", CultureInfo.InvariantCulture);
        using Process process = Process.GetCurrentProcess();
        double workingSetMb = process.WorkingSet64 / Megabyte;
        double privateMb = process.PrivateMemorySize64 / Megabyte;

        string payload = string.Concat(
            "first_frame_ms=", elapsed, Environment.NewLine,
            "window_shown_ms=", elapsed, Environment.NewLine,
            "startup_working_set_mb=", workingSetMb.ToString("F1", CultureInfo.InvariantCulture), Environment.NewLine,
            "startup_private_mb=", privateMb.ToString("F1", CultureInfo.InvariantCulture));

        WriteLine(payload, flushImmediately: true, markStartupFlushed: true);
    }

    /// <summary>The garbage collector's actual mode, as the published build runs it.</summary>
    public static void WriteGcSettings()
    {
        if (s_path is null)
        {
            return;
        }

        string payload = string.Concat(
            "gc_server=", GCSettings.IsServerGC, Environment.NewLine,
            "gc_latency_mode=", GCSettings.LatencyMode);
        WriteLine(payload, flushImmediately: false);
    }

    /// <summary>Flushes any buffered startup milestones (safety net if the app exits before first frame).</summary>
    public static void Flush()
    {
        if (s_path is null)
        {
            return;
        }

        lock (s_gate)
        {
            FlushLocked();
        }
    }

    /// <summary>Playback, GPU, memory, and collector totals for the session, written as the window closes.</summary>
    public static void WriteSessionTotals(
        long droppedFrames,
        long decoderDroppedFrames,
        long framesPresented,
        double displayFps,
        in GpuFrameTimeSnapshot gpuStats,
        double blurPassAvgMs = -1,
        long blurPassFrames = 0,
        GpuSpikeReport? spikeReport = null,
        RenderLoopDiagnosticsSnapshot? renderDiag = null,
        string? hwdecCurrent = null,
        string? videoSync = null,
        double demuxerCacheMb = -1)
    {
        if (s_path is null)
        {
            return;
        }

        using Process process = Process.GetCurrentProcess();
        double workingSetMb = process.WorkingSet64 / Megabyte;
        double peakWorkingSetMb = process.PeakWorkingSet64 / Megabyte;
        double privateMb = process.PrivateMemorySize64 / Megabyte;
        double gcHeapMb = GC.GetTotalMemory(forceFullCollection: false) / Megabyte;

        var sb = new StringBuilder(1024);
        sb.Append("dropped_frames=").Append(droppedFrames).AppendLine();
        sb.Append("decoder_dropped_frames=").Append(decoderDroppedFrames).AppendLine();
        sb.Append("frames_presented=").Append(framesPresented).AppendLine();
        sb.Append("display_fps=").Append(displayFps.ToString("F2", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("hwdec_current=").Append(string.IsNullOrEmpty(hwdecCurrent) ? "n/a" : hwdecCurrent).AppendLine();
        sb.Append("video_sync=").Append(string.IsNullOrEmpty(videoSync) ? "n/a" : videoSync).AppendLine();
        sb.Append("gpu_frame_cold_first_ms=").Append(FormatMs(gpuStats.ColdFirstFrameMilliseconds)).AppendLine();
        sb.Append("gpu_frame_avg_ms=").Append(FormatMs(gpuStats.AverageMilliseconds)).AppendLine();
        sb.Append("gpu_frame_p50_ms=").Append(FormatMs(gpuStats.P50Milliseconds)).AppendLine();
        sb.Append("gpu_frame_p95_ms=").Append(FormatMs(gpuStats.P95Milliseconds)).AppendLine();
        sb.Append("gpu_frame_p99_ms=").Append(FormatMs(gpuStats.P99Milliseconds)).AppendLine();
        sb.Append("gpu_frame_max_ms=").Append(FormatMs(gpuStats.MaxMilliseconds)).AppendLine();
        sb.Append("gpu_samples=").Append(gpuStats.SteadyStateSampleCount).AppendLine();
        sb.Append("gpu_spikes_over_16ms=").Append(gpuStats.SpikesOver16Ms).AppendLine();
        sb.Append("gpu_spikes_over_20ms=").Append(gpuStats.SpikesOver20Ms).AppendLine();
        sb.Append("blur_pass_avg_ms=").Append(FormatMs(blurPassAvgMs)).AppendLine();
        sb.Append("blur_pass_frames=").Append(blurPassFrames).AppendLine();

        if (renderDiag is { } diag)
        {
            sb.Append("cpu_mpv_avg_ms=").Append(FormatMs(diag.CpuMpvAverageMs)).AppendLine();
            sb.Append("cpu_mpv_max_ms=").Append(FormatMs(diag.CpuMpvMaxMs)).AppendLine();
            sb.Append("cpu_flush_avg_ms=").Append(FormatMs(diag.CpuFlushAverageMs)).AppendLine();
            sb.Append("cpu_flush_max_ms=").Append(FormatMs(diag.CpuFlushMaxMs)).AppendLine();
            sb.Append("cpu_present_avg_ms=").Append(FormatMs(diag.CpuPresentAverageMs)).AppendLine();
            sb.Append("cpu_present_max_ms=").Append(FormatMs(diag.CpuPresentMaxMs)).AppendLine();
            sb.Append("swapchain_resizes=").Append(diag.SwapChainResizes).AppendLine();
            sb.Append("cpu_resize_max_ms=").Append(FormatMs(diag.CpuResizeMaxMs)).AppendLine();
            sb.Append("blur_target_allocs=").Append(diag.BlurTargetAllocations).AppendLine();
            sb.Append("video_cache_allocs=").Append(diag.VideoCacheAllocations).AppendLine();
            sb.Append("gpu_timer_dropped_slots=").Append(diag.GpuTimerDroppedSlots).AppendLine();
        }

        if (spikeReport is { } spikes && (spikes.TotalSpikesOver16Ms > 0 || spikes.ColdFirstFrameTelemetry.FrameIndex > 0))
        {
            sb.Append("spike_causes=").Append(string.Create(CultureInfo.InvariantCulture,
                $"resize:{spikes.SpikesWithResize},blur:{spikes.SpikesWithBlurActive},blurAlloc:{spikes.SpikesWithBlurAlloc},blurFirst:{spikes.SpikesWithBlurFirstDraw},cacheAlloc:{spikes.SpikesWithCacheAlloc},cacheUsed:{spikes.SpikesWithCacheUsed},direct:{spikes.SpikesWithDirectPath},newFrame:{spikes.SpikesWithNewVideoFrame},redrawOnly:{spikes.SpikesRedrawOnly}")).AppendLine();
            if (spikes.RecentSpikes.Count > 0)
            {
                int limit = Math.Min(8, spikes.RecentSpikes.Count);
                sb.Append("spike_samples=");
                for (int i = 0; i < limit; i++)
                {
                    if (i > 0) sb.Append(" ; ");
                    GpuSpikeSample s = spikes.RecentSpikes[i];
                    sb.Append(string.Create(CultureInfo.InvariantCulture,
                        $"#{s.FrameIndex}:{s.GpuMilliseconds:F2}ms[{s.Flags}](mpv={s.CpuMpvMilliseconds:F2},blur={s.CpuBlurMilliseconds:F2},flush={s.CpuFlushMilliseconds:F2},resize={s.CpuResizeMilliseconds:F2},cards={s.BlurCardCount})"));
                }
                sb.AppendLine();
            }
        }

        sb.Append("working_set_mb=").Append(workingSetMb.ToString("F1", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("peak_working_set_mb=").Append(peakWorkingSetMb.ToString("F1", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("private_mb=").Append(privateMb.ToString("F1", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("gc_heap_mb=").Append(gcHeapMb.ToString("F1", CultureInfo.InvariantCulture)).AppendLine();
        sb.Append("demuxer_cache_mb=").Append(demuxerCacheMb >= 0 ? demuxerCacheMb.ToString("F1", CultureInfo.InvariantCulture) : "n/a").AppendLine();
        sb.Append("gc_gen0=").Append(GC.CollectionCount(0)).AppendLine();
        sb.Append("gc_gen1=").Append(GC.CollectionCount(1)).AppendLine();
        sb.Append("gc_gen2=").Append(GC.CollectionCount(2)).AppendLine();
        sb.Append("gc_pause_total_ms=").Append(GC.GetTotalPauseDuration().TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture));

        WriteLine(sb.ToString(), flushImmediately: true, markStartupFlushed: true);
    }

    private static string FormatMs(double ms) =>
        ms >= 0 ? ms.ToString("F3", CultureInfo.InvariantCulture) : "n/a";

    private static void WriteLine(string text, bool flushImmediately, bool markStartupFlushed = false)
    {
        lock (s_gate)
        {
            if (markStartupFlushed)
            {
                s_startupFlushed = true;
            }
            if (!s_startupFlushed && !flushImmediately && s_startupBuffer is not null)
            {
                s_startupBuffer.AppendLine(text);
                return;
            }

            if (s_startupBuffer is { Length: > 0 })
            {
                s_startupBuffer.AppendLine(text);
                FlushLocked();
            }
            else
            {
                AppendFileLocked(text + Environment.NewLine);
            }
        }
    }

    private static void FlushLocked()
    {
        if (s_startupBuffer is not { Length: > 0 })
        {
            return;
        }
        string content = s_startupBuffer.ToString();
        s_startupBuffer.Clear();
        AppendFileLocked(content);
    }

    private static void AppendFileLocked(string content)
    {
        try
        {
            File.AppendAllText(s_path!, content);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A measurement aid; a locked or missing folder must not affect the app.
        }
    }
}
