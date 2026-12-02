using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Aether.Core.Playback;
using Aether.Core.Playback.Settings;

namespace Aether_App;

/// <summary>
/// Hands a launch to the Aether that is already running (Open in the running window). Uses a lightweight Win32
/// named kernel mutex + manual-reset readiness/unavailability events + per-launch dedicated named-pipe handoff
/// keyed by a unique launch ID and scoped to the executable path so cold start avoids loading
/// <c>Microsoft.Windows.AppLifecycle</c>, every secondary launch receives its own 1-to-1 UI-confirmed
/// acknowledgement (expired on timeout and deduplicated across retries), and startup, shutdown, multi-window
/// update checks, and side-by-side installs stay strictly race-free.
/// </summary>
internal static partial class SingleInstance
{
    private const int ErrorAlreadyExists = 183;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitAbandoned0 = 0x00000080;
    private const uint WaitTimeout = 0x00000102;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint ReadyWaitSliceMs = 2000;
    private const int MaxStartupWaitSlices = 15;
    private const uint ShutdownProbeMs = 250;
    private const int PipeConnectTimeoutMs = 500;
    private const int RedirectTimeoutMs = 5000;
    private const int ClientAckGraceMs = 250;
    private const int MaxFailedHandoffs = 4;
    private const int MaxPathUtf8Bytes = 128 * 1024;
    private const int SharedLockRetryLimit = 200;
    private const int SharedLockRetryDelayMs = 25;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x00000007; // READ | WRITE | DELETE
    private const uint OpenAlways = 4;
    private const uint FileAttributeTemporary = 0x00000100;

    private static readonly string s_scope = ComputeExecutableScope();
    private static readonly string s_mutexName = string.Concat(@"Local\AetherMediaPlayer_SingleInstance_v1_", s_scope);
    private static readonly string s_readyEventName = string.Concat(@"Local\AetherMediaPlayer_SingleInstanceReady_v1_", s_scope);
    private static readonly string s_unavailableEventName = string.Concat(@"Local\AetherMediaPlayer_SingleInstanceUnavailable_v1_", s_scope);
    private static readonly string s_pipeName = string.Concat("AetherMediaPlayer_Handoff_v1_", s_scope);
    private static readonly string s_installGateName = string.Concat(@"Local\AetherMediaPlayer_InstallLockGate_v1_", s_scope);
    private static readonly string s_installLockPath = Path.Combine(Path.GetTempPath(), string.Concat("aether-live-", s_scope, ".lock"));
    private static readonly object s_lifecycleLock = new();

    private static nint s_mutexHandle;
    private static nint s_readyEventHandle;
    private static nint s_unavailableEventHandle;
    private static nint s_liveInstallHandle;
    private static CancellationTokenSource? s_pipeCts;
    private static Task? s_pipeServerTask;
    private static bool s_registered;
    private static bool s_withdrawn;

