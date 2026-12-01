using System.ComponentModel;
using Aether.Core.Interop;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Mpv;
using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether.Core.Playback.Input;
using Aether.Core.Playback.Streams;
using Aether.Core.Playback.Thumbnails;
using Aether_App.Controls;
using Aether_App.Playback;
using Aether_App.Settings;
using Aether_App.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Aether_App;

/// <summary>
/// The player shell: core lifecycle, deferred element wiring, playback open/state dispatch, settings overlay,
/// and top-level state rendering. Cohesive subsystems live in sibling partials (<c>MainPage.Engine</c>,
/// <c>MainPage.OpenUrl</c>, <c>MainPage.Home</c>, <c>MainPage.Volume</c>, <c>MainPage.Chrome</c>,
/// <c>MainPage.OpenAndDrop</c>, etc.). Everything here runs on the UI thread.
/// </summary>
public sealed partial class MainPage : Page
{
    private const string PlayGlyph = ""; // PlaySolid and PauseSolid: the handoff fills both
    private const string PauseGlyph = "";
    private const string ReplayGlyph = ""; // UpdateRestore: the counter-clockwise arrow of frame 3.4
    private const string FullScreenGlyph = "";
    private const string ExitFullScreenGlyph = "";

    private sealed record PendingOpenRequest(string Path, PlaybackCarryOver? Carry, OpenedLink? Link, bool FromQueue);

    private IShellWindow? _host;
    private bool _isLoaded;

    private string? _currentPath;
    private string? _pendingOpen; // a file from the command line, opened once the engine and video output are up
    private PendingOpenRequest? _pendingOpenRequest;
    private Task _recentInsertTask = Task.CompletedTask;
    private bool _durationRecorded;
    private bool _settingsShown;
    private string? _lastPositionText;
    private string? _lastDurationText;
    private string? _lastDecoder;
    private bool _afterFirstFrameStarted;
    private bool _staticStringsApplied;
    private bool _videoSurfaceWired;
    private bool _osdWired;
    private bool _settingsUiWired;
    private bool _pipBackWired;
    private bool _clipsSubscribed;
    private bool _shortcutsSubscribed;
    private bool _nativeLook;
    private bool _oledTheme;
    private bool _lastHasVideo;
    private static readonly SolidColorBrush PureBlackVeilBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush NativeDarkVeilBrush = new(Windows.UI.Color.FromArgb(0xA8, 0x0C, 0x0E, 0x12));
    private SeekThumbnailService? _thumbnails;

