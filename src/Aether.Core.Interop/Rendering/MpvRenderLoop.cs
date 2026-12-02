using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.DirectX.Native;
using Aether.Core.Interop.Native;
using Microsoft.Win32.SafeHandles;

namespace Aether.Core.Interop.Rendering;

public sealed class MpvRenderLoopOptions
{
    public D3D11DeviceOptions Device { get; init; } = new();

    /// <summary>Keeps the loop redrawing (without new video frames) while its fade runs. Optional.</summary>
    public BackdropSource? Backdrop { get; init; }

    /// <summary>Swap chain template. Width/Height come from <see cref="MpvRenderLoop.SetTargetSize"/>; ClearStateOnResize from the backend.</summary>
    public DxgiPresenterOptions Presenter { get; init; } = new();

    /// <summary>Present with vsync. Off presents immediately (tearing, when supported).</summary>
    public bool VSync { get; init; } = true;

    /// <summary>Upper bound for one wait (frame-latency object, idle wake). Bounds how long a stop request can go unnoticed.</summary>
    public uint WaitTimeoutMilliseconds { get; init; } = 100;

    /// <summary>First delay before retrying a failed (re)creation; doubles up to <see cref="MaxRetryDelayMilliseconds"/>.</summary>
    public uint RetryDelayMilliseconds { get; init; } = 100;

    public uint MaxRetryDelayMilliseconds { get; init; } = 2000;

    /// <summary>Creates each device generation. Defaults to <see cref="D3D11DeviceManager.Create"/> with <see cref="Device"/>.</summary>
    public Func<D3D11DeviceOptions, D3D11DeviceManager>? DeviceFactory { get; init; }

    /// <summary>Enables opt-in per-frame spike attribution and CPU stage diagnostics (zero hot-path allocations).</summary>
    public bool EnableSpikeDiagnostics { get; init; }
}

/// <summary>Render-thread CPU stage and allocation counters captured when spike diagnostics are enabled.</summary>
public readonly record struct RenderLoopDiagnosticsSnapshot(
    long FramesRendered,
    double CpuMpvAverageMs,
    double CpuMpvMaxMs,
    double CpuFlushAverageMs,
    double CpuFlushMaxMs,
    double CpuPresentAverageMs,
    double CpuPresentMaxMs,
    long SwapChainResizes,
    double CpuResizeMaxMs,
    long BlurTargetAllocations,
    long VideoCacheAllocations,
    long GpuTimerDroppedSlots);

public enum RenderLoopState
{
    NotStarted,
    Running,
    /// <summary>No device stack: waiting to (re)create after a loss or a failure.</summary>
    Recovering,
    Stopped,
}

/// <summary>
/// The dedicated render thread ("Aether.Render"). It owns the whole device stack, device →
/// presenter → backend (ANGLE + mpv render context), creates it on the thread that will use it
/// (EGL contexts are per thread), and runs <c>wait → Render → Present → ReportSwap</c>.
/// <para>
/// Hot path: no managed allocation. Wakes come from two kernel events, one signalled by mpv's
/// update callback through native code only, the other by <see cref="SetTargetSize"/>,
/// <see cref="RequestRedraw"/> and <see cref="Stop"/>.
/// </para>
/// <para>
/// Device loss: <see cref="DxgiPresenter.IsDeviceLost"/> is latched by Present/ResizeBuffers, or by
/// the backend reporting a lost GPU context. The loop then notifies the host, tears the stack down in
/// reverse order and builds a new one; the new swap chain reaches the UI through
/// <see cref="IRenderLoopHost.OnSwapChainCreated"/>. Failed creation retries with backoff.
/// </para>
/// </summary>
public sealed unsafe class MpvRenderLoop : IDisposable
{
    private readonly IVideoRenderBackendFactory _backendFactory;
    private readonly IRenderLoopHost _host;
    private readonly MpvRenderLoopOptions _options;
    private readonly Thread _thread;

    // Kernel events & high-res pacing timer. Raw handles are used on the render thread and in mpv's
    // callback, so they close only once both Dispose has been called and the thread has exited (two votes).
    private readonly SafeWaitHandle _frameEvent;
    private readonly SafeWaitHandle _wakeEvent;
    private readonly SafeWaitHandle _pacingTimer;
    private readonly nint _frameEventRaw;
    private readonly nint _wakeEventRaw;
    private readonly nint _pacingTimerRaw;

