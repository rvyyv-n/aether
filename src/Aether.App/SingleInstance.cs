using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aether.Core.Playback.Settings;
using Microsoft.Windows.AppLifecycle;

namespace Aether_App;

/// <summary>
/// Hands a launch to the Aether that is already running (Open in the running window). Uses a lightweight Win32
/// named kernel mutex in <see cref="Program.Main"/> so single-instance cold start avoids loading
/// <c>Microsoft.Windows.AppLifecycle</c> before the first frame, while deferring AppInstance registration to right
/// after first frame so subsequent launches still redirect seamlessly.
/// </summary>
internal static partial class SingleInstance
{
    private const string MainKey = "main";
    private const string MutexName = @"Local\AetherMediaPlayer_SingleInstance_v1";
    private const int ErrorAlreadyExists = 183;
    private const uint RedirectTimeoutMs = 5000;

    private static nint s_mutexHandle;
    private static int s_registered;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateMutex(nint attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateEvent(nint attributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string? name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoWaitForMultipleObjects(uint flags, uint timeout, uint handleCount, nint* handles, out uint index);

    /// <summary>
    /// True when this launch was passed to a running Aether, which the caller should then exit without starting.
    /// When no other Aether is running, acquires the named mutex in ~0.02 ms without loading AppLifecycle.
    /// </summary>
    public static bool TryHandOff()
    {
        nint mutex = CreateMutex(0, false, MutexName);
        int lastError = Marshal.GetLastPInvokeError();
        if (mutex != 0 && lastError != ErrorAlreadyExists)
        {
            s_mutexHandle = mutex;
            return false;
        }
        if (mutex != 0)
        {
            CloseHandle(mutex);
        }
        return RedirectToExistingInstance();
    }

    /// <summary>
    /// Registers this process with Windows AppLifecycle after the first frame so future launches can redirect
    /// activation arguments to this running window. No-op for secondary or visual-audit instances.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RegisterAfterStartup()
    {
        if (s_mutexHandle == 0 || VisualAuditSession.IsActive || Interlocked.Exchange(ref s_registered, 1) != 0)
        {
            return;
        }
        try
        {
            AppInstance main = AppInstance.FindOrRegisterForKey(MainKey);
            if (main.IsCurrent)
            {
                main.Activated += (_, arguments) => App.OnRedirectedActivation(arguments);
            }
        }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            // No AppLifecycle support: single-instance redirection simply unavailable.
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RedirectToExistingInstance()
    {
        try
        {
            if (!ReadOpenInRunningWindow())
            {
                return false;
            }

            // If the first instance is mid-startup and hasn't reached RegisterAfterStartup() yet, wait briefly for
            // its AppInstance registration before claiming the key ourselves.
            AppInstance? target = FindRegisteredMainInstance();
            long deadline = Environment.TickCount64 + 1200;
            while (target is null && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(25);
                target = FindRegisteredMainInstance();
            }

            if (target is not null)
            {
                return Redirect(target);
            }

            AppInstance main = AppInstance.FindOrRegisterForKey(MainKey);
            if (main.IsCurrent)
            {
                main.Activated += (_, arguments) => App.OnRedirectedActivation(arguments);
                return false;
            }
            return Redirect(main);
        }
        catch (Exception e) when (e is COMException or InvalidOperationException)
        {
            return false; // no single instance support: just run
        }
    }

    private static AppInstance? FindRegisteredMainInstance()
    {
        foreach (AppInstance instance in AppInstance.GetInstances())
        {
            if (!instance.IsCurrent && string.Equals(instance.Key, MainKey, StringComparison.Ordinal))
            {
                return instance;
            }
        }
        return null;
    }

    // The settings store loads in the background once the app is up; here nothing else is running yet, and the file is tiny.
    private static bool ReadOpenInRunningWindow()
    {
        var settings = new SettingsStore(new FileSettingsStorage(FileSettingsStorage.DefaultPath()));
        settings.Load();
        return settings.Current.OpenInRunningWindow;
    }

    // RedirectActivationToAsync must not be awaited from a single-threaded apartment thread, because the
    // activation marshals back to it. So the call runs on the pool and this thread pumps COM messages until it ends.
    private static unsafe bool Redirect(AppInstance main)
    {
        AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        ForegroundWindow.Allow(main.ProcessId);

        nint done = CreateEvent(0, true, false, null);
        if (done == 0)
        {
            return false;
        }
        bool redirected = false;
        bool finished = false;
        try
        {
            _ = Task.Run(() =>
            {
                try
                {
                    main.RedirectActivationToAsync(activation).AsTask().Wait();
                    redirected = true;
                }
                catch (Exception)
                {
                    // The running instance went away or hung: this launch opens its own window.
                }
                finally
                {
                    SetEvent(done);
                }
            });
            nint handle = done;
            finished = CoWaitForMultipleObjects(0, RedirectTimeoutMs, 1, &handle, out _) == 0;
            return Volatile.Read(ref redirected);
        }
        finally
        {
            // A timed-out redirect may still signal later, so the handle is only closed once it is done.
            if (finished)
            {
                CloseHandle(done);
            }
        }
    }
}
