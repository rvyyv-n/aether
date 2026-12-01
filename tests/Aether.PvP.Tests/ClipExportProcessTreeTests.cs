using System.Diagnostics;
using System.Globalization;
using Aether.PvP.Review.Clipping;
using Xunit;

namespace Aether.PvP.Tests;

public sealed class ClipExportProcessTreeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aether-clip-proctree-" + Guid.NewGuid().ToString("N"));
    private readonly List<int> _spawnedChildPids = [];

    public ClipExportProcessTreeTests() => Directory.CreateDirectory(_dir);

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
    public async Task FastStreamCopy_MidExportCancellation_KillsProcessTree_AndDeletesPartialFile()
    {
        string source = Path.Combine(_dir, "source.mp4");
        File.WriteAllBytes(source, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        string outDir = Path.Combine(_dir, "out-fast");
        string pidFile = Path.Combine(_dir, "fast-child.pid");
        string fakeFfmpeg = CreateChildTreeExportScript(pidFile, outDir);

        using var service = new ClipExportService(ffmpegPath: fakeFfmpeg);
        using var cts = new CancellationTokenSource();
        var request = new ClipRequest(source, StartTimeSeconds: 0, EndTimeSeconds: 5, DestinationDirectory: outDir, Mode: ExportMode.Fast);

        Task<ClipResult> exportTask = service.ExportAsync(request, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        Assert.True(IsProcessAlive(childPid), "Grandchild process should be alive before export cancellation.");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exportTask);

        Assert.True(WaitForProcessExit(childPid, 5000), $"Orphan grandchild process {childPid} survived fast export cancellation.");
        Assert.Empty(Directory.GetFiles(outDir, "*.part"));
        Assert.Empty(Directory.GetFiles(outDir, "*.mp4"));
    }

    [Fact]
    public async Task PreciseExport_MidExportCancellation_KillsProcessTree_AndDeletesPartialFile()
    {
        string source = Path.Combine(_dir, "source-precise.mp4");
        File.WriteAllBytes(source, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        string outDir = Path.Combine(_dir, "out-precise");
        string pidFile = Path.Combine(_dir, "precise-child.pid");
        string fakeFfmpeg = CreateChildTreeExportScript(pidFile, outDir);

        using var service = new ClipExportService(
            ffmpegPath: fakeFfmpeg,
            runner: new SystemProcessRunner(),
            detector: new FixedEncoderDetector([VideoEncoder.X264]));
        using var cts = new CancellationTokenSource();
        var request = new ClipRequest(source, StartTimeSeconds: 0, EndTimeSeconds: 5, DestinationDirectory: outDir, Mode: ExportMode.Precise);

        Task<ClipResult> exportTask = service.ExportAsync(request, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        Assert.True(IsProcessAlive(childPid), "Grandchild process should be alive before precise export cancellation.");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exportTask);

        Assert.True(WaitForProcessExit(childPid, 5000), $"Orphan grandchild process {childPid} survived precise export cancellation.");
        Assert.Empty(Directory.GetFiles(outDir, "*.part"));
        Assert.Empty(Directory.GetFiles(outDir, "*.mp4"));
    }

    [Fact]
    public async Task PreWarmAsync_Cancellation_KillsProcessTree_WithZeroOrphans()
    {
        string pidFile = Path.Combine(_dir, "prewarm-child.pid");
        string fakeFfmpeg = CreateChildTreeExportScript(pidFile, _dir);

        using var service = new ClipExportService(ffmpegPath: fakeFfmpeg);
        using var cts = new CancellationTokenSource();

        Task preWarmTask = service.PreWarmAsync(fakeFfmpeg, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preWarmTask);
        Assert.False(service.IsFfmpegAvailable);
        Assert.True(WaitForProcessExit(childPid, 5000), $"Orphan grandchild process {childPid} survived PreWarmAsync cancellation.");
    }

    [Fact]
    public async Task SystemProcessRunner_RootExitsEarlyWhileGrandchildInheritsStdout_CancellationKillsGrandchildWithoutHanging()
    {
        string pidFile = Path.Combine(_dir, "detached-clip-grandchild.pid");
        string psScript = Path.Combine(_dir, "detached-clip-grandchild.ps1");
        File.WriteAllText(psScript,
            $"[IO.File]::WriteAllText('{pidFile.Replace("'", "''")}', $PID.ToString()); Write-Output 'started'; Start-Sleep -Seconds 60");

        string cmdPath = Path.Combine(_dir, "detached-clip-grandchild.cmd");
        File.WriteAllText(cmdPath,
            $"@echo off\r\nstart \"\" /b powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{psScript}\"\r\nexit /b 0\r\n");

        var runner = new SystemProcessRunner();
        using var cts = new CancellationTokenSource();
        Task<ProcessOutcome> runTask = runner.RunAsync(cmdPath, [], stdoutConsumer: null, cts.Token);

        int childPid = await WaitForPidFileAsync(pidFile, timeoutMs: 8000);
        _spawnedChildPids.Add(childPid);
        Assert.True(IsProcessAlive(childPid), "Grandchild inheriting stdout should be running.");

        await Task.Delay(250);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(WaitForProcessExit(childPid, 5000),
            $"Orphan grandchild process {childPid} survived SystemProcessRunner cancellation after root exited early.");
    }

    private string CreateChildTreeExportScript(string pidFile, string outDir)
    {
        Directory.CreateDirectory(outDir);
        string psScript = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".ps1");
        // Write PID and hold an open handle on any .part file in outDir if one exists while sleeping.
        File.WriteAllText(psScript,
            $"$part = Get-ChildItem -Path '{outDir.Replace("'", "''")}' -Filter '*.part' -ErrorAction SilentlyContinue | Select-Object -First 1\r\n" +
            "$stream = $null\r\n" +
            "if ($part) { $stream = [IO.File]::Open($part.FullName, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite); $stream.WriteByte(42); $stream.Flush() }\r\n" +
            $"[IO.File]::WriteAllText('{pidFile.Replace("'", "''")}', $PID.ToString())\r\n" +
            "try { Start-Sleep -Seconds 60 } finally { if ($stream) { $stream.Dispose() } }\r\n");

        string cmdPath = Path.Combine(_dir, Path.GetFileNameWithoutExtension(pidFile) + ".cmd");
        File.WriteAllText(cmdPath,
            $"@echo off\r\npowershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{psScript}\"\r\n");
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

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }
            Thread.Sleep(40);
        }
        return !IsProcessAlive(pid);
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

    private sealed class FixedEncoderDetector(IReadOnlyList<VideoEncoder> encoders) : IHardwareEncoderDetector
    {
        public Task<IReadOnlyList<VideoEncoder>> GetAvailableEncodersAsync(CancellationToken ct = default) =>
            Task.FromResult(encoders);

        public void ReportFailure(VideoEncoder encoder)
        {
        }
    }
}
