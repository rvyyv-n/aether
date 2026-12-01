using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Aether.PvP.Review.Clipping;

/// <summary>
/// Launches a child process with strict process-tree isolation. On Windows, creates the process suspended
/// (<c>CREATE_SUSPENDED | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT</c>) with an explicit
/// <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c> allowlist (preventing concurrent launches from inheriting each other's
/// pipe writers), binds it to a <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> Job Object strictly before resuming its
/// primary thread (failing cleanly before resume if job assignment fails), and falls back to managed
/// <see cref="Process"/> on non-Windows hosts.
/// </summary>
internal sealed partial class ProcessJobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const nuint ProcThreadAttributeHandleList = 0x00020002;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint WaitObject0 = 0x00000000;

    private readonly ProcessWaitHandle? _processWaitHandle;
    private readonly Process? _managedProcess;
    private nint _jobHandle;
    private int _disposed;

    private ProcessJobObject(SafeWaitHandle processHandle, nint jobHandle, StreamReader standardOutput, StreamReader standardError)
    {
        _processWaitHandle = new ProcessWaitHandle(processHandle);
        _jobHandle = jobHandle;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    private ProcessJobObject(Process managedProcess)
    {
        _managedProcess = managedProcess;
        StandardOutput = managedProcess.StandardOutput;
        StandardError = managedProcess.StandardError;
    }

    public StreamReader StandardOutput { get; }

    public StreamReader StandardError { get; }

    public int ExitCode
    {
        get
        {
            if (_managedProcess is not null)
            {
                return _managedProcess.ExitCode;
            }
            SafeWaitHandle handle = _processWaitHandle!.SafeWaitHandle;
            if (handle.IsInvalid || handle.IsClosed)
            {
                return -1;
            }
            bool added = false;
            handle.DangerousAddRef(ref added);
            try
            {
                return GetExitCodeProcess(handle.DangerousGetHandle(), out uint code) ? unchecked((int)code) : -1;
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

    public static ProcessJobObject Start(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        Encoding? standardOutputEncoding = null,
        Encoding? standardErrorEncoding = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Executable fileName is required.", nameof(fileName));
        }

        if (!OperatingSystem.IsWindows())
        {
            return StartManagedFallback(fileName, arguments, workingDirectory, standardOutputEncoding, standardErrorEncoding);
        }

        return StartWindowsJob(
            fileName,
            arguments,
            workingDirectory,
            standardOutputEncoding ?? Console.OutputEncoding,
            standardErrorEncoding ?? Console.OutputEncoding);
    }

    private static ProcessJobObject StartManagedFallback(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        Encoding? standardOutputEncoding,
        Encoding? standardErrorEncoding)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory ?? string.Empty,
            StandardOutputEncoding = standardOutputEncoding,
            StandardErrorEncoding = standardErrorEncoding,
        };
        for (int i = 0; i < arguments.Count; i++)
        {
            startInfo.ArgumentList.Add(arguments[i]);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException(string.Concat("Failed to start process: ", fileName));
            }
            return new ProcessJobObject(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static unsafe ProcessJobObject StartWindowsJob(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        Encoding standardOutputEncoding,
        Encoding standardErrorEncoding)
    {
        nint job = CreateKillOnCloseJob();
        if (job == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        nint stdoutRead = 0, stdoutWrite = 0, stderrRead = 0, stderrWrite = 0, nulIn = 0;
        nint processHandle = 0, threadHandle = 0;
        void* attrList = null;
        bool attrListInitialized = false;

        try
        {
            SecurityAttributes sa = new()
            {
                Length = (uint)sizeof(SecurityAttributes),
                SecurityDescriptor = 0,
                InheritHandle = 1,
            };

            if (!CreatePipe(out stdoutRead, out stdoutWrite, &sa, 0)
                || !SetHandleInformation(stdoutRead, HandleFlagInherit, 0)
                || !CreatePipe(out stderrRead, out stderrWrite, &sa, 0)
                || !SetHandleInformation(stderrRead, HandleFlagInherit, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            nulIn = CreateFile("NUL", GenericRead, FileShareReadWrite, &sa, OpenExisting, 0, 0);
            if (nulIn == -1)
            {
                nulIn = 0;
            }

            // Explicit handle allowlist: child inherits ONLY its own pipe writers (+ NUL stdin), never another
            // concurrent launch's pipe handles. Keep inheritedHandles live on the stack across CreateProcessW.
            nint* inheritedHandles = stackalloc nint[3];
            int inheritedCount = 0;
            inheritedHandles[inheritedCount++] = stdoutWrite;
            inheritedHandles[inheritedCount++] = stderrWrite;
            if (nulIn != 0)
            {
                inheritedHandles[inheritedCount++] = nulIn;
            }

            nuint attrSize = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
            if (attrSize == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            attrList = NativeMemory.Alloc(attrSize);
            if (!InitializeProcThreadAttributeList((nint)attrList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            attrListInitialized = true;

            if (!UpdateProcThreadAttribute(
                (nint)attrList,
                0,
                ProcThreadAttributeHandleList,
                inheritedHandles,
                (nuint)(inheritedCount * sizeof(nint)),
                0,
                0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            StartupInfoExW siEx = default;
            siEx.StartupInfo.cb = (uint)sizeof(StartupInfoExW);
            siEx.StartupInfo.dwFlags = StartfUseStdHandles;
            siEx.StartupInfo.hStdInput = nulIn != 0 ? nulIn : -1;
            siEx.StartupInfo.hStdOutput = stdoutWrite;
            siEx.StartupInfo.hStdError = stderrWrite;
            siEx.AttributeList = (nint)attrList;

            char[] commandLine = BuildCommandLineBuffer(fileName, arguments);
            ProcessInformation pi = default;
            bool created;
            fixed (char* cmdPtr = commandLine)
            {
                created = CreateProcess(
                    null,
                    cmdPtr,
                    0,
                    0,
                    true,
                    CreateSuspended | CreateNoWindow | ExtendedStartupInfoPresent,
                    0,
                    workingDirectory,
                    &siEx,
                    &pi);
            }

            if (!created)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            processHandle = pi.hProcess;
            threadHandle = pi.hThread;

            // Parent never writes to child pipes or reads child NUL stdin; close immediately so EOF works cleanly.
            CloseIfValid(ref stdoutWrite);
            CloseIfValid(ref stderrWrite);
            CloseIfValid(ref nulIn);

            // Bind to the Job Object strictly BEFORE resuming the child's primary thread. Never resume unisolated.
            if (!AssignProcessToJobObject(job, processHandle))
            {
                int assignErr = Marshal.GetLastPInvokeError();
                TerminateProcess(processHandle, 1);
                throw new Win32Exception(assignErr);
            }

            if (ResumeThread(threadHandle) == uint.MaxValue)
            {
                int resumeErr = Marshal.GetLastPInvokeError();
                TerminateJobObject(job, 1);
                TerminateProcess(processHandle, 1);
                throw new Win32Exception(resumeErr);
            }

            CloseIfValid(ref threadHandle);

            var safeProcess = new SafeWaitHandle(processHandle, ownsHandle: true);
            processHandle = 0;

            var outFile = new SafeFileHandle(stdoutRead, ownsHandle: true);
            stdoutRead = 0;
            var errFile = new SafeFileHandle(stderrRead, ownsHandle: true);
            stderrRead = 0;

            nint ownedJob = job;
            job = 0;

            var outReader = new StreamReader(new FileStream(outFile, FileAccess.Read, 4096, isAsync: false), standardOutputEncoding, detectEncodingFromByteOrderMarks: true);
            var errReader = new StreamReader(new FileStream(errFile, FileAccess.Read, 4096, isAsync: false), standardErrorEncoding, detectEncodingFromByteOrderMarks: true);
            return new ProcessJobObject(safeProcess, ownedJob, outReader, errReader);
        }
        catch
        {
            CloseIfValid(ref stdoutWrite);
            CloseIfValid(ref stderrWrite);
            CloseIfValid(ref nulIn);
            CloseIfValid(ref stdoutRead);
            CloseIfValid(ref stderrRead);
            if (processHandle != 0)
            {
                TerminateProcess(processHandle, 1);
                CloseIfValid(ref processHandle);
            }
            CloseIfValid(ref threadHandle);
            if (job != 0)
            {
                TerminateJobObject(job, 1);
                CloseIfValid(ref job);
            }
            throw;
        }
        finally
        {
            if (attrListInitialized)
            {
                DeleteProcThreadAttributeList((nint)attrList);
            }
            if (attrList is not null)
            {
                NativeMemory.Free(attrList);
            }
        }
    }

    public Task WaitForExitAsync(CancellationToken ct)
    {
        if (_managedProcess is not null)
        {
            return _managedProcess.WaitForExitAsync(ct);
        }

        SafeWaitHandle handle = _processWaitHandle!.SafeWaitHandle;
        if (handle.IsInvalid || handle.IsClosed)
        {
            return Task.CompletedTask;
        }

        bool added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            if (WaitForSingleObject(handle.DangerousGetHandle(), 0) == WaitObject0)
            {
                return Task.CompletedTask;
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new WaitCleanup(tcs);

        RegisteredWaitHandle registered = ThreadPool.RegisterWaitForSingleObject(
            _processWaitHandle,
            static (state, _) => ((WaitCleanup)state!).Complete(),
            cleanup,
            Timeout.Infinite,
            executeOnlyOnce: true);
        cleanup.AttachWait(registered);

        if (ct.CanBeCanceled)
        {
            CancellationTokenRegistration ctr = ct.Register(
                static state => ((WaitCleanup)state!).Cancel(),
                cleanup);
            cleanup.AttachToken(ctr);
        }

        return tcs.Task;
    }

    /// <summary>Terminates every process in the job immediately and falls back to terminating the root handle.</summary>
    public void Terminate()
    {
        if (_managedProcess is not null)
        {
            try { _managedProcess.Kill(entireProcessTree: true); } catch { /* already exited */ }
            return;
        }

        nint job = Interlocked.Exchange(ref _jobHandle, 0);
        if (job != 0)
        {
            TerminateJobObject(job, 1);
            CloseHandle(job);
        }

        SafeWaitHandle handle = _processWaitHandle!.SafeWaitHandle;
        if (!handle.IsInvalid && !handle.IsClosed)
        {
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                TerminateProcess(handle.DangerousGetHandle(), 1);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_managedProcess is not null)
        {
            _managedProcess.Dispose();
            return;
        }

        // Closing the job handle triggers JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE for any lingering descendants.
        nint job = Interlocked.Exchange(ref _jobHandle, 0);
        if (job != 0)
        {
            CloseHandle(job);
        }

        StandardOutput.Dispose();
        StandardError.Dispose();
        _processWaitHandle!.Dispose();
    }

    internal static char[] BuildCommandLineBuffer(string fileName, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder(fileName.Length + 64);
        AppendArgument(sb, fileName);
        for (int i = 0; i < arguments.Count; i++)
        {
            sb.Append(' ');
            AppendArgument(sb, arguments[i]);
        }
        sb.Append('\0');
        char[] buffer = new char[sb.Length];
        sb.CopyTo(0, buffer, 0, sb.Length);
        return buffer;
    }

    // Standard Win32 / .NET PasteArguments quoting rules for CommandLineToArgvW.
    private static void AppendArgument(StringBuilder sb, string argument)
    {
        if (argument.Length != 0 && !NeedsQuotes(argument))
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        int idx = 0;
        while (idx < argument.Length)
        {
            char c = argument[idx++];
            if (c == '\\')
            {
                int backslashes = 1;
                while (idx < argument.Length && argument[idx] == '\\')
                {
                    backslashes++;
                    idx++;
                }

                if (idx == argument.Length)
                {
                    sb.Append('\\', backslashes * 2);
                }
                else if (argument[idx] == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    idx++;
                }
                else
                {
                    sb.Append('\\', backslashes);
                }
            }
            else if (c == '"')
            {
                sb.Append('\\');
                sb.Append('"');
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append('"');
    }

    private static bool NeedsQuotes(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is ' ' or '\t' or '"' or '\n' or '\v')
            {
                return true;
            }
        }
        return false;
    }

    private static unsafe nint CreateKillOnCloseJob()
    {
        nint job = CreateJobObject(0, null);
        if (job == 0)
        {
            return 0;
        }

        JobObjectExtendedLimitInfo info = default;
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &info, (uint)sizeof(JobObjectExtendedLimitInfo)))
        {
            CloseHandle(job);
            return 0;
        }
        return job;
    }

    private static void CloseIfValid(ref nint handle)
    {
        if (handle != 0 && handle != -1)
        {
            CloseHandle(handle);
        }
        handle = 0;
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private sealed class WaitCleanup(TaskCompletionSource source)
    {
        private readonly Lock _gate = new();
        private bool _done;
        private RegisteredWaitHandle? _waitReg;
        private CancellationTokenRegistration _tokenReg;
        private bool _hasTokenReg;

        public void AttachWait(RegisteredWaitHandle waitReg)
        {
            bool disposeNow;
            lock (_gate)
            {
                disposeNow = _done;
                if (!disposeNow)
                {
                    _waitReg = waitReg;
                }
            }
            if (disposeNow)
            {
                waitReg.Unregister(null);
            }
        }

        public void AttachToken(CancellationTokenRegistration tokenReg)
        {
            bool disposeNow;
            lock (_gate)
            {
                disposeNow = _done;
                if (!disposeNow)
                {
                    _tokenReg = tokenReg;
                    _hasTokenReg = true;
                }
            }
            if (disposeNow)
            {
                tokenReg.Dispose();
            }
        }

        public void Complete() => Finish(canceled: false);

        public void Cancel() => Finish(canceled: true);

        private void Finish(bool canceled)
        {
            RegisteredWaitHandle? waitReg;
            CancellationTokenRegistration tokenReg = default;
            bool hasToken;
            lock (_gate)
            {
                if (_done)
                {
                    return;
                }
                _done = true;
                waitReg = _waitReg;
                _waitReg = null;
                hasToken = _hasTokenReg;
                if (hasToken)
                {
                    tokenReg = _tokenReg;
                    _tokenReg = default;
                    _hasTokenReg = false;
                }
            }

            if (hasToken)
            {
                tokenReg.Dispose();
            }
            waitReg?.Unregister(null);
            if (canceled)
            {
                source.TrySetCanceled();
            }
            else
            {
                source.TrySetResult();
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint jobAttributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreatePipe(out nint readPipe, out nint writePipe, SecurityAttributes* attributes, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint attributeList, uint attributeCount, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UpdateProcThreadAttribute(
        nint attributeList,
        uint flags,
        nuint attribute,
        void* value,
        nuint size,
        nint previousValue,
        nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint attributeList);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        SecurityAttributes* securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcess(
        string? applicationName,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        nint environment,
        string? currentDirectory,
        StartupInfoExW* startupInfo,
        ProcessInformation* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(nint thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInfo
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInfo
    {
        public JobObjectBasicLimitInfo BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
