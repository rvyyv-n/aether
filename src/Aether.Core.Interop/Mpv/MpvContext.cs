using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Aether.Core.Interop.Mpv;

public sealed class MpvContextOptions
{
    /// <summary>
    /// <c>hwdec</c>. d3d11va decodes on the D3D11 device that the render context exposes
    /// (ANGLE's device, which is ours; see ADR-0007), so frames stay on the GPU.
    /// </summary>
    public string HardwareDecoder { get; init; } = "d3d11va";

    /// <summary><c>demuxer-max-bytes</c>: forward demuxer packet cache ceiling. Null or empty lets mpv use its default.</summary>
    public string? DemuxerMaxBytes { get; init; } = "64MiB";

    /// <summary><c>demuxer-max-back-bytes</c>: demuxed history kept for backward seeks and frame stepping.</summary>
    public string BackBufferSize { get; init; } = "32MiB";

    /// <summary><c>vd-lavc-threads</c>: FFmpeg decoder thread cap (0 = mpv auto). Bounding avoids spawning 12+ redundant frame pools on high-core CPUs.</summary>
    public int DecoderThreads { get; init; } = 4;

    /// <summary><c>hwdec-extra-frames</c>: extra hardware decoder surfaces above DPB minimum (0 = mpv default).</summary>
    public int HwdecExtraFrames { get; init; } = 2;

    /// <summary><c>video-latency-hacks</c>: skip the decoder's frame-queue warm-up after seeks.</summary>
    public bool VideoLatencyHacks { get; init; } = true;

    /// <summary>Applied after the defaults, in order; a later entry overrides an earlier one.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> AdditionalOptions { get; init; } = [];
}

/// <summary>
/// Lifecycle wrapper for one libmpv core (<c>mpv_create</c> → options → <c>mpv_initialize</c>).
/// Options that only take effect before initialization (<c>vo</c>, <c>hwdec</c>, demuxer caches) are
/// applied here; every mpv error code is checked. The core is destroyed with
/// <c>mpv_terminate_destroy</c> once this object and every render context created from it are disposed.
/// <para>libmpv's client API is thread-safe; this wrapper adds no locking of its own.</para>
/// </summary>
public sealed class MpvContext : IDisposable
{
    private readonly MpvHandle _handle;
    private int _disposed;

    private MpvContext(MpvHandle handle, IReadOnlyList<KeyValuePair<string, string>> appliedOptions)
    {
        _handle = handle;
        AppliedOptions = appliedOptions;
    }

    /// <summary>The owned core. Use <see cref="SafeHandle.DangerousAddRef"/> to borrow the raw pointer.</summary>
    public MpvHandle Handle => IsDisposed ? throw new ObjectDisposedException(nameof(MpvContext)) : _handle;

    /// <summary>Options passed to <c>mpv_set_option_string</c>, in order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> AppliedOptions { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || _handle.IsClosed;

