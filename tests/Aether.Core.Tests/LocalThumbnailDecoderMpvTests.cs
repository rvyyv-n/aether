using System.Collections.Concurrent;
using System.Diagnostics;
using Aether.Core.Interop.Mpv;
using Aether.Core.Playback.Thumbnails;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

[Collection("MpvRenderParamBlock.LiveBlocks")]
public sealed class LocalThumbnailDecoderMpvTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aether-thumbs-" + Guid.NewGuid().ToString("N"));

    public LocalThumbnailDecoderMpvTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [MpvFact]
    public async Task SoftwareRenderer_Decodes_Distinct_Frames_Across_Seeks_With_Zero_Leaks()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string clip = CreateSampleClip(ffmpeg!);
        long blocksBefore = MpvRenderParamBlock.LiveBlocks;

        var decoded = new ConcurrentDictionary<int, ThumbnailFrame>();
        var firstReady = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        using (var decoder = new LocalThumbnailDecoder((path, bucket, frame) =>
        {
            decoded[bucket] = frame;
            if (bucket == 0)
            {
                firstReady.TrySetResult(frame);
            }
            else if (bucket == 3)
            {
                secondReady.TrySetResult(frame);
            }
        }))
        {
            decoder.Request(clip, bucket: 0, targetSeconds: 0.2);
            ThumbnailFrame frame1 = await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.InRange(frame1.Width, 64, ThumbnailTiming.DefaultMaxWidth);
            Assert.InRange(frame1.Height, 36, ThumbnailTiming.DefaultMaxHeight);
            Assert.Equal(frame1.Width * frame1.Height * 4, frame1.BgraPixels.Length);
            Assert.Equal(0xFF, frame1.BgraPixels[3]);
            Assert.True(decoder.TryGetCached(clip, 0, out ThumbnailFrame cached1));
            Assert.Same(frame1, cached1);

            decoder.Request(clip, bucket: 3, targetSeconds: 3.0);
            ThumbnailFrame frame2 = await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(frame1.Width, frame2.Width);
            Assert.Equal(frame1.Height, frame2.Height);
            Assert.Equal(0xFF, frame2.BgraPixels[3]);
            Assert.False(frame1.BgraPixels.AsSpan().SequenceEqual(frame2.BgraPixels));

            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
        Assert.Equal(blocksBefore, MpvRenderParamBlock.LiveBlocks);
    }

    [MpvFact]
    public async Task Decoder_IsLazyOnConstruction_DisposesOnResetAndIdleTimeout_AndRecreatesCleanly()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string clip = CreateSampleClip(ffmpeg!);
        long blocksBefore = MpvRenderParamBlock.LiveBlocks;

        var firstReady = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        using (var decoder = new LocalThumbnailDecoder(
            (_, bucket, frame) =>
            {
                if (bucket == 0) firstReady.TrySetResult(frame);
                else if (bucket == 2) secondReady.TrySetResult(frame);
            },
            cacheCapacity: 16,
            idleTimeout: TimeSpan.FromMilliseconds(350)))
        {
            // Strictly lazy: no worker thread or native mpv core until the first hover request.
            Assert.False(decoder.IsEngineActive);
            Assert.False(decoder.IsWorkerRunning);

            decoder.Request(clip, bucket: 0, targetSeconds: 0.2);
            ThumbnailFrame frame1 = await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(frame1.Width > 0 && frame1.Height > 0);
            Assert.True(decoder.IsEngineActive);

            // Idle timeout disposes native mpv/render handles and stops the background thread cleanly.
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
            Assert.True(MpvContext.WaitForDestroyedCores(5000));

            // Subsequent hover seamlessly spins up a fresh lazy core and decodes a new bucket.
            decoder.Request(clip, bucket: 2, targetSeconds: 2.0);
            ThumbnailFrame frame2 = await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(frame2.Width > 0 && frame2.Height > 0);
            Assert.True(decoder.IsEngineActive);

            // Explicit Reset() immediately tears down native handles instead of keeping a warm core lingering.
            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
        Assert.Equal(blocksBefore, MpvRenderParamBlock.LiveBlocks);
    }

    [MpvFact]
    public async Task SoftwareRenderer_4KHevcRapidHoverSweep_BoundedLatencyZeroStaleAndCleanTeardown()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg) || !HasEncoder(ffmpeg!, "libx265"))
        {
            return;
        }

        string clip = Create4KHevcClip(ffmpeg!);
        long blocksBefore = MpvRenderParamBlock.LiveBlocks;

        const int totalRequests = 60;
        const int finalBucket = totalRequests - 1;
        var emittedBuckets = new ConcurrentQueue<int>();
        var finalReady = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleAfterFinal = new ConcurrentQueue<int>();
        int sawFinal = 0;

        using (var decoder = new LocalThumbnailDecoder((_, bucket, frame) =>
        {
            emittedBuckets.Enqueue(bucket);
            if (Volatile.Read(ref sawFinal) != 0 && bucket != finalBucket)
            {
                staleAfterFinal.Enqueue(bucket);
            }
            if (bucket == finalBucket)
            {
                Volatile.Write(ref sawFinal, 1);
                finalReady.TrySetResult(frame);
            }
        }))
        {
            // Fire 60 rapid hover-scrub requests across the 4 s 4K HEVC clip in a tight sweep.
            for (int i = 0; i < totalRequests; i++)
            {
                double targetSeconds = 3.8 * i / (totalRequests - 1);
                decoder.Request(clip, bucket: i, targetSeconds: targetSeconds);
                if (i % 10 == 0)
                {
                    await Task.Delay(2);
                }
            }

            var settleSw = Stopwatch.StartNew();
            ThumbnailFrame finalFrame = await finalReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            settleSw.Stop();

            Assert.InRange(finalFrame.Width, 64, ThumbnailTiming.DefaultMaxWidth);
            Assert.InRange(finalFrame.Height, 36, ThumbnailTiming.DefaultMaxHeight);
            Assert.Equal(finalFrame.Width * finalFrame.Height * 4, finalFrame.BgraPixels.Length);
            Assert.Equal(0xFF, finalFrame.BgraPixels[3]);
            Assert.True(settleSw.Elapsed < TimeSpan.FromSeconds(8),
                $"4K HEVC final hover frame took {settleSw.Elapsed.TotalMilliseconds:F0} ms after sweep.");

            // Allow a short window to verify no stale in-flight frame emits after the final target.
            await Task.Delay(200);
            Assert.Empty(staleAfterFinal);

            // Cache-hit after an uncached request must supersede the slow background request so it never emits stale.
            int afterCacheHitStale = 0;
            decoder.Request(clip, bucket: 17, targetSeconds: 1.1);
            decoder.Request(clip, bucket: finalBucket, targetSeconds: 3.8); // cached hit -> cancels bucket 17
            await Task.Delay(250);
            while (emittedBuckets.TryDequeue(out int b))
            {
                if (Volatile.Read(ref sawFinal) != 0 && b == 17)
                {
                    afterCacheHitStale++;
                }
            }
            Assert.Equal(0, afterCacheHitStale);

            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
        Assert.Equal(blocksBefore, MpvRenderParamBlock.LiveBlocks);
    }

    [MpvFact]
    public async Task Decoder_ConcurrentRequestResetIdleTeardownAndDispose_NoRacesOrNativeLeaks()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string clip = CreateSampleClip(ffmpeg!);
        long blocksBefore = MpvRenderParamBlock.LiveBlocks;
        int decodedCount = 0;

        for (int round = 0; round < 3; round++)
        {
            using var decoder = new LocalThumbnailDecoder(
                (_, _, _) => Interlocked.Increment(ref decodedCount),
                cacheCapacity: 4,
                idleTimeout: TimeSpan.FromMilliseconds(35));

            var workers = new Task[3];
            for (int t = 0; t < workers.Length; t++)
            {
                int workerId = t;
                workers[t] = Task.Run(() =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        int bucket = (round * 100) + (workerId * 30) + i;
                        decoder.Request(clip, bucket, (i % 4) * 0.8 + 0.1);
                        if (i % 4 == 0)
                        {
                            Thread.Sleep(40); // collide with idle timeout teardown
                        }
                        if (i % 3 == 0)
                        {
                            decoder.Reset();
                        }
                        else if (i % 5 == 0)
                        {
                            decoder.CancelPending();
                        }
                    }
                });
            }

            await Task.WhenAll(workers);
            // Request immediately followed by Dispose() to exercise concurrent teardown + Dispose().
            decoder.Request(clip, bucket: 900 + round, targetSeconds: 1.0);
            decoder.Reset();
            decoder.Request(clip, bucket: 950 + round, targetSeconds: 2.0);
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
        Assert.Equal(blocksBefore, MpvRenderParamBlock.LiveBlocks);
    }

    private static bool HasEncoder(string ffmpeg, string encoderName)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-encoders");
        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }
        string output = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit(5000);
        return process.ExitCode == 0 && output.Contains(encoderName, StringComparison.OrdinalIgnoreCase);
    }

    private string Create4KHevcClip(string ffmpeg)
    {
        string clip = Path.Combine(_dir, "sample-4k-hevc.mp4");
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in new[]
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=3840x2160:rate=24:duration=4",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error:keyint=24:min-keyint=24",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            clip,
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)!;
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(45000) && process.ExitCode == 0, $"ffmpeg 4K HEVC encode failed: {stderr}");
        return clip;
    }

    private string CreateSampleClip(string ffmpeg)
    {
        string clip = Path.Combine(_dir, "sample.mp4");
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[]
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=4",
            "-c:v", "libx264", "-g", "15", "-pix_fmt", "yuv420p",
            clip,
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return clip;
    }
}
