using System;
using System.Diagnostics;
using System.Threading;
using Aether.Core.Interop.Angle;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Mpv;

namespace Aether.Core.Interop.Rendering;

/// <summary>
/// The video path (ADR-0007): ANGLE on our device wraps the back buffer, and an mpv <c>opengl</c>
/// render context draws into it. With <paramref name="mpv"/> null it clears through ANGLE instead
/// (same device sharing and resize sequence, no libmpv needed).
/// </summary>
public sealed class AngleMpvRenderBackendFactory(MpvContext? mpv, BackdropSource? backdrop = null, bool enableDiagnostics = false) : IVideoRenderBackendFactory
{
    public bool CachesDeviceState => true;

    public IVideoRenderBackend Create(D3D11DeviceManager device, DxgiPresenter presenter, nint frameReadyEvent) =>
        AngleMpvRenderBackend.Create(device, presenter, mpv, backdrop, frameReadyEvent, enableDiagnostics);
}

internal sealed unsafe class AngleMpvRenderBackend : IVideoRenderBackend
{
    private static readonly TimeSpan FrameCacheIdleRelease = TimeSpan.FromSeconds(5);

    private readonly AngleBridge _bridge;
    private readonly MpvRenderContext? _render;
    private readonly BackdropSource? _backdropSource;
    private readonly BackdropBlurPass? _backdrop;
    private readonly bool _enableDiagnostics;

    private VideoFrameCache? _frameCache;
    private bool _videoStale = true;
    private bool _cacheValid;
    private bool _externallyPaced;
    private long _blurInactiveSince;
    private long _blurTicksTotal;
    private long _blurFrames;
    private long _videoCacheAllocations;
    private GpuFrameFlags _lastFrameFlags;
    private double _lastCpuMpvMs;
    private double _lastCpuBlurMs;
    private double _lastCpuFlushMs;
    private int _lastBlurCardCount;

    private AngleMpvRenderBackend(AngleBridge bridge, MpvRenderContext? render, BackdropSource? backdropSource, BackdropBlurPass? backdrop, VideoFrameCache? frameCache, bool enableDiagnostics)
    {
        _bridge = bridge;
        _render = render;
        _backdropSource = backdropSource;
        _backdrop = backdrop;
        _frameCache = frameCache;
        _enableDiagnostics = enableDiagnostics;
    }

    public double AverageBlurPassMilliseconds
    {
        get
        {
            long frames = Volatile.Read(ref _blurFrames);
            return frames > 0 ? Volatile.Read(ref _blurTicksTotal) * 1000.0 / Stopwatch.Frequency / frames : -1;
        }
    }

    public long BlurPassFrames => Volatile.Read(ref _blurFrames);
    public GpuFrameFlags LastFrameFlags => _lastFrameFlags;
    public double LastCpuMpvMilliseconds => _lastCpuMpvMs;
    public double LastCpuBlurMilliseconds => _lastCpuBlurMs;
    public double LastCpuFlushMilliseconds => _lastCpuFlushMs;
    public int LastBlurCardCount => _lastBlurCardCount;
    public long BlurTargetAllocations => _backdrop?.TargetAllocations ?? 0;
    public long VideoCacheAllocations => _videoCacheAllocations;
    public bool RequiresVideoFrameForTiming => _render is not null;

    public bool TryGetNextFrameWaitMicroseconds(out long waitMicroseconds)
    {
        waitMicroseconds = 0;
        if (_render is null || !_render.TryGetNextFrameInfo(out MpvRenderFrameInfo info))
        {
            _externallyPaced = false;
            return false;
        }
        _externallyPaced = true;
        if ((info.Flags & MpvRenderFrameInfoFlags.Present) != 0 && info.TargetTime > 0)
        {
            // libmpv 2.3+ (mpv 0.36+) reports target_time in nanoseconds (mpv_get_time_ns); older builds use microseconds.
            long nowNs = _render.GetTimeNanoseconds();
            long nowUs = nowNs / 1000;
            long deltaUs = Math.Abs(info.TargetTime - nowNs) < Math.Abs(info.TargetTime - nowUs)
                ? (info.TargetTime - nowNs) / 1000
                : (info.TargetTime - nowUs);
            if (deltaUs > 0)
            {
                waitMicroseconds = deltaUs;
            }
        }
        return true;
    }