    /// <summary>True when this process owns the primary single-instance mutex for the current executable path.</summary>
    public static bool IsPrimaryOwner => s_mutexHandle != 0;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateMutex(nint attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseMutex(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateEvent(nint attributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string? name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ResetEvent(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint WaitForMultipleObjects(uint count, nint* handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    private static string ComputeExecutableScope()
    {
        string exe = Environment.ProcessPath ?? AppContext.BaseDirectory;
        try
        {
            exe = Path.GetFullPath(exe);
        }
        catch (Exception)
        {
            // Keep raw process path if normalization fails.
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(exe.ToUpperInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    /// <summary>
    /// True when this launch was passed to a running Aether (confirmed accepted by its UI thread on a dedicated
    /// per-launch pipe), which the caller should then exit without starting. When no other primary is running for
    /// this executable path, acquires the named mutex + readiness events in ~0.03 ms.
    /// </summary>
    public static bool TryHandOff()
    {
        nint mutex = CreateMutex(0, true, s_mutexName);
        int lastError = Marshal.GetLastPInvokeError();
        if (mutex != 0 && lastError != ErrorAlreadyExists)
        {
            AcquireOwnership(mutex, readyEvent: 0, unavailableEvent: 0);
            return false;
        }
        return RedirectToExistingInstance(mutex);
    }

    /// <summary>
    /// Serializes live-instance tracking and startup auto-apply for an installed Velopack layout strictly under a
    /// per-install kernel mutex. Returns <c>true</c> only when the shared live handle was acquired under the gate;
    /// callers must abort startup on <c>false</c> so no untracked window can ever be overwritten by a later auto-apply.
    /// </summary>
    public static bool RunInstalledStartupAutoApply(Action? runAutoApply)
    {
        nint gate = CreateMutex(0, false, s_installGateName);
        if (gate == 0)
        {
            return false;
        }

        bool gateHeld = false;
        try
        {
            uint wait = WaitForSingleObject(gate, Infinite);
            gateHeld = wait == WaitObject0 || wait == WaitAbandoned0;
            if (!gateHeld)
            {
                return false;
            }

            if (runAutoApply is not null)
            {
                nint exclusive = CreateFile(
                    s_installLockPath,
                    GenericRead | GenericWrite,
                    shareMode: 0,
                    0,
                    OpenAlways,
                    FileAttributeTemporary,
                    0);

                if (exclusive != 0 && exclusive != -1)
                {
                    s_liveInstallHandle = exclusive;
                    try
                    {
                        runAutoApply();
                    }
                    finally
                    {
                        nint held = Interlocked.Exchange(ref s_liveInstallHandle, 0);
                        if (held != 0 && held != -1)
                        {
                            CloseHandle(held);
                        }
                    }
                }
            }

            // Always register the shared live handle strictly inside the gate before releasing it.
            return TryHoldSharedLiveInstallHandleUnderGate();
        }
        finally
        {
            if (gateHeld)
            {
                ReleaseMutex(gate);
            }
            CloseHandle(gate);
        }
    }

    private static bool TryHoldSharedLiveInstallHandleUnderGate()
    {
        if (s_liveInstallHandle != 0 && s_liveInstallHandle != -1)
        {
            return true;
        }
        // Retry briefly inside the gate if an external scanner momentarily touches the lock file during downgrade.
        for (int attempt = 0; attempt < SharedLockRetryLimit; attempt++)
        {
            nint shared = CreateFile(
                s_installLockPath,
                GenericRead,
                FileShareAll,
                0,
                OpenAlways,
                FileAttributeTemporary,
                0);
            if (shared != 0 && shared != -1)
            {
                s_liveInstallHandle = shared;
                return true;
            }
            int err = Marshal.GetLastPInvokeError();
            if (err is not (ErrorSharingViolation or ErrorLockViolation))
            {
                return false;
            }
            Thread.Sleep(SharedLockRetryDelayMs);
        }
        return false;
    }

    /// <summary>
    /// Starts the per-executable named-pipe handoff server after the first frame and signals readiness so waiting
    /// secondary launches can connect immediately. If pipe creation fails, explicitly signals unavailability so no
    /// waiting secondary can stall indefinitely.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RegisterAfterStartup()
    {
        lock (s_lifecycleLock)
        {
            if (s_mutexHandle == 0 || VisualAuditSession.IsActive || s_withdrawn || s_registered)
            {
                return;
            }

            NamedPipeServerStream firstServer;
            try
            {
                firstServer = CreatePipeServer();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                s_withdrawn = true;
                if (s_unavailableEventHandle != 0)
                {
                    SetEvent(s_unavailableEventHandle);
                }
                return;
            }

            var cts = new CancellationTokenSource();
            s_pipeCts = cts;
            s_registered = true;
            s_pipeServerTask = Task.Run(() => RunPipeServerLoopAsync(firstServer, cts.Token));
            if (s_readyEventHandle != 0)
            {
                SetEvent(s_readyEventHandle);
            }
        }
    }

    /// <summary>
    /// Called immediately when the main window begins closing (before DispatcherQueue teardown): clears readiness
    /// and cancels the pipe accept loop while retaining the primary mutex until <see cref="Release"/> finishes
    /// teardown and drains the listener completely.
    /// </summary>
    public static void WithdrawReadiness()
    {
        CancellationTokenSource? cts;
        lock (s_lifecycleLock)
        {
            if (s_withdrawn)
            {
                return;
            }
            s_withdrawn = true;
            s_registered = false;
            if (s_readyEventHandle != 0)
            {
                ResetEvent(s_readyEventHandle);
            }
            cts = s_pipeCts;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed during Release().
            }
        }
    }

    /// <summary>
    /// Rejects pending handoffs, drains the pipe listener unconditionally, and then releases primary-instance and
    /// live-installation kernel handles so no new primary can race with a still-active listener.
    /// </summary>
    public static void Release()
    {
        App.RejectPendingHandoffs();
        WithdrawReadiness();

        Task? serverTask;
        CancellationTokenSource? cts;
        lock (s_lifecycleLock)
        {
            serverTask = s_pipeServerTask;
            s_pipeServerTask = null;
            cts = s_pipeCts;
            s_pipeCts = null;
        }
        if (serverTask is not null)
        {
            try
            {
                // RunPipeServerLoopAsync only awaits WaitForConnectionAsync(ct) and catches expected teardown errors,
                // so after cts.Cancel() this completes deterministically and disposes the listening pipe handle.
                serverTask.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // Never crash process shutdown after draining the listener.
            }
        }
        cts?.Dispose();

        if (s_unavailableEventHandle != 0)
        {
            ResetEvent(s_unavailableEventHandle);
        }
        if (s_mutexHandle != 0)
        {
            ReleaseMutex(s_mutexHandle);
            CloseHandle(s_mutexHandle);
            s_mutexHandle = 0;
        }
        if (s_readyEventHandle != 0)
        {
            CloseHandle(s_readyEventHandle);
            s_readyEventHandle = 0;
        }
        if (s_unavailableEventHandle != 0)
        {
            CloseHandle(s_unavailableEventHandle);
            s_unavailableEventHandle = 0;
        }
        nint live = Interlocked.Exchange(ref s_liveInstallHandle, 0);
        if (live != 0 && live != -1)
        {
            CloseHandle(live);
        }
    }

    private static NamedPipeServerStream CreatePipeServer() =>
        new(
            s_pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task RunPipeServerLoopAsync(NamedPipeServerStream firstServer, CancellationToken ct)
    {
        NamedPipeServerStream? server = firstServer;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                server ??= CreatePipeServer();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                NamedPipeServerStream connected = server;
                server = null;
                _ = HandleClientConnectionAsync(connected);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown via WithdrawReadiness().
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Unexpected listener failure while still alive: publish unavailability so waiting launches do not stall.
            if (!ct.IsCancellationRequested)
            {
                lock (s_lifecycleLock)
                {
                    s_withdrawn = true;
                    s_registered = false;
                    if (s_readyEventHandle != 0)
                    {
                        ResetEvent(s_readyEventHandle);
                    }
                    if (s_unavailableEventHandle != 0)
                    {
                        SetEvent(s_unavailableEventHandle);
                    }
                }
            }
        }
        finally
        {
            server?.Dispose();
        }
    }

    private static async Task HandleClientConnectionAsync(NamedPipeServerStream server)
    {
        using (server)
        using (var ioCts = new CancellationTokenSource(RedirectTimeoutMs))
        {
            try
            {
                // 1. Send primary PID so the secondary can grant foreground focus via AllowSetForegroundWindow.
                byte[] header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, Environment.ProcessId);
                await server.WriteAsync(header, ioCts.Token).ConfigureAwait(false);
                await server.FlushAsync(ioCts.Token).ConfigureAwait(false);

                // 2. Read 16-byte launchId + 8-byte shared monotonic deadline (Environment.TickCount64) +
                //    4-byte length-prefixed UTF-8 path (-1 means focus-only launch).
                byte[] preamble = new byte[28];
                await server.ReadExactlyAsync(preamble, ioCts.Token).ConfigureAwait(false);
                var launchId = new Guid(preamble.AsSpan(0, 16));
                long clientDeadlineTickMs = BinaryPrimitives.ReadInt64LittleEndian(preamble.AsSpan(16, 8));
                int byteLen = BinaryPrimitives.ReadInt32LittleEndian(preamble.AsSpan(24, 4));
                string? path;
                if (byteLen == -1)
                {
                    path = null;
                }
                else if (byteLen >= 0 && byteLen <= MaxPathUtf8Bytes)
                {
                    byte[] pathBytes = byteLen == 0 ? [] : new byte[byteLen];
                    if (byteLen > 0)
                    {
                        await server.ReadExactlyAsync(pathBytes, ioCts.Token).ConfigureAwait(false);
                    }
                    path = byteLen == 0 ? null : Encoding.UTF8.GetString(pathBytes);
                }
                else
                {
                    return;
                }

                // Enforce the client's monotonic deadline (clamped to RedirectTimeoutMs) so server dispatch can never
                // accept a handoff after the client's wait budget has expired.
                long nowTickMs = Environment.TickCount64;
                long remainingMs = Math.Min(clientDeadlineTickMs - nowTickMs, RedirectTimeoutMs);
                if (remainingMs <= 0)
                {
                    return;
                }
                long effectiveDeadlineTickMs = nowTickMs + remainingMs;

                // 3. Dispatch onto UI thread with shared deadline + launchId deduplication.
                bool accepted;
                lock (s_lifecycleLock)
                {
                    accepted = !s_withdrawn;
                }
                if (accepted)
                {
                    using var dispatchCts = new CancellationTokenSource((int)remainingMs);
                    accepted = await App.OnRedirectedPathAsync(launchId, path, effectiveDeadlineTickMs, dispatchCts.Token)
                        .ConfigureAwait(false);
                }

                // 4. Write the 1-to-1 acknowledgement directly to THIS client's dedicated pipe connection.
                using var ackCts = new CancellationTokenSource(ClientAckGraceMs);
                byte[] ack = [accepted ? (byte)1 : (byte)0];
                await server.WriteAsync(ack, ackCts.Token).ConfigureAwait(false);
                await server.FlushAsync(ackCts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or EndOfStreamException or OperationCanceledException or ObjectDisposedException)
            {
                // Client disconnected, timed out, or primary shut down mid-handoff: isolated to this connection.
            }
        }
    }

    private static void AcquireOwnership(nint mutex, nint readyEvent, nint unavailableEvent)
    {
        lock (s_lifecycleLock)
        {
            s_withdrawn = false;
            s_registered = false;
            s_mutexHandle = mutex;

            nint ready = readyEvent != 0 ? readyEvent : CreateEvent(0, true, false, s_readyEventName);
            if (ready != 0)
            {
                ResetEvent(ready);
                s_readyEventHandle = ready;
            }

            nint unavailable = unavailableEvent != 0 ? unavailableEvent : CreateEvent(0, true, false, s_unavailableEventName);
            if (unavailable != 0)
            {
                ResetEvent(unavailable);
                s_unavailableEventHandle = unavailable;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe bool RedirectToExistingInstance(nint mutex)
    {
        nint readyEvent = 0;
        nint unavailableEvent = 0;
        bool ownershipTransferred = false;
        try
        {
            if (!ReadOpenInRunningWindow())
            {
                return false;
            }

            Guid launchId = Guid.NewGuid();
            string? launchPath = ResolveSecondaryLaunchPath();

            if (mutex == 0)
            {
                return RedirectOverPipe(launchId, launchPath);
            }

            readyEvent = CreateEvent(0, true, false, s_readyEventName);
            if (readyEvent == 0)
            {
                return RedirectOverPipe(launchId, launchPath);
            }
            unavailableEvent = CreateEvent(0, true, false, s_unavailableEventName);

            nint* handles = stackalloc nint[3];
            handles[0] = readyEvent;
            handles[1] = mutex;
            uint handleCount = 2;
            if (unavailableEvent != 0)
            {
                handles[2] = unavailableEvent;
                handleCount = 3;
            }

            int failedHandoffs = 0;
            int startupWaitSlices = 0;
            while (true)
            {
                // Wait for the elected primary to start its pipe server (readyEvent), exit/crash (mutex), or
                // explicitly publish pipe registration failure (unavailableEvent), always bounded by MaxStartupWaitSlices
                // even if the primary failed to open the unavailability event handle.
                uint wait = WaitForMultipleObjects(handleCount, handles, false, ReadyWaitSliceMs);
                if (wait == WaitObject0 + 1 || wait == WaitAbandoned0 + 1)
                {
                    AcquireOwnership(mutex, readyEvent, unavailableEvent);
                    ownershipTransferred = true;
                    return false;
                }
                if (unavailableEvent != 0 && wait == WaitObject0 + 2)
                {
                    // Primary published pipe registration failure: do not stall; launch normally.
                    return false;
                }
                if (wait == WaitTimeout)
                {
                    failedHandoffs = 0;
                    if (++startupWaitSlices >= MaxStartupWaitSlices)
                    {
                        return false;
                    }
                    continue;
                }
                if (wait != WaitObject0)
                {
                    return false;
                }
                startupWaitSlices = 0;

                // Ready event is signaled: connect on a dedicated per-launch pipe and require UI-thread acceptance.
                if (RedirectOverPipe(launchId, launchPath))
                {
                    return true;
                }

                // Primary closing, crashed, or pipe handoff rejected: probe mutex ownership before retrying.
                uint probe = WaitForSingleObject(mutex, ShutdownProbeMs);
                if (probe == WaitObject0 || probe == WaitAbandoned0)
                {
                    AcquireOwnership(mutex, readyEvent, unavailableEvent);
                    ownershipTransferred = true;
                    return false;
                }
                if (++failedHandoffs >= MaxFailedHandoffs)
                {
                    return false;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            return false; // Handoff unavailable: launch normally.
        }
        finally
        {
            if (!ownershipTransferred)
            {
                if (unavailableEvent != 0)
                {
                    CloseHandle(unavailableEvent);
                }
                if (readyEvent != 0)
                {
                    CloseHandle(readyEvent);
                }
                if (mutex != 0)
                {
                    CloseHandle(mutex);
                }
            }
        }
    }

    private static string? ResolveSecondaryLaunchPath()
    {
        string? direct = LaunchArguments.FirstMediaPath(Environment.GetCommandLineArgs().Skip(1));
        return direct ?? App.TryGetFileActivationPath();
    }

    // The settings store loads in the background once the app is up; here nothing else is running yet, and the file is tiny.
    private static bool ReadOpenInRunningWindow()
    {
        var settings = new SettingsStore(new FileSettingsStorage(FileSettingsStorage.DefaultPath()));
        settings.Load();
        return settings.Current.OpenInRunningWindow;
    }

    private static bool RedirectOverPipe(Guid launchId, string? launchPath) =>
        Task.Run(() => RedirectOverPipeAsync(launchId, launchPath)).GetAwaiter().GetResult();

    private static async Task<bool> RedirectOverPipeAsync(Guid launchId, string? launchPath)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                s_pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using (var connectCts = new CancellationTokenSource(PipeConnectTimeoutMs))
            {
                await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }

            long deadlineTickMs = Environment.TickCount64 + RedirectTimeoutMs;
            int clientWaitMs = Math.Max(1, (int)(deadlineTickMs - Environment.TickCount64) + ClientAckGraceMs);
            using var ioCts = new CancellationTokenSource(clientWaitMs);
            byte[] header = new byte[4];
            await client.ReadExactlyAsync(header, ioCts.Token).ConfigureAwait(false);
            int primaryPid = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (primaryPid > 0)
            {
                ForegroundWindow.Allow((uint)primaryPid);
            }

            if (launchPath is null)
            {
                byte[] payload = new byte[28];
                launchId.TryWriteBytes(payload.AsSpan(0, 16));
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(16, 8), deadlineTickMs);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(24, 4), -1);
                await client.WriteAsync(payload, ioCts.Token).ConfigureAwait(false);
            }
            else
            {
                byte[] pathBytes = Encoding.UTF8.GetBytes(launchPath);
                if (pathBytes.Length > MaxPathUtf8Bytes)
                {
                    return false;
                }
                byte[] payload = new byte[28 + pathBytes.Length];
                launchId.TryWriteBytes(payload.AsSpan(0, 16));
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(16, 8), deadlineTickMs);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(24, 4), pathBytes.Length);
                pathBytes.CopyTo(payload, 28);
                await client.WriteAsync(payload, ioCts.Token).ConfigureAwait(false);
            }
            await client.FlushAsync(ioCts.Token).ConfigureAwait(false);

            byte[] ack = new byte[1];
            await client.ReadExactlyAsync(ack, ioCts.Token).ConfigureAwait(false);
            return ack[0] == 1;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
