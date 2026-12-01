using System.Diagnostics;
using System.Globalization;
using Aether.Core.Interop.Mpv;
using Aether.Core.Playback;
using Aether.Core.Playback.Audio;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Tracks;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

public sealed class EdgeCaseResilienceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aether-resilience-" + Guid.NewGuid().ToString("N"));

    public EdgeCaseResilienceTests() => Directory.CreateDirectory(_dir);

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

    // ---- 27.1.1: Rapid queue switching & rapid seek-bar scrubbing ----

    [Fact]
    public async Task PlaylistStore_ConcurrentRapidSwitchingAndMutations_MaintainsInvariants()
    {
        var store = new PlaylistStore(new Random(42));
        string[] initial = Enumerable.Range(0, 20).Select(i => $@"C:\media\clip_{i:00}.mp4").ToArray();
        store.Load(initial, initial[0]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Task[] workers =
        [
            Task.Run(() =>
            {
                for (int i = 0; i < 400; i++)
                {
                    _ = store.Next(ended: (i & 1) == 0);
                    _ = store.Previous();
                }
            }),
            Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    store.Shuffle = (i & 1) == 0;
                    store.Repeat = (RepeatMode)(i % 3);
                }
            }),
            Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    IReadOnlyList<string> snapshot = store.Items;
                    if (snapshot.Count > 0)
                    {
                        try
                        {
                            _ = store.Select(i % snapshot.Count);
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            // Concurrent shrink between snapshot and Select is expected.
                        }
                    }
                }
            }),
            Task.Run(() =>
            {
                for (int i = 0; i < 100; i++)
                {
                    store.Enqueue([$@"C:\media\extra_{i:000}.mp4"]);
                    IReadOnlyList<string> snapshot = store.Items;
                    if (snapshot.Count > 25)
                    {
                        try
                        {
                            store.RemoveAt(snapshot.Count - 1);
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                        }
                    }
                }
            }),
        ];

        await Task.WhenAll(workers);

        IReadOnlyList<string> finalItems = store.Items;
        Assert.NotEmpty(finalItems);
        int idx = store.CurrentIndex;
        Assert.True(idx >= -1 && idx < finalItems.Count);
        if (idx >= 0)
        {
            Assert.Equal(finalItems[idx], store.Current);
        }
    }

    [Fact]
    public void SeekCoalescer_ResetOnFileSwitch_DropsPendingSeekSoLateReplyCannotHitNewFile()
    {
        var sender = new FakeSeekCommandSender();
        var time = new ManualTimeProvider();
        var coalescer = new SeekCoalescer(sender, time);

        // File A: first seek in-flight, 20 rapid drag seeks coalesced.
        coalescer.Seek(10.0, dragging: true);
        ulong fileAInFlightId = sender.SentCommands[0].ReplyUserdata;
        for (int i = 1; i <= 20; i++)
        {
            coalescer.Seek(10.0 + i, dragging: true);
        }
        Assert.True(coalescer.IsSeekInFlight);
        Assert.True(coalescer.HasPendingSeek);

        // User rapidly switches to File B -> PlayerSession.Open resets SeekCoalescer.
        coalescer.Reset();
        Assert.False(coalescer.IsSeekInFlight);
        Assert.False(coalescer.HasPendingSeek);

        int sentBeforeLateReply = sender.SendCount;

        // Late CommandReply from File A arrives on the event thread after File B opened.
        Assert.True(coalescer.OnCommandReply(fileAInFlightId, error: 0));
        Assert.Equal(sentBeforeLateReply, sender.SendCount);

        // New seek on File B dispatches cleanly.
        coalescer.Seek(2.5, dragging: false);
        Assert.Equal(sentBeforeLateReply + 1, sender.SendCount);
        Assert.Equal(2.5, sender.LastCommand!.Value.Seconds);
        Assert.False(sender.LastCommand!.Value.Dragging);
    }

    [MpvFact]
    public async Task LiveMpv_RapidQueueSwitchingAndSeekSpam_StaysResponsiveWithZeroLeaks()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string[] clips =
        [
            CreateSilentClip(ffmpeg!, "q1.mp4", durationSeconds: 5),
            CreateSilentClip(ffmpeg!, "q2.mp4", durationSeconds: 6),
            CreateSilentClip(ffmpeg!, "q3.mp4", durationSeconds: 8),
        ];

        var playlist = new PlaylistStore();
        playlist.Load(clips, clips[0]);
        playlist.Repeat = RepeatMode.All;

        using (var mpv = CreateHeadlessContext())
        {
            var vm = new PlayerViewModel();
            var scheduler = new FakeUiFlushScheduler();
            var dispatcher = new PlayerEventDispatcher(vm, scheduler);
            var coalescer = new SeekCoalescer(new MpvSeekCommandSender(mpv));
            dispatcher.CommandReplies = coalescer;
            dispatcher.ObserveAll(mpv);

            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            // Rapidly hammer queue switches interleaved with drag/release seeks and relative skips.
            for (int cycle = 0; cycle < 12; cycle++)
            {
                string next = playlist.Next(ended: false)!;
                coalescer.Reset();
                mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(next), "replace"));

                for (int s = 0; s < 5; s++)
                {
                    coalescer.Seek(0.5 + s * 0.8, dragging: s < 4);
                }
                coalescer.SeekBy(0.5);
                coalescer.SeekBy(-0.25);
                await Task.Delay(25);
                dispatcher.Flush();
            }

            // Final settle: load q3.mp4 (8 s) paused and wait until q3.mp4 specifically has loaded before final seek.
            coalescer.Reset();
            mpv.CommandAsync(new MpvCommand("set", "pause", "yes"));
            mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(clips[2]), "replace"));

            bool loaded = TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Status == PlaybackStatus.Paused
                    && vm.Duration >= 7.0
                    && string.Equals(mpv.GetPropertyString("filename"), "q3.mp4", StringComparison.OrdinalIgnoreCase);
            }, timeoutMs: 8000);
            Assert.True(loaded, $"Final clip failed to settle after rapid queue/seek storm (status={vm.Status}, dur={vm.Duration}, file={mpv.GetPropertyString("filename")}).");

            coalescer.Seek(2.0, dragging: false);
            bool seeked = TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Position >= 1.5 && vm.Position <= 3.5;
            }, timeoutMs: 5000);
            Assert.True(seeked, $"Final seek did not settle near 2.0s (pos={vm.Position}).");

            Assert.True(loop.Stop(5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    // ---- 27.1.3: Engine restart mid-playback, mid-stream & paused at EOF ----

    [Fact]
    public void PlaybackCarryOver_CapturesMidPlayback_MidStream_AndPausedAtEof()
    {
        var tracks = new TrackChoices(AudioId: 2, SubtitleId: 1, SubtitleFile: null, AudioDelay: 0.1, SubtitleDelay: -0.05, ExternalFiles: []);

        // 1. Mid-playback (playing local file)
        var playingState = PlayerState.Initial with
        {
            Status = PlaybackStatus.Playing,
            Position = 42.5,
            Duration = 120.0,
            IsPaused = false,
            IsAtEnd = false,
            Volume = 72,
            Speed = 1.25,
        };
        PlaybackCarryOver midPlayback = PlaybackCarryOver.Capture(
            playingState, isLooping: true, currentPath: @"D:\clip.mp4", pendingPath: null, originalWebLink: null, tracks);

        Assert.Equal(@"D:\clip.mp4", midPlayback.Path);
        Assert.Equal(42.5, midPlayback.Position);
        Assert.False(midPlayback.Paused);
        Assert.False(midPlayback.IsAtEnd);
        Assert.Equal(72, midPlayback.Volume);
        Assert.Equal(1.25, midPlayback.Speed);
        Assert.True(midPlayback.Looping);
        Assert.Same(tracks, midPlayback.Tracks);
        Assert.Null(midPlayback.OriginalWebLink);
        Assert.False(midPlayback.ShouldResolveStream);

        // 2. Mid-stream (OriginalWebLink preserved across engine restart)
        var streamState = playingState with { Status = PlaybackStatus.Paused, IsPaused = true, Position = 18.25 };
        PlaybackCarryOver midStream = PlaybackCarryOver.Capture(
            streamState, isLooping: false, currentPath: "https://cdn.example/expiring.mp4", pendingPath: null,
            originalWebLink: "https://www.youtube.com/watch?v=dQw4w9WgXcQ", tracks: null);

        Assert.Equal("https://cdn.example/expiring.mp4", midStream.Path);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", midStream.OriginalWebLink);
        Assert.True(midStream.ShouldResolveStream);
        Assert.Equal(18.25, midStream.Position);
        Assert.True(midStream.Paused);
        Assert.False(midStream.IsAtEnd);

        // 3. Paused at EOF (eof-reached + keep-open): ALWAYS stays paused, position clamped safely inside duration
        var eofState = PlayerState.Initial with
        {
            Status = PlaybackStatus.Ended,
            Position = 60.0,
            Duration = 60.0,
            IsPaused = false, // even if mpv didn't flip pause=yes before capture
            IsAtEnd = true,
            Volume = 85,
            Speed = 1.0,
        };
        PlaybackCarryOver atEof = PlaybackCarryOver.Capture(
            eofState, isLooping: false, currentPath: @"D:\ended.mp4", pendingPath: null, originalWebLink: null, tracks: null);

        Assert.True(atEof.IsAtEnd);
        Assert.True(atEof.Paused);
        Assert.NotNull(atEof.Position);
        Assert.InRange(atEof.Position!.Value, 59.5, 59.95);

        // SuppressCurrentEnd prevents spurious FileEnded / LoopRestart on the fresh core
        var fileEnd = new FileEnd();
        fileEnd.SuppressCurrentEnd();
        Assert.False(fileEnd.Reached(isAtEnd: true));
        Assert.False(fileEnd.Reached(isAtEnd: false));
        Assert.True(fileEnd.Reached(isAtEnd: true));

        var loopRestart = new LoopRestart();
        loopRestart.SuppressCurrentEnd();
        Assert.False(loopRestart.ShouldRestart(isAtEnd: true, isLooping: true));
        Assert.False(loopRestart.ShouldRestart(isAtEnd: false, isLooping: true));
        Assert.True(loopRestart.ShouldRestart(isAtEnd: true, isLooping: true));
    }

    [MpvFact]
    public async Task LiveMpv_EngineRestart_MidPlayback_MidStreamMetadata_AndPausedAtEof()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string longClip = CreateSilentClip(ffmpeg!, "restart-mid.mp4", durationSeconds: 6);
        string shortClip = CreateSilentClip(ffmpeg!, "restart-eof.mp4", durationSeconds: 1);

        // Phase A: Engine restart mid-playback
        PlaybackCarryOver midCarry;
        using (var core1 = CreateHeadlessContext())
        {
            var vm1 = new PlayerViewModel();
            var disp1 = new PlayerEventDispatcher(vm1, new FakeUiFlushScheduler());
            disp1.ObserveAll(core1);
            using var loop1 = new MpvEventLoop(core1, disp1);
            loop1.Start();

            core1.CommandAsync(new MpvCommand("set", "volume", "65"));
            core1.CommandAsync(new MpvCommand("set", "speed", "1.5"));
            core1.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(longClip), "replace"));

            Assert.True(TestWait.ForCondition(() =>
            {
                disp1.Flush();
                return vm1.Status == PlaybackStatus.Playing && vm1.Position >= 0.8;
            }, 8000), "Core 1 did not advance mid-playback.");

            midCarry = PlaybackCarryOver.Capture(vm1.State, isLooping: false, longClip, null, null, null);
            Assert.False(midCarry.Paused);
            Assert.False(midCarry.IsAtEnd);
            Assert.True(midCarry.Position >= 0.7);
            Assert.True(loop1.Stop(5000));
        }

        // Restore mid-playback into fresh Core 2
        using (var core2 = CreateHeadlessContext())
        {
            var vm2 = new PlayerViewModel();
            var disp2 = new PlayerEventDispatcher(vm2, new FakeUiFlushScheduler());
            disp2.ObserveAll(core2);
            using var loop2 = new MpvEventLoop(core2, disp2);
            loop2.Start();

            core2.CommandAsync(new MpvCommand("set", "volume", midCarry.Volume.ToString("0.##", CultureInfo.InvariantCulture)));
            core2.CommandAsync(new MpvCommand("set", "speed", midCarry.Speed.ToString("0.##", CultureInfo.InvariantCulture)));
            core2.CommandAsync(new MpvCommand("set", "start", midCarry.Position!.Value.ToString("0.###", CultureInfo.InvariantCulture)));
            core2.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(midCarry.Path!), "replace"));

            Assert.True(TestWait.ForCondition(() =>
            {
                disp2.Flush();
                return vm2.Status == PlaybackStatus.Playing && vm2.Position >= midCarry.Position.Value + 0.25;
            }, 8000), $"Core 2 did not resume mid-playback from {midCarry.Position}s (pos={vm2.Position}, status={vm2.Status}).");

            Assert.InRange(vm2.Volume, 64, 66);
            Assert.InRange(vm2.Speed, 1.45, 1.55);

            // Phase B: Verify mid-stream OriginalWebLink carry-over preservation
            PlaybackCarryOver streamCarry = PlaybackCarryOver.Capture(
                vm2.State, isLooping: false, longClip, pendingPath: null,
                originalWebLink: "https://example.com/watch?v=pass27-stream", tracks: null);
            Assert.True(streamCarry.ShouldResolveStream);
            Assert.Equal("https://example.com/watch?v=pass27-stream", streamCarry.OriginalWebLink);
            Assert.True(streamCarry.Position >= 0.9);
            Assert.True(loop2.Stop(5000));
        }

        // Phase C: Engine restart paused at EOF (eof-reached + keep-open)
        PlaybackCarryOver eofCarry;
        using (var core3 = CreateHeadlessContext())
        {
            var vm3 = new PlayerViewModel();
            var disp3 = new PlayerEventDispatcher(vm3, new FakeUiFlushScheduler());
            disp3.ObserveAll(core3);
            using var loop3 = new MpvEventLoop(core3, disp3);
            loop3.Start();

            core3.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(shortClip), "replace"));

            Assert.True(TestWait.ForCondition(() =>
            {
                disp3.Flush();
                return vm3.Status == PlaybackStatus.Ended && vm3.IsAtEnd;
            }, 8000), $"Short clip did not reach Ended/EOF (status={vm3.Status}, eof={vm3.IsAtEnd}).");

            eofCarry = PlaybackCarryOver.Capture(vm3.State, isLooping: false, shortClip, null, null, null);
            Assert.True(eofCarry.IsAtEnd);
            Assert.True(eofCarry.Paused);
            Assert.NotNull(eofCarry.Position);
            Assert.True(loop3.Stop(5000));
        }

        // Restore EOF state into fresh Core 4: stays paused & open, zero spurious FileEnded
        using (var core4 = CreateHeadlessContext())
        {
            var vm4 = new PlayerViewModel();
            var disp4 = new PlayerEventDispatcher(vm4, new FakeUiFlushScheduler());
            var fileEnd = new FileEnd();
            fileEnd.SuppressCurrentEnd();
            int spuriousEnds = 0;

            disp4.ObserveAll(core4);
            using var loop4 = new MpvEventLoop(core4, disp4);
            loop4.Start();

            core4.CommandAsync(new MpvCommand("set", "pause", "yes"));
            core4.CommandAsync(new MpvCommand("set", "start", eofCarry.Position!.Value.ToString("0.###", CultureInfo.InvariantCulture)));
            core4.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(eofCarry.Path!), "replace"));

            Assert.True(TestWait.ForCondition(() =>
            {
                disp4.Flush();
                if (fileEnd.Reached(vm4.IsAtEnd))
                {
                    spuriousEnds++;
                }
                return vm4.Status is PlaybackStatus.Paused or PlaybackStatus.Ended && vm4.Duration > 0;
            }, 8000), $"Core 4 failed to restore EOF file paused (status={vm4.Status}, dur={vm4.Duration}).");

            await Task.Delay(300);
            disp4.Flush();
            if (fileEnd.Reached(vm4.IsAtEnd))
            {
                spuriousEnds++;
            }

            Assert.Equal(0, spuriousEnds);
            Assert.NotEqual(PlaybackStatus.Playing, vm4.Status);
            Assert.NotEqual(PlaybackStatus.Idle, vm4.Status);
            Assert.True(loop4.Stop(5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    // ---- 27.1.4: Audio output endpoint hot-unplug / unavailable saved device fallback ----

    [Fact]
    public void AudioDeviceList_UnavailableSavedDevice_FallsBackToAuto_AndRecoversOnReplug()
    {
        AudioDeviceList active = new([new("auto", "Autoselect"), new("wasapi/{speakers}", "Speakers")]);

        Assert.True(active.ContainsDevice(""));
        Assert.True(active.ContainsDevice("auto"));
        Assert.True(active.ContainsDevice("wasapi/{SPEAKERS}"));
        Assert.False(active.ContainsDevice("wasapi/{usb-headset}"));

        Assert.Equal("auto", active.ResolveEffectiveMpvValue("wasapi/{usb-headset}"));
        Assert.Equal("wasapi/{speakers}", active.ResolveEffectiveMpvValue("wasapi/{speakers}"));

        var sent = new List<string[]>();
        var sync = new MpvSettingsSync(sent.Add, requested => active.ResolveEffectiveMpvValue(requested));
        var settings = new AetherSettings { AudioOutputDevice = "wasapi/{usb-headset}" };

        // Startup with unplugged saved headset -> immediately falls back to "auto".
        sync.Apply(settings, onBattery: false);
        Assert.Contains(sent, c => c.SequenceEqual(["set", "audio-device", "auto"]));
        Assert.DoesNotContain(sent, c => c.SequenceEqual(["set", "audio-device", "wasapi/{usb-headset}"]));

        // Headset plugged in -> switches cleanly to saved headset.
        sent.Clear();
        active = new([new("auto", "Autoselect"), new("wasapi/{speakers}", "Speakers"), new("wasapi/{usb-headset}", "USB Headset")]);
        sync.Apply(settings, onBattery: false);
        Assert.Contains(sent, c => c.SequenceEqual(["set", "audio-device", "wasapi/{usb-headset}"]));

        // Headset hot-unplugged mid-playback -> gracefully falls back to "auto".
        sent.Clear();
        active = new([new("auto", "Autoselect"), new("wasapi/{speakers}", "Speakers")]);
        sync.Apply(settings, onBattery: false);
        Assert.Contains(sent, c => c.SequenceEqual(["set", "audio-device", "auto"]));
    }

    [Fact]
    public unsafe void PlayerEventDispatcher_AudioDeviceListChange_SignalsOnFlushWithZeroAllocations()
    {
        var vm = new PlayerViewModel();
        var scheduler = new FakeUiFlushScheduler();
        var dispatcher = new PlayerEventDispatcher(vm, scheduler);
        int notifications = 0;
        dispatcher.AudioDevicesChanged += (_, _) => notifications++;

        using var events = new NativeMpvEvents();
        MpvEvent* evt = events.CreatePropertyUnavailable((ulong)PlayerProperty.AudioDeviceList);

        // Warm up
        for (int i = 0; i < 20; i++)
        {
            dispatcher.OnEvent(new MpvEventView(evt));
            dispatcher.Flush();
        }
        notifications = 0;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < 500; i++)
        {
            dispatcher.OnEvent(new MpvEventView(evt));
        }

        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);

        dispatcher.Flush();
        Assert.Equal(1, notifications);

        // Second flush without another change does not re-fire
        dispatcher.Flush();
        Assert.Equal(1, notifications);
    }

    [MpvFact]
    public async Task LiveMpv_UnavailableSavedAudioDevice_FallsBackToAutoWithoutStallingPlayback()
    {
        if (!NativeTestEnvironment.IsFfmpegAvailable(out string? ffmpeg))
        {
            return;
        }

        string clip = CreateSilentClip(ffmpeg!, "audio-fallback.mp4", durationSeconds: 5);
        const string unpluggedDevice = "wasapi/{deadbeef-0000-0000-0000-unplugged000}";

        for (int restartCycle = 0; restartCycle < 2; restartCycle++)
        {
            using var mpv = MpvContext.Create(new MpvContextOptions
            {
                HardwareDecoder = "no",
                AdditionalOptions = [new("vo", "null"), new("volume", "0")],
            });

            string resolved = AudioDeviceList.ResolveEffectiveMpvValue(mpv, unpluggedDevice);
            Assert.Equal("auto", resolved);

            AudioDeviceList liveDevices = AudioDeviceList.Read(mpv);
            var sync = new MpvSettingsSync(
                args => mpv.CommandAsync(new MpvCommand(args)),
                requested => liveDevices.ResolveEffectiveMpvValue(requested));
            sync.Apply(new AetherSettings { AudioOutputDevice = unpluggedDevice }, onBattery: false);

            var vm = new PlayerViewModel();
            var dispatcher = new PlayerEventDispatcher(vm, new FakeUiFlushScheduler());
            dispatcher.ObserveAll(mpv);
            using var loop = new MpvEventLoop(mpv, dispatcher);
            loop.Start();

            mpv.CommandAsync(new MpvCommand("loadfile", MediaPaths.ToNativePath(clip), "replace"));

            bool advanced = TestWait.ForCondition(() =>
            {
                dispatcher.Flush();
                return vm.Status == PlaybackStatus.Playing && vm.Position >= 0.4;
            }, timeoutMs: 8000);
            Assert.True(advanced, $"Cycle {restartCycle}: playback stalled with unavailable saved audio device (pos={vm.Position}, status={vm.Status}).");
            Assert.Equal("auto", mpv.GetPropertyString("audio-device"));

            Assert.True(loop.Stop(5000));
        }

        Assert.True(MpvContext.WaitForDestroyedCores(5000));
    }

    private static MpvContext CreateHeadlessContext() =>
        MpvContext.Create(new MpvContextOptions
        {
            HardwareDecoder = "no",
            AdditionalOptions = [new("vo", "null"), new("ao", "null")],
        });

    private string CreateSilentClip(string ffmpeg, string fileName, int durationSeconds)
    {
        string path = Path.Combine(_dir, fileName);
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in new[]
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=30:duration={durationSeconds}",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest",
            path,
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process p = Process.Start(psi)!;
        string stderr = p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(20000) && p.ExitCode == 0, $"ffmpeg failed for {fileName}: {stderr}");
        return path;
    }
}
