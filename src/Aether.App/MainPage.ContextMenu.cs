using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether.Core.Playback.Input;
using Aether.Core.Playback.Recents;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Aether_App;

/// <summary>
/// The right-click menu (screen 9.1). Built lazily on first open so cold start parses zero menu items or styles.
/// Audio and Subtitles open the tracks flyout (MainPage.Tracks.cs), Video the video flyout (MainPage.Video.cs);
/// the frame entries are in MainPage.Frames.cs, and Stream opens the phone pairing card (MainPage.LanStream.cs).
/// UI thread only.
/// </summary>
public sealed partial class MainPage
{
    // The Recent submenu is 12 wider than the menu: 288 less the stroke and the 4 inset either side.
    private const double RecentItemWidth = 278;

    private MenuFlyout? _contextMenu;
    private bool _contextMenuHidesOsd;
    private MenuFlyoutItem? _ctxOpenFile;
    private MenuFlyoutItem? _ctxOpenUrl;
    private MenuFlyoutSubItem? _ctxRecent;
    private MenuFlyoutItem? _ctxAudio;
    private MenuFlyoutItem? _ctxSubtitles;
    private MenuFlyoutSubItem? _ctxSpeed;
    private MenuFlyoutItem? _ctxVideo;
    private MenuFlyoutItem? _ctxChapters;
    private MenuFlyoutItem? _ctxQueue;
    private MenuFlyoutItem? _ctxTranscript;
    private MenuFlyoutItem? _ctxCopyFrame;
    private MenuFlyoutItem? _ctxSaveFrame;
    private MenuFlyoutItem? _ctxPictureInPicture;
    private ToggleMenuFlyoutItem? _ctxAlwaysOnTop;
    private MenuFlyoutItem? _ctxDiagnostics;
    private MenuFlyoutItem? _ctxSettings;
    private MenuFlyoutItem? _ctxClips;
    private MenuFlyoutItem? _ctxStream;

