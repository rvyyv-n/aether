using System.Text;
using System.Text.Json;
using Aether.Core.Interop.DirectX;
using Aether.Core.Playback;
using Aether.Core.Playback.Chapters;
using Aether.Core.Playback.Clips;
using Aether.Core.Playback.Diagnostics;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Tracks;
using Aether_App.Controls;
using Aether_App.Settings;
using Aether_App.Settings.Pages;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Aether_App;

/// <summary>
/// Isolated in-app full-matrix visual snapshot mode (<c>--visual-audit &lt;dir&gt; [--video &lt;path&gt;] [--shots a,b]</c>).
/// Composites the D3D11 video + GPU backdrop blur back buffer with WinUI's XAML visual tree and open
/// popup roots across themes (Dark, Light, OLED), look modes (Aether, Native), and breakpoints
/// (Compact 640×400, Standard 1280×720, Wide 1440×860, Fullscreen, PiP 400×225), writes deterministic
/// PNGs plus layout/overlap telemetry to <c>manifest.json</c>, and exits cleanly.
/// </summary>
public sealed partial class MainPage
{
    private sealed record AuditRect(double X, double Y, double Width, double Height)
    {
        public double Right => X + Width;
        public double Bottom => Y + Height;

        public bool Intersects(AuditRect other) =>
            Width > 0 && Height > 0 && other.Width > 0 && other.Height > 0
            && X < other.Right && Right > other.X
            && Y < other.Bottom && Bottom > other.Y;
    }

    private sealed record AuditShotReport(
        string Id,
        string FileName,
        string Theme,
        string LookMode,
        string WindowMode,
        double LogicalWidth,
        double LogicalHeight,
        double RasterizationScale,
        int PixelWidth,
        int PixelHeight,
        bool VideoFrameCaptured,
        int OpenPopupCount,
        bool AnyPopupOverlapsSeekBar,
        bool ClipChipVisible,
        double SettingsMaxRightOverflowDip,
        double WindowOverflowDip,
        string? OverflowDetail,
        VisualImageStats Stats,
        string? PopupDebug,
        string? Error);

    internal async Task RunVisualAuditAsync(MainWindow window, VisualAuditOptions options)
    {
        var reports = new List<AuditShotReport>();
        string? fatalError = null;
        try
        {
            Directory.CreateDirectory(options.OutputDirectory);

            if (!await WaitUntilAsync(() => _isLoaded && XamlRoot is not null && ActualWidth > 0 && ActualHeight > 0 && _session is not null, 15000))
            {
                fatalError = "Timed out waiting for MainPage and playback engine to initialize.";
                VisualAuditSession.ExitCode = 1;
                return;
            }

            await DelayAndFlushAsync(200);

            // 1. Home states (empty, 1/2/3 recents across Dark/Light/OLED, Aether/Native, Standard & Compact 640x400)
            await CaptureHomeShotsAsync(window, options, reports);

            // 2. Every Settings page (General..About across Dark/Light/OLED, Aether/Native, Wide/Standard/Resized/Compact)
            await CaptureSettingsShotsAsync(window, options, reports);

            // 3. Playback, slim & expanded bar, seek hover preview, menus, flyouts, drawers, dialogs, Tour, PiP, Fullscreen
            if (!string.IsNullOrWhiteSpace(options.VideoPath) && File.Exists(options.VideoPath))
            {
                await CapturePlaybackShotsAsync(window, options, reports);
            }

            VisualAuditSession.ExitCode = reports.Any(r => r.Error is not null || r.Stats.IsLikelyBlank) ? 2 : 0;
        }
        catch (Exception ex)
        {
            fatalError = ex.ToString();
            VisualAuditSession.ExitCode = 1;
        }
        finally
        {
            try
            {
                if (IsPictureInPicture)
                {
                    LeavePictureInPicture();
                }
                if (window.IsFullScreen)
                {
                    window.SetFullScreen(false);
                }
                WriteAuditManifest(options, reports, fatalError);
            }
            catch (Exception)
            {
                VisualAuditSession.ExitCode = 1;
            }
            window.Close();
        }
    }

