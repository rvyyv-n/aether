using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aether.Core.Interop.Native;

namespace Aether.Core.Interop.Mpv;

/// <summary>
/// Owns an <c>mpv_render_context*</c> and the core reference that keeps its <c>mpv_handle</c> alive.
/// Release frees the render context first, then drops the core reference, which is the order
/// libmpv requires.
/// </summary>
public sealed class MpvRenderContextHandle : SafeHandle
{
    private readonly MpvHandle _core;

    internal MpvRenderContextHandle(nint renderContext, MpvHandle core) : base(IntPtr.Zero, ownsHandle: true)
    {
        _core = core;
        SetHandle(renderContext);
    }

    internal nint CorePointer => _core.DangerousGetHandle();

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        // Normally reached from MpvRenderContext.Dispose on the render thread with the GL context
        // current. From the finalizer no context is current; ANGLE turns the GL calls into no-ops,
        // which leaks GPU objects but still unblocks mpv_terminate_destroy.
        MpvApi.RenderContextFree(handle);
        _core.DangerousRelease();
        return true;
    }
}

/// <summary>
/// libmpv render context (render.h). Creation is API-agnostic (<see cref="Create"/> takes any
/// parameter block); <see cref="CreateOpenGL"/> is the path in use. Mainline libmpv exposes only
/// the <c>opengl</c> and <c>sw</c> render APIs, so Direct3D 11 output goes through ANGLE (ADR-0007).
/// <para>
/// Threading: create, <see cref="Update"/>, <see cref="RenderOpenGL"/>, <see cref="ReportSwap"/> and
/// <see cref="Dispose"/> belong to the render thread, with the GL context current. The update
/// callback runs on arbitrary mpv threads; it only signals a kernel event (<c>SetEvent</c>), so no
/// managed state or delegate is touched there.
/// </para>
/// </summary>
public sealed unsafe class MpvRenderContext : IDisposable
{
    private readonly MpvRenderContextHandle _handle;
    private readonly MpvRenderParamBlock _renderParams;
    private readonly MpvOpenGLFbo* _fbo;
    private readonly int* _flipY;
    private readonly int* _blockForTargetTime;
    private readonly MpvSwSize* _swSize;
    private readonly nuint* _swStride;
    private readonly int _swPointerIndex;
    private nint _ctx;

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvSwSize
    {
        public int Width;
        public int Height;
    }

    private MpvRenderContext(MpvRenderContextHandle handle, string apiType)
    {
        _handle = handle;
        _ctx = handle.DangerousGetHandle();
        ApiType = apiType;

        if (string.Equals(apiType, "sw", StringComparison.Ordinal))
        {
            // Preallocated once for software BGRA frame extraction: width/height, stride and pixel pointer swap in place.
            _renderParams = new MpvRenderParamBlock(paramCapacity: 4, payloadCapacity: 64);
            _swSize = _renderParams.Add(MpvRenderParamType.SwSize, default(MpvSwSize));
            _renderParams.AddString(MpvRenderParamType.SwFormat, "bgra"u8);
            _swStride = _renderParams.Add<nuint>(MpvRenderParamType.SwStride, 0);
            _swPointerIndex = _renderParams.Count;
            _renderParams.AddExternal(MpvRenderParamType.SwPointer, null);
        }
        else
        {
            // Preallocated once: each frame only rewrites the FBO size, flip flag, and blocking mode in place.
            _renderParams = new MpvRenderParamBlock(paramCapacity: 3, payloadCapacity: 64);
            _fbo = _renderParams.Add(MpvRenderParamType.OpenGLFbo, default(MpvOpenGLFbo));
            _flipY = _renderParams.Add(MpvRenderParamType.FlipY, 0);
            _blockForTargetTime = _renderParams.Add(MpvRenderParamType.BlockForTargetTime, 1);
            _swPointerIndex = -1;
        }
    }

    /// <summary><c>MPV_RENDER_API_TYPE_*</c> this context was created with.</summary>
    public string ApiType { get; }

    public bool IsDisposed => _ctx == 0;

    public MpvRenderContextHandle Handle => _handle;

    private nint Ctx => _ctx != 0 ? _ctx : throw new ObjectDisposedException(nameof(MpvRenderContext));

    /// <summary>
    /// <c>mpv_render_context_create</c> with a caller-built parameter block (which must include
    /// <c>MPV_RENDER_PARAM_API_TYPE</c>). The block is only read during the call.
    /// </summary>
    /// <param name="updateEvent">
    /// Kernel event handle signalled by mpv's update callback, or 0 for none. Must outlive the
    /// returned context (libmpv stops calling back once <c>mpv_render_context_free</c> returns).
    /// </param>
    public static MpvRenderContext Create(MpvContext mpv, MpvRenderParamBlock createParams, string apiType, nint updateEvent)
    {
        ArgumentNullException.ThrowIfNull(mpv);
        ArgumentNullException.ThrowIfNull(createParams);

        MpvHandle core = mpv.Handle;
        bool added = false;
        core.DangerousAddRef(ref added);
        MpvRenderContextHandle? handle = null;
        try
        {
            int err = MpvApi.RenderContextCreate(out nint ctx, core.DangerousGetHandle(), createParams.Parameters);
            MpvException.ThrowIfError(err, "mpv_render_context_create");
            if (ctx == 0)
            {
                throw new MpvException((int)MpvError.Generic, "mpv_render_context_create");
            }
            // From here the handle owns both the context and the core reference.
            handle = new MpvRenderContextHandle(ctx, core);
            added = false;

            if (updateEvent != 0)
            {
                MpvApi.RenderContextSetUpdateCallback(ctx, &OnUpdate, updateEvent);
            }
            return new MpvRenderContext(handle, apiType);
        }
        catch
        {
            handle?.Dispose();
            if (added)
            {
                core.DangerousRelease();
            }
            throw;
        }
    }

