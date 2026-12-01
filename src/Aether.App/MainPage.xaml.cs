using Aether.Core.Playback.Streams;
using Aether.Core.Playback.Thumbnails;
﻿using System.ComponentModel;
using Aether.Core.Interop;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Mpv;
using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether.Core.Playback.Input;
using Aether.Core.Playback.Recents;
using Aether.Core.Playback.Resume;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Tracks;
using Aether_App.Controls;
using Aether_App.Playback;
using Aether_App.Settings;
using Aether_App.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Aether_App;

/// <summary>
/// The player shell: video surface, home states (starting, ready, opening, drag-over, startup
/// failure), the title bar strip and the auto-hiding controls. Everything here runs on the UI thread;
/// the engine starts on the thread pool (<see cref="EngineStartup"/>) and nothing waits on mpv.
/// </summary>
public sealed partial class MainPage : Page
{
    private const string PlayGlyph = ""; // PlaySolid and PauseSolid: the handoff fills both
    private const string PauseGlyph = "";
    private const string ReplayGlyph = ""; // UpdateRestore: the counter-clockwise arrow of frame 3.4
    private const string FullScreenGlyph = "";
    private const string ExitFullScreenGlyph = "";
    private const string VolumeGlyph = "";
    private const string MuteGlyph = "";

    private enum StartupPhase
    {
        Starting,
        Ready,
        MissingBinary,
        Failed,
    }

    private readonly ChromeVisibility _chrome = new();
    private DispatcherQueueTimer? _chromeTimer;
    private ChromeFader? _fader;
    private ToastService? _toasts;
    private IShellWindow? _host;

    private PlayerSession? _session;
    private StartupPhase _startup = StartupPhase.Starting;
    private string? _startupError;
    private int _startupVersion; // bumped to abandon a startup still in flight
    private bool _isLoaded;

    private string? _currentPath;
    private string? _pendingOpen; // a file from the command line, opened once the engine and video output are up
    private PlaybackCarryOver? _carryOver; // what an engine restart puts back once the new engine is up
    private bool _fitWindowPending; // the next video size resizes the window (set per opened file)
    private bool _windowSyncQueued;
    private bool _dragging;
    private string? _dragPath;
    private string[] _dragFiles = [];
    private string[] _dragFolders = [];
    private bool _dragSupported;

    private bool _windowActive = true;
    private bool _pointerInside;
    private Point _lastPointer = new(double.NaN, double.NaN);
    private bool _updatingVolume;
    private double _lastAudibleVolume = TransportState.DefaultVolume;
    private readonly HoverFlyout _volumeHover = new();
    private DispatcherQueueTimer? _volumeHoverTimer;
    private bool _volumeOpeningPinned;

    // Links cannot play until streaming lands, so Play in the dialog reports that instead (4.D5).
    private readonly OpenUrlFlow _openUrl = new(TimeProvider.System, streamingAvailable: true);
    private IYtDlpStreamResolver? _streamResolver;
    private IYtDlpStreamResolver StreamResolver => _streamResolver ??= new YtDlpStreamResolver();
    private CancellationTokenSource? _streamResolutionCts;
    private StreamFailureState? _streamFailure;
    private string? _failedStreamLink;
    private string? _currentWebLink;
    private string? _streamTitle;

    private sealed record StreamFailureState(StreamFailureReason Reason, string Title, string Subtitle, string Link);
    private sealed record PendingOpenRequest(string Path, PlaybackCarryOver? Carry, OpenedLink? Link, bool FromQueue);
    private PendingOpenRequest? _pendingOpenRequest;
    private DispatcherQueueTimer? _openUrlTimer;
    private DispatcherQueueTimer? _copiedTimer;
    private int _recentsVersion; // bumped to drop a missing-file check that a newer one replaced
    private CancellationTokenSource? _recentsThumbCts;
    private bool _durationRecorded;
    private bool _settingsShown;
    private bool _diagnosticsShown;
    private string? _lastPositionText;
    private string? _lastDurationText;
    private bool _afterFirstFrameStarted;
    private bool _staticStringsApplied;
    private bool _engineStartRequested;
    private bool _videoSurfaceWired;
    private bool _osdWired;
    private bool _recentsPanelWired;
    private bool _settingsUiWired;
    private bool _pipBackWired;
    private bool _streamProgressWired;
    private bool _clipsSubscribed;
    private bool _recentsSubscribed;
    private bool _recentsReleasedForPlayback;
    private bool _shortcutsSubscribed;
    private bool _openUrlOverlayWired;
    private bool _toastLayerWired;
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

