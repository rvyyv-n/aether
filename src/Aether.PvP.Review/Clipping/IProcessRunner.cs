using System.ComponentModel;

namespace Aether.PvP.Review.Clipping;

public sealed record ProcessOutcome(int ExitCode, string StandardError);

// Everything that launches ffmpeg for the re-encode path goes through here so tests can fake it.
public interface IProcessRunner
{
    // stdoutConsumer reads standard output until it ends. Standard error is always collected.
    // Cancelling kills the whole process tree and rethrows OperationCanceledException once it has exited.
    Task<ProcessOutcome> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<TextReader, Task>? stdoutConsumer,
        CancellationToken ct);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public async Task<ProcessOutcome> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<TextReader, Task>? stdoutConsumer,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        ProcessJobObject process;
        try
        {
            process = ProcessJobObject.Start(fileName, arguments);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            throw new FileNotFoundException($"FFmpeg could not be started from '{fileName}'.", fileName, ex);
        }

        using (process)
        {
            // Both pipes are read from the start: a full pipe blocks ffmpeg and the exit never comes.
            Task stdout = DrainAsync(process.StandardOutput, stdoutConsumer);
            Task<string> stderr = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                await stdout.WaitAsync(ct).ConfigureAwait(false);
                string errors = await stderr.WaitAsync(ct).ConfigureAwait(false);
                return new ProcessOutcome(process.ExitCode, errors);
            }
            catch (OperationCanceledException)
            {
                process.Terminate();
                // The .part can't be deleted while ffmpeg or a descendant still holds it open.
                try
                {
                    using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                Task observeOut = ObserveAsync(stdout);
                Task observeErr = ObserveAsync(stderr);
                try
                {
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await Task.WhenAll(observeOut, observeErr).WaitAsync(drainCts.Token).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                throw;
            }
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { /* pipe closed on cancel */ }
    }

    private static async Task DrainAsync(StreamReader reader, Func<TextReader, Task>? consumer)
    {
        try
        {
            if (consumer is not null)
                await consumer(reader).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A faulty progress callback must not break the export; the pipe is still drained below.
        }
        finally
        {
            // A consumer that stops early or throws must not leave the pipe unread.
            await reader.ReadToEndAsync().ConfigureAwait(false);
        }
    }
}
