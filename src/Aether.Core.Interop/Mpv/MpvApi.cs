using System;
using System.Runtime.InteropServices;

namespace Aether.Core.Interop.Mpv;

public static unsafe partial class MpvApi
{
    private const string LibMpv = NativeLibraries.LibMpv;

    static MpvApi() => NativeLibraries.EnsureResolver();

    [LibraryImport(LibMpv, EntryPoint = "mpv_client_api_version")]
    public static partial ulong ClientApiVersion();

    [LibraryImport(LibMpv, EntryPoint = "mpv_get_time_us")]
    public static partial long GetTimeMicroseconds(IntPtr handle);

    [LibraryImport(LibMpv, EntryPoint = "mpv_get_time_ns")]
    public static partial long GetTimeNanoseconds(IntPtr handle);

    /// <summary>Static string for an <c>mpv_error</c> code; never freed.</summary>
    [LibraryImport(LibMpv, EntryPoint = "mpv_error_string")]
    public static partial byte* ErrorString(int error);

    [LibraryImport(LibMpv, EntryPoint = "mpv_create")]
    public static partial IntPtr Create();

    [LibraryImport(LibMpv, EntryPoint = "mpv_initialize")]
    public static partial int Initialize(IntPtr handle);

    [LibraryImport(LibMpv, EntryPoint = "mpv_destroy")]
    public static partial void Destroy(IntPtr handle);

    [LibraryImport(LibMpv, EntryPoint = "mpv_terminate_destroy")]
    public static partial void TerminateDestroy(IntPtr handle);

    [LibraryImport(LibMpv, EntryPoint = "mpv_command")]
    public static partial int Command(IntPtr handle, byte** args);

    [LibraryImport(LibMpv, EntryPoint = "mpv_command_async")]
    public static partial int CommandAsync(IntPtr handle, ulong replyUserdata, byte** args);

    [LibraryImport(LibMpv, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetOptionString(IntPtr handle, string name, string data);

    [LibraryImport(LibMpv, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetPropertyString(IntPtr handle, string name, string data);

    [LibraryImport(LibMpv, EntryPoint = "mpv_get_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr GetPropertyString(IntPtr handle, string name);

    [LibraryImport(LibMpv, EntryPoint = "mpv_get_property_async", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int GetPropertyAsync(IntPtr handle, ulong replyUserdata, string name, MpvFormat format);

    [LibraryImport(LibMpv, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ObserveProperty(IntPtr handle, ulong replyUserdata, string name, MpvFormat format);

    [LibraryImport(LibMpv, EntryPoint = "mpv_unobserve_property")]
    public static partial int UnobserveProperty(IntPtr handle, ulong registeredReplyUserdata);

    [LibraryImport(LibMpv, EntryPoint = "mpv_free")]
    public static partial void Free(IntPtr data);

    [LibraryImport(LibMpv, EntryPoint = "mpv_wait_event")]
    public static partial MpvEvent* WaitEvent(IntPtr handle, double timeout);

    [LibraryImport(LibMpv, EntryPoint = "mpv_wakeup")]
    public static partial void Wakeup(IntPtr handle);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_create")]
    public static partial int RenderContextCreate(out IntPtr ctx, IntPtr mpvHandle, MpvRenderParam* parameters);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_render")]
    public static partial int RenderContextRender(IntPtr ctx, MpvRenderParam* parameters);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_set_update_callback")]
    public static partial void RenderContextSetUpdateCallback(
        IntPtr ctx, delegate* unmanaged[Cdecl]<IntPtr, void> callback, IntPtr ctxData);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_update")]
    public static partial ulong RenderContextUpdate(IntPtr ctx);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_get_info")]
    public static partial int RenderContextGetInfo(IntPtr ctx, MpvRenderParam param);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_report_swap")]
    public static partial void RenderContextReportSwap(IntPtr ctx);

    [LibraryImport(LibMpv, EntryPoint = "mpv_render_context_free")]
    public static partial void RenderContextFree(IntPtr ctx);
}