    public static AngleMpvRenderBackend Create(D3D11DeviceManager device, DxgiPresenter presenter, MpvContext? mpv, BackdropSource? backdropSource, nint frameReadyEvent, bool enableDiagnostics = false)
    {
        // Loads libEGL.dll first, so mpv's own LoadLibrary("libEGL.dll") binds to this module.
        AngleBridge bridge = AngleBridge.Create(device, presenter);
        MpvRenderContext? render = null;
        BackdropBlurPass? backdrop = null;
        VideoFrameCache? frameCache = null;
        try
        {
            // The context is current; mpv's d3d11va interop finds our device through the EGL display.
            render = mpv is null
                ? null
                : MpvRenderContext.CreateOpenGL(mpv, AngleBridge.GetProcAddressCallback, bridge.GetProcAddressContext, frameReadyEvent);
            // Only a video frame has a card to blur behind; a null pass leaves the plain tint.
            backdrop = render is not null && backdropSource is not null ? BackdropBlurPass.Create(bridge) : null;
            // Pre-allocate the tiny wrapper (zero VRAM until EnsureSize) so first blur allocates nothing on the render thread.
            frameCache = backdrop is not null ? VideoFrameCache.Create(bridge) : null;
            return new AngleMpvRenderBackend(bridge, render, backdropSource, backdrop, frameCache, enableDiagnostics);
        }
        catch
        {
            frameCache?.Dispose();
            backdrop?.Dispose();
            render?.Dispose();
            bridge.Dispose();
            throw;
        }
    }

    public bool PollFrame()
    {
        bool frame = _render is not null && (_render.Update() & MpvRenderUpdateFlags.Frame) != 0;
        if (frame)
        {
            _videoStale = true;
            _cacheValid = false;
        }
        return frame;
    }

    public void ReleaseBackBuffer() => _bridge.ReleaseBackBuffer();

    public void AcquireBackBuffer() => _bridge.AcquireBackBuffer();

    public bool Render(uint width, uint height)
    {
        _lastFrameFlags = GpuFrameFlags.None;
        _lastCpuMpvMs = 0;
        _lastCpuBlurMs = 0;
        _lastCpuFlushMs = 0;
        _lastBlurCardCount = 0;

        if (_render is null)
        {
            _bridge.Clear(0f, 0f, 0f, 1f);
        }
        else
        {
            Span<BackdropFrame> frames = stackalloc BackdropFrame[BackdropSource.SlotCount];
            int count = _backdrop is not null ? _backdropSource!.TryGetFrames(Stopwatch.GetTimestamp(), frames) : 0;
            long mpvStart = _enableDiagnostics ? Stopwatch.GetTimestamp() : 0;
            RenderVideo(width, height, needCache: count > 0);
            if (_enableDiagnostics)
            {
                _lastCpuMpvMs = Stopwatch.GetElapsedTime(mpvStart).TotalMilliseconds;
            }
            if (count > 0)
            {
                _lastFrameFlags |= GpuFrameFlags.BlurActive;
                _lastBlurCardCount = count;
                long start = Stopwatch.GetTimestamp();
                _backdrop!.Draw(frames[..count], width, height);
                long elapsed = Stopwatch.GetTimestamp() - start;
                Interlocked.Add(ref _blurTicksTotal, elapsed);
                Interlocked.Increment(ref _blurFrames);
                if (_enableDiagnostics)
                {
                    _lastCpuBlurMs = elapsed * 1000.0 / Stopwatch.Frequency;
                }
                if (_backdrop.LastDrawAllocatedTargets)
                {
                    _lastFrameFlags |= GpuFrameFlags.BlurTargetsAllocated;
                }
                if (_backdrop.LastDrawWasFirst)
                {
                    _lastFrameFlags |= GpuFrameFlags.BlurFirstDraw;
                }
            }
        }
        long flushStart = _enableDiagnostics ? Stopwatch.GetTimestamp() : 0;
        _bridge.Flush();
        if (_enableDiagnostics)
        {
            _lastCpuFlushMs = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;
        }
        return !_bridge.IsContextLost;
    }