    /// <summary>
    /// The pre-initialization option list for <paramref name="options"/>. Pure; usable without libmpv.
    /// <c>vo=libmpv</c> is fixed: the render API only drives that output.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> BuildOptions(MpvContextOptions? options = null)
    {
        options ??= new MpvContextOptions();
        var list = new List<KeyValuePair<string, string>>
        {
            new("vo", "libmpv"),
            new("hwdec", options.HardwareDecoder),
            new("demuxer-max-back-bytes", options.BackBufferSize),
            new("video-latency-hacks", options.VideoLatencyHacks ? "yes" : "no"),
            // Embedded player: no user config, no terminal, no built-in key bindings or OSC.
            new("config", "no"),
            new("terminal", "no"),
            new("input-default-bindings", "no"),
            new("input-vo-keyboard", "no"),
            new("osc", "no"),
            new("idle", "yes"),
            // Stay on the last frame at end of file, so stepping and seeking near the end keep working.
            new("keep-open", "yes"),
            // The app sizes the video surface to the picture's shape and rounds it to whole pixels, sometimes
            // stretching it a pixel or two to meet the window edge. Fitting the picture again here would turn
            // that rounding into a thin black bar along one edge, so fill the surface instead.
            new("keepaspect", "no"),
        };
        if (!string.IsNullOrEmpty(options.DemuxerMaxBytes))
        {
            list.Add(new("demuxer-max-bytes", options.DemuxerMaxBytes));
        }
        if (options.DecoderThreads > 0)
        {
            list.Add(new("vd-lavc-threads", options.DecoderThreads.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        if (options.HwdecExtraFrames > 0)
        {
            list.Add(new("hwdec-extra-frames", options.HwdecExtraFrames.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        foreach (KeyValuePair<string, string> extra in options.AdditionalOptions)
        {
            ArgumentException.ThrowIfNullOrEmpty(extra.Key, nameof(options));
            ArgumentNullException.ThrowIfNull(extra.Value, nameof(options));
            list.Add(extra);
        }
        return list.AsReadOnly();
    }

    /// <summary>Creates, configures and initializes a core. Throws <see cref="MpvException"/> on any error.</summary>
    /// <exception cref="DllNotFoundException">libmpv is not installed (see <see cref="NativeLibraries"/>).</exception>
    public static MpvContext Create(MpvContextOptions? options = null)
    {
        IReadOnlyList<KeyValuePair<string, string>> applied = BuildOptions(options);

        nint raw = MpvApi.Create();
        if (raw == 0)
        {
            throw new OutOfMemoryException("mpv_create returned NULL.");
        }

        var handle = new MpvHandle(raw);
        try
        {
            foreach (KeyValuePair<string, string> option in applied)
            {
                MpvException.ThrowIfError(MpvApi.SetOptionString(raw, option.Key, option.Value), $"mpv_set_option_string({option.Key})");
            }
            MpvException.ThrowIfError(MpvApi.Initialize(raw), "mpv_initialize");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        return new MpvContext(handle, applied);
    }

    /// <summary>Current mpv monotonic clock in microseconds (<c>mpv_get_time_us</c>). Zero allocations.</summary>
    public long GetTimeMicroseconds()
    {
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            return MpvApi.GetTimeMicroseconds(_handle.DangerousGetHandle());
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    public void SetProperty(string name, string value)
    {
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            MpvException.ThrowIfError(MpvApi.SetPropertyString(_handle.DangerousGetHandle(), name, value), $"mpv_set_property_string({name})");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary>Property value as a string, or null if mpv has none (unavailable or unknown).</summary>
    public string? GetPropertyString(string name)
    {
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            nint s = MpvApi.GetPropertyString(_handle.DangerousGetHandle(), name);
            if (s == 0)
            {
                return null;
            }
            try
            {
                return Marshal.PtrToStringUTF8(s);
            }
            finally
            {
                MpvApi.Free(s);
            }
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary>Synchronous <c>mpv_command</c>. Not for the frame loop (marshals strings).</summary>
    public unsafe void Command(params string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
        {
            throw new ArgumentException("A command needs a name.", nameof(args));
        }

        byte** argv = (byte**)NativeMemory.AllocZeroed((nuint)(args.Length + 1), (nuint)sizeof(byte*));
        bool added = false;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                argv[i] = (byte*)Marshal.StringToCoTaskMemUTF8(args[i] ?? throw new ArgumentNullException(nameof(args)));
            }
            _handle.DangerousAddRef(ref added);
            MpvException.ThrowIfError(MpvApi.Command(_handle.DangerousGetHandle(), argv), $"mpv_command({args[0]})");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
            for (int i = 0; i < args.Length; i++)
            {
                if (argv[i] != null)
                {
                    Marshal.FreeCoTaskMem((nint)argv[i]);
                }
            }
            NativeMemory.Free(argv);
        }
    }

    /// <summary>
    /// <c>mpv_observe_property</c>: property-change events for <paramref name="name"/> arrive with
    /// <see cref="MpvPropertyChange.Id"/> = <paramref name="id"/>. Use a nonzero id that is unique per property.
    /// </summary>
    public void ObserveProperty(ulong id, string name, MpvFormat format)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            MpvException.ThrowIfError(MpvApi.ObserveProperty(_handle.DangerousGetHandle(), id, name, format), $"mpv_observe_property({name})");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// <c>mpv_get_property_async</c>: the value arrives on the event loop as <see cref="MpvEventId.GetPropertyReply"/>
    /// with <see cref="MpvEventView.ReplyUserdata"/> = <paramref name="replyUserdata"/>, read like a property change.
    /// Never blocks on the core.
    /// </summary>
    /// <exception cref="MpvException">mpv rejected the request outright (e.g. the core is shutting down).</exception>
    public void GetPropertyAsync(ulong replyUserdata, string name, MpvFormat format)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            MpvException.ThrowIfError(MpvApi.GetPropertyAsync(_handle.DangerousGetHandle(), replyUserdata, name, format), $"mpv_get_property_async({name})");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary><c>mpv_unobserve_property</c>. Returns how many observers were removed.</summary>
    public int UnobserveProperty(ulong id)
    {
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            return MpvException.ThrowIfError(MpvApi.UnobserveProperty(_handle.DangerousGetHandle(), id), "mpv_unobserve_property");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// <c>mpv_command_async</c> with a pre-encoded command; never blocks on the core and allocates
    /// nothing unless it throws. The result arrives on the event loop as
    /// <see cref="MpvEventId.CommandReply"/> with <see cref="MpvEventView.ReplyUserdata"/> =
    /// <paramref name="replyUserdata"/> and the command's error code.
    /// </summary>
    /// <exception cref="MpvException">mpv rejected the request outright (e.g. the core is shutting down).</exception>
    public unsafe void CommandAsync(MpvCommand command, ulong replyUserdata = 0)
    {
        ArgumentNullException.ThrowIfNull(command);
        bool added = false;
        _handle.DangerousAddRef(ref added);
        try
        {
            MpvException.ThrowIfError(MpvApi.CommandAsync(_handle.DangerousGetHandle(), replyUserdata, command.Argv), "mpv_command_async");
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
            GC.KeepAlive(command);
        }
    }

    /// <summary>Wakes any thread blocked in <c>mpv_wait_event</c>. Safe to call from any thread; no-op once closed.</summary>
    public void Wakeup()
    {
        bool added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
            MpvApi.Wakeup(_handle.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            // Already closed; Dispose already woke any waiter.
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Releases this wrapper's reference and wakes any <see cref="MpvEventLoop"/> parked in
    /// <c>mpv_wait_event</c> so it drops its own. The core is destroyed by whichever reference goes
    /// last: this one, the event loop's, or a render context's. Never blocks: this wrapper's reference
    /// is dropped on a background thread, so <c>mpv_terminate_destroy</c> never runs on the caller's.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        bool added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
        }
        catch (ObjectDisposedException)
        {
            return; // already disposed
        }
        try
        {
            _handle.TrackShutdown();
            // Close first, then wake: the woken loop must already see IsClosed. mpv latches a
            // wake-up that arrives while no one is waiting, so the order cannot lose it.
            _handle.Dispose();
            MpvApi.Wakeup(_handle.DangerousGetHandle());
        }
        catch
        {
            _handle.DangerousRelease();
            throw;
        }
        MpvCoreShutdown.Shared.ReleaseOnWorker(_handle);
    }

    /// <summary>
    /// App exit: waits up to <paramref name="timeoutMilliseconds"/> for every disposed core to finish
    /// <c>mpv_terminate_destroy</c>. False on timeout, e.g. while a render loop that never exited still holds one.
    /// </summary>
    public static bool WaitForDestroyedCores(int timeoutMilliseconds) => MpvCoreShutdown.Shared.WaitForAll(timeoutMilliseconds);
}
