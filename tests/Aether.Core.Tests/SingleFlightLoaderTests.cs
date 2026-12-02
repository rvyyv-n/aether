using Aether.Core.Playback.Recents;
using Aether.Core.Playback.Resume;
using Aether.Core.Playback.Settings;
using Xunit;

namespace Aether.Core.Tests;

public sealed class SingleFlightLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EnsureLoaded_ConcurrentAsyncAndSyncCallers_RunsOnce_AndSyncWaitsForCompletion()
    {
        var storage = new BlockingStorage();
        var seed = new ResumeStore(storage);
        seed.Save(@"D:\Videos\clip.mp4", position: 42.5, duration: 180.0, Now);

        storage.BlockReads = true;
        var resume = new ResumeStore(storage);
        var loader = new SingleFlightLoader(resume.Load);

        Task asyncLoad = loader.EnsureLoadedAsync();
        Assert.True(storage.ReadEntered.Wait(TimeSpan.FromSeconds(5)));

        // A synchronous caller arriving while the async load is still in flight MUST block until Load() finishes.
        var syncReturned = new ManualResetEventSlim(false);
        double? observedPosition = null;
        Task syncCaller = Task.Run(() =>
        {
            loader.EnsureLoaded();
            observedPosition = resume.TryGet(@"D:\Videos\clip.mp4");
            syncReturned.Set();
        });

        Assert.False(syncReturned.Wait(TimeSpan.FromMilliseconds(150)),
            "Synchronous EnsureLoaded() returned before the in-flight Load() finished.");

        storage.ReleaseReads.Set();
        await Task.WhenAll(asyncLoad, syncCaller).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(loader.IsLoaded);
        Assert.Equal(1, storage.ReadCount);
        Assert.Equal(42.5, observedPosition);
    }

    [Fact]
    public async Task EnsureLoaded_SyncCallerFirst_SharesCompletionWithConcurrentAsyncCallers()
    {
        var storage = new BlockingStorage();
        var seed = new ResumeStore(storage);
        seed.Save(@"D:\Videos\sync-first.mp4", position: 19.0, duration: 120.0, Now);

        storage.BlockReads = true;
        var resume = new ResumeStore(storage);
        var loader = new SingleFlightLoader(resume.Load);

        Task syncFirst = Task.Run(loader.EnsureLoaded);
        Assert.True(storage.ReadEntered.Wait(TimeSpan.FromSeconds(5)));

        Task asyncWaiter = loader.EnsureLoadedAsync();
        Assert.False(asyncWaiter.IsCompleted);

        storage.ReleaseReads.Set();
        await Task.WhenAll(syncFirst, asyncWaiter).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, storage.ReadCount);
        Assert.Equal(19.0, resume.TryGet(@"D:\Videos\sync-first.mp4"));
    }

    [Fact]
    public async Task ColdMutation_AwaitsSingleFlightLoad_PreservesExistingRecents()
    {
        var storage = new BlockingStorage();
        var previousSession = new RecentsStore(storage);
        previousSession.Add(@"D:\Videos\older.mp4", "older.mp4", Now.AddHours(-2));
        previousSession.Add(@"D:\Videos\recent.mp4", "recent.mp4", Now.AddHours(-1));

        // Simulate a cold CLI file launch: fresh RecentsStore that has not been loaded on Home yet.
        var coldRecents = new RecentsStore(storage);
        var loader = new SingleFlightLoader(coldRecents.Load);

        await Task.Run(async () =>
        {
            await loader.EnsureLoadedAsync().ConfigureAwait(false);
            coldRecents.Add(@"D:\Videos\cli-opened.mp4", "cli-opened.mp4", Now);
        });

        Assert.Equal(1, storage.ReadCount);

        var reloaded = new RecentsStore(storage);
        reloaded.Load();
        Assert.Equal(
            [@"D:\Videos\cli-opened.mp4", @"D:\Videos\recent.mp4", @"D:\Videos\older.mp4"],
            reloaded.Items.Select(i => i.Location));
    }

    private sealed class BlockingStorage : ISettingsStorage
    {
        private string? _content;
        private int _readCount;

        public bool BlockReads { get; set; }
        public int ReadCount => Volatile.Read(ref _readCount);
        public ManualResetEventSlim ReadEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseReads { get; } = new(false);

        public string? Read()
        {
            Interlocked.Increment(ref _readCount);
            if (BlockReads)
            {
                ReadEntered.Set();
                ReleaseReads.Wait(TimeSpan.FromSeconds(5));
            }
            return _content;
        }

        public void Write(string content) => _content = content;
    }
}
