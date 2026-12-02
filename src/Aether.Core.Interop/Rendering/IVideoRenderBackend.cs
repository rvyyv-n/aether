using System;
using Aether.Core.Interop.DirectX;

namespace Aether.Core.Interop.Rendering;

/// <summary>
/// Draws frames into a <see cref="DxgiPresenter"/>'s back buffer for <see cref="MpvRenderLoop"/>.
/// One instance per device generation; every member runs on the render thread.
/// </summary>
public interface IVideoRenderBackend : IDisposable
{
    /// <summary>Called on every loop wake. True if a new frame is ready (e.g. <c>mpv_render_context_update</c> set FRAME).</summary>
    bool PollFrame();

    /// <summary>Drop every reference to the back buffer; <c>ResizeBuffers</c> follows.</summary>
    void ReleaseBackBuffer();

    /// <summary>Re-wrap the (resized) back buffer.</summary>
    void AcquireBackBuffer();

    /// <summary>
    /// Draws into the back buffer and submits the work to the immediate context, ready for Present.
    /// Returns false if the GPU context was lost. Must not allocate.
    /// </summary>
    bool Render(uint width, uint height);

    /// <summary>Called right after a successful Present.</summary>
    void ReportSwap();

    /// <summary>
    /// Called on idle render-loop wakes (when no frame is rendered) so backends can release temporary
    /// offscreen caches while playback is paused. Must not allocate.
    /// </summary>
    void TickIdle(long nowTicks) { }

    /// <summary>Average backdrop blur pass CPU duration in milliseconds, or -1 when unused.</summary>
    double AverageBlurPassMilliseconds => -1;

    /// <summary>Total frames where the backdrop blur pass drew at least one card.</summary>
    long BlurPassFrames => 0;

    /// <summary>Attribution flags for the most recently rendered frame. Render thread only.</summary>
    GpuFrameFlags LastFrameFlags => GpuFrameFlags.None;

    /// <summary>CPU milliseconds spent in mpv video rendering on the most recent frame (when diagnostics are active).</summary>
    double LastCpuMpvMilliseconds => 0;

    /// <summary>CPU milliseconds spent in the backdrop blur pass on the most recent frame.</summary>
    double LastCpuBlurMilliseconds => 0;

    /// <summary>CPU milliseconds spent in ANGLE glFlush on the most recent frame.</summary>
    double LastCpuFlushMilliseconds => 0;

    /// <summary>Number of blurred cards drawn on the most recent frame.</summary>
    int LastBlurCardCount => 0;

    /// <summary>Total backdrop blur target texture allocations in this backend generation.</summary>
    long BlurTargetAllocations => 0;

    /// <summary>Total VideoFrameCache texture allocations in this backend generation.</summary>
    long VideoCacheAllocations => 0;

    /// <summary>True when GPU frame timing should start on the first real video frame rather than pre-video clears.</summary>
    bool RequiresVideoFrameForTiming => false;

    /// <summary>
    /// Queries how many microseconds remain until the next video frame's target presentation time.
    /// Returns true when the render loop should pace the wait before invoking <see cref="Render"/>.
    /// </summary>
    bool TryGetNextFrameWaitMicroseconds(out long waitMicroseconds)
    {
        waitMicroseconds = 0;
        return false;
    }
}

/// <summary>Creates a backend for each device generation (initial start and every device-loss recovery).</summary>
public interface IVideoRenderBackendFactory
{
    /// <summary>
    /// True if the backend caches D3D11 pipeline state on the shared immediate context (ANGLE). The
    /// loop then creates presenters with <see cref="DxgiPresenterOptions.ClearStateOnResize"/> off.
    /// </summary>
    bool CachesDeviceState { get; }

    /// <summary>
    /// Render thread. <paramref name="frameReadyEvent"/> is a kernel auto-reset event that wakes the
    /// loop; it stays valid until the backend is disposed.
    /// </summary>
    IVideoRenderBackend Create(D3D11DeviceManager device, DxgiPresenter presenter, nint frameReadyEvent);
}
