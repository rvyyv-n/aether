using Aether.Core.Interop;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether_App.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Aether_App;

/// <summary>
/// Auto-hiding chrome, pointer activity, cursor hiding, toast placement, and video surface aspect fitting / window
/// size sync. UI thread only.
/// </summary>
public sealed partial class MainPage
{
    private readonly ChromeVisibility _chrome = new();
    private DispatcherQueueTimer? _chromeTimer;
    private ChromeFader? _fader;
    private ToastService? _toasts;
    private bool _windowActive = true;
    private bool _pointerInside;
    private Point _lastPointer = new(double.NaN, double.NaN);
    private bool _chromeShown = true;
    private bool _clipLayerShown = true;
    private bool _toastLayerWired;
    private bool _fitWindowPending; // the next video size resizes the window (set per opened file)
    private bool _windowSyncQueued;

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

    private void OnToastRequested(ToastRequest request) => EnsureToasts().Show(request);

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

    // ---- Video surface fit and window aspect sync ----

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => FitVideo();

    /// <summary>Sizes the surface to the video's display aspect ratio, centred in the host.</summary>
    private void FitVideo()
    {
        if (VideoSurface is null)
        {
            return;
        }
        (int width, int height) = DisplayedVideoSize();
        (double fittedWidth, double fittedHeight) =
            VideoViewportFit.Compute(width, height, VideoHost.ActualWidth, VideoHost.ActualHeight);
        VideoSurface.Width = fittedWidth;
        VideoSurface.Height = fittedHeight;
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
}