    /// <summary>
    /// Draws the picture. When no blurred card is visible or fading, renders directly into the swap
    /// chain back buffer (zero extra copy). When blur overlays are active, caches the rendered frame
    /// so UI fades while paused reuse it instead of making mpv re-render every vsync.
    /// </summary>
    private void RenderVideo(uint width, uint height, bool needCache)
    {
        bool blockForTargetTime = !_externallyPaced;
        _externallyPaced = false;

        if (!needCache)
        {
            UpdateBlurIdleClock(Stopwatch.GetTimestamp());
            if (!_videoStale && _cacheValid && _frameCache is { } cached
                && cached.Width == (int)width && cached.Height == (int)height)
            {
                _lastFrameFlags |= GpuFrameFlags.VideoCacheUsed;
                cached.CopyToBackBuffer();
                return;
            }
            _lastFrameFlags |= GpuFrameFlags.DirectToBackBuffer;
            MpvException.ThrowIfError(_render!.RenderOpenGL(0, (int)width, (int)height, AngleBridge.RenderFlipY, blockForTargetTime), "mpv_render_context_render");
            _videoStale = false;
            _cacheValid = false;
            return;
        }

        _blurInactiveSince = 0;

        if (_frameCache is { } cache)
        {
            if (cache.EnsureSize(width, height, out bool reallocated))
            {
                if (reallocated)
                {
                    _lastFrameFlags |= GpuFrameFlags.VideoCacheAllocated;
                    _videoCacheAllocations++;
                }
                _lastFrameFlags |= GpuFrameFlags.VideoCacheUsed;
                if (_videoStale || reallocated || !_cacheValid)
                {
                    MpvException.ThrowIfError(_render!.RenderOpenGL((int)cache.Framebuffer, (int)width, (int)height, AngleBridge.RenderFlipY, blockForTargetTime), "mpv_render_context_render");
                    _videoStale = false;
                    _cacheValid = true;
                }
                cache.CopyToBackBuffer();
                return;
            }
            // The cache texture could not be built: draw straight to the back buffer from now on.
            cache.Dispose();
            _frameCache = null;
        }
        _lastFrameFlags |= GpuFrameFlags.DirectToBackBuffer;
        MpvException.ThrowIfError(_render!.RenderOpenGL(0, (int)width, (int)height, AngleBridge.RenderFlipY, blockForTargetTime), "mpv_render_context_render");
        _videoStale = false;
        _cacheValid = false;
    }

    public void TickIdle(long nowTicks)
    {
        if (_frameCache is not { Width: > 0 })
        {
            return;
        }
        if (_backdrop is not null && _backdropSource!.HasActiveFrames(nowTicks))
        {
            _blurInactiveSince = 0;
            return;
        }
        if (UpdateBlurIdleClock(nowTicks))
        {
            _bridge.Flush();
        }
    }

    private bool UpdateBlurIdleClock(long nowTicks)
    {
        if (_frameCache is not { Width: > 0 } idleCache)
        {
            _blurInactiveSince = 0;
            return false;
        }
        if (_blurInactiveSince == 0)
        {
            _blurInactiveSince = nowTicks;
            return false;
        }
        if (Stopwatch.GetElapsedTime(_blurInactiveSince, nowTicks) >= FrameCacheIdleRelease)
        {
            idleCache.ReleaseStorage();
            _cacheValid = false;
            _blurInactiveSince = 0;
            return true;
        }
        return false;
    }

    public void ReportSwap() => _render?.ReportSwap();

    public void Dispose()
    {
        try
        {
            // mpv frees its GL objects through the context, so it must be current (surfaceless is fine).
            _bridge.MakeContextCurrent();
            _backdrop?.Dispose();
            _frameCache?.Dispose();
            _render?.Dispose();
        }
        finally
        {
            _bridge.Dispose();
        }
    }
}