    private const long TargetTimeLeadMicroseconds = 1500;
    private const long MaxTargetTimeWaitMicroseconds = 50_000;

    private readonly Lock _sizeLock = new();
    private double _logicalWidth = 1, _logicalHeight = 1;
    private float _scaleX = 1f, _scaleY = 1f;
    private bool _sizePending;
    private long _lastBufferResize;
    private static readonly TimeSpan ResizeInterval = TimeSpan.FromMilliseconds(33);

    private bool SizePending
    {
        get
        {
            lock (_sizeLock)
            {
                return _sizePending;
            }
        }
    }

    private volatile bool _stop;
    private int _redraw;
    private TaskCompletionSource<CapturedVideoFrame?>? _captureRequest;
    private volatile RenderLoopState _state;
    private int _started;
    private int _disposed;
    private int _closeVotes;
    private int _generation;
    private int _deviceLossCount;
    private long _framesPresented;

    // Lock-free GPU & blur pass telemetry read by UI/PerfLog on any thread (zero hot-path allocations).
    private long _lastGpuMsBits = BitConverter.DoubleToInt64Bits(-1.0);
    private long _avgGpuMsBits = BitConverter.DoubleToInt64Bits(-1.0);
    private long _maxGpuMsBits = BitConverter.DoubleToInt64Bits(-1.0);
    private long _gpuSamples;
    private double _prevGenGpuTotalMs;
    private double _prevGenGpuMaxMs;
    private long _prevGenGpuSamples;
    private long _avgBlurMsBits = BitConverter.DoubleToInt64Bits(-1.0);
    private long _blurFrames;
    private double _prevGenBlurTotalMs;
    private long _prevGenBlurFrames;
    private readonly GpuFrameTimeAccumulator _gpuStats;

    // Render-thread opt-in CPU/allocation diagnostics (zero hot-path allocations; read under _diagLock off-hot-path).
    private readonly Lock _diagLock = new();
    private long _diagFrames;
    private double _diagCpuMpvSumMs;
    private double _diagCpuMpvMaxMs;
    private double _diagCpuFlushSumMs;
    private double _diagCpuFlushMaxMs;
    private double _diagCpuPresentSumMs;
    private double _diagCpuPresentMaxMs;
    private long _diagResizeCount;
    private double _diagResizeMaxMs;
    private long _prevGenBlurTargetAllocs;
    private long _prevGenVideoCacheAllocs;
    private long _prevGenTimerDroppedSlots;
    private long _currentGenBlurTargetAllocs;
    private long _currentGenVideoCacheAllocs;
    private long _currentGenTimerDroppedSlots;
    private long _frameIndex;
    private bool _seenVideoFrame;

    // Render-thread state.
    private D3D11DeviceManager? _device;
    private D3D11GpuTimer? _gpuTimer;
    private DxgiPresenter? _presenter;
    private IVideoRenderBackend? _backend;

    /// <param name="backendFactory">Video backend; null clears to black through D3D11 only.</param>
    public MpvRenderLoop(IVideoRenderBackendFactory? backendFactory, IRenderLoopHost host, MpvRenderLoopOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _backendFactory = backendFactory ?? new ClearRenderBackendFactory();
        _host = host;
        _options = options ?? new MpvRenderLoopOptions();
        _gpuStats = new GpuFrameTimeAccumulator(trackSpikes: _options.EnableSpikeDiagnostics);

        _frameEvent = Kernel32.CreateAutoResetEvent();
        _wakeEvent = Kernel32.CreateAutoResetEvent();
        _pacingTimer = Kernel32.CreateHighResolutionTimer();
        _frameEventRaw = _frameEvent.DangerousGetHandle();
        _wakeEventRaw = _wakeEvent.DangerousGetHandle();
        _pacingTimerRaw = _pacingTimer.DangerousGetHandle();
        // Above the decoder: software decoding keeps every core busy, and a render thread queued behind it misses vsync.
        _thread = new Thread(static state => ((MpvRenderLoop)state!).Run())
        {
            IsBackground = true,
            Name = "Aether.Render",
            Priority = ThreadPriority.Highest,
        };
    }

    public RenderLoopState State => _state;