    private async Task SeedAuditRecentsCountAsync(string? videoPath, int count)
    {
        App.EnsureRecentsLoaded();
        App.EnsureResumeLoaded();
        App.Recents.Clear();
        DateTimeOffset now = DateTimeOffset.Now;

        if (count >= 1)
        {
            if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath))
            {
                App.Recents.Add(videoPath, Path.GetFileName(videoPath), now - TimeSpan.FromMinutes(12));
                App.Recents.SetDuration(videoPath, 15);
                App.Resume.Save(videoPath, 4.5, 15, now - TimeSpan.FromMinutes(12));
            }
            else
            {
                App.Recents.Add(@"C:\Videos\Apex_Ranked_FinalRing_1440p60.mp4", "Apex_Ranked_FinalRing_1440p60.mp4", now - TimeSpan.FromMinutes(12));
                App.Recents.SetDuration(@"C:\Videos\Apex_Ranked_FinalRing_1440p60.mp4", 412);
            }
        }
        if (count >= 2)
        {
            App.Recents.Add(@"C:\Videos\Dune_Part_Two_HDR_Sample.mkv", "Dune_Part_Two_HDR_Sample.mkv", now - TimeSpan.FromHours(3));
            App.Recents.SetDuration(@"C:\Videos\Dune_Part_Two_HDR_Sample.mkv", 1840);
        }
        if (count >= 3)
        {
            App.Recents.Add("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "4K HDR OLED Reference Demo", now - TimeSpan.FromDays(1));
            App.Recents.SetDuration("https://www.youtube.com/watch?v=dQw4w9WgXcQ", 625);
        }

        RefreshRecents();
        await WaitUntilAsync(() => (RecentsList?.Children.Count ?? 0) == count, 3000);
        await DelayAndFlushAsync(120);
    }

    private async Task CaptureHomeShotsAsync(MainWindow window, VisualAuditOptions options, List<AuditShotReport> reports)
    {
        SetSettingsShown(false);
        DismissAuditOverlays();

        // Empty state (0 recents)
        (string Id, string Theme, string Look, int W, int H, string WindowMode)[] emptyShots =
        [
            ("01-home-empty-dark-aether", ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("02-home-empty-light-aether", ThemeModes.Light, LookModes.Aether, 1280, 720, "Normal"),
            ("03-home-empty-oled-aether", ThemeModes.Oled, LookModes.Aether, 1280, 720, "Normal"),
            ("04-home-empty-dark-native", ThemeModes.Dark, LookModes.Native, 1280, 720, "Normal"),
            ("05-home-empty-light-native", ThemeModes.Light, LookModes.Native, 1280, 720, "Normal"),
            ("06-home-empty-compact-dark", ThemeModes.Dark, LookModes.Aether, 640, 400, "Compact"),
        ];

        if (emptyShots.Any(s => options.MatchesShot(s.Id)))
        {
            await SeedAuditRecentsCountAsync(options.VideoPath, 0);
            foreach (var s in emptyShots)
            {
                if (!options.MatchesShot(s.Id))
                {
                    continue;
                }
                await ConfigureWindowThemeLookAsync(window, s.W, s.H, s.Theme, s.Look);
                reports.Add(await CaptureShotAsync(options, s.Id, s.Theme, s.Look, s.WindowMode, expectVideo: false));
            }
        }

        // 1 recent
        if (options.MatchesShot("07-home-1recent-dark-aether"))
        {
            await SeedAuditRecentsCountAsync(options.VideoPath, 1);
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            reports.Add(await CaptureShotAsync(options, "07-home-1recent-dark-aether", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: false));
        }

        // 2 recents
        if (options.MatchesShot("08-home-2recents-dark-aether") || options.MatchesShot("09-home-2recents-light-native"))
        {
            await SeedAuditRecentsCountAsync(options.VideoPath, 2);
            if (options.MatchesShot("08-home-2recents-dark-aether"))
            {
                await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
                reports.Add(await CaptureShotAsync(options, "08-home-2recents-dark-aether", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: false));
            }
            if (options.MatchesShot("09-home-2recents-light-native"))
            {
                await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Light, LookModes.Native);
                reports.Add(await CaptureShotAsync(options, "09-home-2recents-light-native", ThemeModes.Light, LookModes.Native, "Normal", expectVideo: false));
            }
        }

        // 3 recents
        (string Id, string Theme, string Look, int W, int H, string WindowMode)[] threeRecentShots =
        [
            ("10-home-3recents-dark-aether", ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("11-home-3recents-light-aether", ThemeModes.Light, LookModes.Aether, 1280, 720, "Normal"),
            ("12-home-3recents-oled-aether", ThemeModes.Oled, LookModes.Aether, 1280, 720, "Normal"),
            ("13-home-3recents-dark-native", ThemeModes.Dark, LookModes.Native, 1280, 720, "Normal"),
            ("14-home-3recents-compact-dark", ThemeModes.Dark, LookModes.Aether, 640, 400, "Compact"),
        ];

        if (threeRecentShots.Any(s => options.MatchesShot(s.Id)))
        {
            await SeedAuditRecentsCountAsync(options.VideoPath, 3);
            foreach (var s in threeRecentShots)
            {
                if (!options.MatchesShot(s.Id))
                {
                    continue;
                }
                await ConfigureWindowThemeLookAsync(window, s.W, s.H, s.Theme, s.Look);
                reports.Add(await CaptureShotAsync(options, s.Id, s.Theme, s.Look, s.WindowMode, expectVideo: false));
            }
        }
    }

    private async Task CaptureSettingsShotsAsync(MainWindow window, VisualAuditOptions options, List<AuditShotReport> reports)
    {
        (string Id, Type Page, string Theme, string Look, int W, int H, string WindowMode)[] settingsShots =
        [
            ("15-settings-general-wide-dark", typeof(GeneralPage), ThemeModes.Dark, LookModes.Aether, 1440, 860, "Normal"),
            ("16-settings-general-light-aether", typeof(GeneralPage), ThemeModes.Light, LookModes.Aether, 1280, 720, "Normal"),
            ("17-settings-general-oled-aether", typeof(GeneralPage), ThemeModes.Oled, LookModes.Aether, 1440, 860, "Normal"),
            ("18-settings-general-dark-native", typeof(GeneralPage), ThemeModes.Dark, LookModes.Native, 1280, 720, "Normal"),
            ("19-settings-general-compact-dark", typeof(GeneralPage), ThemeModes.Dark, LookModes.Aether, 640, 400, "Compact"),
            ("20-settings-playback-dark", typeof(PlaybackPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("21-settings-video-dark", typeof(VideoPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("22-settings-video-light-native", typeof(VideoPage), ThemeModes.Light, LookModes.Native, 1280, 720, "Normal"),
            ("23-settings-audio-dark", typeof(AudioPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("24-settings-subtitles-dark", typeof(SubtitlesPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("25-settings-streaming-dark", typeof(StreamingPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("26-settings-shortcuts-wide-dark", typeof(ShortcutsPage), ThemeModes.Dark, LookModes.Aether, 1440, 860, "Normal"),
            ("27-settings-shortcuts-resized-dark", typeof(ShortcutsPage), ThemeModes.Dark, LookModes.Aether, 1180, 720, "Normal"),
            ("28-settings-shortcuts-compact-dark", typeof(ShortcutsPage), ThemeModes.Dark, LookModes.Aether, 640, 400, "Compact"),
            ("29-settings-advanced-dark", typeof(AdvancedPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("30-settings-about-dark", typeof(AboutPage), ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("31-settings-about-oled", typeof(AboutPage), ThemeModes.Oled, LookModes.Aether, 1280, 720, "Normal"),
        ];

        if (!settingsShots.Any(s => options.MatchesShot(s.Id)))
        {
            return;
        }

        await ConfigureWindowThemeLookAsync(window, 1440, 860, ThemeModes.Dark, LookModes.Aether);
        SetSettingsShown(true);
        await DelayAndFlushAsync(280);

        if (SettingsHost?.Child is not SettingsView settingsView)
        {
            return;
        }

        foreach (var s in settingsShots)
        {
            if (!options.MatchesShot(s.Id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, s.W, s.H, s.Theme, s.Look);
            ShowSettingsPage(settingsView, s.Page);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, s.Id, s.Theme, s.Look, s.WindowMode, expectVideo: false, measureSettingsOverflow: true));
        }

        SetSettingsShown(false);
        await DelayAndFlushAsync(220);
    }

    private async Task CapturePlaybackShotsAsync(MainWindow window, VisualAuditOptions options, List<AuditShotReport> reports)
    {
        string[] playbackShotIds =
        [
            "32-player-slim-dark-aether",
            "33-player-slim-dark-native",
            "34-player-expanded-dark-aether",
            "35-player-expanded-light-aether",
            "36-player-expanded-oled-aether",
            "37-player-expanded-dark-native",
            "38-player-expanded-compact-dark",
            "39-player-seek-hover-dark",
            "40-player-seek-hover-light",
            "41-player-open-menu-dark",
            "42-player-more-menu-dark",
            "43-player-more-menu-light",
            "44-player-context-menu-dark",
            "45-player-context-menu-oled",
            "46-player-chapters-menu-dark",
            "47-player-tracks-flyout-dark",
            "48-player-tracks-flyout-light",
            "49-player-tracks-flyout-native",
            "50-player-video-flyout-dark",
            "51-player-video-flyout-oled",
            "52-player-clips-drawer-dark",
            "53-player-clips-drawer-light",
            "54-player-clips-drawer-native",
            "55-player-sidebar-dark-aether",
            "56-player-sidebar-dark-native",
            "57-player-queue-drawer-dark",
            "58-player-queue-drawer-light",
            "59-player-transcript-pane-dark",
            "60-player-transcript-pane-oled",
            "61-player-diagnostics-dark",
            "62-player-diagnostics-light",
            "63-player-open-url-dark",
            "64-player-open-url-light",
            "65-player-open-url-oled",
            "66-player-lan-stream-dark",
            "67-player-lan-stream-light",
            "68-player-tour-dark",
            "69-player-tour-light",
            "70-player-pip-400x225",
            "71-player-fullscreen-dark",
        ];

        if (!playbackShotIds.Any(options.MatchesShot))
        {
            return;
        }

        await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);

        // Seed 2 clips so the Clips chip & drawer states (including Show all in folder) are visibly exercised.
        App.EnsureClipsLoaded();
        DateTimeOffset now = DateTimeOffset.Now;
        App.Clips.Add(new SavedClip(options.VideoPath!, 4_820_000, 5.4, now - TimeSpan.FromMinutes(4), "Nvenc"));
        App.Clips.Add(new SavedClip(@"C:\Videos\Missing_Audit_Clip_Sample.mp4", 2_140_000, 3.2, now - TimeSpan.FromMinutes(18)));

        EnsureVideoSurface();
        EnsureOsd();
        if (_session is not null && VideoSurface is not null)
        {
            _session.AttachSurface(VideoSurface);
        }
        await WaitUntilAsync(() => VideoSurface is { IsPlayerReady: true } && _session is not null, 10000);
        Open(options.VideoPath!);

        bool videoReady = await WaitUntilAsync(
            () => HasVideo
                  && (_session?.ViewModel.VideoWidth ?? 0) > 0
                  && (VideoSurface?.RenderLoop?.FramesPresented ?? 0) >= 2,
            12000);

        if (!videoReady)
        {
            reports.Add(new AuditShotReport(
                "34-player-expanded-dark-aether", "34-player-expanded-dark-aether.png", ThemeModes.Dark, LookModes.Aether, "Normal",
                ActualWidth, ActualHeight, XamlRoot?.RasterizationScale ?? 1.0,
                0, 0, false, 0, false, false, 0, 0, null, new VisualImageStats(0, 0, 0, 0, 0, true), null,
                "Timed out waiting for decoded video frame."));
            return;
        }

        // Hold on a deterministic paused frame ~25% into the clip at 1280x720.
        double duration = _session?.ViewModel.Duration ?? 0;
        double targetSec = duration > 4 ? Math.Min(2.0, duration * 0.25) : 0.5;
        TrySend(() =>
        {
            _session?.Seek(targetSec, dragging: false);
            _session?.Pause();
        });
        await DelayAndFlushAsync(350);
        window.ResizeClientForAudit(1280, 720);
        NotifyActivity();
        await DelayAndFlushAsync(300);

        // Seed synthetic chapters so both seek-bar chapter segments and Chapters menu are visibly audited.
        double dur = Math.Max(duration, 10.0);
        ShowChapters(ChapterList.Create(new (double Start, string Title)[]
        {
            (0.0, "Opening Titles"),
            (Math.Round(dur * 0.35, 1), "Scene 1 — Arrival"),
            (Math.Round(dur * 0.70, 1), "Finale"),
        }));
        PostBackdropRegion();
        await DelayAndFlushAsync(180);

        // Slim transport bar
        if (options.MatchesShot("32-player-slim-dark-aether"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            SetAuditBarSlim(true);
            await DelayAndFlushAsync(200);
            reports.Add(await CaptureShotAsync(options, "32-player-slim-dark-aether", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: true));
            SetAuditBarSlim(false);
        }
        if (options.MatchesShot("33-player-slim-dark-native"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Native);
            DismissAuditOverlays();
            SetAuditBarSlim(true);
            await DelayAndFlushAsync(200);
            reports.Add(await CaptureShotAsync(options, "33-player-slim-dark-native", ThemeModes.Dark, LookModes.Native, "Normal", expectVideo: true));
            SetAuditBarSlim(false);
        }

        // Expanded transport bar across themes, look modes, and Compact 640x400
        (string Id, string Theme, string Look, int W, int H, string WindowMode)[] expandedShots =
        [
            ("34-player-expanded-dark-aether", ThemeModes.Dark, LookModes.Aether, 1280, 720, "Normal"),
            ("35-player-expanded-light-aether", ThemeModes.Light, LookModes.Aether, 1280, 720, "Normal"),
            ("36-player-expanded-oled-aether", ThemeModes.Oled, LookModes.Aether, 1280, 720, "Normal"),
            ("37-player-expanded-dark-native", ThemeModes.Dark, LookModes.Native, 1280, 720, "Normal"),
            ("38-player-expanded-compact-dark", ThemeModes.Dark, LookModes.Aether, 640, 400, "Compact"),
        ];
        foreach (var s in expandedShots)
        {
            if (!options.MatchesShot(s.Id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, s.W, s.H, s.Theme, s.Look);
            DismissAuditOverlays();
            SetAuditBarSlim(false);
            await DelayAndFlushAsync(200);
            reports.Add(await CaptureShotAsync(options, s.Id, s.Theme, s.Look, s.WindowMode, expectVideo: true));
        }

        // Seek hover preview (bubble + thumbnail)
        if (options.MatchesShot("39-player-seek-hover-dark"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            SetAuditBarSlim(false);
            SeekBar.SetAuditHoverPreview(0.45);
            await WaitUntilAsync(() => SeekBar.HasPreviewFrame, 1200);
            await DelayAndFlushAsync(160);
            reports.Add(await CaptureShotAsync(options, "39-player-seek-hover-dark", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: true));
            SeekBar.SetAuditHoverPreview(null);
        }
        if (options.MatchesShot("40-player-seek-hover-light"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Light, LookModes.Aether);
            DismissAuditOverlays();
            SetAuditBarSlim(false);
            SeekBar.SetAuditHoverPreview(0.45);
            await WaitUntilAsync(() => SeekBar.HasPreviewFrame, 1200);
            await DelayAndFlushAsync(160);
            reports.Add(await CaptureShotAsync(options, "40-player-seek-hover-light", ThemeModes.Light, LookModes.Aether, "Normal", expectVideo: true));
            SeekBar.SetAuditHoverPreview(null);
        }

        // Open menu
        if (options.MatchesShot("41-player-open-menu-dark"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            ShowBarFlyout(OpenMenu, OpenButton, FlyoutPlacementMode.TopEdgeAlignedLeft);
            await WaitForPopupCountAsync(1, 2000);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, "41-player-open-menu-dark", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: true));
            OpenMenu.Hide();
            await DelayAndFlushAsync(140);
        }

        // More menu (Dark & Light)
        foreach ((string id, string theme) in new[] { ("42-player-more-menu-dark", ThemeModes.Dark), ("43-player-more-menu-light", ThemeModes.Light) })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            ShowBarFlyout(MoreMenu, MoreButton, FlyoutPlacementMode.TopEdgeAlignedRight);
            await WaitForPopupCountAsync(1, 2000);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            MoreMenu.Hide();
            await DelayAndFlushAsync(140);
        }

        // Right-click Context menu (Dark & OLED)
        foreach ((string id, string theme) in new[] { ("44-player-context-menu-dark", ThemeModes.Dark), ("45-player-context-menu-oled", ThemeModes.Oled) })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            MenuFlyout ctx = EnsureContextMenu();
            RefreshContextMenu();
            ctx.ShowAt(VideoHost, new FlyoutShowOptions { Position = new Point(220, 72), ShowMode = FlyoutShowMode.Standard });
            await WaitForPopupCountAsync(1, 2000);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            ctx.Hide();
            await DelayAndFlushAsync(140);
        }

        // Chapters menu
        if (options.MatchesShot("46-player-chapters-menu-dark"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            ShowChaptersMenu(showEmptyToast: false, anchor: MoreButton);
            await WaitForPopupCountAsync(1, 2000);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, "46-player-chapters-menu-dark", ThemeModes.Dark, LookModes.Aether, "Normal", expectVideo: true));
            _chaptersMenu?.Hide();
            await DelayAndFlushAsync(140);
        }

        // Audio & Subtitles flyout (Dark Aether, Light Aether, Dark Native)
        foreach ((string id, string theme, string look) in new[]
        {
            ("47-player-tracks-flyout-dark", ThemeModes.Dark, LookModes.Aether),
            ("48-player-tracks-flyout-light", ThemeModes.Light, LookModes.Aether),
            ("49-player-tracks-flyout-native", ThemeModes.Dark, LookModes.Native),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, look);
            DismissAuditOverlays();
            ShowTracks();
            await WaitForPopupCountAsync(1, 3000);
            await DelayAndFlushAsync(280);
            reports.Add(await CaptureShotAsync(options, id, theme, look, "Normal", expectVideo: true));
            _tracksFlyout?.Hide();
            await DelayAndFlushAsync(140);
        }

        // Video flyout (Dark & OLED)
        foreach ((string id, string theme) in new[]
        {
            ("50-player-video-flyout-dark", ThemeModes.Dark),
            ("51-player-video-flyout-oled", ThemeModes.Oled),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            ShowVideo();
            await WaitForPopupCountAsync(1, 2000);
            await DelayAndFlushAsync(280);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            _videoFlyout?.Hide();
            await DelayAndFlushAsync(140);
        }

        // Clips drawer (Dark Aether, Light Aether, Dark Native)
        foreach ((string id, string theme, string look) in new[]
        {
            ("52-player-clips-drawer-dark", ThemeModes.Dark, LookModes.Aether),
            ("53-player-clips-drawer-light", ThemeModes.Light, LookModes.Aether),
            ("54-player-clips-drawer-native", ThemeModes.Dark, LookModes.Native),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, look);
            DismissAuditOverlays();
            EnsureClipLayer();
            ClipDrawer?.Open();
            await DelayAndFlushAsync(300);
            reports.Add(await CaptureShotAsync(options, id, theme, look, "Normal", expectVideo: true));
            ClipDrawer?.Close();
            await DelayAndFlushAsync(180);
        }

        // Sidebar Rail open (Dark Aether & Dark Native)
        foreach ((string id, string look) in new[]
        {
            ("55-player-sidebar-dark-aether", LookModes.Aether),
            ("56-player-sidebar-dark-native", LookModes.Native),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, look);
            DismissAuditOverlays();
            NotifyActivity();
            _rail.SetPinned(true);
            SyncRail();
            await DelayAndFlushAsync(320);
            reports.Add(await CaptureShotAsync(options, id, ThemeModes.Dark, look, "Normal", expectVideo: true));
            CloseRail();
            await DelayAndFlushAsync(180);
        }

        // Queue drawer (Dark & Light)
        foreach ((string id, string theme) in new[]
        {
            ("57-player-queue-drawer-dark", ThemeModes.Dark),
            ("58-player-queue-drawer-light", ThemeModes.Light),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            ShowSidePanel(SidePanel.Queue);
            await DelayAndFlushAsync(320);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            CloseSidePanel();
            await DelayAndFlushAsync(180);
        }

        // Transcript pane (Dark & OLED)
        foreach ((string id, string theme) in new[]
        {
            ("59-player-transcript-pane-dark", ThemeModes.Dark),
            ("60-player-transcript-pane-oled", ThemeModes.Oled),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            ShowSidePanel(SidePanel.Transcript);
            // Wait for async LoadTranscript() on the synthetic clip (no embedded subtitles) to finish before seeding sample lines.
            await DelayAndFlushAsync(260);
            TranscriptPane?.Load(
                new TranscriptLine[]
                {
                    new(0.0, 2.5, "Welcome to the Aether visual quality audit."),
                    new(2.5, 5.5, "Frosted glass surfaces track backdrop blur per frame."),
                    new(5.5, 9.0, "High-contrast typography remains legible across Dark, Light, and OLED."),
                    new(9.0, 12.0, "Click any line to seek immediately to that timestamp."),
                },
                "English (CC)",
                dur,
                string.Empty);
            TranscriptPane?.SetPosition(targetSec);
            await DelayAndFlushAsync(220);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            CloseSidePanel();
            await DelayAndFlushAsync(180);
        }

        // Diagnostics overlay (Ctrl+I, Dark & Light)
        foreach ((string id, string theme) in new[]
        {
            ("61-player-diagnostics-dark", ThemeModes.Dark),
            ("62-player-diagnostics-light", ThemeModes.Light),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            SetDiagnosticsShown(true);
            await DelayAndFlushAsync(280);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            SetDiagnosticsShown(false);
            await DelayAndFlushAsync(180);
        }

        // Open URL dialog (Dark, Light, OLED)
        foreach ((string id, string theme) in new[]
        {
            ("63-player-open-url-dark", ThemeModes.Dark),
            ("64-player-open-url-light", ThemeModes.Light),
            ("65-player-open-url-oled", ThemeModes.Oled),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            OpenAuditUrlDialog("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
            await DelayAndFlushAsync(280);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            CloseOpenUrl();
            await DelayAndFlushAsync(180);
        }

        // LAN Stream dialog (Dark & Light)
        foreach ((string id, string theme) in new[]
        {
            ("66-player-lan-stream-dark", ThemeModes.Dark),
            ("67-player-lan-stream-light", ThemeModes.Light),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            ShowLanStream();
            await DelayAndFlushAsync(280);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            CloseLanStream();
            await DelayAndFlushAsync(180);
        }

        // First-Run Tour (Dark & Light)
        foreach ((string id, string theme) in new[]
        {
            ("68-player-tour-dark", ThemeModes.Dark),
            ("69-player-tour-light", ThemeModes.Light),
        })
        {
            if (!options.MatchesShot(id))
            {
                continue;
            }
            await ConfigureWindowThemeLookAsync(window, 1280, 720, theme, LookModes.Aether);
            DismissAuditOverlays();
            StartTour();
            await DelayAndFlushAsync(320);
            reports.Add(await CaptureShotAsync(options, id, theme, LookModes.Aether, "Normal", expectVideo: true));
            EndTour();
            await DelayAndFlushAsync(180);
        }

        // Picture in Picture (400x225)
        if (options.MatchesShot("70-player-pip-400x225"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            TogglePictureInPicture();
            await WaitUntilAsync(() => IsPictureInPicture, 3000);
            window.ResizePipClientForAudit(400, 225);
            NotifyActivity();
            await DelayAndFlushAsync(350);
            reports.Add(await CaptureShotAsync(options, "70-player-pip-400x225", ThemeModes.Dark, LookModes.Aether, "PiP", expectVideo: true));
            LeavePictureInPicture();
            await WaitUntilAsync(() => !IsPictureInPicture, 3000);
            await DelayAndFlushAsync(220);
        }

        // Fullscreen
        if (options.MatchesShot("71-player-fullscreen-dark"))
        {
            await ConfigureWindowThemeLookAsync(window, 1280, 720, ThemeModes.Dark, LookModes.Aether);
            DismissAuditOverlays();
            window.SetFullScreen(true);
            await WaitUntilAsync(() => window.IsFullScreen, 3000);
            NotifyActivity();
            await DelayAndFlushAsync(350);
            reports.Add(await CaptureShotAsync(options, "71-player-fullscreen-dark", ThemeModes.Dark, LookModes.Aether, "Fullscreen", expectVideo: true));
            window.SetFullScreen(false);
            await WaitUntilAsync(() => !window.IsFullScreen, 3000);
            await DelayAndFlushAsync(220);
        }
    }

    private void OpenAuditUrlDialog(string url)
    {
        if (IsOpenUrlShown)
        {
            return;
        }
        EndTour();
        CloseLanStream();
        LeavePictureInPicture();
        _openUrl.Open(url);
        EnsureOpenUrlOverlay();
        if (OpenUrlOverlay is null)
        {
            return;
        }
        OpenUrlOverlay.RequestedTheme = ElementTheme.Default;
        OpenUrlBox.Text = _openUrl.Text;
        if (_fader is null)
        {
            OpenUrlOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            _fader.Enter(OpenUrlOverlay, null);
            _fader.Slide(OpenUrlCard, true, ChromeFader.FromBelow);
        }
        _chrome.SetHold(ChromeHolds.Dialog, true);
        ApplyChrome();
        RenderOpenUrl();
    }

    private void DismissAuditOverlays()
    {
        SeekBar?.SetAuditHoverPreview(null);
        OpenMenu?.Hide();
        MoreMenu?.Hide();
        SpeedMenu?.Hide();
        _chaptersMenu?.Hide();
        _tracksFlyout?.Hide();
        _videoFlyout?.Hide();
        _contextMenu?.Hide();
        ClipDrawer?.Close();
        CloseRail();
        CloseSidePanel();
        if (_diagnosticsShown)
        {
            SetDiagnosticsShown(false);
        }
        if (IsOpenUrlShown)
        {
            CloseOpenUrl();
        }
        CloseLanStream();
        EndTour();
    }

    private static void ShowSettingsPage(SettingsView settingsView, Type pageType)
    {
        SettingsSection? match = SettingsSection.All.FirstOrDefault(s => s.PageType == pageType);
        if (match is not null)
        {
            settingsView.Show(match);
        }
    }

    private async Task ConfigureWindowThemeLookAsync(MainWindow window, int logicalWidth, int logicalHeight, string themeMode, string lookMode)
    {
        App.Settings.Set(SettingKeys.Theme, themeMode);
        App.Settings.Set(SettingKeys.LookMode, lookMode);
        window.ResizeClientForAudit(logicalWidth, logicalHeight);
        await DelayAndFlushAsync(260);
    }

    private async Task<AuditShotReport> CaptureShotAsync(
        VisualAuditOptions options,
        string shotId,
        string themeMode,
        string lookMode,
        string windowMode,
        bool expectVideo,
        bool measureSettingsOverflow = false,
        bool ignoreSeekBarPopupCheck = false)
    {
        string fileName = shotId + ".png";
        string outputPath = Path.Combine(options.OutputDirectory, fileName);
        double scale = XamlRoot?.RasterizationScale ?? 1.0;

        try
        {
            UpdateLayout();
            PostBackdropRegion();
            await WaitFramesAsync(3);

            int width = Math.Max(1, (int)Math.Round(ActualWidth * scale));
            int height = Math.Max(1, (int)Math.Round(ActualHeight * scale));

            // Temporarily collapse hidden off-screen translated elements (RailHandle at X = -6, closed Rail)
            // because WinUI's RenderTargetBitmap expands its origin to include translated subtrees even when
            // Clip is set, shifting shell chrome relative to the D3D11 video + GPU blur back buffer.
            // During video shots, also clear opaque XAML canvas fills behind SwapChainPanel (OLED BackdropVeil
            // and Fullscreen/PiP VideoHost letterbox) so RenderTargetBitmap preserves transparent pixels over video;
            // canvas already initializes to BackdropFallbackColor before blitting the D3D11 video frame.
            RectangleGeometry? previousClip = Clip;
            Visibility previousVeilVis = BackdropVeil.Visibility;
            Brush? previousVideoHostBg = VideoHost.Background;
            Visibility? previousRailHandleVis = RailHandle is { Visibility: Visibility.Visible } && !_railHandleShown
                ? RailHandle.Visibility
                : null;
            Visibility? previousRailVis = Rail is { Visibility: Visibility.Visible } && !_railShown
                ? Rail.Visibility
                : null;
            var shellBitmap = new RenderTargetBitmap();
            try
            {
                Clip = new RectangleGeometry { Rect = new Rect(0, 0, ActualWidth, ActualHeight) };
                if (previousRailHandleVis is not null)
                {
                    RailHandle!.Visibility = Visibility.Collapsed;
                }
                if (previousRailVis is not null)
                {
                    Rail!.Visibility = Visibility.Collapsed;
                }
                if (expectVideo)
                {
                    BackdropVeil.Visibility = Visibility.Collapsed;
                    VideoHost.Background = null;
                }
                await WaitFramesAsync(1);
                await shellBitmap.RenderAsync(this);
            }
            finally
            {
                if (expectVideo)
                {
                    BackdropVeil.Visibility = previousVeilVis;
                    VideoHost.Background = previousVideoHostBg;
                }
                if (previousRailHandleVis is { } railHandleVis)
                {
                    RailHandle!.Visibility = railHandleVis;
                }
                if (previousRailVis is { } railVis)
                {
                    Rail!.Visibility = railVis;
                }
                Clip = previousClip;
            }
            if (shellBitmap.PixelWidth <= 0 || shellBitmap.PixelHeight <= 0)
            {
                return new AuditShotReport(
                    shotId, fileName, themeMode, lookMode, windowMode, ActualWidth, ActualHeight, scale, 0, 0,
                    false, 0, false, false, 0, 0, null, new VisualImageStats(0, 0, 0, 0, 0, true), null,
                    "RenderTargetBitmap returned zero dimensions.");
            }

            byte[] shellPixels = await ReadBitmapPixelsAsync(shellBitmap);
            (byte bgR, byte bgG, byte bgB) = BackdropFallbackColor(themeMode, lookMode, expectVideo, windowMode);
            byte[] canvas = BgraCompositor.CreateCanvas(width, height, bgR, bgG, bgB);

            bool videoCaptured = false;
            if (expectVideo && VideoSurface is { Opacity: > 0, ActualWidth: > 0, ActualHeight: > 0 })
            {
                using var cts = new CancellationTokenSource(2500);
                CapturedVideoFrame? videoFrame = await VideoSurface.CaptureFrameAsync(cts.Token);
                if (videoFrame is not null)
                {
                    Rect videoRect = VideoSurface.TransformToVisual(this)
                        .TransformBounds(new Rect(0, 0, VideoSurface.ActualWidth, VideoSurface.ActualHeight));
                    BgraCompositor.BlitOpaque(
                        canvas,
                        width,
                        height,
                        videoFrame.BgraPixels,
                        videoFrame.Width,
                        videoFrame.Height,
                        (int)Math.Round(videoRect.X * scale),
                        (int)Math.Round(videoRect.Y * scale),
                        (int)Math.Round(videoRect.Width * scale),
                        (int)Math.Round(videoRect.Height * scale));
                    videoCaptured = true;
                }
            }

            BgraCompositor.BlendPremultipliedOver(canvas, width, height, shellPixels, shellBitmap.PixelWidth, shellBitmap.PixelHeight, 0, 0);

            int openPopupCount = 0;
            bool overlapsSeekBar = false;
            AuditRect? transportRect = ignoreSeekBarPopupCheck ? null : (TryGetElementRect(Osd) ?? TryGetElementRect(SeekBar));
            var popupDebug = new StringBuilder();
            double maxWindowOverflow = 0;
            string? overflowDetail = null;

            MeasureActiveWindowOverflow(ref maxWindowOverflow, ref overflowDetail);

            if (XamlRoot is not null)
            {
                Point pageOrigin = TransformToVisual(null).TransformPoint(new Point(0, 0));
                IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot);
                // GetOpenPopupsForXamlRoot returns top-most first; composite bottom-to-top.
                for (int i = popups.Count - 1; i >= 0; i--)
                {
                    Popup popup = popups[i];
                    if (popup.Child is not FrameworkElement child
                        || child.Visibility != Visibility.Visible
                        || child.ActualWidth <= 0
                        || child.ActualHeight <= 0)
                    {
                        popupDebug.Append($"skip[{i}:{popup.Child?.GetType().Name ?? "null"}];");
                        continue;
                    }

                    openPopupCount++;
                    Point origin = child.TransformToVisual(null).TransformPoint(new Point(0, 0));
                    double relX = origin.X - pageOrigin.X;
                    double relY = origin.Y - pageOrigin.Y;
                    var popupRect = new AuditRect(relX, relY, child.ActualWidth, child.ActualHeight);
                    if (transportRect is { } tr && popupRect.Intersects(tr))
                    {
                        overlapsSeekBar = true;
                    }
                    CheckRectAgainstWindow($"Popup:{child.GetType().Name}", popupRect, ref maxWindowOverflow, ref overflowDetail);

                    (byte[] popupPixels, int bmpW, int bmpH, double drawX, double drawY, bool needsCardBackdrop, string sourceKind) =
                        await CapturePopupVisualAsync(child, relX, relY);

                    if (popupPixels.Length > 0 && bmpW > 0 && bmpH > 0)
                    {
                        if (needsCardBackdrop)
                        {
                            int cardW = Math.Max(1, (int)Math.Round(child.ActualWidth * scale));
                            int cardH = Math.Max(1, (int)Math.Round(child.ActualHeight * scale));
                            (byte cR, byte cG, byte cB, byte cA) = PopupFallbackCardColor(themeMode);
                            byte[] cardFill = BgraCompositor.CreateCanvas(cardW, cardH, cR, cG, cB, cA);
                            BgraCompositor.BlendPremultipliedOver(
                                canvas, width, height, cardFill, cardW, cardH,
                                (int)Math.Round(relX * scale), (int)Math.Round(relY * scale));
                        }
                        BgraCompositor.BlendPremultipliedOver(
                            canvas,
                            width,
                            height,
                            popupPixels,
                            bmpW,
                            bmpH,
                            (int)Math.Round(drawX * scale),
                            (int)Math.Round(drawY * scale));
                    }
                    popupDebug.Append($"[{i}:{child.GetType().Name}->{sourceKind} xy=({drawX:F0},{drawY:F0}) wh=({child.ActualWidth:F0}x{child.ActualHeight:F0}) bmp=({bmpW}x{bmpH})]");
                }
            }

            bool clipChipVisible = ClipLayer is { Visibility: Visibility.Visible }
                && ClipLayer.IsHitTestVisible
                && _clipLayerShown;
            double settingsOverflow = measureSettingsOverflow ? MeasureSettingsRightOverflowDip() : 0;

            VisualImageStats stats = BgraCompositor.AnalyzePixels(canvas, width, height);
            await SaveBgraPngAsync(outputPath, canvas, width, height, scale);

            return new AuditShotReport(
                shotId,
                fileName,
                themeMode,
                lookMode,
                windowMode,
                Math.Round(ActualWidth, 1),
                Math.Round(ActualHeight, 1),
                Math.Round(scale, 3),
                width,
                height,
                videoCaptured,
                openPopupCount,
                overlapsSeekBar,
                clipChipVisible,
                Math.Round(settingsOverflow, 2),
                Math.Round(maxWindowOverflow, 2),
                overflowDetail,
                stats,
                popupDebug.Length > 0 ? popupDebug.ToString() : null,
                null);
        }
        catch (Exception ex)
        {
            return new AuditShotReport(
                shotId,
                fileName,
                themeMode,
                lookMode,
                windowMode,
                Math.Round(ActualWidth, 1),
                Math.Round(ActualHeight, 1),
                Math.Round(scale, 3),
                0,
                0,
                false,
                0,
                false,
                false,
                0,
                0,
                null,
                new VisualImageStats(0, 0, 0, 0, 0, true),
                null,
                ex.Message);
        }
    }

    private void MeasureActiveWindowOverflow(ref double maxOverflow, ref string? detail)
    {
        if (HomeView.Visibility == Visibility.Visible)
        {
            CheckElementAgainstWindow("HomeHero", HomeHero, ref maxOverflow, ref detail);
            if (RecentsPanel is { Visibility: Visibility.Visible })
            {
                CheckElementAgainstWindow("RecentsPanel", RecentsPanel, ref maxOverflow, ref detail);
            }
            CheckElementAgainstWindow("StatusFooter", StatusFooter, ref maxOverflow, ref detail);
        }
        if (Osd is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("Osd", Osd, ref maxOverflow, ref detail);
        }
        if (ClipLayer is { Visibility: Visibility.Visible } && ClipDrawer is { Visibility: Visibility.Visible } && _clipLayerShown)
        {
            CheckElementAgainstWindow("ClipDrawer", ClipDrawer.Surface, ref maxOverflow, ref detail);
        }
        if (_railShown && Rail is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("Rail", Rail, ref maxOverflow, ref detail);
        }
        if (_sidePanel != SidePanel.None && SideLayer is { Visibility: Visibility.Visible } && SideSurface is { } sideSurface)
        {
            CheckElementAgainstWindow("SidePanel", sideSurface, ref maxOverflow, ref detail);
        }
        if (_diagnosticsShown && Diagnostics is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("Diagnostics", Diagnostics, ref maxOverflow, ref detail);
        }
        if (IsOpenUrlShown && OpenUrlOverlay is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("OpenUrlCard", OpenUrlCard, ref maxOverflow, ref detail);
        }
        if (_lanShown && LanStreamOverlay is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("LanStreamCard", LanStreamCard, ref maxOverflow, ref detail);
        }
        if (_tour.IsActive && TourLayer is { Visibility: Visibility.Visible })
        {
            CheckElementAgainstWindow("TourCard", TourCard, ref maxOverflow, ref detail);
        }
        if (IsPictureInPicture && PipChrome is { Visibility: Visibility.Visible } && PipPlayPauseButton is not null)
        {
            CheckElementAgainstWindow("PipPlayPauseButton", PipPlayPauseButton, ref maxOverflow, ref detail);
        }
    }

    private void CheckElementAgainstWindow(string label, FrameworkElement? element, ref double maxOverflow, ref string? detail)
    {
        if (TryGetElementRect(element) is { } rect)
        {
            CheckRectAgainstWindow(label, rect, ref maxOverflow, ref detail);
        }
    }

    private void CheckRectAgainstWindow(string label, AuditRect rect, ref double maxOverflow, ref string? detail)
    {
        double leftOver = -rect.X;
        double topOver = -rect.Y;
        double rightOver = rect.Right - ActualWidth;
        double bottomOver = rect.Bottom - ActualHeight;
        double overflow = Math.Max(Math.Max(leftOver, topOver), Math.Max(rightOver, bottomOver));
        if (overflow > maxOverflow)
        {
            maxOverflow = overflow;
            detail = $"{label} overflow={overflow:F1} (L:{leftOver:F1},T:{topOver:F1},R:{rightOver:F1},B:{bottomOver:F1})";
        }
    }

    private AuditRect? TryGetElementRect(FrameworkElement? element)
    {
        if (element is null || element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return null;
        }
        try
        {
            Rect r = element.TransformToVisual(this).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return new AuditRect(r.X, r.Y, r.Width, r.Height);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private double MeasureSettingsRightOverflowDip()
    {
        if (SettingsHost?.Child is not FrameworkElement root || ActualWidth <= 0)
        {
            return 0;
        }
        double pageRight = ActualWidth;
        double maxOverflow = 0;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            DependencyObject current = queue.Dequeue();
            if (current is SettingsRow or TextBlock or Button or Border { Name: "ContentColumn" })
            {
                if (current is FrameworkElement fe && fe.Visibility == Visibility.Visible && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                {
                    try
                    {
                        Rect bounds = fe.TransformToVisual(this).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                        double overflow = bounds.Right - pageRight;
                        if (overflow > maxOverflow)
                        {
                            maxOverflow = overflow;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            int childCount = VisualTreeHelper.GetChildrenCount(current);
            for (int i = 0; i < childCount; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
        }
        return maxOverflow;
    }

    private async Task<(byte[] Pixels, int Width, int Height, double DrawX, double DrawY, bool NeedsCardBackdrop, string SourceKind)>
        CapturePopupVisualAsync(FrameworkElement child, double childRelX, double childRelY)
    {
        // 1. Direct render (works for MenuFlyoutPresenter and standard constrained popups).
        if (await TryRenderElementAsync(child) is { } direct)
        {
            return (direct.Pixels, direct.Width, direct.Height, childRelX, childRelY, false, "child");
        }

        Point pageOrigin = TransformToVisual(null).TransformPoint(new Point(0, 0));

        // 2. WinUI 3 FlyoutPresenter itself often yields 0x0 in RenderTargetBitmap; its template root
        //    (ScrollViewer / Border) includes the frosted background, border stroke, and content.
        if (VisualTreeHelper.GetChildrenCount(child) > 0
            && VisualTreeHelper.GetChild(child, 0) is FrameworkElement templateRoot
            && await TryRenderElementAsync(templateRoot) is { } rootShot)
        {
            Point origin = templateRoot.TransformToVisual(null).TransformPoint(new Point(0, 0));
            return (rootShot.Pixels, rootShot.Width, rootShot.Height, origin.X - pageOrigin.X, origin.Y - pageOrigin.Y, false, templateRoot.GetType().Name);
        }

        // 3. Final fallback: render the Flyout's inner UserControl content (e.g. TracksPanel / VideoPanel).
        if (child is ContentControl { Content: FrameworkElement content }
            && await TryRenderElementAsync(content) is { } contentShot)
        {
            Point origin = content.TransformToVisual(null).TransformPoint(new Point(0, 0));
            return (contentShot.Pixels, contentShot.Width, contentShot.Height, origin.X - pageOrigin.X, origin.Y - pageOrigin.Y, true, content.GetType().Name);
        }

        return ([], 0, 0, childRelX, childRelY, false, "empty");
    }

    private static async Task<(byte[] Pixels, int Width, int Height)?> TryRenderElementAsync(UIElement element)
    {
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(element);
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return null;
            }
            byte[] pixels = await ReadBitmapPixelsAsync(bitmap);
            return MaxAlpha(pixels) > 0 ? (pixels, bitmap.PixelWidth, bitmap.PixelHeight) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte MaxAlpha(ReadOnlySpan<byte> bgra)
    {
        byte max = 0;
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] > max)
            {
                max = bgra[i];
                if (max == 255)
                {
                    break;
                }
            }
        }
        return max;
    }

    private static (byte R, byte G, byte B) BackdropFallbackColor(string themeMode, string lookMode, bool expectVideo, string windowMode)
    {
        if (expectVideo)
        {
            return windowMode is "Fullscreen" or "PiP" || themeMode == ThemeModes.Oled
                ? ((byte)0, (byte)0, (byte)0)
                : ((byte)12, (byte)14, (byte)18);
        }
        return themeMode switch
        {
            ThemeModes.Oled => ((byte)0, (byte)0, (byte)0),
            ThemeModes.Light => LookModes.IsNative(lookMode) ? ((byte)248, (byte)248, (byte)248) : ((byte)243, (byte)243, (byte)243),
            _ => LookModes.IsNative(lookMode) ? ((byte)20, (byte)22, (byte)26) : ((byte)28, (byte)30, (byte)34),
        };
    }

    private static (byte R, byte G, byte B, byte A) PopupFallbackCardColor(string themeMode) => themeMode switch
    {
        ThemeModes.Light => (252, 252, 252, 230),
        ThemeModes.Oled => (6, 7, 9, 204),
        _ => (14, 16, 20, 158),
    };

    private static async Task<byte[]> ReadBitmapPixelsAsync(RenderTargetBitmap bitmap)
    {
        IBuffer buffer = await bitmap.GetPixelsAsync();
        byte[] bytes = new byte[buffer.Length];
        using var reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task SaveBgraPngAsync(string filePath, byte[] bgra, int width, int height, double scale)
    {
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)width,
            (uint)height,
            96.0 * scale,
            96.0 * scale,
            bgra);
        await encoder.FlushAsync();

        stream.Seek(0);
        uint size = checked((uint)stream.Size);
        byte[] png = new byte[size];
        using (var reader = new DataReader(stream))
        {
            await reader.LoadAsync(size);
            reader.ReadBytes(png);
        }
        await File.WriteAllBytesAsync(filePath, png);
    }

    private async Task DelayAndFlushAsync(int milliseconds)
    {
        await Task.Delay(milliseconds);
        await WaitFramesAsync(2);
    }

    private Task WaitFramesAsync(int frameCount)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int remaining = Math.Max(1, frameCount);
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            if (--remaining <= 0)
            {
                CompositionTarget.Rendering -= handler;
                tcs.TrySetResult();
            }
        };
        CompositionTarget.Rendering += handler;
        return tcs.Task;
    }

    private async Task<bool> WaitForPopupCountAsync(int minCount, int timeoutMs) =>
        await WaitUntilAsync(() => XamlRoot is not null && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count >= minCount, timeoutMs);

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }
            await Task.Delay(35);
        }
        return predicate();
    }

    private static void WriteAuditManifest(VisualAuditOptions options, IReadOnlyList<AuditShotReport> reports, string? fatalError)
    {
        string manifestPath = Path.Combine(options.OutputDirectory, "manifest.json");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("generatedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            writer.WriteString("outputDirectory", options.OutputDirectory);
            if (options.VideoPath is not null)
            {
                writer.WriteString("videoPath", options.VideoPath);
            }
            else
            {
                writer.WriteNull("videoPath");
            }
            if (fatalError is not null)
            {
                writer.WriteString("fatalError", fatalError);
            }
            else
            {
                writer.WriteNull("fatalError");
            }
            writer.WriteNumber("shotCount", reports.Count);
            writer.WriteNumber("failedCount", reports.Count(r => r.Error is not null));
            writer.WriteNumber("blankCount", reports.Count(r => r.Stats.IsLikelyBlank));
            writer.WriteNumber("overlapCount", reports.Count(r => r.AnyPopupOverlapsSeekBar));
            writer.WriteNumber("settingsOverflowCount", reports.Count(r => r.SettingsMaxRightOverflowDip > 0.5));
            writer.WriteNumber("windowOverflowCount", reports.Count(r => r.WindowOverflowDip > 0.5));
            writer.WriteStartArray("shots");
            foreach (AuditShotReport shot in reports)
            {
                writer.WriteStartObject();
                writer.WriteString("id", shot.Id);
                writer.WriteString("file", shot.FileName);
                writer.WriteString("theme", shot.Theme);
                writer.WriteString("lookMode", shot.LookMode);
                writer.WriteString("windowMode", shot.WindowMode);
                writer.WriteNumber("logicalWidth", shot.LogicalWidth);
                writer.WriteNumber("logicalHeight", shot.LogicalHeight);
                writer.WriteNumber("rasterizationScale", shot.RasterizationScale);
                writer.WriteNumber("pixelWidth", shot.PixelWidth);
                writer.WriteNumber("pixelHeight", shot.PixelHeight);
                writer.WriteBoolean("videoFrameCaptured", shot.VideoFrameCaptured);
                writer.WriteNumber("openPopupCount", shot.OpenPopupCount);
                writer.WriteBoolean("anyPopupOverlapsSeekBar", shot.AnyPopupOverlapsSeekBar);
                writer.WriteBoolean("clipChipVisible", shot.ClipChipVisible);
                writer.WriteNumber("settingsMaxRightOverflowDip", shot.SettingsMaxRightOverflowDip);
                writer.WriteNumber("windowOverflowDip", shot.WindowOverflowDip);
                if (shot.OverflowDetail is not null)
                {
                    writer.WriteString("overflowDetail", shot.OverflowDetail);
                }
                writer.WriteNumber("meanLuma", shot.Stats.MeanLuma);
                writer.WriteNumber("nonBlackRatio", shot.Stats.NonBlackRatio);
                writer.WriteNumber("distinctSampledColors", shot.Stats.DistinctSampledColors);
                writer.WriteBoolean("isLikelyBlank", shot.Stats.IsLikelyBlank);
                if (shot.PopupDebug is not null)
                {
                    writer.WriteString("popupDebug", shot.PopupDebug);
                }
                if (shot.Error is not null)
                {
                    writer.WriteString("error", shot.Error);
                }
                else
                {
                    writer.WriteNull("error");
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        File.WriteAllText(manifestPath, Encoding.UTF8.GetString(stream.ToArray()), new UTF8Encoding(false));
    }
}
