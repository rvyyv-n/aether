using System.Diagnostics;
using Aether.Core.Interop.Mpv;
using Aether.Core.Playback;
using Aether.Core.Playback.Recents;
using Aether.Core.Playback.Resume;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Thumbnails;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

[Collection("MpvRenderParamBlock.LiveBlocks")]
public sealed class DifficultMediaMpvTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aether-diffmedia-" + Guid.NewGuid().ToString("N"));

    public DifficultMediaMpvTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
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

    [MpvFact]
    public async Task RotatedPortraitClips_90And270Degrees_ReportEffectivePortraitDimensions_PlayAndThumbnail()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string baseClip = Path.Combine(_dir, "portrait-base.mp4");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=3",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            baseClip);

        foreach (int rotationDegrees in new[] { 90, 270 })
        {
            string clip = Path.Combine(_dir, $"portrait-{rotationDegrees}.mp4");
            // Remux with display_rotation input option to embed authentic MP4 tkhd display-matrix rotation
            // metadata (coded 640x360, effective display 360x640).
            RunFfmpeg(ffmpeg!,
                "-v", "error", "-y",
                "-display_rotation", rotationDegrees.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", baseClip,
                "-c", "copy",
                clip);

            using (var mpv = CreateHeadlessContext())
            {
                var vm = new PlayerViewModel();
                var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
                dispatcher.ObserveAll(mpv);
                using var loop = new MpvEventLoop(mpv, dispatcher);
                loop.Start();

                mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(clip), "replace"));

                bool played = TestWait.ForCondition(() =>
                {
                    dispatcher.Flush();
                    return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.3 && vm.VideoWidth > 0 && vm.VideoHeight > 0;
                }, 8000);

                Assert.True(played, $"Rotated {rotationDegrees}° clip stalled (status={vm.Status}, pos={vm.Position}, dims={vm.VideoWidth}x{vm.VideoHeight}).");
                // Effective rotated display dimensions must be portrait (360x640), while coded dimensions remain landscape (640x360).
                Assert.Equal(360, vm.VideoWidth);
                Assert.Equal(640, vm.VideoHeight);
                Assert.Equal(640, vm.CodedWidth);
                Assert.Equal(360, vm.CodedHeight);
                Assert.True(loop.Stop(5000));
            }

            var thumbTcs = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var decoder = new LocalThumbnailDecoder((_, _, frame) => thumbTcs.TrySetResult(frame)))
            {
                decoder.Request(clip, bucket: 0, targetSeconds: 0.5);
                ThumbnailFrame thumb = await thumbTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(thumb.Height > thumb.Width, $"Expected portrait thumbnail for {rotationDegrees}° clip, got {thumb.Width}x{thumb.Height}.");
            }
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    [MpvFact]
    public async Task RotatedLandscapeFromPortraitEncodedClips_90And270Degrees_ProduceLandscapeThumbnails()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        // Portrait-encoded 360x640 base clip rotated 90°/270° must display and thumbnail as landscape (640x360).
        string baseClip = Path.Combine(_dir, "portrait-coded-base.mp4");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=360x640:rate=30:duration=3",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            baseClip);

        foreach (int rotationDegrees in new[] { 90, 270 })
        {
            string clip = Path.Combine(_dir, $"portrait-coded-rot-{rotationDegrees}.mp4");
            RunFfmpeg(ffmpeg!,
                "-v", "error", "-y",
                "-display_rotation", rotationDegrees.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", baseClip,
                "-c", "copy",
                clip);

            var thumbTcs = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var decoder = new LocalThumbnailDecoder((_, _, frame) => thumbTcs.TrySetResult(frame)))
            {
                decoder.Request(clip, bucket: 0, targetSeconds: 0.5);
                ThumbnailFrame thumb = await thumbTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(thumb.Width > thumb.Height,
                    $"Expected landscape thumbnail for portrait-encoded {rotationDegrees}° clip, got {thumb.Width}x{thumb.Height}.");
                Assert.Equal(thumb.Width * thumb.Height * 4, thumb.BgraPixels.Length);
                Assert.Equal(0xFF, thumb.BgraPixels[3]);
            }
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    [MpvFact]
    public void VariableFrameRateClip_PlaysAndSeeksCleanly()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        // Produce a genuine VFR Matroska clip (~5 s total: 30 fps for 1 s, 15 fps for 2 s, 60 fps for 2 s).
        string clip = Path.Combine(_dir, "vfr-clip.mkv");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=6",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-vf", "setpts='if(lt(N,30),N/(30*TB),if(lt(N,60),(1.0+(N-30)/15.0)/TB,(3.0+(N-60)/60.0)/TB))'",
            "-fps_mode", "vfr",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            clip);

        using (var mpv = CreateHeadlessContext())
        {
            var vm = new PlayerViewModel();
            var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
            dispatcher.ObserveAll(mpv);
            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(clip), "replace"));
            Assert.True(TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.3;
            }, 8000), $"VFR clip did not advance (status={vm.Status}, pos={vm.Position}).");

            mpv.CommandAsync(new MpvCommand("seek", "2.0", "absolute+exact"));
            Assert.True(TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Position >= 1.8 && vm.Status == PlaybackStatus.Playing;
            }, 8000), $"VFR clip seek failed (pos={vm.Position}).");

            Assert.True(loop.Stop(5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    [MpvFact]
    public async Task AudioOnly_And_VideoOnly_Clips_PlayAndHandleThumbnailsCleanly()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string audioM4a = Path.Combine(_dir, "silent-audio.m4a");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-t", "3",
            "-c:a", "aac",
            audioM4a);

        string audioMp4 = Path.Combine(_dir, "silent-audio.mp4");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-t", "3",
            "-c:a", "aac",
            audioMp4);

        string videoOnly = Path.Combine(_dir, "video-only.mp4");
        RunFfmpeg(ffmpeg!,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=3",
            "-an",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            videoOnly);

        using (var mpv = CreateHeadlessContext())
        {
            var vm = new PlayerViewModel();
            var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
            dispatcher.ObserveAll(mpv);
            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            foreach (string audioFile in new[] { audioM4a, audioMp4 })
            {
                mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(audioFile), "replace"));
                Assert.True(TestWait.ForCondition(() =>
                {
                    dispatcher.Flush();
                    return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.3 && vm.Duration >= 2.0;
                }, 8000), $"Audio-only clip '{Path.GetFileName(audioFile)}' failed to advance (status={vm.Status}, pos={vm.Position}).");
                Assert.Equal(0, vm.VideoWidth);
                Assert.Equal(0, vm.VideoHeight);
            }

            mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(videoOnly), "replace"));
            Assert.True(TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.3 && vm.VideoWidth == 320 && vm.VideoHeight == 180;
            }, 8000), $"Video-only clip failed to play (status={vm.Status}, pos={vm.Position}, dims={vm.VideoWidth}x{vm.VideoHeight}).");

            Assert.True(loop.Stop(5000));
        }

        // Audio-only file must NOT cause LocalThumbnailDecoder to emit a bogus black frame or hang.
        int audioFrames = 0;
        using (var decoder = new LocalThumbnailDecoder((_, _, _) => Interlocked.Increment(ref audioFrames)))
        {
            decoder.Request(audioMp4, bucket: 0, targetSeconds: 0.5);
            await Task.Delay(500);
            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }
        Assert.Equal(0, audioFrames);

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    [MpvFact]
    public async Task UnicodeFilename_And_LongPathOver260Chars_WorkAcrossStoresMpvAndThumbnails()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        // 1. Unicode filename (CJK + accents + emoji + spaces)
        string unicodeClip = Path.Combine(_dir, "日本語_Café_🎬 clip (テスト) [1080p].mp4");
        CreateSilentClip(ffmpeg!, unicodeClip, durationSeconds: 3);
        Assert.True(MediaFormats.IsSupported(unicodeClip));

        // 2. Long path strictly exceeding 260 chars
        string deepDir = _dir;
        for (int i = 0; i < 6; i++)
        {
            deepDir = Path.Combine(deepDir, $"nested_long_folder_segment_{i:00}_0123456789abcdef");
        }
        string longClip = Path.Combine(deepDir, "very_long_media_filename_for_pass27_hardening.mp4");
        Assert.True(longClip.Length > 265, $"Expected long path > 265 chars, got {longClip.Length}.");

        string nativeLongDir = MediaPaths.ToNativePath(deepDir);
        string nativeLongClip = MediaPaths.ToNativePath(longClip);
        Directory.CreateDirectory(nativeLongDir);
        File.Copy(unicodeClip, nativeLongClip, overwrite: true);

        Assert.True(MediaFormats.IsSupported(longClip));
        Assert.StartsWith(@"\\?\", nativeLongClip, StringComparison.Ordinal);
        Assert.Equal(longClip, MediaPaths.ToDisplayPath(nativeLongClip));

        // Verify RecentsStore & ResumeStore persist and deduplicate both Unicode and >260-char paths (including \\?\ prefix)
        var recentsStorage = new InMemoryStorage();
        var recents = new RecentsStore(recentsStorage);
        recents.Add(unicodeClip, Path.GetFileName(unicodeClip), DateTimeOffset.UtcNow);
        recents.Add(nativeLongClip, Path.GetFileName(longClip), DateTimeOffset.UtcNow.AddSeconds(1));
        recents.SetDuration(longClip, 3.0);

        var recentsReloaded = new RecentsStore(recentsStorage);
        recentsReloaded.Load();
        Assert.Equal(2, recentsReloaded.Items.Count);
        Assert.Equal(longClip, recentsReloaded.Items[0].Location);
        Assert.Equal(3.0, recentsReloaded.Items[0].Duration);
        Assert.Equal(unicodeClip, recentsReloaded.Items[1].Location);

        var resumeStorage = new InMemoryStorage();
        var resume = new ResumeStore(resumeStorage);
        resume.Save(unicodeClip, position: 12.0, duration: 60.0, DateTimeOffset.UtcNow);
        resume.Save(nativeLongClip, position: 25.0, duration: 90.0, DateTimeOffset.UtcNow);

        var resumeReloaded = new ResumeStore(resumeStorage);
        resumeReloaded.Load();
        Assert.Equal(12.0, resumeReloaded.TryGet(unicodeClip));
        Assert.Equal(25.0, resumeReloaded.TryGet(longClip));
        Assert.Equal(25.0, resumeReloaded.TryGet(nativeLongClip));

        // Verify real libmpv plays both Unicode and >260-char paths cleanly
        using (var mpv = CreateHeadlessContext())
        {
            var vm = new PlayerViewModel();
            var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
            dispatcher.ObserveAll(mpv);
            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            foreach (string testPath in new[] { unicodeClip, longClip })
            {
                mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(testPath), "replace"));
                Assert.True(TestWait.ForCondition(() =>
                {
                    dispatcher.Flush();
                    return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.25 && vm.VideoWidth == 320;
                }, 8000), $"Failed to play path (len={testPath.Length}): status={vm.Status}, pos={vm.Position}.");
            }

            Assert.True(loop.Stop(5000));
        }

        // Verify LocalThumbnailDecoder decodes both Unicode and >260-char paths cleanly
        var unicodeFrame = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var longPathFrame = new TaskCompletionSource<ThumbnailFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var decoder = new LocalThumbnailDecoder((p, _, frame) =>
        {
            if (string.Equals(p, unicodeClip, StringComparison.OrdinalIgnoreCase)) unicodeFrame.TrySetResult(frame);
            else if (string.Equals(p, longClip, StringComparison.OrdinalIgnoreCase)) longPathFrame.TrySetResult(frame);
        }))
        {
            decoder.Request(unicodeClip, bucket: 0, targetSeconds: 0.5);
            ThumbnailFrame f1 = await unicodeFrame.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(f1.Width > 0 && f1.Height > 0);

            decoder.Request(longClip, bucket: 0, targetSeconds: 0.5);
            ThumbnailFrame f2 = await longPathFrame.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(f2.Width > 0 && f2.Height > 0);

            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    [MpvFact]
    public async Task CorruptTruncatedZeroByteAndGarbageContainers_FailCleanlyWithoutCrashHangOrHandleLeak()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string validClip = Path.Combine(_dir, "valid.mp4");
        CreateSilentClip(ffmpeg!, validClip, durationSeconds: 3);

        string zeroByte = Path.Combine(_dir, "zero.mp4");
        File.WriteAllBytes(zeroByte, []);

        string truncated = Path.Combine(_dir, "truncated.mp4");
        byte[] validBytes = File.ReadAllBytes(validClip);
        File.WriteAllBytes(truncated, validBytes.AsSpan(0, Math.Min(256, validBytes.Length)).ToArray());

        string garbage = Path.Combine(_dir, "garbage.mkv");
        byte[] junk = new byte[4096];
        new Random(12345).NextBytes(junk);
        File.WriteAllBytes(garbage, junk);

        string[] corruptFiles = [zeroByte, truncated, garbage];

        using (var mpv = CreateHeadlessContext())
        {
            var vm = new PlayerViewModel();
            var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
            dispatcher.ObserveAll(mpv);
            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            foreach (string bad in corruptFiles)
            {
                mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(bad), "replace"));
                bool settledIdle = TestWait.ForCondition(() =>
                {
                    dispatcher.Flush();
                    return vm.Status == PlaybackStatus.Idle;
                }, 5000);
                Assert.True(settledIdle, $"Corrupt file '{Path.GetFileName(bad)}' left player stuck in {vm.Status}.");
            }

            // Confirm the core recovers immediately and plays a valid clip after corrupt files.
            mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(validClip), "replace"));
            Assert.True(TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.25;
            }, 8000), "Core did not recover to play valid media after corrupt containers.");

            Assert.True(loop.Stop(5000));
        }

        // Thumbnail decoder must also fail cleanly on corrupt files without emitting or hanging.
        int badFrames = 0;
        using (var decoder = new LocalThumbnailDecoder((_, _, _) => Interlocked.Increment(ref badFrames)))
        {
            foreach (string bad in corruptFiles)
            {
                decoder.Request(bad, bucket: 0, targetSeconds: 0.2);
                await Task.Delay(150);
            }
            decoder.Reset();
            Assert.True(TestWait.ForCondition(() => !decoder.IsEngineActive && !decoder.IsWorkerRunning, 5000));
        }
        Assert.Equal(0, badFrames);

        Assert.True(MpvContext.WaitForDestroyedCores(5000));

        // Verify 0 leaked file handles: every corrupt file must be immediately deletable.
        foreach (string bad in corruptFiles)
        {
            File.Delete(bad);
            Assert.False(File.Exists(bad));
        }
    }

    private static MpvContext CreateHeadlessContext() =>
        MpvContext.Create(new MpvContextOptions
        {
            HardwareDecoder = "no",
            AdditionalOptions = [new("vo", "null"), new("ao", "null")],
        });

    private static void CreateSilentClip(string ffmpeg, string path, int durationSeconds) =>
        RunFfmpeg(ffmpeg,
            "-v", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=30:duration={durationSeconds}",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            path);

    private static void RunFfmpeg(string ffmpeg, params string[] args)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process p = Process.Start(psi)!;
        string stderr = p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(25000) && p.ExitCode == 0, $"ffmpeg failed (exit {p.ExitCode}): {stderr}");
    }

    private sealed class InMemoryStorage : ISettingsStorage
    {
        private string? _text;
        public string? Read() => _text;
        public void Write(string content) => _text = content;
    }
}