    /// <summary>As the window closes: the session's dropped frames and collector totals for the measurement script.</summary>
    internal void WritePerfTotals()
    {
        if (!PerfLog.IsEnabled)
        {
            return;
        }
        PlayerViewModel? model = _session?.ViewModel;
        MpvRenderLoop? loop = VideoSurface?.RenderLoop;
        double displayFps = model is { DisplayFps: > 0 } ? model.DisplayFps : App.DisplaySync?.CurrentHertz ?? 0;
        GpuFrameTimeSnapshot gpuStats = loop?.GetGpuFrameTimeSnapshot() ?? GpuFrameTimeSnapshot.Empty;
        GpuSpikeReport? spikeReport = loop?.GetGpuSpikeReport();
        RenderLoopDiagnosticsSnapshot? renderDiag = loop?.GetDiagnosticsSnapshot();
        string? hwdecCurrent = null;
        string? videoSync = null;
        double demuxerCacheMb = -1;
        if (_session is { Context: { IsDisposed: false } ctx })
        {
            try
            {
                hwdecCurrent = ctx.GetPropertyString("hwdec-current");
                videoSync = ctx.GetPropertyString("video-sync");
                if (double.TryParse(ctx.GetPropertyString("demuxer-cache-state/fw-bytes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double fwBytes)
                    && fwBytes >= 0)
                {
                    double totalBytes = fwBytes;
                    if (double.TryParse(ctx.GetPropertyString("demuxer-cache-state/total-bytes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double tot)
                        && tot >= fwBytes)
                    {
                        totalBytes = tot;
                    }
                    demuxerCacheMb = totalBytes / (1024.0 * 1024.0);
                }
            }
            catch (Exception)
            {
                // Ignore if mpv core is already shutting down.
            }
        }
        PerfLog.WriteSessionTotals(
            model?.DroppedFrames ?? 0,
            model?.DecoderDroppedFrames ?? 0,
            loop?.FramesPresented ?? 0,
            displayFps,
            gpuStats,
            loop?.AverageBlurPassMilliseconds ?? -1,
            loop?.BlurPassFrames ?? 0,
            spikeReport,
            renderDiag,
            hwdecCurrent,
            videoSync,
            demuxerCacheMb);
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

    private void EnsureRecentsPanel()
    {
        if (RecentsPanel is not null && _recentsPanelWired)
        {
            return;
        }
        FindName(nameof(RecentsPanel));
        if (RecentsPanel is null || _recentsPanelWired)
        {
            return;
        }
        _recentsPanelWired = true;
        RecentsHeader.Text = AppStrings.Get("EmptyState_Recent");
        ClearRecentsButton.Content = AppStrings.Get("EmptyState_ClearList");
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

    private void EnsureDropChrome()
    {
        if (DropScrim is null)
        {
            FindName(nameof(DropScrim));
        }
        if (DropOutline is null)
        {
            FindName(nameof(DropOutline));
        }
    }

    private void EnsureStreamProgress()
    {
        if (StreamProgress is null)
        {
            App.EnsureXamlControlsLoaded();
            FindName(nameof(StreamProgress));
        }
        if (StreamCancelButton is null)
        {
            FindName(nameof(StreamCancelButton));
        }
        if (StreamCancelButton is not null && !_streamProgressWired)
        {
            _streamProgressWired = true;
            StreamCancelButton.Content = AppStrings.Get("Stream_Cancel");
        }
    }

    private (Toast Card, FrameworkElement Layer) EnsureToastLayer()
    {
        if (ToastLayer is null)
        {
            App.EnsurePlayerStylesLoaded();
            FindName(nameof(ToastLayer));
        }
        if (ToastLayer is not null && !_toastLayerWired)
        {
            _toastLayerWired = true;
            // The Skip button steps over a toast it would touch, so it follows the toast coming and going.
            ToastLayer.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateToastPlacement());
            ToastLayer.SizeChanged += (_, _) => UpdateToastPlacement();
            UpdateToastPlacement();
        }
        return (ToastCard, ToastLayer!);
    }

    private void EnsureEngineFailureUi()
    {
        if (DetailsPanel is null)
        {
            App.EnsurePlayerStylesLoaded();
            FindName(nameof(DetailsPanel));
            if (DetailsPanel is not null)
            {
                SearchedKey.Text = AppStrings.Get("EmptyState_DetailsSearched");
                ErrorKey.Text = AppStrings.Get("EmptyState_DetailsError");
            }
        }
        if (FailureActions is null)
        {
            FindName(nameof(FailureActions));
            if (FailureActions is not null)
            {
                RetryLabel.Text = AppStrings.Get("Shell_EngineFailedRetry");
                CopyDetailsLabel.Text = AppStrings.Get("Shell_EngineFailedCopyDetails");
            }
        }
    }

    private void EnsureStreamFailureActions()
    {
        if (StreamFailureActions is not null)
        {
            return;
        }
        FindName(nameof(StreamFailureActions));
        if (StreamFailureActions is not null)
        {
            StreamRetryLabel.Text = AppStrings.Get("Stream_Retry");
            StreamInstallLabel.Text = AppStrings.Get("Stream_InstallYtDlp");
            StreamEditLinkLabel.Text = AppStrings.Get("Stream_EditLink");
            StreamOpenInBrowserLabel.Text = AppStrings.Get("Stream_OpenInBrowser");
            StreamFailureCancelLabel.Text = AppStrings.Get("Stream_Cancel");
        }
    }

    private void EnsureOpenUrlOverlay()
    {
        if (OpenUrlOverlay is not null)
        {
            return;
        }
        App.EnsurePlayerStylesLoaded();
        FindName(nameof(OpenUrlOverlay));
        if (OpenUrlOverlay is not null && !_openUrlOverlayWired)
        {
            _openUrlOverlayWired = true;
            OpenUrlTitle.Text = AppStrings.Get("OpenUrl_Title");
            OpenUrlFieldLabel.Text = AppStrings.Get("OpenUrl_Placeholder");
            AutomationProperties.SetName(OpenUrlBox, OpenUrlFieldLabel.Text);
            OpenUrlPlayLabel.Text = AppStrings.Get("OpenUrl_Play");
            OpenUrlCancelButton.Content = AppStrings.Get("OpenUrl_Cancel");
        }
    }

    private DiagnosticsPanel? EnsureDiagnostics()
    {
        if (Diagnostics is null)
        {
            App.EnsurePlayerStylesLoaded();
            FindName(nameof(Diagnostics));
        }
        return Diagnostics;
    }

    private void UpdateDiagnostics(in PlayerState state)
    {
        if (Diagnostics is not { } panel)
        {
            return;
        }
        double gpuMs = VideoSurface?.RenderLoop?.GpuFrameTimeMilliseconds ?? -1;
        double fallbackHz = state.DisplayFps > 0 ? 0 : App.DisplaySync?.CurrentHertz ?? 0;
        panel.Update(state, gpuMs, fallbackHz);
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

    public PlayerSession? Session => _session;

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

    // ---- Lifecycle and engine startup (4.6) ----

    private bool IsEngineAvailable => _session is not null || _startup == StartupPhase.Ready;

    private ChromeFader EnsureFader()
    {
        if (_fader is null)
        {
            var resources = Application.Current.Resources;
            _fader = new ChromeFader(
                ElementCompositionPreview.GetElementVisual(this).Compositor,
                TimeSpan.FromMilliseconds((double)resources["AetherMotionChromeShowMilliseconds"]),
                TimeSpan.FromMilliseconds((double)resources["AetherMotionChromeHideMilliseconds"]));
        }
        return _fader;
    }

    private ToastService EnsureToasts()
    {
        if (_toasts is null)
        {
            _toasts = new ToastService(EnsureToastLayer, EnsureFader(), DispatcherQueue, () => Focus(FocusState.Programmatic));
            _toasts.VisibilityChanged += (visible, durationMs) =>
            {
                if (visible)
                {
                    PostBackdropRegion();
                }
                else
                {
                    FadeOutSurface(BackdropSlot.Toast, durationMs);
                }
            };
            _toasts.Collapsed += () =>
            {
                if (_toasts?.IsShown != true)
                {
                    HideSurface(BackdropSlot.Toast);
                }
            };
        }
        return _toasts;
    }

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

    private void EnsureRecentsSubscribedAndLoaded()
    {
        if (!_recentsSubscribed)
        {
            _recentsSubscribed = true;
            App.Recents.Changed += OnRecentsChanged;
            App.Resume.Changed += OnResumeChanged;
        }
        App.EnsureRecentsLoaded();
        if (App.Recents.Items.Count > 0)
        {
            RefreshRecents();
        }
    }

    private void ReleaseRecentsForPlayback()
    {
        _recentsVersion++;
        _recentsThumbCts?.Cancel();
        _recentsThumbCts?.Dispose();
        _recentsThumbCts = null;
        if (RecentsPanel is not null)
        {
            RecentsList.Children.Clear();
            RecentsList.ColumnDefinitions.Clear();
        }
    }

    private void StartEngineIfNeeded()
    {
        if (_session is null && !_engineStartRequested)
        {
            _engineStartRequested = true;
            StartEngine();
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

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        CleanupBackdrop();
        _startupVersion++; // a startup still running disposes its engine when it returns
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

    /// <summary>What a resolved link brings to <see cref="Open"/> beyond the stream address.</summary>
    /// <param name="Qualities">The sizes the quality picker lists; <paramref name="Quality"/> is the one playing.</param>
    private sealed record OpenedLink(
        string WebLink, string Title, IReadOnlyDictionary<string, string>? HttpHeaders, string? AudioUrl, IReadOnlyList<StreamChapter>? Chapters,
        IReadOnlyList<StreamSubtitle>? Subtitles, IReadOnlyList<QualityOption> Qualities, QualityOption Quality, bool IsLive = false,
        IReadOnlyList<StreamStoryboard>? Storyboards = null);

    /// <summary>Where playback was when the engine restarted. <see cref="Position"/> is null while the file was still loading.</summary>
    private sealed record PlaybackCarryOver(
        string? Path, double? Position, bool Paused, double Volume, double Speed, bool Looping, TrackChoices? Tracks, string? OriginalWebLink = null);

    /// <param name="settings">The settings to start with, or null to wait for the saved ones (first start).</param>
    private async void StartEngine(AetherSettings? settings = null)
    {
        _engineStartRequested = true;
        int version = ++_startupVersion;
        _startup = StartupPhase.Starting;
        _startupError = null;
        _lastDecoder = null;
        _lookApplied = false; // a new core starts with its own decoder and no filters
        Render();

        EngineStartupResult<MpvContext> result =
            await EngineStartup.RunAsync(NativeLibraries.IsMpvAvailable, () => PlayerSession.CreateEngine(settings));

        if (version != _startupVersion || !_isLoaded)
        {
            result.Engine?.Dispose(); // abandoned: unloaded or retried meanwhile
            return;
        }

        switch (result.Status)
        {
            case EngineStartupStatus.Ready:
                try
                {
                    _session = PlayerSession.Create(result.Engine!, VideoSurface, this, DispatcherQueue);
                }
                catch (Exception exception)
                {
                    _startup = StartupPhase.Failed;
                    _startupError = exception.Message;
                    break;
                }
                _session.ViewModel.PropertyChanged += OnViewModelChanged;
                _session.FileEnded += OnFileEnded;
                _startup = StartupPhase.Ready;
                if (settings is not null)
                {
                    App.Settings.MarkStarted(settings);
                }
                _session.ViewModel.IsLooping = _carryOver?.Looping ?? App.Settings.Current.LoopByDefault;
                if (_carryOver is { } carry)
                {
                    PlayerSession session = _session;
                    TrySend(() =>
                    {
                        session.SetVolume(carry.Volume);
                        session.SetSpeed(carry.Speed);
                    });
                    if (carry.Path is null)
                    {
                        _carryOver = null;
                    }
                }
                SyncVolume();
                OpenPending();
                QueueLaunchTour();
                break;
            case EngineStartupStatus.MissingBinary:
                _startup = StartupPhase.MissingBinary;
                break;
            default:
                _startup = StartupPhase.Failed;
                _startupError = result.Error;
                break;
        }
        Render();
    }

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
            if (carry?.OriginalWebLink is { } originalLink && WebLink.IsValid(originalLink))
            {
                StartResolvingStream(originalLink, carry);
            }
            else
            {
                Open(pending, carry);
            }
        }
    }

    /// <summary>
    /// Replaces the engine with one built from the current settings (Restart engine in Settings), so restart-only
    /// settings apply without relaunching. The open file comes back where it was, with its pause, volume, speed and
    /// loop, and the tracks and delays picked in the tracks flyout.
    /// </summary>
    public void RestartEngine()
    {
        if (_session is null && _startup == StartupPhase.Ready)
        {
            // Engine hasn't been initialized yet; next playback start will read the updated settings directly.
            App.Settings.MarkStarted(App.Settings.Current);
            return;
        }
        if (_session is { } session)
        {
            PlayerViewModel vm = session.ViewModel;
            string? path = _pendingOpen ?? _currentPath;
            bool playing = HasVideo && _pendingOpen is null;
            string? webLink = _currentWebLink;
            _carryOver = new PlaybackCarryOver(
                path, playing ? vm.Position : null, playing && vm.IsPaused, vm.Volume, vm.Speed, vm.IsLooping, _trackChoices, webLink);
            _pendingOpen = path;
            SaveResumePosition(background: true);
            session.ViewModel.PropertyChanged -= OnViewModelChanged;
            session.FileEnded -= OnFileEnded;
            session.Dispose();
            _session = null;
        }
        StartEngine(App.Settings.Current);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            StartEngine();
        }
    }

    /// <summary>Copies the failure as shown: title, subtitle and the details rows that are visible.</summary>
    private void OnCopyDetailsClick(object sender, RoutedEventArgs e)
    {
        if (DetailsPanel is null)
        {
            return;
        }
        string text = FailureDetails.Format(
            HomeTitle.Text,
            HomeSubtitle.Text,
            new (string, string?)[]
            {
                (SearchedKey.Text, SearchedValue.Visibility == Visibility.Visible ? SearchedValue.Text : null),
                (ErrorKey.Text, ErrorValue.Text),
            });
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
            if (CopyDetailsLabel is not null)
            {
                CopyDetailsLabel.Text = AppStrings.Get("Shell_EngineFailedCopied");
            }
            if (_copiedTimer is null)
            {
                _copiedTimer = DispatcherQueue.CreateTimer();
                _copiedTimer.Interval = TimeSpan.FromSeconds(2);
                _copiedTimer.IsRepeating = false;
                _copiedTimer.Tick += OnCopiedTimerTick;
            }
            _copiedTimer.Start(); // Start on a running timer restarts the 2 seconds
        }
        catch (Exception)
        {
            // Another app holds the clipboard open; the details stay selectable in the tile.
        }
    }

    private void OnCopiedTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (CopyDetailsLabel is not null)
        {
            CopyDetailsLabel.Text = AppStrings.Get("Shell_EngineFailedCopyDetails");
        }
    }

    // The loader also tries mpv-2.dll, but the failure names the file the installer ships.
    private static string LibraryPath =>
        Path.Combine(NativeLibraries.SearchDirectory ?? AppContext.BaseDirectory, "libmpv-2.dll");

    // ---- Playback ----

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
        App.EnsureResumeLoadedSync();
        App.EnsureClipsLoaded();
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
            session.Open(path, startAt, fileOptions);
        });
        if (link is null)
        {
            string name = Path.GetFileName(path);
            _ = Task.Run(() => App.Recents.Add(path, name, DateTimeOffset.Now));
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
            _ = Task.Run(() => App.Resume.Save(path, position, duration, now));
        }
        else
        {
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

    private string? _lastDecoder;

    private void OnToastRequested(ToastRequest request) => EnsureToasts().Show(request);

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

    /// <summary>The recents row shows the length once the file has loaded; once per opened file.</summary>
    private void RecordDuration(PlayerViewModel vm)
    {
        if (_durationRecorded || !HasVideo || vm.Duration <= 0 || _currentPath is not { } path)
        {
            return;
        }
        _durationRecorded = true;
        double duration = vm.Duration;
        _ = Task.Run(() => App.Recents.SetDuration(path, duration));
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

    private void SyncVolume()
    {
        double volume = _session?.ViewModel.Volume ?? TransportState.DefaultVolume;
        if (VolumeSlider is not null)
        {
            _updatingVolume = true;
            VolumeSlider.Value = Math.Clamp(volume, 0, 100);
            _updatingVolume = false;
        }
        ShowVolume(volume);
    }

    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingVolume || _session is not { } session)
        {
            return;
        }
        ShowVolume(e.NewValue);
        TrySend(() => session.SetVolume(e.NewValue));
    }

    private void ShowVolume(double volume)
    {
        if (volume > 0)
        {
            _lastAudibleVolume = volume;
        }
        if (VolumeButton is null)
        {
            return;
        }
        bool muted = TransportState.IsMuted(volume);
        VolumeButton.Content = muted ? MuteGlyph : VolumeGlyph;
        // No tooltip: the hover flyout is the label, and a tooltip would open across its slider.
        string name = AppStrings.Get(muted ? "Transport_Unmute" : "Transport_Mute");
        int shortcut = name.LastIndexOf(" (", StringComparison.Ordinal);
        AutomationProperties.SetName(VolumeButton, shortcut > 0 ? name[..shortcut] : name);
    }

    private void OnMuteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_session is not null && !ArePlayerKeysPaused)
        {
            args.Handled = true;
            ToggleMute();
        }
    }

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

    private void OnDiagnosticsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ArePlayerKeysPaused)
        {
            return;
        }

        args.Handled = true;
        ToggleDiagnostics();
    }

    private void ToggleDiagnostics() => SetDiagnosticsShown(!_diagnosticsShown);

    /// <summary>The panel drops in from the top edge it sits on and rises back out.</summary>
    private void SetDiagnosticsShown(bool show)
    {
        _diagnosticsShown = show;
        if (!show && Diagnostics is null)
        {
            return;
        }
        if (show)
        {
            LeavePictureInPicture();
        }
        DiagnosticsPanel? panel = show ? EnsureDiagnostics() : Diagnostics;
        if (panel is null)
        {
            return;
        }
        if (show && _session is { } session)
        {
            UpdateDiagnostics(session.ViewModel.State);
        }
        if (_fader is null)
        {
            panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (show)
        {
            _fader.Enter(panel, ChromeFader.FromAbove);
        }
        else
        {
            _fader.Exit(panel, ChromeFader.FromAbove);
        }
        if (!show)
        {
            Focus(FocusState.Programmatic);
        }
    }

    private void OnVolumeClick(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (_session is not { } session)
        {
            return;
        }
        double volume = TransportState.ToggleMute(session.ViewModel.Volume, _lastAudibleVolume);
        TrySend(() => session.SetVolume(volume));
    }

    // ---- Volume flyout: hover opens it, right-click or Shift+F10 pins it ----

    private void OnVolumeButtonPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.PointerOverAnchor(true);
        ArmVolumeHover();
    }

    private void OnVolumeButtonPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.PointerOverAnchor(false);
        ArmVolumeHover();
    }

    private void OnVolumeFlyoutPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.PointerOverFlyout(true);
        ArmVolumeHover();
    }

    private void OnVolumeFlyoutPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.PointerOverFlyout(false);
        ArmVolumeHover();
    }

    private void OnVolumeFlyoutPressed(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.Pressed(true);
        ArmVolumeHover();
    }

    private void OnVolumeFlyoutReleased(object sender, PointerRoutedEventArgs e)
    {
        _volumeHover.Pressed(false);
        ArmVolumeHover();
    }

    private void OnVolumeContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        if (_volumeHover.IsOpen)
        {
            _volumeHover.Opened(pinned: true);
            ArmVolumeHover();
            VolumeSlider.Focus(FocusState.Keyboard);
        }
        else
        {
            ShowVolumeFlyout(pinned: true);
        }
    }

    private void ArmVolumeHover()
    {
        if (_volumeHover.DueIn is { } due)
        {
            if (_volumeHoverTimer is null)
            {
                _volumeHoverTimer = DispatcherQueue.CreateTimer();
                _volumeHoverTimer.IsRepeating = false;
                _volumeHoverTimer.Tick += OnVolumeHoverTimerTick;
            }
            _volumeHoverTimer.Interval = due;
            _volumeHoverTimer.Start();
        }
        else
        {
            _volumeHoverTimer?.Stop();
        }
    }

    private void OnVolumeHoverTimerTick(DispatcherQueueTimer sender, object args)
    {
        switch (_volumeHover.Decide())
        {
            case HoverFlyoutAction.Open:
                ShowVolumeFlyout(pinned: false);
                break;
            case HoverFlyoutAction.Close:
                VolumeFlyout.Hide();
                break;
        }
    }

    private void ShowVolumeFlyout(bool pinned)
    {
        _volumeOpeningPinned = pinned;
        // Transient: a hover-opened flyout must not take focus from the page's playback keys.
        ShowBarFlyout(
            VolumeFlyout,
            VolumeButton,
            FlyoutPlacementMode.Top,
            pinned ? FlyoutShowMode.Standard : FlyoutShowMode.Transient,
            closeClipDrawer: false);
    }

    private void OnVolumeFlyoutOpened(object? sender, object e)
    {
        _volumeHover.Opened(_volumeOpeningPinned);
        ArmVolumeHover();
        if (_volumeOpeningPinned)
        {
            VolumeSlider.Focus(FocusState.Keyboard);
        }
        _chrome.SetHold(ChromeHolds.Flyout, true);
        SetPopupSurface(VolumeFlyout, VolumeFlyoutContent);
        ApplyChrome();
    }

    private void OnVolumeFlyoutClosed(object? sender, object e)
    {
        _volumeHover.Closed();
        ArmVolumeHover();
        _chrome.SetHold(ChromeHolds.Flyout, false);
        SetPopupSurface(VolumeFlyout, null);
        ApplyChrome();
        Focus(FocusState.Programmatic); // keep Space and the frame-step keys on the page
    }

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

    // ---- Keys ----

    private async void OnOpenAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!IsOpenUrlShown)
        {
            await PickAndOpenAsync();
        }
    }

    private async void OnOpenFileClick(object sender, RoutedEventArgs e) => await PickAndOpenAsync();

    /// <summary>The one file picker, shared by Ctrl+O and both Open buttons.</summary>
    private async Task PickAndOpenAsync()
    {
        if (!IsEngineAvailable || _host is not Window window)
        {
            return;
        }

        // Pre-warm libmpv and the deferred render surface while the Windows file picker is open so playback begins immediately.
        StartEngineIfNeeded();
        EnsureVideoSurface();
        EnsureOsd();

        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        foreach (string extension in MediaFormats.Extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));

        _chrome.SetHold(ChromeHolds.Interaction, true);
        ApplyChrome();
        StorageFile? file;
        try
        {
            file = await picker.PickSingleFileAsync();
        }
        finally
        {
            _chrome.SetHold(ChromeHolds.Interaction, false);
            ApplyChrome();
        }
        if (file is not null && MediaFormats.IsSupported(file.Path))
        {
            Open(file.Path);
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

    // ---- Open URL (2.5, 2.6, 2.12) ----

    private bool IsOpenUrlShown => _openUrl.Stage == OpenUrlStage.Editing;

    private void OnOpenUrlAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ShowOpenUrl();
    }

    private void OnOpenUrlClick(object sender, RoutedEventArgs e) => ShowOpenUrl();

    /// <summary>Opens the dialog prefilled from the clipboard (a link only) with the text selected.</summary>
    private async void ShowOpenUrl(string? prefill = null)
    {
        if (!IsEngineAvailable || _openUrl.Stage != OpenUrlStage.Closed)
        {
            return;
        }
        StartEngineIfNeeded();
        string? clipboard = prefill;
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Text))
            {
                clipboard = await content.GetTextAsync();
            }
        }
        catch (Exception)
        {
            // Another app holds the clipboard; open with an empty field.
        }
        if (!_isLoaded || _openUrl.Stage != OpenUrlStage.Closed)
        {
            return;
        }

        EndTour();
        CloseLanStream();
        LeavePictureInPicture();
        _openUrl.Open(clipboard);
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
            // The scrim only fades; the dialog rises with it.
            _fader.Enter(OpenUrlOverlay, null);
            _fader.Slide(OpenUrlCard, true, ChromeFader.FromBelow);
        }
        _chrome.SetHold(ChromeHolds.Dialog, true);
        ApplyChrome();
        RenderOpenUrl();
        OpenUrlBox.Focus(FocusState.Programmatic);
        OpenUrlBox.SelectAll();
    }

    private void OnOpenUrlTextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsOpenUrlShown)
        {
            _openUrl.SetText(OpenUrlBox.Text);
            RenderOpenUrl();
        }
    }

    private void OnOpenUrlBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            SubmitOpenUrl();
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            CloseOpenUrl();
        }
    }

    private void OnOpenUrlPlayClick(object sender, RoutedEventArgs e) => SubmitOpenUrl();

    private void OnOpenUrlCancelClick(object sender, RoutedEventArgs e) => CloseOpenUrl();

    private void SubmitOpenUrl()
    {
        if (_openUrl.Submit() == OpenUrlSubmitResult.Started)
        {
            string? link = _openUrl.Link;
            HideOpenUrlDialog();
            if (link is not null)
            {
                StartResolvingStream(link);
            }
        }
        else
        {
            RenderOpenUrl();
        }
    }

    private void CloseOpenUrl()
    {
        if (!IsOpenUrlShown)
        {
            return;
        }
        _openUrl.Close();
        HideOpenUrlDialog();
    }

    private void HideOpenUrlDialog()
    {
        if (OpenUrlOverlay is not null)
        {
            if (_fader is null)
            {
                OpenUrlOverlay.Visibility = Visibility.Collapsed;
                HideSurface(BackdropSlot.Card);
            }
            else
            {
                FadeOutSurface(BackdropSlot.Card, _fader.RevealDurationMilliseconds(false));
                _fader.Exit(OpenUrlOverlay, null, () =>
                {
                    if (!_lanShown && !IsOpenUrlShown)
                    {
                        HideSurface(BackdropSlot.Card);
                    }
                });
                _fader.Slide(OpenUrlCard, false, ChromeFader.FromBelow);
            }
        }
        _chrome.SetHold(ChromeHolds.Dialog, false);
        ApplyChrome();
        Focus(FocusState.Programmatic); // playback keys back on the page
    }

    private void OnStreamCancelClick(object sender, RoutedEventArgs e)
    {
        _streamResolutionCts?.Cancel();
        _streamResolutionCts = null;
        _openUrl.Close();
        _streamFailure = null;
        ArmOpenUrlTimer();
        Render();
    }

    private async void StartResolvingStream(string link, PlaybackCarryOver? carry = null)
    {
        if (!IsEngineAvailable && _startup != StartupPhase.Starting)
        {
            return;
        }

        EndTour();
        CancelQualitySwitch();
        _streamResolutionCts?.Cancel();
        var cts = new CancellationTokenSource();
        _streamResolutionCts = cts;

        _streamFailure = null;
        _failedStreamLink = null;

        _openUrl.Open(link);
        _openUrl.Submit();
        ArmOpenUrlTimer();
        Render();

        // Pre-warm libmpv and the deferred render surface while yt-dlp resolves the stream URL.
        StartEngineIfNeeded();
        EnsureVideoSurface();
        EnsureOsd();

        // A remembered size is asked for from the start; yt-dlp lists every size whatever was asked for.
        string savedQuality = App.Settings.Current.StreamQualityChoice;
        StreamResolutionOptions options = StreamOptions(RememberedQualitySelector(), QualityOptions.ForKey(savedQuality));

        try
        {
            ResolvedStream resolved = await StreamResolver.ResolveAsync(link, options, cts.Token);
            if (cts.IsCancellationRequested || !_isLoaded)
            {
                return;
            }

            _openUrl.Close();
            ArmOpenUrlTimer();

            string displayName = string.IsNullOrWhiteSpace(resolved.Title) ? WebLink.Host(link) ?? link : resolved.Title;
            IReadOnlyList<QualityOption> qualities = QualityOptions.From(resolved.Formats);
            Open(resolved.StreamUrl, carry, new OpenedLink(
                link, displayName, resolved.HttpHeaders, resolved.AudioUrl, resolved.Chapters, resolved.Subtitles,
                qualities, QualityOptions.Resolve(savedQuality, qualities), resolved.IsLive, resolved.Storyboards));

            _ = Task.Run(async () =>
            {
                App.Recents.Add(link, displayName, DateTimeOffset.Now);
                if (resolved.DurationSeconds is { } dur && dur > 0)
                {
                    App.Recents.SetDuration(link, dur);
                }
                if (resolved.ThumbnailUrl is { Length: > 0 } thumbUrl)
                {
                    await RecentThumbnailCache.SaveFromUrlAsync(link, thumbUrl, App.Recents.Items.Select(i => i.Location)).ConfigureAwait(false);
                }
            });

            Render();
        }
        catch (OperationCanceledException)
        {
            if (!cts.IsCancellationRequested)
            {
                HandleStreamFailure(link, StreamFailureReason.Offline, "Stream resolution timed out.");
            }
        }
        catch (StreamResolutionException ex)
        {
            HandleStreamFailure(link, ex.Reason, ex.Message);
        }
        catch (Exception ex)
        {
            HandleStreamFailure(link, StreamFailureReason.Unknown, ex.Message);
        }
        finally
        {
            if (_streamResolutionCts == cts)
            {
                _streamResolutionCts = null;
            }
        }
    }

    private void HandleStreamFailure(string link, StreamFailureReason reason, string detail)
    {
        if (!_isLoaded)
        {
            return;
        }
        _openUrl.Close();
        ArmOpenUrlTimer();

        (string title, string subtitle) = reason switch
        {
            StreamFailureReason.PrivateVideo => (
                AppStrings.Get("Stream_UnavailableTitle"),
                AppStrings.Get("Stream_UnavailablePrivate")),

            StreamFailureReason.Offline => (
                AppStrings.Get("Stream_OfflineTitle"),
                AppStrings.Get("Stream_OfflineMessage")),

            StreamFailureReason.SignInRequired => (
                AppStrings.Get("Stream_SignInRequiredTitle"),
                AppStrings.Get("Stream_SignInRequiredMessage")),

            StreamFailureReason.RegionBlocked => (
                AppStrings.Get("Stream_RegionBlockedTitle"),
                AppStrings.Get("Stream_RegionBlockedMessage")),

            StreamFailureReason.LiveNotStarted => (
                AppStrings.Get("Stream_LiveNotStartedTitle"),
                AppStrings.Get("Stream_LiveNotStartedMessage")),

            StreamFailureReason.SiteNotSupported => (
                AppStrings.Get("Stream_SiteNotSupportedTitle"),
                AppStrings.Get("Stream_SiteNotSupportedMessage")),

            StreamFailureReason.YtDlpMissing => (
                AppStrings.Get("Stream_UnavailableTitle"),
                AppStrings.Get("Settings_Streaming_YtDlpMissing")),

            _ => (
                AppStrings.Get("Stream_UnavailableTitle"),
                string.IsNullOrWhiteSpace(detail) ? AppStrings.Get("Stream_UnavailableTitle") : detail),
        };

        _streamFailure = new StreamFailureState(reason, title, subtitle, link);
        _failedStreamLink = link;
        Render();
    }

    /// <summary>Downloads yt-dlp from the failure screen and, once it is in place, plays the link that was waiting.</summary>
    private async void OnStreamInstallClick(object sender, RoutedEventArgs e)
    {
        if (_failedStreamLink is not { } link)
        {
            return;
        }
        EnsureStreamFailureActions();
        if (StreamInstallButton is not null && StreamInstallLabel is not null)
        {
            StreamInstallButton.IsEnabled = false;
            StreamInstallLabel.Text = AppStrings.Format("YtDlp_InstallProgress", 0);
        }
        var progress = new Progress<double>(fraction =>
        {
            if (StreamInstallLabel is not null)
            {
                StreamInstallLabel.Text = AppStrings.Format("YtDlp_InstallProgress", (int)(fraction * 100));
            }
        });
        (YtDlpInstallOutcome outcome, string? version) = await YtDlpManager.InstallLatestAsync(onlyIfNewer: false, progress);
        if (StreamInstallButton is not null)
        {
            StreamInstallButton.IsEnabled = true;
        }
        if (!_isLoaded || _failedStreamLink != link)
        {
            return;
        }
        if (outcome == YtDlpInstallOutcome.Installed)
        {
            AppToasts.Show("ytdlp-update", AppStrings.Format("Toast_YtDlpInstalled", version ?? ""), ToastTone.Success);
            StartResolvingStream(link);
            return;
        }
        // The screen stays up with the reason and the same button, now reading Retry.
        if (StreamInstallLabel is not null)
        {
            StreamInstallLabel.Text = AppStrings.Get("Stream_Retry");
        }
        if (_streamFailure is { } failure)
        {
            _streamFailure = failure with { Subtitle = AppStrings.Get(YtDlpManager.FailureKey(outcome)) };
        }
        Render();
    }

    private void OnStreamRetryClick(object sender, RoutedEventArgs e)
    {
        if (_failedStreamLink is { } link)
        {
            StreamResolver.Invalidate(link);
            _streamFailure = null;
            StartResolvingStream(link);
        }
    }

    private void OnStreamEditLinkClick(object sender, RoutedEventArgs e)
    {
        string? linkToEdit = _failedStreamLink;
        _streamFailure = null;
        _failedStreamLink = null;
        _openUrl.Close();
        ShowOpenUrl(linkToEdit);
    }

    private async void OnStreamOpenInBrowserClick(object sender, RoutedEventArgs e)
    {
        if (_failedStreamLink is { } link && Uri.TryCreate(link, UriKind.Absolute, out Uri? uri))
        {
            await Windows.System.Launcher.LaunchUriAsync(uri);
        }
    }

    private void OnStreamFailureCancelClick(object sender, RoutedEventArgs e)
    {
        _streamFailure = null;
        _failedStreamLink = null;
        _openUrl.Close();
        Render();
    }

    private void ArmOpenUrlTimer()
    {
        if (_openUrl.DueIn is { } due)
        {
            if (_openUrlTimer is null)
            {
                _openUrlTimer = DispatcherQueue.CreateTimer();
                _openUrlTimer.IsRepeating = false;
                _openUrlTimer.Tick += OnOpenUrlTimerTick;
            }
            _openUrlTimer.Interval = due > TimeSpan.Zero ? due : TimeSpan.FromMilliseconds(1);
            _openUrlTimer.Start();
        }
        else
        {
            _openUrlTimer?.Stop();
        }
    }

    private void OnOpenUrlTimerTick(DispatcherQueueTimer sender, object args)
    {
        _openUrl.Tick();
        ArmOpenUrlTimer();
        Render();
    }

    /// <summary>Play follows the link check; the line under the field is the hint or the reason Play did nothing.</summary>
    private void RenderOpenUrl()
    {
        if (OpenUrlOverlay is null)
        {
            return;
        }
        OpenUrlPlayButton.IsEnabled = _openUrl.CanSubmit;
        // OpenUrl_Hint (Ctrl+V plays a copied link) replaces the not-available text once links play.
        (string note, Tone? dot) = _openUrl.Note switch
        {
            OpenUrlNote.Invalid => (AppStrings.Get("OpenUrl_InvalidLink"), Tone.Warning),
            OpenUrlNote.Unavailable => (AppStrings.Get("OpenUrl_NotAvailable"), Tone.Neutral),
            _ => (AppStrings.Get("OpenUrl_Hint"), (Tone?)null),
        };
        OpenUrlNoteText.Text = note;
        OpenUrlNoteDot.Visibility = dot is null ? Visibility.Collapsed : Visibility.Visible;
        if (dot is { } tone)
        {
            OpenUrlNoteDot.Fill = ToneBrush(OpenUrlNoteDot, tone);
        }
    }

    // ---- Recents (2.10, 2.18, 22.4) ----

    private void OnRecentsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RefreshRecents);

    private void OnResumeChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isLoaded && !HasVideo && App.Recents.Items.Count > 0)
        {
            RefreshRecents();
        }
    });

    /// <summary>Rebuilds the 3-card recents grid; missing-file and thumbnail lookups run off the UI thread.</summary>
    private async void RefreshRecents()
    {
        int version = ++_recentsVersion;
        _recentsThumbCts?.Cancel();
        _recentsThumbCts?.Dispose();
        var thumbCts = new CancellationTokenSource();
        _recentsThumbCts = thumbCts;

        IReadOnlyList<RecentItem> items = App.Recents.Items;
        if (items.Count == 0)
        {
            if (RecentsPanel is not null)
            {
                RecentsList.Children.Clear();
                RecentsList.ColumnDefinitions.Clear();
            }
            Render();
            UpdateHomeCompactLayout();
            return;
        }

        bool[] missing = await Task.Run(() => items.Select(item => RecentDisplay.IsMissing(item, File.Exists)).ToArray());
        if (version != _recentsVersion || !_isLoaded)
        {
            return;
        }
        EnsureRecentsPanel();
        if (RecentsPanel is null)
        {
            return;
        }
        RecentsList.Children.Clear();
        RecentsList.ColumnDefinitions.Clear();
        int visibleCount = Math.Min(items.Count, 3);
        for (int col = 0; col < visibleCount; col++)
        {
            RecentsList.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        RecentsPanel.MaxWidth = visibleCount switch
        {
            1 => 240,
            2 => 410,
            _ => (double)Application.Current.Resources["AetherSizeRecentsGridWidth"],
        };
        DateTimeOffset now = DateTimeOffset.Now;
        string[] activeLocations = items.Select(i => i.Location).ToArray();
        for (int i = 0; i < visibleCount; i++)
        {
            RecentItem item = items[i];
            double progress = missing[i]
                ? 0
                : ResumeStore.ProgressFraction(App.Resume.TryGetEntry(item.Location), item.Duration);
            var card = new RecentRow(item, missing[i], now, progress);
            card.OpenRequested += OnRecentOpenRequested;
            card.RemoveRequested += OnRecentRemoveRequested;
            Grid.SetColumn(card, i);
            RecentsList.Children.Add(card);
            if (!missing[i])
            {
                _ = LoadRecentCardThumbnailAsync(card, item, activeLocations, version, thumbCts.Token);
            }
        }
        Render();
        UpdateHomeCompactLayout();
    }

    private void UpdateHomeCompactLayout()
    {
        if (!_isLoaded || HomeHero is null || HeroTile is null)
        {
            return;
        }
        bool hasRecents = RecentsPanel is { Visibility: Visibility.Visible } && RecentsList.Children.Count > 0;
        bool compact = hasRecents && ActualHeight > 0 && ActualHeight < 520;
        double tile = compact ? 44 : (double)Application.Current.Resources["AetherSizeHeroTile"];
        double glyph = compact ? 20 : (double)Application.Current.Resources["AetherSizeHeroGlyph"];
        if (Math.Abs(HeroTile.Width - tile) > 0.5)
        {
            HeroTile.Width = tile;
            HeroTile.Height = tile;
            HeroGlyph.Width = glyph;
            HeroGlyph.Height = glyph;
        }
        HomeHero.Margin = compact ? new Thickness(16, 2, 16, 2) : new Thickness(16, 8, 16, 12);
        OpenActions.Margin = compact ? new Thickness(0, 10, 0, 0) : new Thickness(0, 24, 0, 0);
        if (RecentsPanel is not null)
        {
            RecentsPanel.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(0, 24, 0, 0);
            foreach (UIElement child in RecentsList.Children)
            {
                if (child is RecentRow card)
                {
                    card.SetCompact(compact);
                }
            }
        }
    }

    private async Task LoadRecentCardThumbnailAsync(
        RecentRow card,
        RecentItem item,
        string[] activeLocations,
        int version,
        CancellationToken ct)
    {
        if (VisualAuditSession.IsActive)
        {
            return;
        }
        try
        {
            string? cachePath = item.IsLink
                ? await Task.Run(() => RecentThumbnailCache.TryGetCachedPath(item.Location, isLink: true), ct)
                : await RecentThumbnailCache.GetOrCreateLocalAsync(item.Location, item.Duration, activeLocations, ct);

            if (cachePath is null || ct.IsCancellationRequested || version != _recentsVersion || !_isLoaded)
            {
                return;
            }

            byte[] bytes = await File.ReadAllBytesAsync(cachePath, ct);
            if (ct.IsCancellationRequested || version != _recentsVersion || !_isLoaded)
            {
                return;
            }

            await card.SetThumbnailBytesAsync(bytes);
        }
        catch (Exception)
        {
            // Keep the clean fallback glyph if the file moved or decoding was cancelled.
        }
    }

    private void OnRecentOpenRequested(object? sender, EventArgs e)
    {
        if (sender is RecentRow row)
        {
            OpenRecent(row.Item);
        }
    }

    /// <summary>
    /// Opens a recents entry from the empty state or the Recent menu. A file that went missing since the list was
    /// drawn turns into the missing row instead of opening.
    /// </summary>
    private async void OpenRecent(RecentItem recent)
    {
        if (!IsEngineAvailable)
        {
            return;
        }
        StartEngineIfNeeded();
        EnsureVideoSurface();
        EnsureOsd();
        if (recent.IsLink)
        {
            StartResolvingStream(recent.Location);
            return;
        }
        string path = recent.Location;
        bool exists = await Task.Run(() => File.Exists(path));
        if (!_isLoaded)
        {
            return;
        }
        if (exists)
        {
            Open(path);
        }
        else
        {
            RefreshRecents();
        }
    }

    private void OnRecentRemoveRequested(object? sender, EventArgs e)
    {
        if (sender is RecentRow row)
        {
            string location = row.Item.Location;
            _ = Task.Run(() => App.Recents.Remove(location));
        }
    }

    private void OnClearRecentsClick(object sender, RoutedEventArgs e) => _ = Task.Run(App.Recents.Clear);

    // ---- Drag and drop (4.5) ----

    private async void OnDragEnter(object sender, DragEventArgs e)
    {
        if (ClipDrawer is { IsDraggingOut: true })
        {
            return; // a clip leaving the drawer is not a file to open
        }
        _dragging = true;
        _dragPath = null;
        _dragFiles = _dragFolders = [];
        _dragSupported = false;
        _chrome.SetHold(ChromeHolds.Interaction, true);
        ApplyChrome();
        Render();

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            _dragPath = items.FirstOrDefault()?.Path;
            _dragFiles = items.OfType<IStorageFile>().Select(f => f.Path).Where(MediaFormats.IsSupported).ToArray();
            _dragFolders = items.OfType<IStorageFolder>().Select(f => f.Path).Where(p => p.Length > 0).ToArray();
            _dragSupported = (_dragFiles.Length > 0 || _dragFolders.Length > 0) && IsEngineAvailable;
            if (_dragSupported)
            {
                StartEngineIfNeeded();
            }
            e.AcceptedOperation = _dragSupported ? DataPackageOperation.Copy : DataPackageOperation.None;
        }
        catch (Exception)
        {
            _dragSupported = false; // the source withdrew the data
        }
        finally
        {
            deferral.Complete();
        }
        if (_dragging)
        {
            Render();
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = _dragSupported ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = AppStrings.Get("Shell_DropCaption");
        e.DragUIOverride.IsCaptionVisible = _dragSupported;
        e.DragUIOverride.IsGlyphVisible = false;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => EndDrag();

    private void OnDrop(object sender, DragEventArgs e)
    {
        (bool supported, string[] files, string[] folders) = (_dragSupported, _dragFiles, _dragFolders);
        EndDrag();
        if (!supported)
        {
            return;
        }
        if (files is [string file] && folders.Length == 0)
        {
            Open(file);
        }
        else
        {
            OpenDropped(files, folders);
        }
    }

    private void EndDrag()
    {
        _dragging = false;
        _chrome.SetHold(ChromeHolds.Interaction, false);
        ApplyChrome();
        Render();
    }

    // ---- Auto-hiding chrome (4.4) ----

    private void OnPagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _pointerInside = true;
        // WinUI repeats PointerMoved without movement (e.g. when the cursor is hidden); ignore those.
        Point position = e.GetCurrentPoint(this).Position;
        if (position == _lastPointer)
        {
            return;
        }
        _lastPointer = position;
        // Back on the mouse: a transport button left with Tab focus must not keep the card up for good.
        _chrome.SetHold(ChromeHolds.KeyboardFocus, false);
        UpdateRailPointer(position);
        NotifyActivity();
    }

    private void OnTitleBarPointerMoved(object? sender, EventArgs e) => NotifyActivity();

    private void OnPagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerInside = false;
        ClearRailPointer();
        UpdateCursor();
    }

    private void OnOsdPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _chrome.SetHold(ChromeHolds.PointerOverControls, true);
        ApplyChrome();
    }

    private void OnOsdPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _chrome.SetHold(ChromeHolds.PointerOverControls, false);
        ApplyChrome();
    }

    private void NotifyActivity()
    {
        _chrome.NotifyActivity();
        ApplyChrome();
    }

    private void OnChromeTimerTick(DispatcherQueueTimer sender, object args)
    {
        _chrome.Tick();
        ApplyChrome();
    }

    private bool _chromeShown = true;
    private bool _clipLayerShown = true;

    private bool IsClipLayerVisible() =>
        _chrome.IsVisible && ((_chrome.Holds & ChromeHolds.Flyout) == 0 || ClipDrawer?.IsOpen == true);

    private void SyncClipLayerVisibility()
    {
        bool visible = IsClipLayerVisible();
        if (visible == _clipLayerShown)
        {
            return;
        }
        _clipLayerShown = visible;
        if (_fader is null)
        {
            return;
        }
        if (ClipLayer is not null)
        {
            _fader.Fade(ClipLayer, visible);
            ClipLayer.IsHitTestVisible = visible;
        }
        FadeClipBackdropForChrome(visible, _fader.DurationMilliseconds(visible));
    }

    /// <summary>Fades the chrome to match <see cref="ChromeVisibility.IsVisible"/> and re-arms the idle timer.</summary>
    private void ApplyChrome()
    {
        bool visible = _chrome.IsVisible;
        if (visible != _chromeShown && _fader is not null)
        {
            _chromeShown = visible;
            if (visible && _session?.ViewModel is { } clockVm)
            {
                UpdateClock(clockVm);
            }
            if (TopScrim is not null)
            {
                _fader.Fade(TopScrim, visible);
            }
            _fader.Fade(TitleText, visible);
            _fader.Fade(SettingsButton, visible);
            _fader.Fade(CaptionButtons, visible);
            if (PipChrome is not null)
            {
                _fader.Fade(PipChrome, visible);
                PipChrome.IsHitTestVisible = visible;
            }
            if (Osd is not null)
            {
                _fader.Fade(Osd, visible);
                Osd.IsHitTestVisible = visible;
            }
            VideoSurface?.FadeBackdrop(BackdropSlot.Bar, visible, _fader.DurationMilliseconds(visible));
        }
        SyncClipLayerVisibility();
        SyncBar();
        SyncSubtitleLift();
        SyncRail(applyChrome: false);
        UpdateCursor();
        UpdateToastPlacement();
        // Toasts wait for the full window: in the overlay they would cover most of the picture.
        _toasts?.SetBlocked((_chrome.Holds & (ChromeHolds.Flyout | ChromeHolds.Dialog | ChromeHolds.Tour)) != 0 || IsPictureInPicture);
        SyncSkipChapter();

        if (_chrome.DueIn is { } due)
        {
            if (_chromeTimer is null)
            {
                _chromeTimer = DispatcherQueue.CreateTimer();
                _chromeTimer.IsRepeating = false;
                _chromeTimer.Tick += OnChromeTimerTick;
            }
            // A countdown already running is fine to replace: re-arming restarts it from now.
            _chromeTimer.Interval = due > TimeSpan.Zero ? due : TimeSpan.FromMilliseconds(1);
            _chromeTimer.Start();
        }
        else
        {
            _chromeTimer?.Stop();
        }
    }

    /// <summary>The toast shares the spot above the card with the export chip and clip drawer, and sits above them.</summary>
    private void UpdateToastPlacement()
    {
        bool controls = _chrome.IsVisible && Osd is { Visibility: Visibility.Visible };
        double chip = ClipLayer is { Visibility: Visibility.Visible } clip ? clip.ActualHeight : 0;
        _toasts?.SetControlsShown(controls, Osd?.Height ?? 0, chip);
        PlaceSkipChapter(controls, chip);
    }

    private void UpdateCursor()
    {
        if (!_chrome.IsVisible && _windowActive && _pointerInside)
        {
            CursorVisibility.Hide();
        }
        else
        {
            CursorVisibility.Show();
        }
    }

    // ---- Layout and state presentation ----

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => FitVideo();

    /// <summary>Sizes the surface to the video's display aspect ratio, centred in the host.</summary>
    private void FitVideo()
    {
        if (VideoSurface is null)
        {
            return;
        }
        (int width, int height) = DisplayedVideoSize();
        double hostWidth = VideoHost.ActualWidth;
        double hostHeight = VideoHost.ActualHeight;
        if (width <= 0 || height <= 0 || hostWidth <= 0 || hostHeight <= 0)
        {
            VideoSurface.Width = double.NaN;
            VideoSurface.Height = double.NaN;
            return;
        }
        double scale = Math.Min(hostWidth / width, hostHeight / height);
        VideoSurface.Width = SnapToHost(Math.Round(width * scale), hostWidth);
        VideoSurface.Height = SnapToHost(Math.Round(height * scale), hostHeight);
    }

    /// <summary>
    /// The window keeps the video's shape only to the whole pixel, so a fitted side can come out a pixel short and
    /// leave a hairline of backdrop at the edge. Within that, it takes the host's full size; the stretch can't be seen.
    /// </summary>
    private static double SnapToHost(double fitted, double host)
    {
        const double SnapDips = 2;
        return host - fitted <= SnapDips ? host : fitted;
    }

    /// <summary>
    /// Width and height arrive as two changes in one flush; sync the window once both are applied, so
    /// a new width is never paired with the previous file's height.
    /// </summary>
    private void QueueWindowSync()
    {
        if (!_windowSyncQueued)
        {
            _windowSyncQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, SyncWindowToVideo);
        }
    }

    private void SyncWindowToVideo()
    {
        _windowSyncQueued = false;
        (int width, int height) = DisplayedVideoSize();
        if (width <= 0 || height <= 0)
        {
            _host?.SetVideoAspect(0);
            return;
        }
        _host?.SetVideoAspect((double)width / height);
        if (_fitWindowPending)
        {
            _fitWindowPending = false;
            _host?.FitToVideo(width, height);
        }
    }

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

    private enum Tone
    {
        Neutral,
        Success,
        Warning,
    }

    private void RenderHome(PlayerViewModel? vm)
    {
        bool failed = _startup is StartupPhase.MissingBinary or StartupPhase.Failed;
        bool busy = false;
        bool streaming = _openUrl.Stage is OpenUrlStage.GettingStream or OpenUrlStage.StillWorking;

        // Fast-path for frame-1 idle Home: XAML defaults already match en-us Resources.resw, avoiding synchronous
        // MRT Core ResourceLoader initialization before first paint. ApplyStaticStrings() syncs immediately after.
        if (!_staticStringsApplied
            && _startup == StartupPhase.Ready
            && !_dragging
            && _streamFailure is null
            && !streaming
            && vm?.Status != PlaybackStatus.Loading)
        {
            TitleDot.Visibility = Visibility.Collapsed;
            StatusDot.Fill = ToneBrush(StatusDot, Tone.Success);
            StatusDetail.Visibility = Visibility.Collapsed;
            StatusEngineInfo.Visibility = Visibility.Visible;
            OpenActions.Visibility = Visibility.Visible;
            OpenFileButton.IsEnabled = true;
            OpenUrlButton.IsEnabled = true;
            HeroGlyph.Visibility = Visibility.Visible;
            return;
        }
        ApplyStaticStrings();

        // The strip reports the engine only; the renderer sits at its right end.
        (Tone Tone, string Label, string? Detail) engine = _startup switch
        {
            StartupPhase.Starting => (Tone.Neutral, AppStrings.Get("Shell_StartingEngine"), AppStrings.Get("Shell_LoadingLibmpv")),
            StartupPhase.Ready => (Tone.Success, AppStrings.Get("EmptyState_EngineReady"), null),
            _ => (Tone.Warning, AppStrings.Get("Shell_EngineNotRunning"), null),
        };

        if (_streamFailure is { } streamFail)
        {
            SetHome(streamFail.Title, streamFail.Subtitle, Tone.Warning, engine);
        }
        else if (_dragging)
        {
            if (_dragSupported)
            {
                SetHome(AppStrings.Get("Shell_DropToPlay"), AppStrings.Get("Shell_DropFormats"), null, engine);
            }
            else if (!IsEngineAvailable && (_dragFiles.Length > 0 || _dragFolders.Length > 0))
            {
                SetHome(AppStrings.Get("Shell_EngineNotReadyTitle"), Path.GetFileName(_dragPath) ?? string.Empty, Tone.Warning, engine);
            }
            else
            {
                SetHome(
                    AppStrings.Get("Shell_UnsupportedFormatTitle"),
                    AppStrings.Format("Shell_UnsupportedFormatMessage", Path.GetFileName(_dragPath) ?? string.Empty),
                    Tone.Warning,
                    engine);
            }
        }
        else if (streaming)
        {
            bool slow = _openUrl.Stage == OpenUrlStage.StillWorking;
            string host = _openUrl.Host ?? string.Empty;
            SetHome(
                AppStrings.Get(slow ? "Stream_StillWorking" : "Stream_GettingStream"),
                slow ? AppStrings.Format("Stream_TakingLonger", host) : host,
                null,
                engine);
        }
        else if (_startup == StartupPhase.Starting)
        {
            busy = true;
            SetHome(AppStrings.Get("EmptyState_Title"), HomeFilesSubtitle(), null, engine);
        }
        else if (failed)
        {
            bool missing = _startup == StartupPhase.MissingBinary;
            SetHome(
                AppStrings.Get("Shell_EngineFailedTitle"),
                AppStrings.Get(missing ? "Shell_EngineFailedMissingFile" : "Shell_EngineFailedUnavailable"),
                Tone.Warning,
                engine);
            EnsureEngineFailureUi();
            if (DetailsPanel is not null)
            {
                SearchedValue.Text = LibraryPath;
                ErrorValue.Text = missing
                    ? AppStrings.Get("Shell_EngineFailedReinstall")
                    : _startupError ?? AppStrings.Get("Shell_EngineFailedUnknownError");
            }
        }
        else if (vm?.Status == PlaybackStatus.Loading)
        {
            busy = true;
            SetHome(AppStrings.Get("Shell_OpeningTitle"), Path.GetFileName(_currentPath) ?? string.Empty, null, engine);
        }
        else
        {
            SetHome(AppStrings.Get("EmptyState_Title"), HomeFilesSubtitle(), null, engine);
        }

        bool streamFailed = _streamFailure is not null && !_dragging;
        if (busy && StartupProgress is null)
        {
            App.EnsureXamlControlsLoaded();
            FindName(nameof(StartupProgress));
        }
        if (StartupProgress is not null)
        {
            StartupProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }
        StatusEngineInfo.Visibility = _startup == StartupPhase.Ready ? Visibility.Visible : Visibility.Collapsed;
        OpenActions.Visibility = failed || _dragging || streaming || streamFailed ? Visibility.Collapsed : Visibility.Visible;
        OpenFileButton.IsEnabled = IsEngineAvailable;
        OpenUrlButton.IsEnabled = IsEngineAvailable;
        bool showStream = streaming && !_dragging;
        HeroGlyph.Visibility = showStream ? Visibility.Collapsed : Visibility.Visible;
        if (showStream)
        {
            EnsureStreamProgress();
        }
        if (StreamProgress is not null)
        {
            StreamProgress.Visibility = showStream ? Visibility.Visible : Visibility.Collapsed;
            StreamProgress.IsActive = showStream;
        }
        if (StreamCancelButton is not null)
        {
            StreamCancelButton.Visibility = showStream ? Visibility.Visible : Visibility.Collapsed;
        }
        if (streamFailed)
        {
            EnsureStreamFailureActions();
        }
        if (StreamFailureActions is not null)
        {
            StreamFailureActions.Visibility = streamFailed ? Visibility.Visible : Visibility.Collapsed;
            // Without yt-dlp a plain Retry cannot succeed, so Install takes its place.
            bool needsInstall = _streamFailure?.Reason == StreamFailureReason.YtDlpMissing;
            StreamInstallButton.Visibility = needsInstall ? Visibility.Visible : Visibility.Collapsed;
            StreamRetryButton.Visibility = needsInstall ? Visibility.Collapsed : Visibility.Visible;
        }
        // Recents belong to the plain empty state: hidden until there is history (2.10).
        bool idle = _startup == StartupPhase.Ready && !_dragging && !streaming && !streamFailed && vm?.Status != PlaybackStatus.Loading;
        if (RecentsPanel is not null)
        {
            RecentsPanel.Visibility = idle && RecentsList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        bool showFailureUi = failed && !_dragging;
        if (showFailureUi)
        {
            EnsureEngineFailureUi();
        }
        Visibility failure = showFailureUi ? Visibility.Visible : Visibility.Collapsed;
        if (DetailsPanel is not null)
        {
            DetailsPanel.Visibility = failure;
            Visibility searched = _startup == StartupPhase.MissingBinary ? Visibility.Visible : Visibility.Collapsed;
            SearchedKey.Visibility = searched;
            SearchedValue.Visibility = searched;
        }
        if (FailureActions is not null)
        {
            FailureActions.Visibility = failure;
        }
    }

    /// <param name="titleTone">Dot beside the title (failures), or null for none.</param>
    /// <param name="status">Dot, label and muted detail of the status strip. Colour stays in the dots; the text is white.</param>
    private void SetHome(string title, string subtitle, Tone? titleTone, (Tone Tone, string Label, string? Detail) status)
    {
        HomeTitle.Text = title;
        HomeSubtitle.Text = subtitle;
        TitleDot.Visibility = titleTone is null ? Visibility.Collapsed : Visibility.Visible;
        if (titleTone is { } tone)
        {
            TitleDot.Fill = ToneBrush(TitleDot, tone);
        }
        StatusDot.Fill = ToneBrush(StatusDot, status.Tone);
        StatusLabel.Text = status.Label;
        StatusDetail.Text = status.Detail ?? string.Empty;
        StatusDetail.Visibility = status.Detail is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Brush ToneBrush(FrameworkElement target, Tone tone) => ThemeTokens.Get<Brush>(target, tone switch
    {
        Tone.Success => "AetherStatusReadyBrush",
        Tone.Warning => "AetherStatusWarningBrush",
        _ => "AetherStatusNeutralBrush",
    });
}