    /// <summary>Device generation: 1 after the first successful start, +1 per recovery.</summary>
    public int Generation => Volatile.Read(ref _generation);

    public int DeviceLossCount => Volatile.Read(ref _deviceLossCount);

    public long FramesPresented => Interlocked.Read(ref _framesPresented);

    /// <summary>Latest smoothed D3D11 GPU frame duration in milliseconds, or -1 when unavailable.</summary>
    public double GpuFrameTimeMilliseconds => BitConverter.Int64BitsToDouble(Volatile.Read(ref _lastGpuMsBits));

    /// <summary>Session-wide average D3D11 GPU frame duration in milliseconds, or -1 when no samples exist.</summary>
    public double AverageGpuFrameTimeMilliseconds => BitConverter.Int64BitsToDouble(Volatile.Read(ref _avgGpuMsBits));

    /// <summary>Session-wide peak D3D11 GPU frame duration in milliseconds, or -1 when no samples exist.</summary>
    public double MaxGpuFrameTimeMilliseconds => BitConverter.Int64BitsToDouble(Volatile.Read(ref _maxGpuMsBits));

    /// <summary>Total completed D3D11 GPU frame timing samples collected in this loop.</summary>
    public long GpuTimingSamples => Volatile.Read(ref _gpuSamples);

    /// <summary>Session-wide average backdrop blur pass CPU duration in milliseconds, or -1 when unused.</summary>
    public double AverageBlurPassMilliseconds => BitConverter.Int64BitsToDouble(Volatile.Read(ref _avgBlurMsBits));

    /// <summary>Total frames where the backdrop blur pass drew at least one card.</summary>
    public long BlurPassFrames => Volatile.Read(ref _blurFrames);

    /// <summary>Snapshot of cold-first-frame and steady-state GPU frame-time percentiles and spike counts.</summary>
    public GpuFrameTimeSnapshot GetGpuFrameTimeSnapshot() => _gpuStats.CreateSnapshot();

    /// <summary>Opt-in spike attribution report (empty unless <see cref="MpvRenderLoopOptions.EnableSpikeDiagnostics"/> was enabled).</summary>
    public GpuSpikeReport GetGpuSpikeReport() => _gpuStats.CreateSpikeReport();

