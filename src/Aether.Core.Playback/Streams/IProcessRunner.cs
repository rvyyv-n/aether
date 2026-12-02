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

        ProcessJobObject process;
        try
        {
            process = ProcessJobObject.Start(startInfo);
        }
        catch (Exception ex) when (ex is FileNotFoundException or System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 })
        {
            throw new StreamResolutionException(StreamFailureReason.YtDlpMissing, "yt-dlp executable was not found.", inner: ex);
        }

        using (process)
        {
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                string stdout = await stdoutTask.WaitAsync(ct).ConfigureAwait(false);
                string stderr = await stderrTask.WaitAsync(ct).ConfigureAwait(false);
                return new ProcessRunResult(process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                process.Terminate();
                try
                {
                    using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort wait for process-tree teardown.
                }
                Task observeOut = ObservePipeAsync(stdoutTask);
                Task observeErr = ObservePipeAsync(stderrTask);
                try
                {
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await Task.WhenAll(observeOut, observeErr).WaitAsync(drainCts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort wait for inherited pipe closure after job termination.
                }
                throw;
            }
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