    public MainPage()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) =>
        {
            if (!_isLoaded)
            {
                return;
            }
            Render();
            if (IsOpenUrlShown)
            {
                RenderOpenUrl();
            }
        };
        TitleBar.ActualThemeChanged += (_, _) => ApplyTitleBarButtonBrushes();
        IsTabStop = true; // receives the frame-step and playback keys
        _chrome.SetHold(ChromeHolds.NotPlaying, true);
        AddHandler(KeyDownEvent, new KeyEventHandler(OnAnyKeyDown), handledEventsToo: true);
        InitializeRail();
        InitializeTour();
        InitializeQueue();
        InitializeSponsorBlock();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        LayoutUpdated += (_, _) => PostBackdropRegion();
        SizeChanged += (_, _) =>
        {
            PlaceRail();
            UpdateToastPlacement();
            UpdateHomeCompactLayout();
        };
    }

    /// <summary>Labels that never change, from the strings file (the XAML text matches en-us for instant frame-1 paint).</summary>
    private void ApplyStaticStrings()
    {
        if (_staticStringsApplied)
        {
            return;
        }
        _staticStringsApplied = true;
        TitleAppName.Text = AppStrings.Get("App_Name");
        ToolTipService.SetToolTip(SettingsButton, AppStrings.Get("TitleBar_SettingsTooltip"));
        AutomationProperties.SetName(SettingsButton, AppStrings.Get("Settings_Title"));
        OpenFileLabel.Text = AppStrings.Get("EmptyState_OpenFile");
        OpenUrlLabel.Text = AppStrings.Get("EmptyState_OpenUrl");
        StatusEngineInfo.Text = AppStrings.Get("EmptyState_EngineRenderer");
        ApplyCaptionStrings();
    }

    private void SetPositionText(string text)
    {
        if (PositionText is not null && !string.Equals(_lastPositionText, text, StringComparison.Ordinal))
        {
            _lastPositionText = text;
            PositionText.Text = text;
        }
    }

    private void SetDurationText(string text)
    {
        if (DurationText is not null && !string.Equals(_lastDurationText, text, StringComparison.Ordinal))
        {
            _lastDurationText = text;
            DurationText.Text = text;
        }
    }

    private void EnsureVideoSurface()
    {
        if (VideoSurface is not null && _videoSurfaceWired)
        {
            return;
        }
        FindName(nameof(VideoSurface));
        if (VideoSurface is null || _videoSurfaceWired)
        {
            return;
        }
        _videoSurfaceWired = true;
        InitializeBackdrop();
        VideoSurface.SizeChanged += (_, _) => UpdateSubtitleLift();
        VideoSurface.CompositionScaleChanged += (_, _) => PostBackdropRegion();
        VideoSurface.PlayerReady += (_, _) =>
        {
            PerfLog.Mark("engine_ready_ms", flushImmediately: true);
            OpenPending();
        };
        if (_session is not null)
        {
            _session.AttachSurface(VideoSurface);
        }
        FitVideo();
    }

    private void EnsureOsd()
    {
        if (Osd is not null && _osdWired)
        {
            return;
        }
        App.EnsurePlayerStylesLoaded();
        FindName(nameof(Osd));
        if (Osd is null || _osdWired)
        {
            return;
        }
        _osdWired = true;
        // Light dismiss would otherwise swallow the first click on the pill, e.g. Mute under the flyout.
        VolumeFlyout.OverlayInputPassThroughElement = Osd;
        VolumeFlyoutContent.AddHandler(PointerPressedEvent, new PointerEventHandler(OnVolumeFlyoutPressed), true);
        VolumeFlyoutContent.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnVolumeFlyoutReleased), true);
        VolumeFlyoutContent.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnVolumeFlyoutReleased), true);
        AutomationProperties.SetName(OpenButton, AppStrings.Get("Menu_OpenFile"));
        AutomationProperties.SetName(VolumeButton, AppStrings.Get("Transport_Volume"));
        AutomationProperties.SetName(VolumeSlider, AppStrings.Get("Transport_Volume"));
        InitializeTransport();
        InitializeBar();
        InitializeLive();
        ApplyTransportStrings();
        ApplyBarLookMode(LookCornerRadii.For(_nativeLook ? LookModes.Native : LookModes.Aether));
        ApplyShortcutLabels();
        SyncVolume();
        ShowSpeed(_speed);
        SyncLoop();
        SyncAlwaysOnTop();
        ShowQuality(_quality);
        UpdateChapterButtons();
        _fader?.Fade(Osd, _chromeShown);
        Osd.IsHitTestVisible = _chromeShown;
    }

    private void EnsureSettingsUi()
    {
        if (SettingsHost is null)
        {
            FindName(nameof(SettingsHost));
        }
        if (SettingsBackButton is null)
        {
            FindName(nameof(SettingsBackButton));
        }
        if (SettingsBackButton is not null && !_settingsUiWired)
        {
            _settingsUiWired = true;
            ToolTipService.SetToolTip(SettingsBackButton, AppStrings.Get("Settings_Back"));
            AutomationProperties.SetName(SettingsBackButton, AppStrings.Get("Settings_Back"));
            ApplyTitleBarButtonBrushes();
        }
    }

    private void EnsurePipBackButton()
    {
        if (PipBackButton is not null && _pipBackWired)
        {
            return;
        }
        FindName(nameof(PipBackButton));
        if (PipBackButton is not null && !_pipBackWired)
        {
            _pipBackWired = true;
            string backToFull = AppStrings.Get("Pip_BackToFullWindow");
            ToolTipService.SetToolTip(PipBackButton, backToFull);
            AutomationProperties.SetName(PipBackButton, backToFull);
        }
    }

    private void EnsureTopScrim()
    {
        if (TopScrim is null)
        {
            FindName(nameof(TopScrim));
            if (TopScrim is not null)
            {
                _fader?.Fade(TopScrim, _chromeShown);
            }
        }
    }

    private void EnsureClipsSubscribed()
    {
        if (!_clipsSubscribed)
        {
            _clipsSubscribed = true;
            App.Clips.Changed += OnClipsShelfChanged;
        }
    }

    private void OnClipsShelfChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isLoaded && HasVideo && !IsPictureInPicture && ClipLayer is null && App.Clips.Items.Count > 0)
            {
                Render();
            }
        });

    /// <summary>Updates surface corner radii between Aether glass and Native 8 px mode (12.2) and syncs the backdrop veil.</summary>
    internal void ApplyLookMode(bool native, bool oled = false)
    {
        _nativeLook = native;
        _oledTheme = oled;
        LookCornerRadii radii = LookCornerRadii.For(native ? LookModes.Native : LookModes.Aether);
        HeroTile.CornerRadius = new CornerRadius(radii.Tile);
        var homeActionRadius = new CornerRadius(native ? radii.Overlay : 18);
        OpenFileButton.CornerRadius = homeActionRadius;
        OpenUrlButton.CornerRadius = homeActionRadius;
        if (StreamCancelButton is not null)
        {
            StreamCancelButton.CornerRadius = homeActionRadius;
        }
        ApplyBarLookMode(radii);
        ApplyRailLookMode(radii);
        ApplySideLookMode();
        ApplyClipLookMode();
        if (PipPlayPauseButton is not null)
        {
            PipPlayPauseButton.CornerRadius = new CornerRadius(native ? radii.PlayButton : 24);
        }
        UpdateBackdropVeil(_lastHasVideo);
        PostBackdropRegion();
    }

    /// <summary>Paints the letterbox canvas pure black synchronously before Fullscreen or PiP presenter transitions to avoid any light backdrop flash.</summary>
    internal void PrepareForLetterboxTransition()
    {
        if (HasVideo && !_settingsShown)
        {
            VideoHost.Background = ThemeTokens.Get<Brush>(VideoHost, "AetherSurfaceLetterboxBrush");
        }
    }

    private void UpdateBackdropVeil(bool hasVideo)
    {
        if (_oledTheme)
        {
            BackdropVeil.Background = PureBlackVeilBrush;
            BackdropVeil.Visibility = Visibility.Visible;
        }
        else if (_nativeLook && !hasVideo && ThemeTokens.AppTheme == ElementTheme.Dark)
        {
            BackdropVeil.Background = NativeDarkVeilBrush;
            BackdropVeil.Visibility = Visibility.Visible;
        }
        else
        {
            BackdropVeil.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>The strip the window uses as its drag region.</summary>
    public UIElement TitleBarDragRegion => TitleBarDragArea;

    /// <summary>Set once by the window that hosts this page.</summary>
    public IShellWindow? Host
    {
        get => _host;
        set
        {
            if (_host is not null)
            {
                _host.FullScreenChanged -= OnFullScreenChanged;
                _host.PictureInPictureChanged -= OnPictureInPictureChanged;
                _host.TitleBarPointerMoved -= OnTitleBarPointerMoved;
                _host.AlwaysOnTopChanged -= OnAlwaysOnTopChanged;
                _host.TaskbarCommandRequested -= OnTaskbarCommand;
                _host.MediaCommandRequested -= OnMediaCommand;
                _host.MediaSeekRequested -= OnMediaSeek;
            }
            _host = value;
            if (_host is not null)
            {
                _host.FullScreenChanged += OnFullScreenChanged;
                _host.PictureInPictureChanged += OnPictureInPictureChanged;
                _host.TitleBarPointerMoved += OnTitleBarPointerMoved;
                _host.AlwaysOnTopChanged += OnAlwaysOnTopChanged;
                _host.TaskbarCommandRequested += OnTaskbarCommand;
                _host.MediaCommandRequested += OnMediaCommand;
                _host.MediaSeekRequested += OnMediaSeek;
            }
            SyncAlwaysOnTop();
        }
    }

    /// <summary>A key-up never arrives once the window loses activation; release held keys and the cursor.</summary>
    public void OnWindowActivationChanged(bool active)
    {
        _windowActive = active;
        ApplyTitleBarButtonBrushes();
        if (!active)
        {
            _session?.ReleaseKeys();
        }
        UpdateCursor();
    }

    public void ApplyTitleBarButtonBrushes()
    {
        Brush glyph = ThemeTokens.Get<Brush>(TitleBar.ActualTheme, _windowActive ? "AetherCaptionGlyphBrush" : "AetherCaptionGlyphInactiveBrush");
        SettingsButton.Foreground = glyph;
        if (SettingsBackButton is not null)
        {
            SettingsBackButton.Foreground = glyph;
        }
        CaptionMinimize.Foreground = glyph;
        CaptionMaximize.Foreground = glyph;
        CaptionClose.Foreground = glyph;
    }

    // ---- Page lifecycle ----

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        AppToasts.Requested += OnToastRequested;
        if (_pendingOpen is not null || VisualAuditSession.IsActive)
        {
            EnsureFader();
            EnsureVideoSurface();
            if (_pendingOpen is not null)
            {
                EnsureOsd();
            }
            StartEngineIfNeeded();
        }
        else
        {
            // Keep libmpv-2.dll unmapped on idle Home startup; verify binary presence without LoadLibrary so
            // MissingBinary still surfaces immediately and playback initializes libmpv on first open.
            _startup = App.IsMpvBinaryPresent ? StartupPhase.Ready : StartupPhase.MissingBinary;
        }
        Render();
        Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Runs immediately after the first frame is painted so shortcut registration, recents I/O, update schedulers,
    /// and compositor animations never delay first-frame display on Home startup.
    /// </summary>
    internal void OnAfterFirstFrame()
    {
        if (!_isLoaded || _afterFirstFrameStarted)
        {
            return;
        }
        _afterFirstFrameStarted = true;
        ApplyStaticStrings();
        EnsureFader();
        EnsureToasts();
        EnsureRailHandle();

        if (!VisualAuditSession.IsActive)
        {
            YtDlpManager.StartScheduledUpdates();
            UpdateService.StartScheduledChecks();
        }

        if (!_shortcutsSubscribed)
        {
            _shortcutsSubscribed = true;
            App.Shortcuts.Changed += OnShortcutsChanged;
            BuildShortcuts();
            ApplyShortcutLabels();
        }

        if (_pendingOpen is not null || _pendingOpenRequest is not null || VisualAuditSession.IsActive)
        {
            StartEngineIfNeeded();
        }
        else
        {
            EnsureRecentsSubscribedAndLoaded();
            if (_startup == StartupPhase.Ready)
            {
                Render();
                QueueLaunchTour();
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        CleanupBackdrop();
        _startupVersion++; // a startup still running disposes its engine when it returns
        CancelStreamResolution();
        CancelQualitySwitch();
        _chromeTimer?.Stop();
        _volumeHoverTimer?.Stop();
        _openUrlTimer?.Stop();
        _copiedTimer?.Stop();
        _bar?.Stop();
        _subtitleLift?.Stop();
        _railSlide.Stop();
        _sideSlide.Stop();
        _tourLight.Stop();
        EndTour();
        if (CopyDetailsLabel is not null)
        {
            CopyDetailsLabel.Text = AppStrings.Get("Shell_EngineFailedCopyDetails");
        }
        if (_clipsSubscribed && App.IsClipsCreated)
        {
            App.Clips.Changed -= OnClipsShelfChanged;
        }
        if (_recentsSubscribed)
        {
            if (App.IsRecentsCreated)
            {
                App.Recents.Changed -= OnRecentsChanged;
            }
            if (App.IsResumeCreated)
            {
                App.Resume.Changed -= OnResumeChanged;
            }
        }
        if (_shortcutsSubscribed && App.IsShortcutsCreated)
        {
            App.Shortcuts.Changed -= OnShortcutsChanged;
        }
        AppToasts.Requested -= OnToastRequested;
        SaveResumePosition(background: false);
        _recentsThumbCts?.Cancel();
        _recentsThumbCts?.Dispose();
        _recentsThumbCts = null;
        _thumbnails?.Dispose();
        _thumbnails = null;
        ShutDownLanStream();
        CursorVisibility.Show();
        if (_session is { } session)
        {
            session.ViewModel.PropertyChanged -= OnViewModelChanged;
            session.FileEnded -= OnFileEnded;
            session.Dispose();
            _session = null;
        }
    }

    // ---- Playback ----

    /// <summary>Opens the file now if the engine and its video output are up, otherwise once they are.</summary>
    public void OpenWhenReady(string path)
    {
        _pendingOpen = path;
        if (_isLoaded)
        {
            EnsureVideoSurface();
            EnsureOsd();
            StartEngineIfNeeded();
        }
        OpenPending();
    }

    private void OpenPending()
    {
        if (_pendingOpenRequest is { } request && _session is not null && VideoSurface is { IsPlayerReady: true })
        {
            _pendingOpenRequest = null;
            Open(request.Path, request.Carry, request.Link, request.FromQueue);
            return;
        }
        if (_pendingOpen is { } pending && _session is not null)
        {
            EnsureVideoSurface();
            if (VideoSurface is not { IsPlayerReady: true })
            {
                return;
            }
            _pendingOpen = null;
            // Another file opened during the restart replaces the one that was playing, without its position.
            PlaybackCarryOver? carry = _carryOver?.Path == pending ? _carryOver : null;
            _carryOver = null;
            if (carry is { ShouldResolveStream: true, OriginalWebLink: { } originalLink })
            {
                StartResolvingStream(originalLink, carry);
            }
            else
            {
                Open(pending, carry);
            }
        }
    }

    /// <param name="link">The link this stream was resolved from, or null for a file.</param>
    /// <param name="fromQueue">Moving through the queue: the next file keeps the picked languages and the video adjustments.</param>
    private void Open(string path, PlaybackCarryOver? carry = null, OpenedLink? link = null, bool fromQueue = false)
    {
        if (_session is not { } session)
        {
            if (!IsEngineAvailable && _startup != StartupPhase.Starting)
            {
                return;
            }
            _pendingOpenRequest = new PendingOpenRequest(path, carry, link, fromQueue);
            EnsureVideoSurface();
            EnsureOsd();
            StartEngineIfNeeded();
            Render();
            return;
        }
        EnsureVideoSurface();
        EnsureOsd();
        if (VideoSurface is not { IsPlayerReady: true })
        {
            _pendingOpenRequest = new PendingOpenRequest(path, carry, link, fromQueue);
            return;
        }
        _pendingOpenRequest = null;
        App.EnsureResumeLoaded();
        _ = App.EnsureRecentsLoadedAsync();
        _ = App.EnsureClipsLoadedAsync();
        EnsureClipsSubscribed();
        EndTour(); // the user has gone on to watch something
        SaveResumePosition(background: true);
        // A link is remembered by its page address: the stream address expires within hours.
        string resumeKey = link?.WebLink ?? path;
        double? startAt = carry?.Position ?? (App.Settings.Current.ResumePlayback ? App.Resume.TryGet(resumeKey) : null);
        _currentPath = path;
        SyncClipRange();
        _currentWebLink = link?.WebLink;
        _streamTitle = link?.Title;
        SyncLanStreamSource(path);
        RefreshQueue(path, isLink: link is not null);
        ResetChapters(link?.Chapters);
        ResetLinkSubtitles(link?.Subtitles, carry);
        ResetSubtitleFiles(path, isLink: link is not null, carry);
        LoadSponsorSegments(link?.WebLink);
        ResetLive(link?.IsLive == true);
        ResetThumbnails(path, link);
        ResetQuality(link);
        // A restart carries the position over by itself; only a saved position is worth announcing.
        ResetResumeOffer(carry is null ? startAt : null, resumeKey);
        string headerFields = link?.HttpHeaders is { Count: > 0 } headers
            ? string.Join(",", headers.Select(kv => string.Concat(kv.Key, ": ", kv.Value)))
            : string.Empty;
        string fileOptions = MpvLoadOptions.ForStream(link?.AudioUrl);
        _fitWindowPending = carry is null; // after a restart the window keeps the size it has
        _durationRecorded = false;
        _tracksPanel?.EndMix();
        _transcriptKey = null;
        _pendingMix = null;
        _mixPending = false;
        _trackChoices = carry?.Tracks; // another file starts on mpv's own picks
        _restoreTracks = carry?.Tracks;
        if (!fromQueue && carry is null)
        {
            _trackPreference = null;
        }
        _followTracks = fromQueue ? _trackPreference : null;
        ApplyVideoForOpen(afterRestart: carry is not null, keepAdjustments: fromQueue);
        TrySend(() =>
        {
            if (carry is { Paused: true })
            {
                session.Pause(); // a new core starts unpaused
            }
            session.Context.SetProperty("http-header-fields", headerFields); // a file or another site must not inherit them
            session.Open(path, startAt, fileOptions, restoredAtEnd: carry?.IsAtEnd == true);
        });
        if (link is null)
        {
            string name = Path.GetFileName(path);
            _recentInsertTask = Task.Run(async () =>
            {
                await App.EnsureRecentsLoadedAsync().ConfigureAwait(false);
                App.Recents.Add(path, name, DateTimeOffset.Now);
            });
        }
        Render();
    }

    /// <summary>Remembers where the current file is, for the next time it is opened (5.10).</summary>
    private void SaveResumePosition(bool background)
    {
        if ((_currentWebLink ?? _currentPath) is not { } path || _session?.ViewModel is not { } vm || !HasVideo || !App.Settings.Current.ResumePlayback)
        {
            return;
        }
        double position = vm.Position;
        double duration = vm.Duration;
        DateTimeOffset now = DateTimeOffset.Now;
        if (background)
        {
            _ = Task.Run(async () =>
            {
                await App.EnsureResumeLoadedAsync().ConfigureAwait(false);
                App.Resume.Save(path, position, duration, now);
            });
        }
        else
        {
            App.EnsureResumeLoaded();
            App.Resume.Save(path, position, duration, now); // on close: a queued write could be lost with the process
        }
    }

    private void TogglePause()
    {
        if (_session is { } session && HasVideo)
        {
            TrySend(session.TogglePause);
        }
    }

    /// <summary>mpv rejects commands only while the core shuts down; there is nothing to do then.</summary>
    private static void TrySend(Action send)
    {
        try
        {
            send();
        }
        catch (MpvException)
        {
        }
    }

    private bool HasVideo =>
        _session?.ViewModel.Status is PlaybackStatus.Playing or PlaybackStatus.Paused or PlaybackStatus.Ended;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        PlayerViewModel vm = _session!.ViewModel;
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.Position):
                OnSponsorPosition(vm);
                OnChapterSkipPosition(vm);
                UpdateClock(vm);
                UpdateMediaTimeline(vm);
                if (_sidePanel == SidePanel.Transcript)
                {
                    TranscriptPane?.SetPosition(vm.Position);
                }
                break;
            case nameof(PlayerViewModel.Duration):
                UpdateClock(vm);
                RecordDuration(vm);
                break;
            case nameof(PlayerViewModel.Volume):
                SyncVolume();
                break;
            case nameof(PlayerViewModel.Speed):
                ShowSpeed(vm.Speed);
                break;
            case nameof(PlayerViewModel.IsLooping):
                SyncLoop();
                break;
            case nameof(PlayerViewModel.VideoWidth):
            case nameof(PlayerViewModel.VideoHeight):
                FitVideo();
                QueueWindowSync();
                break;
            case nameof(PlayerViewModel.Status):
                UpdateClock(vm); // an ended file reads its full duration
                RecordDuration(vm);
                RestoreTracksOnceLoaded();
                FollowTracksOnceLoaded();
                LoadChaptersOnceLoaded();
                AddLinkSubtitlesOnceLoaded();
                AddSubtitleFilesOnceLoaded();
                LoadTranscriptOnceLoaded();
                ShowResumeOfferOnceLoaded();
                EndQualitySwitchOnceLoaded();
                Render();
                break;
            case nameof(PlayerViewModel.IsPaused):
                Render();
                break;
            case nameof(PlayerViewModel.Decoder):
                if (HardwareDecodeFallback.Occurred(_lastDecoder, vm.Decoder))
                {
                    _toasts?.Show("hwdec-failed", AppStrings.Get("Toast_HwDecFailed"), ToastTone.Failure,
                        AppStrings.Get("Toast_Settings"), () => SetSettingsShown(true));
                }
                _lastDecoder = vm.Decoder;
                break;
            case nameof(PlayerViewModel.State) when _diagnosticsShown:
                UpdateDiagnostics(vm.State);
                break;
        }
    }

    /// <summary>The recents row shows the length once the file or stream has loaded; once per opened item.</summary>
    private void RecordDuration(PlayerViewModel vm)
    {
        if (_durationRecorded || !HasVideo || vm.Duration <= 0 || (_currentWebLink ?? _currentPath) is not { } location)
        {
            return;
        }
        _durationRecorded = true;
        double duration = vm.Duration;
        Task recentInsert = _recentInsertTask;
        _ = Task.Run(async () =>
        {
            await recentInsert.ConfigureAwait(false);
            await App.EnsureRecentsLoadedAsync().ConfigureAwait(false);
            App.Recents.SetDuration(location, duration);
        });
    }

    /// <summary>Position and duration text and the seek bar. Both times change shape together from an hour.</summary>
    private void UpdateClock(PlayerViewModel vm)
    {
        if (!_chromeShown)
        {
            return;
        }
        UpdatePipSeek(vm);
        if (Osd is null)
        {
            return;
        }
        SetDurationText(Timecode.FormatClock(vm.Duration, vm.Duration));
        if (UpdateLiveClock(vm))
        {
            return;
        }
        SeekBar.Duration = vm.Duration;
        double position = TransportState.DisplayPosition(vm.State);
        SeekBar.Position = position;
        if (!SeekBar.IsDragging)
        {
            SetPositionText(Timecode.FormatClock(position, vm.Duration)); // while dragging it shows the drag time
        }
    }

    // ---- Window & playback controls ----

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePause();

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnVideoDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsPictureInPicture)
        {
            LeavePictureInPicture();
        }
        else
        {
            ToggleFullScreen();
        }
    }

    private void ToggleFullScreen()
    {
        if (_host is { } host)
        {
            host.SetFullScreen(!host.IsFullScreen);
        }
    }

    private void OnFullScreenChanged(object? sender, EventArgs e) => Render();

    private void OnLoopAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_session is { } session && !ArePlayerKeysPaused)
        {
            args.Handled = true;
            session.ViewModel.ToggleLoop();
        }
    }

    private void OnAlwaysOnTopAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_host is { } host && !ArePlayerKeysPaused)
        {
            args.Handled = true;
            host.ToggleAlwaysOnTop();
        }
    }

    // Space, F and M stay text while the Open URL field has focus, and belong to the focused control in
    // settings: unhandled, they pass through.
    private void OnPlayPauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ArePlayerKeysPaused)
        {
            return;
        }
        args.Handled = true;
        TogglePause();
    }

    private void OnFullScreenAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ArePlayerKeysPaused)
        {
            return;
        }
        args.Handled = true;
        ToggleFullScreen();
    }

    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (EndTour() || CloseRail() || CloseSidePanel() || CloseLanStream())
        {
            args.Handled = true;
        }
        else if (IsOpenUrlShown)
        {
            args.Handled = true;
            CloseOpenUrl();
        }
        else if (_settingsShown)
        {
            args.Handled = true;
            SetSettingsShown(false);
        }
        else if (ClipDrawer?.Close() == true)
        {
            args.Handled = true;
            Focus(FocusState.Programmatic);
        }
        else if (_diagnosticsShown)
        {
            args.Handled = true;
            SetDiagnosticsShown(false);
        }
        else if (_host is { IsFullScreen: true } host)
        {
            args.Handled = true;
            host.SetFullScreen(false);
        }
    }

    private void OnAnyKeyDown(object sender, KeyRoutedEventArgs e)
    {
        NotifyActivity();
        if (!e.Handled && NudgeFromKey(e.Key))
        {
            e.Handled = true;
        }
    }

    /// <summary>Player keys stand down while the Open URL field, the phone card, settings or the tour has the keyboard.</summary>
    private bool ArePlayerKeysPaused => IsOpenUrlShown || _lanShown || _settingsShown || _tour.IsActive || IsTextInputFocused();

    // ---- Settings (6.1) ----

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SetSettingsShown(!_settingsShown);

    private void OnSettingsBackClick(object sender, RoutedEventArgs e) => SetSettingsShown(false);

    /// <summary>Settings covers the player; playback carries on underneath.</summary>
    private void SetSettingsShown(bool shown)
    {
        if (_settingsShown == shown)
        {
            return;
        }
        if (shown)
        {
            EndTour(); // the gear stays clickable during the tour
            CloseLanStream();
        }
        _settingsShown = shown;
        if (shown)
        {
            App.EnsureSettingsControlsLoaded();
            EnsureSettingsUi();
            if (SettingsHost is not null)
            {
                SettingsHost.Child ??= new SettingsView();
            }
            LeavePictureInPicture();
            _host?.SetFullScreen(false);
        }
        if (SettingsHost is not null)
        {
            if (_fader is null)
            {
                SettingsHost.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (shown)
            {
                _fader.Enter(SettingsHost, ChromeFader.FromBelow);
            }
            else
            {
                _fader.Exit(SettingsHost, ChromeFader.FromBelow); // fades off over the player, which is already back
            }
        }
        if (SettingsBackButton is not null)
        {
            SettingsBackButton.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
        SettingsButton.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
        _chrome.SetHold(ChromeHolds.Settings, shown);
        Render();
        if (shown)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_settingsShown && SettingsHost?.Child is SettingsView view)
                {
                    view.FocusInitialControl();
                }
            });
        }
        else
        {
            Focus(FocusState.Programmatic);
        }
    }

    // ---- Top-level state presentation ----

    /// <summary>Brings every view element in line with the startup, playback, drag and window state.</summary>
    private void Render()
    {
        PlayerViewModel? vm = _session?.ViewModel;
        bool pip = IsPictureInPicture;
        if (pip && PictureInPicture.EndsOn(vm?.Status ?? PlaybackStatus.Idle))
        {
            LeavePictureInPicture(); // raises PictureInPictureChanged, which renders again
            return;
        }
        // Between two files of a folder the overlay keeps its look rather than flashing the home screen; so does a
        // link switching quality while its new stream loads.
        bool hasVideo = (HasVideo || pip || _qualitySwitching) && !_settingsShown;
        _lastHasVideo = hasVideo;
        if (HasVideo && !_recentsReleasedForPlayback)
        {
            _recentsReleasedForPlayback = true;
            ReleaseRecentsForPlayback();
        }
        else if (!HasVideo && _recentsReleasedForPlayback && _afterFirstFrameStarted && !VisualAuditSession.IsActive)
        {
            _recentsReleasedForPlayback = false;
            EnsureRecentsSubscribedAndLoaded();
        }
        UpdateBackdropVeil(hasVideo);
        // The title bar sits on the picture, which is always dark; settings covers it with the backdrop again.
        TitleBar.RequestedTheme = hasVideo ? ElementTheme.Dark : ElementTheme.Default;
        ApplyTitleBarButtonBrushes();
        _host?.SetOverVideo(hasVideo);
        bool fullScreen = _host?.IsFullScreen == true;

        // Video, scrims and controls.
        if (hasVideo)
        {
            EnsureVideoSurface();
        }
        if (VideoSurface is not null)
        {
            VideoSurface.Opacity = hasVideo ? 1 : 0;
        }
        VideoHost.Background = (fullScreen || pip) && hasVideo
            ? ThemeTokens.Get<Brush>(VideoHost, "AetherSurfaceLetterboxBrush")
            : null;
        ElementTheme dropTheme = hasVideo && _dragging ? ElementTheme.Dark : ElementTheme.Default;
        HomeView.RequestedTheme = dropTheme;
        if (_dragging)
        {
            EnsureDropChrome();
        }
        if (DropOutline is not null)
        {
            DropOutline.RequestedTheme = dropTheme;
            DropOutline.Visibility = _dragging ? Visibility.Visible : Visibility.Collapsed;
        }
        HomeView.Visibility = !_settingsShown && (!hasVideo || _dragging) ? Visibility.Visible : Visibility.Collapsed;
        if (DropScrim is not null)
        {
            DropScrim.Visibility = hasVideo && _dragging ? Visibility.Visible : Visibility.Collapsed;
        }
        if (hasVideo && !pip)
        {
            EnsureOsd();
        }
        if (Osd is not null)
        {
            Osd.Visibility = hasVideo && !pip && !_contextMenuHidesOsd ? Visibility.Visible : Visibility.Collapsed;
        }
        if (hasVideo && !pip && App.IsClipsCreated && App.Clips.Items.Count > 0)
        {
            EnsureClipLayer();
        }
        if (ClipLayer is not null)
        {
            ClipLayer.Visibility = hasVideo && !pip && !_contextMenuHidesOsd ? Visibility.Visible : Visibility.Collapsed;
        }
        if (hasVideo && pip)
        {
            EnsurePipChrome();
        }
        if (PipChrome is not null)
        {
            PipChrome.Visibility = hasVideo && pip ? Visibility.Visible : Visibility.Collapsed;
        }
        // ADR-0013: no blur in picture in picture; there is no card to blur behind.
        bool backdropAllowed = hasVideo && !pip;
        if (VideoSurface is not null)
        {
            VideoSurface.SetBackdropActive(BackdropSlot.Bar, backdropAllowed && !_contextMenuHidesOsd);
            VideoSurface.SetBackdropActive(BackdropSlot.Sidebar, backdropAllowed && Rail is { Visibility: Visibility.Visible });
            VideoSurface.SetBackdropActive(BackdropSlot.SidePanel, backdropAllowed && _visibleSidePanel != SidePanel.None);
        }
        _backdropAllowed = backdropAllowed;
        PostBackdropRegion();
        TitleBar.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
        PlaceRail();
        PlaceSidePanel();
        RefreshSidePanel();
        if (hasVideo && !fullScreen)
        {
            EnsureTopScrim();
        }
        if (TopScrim is not null)
        {
            TopScrim.Visibility = hasVideo && !fullScreen ? Visibility.Visible : Visibility.Collapsed;
        }
        string? fileName = _streamTitle ?? (HasVideo || vm?.Status == PlaybackStatus.Loading ? Path.GetFileName(_currentPath) : null);
        TitleBadgeText.Text = fileName ?? string.Empty;
        TitleText.Visibility = pip ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = pip || _settingsShown ? Visibility.Collapsed : Visibility.Visible;
        if (pip)
        {
            EnsurePipBackButton();
        }
        if (PipBackButton is not null)
        {
            PipBackButton.Visibility = pip ? Visibility.Visible : Visibility.Collapsed;
        }
        CaptionMinimize.Visibility = CaptionMaximize.Visibility = pip ? Visibility.Collapsed : Visibility.Visible;
        // Settings names itself beside its back arrow (6.1) in place of the app name and badge.
        if (_staticStringsApplied || _settingsShown)
        {
            TitleAppName.Text = AppStrings.Get(_settingsShown ? "Settings_Title" : "App_Name");
        }
        TitleBadgeText.Visibility = fileName is not null && !_settingsShown ? Visibility.Visible : Visibility.Collapsed;
        TitleSeparator.Visibility = fileName is not null && !_settingsShown ? Visibility.Visible : Visibility.Collapsed;

        if (Osd is not null || PipPlayPauseButton is not null)
        {
            (string glyph, string label) = TransportState.PlayButton(vm?.Status ?? PlaybackStatus.Idle) switch
            {
                PlayButtonAction.Pause => (PauseGlyph, Tip("Transport_Pause", ShortcutAction.PlayPause)),
                PlayButtonAction.Replay => (ReplayGlyph, Tip("Transport_Replay", ShortcutAction.PlayPause)),
                _ => (PlayGlyph, Tip("Transport_Play", ShortcutAction.PlayPause)),
            };
            if (Osd is not null)
            {
                PlayPauseButton.Content = glyph;
                ToolTipService.SetToolTip(PlayPauseButton, label);
                AutomationProperties.SetName(PlayPauseButton, label);
                FullScreenButton.Content = fullScreen ? ExitFullScreenGlyph : FullScreenGlyph;
                ToolTipService.SetToolTip(FullScreenButton, fullScreen ? AppStrings.Get("Transport_ExitFullScreen") : Tip("Transport_FullScreen", ShortcutAction.FullScreen));
            }
            if (PipPlayPauseButton is not null)
            {
                PipPlayPauseButton.Content = glyph;
                ToolTipService.SetToolTip(PipPlayPauseButton, label);
                AutomationProperties.SetName(PipPlayPauseButton, label);
            }
        }

        UpdateTaskbar(fileName);
        UpdateChapterButtons();
        RenderHome(vm);
        RenderLanStream();

        _chrome.SetHold(ChromeHolds.NotPlaying, vm?.Status != PlaybackStatus.Playing);
        ApplyChrome();
    }
}
