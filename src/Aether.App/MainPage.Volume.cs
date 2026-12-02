using Aether.Core.Playback;
using Aether_App.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Aether_App;

/// <summary>
/// Volume slider sync, mute toggling, and the hover/pin volume flyout state machine. UI thread only.
/// </summary>
public sealed partial class MainPage
{
    private const string VolumeGlyph = "";
    private const string MuteGlyph = "";

    private bool _updatingVolume;
    private double _lastAudibleVolume = TransportState.DefaultVolume;
    private readonly HoverFlyout _volumeHover = new();
    private DispatcherQueueTimer? _volumeHoverTimer;
    private bool _volumeOpeningPinned;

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
}
