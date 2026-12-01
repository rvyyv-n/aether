using System.Diagnostics;

namespace Aether.Core.Playback.Streams;

public sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, CancellationToken ct);
}

public sealed class DefaultProcessRunner : IProcessRunner
{
    public async Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ct.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(string.Concat("Failed to start process: ", startInfo.FileName));
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new StreamResolutionException(StreamFailureReason.YtDlpMissing, "yt-dlp executable was not found.", inner: ex);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessRunResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // Process may have already exited
            }
            try
            {
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort wait for process-tree teardown.
            }
            _ = ObservePipeAsync(stdoutTask);
            _ = ObservePipeAsync(stderrTask);
            throw;
        }
    }

    private static async Task ObservePipeAsync(Task<string> pipeTask)
    {
        try
        {
            await pipeTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Pipe closed when the process tree was terminated.
        }
    }
}
