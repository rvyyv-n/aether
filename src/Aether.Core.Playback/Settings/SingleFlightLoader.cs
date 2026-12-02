namespace Aether.Core.Playback.Settings;

/// <summary>
/// Coordinates a single lazy load shared across both async background callers and synchronous callers.
/// Guarantees the underlying <c>load</c> runs at most once and that every caller waits until loading has
/// actually finished before reading or mutating the store.
/// </summary>
public sealed class SingleFlightLoader(Action load)
{
    private readonly Action _load = load ?? throw new ArgumentNullException(nameof(load));
    private readonly Lock _gate = new();
    private Task? _task;

    /// <summary>True once the single-flight load has completed successfully.</summary>
    public bool IsLoaded => Volatile.Read(ref _task)?.IsCompletedSuccessfully == true;

    /// <summary>Starts loading on a background thread once and returns the shared task for all callers.</summary>
    public Task EnsureLoadedAsync()
    {
        Task? task = Volatile.Read(ref _task);
        if (task is not null)
        {
            return task;
        }
        lock (_gate)
        {
            return _task ??= Task.Run(_load);
        }
    }

    /// <summary>
    /// Ensures the single-flight load has completed. If loading is already in flight on another thread,
    /// waits on that exact task; otherwise runs synchronously on the calling thread while sharing
    /// completion with any concurrent callers.
    /// </summary>
    public void EnsureLoaded()
    {
        Task? task = Volatile.Read(ref _task);
        if (task is not null)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        TaskCompletionSource? tcs = null;
        lock (_gate)
        {
            if (_task is not null)
            {
                task = _task;
            }
            else
            {
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _task = tcs.Task;
            }
        }

        if (task is not null)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        try
        {
            _load();
            tcs!.SetResult();
        }
        catch (Exception ex)
        {
            tcs!.SetException(ex);
            throw;
        }
    }
}
