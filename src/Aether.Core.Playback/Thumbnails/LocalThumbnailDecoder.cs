using System.Diagnostics;
using System.Globalization;
using Aether.Core.Interop.Mpv;
using Microsoft.Win32.SafeHandles;

namespace Aether.Core.Playback.Thumbnails;

/// <summary>
/// Decodes hover-preview frames for local media files on a single lazy headless libmpv core
/// (<c>vo=libmpv</c> + <c>sw</c> renderer). Never allocates or initializes native handles until the
/// first frame is requested, and promptly disposes its native mpv/render handles on <see cref="Reset"/>
/// or after <see cref="IdleTimeout"/> without requests so a second libmpv core never lingers in RAM.
/// </summary>
public sealed unsafe class LocalThumbnailDecoder : IDisposable
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(20);
    public const int DefaultCacheCapacity = 64;

    private readonly Action<string, int, ThumbnailFrame> _onFrameDecoded;
    private readonly ThumbnailLruCache<(string Path, int Bucket), ThumbnailFrame> _cache;
    private readonly TimeSpan _idleTimeout;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wakeSignal = new(false);
    private readonly AutoResetEvent _renderSignal = new(false);

    private Thread? _worker;
    private int _engineActive;
    private int _disposedFlag;
    private long _requestVersion;
    private bool _disposed;
    private bool _resetRequested;
    private DecodeRequest? _pending;

    private volatile MpvContext? _mpv;
    private MpvRenderContext? _render;
    private string? _loadedPath;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _unappliedRotate;
    private byte[] _scratch = [];

    private sealed record DecodeRequest(string Path, int Bucket, double TargetSeconds, long Version);

    public LocalThumbnailDecoder(
        Action<string, int, ThumbnailFrame> onFrameDecoded,
        int cacheCapacity = DefaultCacheCapacity,
        TimeSpan? idleTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(onFrameDecoded);
        if (idleTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), "Idle timeout must be positive.");
        }
        _onFrameDecoded = onFrameDecoded;
        _cache = new ThumbnailLruCache<(string, int), ThumbnailFrame>(cacheCapacity);
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
    }

    public TimeSpan IdleTimeout => _idleTimeout;

    /// <summary>True while the headless libmpv core and software render context are live in native memory.</summary>
    public bool IsEngineActive => Volatile.Read(ref _engineActive) != 0;

    /// <summary>True while the background decoder thread is active.</summary>
    public bool IsWorkerRunning
    {
        get
        {
            lock (_gate)
            {
                return _worker is not null;
            }
        }
    }

    public bool TryGetCached(string path, int bucket, out ThumbnailFrame frame) =>
        _cache.TryGet((path, bucket), out frame);

    /// <summary>Evicts all cached BGRA thumbnail frames to reclaim managed pixel memory.</summary>
    public void ClearCache() => _cache.Clear();

    /// <summary>Queues a latest-wins background decode for <paramref name="path"/> at <paramref name="targetSeconds"/>.</summary>
    public void Request(string path, int bucket, double targetSeconds)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (_cache.TryGet((path, bucket), out ThumbnailFrame? cached))
        {
            CancelPending();
            if (Volatile.Read(ref _disposedFlag) == 0)
            {
                _onFrameDecoded(path, bucket, cached);
            }
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            long version = Interlocked.Increment(ref _requestVersion);
            _resetRequested = false;
            _pending = new DecodeRequest(path, bucket, Math.Max(0, targetSeconds), version);
            if (_worker is null)
            {
                StartWorkerLocked();
            }
            InterruptWorkerLocked();
        }
    }

    private void StartWorkerLocked()
    {
        _worker = new Thread(WorkerLoop)
        {
            Name = "Aether.ThumbnailDecoder",
            IsBackground = true,
        };
        _worker.Start();
    }

    /// <summary>Aborts any in-flight or queued decode immediately without tearing down the warm headless core.</summary>
    public void CancelPending()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            Interlocked.Increment(ref _requestVersion);
            _pending = null;
            if (_worker is not null)
            {
                InterruptWorkerLocked();
            }
        }
    }

    /// <summary>Cancels any queued work and immediately disposes the headless mpv core and worker thread until the next request.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            Interlocked.Increment(ref _requestVersion);
            _pending = null;
            if (_worker is not null)
            {
                _resetRequested = true;
                InterruptWorkerLocked();
            }
        }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Volatile.Write(ref _disposedFlag, 1);
            Interlocked.Increment(ref _requestVersion);
            _pending = null;
            worker = _worker;
            InterruptWorkerLocked();
        }

        bool exited = worker is null || worker.Join(TimeSpan.FromSeconds(5));
        _cache.Clear();
        if (exited)
        {
            _wakeSignal.Dispose();
            _renderSignal.Dispose();
        }
    }

    private void InterruptWorkerLocked()
    {
        _wakeSignal.Set();
        _renderSignal.Set();
        _mpv?.Wakeup();
    }

    private void WorkerLoop()
    {
        long idleSince = 0;
        try
        {
            while (true)
            {
                DecodeRequest? request;
                bool reset;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    reset = _resetRequested;
                    _resetRequested = false;
                    request = _pending;
                    _pending = null;
                }

                if (reset)
                {
                    ReleaseEngine();
                    if (request is null)
                    {
                        lock (_gate)
                        {
                            if (_disposed || (_pending is null && !_resetRequested))
                            {
                                return;
                            }
                        }
                        continue;
                    }
                }

                if (request is null)
                {
                    DrainEvents(0);
                    if (idleSince == 0)
                    {
                        idleSince = Stopwatch.GetTimestamp();
                    }
                    TimeSpan remaining = _idleTimeout - Stopwatch.GetElapsedTime(idleSince);
                    if (remaining <= TimeSpan.Zero)
                    {
                        bool shouldRelease;
                        lock (_gate)
                        {
                            shouldRelease = _disposed || (_pending is null && !_resetRequested);
                        }
                        if (shouldRelease)
                        {
                            ReleaseEngine();
                            lock (_gate)
                            {
                                if (_disposed || (_pending is null && !_resetRequested))
                                {
                                    return;
                                }
                            }
                        }
                        continue;
                    }
                    int waitMs = (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, 500);
                    _wakeSignal.WaitOne(waitMs);
                    continue;
                }

                idleSince = 0;
                if (!EnsureEngine())
                {
                    return;
                }

                ProcessRequest(request);
            }
        }
        finally
        {
            // Keep _worker non-null throughout ReleaseEngine() so concurrent Request() cannot spawn a
            // second worker touching native handles mid-teardown and Dispose() always joins before freeing signals.
            ReleaseEngine();
            lock (_gate)
            {
                if (ReferenceEquals(_worker, Thread.CurrentThread))
                {
                    _worker = null;
                    if (!_disposed && _pending is not null)
                    {
                        StartWorkerLocked();
                    }
                }
            }
        }
    }

    private bool EnsureEngine()
    {
        if (_mpv is not null && _render is not null)
        {
            return true;
        }

        try
        {
            var options = new MpvContextOptions
            {
                HardwareDecoder = "no",
                DemuxerMaxBytes = "4MiB",
                BackBufferSize = "1MiB",
                DecoderThreads = 2,
                HwdecExtraFrames = 0,
                VideoLatencyHacks = false,
                AdditionalOptions =
                [
                    new("ao", "null"),
                    new("aid", "no"),
                    new("sid", "no"),
                    new("pause", "yes"),
                    new("vd-lavc-fast", "yes"),
                    new("vd-lavc-skiploopfilter", "all"),
                    new("hr-seek", "no"),
                    new("cache", "no"),
                    new("ytdl", "no"),
                    new("sub-auto", "no"),
                    new("audio-display", "no"),
                    new("keepaspect", "yes"),
                    new("sws-scaler", "fast-bilinear"),
                ],
            };

            _mpv = MpvContext.Create(options);
            SafeWaitHandle renderHandle = _renderSignal.SafeWaitHandle;
            _render = MpvRenderContext.CreateSoftware(_mpv, renderHandle.DangerousGetHandle());
            Volatile.Write(ref _engineActive, 1);
            return true;
        }
        catch
        {
            ReleaseEngine();
            return false;
        }
    }

    private void ReleaseEngine()
    {
        // Required release order: free mpv_render_context strictly before MpvContext.
        _render?.Dispose();
        _render = null;
        _mpv?.Dispose();
        _mpv = null;
        _loadedPath = null;
        _sourceWidth = 0;
        _sourceHeight = 0;
        _unappliedRotate = 0;
        _scratch = [];
        Volatile.Write(ref _engineActive, 0);
    }

    private void ProcessRequest(DecodeRequest request)
    {
        if (_mpv is not { } mpv || _render is not { } render || IsSuperseded(request.Version))
        {
            return;
        }

        if (_cache.TryGet((request.Path, request.Bucket), out ThumbnailFrame? cached))
        {
            if (!IsSuperseded(request.Version))
            {
                _onFrameDecoded(request.Path, request.Bucket, cached);
            }
            return;
        }

        try
        {
            if (!string.Equals(_loadedPath, request.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (!LoadFile(mpv, request.Path, request.Version))
                {
                    return;
                }
            }

            if (IsSuperseded(request.Version))
            {
                return;
            }

            DrainEvents(0);
            _ = render.Update();
            _renderSignal.Reset();
            mpv.Command("seek", request.TargetSeconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute+keyframes");

            if (!WaitForSeekFrame(mpv, render, request.Version) || IsSuperseded(request.Version))
            {
                return;
            }

            (int width, int height) = ThumbnailTiming.FitThumbnailSize(_sourceWidth, _sourceHeight);
            // libmpv's software renderer does not apply display-matrix 90°/270° rotation itself; when
            // video-out-params/rotate reports an unapplied quarter-turn, render into the pre-rotation dimensions
            // and rotate the tiny BGRA thumbnail in-memory so portrait clips produce upright portrait previews.
            int unappliedRotate = _unappliedRotate;
            bool quarterTurn = unappliedRotate is 90 or 270;
            int renderWidth = quarterTurn ? height : width;
            int renderHeight = quarterTurn ? width : height;
            int stride = renderWidth * 4;
            int totalBytes = stride * renderHeight;
            if (_scratch.Length < totalBytes)
            {
                _scratch = new byte[totalBytes];
            }

            int err;
            fixed (byte* ptr = _scratch)
            {
                err = render.RenderSoftware(renderWidth, renderHeight, (nuint)stride, ptr);
            }
            if (err < 0 || IsSuperseded(request.Version))
            {
                return;
            }

            byte[] frameBytes = new byte[totalBytes];
            if (quarterTurn)
            {
                RotateBgra(_scratch, renderWidth, renderHeight, frameBytes, unappliedRotate);
            }
            else
            {
                Buffer.BlockCopy(_scratch, 0, frameBytes, 0, totalBytes);
            }
            if (frameBytes.Length >= 4 && frameBytes[3] == 0)
            {
                for (int i = 3; i < frameBytes.Length; i += 4)
                {
                    frameBytes[i] = 0xFF;
                }
            }

            var frame = new ThumbnailFrame(width, height, frameBytes);
            _cache.Set((request.Path, request.Bucket), frame);

            if (!IsSuperseded(request.Version))
            {
                _onFrameDecoded(request.Path, request.Bucket, frame);
            }
        }
        catch (Exception ex) when (ex is MpvException or ObjectDisposedException)
        {
        }
    }

    private bool LoadFile(MpvContext mpv, string path, long version)
    {
        _loadedPath = null;
        _sourceWidth = 0;
        _sourceHeight = 0;
        if (ShouldAbortLoad(path))
        {
            return false;
        }
        DrainEvents(0);
        mpv.Command("loadfile", MediaPaths.ToNativePath(path), "replace");

        long deadline = Environment.TickCount64 + 5000;
        bool sawStartFile = false;
        bool loaded = false;
        while (Environment.TickCount64 < deadline && !ShouldAbortLoad(path))
        {
            MpvEventId ev = PollNextEvent(mpv, 0.02);
            if (ev == MpvEventId.StartFile)
            {
                sawStartFile = true;
                continue;
            }
            if (ev == MpvEventId.FileLoaded)
            {
                loaded = true;
                break;
            }
            if (ev == MpvEventId.Shutdown)
            {
                return false;
            }
            if (ev == MpvEventId.EndFile && sawStartFile)
            {
                return false;
            }
        }

        if (!loaded || ShouldAbortLoad(path))
        {
            return false;
        }

        ReadSourceDimensions(mpv);
        if (_sourceWidth <= 0 || _sourceHeight <= 0)
        {
            string? videoFormat = mpv.GetPropertyString("video-format");
            if (string.IsNullOrEmpty(videoFormat))
            {
                // Audio-only media: no video track to thumbnail.
                return false;
            }
        }

        _loadedPath = path;
        return !IsSuperseded(version);
    }

    /// <summary>
    /// While opening a file, keep loading if newer hover requests target the same file so rapid mouse sweeps
    /// don't repeatedly tear down and reopen the demuxer; only abort on dispose, reset, or a different file.
    /// </summary>
    private bool ShouldAbortLoad(string path)
    {
        lock (_gate)
        {
            if (_disposed || _resetRequested)
            {
                return true;
            }
            return _pending is not null && !string.Equals(_pending.Path, path, StringComparison.OrdinalIgnoreCase);
        }
    }

    private bool WaitForSeekFrame(MpvContext mpv, MpvRenderContext render, long version)
    {
        long restartDeadline = Environment.TickCount64 + 2000;
        bool sawSeek = false;
        bool restarted = false;

        while (Environment.TickCount64 < restartDeadline && !IsSuperseded(version))
        {
            MpvEventId ev = PollNextEvent(mpv, 0.015);
            if (ev == MpvEventId.Seek)
            {
                sawSeek = true;
                continue;
            }
            if (sawSeek && ev == MpvEventId.PlaybackRestart)
            {
                restarted = true;
                break;
            }
            if (ev is MpvEventId.EndFile or MpvEventId.Shutdown)
            {
                return false;
            }
        }

        if (!restarted || IsSuperseded(version))
        {
            return false;
        }

        ReadSourceDimensions(mpv);

        long frameDeadline = Environment.TickCount64 + 600;
        while (Environment.TickCount64 < frameDeadline && !IsSuperseded(version))
        {
            if ((render.Update() & MpvRenderUpdateFlags.Frame) != 0)
            {
                ReadSourceDimensions(mpv);
                return !IsSuperseded(version);
            }
            DrainEvents(0);
            _renderSignal.WaitOne(15);
        }

        ReadSourceDimensions(mpv);
        return !IsSuperseded(version);
    }

    private void ReadSourceDimensions(MpvContext mpv)
    {
        int outRotate = ParseRotation(mpv.GetPropertyString("video-out-params/rotate")) ?? 0;
        _unappliedRotate = outRotate is 90 or 270 ? outRotate : 0;

        int? dw = ParseDimension(mpv.GetPropertyString("video-out-params/dw")) ?? ParseDimension(mpv.GetPropertyString("dwidth"));
        int? dh = ParseDimension(mpv.GetPropertyString("video-out-params/dh")) ?? ParseDimension(mpv.GetPropertyString("dheight"));
        if (dw is > 0 && dh is > 0)
        {
            if (_unappliedRotate is 90 or 270)
            {
                // mpv's sw VO reports unrotated video-out-params; swap unconditionally on quarter-turns
                // so both landscape-to-portrait and portrait-to-landscape clips target the rotated aspect.
                _sourceWidth = dh.Value;
                _sourceHeight = dw.Value;
            }
            else
            {
                _sourceWidth = dw.Value;
                _sourceHeight = dh.Value;
            }
            return;
        }

        int? w = ParseDimension(mpv.GetPropertyString("width"));
        int? h = ParseDimension(mpv.GetPropertyString("height"));
        if (w is > 0 && h is > 0)
        {
            int? rotate = ParseRotation(mpv.GetPropertyString("video-params/rotate")) ?? outRotate;
            if (rotate is 90 or 270)
            {
                _unappliedRotate = rotate.Value;
                _sourceWidth = h.Value;
                _sourceHeight = w.Value;
            }
            else
            {
                _sourceWidth = w.Value;
                _sourceHeight = h.Value;
            }
        }
    }

    private static void RotateBgra(byte[] src, int srcW, int srcH, byte[] dst, int clockwiseDegrees)
    {
        int dstW = srcH;
        for (int y = 0; y < srcH; y++)
        {
            int srcRow = y * srcW;
            for (int x = 0; x < srcW; x++)
            {
                (int dx, int dy) = clockwiseDegrees == 90
                    ? (srcH - 1 - y, x)
                    : (y, srcW - 1 - x);
                int s = (srcRow + x) * 4;
                int d = (dy * dstW + dx) * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = src[s + 3];
            }
        }
    }

    private static int? ParseRotation(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int deg)
            ? ((deg % 360) + 360) % 360
            : null;

    private static int? ParseDimension(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : null;

    private bool IsSuperseded(long version) =>
        Volatile.Read(ref _disposedFlag) != 0 || Volatile.Read(ref _requestVersion) != version;

    private void DrainEvents(double timeoutSeconds)
    {
        if (_mpv is not { } mpv)
        {
            return;
        }

        int budget = 32;
        while (budget-- > 0)
        {
            MpvEventId id = PollNextEvent(mpv, timeoutSeconds);
            timeoutSeconds = 0;
            if (id == MpvEventId.None || id == MpvEventId.Shutdown)
            {
                break;
            }
        }
    }

    private static MpvEventId PollNextEvent(MpvContext mpv, double timeoutSeconds)
    {
        bool added = false;
        MpvHandle handle = mpv.Handle;
        try
        {
            handle.DangerousAddRef(ref added);
            MpvEvent* ev = MpvApi.WaitEvent(handle.DangerousGetHandle(), timeoutSeconds);
            return ev == null ? MpvEventId.None : (MpvEventId)ev->EventId;
        }
        catch (ObjectDisposedException)
        {
            return MpvEventId.Shutdown;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }
}