    /// <summary>Opt-in render-thread CPU stage and resource allocation summary.</summary>
    public RenderLoopDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        lock (_diagLock)
        {
            long frames = _diagFrames;
            return new RenderLoopDiagnosticsSnapshot(
                FramesRendered: frames,
                CpuMpvAverageMs: frames > 0 ? _diagCpuMpvSumMs / frames : -1,
                CpuMpvMaxMs: frames > 0 ? _diagCpuMpvMaxMs : -1,
                CpuFlushAverageMs: frames > 0 ? _diagCpuFlushSumMs / frames : -1,
                CpuFlushMaxMs: frames > 0 ? _diagCpuFlushMaxMs : -1,
                CpuPresentAverageMs: frames > 0 ? _diagCpuPresentSumMs / frames : -1,
                CpuPresentMaxMs: frames > 0 ? _diagCpuPresentMaxMs : -1,
                SwapChainResizes: _diagResizeCount,
                CpuResizeMaxMs: _diagResizeCount > 0 ? _diagResizeMaxMs : -1,
                BlurTargetAllocations: _prevGenBlurTargetAllocs + _currentGenBlurTargetAllocs,
                VideoCacheAllocations: _prevGenVideoCacheAllocs + _currentGenVideoCacheAllocs,
                GpuTimerDroppedSlots: _prevGenTimerDroppedSlots + _currentGenTimerDroppedSlots);
        }
    }

    /// <summary>Starts the render thread. Once only.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The render loop was already started.");
        }
        _state = RenderLoopState.Recovering;
        _thread.Start(this);
    }

    /// <summary>
    /// Posts the panel size (DIPs) and composition scale. Any thread, never blocks on the GPU; the
    /// render thread resizes between frames and also uses it for every recreated swap chain.
    /// </summary>
    public void SetTargetSize(double logicalWidth, double logicalHeight, float compositionScaleX, float compositionScaleY)
    {
        lock (_sizeLock)
        {
            _logicalWidth = logicalWidth;
            _logicalHeight = logicalHeight;
            _scaleX = compositionScaleX;
            _scaleY = compositionScaleY;
            _sizePending = true;
        }
        // Stretch the last frame over the new area now, not when the render thread gets round to it.
        Volatile.Read(ref _presenter)?.StretchToTarget(logicalWidth, logicalHeight, compositionScaleX, compositionScaleY);
        Wake();
    }

    /// <summary>Draws one frame even if the backend has nothing new. Any thread.</summary>
    public void RequestRedraw()
    {
        Volatile.Write(ref _redraw, 1);
        Wake();
    }

    /// <summary>
    /// Any thread, on demand: requests one D3D11 back-buffer readback right after the next rendered frame
    /// (including backdrop blur) and before <c>Present</c>. Zero allocations when unused.
    /// </summary>
    public Task<CapturedVideoFrame?> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult<CapturedVideoFrame?>(null);
        }
        var tcs = new TaskCompletionSource<CapturedVideoFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (cancellationToken.CanBeCanceled)
        {
            CancellationTokenRegistration registration = cancellationToken.Register(
                static state =>
                {
                    var (loop, pending) = ((MpvRenderLoop, TaskCompletionSource<CapturedVideoFrame?>))state!;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref loop._captureRequest, null, pending), pending))
                    {
                        pending.TrySetResult(null);
                    }
                },
                (this, tcs));
            _ = tcs.Task.ContinueWith(static (_, reg) => ((CancellationTokenRegistration)reg!).Dispose(), registration, TaskScheduler.Default);
        }
        Interlocked.Exchange(ref _captureRequest, tcs)?.TrySetResult(null);
        RequestRedraw();
        return tcs.Task;
    }

    /// <summary>
    /// Asks the thread to stop and waits up to <paramref name="timeoutMilliseconds"/>. The thread
    /// tears its device stack down itself on the way out, even if this returns false (timeout).
    /// </summary>
    public bool Stop(int timeoutMilliseconds)
    {
        _stop = true;
        CancelPendingCapture();
        Wake();
        if (Volatile.Read(ref _started) == 0 || !_thread.IsAlive)
        {
            _state = RenderLoopState.Stopped;
            return true;
        }
        return _thread.Join(timeoutMilliseconds);
    }

    /// <summary>
    /// Requests stop and returns without waiting, so it is safe on the UI thread. The render thread
    /// tears its stack down on the way out, and the events close once it has exited.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stop = true;
        CancelPendingCapture();
        Wake();
        if (Volatile.Read(ref _started) == 0)
        {
            _state = RenderLoopState.Stopped;
            VoteClose(); // no thread will ever vote
        }
        VoteClose();
    }

    private void VoteClose()
    {
        if (Interlocked.Increment(ref _closeVotes) == 2)
        {
            _frameEvent.Dispose();
            _wakeEvent.Dispose();
            _pacingTimer.Dispose();
        }
    }

    private void Wake()
    {
        // AddRef pins the handle so Dispose on another thread can't close it mid-call.
        bool added = false;
        try
        {
            _wakeEvent.DangerousAddRef(ref added);
            Kernel32.SetEvent(_wakeEventRaw);
        }
        catch (ObjectDisposedException)
        {
            // Disposed: nothing left to wake.
        }
        finally
        {
            if (added)
            {
                _wakeEvent.DangerousRelease();
            }
        }
    }

    private void Run()
    {
        uint retryDelay = _options.RetryDelayMilliseconds;
        bool force = true;
        try
        {
            while (!_stop)
            {
                try
                {
                    if (_backend is null)
                    {
                        if (!TryCreateStack())
                        {
                            WaitForWake(retryDelay);
                            retryDelay = Math.Min(retryDelay * 2, _options.MaxRetryDelayMilliseconds);
                            continue;
                        }
                        retryDelay = _options.RetryDelayMilliseconds;
                        force = true;
                    }

                    if (!force)
                    {
                        WaitForWork();
                    }
                    if (_stop)
                    {
                        break;
                    }

                    bool resized = ApplyPendingSize(out double resizeMs);
                    force |= resized;
                    force |= Interlocked.Exchange(ref _redraw, 0) != 0;

                    DxgiPresenter presenter = _presenter!;
                    IVideoRenderBackend backend = _backend!;
                    // Always poll: mpv requires mpv_render_context_update after every update callback.
                    bool frame = backend.PollFrame();
                    if (presenter.IsDeviceLost)
                    {
                        HandleDeviceLoss();
                        continue;
                    }
                    if (!frame && !force)
                    {
                        backend.TickIdle(Stopwatch.GetTimestamp());
                        continue;
                    }
                    if (frame)
                    {
                        _seenVideoFrame = true;
                        // Wait for mpv's target presentation timestamp BEFORE starting the GPU timer so libmpv
                        // never sleeps inside mpv_render_context_render() and UI wakes can interrupt the wait.
                        if (backend.TryGetNextFrameWaitMicroseconds(out long waitUs) && waitUs > TargetTimeLeadMicroseconds)
                        {
                            WaitForTargetTime(waitUs);
                            if (_stop)
                            {
                                break;
                            }
                            if (SizePending)
                            {
                                bool lateResize = ApplyPendingSize(out double extraResizeMs);
                                resized |= lateResize;
                                resizeMs += extraResizeMs;
                                if (presenter.IsDeviceLost)
                                {
                                    HandleDeviceLoss();
                                    continue;
                                }
                            }
                        }
                    }
                    if (!presenter.WaitForNextFrame(_options.WaitTimeoutMilliseconds))
                    {
                        force = true; // swap chain busy (occluded, minimized): try again next pass
                        continue;
                    }

                    bool shouldTime = !backend.RequiresVideoFrameForTiming || _seenVideoFrame;
                    bool timing = shouldTime && _gpuTimer?.TryBeginFrame() == true;
                    bool rendered = backend.Render(presenter.PixelWidth, presenter.PixelHeight);
                    long frameIdx = ++_frameIndex;
                    if (timing)
                    {
                        if (_options.EnableSpikeDiagnostics)
                        {
                            GpuFrameFlags flags = backend.LastFrameFlags;
                            if (frame) flags |= GpuFrameFlags.NewVideoFrame;
                            if (resized) flags |= GpuFrameFlags.SwapChainResized;
                            if (Volatile.Read(ref _captureRequest) is not null) flags |= GpuFrameFlags.CaptureReadback;
                            var telemetry = new GpuFrameTelemetry(
                                frameIdx,
                                flags,
                                backend.LastCpuMpvMilliseconds,
                                backend.LastCpuBlurMilliseconds,
                                backend.LastCpuFlushMilliseconds,
                                resizeMs,
                                backend.LastBlurCardCount);
                            _gpuTimer!.EndFrame(in telemetry);
                        }
                        else
                        {
                            _gpuTimer!.EndFrame();
                        }
                    }
                    PublishTelemetry(backend);

                    if (!rendered)
                    {
                        presenter.ReportDeviceLost(DxNative.DXGI_ERROR_DEVICE_REMOVED);
                        CancelPendingCapture();
                    }
                    else
                    {
                        if (Volatile.Read(ref _captureRequest) is not null)
                        {
                            FulfillCaptureRequest(presenter);
                        }
                        long presentStart = _options.EnableSpikeDiagnostics ? Stopwatch.GetTimestamp() : 0;
                        PresentResult presentResult = presenter.Present(_options.VSync);
                        if (_options.EnableSpikeDiagnostics)
                        {
                            RecordFrameDiagnostics(backend, Stopwatch.GetElapsedTime(presentStart).TotalMilliseconds, resized, resizeMs);
                        }
                        if (presentResult != PresentResult.DeviceLost)
                        {
                            // A redraw without a new video frame (backdrop fade, resize) must not tell mpv a video frame was shown.
                            if (frame)
                            {
                                backend.ReportSwap();
                            }
                            Interlocked.Increment(ref _framesPresented);
                            force = _options.Backdrop?.NeedsFrame == true;
                            if (!SizePending)
                            {
                                presenter.EndStretch();
                            }
                        }
                    }

                    if (presenter.IsDeviceLost)
                    {
                        HandleDeviceLoss();
                    }
                }
                catch (Exception ex)
                {
                    Report(ex);
                    DestroyStack();
                    _state = RenderLoopState.Recovering;
                    WaitForWake(retryDelay);
                    retryDelay = Math.Min(retryDelay * 2, _options.MaxRetryDelayMilliseconds);
                }
            }
        }
        finally
        {
            CancelPendingCapture();
            DestroyStack();
            _state = RenderLoopState.Stopped;
            VoteClose();
        }
    }

    private void FulfillCaptureRequest(DxgiPresenter presenter)
    {
        TaskCompletionSource<CapturedVideoFrame?>? pending = Interlocked.Exchange(ref _captureRequest, null);
        if (pending is null)
        {
            return;
        }
        CapturedVideoFrame? frame = presenter.TryCopyBackBufferBgra(out CapturedVideoFrame? captured) ? captured : null;
        pending.TrySetResult(frame);
    }

    private void CancelPendingCapture() =>
        Interlocked.Exchange(ref _captureRequest, null)?.TrySetResult(null);

    /// <summary>Waits for an mpv frame, a wake request, or the timeout. No allocation.</summary>
    private void WaitForWork()
    {
        nint* handles = stackalloc nint[2];
        handles[0] = _frameEventRaw;
        handles[1] = _wakeEventRaw;
        uint result = Kernel32.WaitForMultipleObjectsEx(2, handles, 0, _options.WaitTimeoutMilliseconds, 0);
        if (result == Kernel32.WAIT_FAILED)
        {
            throw new System.ComponentModel.Win32Exception();
        }
    }

    private void WaitForWake(uint milliseconds)
    {
        nint wake = _wakeEventRaw;
        uint result = Kernel32.WaitForMultipleObjectsEx(1, &wake, 0, milliseconds, 0);
        if (result == Kernel32.WAIT_FAILED)
        {
            throw new System.ComponentModel.Win32Exception();
        }
    }

    /// <summary>Sub-millisecond wait until <paramref name="waitMicroseconds"/> minus lead margin; interruptible by <see cref="Wake"/>. Zero allocations.</summary>
    private void WaitForTargetTime(long waitMicroseconds)
    {
        long delayUs = Math.Min(waitMicroseconds - TargetTimeLeadMicroseconds, MaxTargetTimeWaitMicroseconds);
        if (delayUs <= 0)
        {
            return;
        }
        long dueTime = -delayUs * 10L; // relative time in 100 ns intervals
        if (Kernel32.SetWaitableTimer(_pacingTimerRaw, &dueTime, 0, 0, 0, 0) == 0)
        {
            return;
        }
        nint* handles = stackalloc nint[2];
        handles[0] = _pacingTimerRaw;
        handles[1] = _wakeEventRaw;
        uint result = Kernel32.WaitForMultipleObjectsEx(2, handles, 0, _options.WaitTimeoutMilliseconds, 0);
        if (result == Kernel32.WAIT_FAILED)
        {
            throw new System.ComponentModel.Win32Exception();
        }
    }

    /// <summary>Applies a posted size. True if the swap chain changed (a redraw is needed).</summary>
    private bool ApplyPendingSize(out double resizeMs)
    {
        resizeMs = 0;
        double w, h;
        float sx, sy;
        DxgiPresenter presenter = _presenter!;
        lock (_sizeLock)
        {
            if (!_sizePending)
            {
                return false;
            }
            w = _logicalWidth;
            h = _logicalHeight;
            sx = _scaleX;
            sy = _scaleY;

            // During a drag, reallocating the buffers on every step costs more than a frame. Keep the
            // stretched picture and redraw (paced by vsync) until the interval has passed; the last size always lands.
            SwapChainTargetSize wanted = DxgiPresenter.ComputeTargetSize(w, h, sx, sy);
            bool bufferChange = wanted.Width != presenter.PixelWidth || wanted.Height != presenter.PixelHeight;
            if (bufferChange && Stopwatch.GetElapsedTime(_lastBufferResize) < ResizeInterval)
            {
                return true;
            }
            _sizePending = false;
            if (bufferChange)
            {
                _lastBufferResize = Stopwatch.GetTimestamp();
            }
        }

        presenter.SetTargetSize(w, h, sx, sy);
        SwapChainTargetSize size = DxgiPresenter.ComputeTargetSize(w, h, sx, sy);
        if (size.Width == presenter.PixelWidth && size.Height == presenter.PixelHeight)
        {
            return presenter.ApplyPendingResize(); // scale only: matrix transform, buffers untouched
        }

        long resizeStart = _options.EnableSpikeDiagnostics ? Stopwatch.GetTimestamp() : 0;
        _backend!.ReleaseBackBuffer();
        bool changed = presenter.ApplyPendingResize();
        if (!presenter.IsDeviceLost)
        {
            _backend.AcquireBackBuffer();
        }
        if (_options.EnableSpikeDiagnostics && changed)
        {
            resizeMs = Stopwatch.GetElapsedTime(resizeStart).TotalMilliseconds;
        }
        return changed;
    }

    private bool TryCreateStack()
    {
        D3D11DeviceManager? device = null;
        D3D11GpuTimer? gpuTimer = null;
        DxgiPresenter? presenter = null;
        IVideoRenderBackend? backend = null;
        try
        {
            device = _options.DeviceFactory?.Invoke(_options.Device) ?? D3D11DeviceManager.Create(_options.Device);
            gpuTimer = D3D11GpuTimer.TryCreate(device, _gpuStats);

            double w, h;
            float sx, sy;
            lock (_sizeLock)
            {
                w = _logicalWidth;
                h = _logicalHeight;
                sx = _scaleX;
                sy = _scaleY;
                _sizePending = false;
            }
            SwapChainTargetSize size = DxgiPresenter.ComputeTargetSize(w, h, sx, sy);
            DxgiPresenterOptions template = _options.Presenter;
            presenter = new DxgiPresenter(device, new DxgiPresenterOptions
            {
                Width = size.Width,
                Height = size.Height,
                BufferCount = template.BufferCount,
                Format = template.Format,
                AlphaMode = template.AlphaMode,
                AllowTearing = template.AllowTearing,
                MaximumFrameLatency = template.MaximumFrameLatency,
                ClearStateOnResize = !_backendFactory.CachesDeviceState,
            });
            // Same pixel size, so this only queues the inverse-scale matrix: no buffer is touched.
            presenter.SetTargetSize(w, h, sx, sy);
            presenter.ApplyPendingResize();

            backend = _backendFactory.Create(device, presenter, _frameEventRaw);
        }
        catch (Exception ex)
        {
            DisposeQuietly(backend);
            DisposeQuietly(presenter);
            DisposeQuietly(gpuTimer);
            DisposeQuietly(device);
            _state = RenderLoopState.Recovering;
            Report(ex);
            return false;
        }

        int generation = Interlocked.Increment(ref _generation);
        _device = device;
        _gpuTimer = gpuTimer;
        Volatile.Write(ref _presenter, presenter);
        _backend = backend;
        _state = RenderLoopState.Running;

        var handoff = new SwapChainHandoff(presenter.SwapChainPointer, generation);
        try
        {
            _host.OnSwapChainCreated(handoff);
        }
        catch (Exception ex)
        {
            // Ownership already passed; the host may have queued it. Its finalizer is the backstop.
            Report(ex);
        }
        return true;
    }

    private void HandleDeviceLoss()
    {
        int reason = _presenter?.DeviceLostReason ?? DxNative.DXGI_ERROR_DEVICE_REMOVED;
        Interlocked.Increment(ref _deviceLossCount);
        _state = RenderLoopState.Recovering;
        DestroyStack();
        try
        {
            _host.OnDeviceLost(reason, Volatile.Read(ref _generation));
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    /// <summary>Reverse creation order: backend (frees the mpv render context), presenter, gpuTimer, device.</summary>
    private void DestroyStack()
    {
        IVideoRenderBackend? backend = _backend;
        DxgiPresenter? presenter = _presenter;
        D3D11GpuTimer? gpuTimer = _gpuTimer;
        D3D11DeviceManager? device = _device;

        if (gpuTimer is not null)
        {
            gpuTimer.PollCompleted();
            long samples = gpuTimer.SampleCount;
            if (samples > 0)
            {
                _prevGenGpuTotalMs += gpuTimer.TotalFrameMilliseconds;
                _prevGenGpuMaxMs = _prevGenGpuSamples > 0
                    ? Math.Max(_prevGenGpuMaxMs, gpuTimer.MaxFrameMilliseconds)
                    : gpuTimer.MaxFrameMilliseconds;
                _prevGenGpuSamples += samples;
            }
            lock (_diagLock)
            {
                _prevGenTimerDroppedSlots += gpuTimer.DroppedSlotCount;
                _currentGenTimerDroppedSlots = 0;
            }
            Volatile.Write(ref _lastGpuMsBits, BitConverter.DoubleToInt64Bits(-1.0));
        }
        if (backend is not null)
        {
            long blurFrames = backend.BlurPassFrames;
            double blurAvg = backend.AverageBlurPassMilliseconds;
            if (blurFrames > 0 && blurAvg >= 0)
            {
                _prevGenBlurTotalMs += blurAvg * blurFrames;
                _prevGenBlurFrames += blurFrames;
            }
            lock (_diagLock)
            {
                _prevGenBlurTargetAllocs += backend.BlurTargetAllocations;
                _prevGenVideoCacheAllocs += backend.VideoCacheAllocations;
                _currentGenBlurTargetAllocs = 0;
                _currentGenVideoCacheAllocs = 0;
            }
        }

        _backend = null;
        Volatile.Write(ref _presenter, null);
        _gpuTimer = null;
        _device = null;
        DisposeQuietly(backend);
        DisposeQuietly(presenter);
        DisposeQuietly(gpuTimer);
        DisposeQuietly(device);
    }

    private void RecordFrameDiagnostics(IVideoRenderBackend backend, double presentMs, bool resized, double resizeMs)
    {
        double mpvMs = backend.LastCpuMpvMilliseconds;
        double flushMs = backend.LastCpuFlushMilliseconds;
        lock (_diagLock)
        {
            _diagFrames++;
            _diagCpuMpvSumMs += mpvMs;
            if (mpvMs > _diagCpuMpvMaxMs) _diagCpuMpvMaxMs = mpvMs;
            _diagCpuFlushSumMs += flushMs;
            if (flushMs > _diagCpuFlushMaxMs) _diagCpuFlushMaxMs = flushMs;
            _diagCpuPresentSumMs += presentMs;
            if (presentMs > _diagCpuPresentMaxMs) _diagCpuPresentMaxMs = presentMs;
            if (resized)
            {
                _diagResizeCount++;
                if (resizeMs > _diagResizeMaxMs) _diagResizeMaxMs = resizeMs;
            }
            _currentGenBlurTargetAllocs = backend.BlurTargetAllocations;
            _currentGenVideoCacheAllocs = backend.VideoCacheAllocations;
            _currentGenTimerDroppedSlots = _gpuTimer?.DroppedSlotCount ?? 0;
        }
    }

    private void PublishTelemetry(IVideoRenderBackend backend)
    {
        if (_gpuTimer is { } timer)
        {
            long genSamples = timer.SampleCount;
            long totalSamples = _prevGenGpuSamples + genSamples;
            if (totalSamples > 0)
            {
                double totalMs = _prevGenGpuTotalMs + (genSamples > 0 ? timer.TotalFrameMilliseconds : 0);
                double maxMs = _prevGenGpuSamples > 0
                    ? (genSamples > 0 ? Math.Max(_prevGenGpuMaxMs, timer.MaxFrameMilliseconds) : _prevGenGpuMaxMs)
                    : timer.MaxFrameMilliseconds;
                Volatile.Write(ref _lastGpuMsBits, BitConverter.DoubleToInt64Bits(timer.LastFrameMilliseconds));
                Volatile.Write(ref _avgGpuMsBits, BitConverter.DoubleToInt64Bits(totalMs / totalSamples));
                Volatile.Write(ref _maxGpuMsBits, BitConverter.DoubleToInt64Bits(maxMs));
                Volatile.Write(ref _gpuSamples, totalSamples);
            }
        }

        long genBlurFrames = backend.BlurPassFrames;
        long totalBlurFrames = _prevGenBlurFrames + genBlurFrames;
        if (totalBlurFrames > 0)
        {
            double genBlurAvg = backend.AverageBlurPassMilliseconds;
            double totalBlurMs = _prevGenBlurTotalMs + (genBlurFrames > 0 && genBlurAvg >= 0 ? genBlurAvg * genBlurFrames : 0);
            Volatile.Write(ref _avgBlurMsBits, BitConverter.DoubleToInt64Bits(totalBlurMs / totalBlurFrames));
            Volatile.Write(ref _blurFrames, totalBlurFrames);
        }
    }

    private void DisposeQuietly(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Report(Exception ex)
    {
        try
        {
            _host.OnFault(ex);
        }
        catch
        {
            // A throwing host must not take the render thread down.
        }
    }
}