    /// <summary>
    /// Creates an <c>opengl</c> render context. The GL context (ANGLE) must be current on the
    /// calling thread; mpv resolves GL entry points through <paramref name="getProcAddress"/>.
    /// </summary>
    public static MpvRenderContext CreateOpenGL(MpvContext mpv,
        delegate* unmanaged[Cdecl]<void*, byte*, void*> getProcAddress, void* getProcAddressContext, nint updateEvent)
    {
        if (getProcAddress == null)
        {
            throw new ArgumentNullException(nameof(getProcAddress));
        }

        using var create = new MpvRenderParamBlock(paramCapacity: 3, payloadCapacity: 64);
        create.AddString(MpvRenderParamType.ApiType, "opengl"u8);
        create.Add(MpvRenderParamType.OpenGLInitParams, new MpvOpenGLInitParams
        {
            GetProcAddress = getProcAddress,
            GetProcAddressContext = getProcAddressContext,
        });
        // Advanced control exposes NEXT_FRAME_INFO so the render loop can pace target_time outside the GPU timer.
        create.Add(MpvRenderParamType.AdvancedControl, 1);
        return Create(mpv, create, "opengl", updateEvent);
    }

    /// <summary>
    /// Creates a <c>sw</c> software render context for CPU-backed BGRA frame decoding.
    /// </summary>
    public static MpvRenderContext CreateSoftware(MpvContext mpv, nint updateEvent = 0)
    {
        using var create = new MpvRenderParamBlock(paramCapacity: 1, payloadCapacity: 32);
        create.AddString(MpvRenderParamType.ApiType, "sw"u8);
        return Create(mpv, create, "sw", updateEvent);
    }

    /// <summary><c>mpv_render_context_update</c>: call after the update event fires; render when <see cref="MpvRenderUpdateFlags.Frame"/> is set.</summary>
    public MpvRenderUpdateFlags Update() => (MpvRenderUpdateFlags)MpvApi.RenderContextUpdate(Ctx);

    /// <summary>
    /// Queries <c>MPV_RENDER_PARAM_NEXT_FRAME_INFO</c> on the current frame. Zero allocations.
    /// Returns false if unavailable (e.g. non-advanced-control context).
    /// </summary>
    public bool TryGetNextFrameInfo(out MpvRenderFrameInfo info)
    {
        nint ctx = Ctx;
        MpvRenderFrameInfo local = default;
        var param = new MpvRenderParam
        {
            Type = MpvRenderParamType.NextFrameInfo,
            Data = (nint)(&local),
        };
        if (MpvApi.RenderContextGetInfo(ctx, param) < 0)
        {
            info = default;
            return false;
        }
        info = local;
        return true;
    }

    /// <summary>Current mpv clock in microseconds (<c>mpv_get_time_us</c>). Zero allocations.</summary>
    public long GetTimeMicroseconds()
    {
        _ = Ctx;
        return MpvApi.GetTimeMicroseconds(_handle.CorePointer);
    }

    /// <summary>Current mpv clock in nanoseconds (<c>mpv_get_time_ns</c>, matching <c>mpv_render_frame_info.target_time</c> on libmpv 2.x). Zero allocations.</summary>
    public long GetTimeNanoseconds()
    {
        _ = Ctx;
        return MpvApi.GetTimeNanoseconds(_handle.CorePointer);
    }

    /// <summary>
    /// Renders the current video frame into GL framebuffer <paramref name="fbo"/> (0 = the current
    /// draw surface). No allocation; returns the mpv error code (negative on failure).
    /// </summary>
    public int RenderOpenGL(int fbo, int width, int height, bool flipY, bool blockForTargetTime = true)
    {
        nint ctx = Ctx;
        if (_fbo == null || _flipY == null || _blockForTargetTime == null)
        {
            throw new InvalidOperationException("RenderOpenGL requires an 'opengl' render context.");
        }
        _fbo->Fbo = fbo;
        _fbo->Width = width;
        _fbo->Height = height;
        _fbo->InternalFormat = 0;
        *_flipY = flipY ? 1 : 0;
        *_blockForTargetTime = blockForTargetTime ? 1 : 0;
        return MpvApi.RenderContextRender(ctx, _renderParams.Parameters);
    }

    /// <summary>
    /// Renders the current frame in <c>bgra</c> pixel format into caller-owned memory. No allocation;
    /// returns the mpv error code (negative on failure).
    /// </summary>
    public int RenderSoftware(int width, int height, nuint stride, byte* pixels)
    {
        nint ctx = Ctx;
        if (_swSize == null || _swStride == null || _swPointerIndex < 0)
        {
            throw new InvalidOperationException("RenderSoftware requires a 'sw' render context.");
        }
        if (width <= 0 || height <= 0 || pixels == null)
        {
            return (int)MpvError.InvalidParameter;
        }
        _swSize->Width = width;
        _swSize->Height = height;
        *_swStride = stride;
        _renderParams.Parameters[_swPointerIndex].Data = (nint)pixels;
        return MpvApi.RenderContextRender(ctx, _renderParams.Parameters);
    }

    /// <summary><c>mpv_render_context_report_swap</c>: call right after the frame was presented.</summary>
    public void ReportSwap() => MpvApi.RenderContextReportSwap(Ctx);

    /// <summary>Render thread, GL context current. Frees the render context, then the parameter block.</summary>
    public void Dispose()
    {
        if (_ctx == 0)
        {
            return;
        }
        _ctx = 0;
        _handle.Dispose();
        _renderParams.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUpdate(nint eventHandle) => Kernel32.SetEvent(eventHandle);
}