    private MenuFlyout EnsureContextMenu()
    {
        if (_contextMenu is not null)
        {
            return _contextMenu;
        }

        App.EnsurePlayerStylesLoaded();
        _ = App.EnsureClipsLoadedAsync();
        _ = App.EnsureRecentsLoadedAsync();

        var resources = Application.Current.Resources;
        var itemStyle = (Style)resources["AetherMenuItemStyle"];
        var toggleStyle = (Style)resources["AetherToggleMenuItemStyle"];
        var subStyle = (Style)resources["AetherMenuSubItemStyle"];
        double iconSize = (double)resources["AetherSizeIcon"];

        FontIcon Icon(string glyph) => new() { FontSize = iconSize, Glyph = glyph };

        MenuFlyoutItem Item(string id, string textKey, string glyph, RoutedEventHandler click)
        {
            var item = new MenuFlyoutItem
            {
                Name = id,
                Text = AppStrings.Get(textKey),
                Icon = Icon(glyph),
                Style = itemStyle,
            };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += click;
            return item;
        }

        MenuFlyoutSubItem SubItem(string id, string textKey, string glyph)
        {
            var item = new MenuFlyoutSubItem
            {
                Name = id,
                Text = AppStrings.Get(textKey),
                Icon = Icon(glyph),
                Style = subStyle,
            };
            AutomationProperties.SetAutomationId(item, id);
            return item;
        }

        var menu = new MenuFlyout
        {
            AreOpenCloseAnimationsEnabled = false,
            SystemBackdrop = new NoBackdrop(),
            MenuFlyoutPresenterStyle = (Style)resources["AetherMenuFlyoutPresenterStyle"],
            ShouldConstrainToRootBounds = true,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        };
        menu.Opened += OnContextMenuOpened;
        menu.Closed += OnContextMenuClosed;

        _ctxOpenFile = Item("CtxOpenFile", "Menu_OpenFile", "\uE838", OnOpenFileClick);
        _ctxOpenUrl = Item("CtxOpenUrl", "Menu_OpenUrl", "\uE71B", OnOpenUrlClick);
        _ctxRecent = SubItem("CtxRecent", "Menu_Recent", "\uE81C");
        _ctxAudio = Item("CtxAudio", "Menu_Audio", "\uE767", OnTracksMenuClick);
        _ctxSubtitles = Item("CtxSubtitles", "Menu_Subtitles", "\uE7F0", OnTracksMenuClick);
        _ctxSpeed = SubItem("CtxSpeed", "Menu_Speed", "\uEC4A");
        _ctxVideo = Item("CtxVideo", "Menu_Video", "\uE714", OnVideoMenuClick);
        _ctxChapters = Item("CtxChapters", "Menu_Chapters", "\uE8FD", OnChaptersMenuClick);
        _ctxQueue = Item("CtxQueue", "Menu_Queue", "\uE8FD", OnQueueMenuClick);
        _ctxTranscript = Item("CtxTranscript", "Menu_Transcript", "\uE8A5", OnTranscriptMenuClick);
        _ctxCopyFrame = Item("CtxCopyFrame", "Menu_CopyFrame", "\uE8C8", OnCopyFrameMenuClick);
        _ctxSaveFrame = Item("CtxSaveFrame", "Menu_SaveFrame", "\uE74E", OnSaveFrameMenuClick);
        _ctxPictureInPicture = Item("CtxPictureInPicture", "Menu_PictureInPicture", "\uEE49", OnPictureInPictureMenuClick);

        _ctxAlwaysOnTop = new ToggleMenuFlyoutItem
        {
            Name = "CtxAlwaysOnTop",
            Text = AppStrings.Get("Menu_AlwaysOnTop"),
            Icon = Icon("\uE840"),
            Style = toggleStyle,
        };
        AutomationProperties.SetAutomationId(_ctxAlwaysOnTop, "CtxAlwaysOnTop");
        _ctxAlwaysOnTop.Click += OnAlwaysOnTopClick;

        _ctxDiagnostics = Item("CtxDiagnostics", "Menu_Diagnostics", "\uE9D9", OnDiagnosticsMenuClick);
        _ctxSettings = Item("CtxSettings", "Menu_Settings", "\uE713", OnSettingsMenuClick);
        _ctxClips = Item("CtxClips", "Menu_Clips", "\uE8F1", OnClipsMenuClick);
        _ctxStream = Item("CtxStream", "Menu_Stream", "\uE774", OnStreamMenuClick);

        foreach (double option in PlaybackSpeed.Options)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = PlaybackSpeed.Format(option),
                Tag = option,
                Style = toggleStyle,
            };
            item.Click += OnSpeedItemClick;
            _ctxSpeed.Items.Add(item);
        }

        menu.Items.Add(_ctxOpenFile);
        menu.Items.Add(_ctxOpenUrl);
        menu.Items.Add(_ctxRecent);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_ctxAudio);
        menu.Items.Add(_ctxSubtitles);
        menu.Items.Add(_ctxSpeed);
        menu.Items.Add(_ctxVideo);
        menu.Items.Add(_ctxChapters);
        menu.Items.Add(_ctxQueue);
        menu.Items.Add(_ctxTranscript);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_ctxCopyFrame);
        menu.Items.Add(_ctxSaveFrame);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_ctxPictureInPicture);
        menu.Items.Add(_ctxAlwaysOnTop);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_ctxDiagnostics);
        menu.Items.Add(_ctxSettings);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_ctxClips);
        menu.Items.Add(_ctxStream);

        FlyoutBase.SetAttachedFlyout(VideoHost, menu);
        _contextMenu = menu;

        ApplyContextMenuShortcuts();
        ShowSpeed(_session?.ViewModel.Speed ?? _speed);
        return menu;
    }

    private void ApplyContextMenuShortcuts()
    {
        if (_contextMenu is null)
        {
            return;
        }
        _ctxOpenFile!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.OpenFile);
        _ctxOpenUrl!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.OpenUrl);
        _ctxChapters!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.Chapters);
        _ctxPictureInPicture!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.PictureInPicture);
        _ctxAlwaysOnTop!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.AlwaysOnTop);
        _ctxDiagnostics!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.Diagnostics);
        _ctxSettings!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.Settings);
        _ctxCopyFrame!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.CopyFrame);
        _ctxSaveFrame!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.SaveFrame);
        _ctxStream!.KeyboardAcceleratorTextOverride = App.Shortcuts.Describe(ShortcutAction.ToggleLanStream);
    }

    private void OnPageContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_tour.IsActive)
        {
            args.Handled = true; // the tour opens the menu itself on its menu step
            return;
        }
        // Settings and the Open URL box keep their own right-click (copy and paste).
        if (_settingsShown || IsOpenUrlShown || args.OriginalSource is TextBox)
        {
            return;
        }
        if (_lanShown)
        {
            args.Handled = true; // the phone card is modal: no player menu over it
            return;
        }
        args.Handled = true;
        if (!args.TryGetPosition(VideoHost, out Point position))
        {
            position = new Point(VideoHost.ActualWidth / 2, VideoHost.ActualHeight / 2); // from the keyboard: no pointer
        }
        MenuFlyout menu = EnsureContextMenu();
        RefreshContextMenu();
        menu.ShowAt(VideoHost, new FlyoutShowOptions { Position = position, ShowMode = FlyoutShowMode.Standard });
    }

    private void RefreshContextMenu()
    {
        EnsureContextMenu();
        App.EnsureRecentsLoaded();
        App.EnsureClipsLoaded();
        IReadOnlyList<RecentItem> recents = App.Recents.Items;
        var state = new ContextMenuState(
            EngineReady: IsEngineAvailable,
            HasVideo: HasVideo,
            RecentCount: recents.Count,
            ClipCount: App.Clips.Items.Count,
            HasWindow: _host is not null,
            ChapterCount: _chapters.Count);
        _ctxOpenFile!.IsEnabled = state.OpenFile;
        _ctxOpenUrl!.IsEnabled = state.OpenUrl;
        _ctxRecent!.IsEnabled = state.Recent;
        _ctxAudio!.IsEnabled = state.Audio;
        _ctxSubtitles!.IsEnabled = state.Subtitles;
        _ctxSpeed!.IsEnabled = state.Speed;
        _ctxVideo!.IsEnabled = state.Video;
        _ctxChapters!.IsEnabled = state.Chapters;
        _ctxCopyFrame!.IsEnabled = state.CopyFrame;
        _ctxSaveFrame!.IsEnabled = state.SaveFrame;
        _ctxPictureInPicture!.IsEnabled = state.PictureInPicture;
        _ctxPictureInPicture.Text = AppStrings.Get(IsPictureInPicture ? "Pip_BackToFullWindow" : "Menu_PictureInPicture");
        _ctxAlwaysOnTop!.IsEnabled = state.AlwaysOnTop;
        _ctxDiagnostics!.IsEnabled = state.Diagnostics;
        _ctxSettings!.IsEnabled = state.Settings;
        _ctxClips!.IsEnabled = state.Clips;
        _ctxStream!.IsEnabled = state.Stream;
        SyncAlwaysOnTop();
        BuildRecentMenu(recents);
    }

    private void BuildRecentMenu(IReadOnlyList<RecentItem> recents)
    {
        if (_ctxRecent is null)
        {
            return;
        }
        _ctxRecent.Items.Clear();
        var itemStyle = (Style)Application.Current.Resources["AetherMenuItemStyle"];
        foreach (RecentItem recent in recents)
        {
            var item = new MenuFlyoutItem
            {
                Text = ContextMenuState.RecentLabel(recent.DisplayName, recent.Location),
                Tag = recent,
                Style = itemStyle,
                MinWidth = RecentItemWidth,
                MaxWidth = RecentItemWidth,
            };
            ToolTipService.SetToolTip(item, recent.Location);
            item.Click += OnRecentMenuItemClick;
            _ctxRecent.Items.Add(item);
        }
        _ctxRecent.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem
        {
            Text = AppStrings.Get("Menu_ClearList"),
            Style = itemStyle,
            MinWidth = RecentItemWidth,
        };
        clear.Click += OnClearRecentsClick;
        _ctxRecent.Items.Add(clear);
    }

    private void OnRecentMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: RecentItem recent })
        {
            OpenRecent(recent);
        }
    }

    private void OnContextMenuOpened(object? sender, object e)
    {
        if (HasVideo && !IsPictureInPicture && !_tour.IsActive)
        {
            _contextMenuHidesOsd = true;
            if (Osd is not null)
            {
                Osd.Visibility = Visibility.Collapsed;
            }
            if (ClipLayer is not null)
            {
                ClipLayer.Visibility = Visibility.Collapsed;
            }
            VideoSurface?.SetBackdropActive(BackdropSlot.Bar, false);
            VideoSurface?.SetBackdropActive(BackdropSlot.Clip, false);
        }
        HoldForMenu(true);
        SetMenuSurface(sender, true);
    }

    private void OnContextMenuClosed(object? sender, object e)
    {
        if (_contextMenuHidesOsd)
        {
            _contextMenuHidesOsd = false;
            bool showOsd = HasVideo && !IsPictureInPicture;
            if (Osd is not null)
            {
                Osd.Visibility = showOsd ? Visibility.Visible : Visibility.Collapsed;
            }
            if (ClipLayer is not null)
            {
                ClipLayer.Visibility = showOsd ? Visibility.Visible : Visibility.Collapsed;
            }
            VideoSurface?.SetBackdropActive(BackdropSlot.Bar, _backdropAllowed && showOsd);
            PostBackdropRegion();
        }
        HoldForMenu(false);
        SetMenuSurface(sender, false);
        if (_tour.IsActive)
        {
            TourNextButton?.Focus(FocusState.Programmatic);
        }
        else if (_lanShown)
        {
            FocusLanStreamCard();
        }
        else if (!IsOpenUrlShown)
        {
            Focus(FocusState.Programmatic); // keep Space and the frame-step keys on the page
        }
        ShowTracksIfRequested();
        ShowVideoIfRequested();
        ShowChaptersIfRequested();
    }

    private void OnDiagnosticsMenuClick(object sender, RoutedEventArgs e) => ToggleDiagnostics();

    private void OnSettingsMenuClick(object sender, RoutedEventArgs e) => SetSettingsShown(true);

    private void OnClipsMenuClick(object sender, RoutedEventArgs e)
    {
        LeavePictureInPicture();
        EnsureClipLayer();
        ClipDrawer.Open();
    }

    private void OnSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsOpenUrlShown)
        {
            return;
        }
        args.Handled = true;
        SetSettingsShown(true);
    }
}
