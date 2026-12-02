using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Aether.Core.Interop.Native;

internal static unsafe partial class Kernel32
{
    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 0x102;
    public const uint WAIT_FAILED = 0xFFFFFFFF;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    /// <summary>Unnamed event; auto-reset unless <paramref name="manualReset"/>.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
    public static partial SafeWaitHandle CreateEvent(nint attributes, int manualReset, int initialState, char* name);

    /// <summary>Raw handle on purpose: called from mpv's update callback, which must not touch managed objects.</summary>
    [LibraryImport("kernel32.dll")]
    public static partial int SetEvent(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    public static partial SafeWaitHandle CreateWaitableTimerEx(nint attributes, char* name, uint flags, uint desiredAccess);

    [LibraryImport("kernel32.dll", EntryPoint = "SetWaitableTimer", SetLastError = true)]
    public static partial int SetWaitableTimer(nint handle, long* dueTime, int period, nint completionRoutine, nint arg, int resume);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForMultipleObjectsEx(uint count, nint* handles, int waitAll, uint milliseconds, int alertable);

    public static SafeWaitHandle CreateAutoResetEvent()
    {
        SafeWaitHandle handle = CreateEvent(0, 0, 0, null);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new System.ComponentModel.Win32Exception(error);
        }
        return handle;
    }

    /// <summary>
    /// Creates an unnamed high-resolution synchronization waitable timer (Windows 10 1803+) for sub-millisecond
    /// frame-target pacing without altering global system timer resolution. Falls back to a standard timer if unavailable.
    /// </summary>
    public static SafeWaitHandle CreateHighResolutionTimer()
    {
        SafeWaitHandle handle = CreateWaitableTimerEx(0, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (!handle.IsInvalid)
        {
            return handle;
        }
        handle.Dispose();
        handle = CreateWaitableTimerEx(0, null, 0, TIMER_ALL_ACCESS);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new System.ComponentModel.Win32Exception(error);
        }
        return handle;
    }
}
