using System.Diagnostics;
using System.Globalization;
using Aether.Core.Playback.Streams;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

public sealed class StreamProcessTreeResilienceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aether-proctree-" + Guid.NewGuid().ToString("N"));
    private readonly List<int> _spawnedChildPids = [];

    public StreamProcessTreeResilienceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (int pid in _spawnedChildPids)
        {
            TryKillPid(pid);
        }
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task DefaultProcessRunner_MidResolveCancellation_KillsEntireProcessTree_WithZeroOrphans()
    {
        string pidFile = Path.Combine(_dir, "child-cancel.pid");
        string scriptPath = CreateChildTreeBatchScript(pidFile);

        var resolver = new YtDlpStreamResolver(new DefaultProcessRunner());
        var options = new StreamResolutionOptions
        {
            YtDlpPath = scriptPath,
            FormatSelectorOverride = "best",
            Timeout = TimeSpan.FromSeconds(30),
            BypassCache = true,
        };

        using var cts = new CancellationTokenSource();
        Task<ResolvedStream> resolveTask = resolver.ResolveAsync("https://example.com/watch?v=cancel", options, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        Assert.True(IsProcessAlive(childPid), "Grandchild process should be running before cancellation.");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolveTask);

        bool childExited = TestWait.ForCondition(() => !IsProcessAlive(childPid), timeoutMs: 5000);
        Assert.True(childExited, $"Orphan grandchild process {childPid} survived YtDlpStreamResolver cancellation.");
    }

    [Fact]
    public async Task DefaultProcessRunner_RootExitsEarlyWhileGrandchildInheritsStdout_CancellationKillsGrandchildWithoutHanging()
    {
        string pidFile = Path.Combine(_dir, "detached-grandchild.pid");
        string scriptPath = CreateEarlyExitGrandchildBatchScript(pidFile);

        var runner = new DefaultProcessRunner();
        var psi = new ProcessStartInfo(scriptPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var cts = new CancellationTokenSource();
        Task<ProcessRunResult> runTask = runner.RunAsync(psi, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        Assert.True(IsProcessAlive(childPid), "Grandchild inheriting stdout should be running.");

        // Give the root .cmd time to exit while the grandchild keeps stdout open.
        await Task.Delay(250);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5)));

        bool childExited = TestWait.ForCondition(() => !IsProcessAlive(childPid), timeoutMs: 5000);
        Assert.True(childExited, $"Orphan grandchild {childPid} survived cancellation after root exited early.");
    }

    [Fact]
    public async Task DefaultProcessRunner_Timeout_KillsEntireProcessTree_WithZeroOrphans()
    {
        string pidFile = Path.Combine(_dir, "child-timeout.pid");
        string scriptPath = CreateChildTreeBatchScript(pidFile);

        var resolver = new YtDlpStreamResolver(new DefaultProcessRunner());
        var options = new StreamResolutionOptions
        {
            YtDlpPath = scriptPath,
            FormatSelectorOverride = "best",
            Timeout = TimeSpan.FromMilliseconds(1500),
            BypassCache = true,
        };

        StreamResolutionException ex = await Assert.ThrowsAsync<StreamResolutionException>(
            () => resolver.ResolveAsync("https://example.com/watch?v=timeout", options));

        Assert.Equal(StreamFailureReason.Offline, ex.Reason);

        if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int childPid))
        {
            _spawnedChildPids.Add(childPid);
            bool childExited = TestWait.ForCondition(() => !IsProcessAlive(childPid), timeoutMs: 5000);
            Assert.True(childExited, $"Orphan grandchild process {childPid} survived YtDlpStreamResolver timeout.");
        }
    }

    [Fact]
    public async Task YtDlpStreamResolver_NonZeroOfflineError_ClassifiesAndDoesNotCache()
    {
        string scriptPath = Path.Combine(_dir, "fake-offline.cmd");
        File.WriteAllText(scriptPath, "@echo off\r\necho ERROR: Unable to download webpage: Failed to resolve host 1>&2\r\nexit /b 1\r\n");

        var resolver = new YtDlpStreamResolver(new DefaultProcessRunner());
        var options = new StreamResolutionOptions
        {
            YtDlpPath = scriptPath,
            FormatSelectorOverride = "best",
            Timeout = TimeSpan.FromSeconds(5),
        };

        StreamResolutionException first = await Assert.ThrowsAsync<StreamResolutionException>(
            () => resolver.ResolveAsync("https://example.com/watch?v=offline", options));
        Assert.Equal(StreamFailureReason.Offline, first.Reason);

        // Replacing the script with a valid response proves the failed result was not cached.
        File.WriteAllText(scriptPath, "@echo off\r\necho {\"title\":\"Recovered\",\"url\":\"https://cdn.example/ok.mp4\"}\r\nexit /b 0\r\n");
        ResolvedStream recovered = await resolver.ResolveAsync("https://example.com/watch?v=offline", options);
        Assert.Equal("https://cdn.example/ok.mp4", recovered.StreamUrl);
        Assert.Equal("Recovered", recovered.Title);
    }

    /// <summary>
    /// Creates a real .cmd wrapper that spawns a child PowerShell process which writes its own PID and sleeps 60 s,
    /// mirroring a multi-process yt-dlp / Python child tree.
    /// </summary>
    private string CreateChildTreeBatchScript(string pidFile)
    {
        string psScript = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".ps1");
        File.WriteAllText(psScript,
            $"[IO.File]::WriteAllText('{pidFile.Replace("'", "''")}', $PID.ToString()); Start-Sleep -Seconds 60");

        string cmdPath = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".cmd");
        File.WriteAllText(cmdPath,
            $"@echo off\r\npowershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{psScript}\"\r\n");
        return cmdPath;
    }

    /// <summary>
    /// Creates a .cmd wrapper that spawns a grandchild inheriting stdout/stderr and exits immediately,
    /// verifying Job Object ownership + cancellable pipe drains prevent cancellation hangs and orphan leaks.
    /// </summary>
    private string CreateEarlyExitGrandchildBatchScript(string pidFile)
    {
        string psScript = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".ps1");
        File.WriteAllText(psScript,
            $"[IO.File]::WriteAllText('{pidFile.Replace("'", "''")}', $PID.ToString()); Write-Output 'started'; Start-Sleep -Seconds 60");

        string cmdPath = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".cmd");
        File.WriteAllText(cmdPath,
            $"@echo off\r\nstart \"\" /b powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{psScript}\"\r\nexit /b 0\r\n");
        return cmdPath;
    }

    private static async Task<int> WaitForPidFileAsync(string pidFile, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (File.Exists(pidFile))
            {
                try
                {
                    string text = File.ReadAllText(pidFile).Trim();
                    if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
                    {
                        return pid;
                    }
                }
                catch (IOException)
                {
                }
            }
            await Task.Delay(40);
        }
        throw new TimeoutException($"Child process did not write PID file '{pidFile}' within {timeoutMs} ms.");
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryKillPid(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(2000);
            }
        }
        catch
        {
        }
    }
}
