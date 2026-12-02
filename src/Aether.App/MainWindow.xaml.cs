using Aether.Core.Interop.Windowing;
using Aether.Core.Playback;
using Aether.Core.Playback.MediaIntegration;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Windowing;
using Aether_App.Controls;
using Aether_App.Playback;
using Aether_App.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace Aether_App;

/// <summary>What the page needs from the window it sits in: full screen and the system caption buttons.</summary>
public interface IShellWindow
{
    bool IsFullScreen { get; }

    /// <summary>Raised after the window enters or leaves full screen.</summary>
    event EventHandler? FullScreenChanged;

    /// <summary>Full screen from picture in picture leaves it straight for full screen.</summary>
    void SetFullScreen(bool fullScreen);

    /// <summary>The window is the small always-on-top picture-in-picture overlay (8.1).</summary>
    bool IsPictureInPicture { get; }

    /// <summary>Raised after the window enters or leaves picture in picture.</summary>
    event EventHandler? PictureInPictureChanged;

    /// <summary>
    /// Shrinks the window to the overlay, or returns it to the size, place and full-screen state it had. The
    /// video keeps playing: nothing in the engine stops or restarts (docs/reviews/pass-8-pip-handover-spec.md).
    /// </summary>
    void SetPictureInPicture(bool on);

    /// <summary>Keep the window above others. Saved with the settings; applies again after full screen.</summary>
    bool IsAlwaysOnTop { get; }

    /// <summary>Raised after <see cref="IsAlwaysOnTop"/> changes.</summary>
    event EventHandler? AlwaysOnTopChanged;

    void ToggleAlwaysOnTop();

    /// <summary>
    /// Raised when the pointer moves over the title strip or the caption buttons. Those are
    /// non-client regions, so the page gets no pointer events there and could not wake the controls.
    /// </summary>
    event EventHandler? TitleBarPointerMoved;

    /// <summary>Resizes a restored window around a video of this display size (no-op when maximized or full screen).</summary>
    void FitToVideo(int videoWidth, int videoHeight);

    /// <summary>Client width / height to keep while the user drags the edges; 0 lets the window resize freely.</summary>
    void SetVideoAspect(double aspect);

    /// <summary>The picture fills the window behind the title bar, so the caption buttons draw light-on-dark.</summary>
    void SetOverVideo(bool overVideo);

    /// <summary>The caption buttons' actions, for when they are invoked other than by the pointer (UI Automation).</summary>
    void MinimizeWindow();

    void ToggleMaximizeWindow();

    void Close();

    /// <summary>
    /// Names the taskbar preview after the open file (null for the app name) and sets the buttons under it
    /// (11.14). Cheap to call often: nothing changes when the values are the same.
    /// </summary>
    void SetTaskbar(string? fileName, in TaskbarControls controls);

    /// <summary>Raised when a button under the taskbar preview is pressed.</summary>
    event EventHandler<TaskbarCommand>? TaskbarCommandRequested;

    /// <summary>Publishes live metadata, transport button state and timeline to Windows SMTC (20.1).</summary>
    void SetMediaSession(in SmtcMetadata metadata, in SmtcButtonState buttons, in SmtcTimeline timeline);

    /// <summary>Publishes a throttled timeline position update to Windows SMTC during playback.</summary>
    void SetMediaTimeline(in SmtcTimeline timeline);

    /// <summary>Raised when Windows global media keys or Quick Settings Now Playing send a transport command.</summary>
    event EventHandler<SmtcCommand>? MediaCommandRequested;

    /// <summary>Raised when the user scrubs the Windows 11 Quick Settings Now Playing timeline.</summary>
    event EventHandler<TimeSpan>? MediaSeekRequested;
}

/// <summary>
/// Borderless shell: content extends into the title bar, Mica Alt shows through, and the page's own
/// title bar strip is the drag region. The system still draws the caption buttons.
/// </summary>
public sealed partial class MainWindow : Window, IShellWindow
{
    // The smallest client area (DIPs) that still fits the control bar and the empty-state buttons.
    private const double MinClientWidth = 640;
    private const double MinClientHeight = 400;

    // A video opens at one video pixel per screen pixel, within this share of the work area.
    private const double FitMaxWorkAreaFraction = 0.9;

    private static readonly NonClientRegionKind[] CaptionKinds =
        [NonClientRegionKind.Minimize, NonClientRegionKind.Maximize, NonClientRegionKind.Close];

    private readonly RectInt32[][] _captionRegions = [[], [], []];
    private readonly RectInt32[] _captionRects = new RectInt32[3];
    private readonly bool[] _captionHasRect = new bool[3];
    private InputNonClientPointerSource? _nonClient;
    private XamlRoot? _trackedXamlRoot;
    private NonClientRegionKind? _pressedCaption;
    private AspectRatioLock? _aspectLock;
    private DisplayRefreshSync? _displaySync;
    private TaskbarThumbButtons? _taskbarButtons;
    private WindowsSmtcBridge? _smtc;
    private bool _integrationsInitialized;
    private string? _playTip;
    private string? _pauseTip;
    private string? _replayTip;
    private Windows.Foundation.Point _lastNonClientPointer = new(double.NaN, double.NaN);
    private RectInt32? _normalBounds; // where the window sits when neither maximised nor full screen
    private bool _maximized;
    private bool _keepRestoredSize; // the first video does not resize a window the user's last size was restored to
    private readonly PictureInPicture _pip = new();
    private UISettings? _uiSettings; // held once initialized so ColorValuesChanged keeps firing
    private WindowRect? _pipBounds; // where the overlay was last, for the next time it opens
    private bool? _lastLightTaskbar;
    private enum WindowBackdropMode
    {
        MicaAlt,
        Acrylic,
        None,
    }

    private double _videoAspect;
    private bool _overVideo;
    private WindowBackdropMode? _backdropApplied;
    private string? _lastAppliedTheme;
    private string? _lastAppliedLook;
    private string? _lastAppliedAccent;
    private ElementTheme _lastAppliedActualTheme;
    private bool _closed;

    internal bool IsClosed => _closed;

    public MainWindow()
    {
        InitializeComponent();
        Title = "Aether";

        // Extend directly via AppWindow before first frame so borderless chrome paints immediately without waiting
        // on WinUI's XAML TitleBar fallback; SetTitleBar drag wiring completes right after first frame.
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.ExtendsContentIntoTitleBar = true;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        ApplyTheme();
        App.Settings.Changed += OnSettingsChanged;

        Shell.ActualThemeChanged += OnShellActualThemeChanged;

        if (IsAlwaysOnTop)
        {
            ApplyAlwaysOnTop();
        }

        Shell.Host = this;
        Activated += OnActivated;
        EventHandler<object>? firstFrame = null;
        firstFrame = (_, _) =>
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= firstFrame;
            PerfLog.MarkWindowShown();
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (!_closed)
                {
                    SingleInstance.RegisterAfterStartup();
                    EnsureWindowIntegrations();
                    Shell.OnAfterFirstFrame();
                }
            });
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += firstFrame;
        Closed += (_, _) =>
        {
            _closed = true;
            App.OnMainWindowClosing();
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= firstFrame;
            Shell.LayoutUpdated -= OnShellLayoutUpdated;
            Shell.ActualThemeChanged -= OnShellActualThemeChanged;
            if (_trackedXamlRoot is not null)
            {
                _trackedXamlRoot.Changed -= OnXamlRootChanged;
                _trackedXamlRoot = null;
            }
            AppWindow.Changed -= OnAppWindowChanged;
            AppWindow.Closing -= OnAppWindowClosing;
            Shell.WritePerfTotals();
            _smtc?.Dispose();
            _taskbarButtons?.Dispose(); // before the display sync: it sits on top of that subclass
            _displaySync?.Dispose(); // before the aspect lock: it sits on top of that subclass
            _aspectLock?.Dispose();
            App.Settings.Changed -= OnSettingsChanged;
            if (_uiSettings is not null)
            {
                _uiSettings.ColorValuesChanged -= OnSystemColoursChanged;
            }
        };
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        TrackNormalBounds();
    }

    /// <summary>
    /// Installs non-client caption hit-testing, aspect-ratio lock, display refresh monitoring, taskbar thumbnail
    /// buttons, taskbar icon theme sync, and system theme listening strictly after first frame (or on first demand),
    /// keeping WndProc subclass order: AspectRatioLock -> DisplaySync -> TaskbarThumbButtons.
    /// </summary>
    private void EnsureWindowIntegrations()
    {
        if (_integrationsInitialized || _closed)
        {
            return;
        }
        _integrationsInitialized = true;
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Shell.TitleBarDragRegion);
        string localizedName = AppStrings.Get("App_Name");
        if (string.Equals(Title, "Aether", StringComparison.Ordinal) && !string.Equals(Title, localizedName, StringComparison.Ordinal))
        {
            Title = localizedName;
        }

        try
        {
            _aspectLock = new AspectRatioLock(hwnd)
            {
                MinimumClientSize = (MinClientWidth, MinClientHeight),
                AspectRatio = _videoAspect,
            };
        }
        catch (InvalidOperationException)
        {
            _aspectLock = null; // the window still works, just without the drag-resize aspect lock and minimum size
        }

        _displaySync = new DisplayRefreshSync(hwnd);

        try
        {
            _taskbarButtons = new TaskbarThumbButtons(
                hwnd,
                AppStrings.Get("Taskbar_Previous"),
                AppStrings.Get("Taskbar_Next"),
                _lastLightTaskbar ?? IsLightTaskbar(),
                OnTaskbarButton);
        }
        catch (InvalidOperationException)
        {
            _taskbarButtons = null; // the preview still shows, just without the buttons
        }

        _nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _nonClient.PointerEntered += OnNonClientPointerMoved;
        _nonClient.PointerMoved += OnNonClientPointerMoved;
        _nonClient.PointerExited += (_, _) => Shell.SetCaptionPointer(null, pressed: false);
        _nonClient.PointerPressed += OnNonClientPointerPressed;
        _nonClient.PointerReleased += OnNonClientPointerReleased;
        Shell.LayoutUpdated += OnShellLayoutUpdated;
        if (Shell.XamlRoot is { } xamlRoot)
        {
            _trackedXamlRoot = xamlRoot;
            xamlRoot.Changed += OnXamlRootChanged;
        }
        UpdateCaptionRegions();

        ApplyTaskbarIcon();

        _uiSettings = new UISettings();
        _uiSettings.ColorValuesChanged += OnSystemColoursChanged;
    }

    /// <summary>The refresh rate of the monitor this window is on, for the playback engine.</summary>
    internal DisplayRefreshSync? DisplaySync
    {
        get
        {
            EnsureWindowIntegrations();
            return _displaySync;
        }
    }

    internal Aether_App.Playback.PlayerSession? Session => Shell.Session;

    /// <summary>Opens this file as soon as the engine is ready (launch from a file or the command line).</summary>
    public void OpenWhenReady(string path) => Shell.OpenWhenReady(path);

    /// <summary>Starts the playback engine again with the current settings, keeping the open file.</summary>
    public void RestartEngine() => Shell.RestartEngine();

    public void ShowTour() => Shell.ShowTour();

    /// <summary>Resizes the overlapped window so its client area matches <paramref name="logicalWidth"/> × <paramref name="logicalHeight"/> DIPs.</summary>
    internal void ResizeClientForAudit(int logicalWidth, int logicalHeight)
    {
        if (_pip.IsOn)
        {
            LeavePictureInPicture(toFullScreen: false);
        }
        if (IsFullScreen)
        {
            SetFullScreen(false);
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } presenter)
        {
            presenter.Restore();
        }
        double scale = Shell.XamlRoot?.RasterizationScale ?? 1.0;
        int frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        int frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        int targetWidth = (int)Math.Round(logicalWidth * scale) + frameWidth;
        int targetHeight = (int)Math.Round(logicalHeight * scale) + frameHeight;
        AppWindow.Resize(new SizeInt32(targetWidth, targetHeight));
    }

    /// <summary>Resizes the active CompactOverlay (PiP) window so its client area matches <paramref name="logicalWidth"/> × <paramref name="logicalHeight"/> DIPs.</summary>
    internal void ResizePipClientForAudit(int logicalWidth, int logicalHeight)
    {
        double scale = Shell.XamlRoot?.RasterizationScale ?? 1.0;
        int frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        int frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        int targetWidth = (int)Math.Round(logicalWidth * scale) + frameWidth;
        int targetHeight = (int)Math.Round(logicalHeight * scale) + frameHeight;
        AppWindow.Resize(new SizeInt32(targetWidth, targetHeight));
    }

    internal void StartVisualAudit(Aether.Core.Playback.Diagnostics.VisualAuditOptions options) =>
        _ = Shell.RunVisualAuditAsync(this, options);

    /// <summary>
    /// Moves and resizes the window to where it was left, on a monitor that is still connected, and maximises it
    /// again if it was. Call before the first <see cref="Window.Activate"/>.
    /// </summary>
    public void RestorePlacement(SavedWindow saved)
    {
        var areas = DisplayArea.FindAll();
        var workAreas = new WindowRect[areas.Count];
        for (int i = 0; i < workAreas.Length; i++)
        {
            workAreas[i] = ToWindowRect(areas[i].WorkArea);
        }
        WindowRect fitted = WindowPlacement.Fit(saved.Bounds, workAreas, ToWindowRect(DisplayArea.Primary.WorkArea));
        AppWindow.MoveAndResize(new RectInt32(fitted.X, fitted.Y, fitted.Width, fitted.Height));
        if (saved.IsMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
        _keepRestoredSize = true;
        _pipBounds = saved.PictureInPicture;
        TrackNormalBounds();
    }

    /// <summary>Brings the window to the front and restores it if minimised; for a file handed over by a second launch.</summary>
    public void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        AppWindow.Show();
        Activate();
        ForegroundWindow.Bring(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    private static WindowRect ToWindowRect(RectInt32 rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    // Minimised windows report an off-screen position and full screen is not the size the user chose, so those
    // states keep the last normal bounds.
    private void TrackNormalBounds()
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay)
        {
            // Mid-switch the overlay still has the presenter's default size, not the place it is about to take.
            if (!_pip.IsSwitching)
            {
                TrackPipBounds();
            }
            return;
        }
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }
        switch (presenter.State)
        {
            case OverlappedPresenterState.Restored:
                _maximized = false;
                _normalBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
                break;
            case OverlappedPresenterState.Maximized:
                _maximized = true;
                break;
        }
    }

    private void TrackPipBounds()
    {
        PointInt32 position = AppWindow.Position;
        SizeInt32 size = AppWindow.Size;
        // A minimised overlay sits far off-screen at -32000; that is not a place to come back to.
        if (position.X > -30000 && position.Y > -30000 && size.Width > 0 && size.Height > 0)
        {
            _pipBounds = new WindowRect(position.X, position.Y, size.Width, size.Height);
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Closing the overlay returns to the full window; playback carries on.
        if (_pip.CancelsClose)
        {
            args.Cancel = true;
            LeavePictureInPicture(toFullScreen: false);
            return;
        }
        if (!App.Settings.Current.RememberWindowSize || _normalBounds is not { } bounds)
        {
            return;
        }
        // The process is about to exit, so write now; the file is a few bytes and Save does not throw.
        App.WindowState.Save(new SavedWindow(ToWindowRect(bounds), _maximized, _pipBounds));
    }

    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    public event EventHandler? FullScreenChanged;

    public void SetFullScreen(bool fullScreen)
    {
        if (_pip.IsOn)
        {
            if (fullScreen)
            {
                LeavePictureInPicture(toFullScreen: true);
            }
            return;
        }
        if (fullScreen != IsFullScreen)
        {
            if (fullScreen)
            {
                Shell.PrepareForLetterboxTransition();
            }
            AppWindow.SetPresenter(fullScreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        }
    }

    public bool IsPictureInPicture => _pip.IsOn;

    public event EventHandler? PictureInPictureChanged;

    public void SetPictureInPicture(bool on)
    {
        if (on)
        {
            EnterPictureInPicture();
        }
        else
        {
            LeavePictureInPicture(toFullScreen: false);
        }
    }

    // Order matters (pass-8-pip-handover-spec.md): the work areas are read before the switch, because the overlay
    // presenter reported a different one in the 8.1 spike, and the aspect lock's minimum drops first, because it
    // answers WM_GETMINMAXINFO for every presenter and would hold the overlay at the full window's minimum.
    private void EnterPictureInPicture()
    {
        if (!_pip.TryBeginEnter(hasVideo: true, IsFullScreen))
        {
            return;
        }
        try
        {
            var areas = DisplayArea.FindAll();
            var workAreas = new WindowRect[areas.Count];
            for (int i = 0; i < workAreas.Length; i++)
            {
                workAreas[i] = ToWindowRect(areas[i].WorkArea);
            }
            WindowRect work = ToWindowRect(DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea);
            WindowRect primary = ToWindowRect(DisplayArea.Primary.WorkArea);
            double scale = Shell.XamlRoot?.RasterizationScale ?? 1;

            if (_aspectLock is not null)
            {
                _aspectLock.MinimumClientSize = (PipPlacement.MinWidth, PipPlacement.MinHeight);
            }
            Shell.PrepareForLetterboxTransition();
            AppWindow.SetPresenter(AppWindowPresenterKind.CompactOverlay);

            // Measured on the overlay itself: full screen has no frame, the overlay has the usual resize border.
            int frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
            int frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
            WindowRect placed = _pipBounds is { } saved
                ? PipPlacement.Remembered(saved, _videoAspect, scale, frameWidth, frameHeight, workAreas, primary)
                : PipPlacement.Initial(work, _videoAspect, scale, frameWidth, frameHeight);
            AppWindow.MoveAndResize(new RectInt32(placed.X, placed.Y, placed.Width, placed.Height));
        }
        finally
        {
            _pip.EndSwitch();
        }
        PictureInPictureChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LeavePictureInPicture(bool toFullScreen)
    {
        if (!_pip.TryBeginLeave(toFullScreen, out PictureInPictureReturn target))
        {
            return;
        }
        try
        {
            TrackPipBounds();
            // Windows restores the overlapped window's own size, place and maximised state.
            AppWindow.SetPresenter(target == PictureInPictureReturn.FullScreen
                ? AppWindowPresenterKind.FullScreen
                : AppWindowPresenterKind.Overlapped);
            // Only after the switch, so the overlay is never stretched to the full window's minimum on its way out.
            if (_aspectLock is not null)
            {
                _aspectLock.MinimumClientSize = (MinClientWidth, MinClientHeight);
            }
        }
        finally
        {
            _pip.EndSwitch();
        }
        PictureInPictureChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsAlwaysOnTop => App.Settings.Current.AlwaysOnTop;

    public event EventHandler? AlwaysOnTopChanged;

    public void ToggleAlwaysOnTop()
    {
        App.Settings.Set(SettingKeys.AlwaysOnTop, !IsAlwaysOnTop);
        _ = Task.Run(() =>
        {
            try
            {
                App.Settings.Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The choice still holds this session; it is saved with the next change.
            }
        });
    }

    // Raised off the UI thread when the Windows light/dark setting changes.
    private void OnSystemColoursChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(ApplyTheme);

    private void OnSettingsChanged(object? sender, SettingChangedEventArgs e)
    {
        if (e.Key is SettingKeys.Theme or SettingKeys.LookMode or SettingKeys.Accent)
        {
            DispatcherQueue.TryEnqueue(ApplyTheme);
        }
        else if (e.Key == SettingKeys.AlwaysOnTop)
        {
            DispatcherQueue.TryEnqueue(ApplyAlwaysOnTop);
        }
        else if (e.Key == SettingKeys.TransportBarControls)
        {
            DispatcherQueue.TryEnqueue(Shell.ApplyTransportBarLayout);
        }
    }

    private void ApplyAlwaysOnTop()
    {
        // Only the overlapped presenter can be topmost; full screen applies it again on the way back.
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.IsAlwaysOnTop != IsAlwaysOnTop)
        {
            presenter.IsAlwaysOnTop = IsAlwaysOnTop;
        }
        AlwaysOnTopChanged?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? TitleBarPointerMoved;

    private void OnNonClientPointerPressed(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        _pressedCaption = args.RegionKind;
        Shell.SetCaptionPointer(args.RegionKind, pressed: true);
    }

    // Windows runs the Minimize and Maximize regions itself but not Close, so a click on Close is closed here.
    private void OnNonClientPointerReleased(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        bool close = args.RegionKind == NonClientRegionKind.Close && _pressedCaption == NonClientRegionKind.Close;
        _pressedCaption = null;
        Shell.SetCaptionPointer(args.RegionKind, pressed: false);
        if (close)
        {
            Close();
        }
    }

    private void OnNonClientPointerMoved(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        Shell.SetCaptionPointer(args.RegionKind, pressed: false);
        // Repeats at the same point (as WinUI does for client moves) are not activity.
        if (args.Point == _lastNonClientPointer)
        {
            return;
        }
        _lastNonClientPointer = args.Point;
        TitleBarPointerMoved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The pale star on a dark taskbar, the graphite one on a light taskbar. The exe's own icon (Start, shortcuts)
    /// is always the pale one, since Windows gives unpackaged apps no per-theme icon there.
    /// </summary>
    private void ApplyTaskbarIcon()
    {
        bool lightTaskbar = IsLightTaskbar();
        bool? previous = _lastLightTaskbar;
        _lastLightTaskbar = lightTaskbar;
        // On initial dark-taskbar launch the exe's embedded Win32 icon is already AppIcon.ico, avoiding a disk read.
        if (previous is null && !lightTaskbar)
        {
            return;
        }
        if (previous != lightTaskbar)
        {
            AppWindow.SetIcon(lightTaskbar ? "Assets/AppIcon.light.ico" : "Assets/AppIcon.ico");
            _taskbarButtons?.SetLightTheme(lightTaskbar);
        }
    }

    private static bool IsLightTaskbar() => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "SystemUsesLightTheme", 0) is int value && value != 0;

    public event EventHandler<TaskbarCommand>? TaskbarCommandRequested;

    public event EventHandler<SmtcCommand>? MediaCommandRequested;

    public event EventHandler<TimeSpan>? MediaSeekRequested;

    public void SetMediaSession(in SmtcMetadata metadata, in SmtcButtonState buttons, in SmtcTimeline timeline)
    {
        if (_closed)
        {
            return;
        }
        if (_smtc is null)
        {
            if (!buttons.IsEnabled)
            {
                return; // stay uninitialized while idle on the Home screen
            }
            _smtc = WindowsSmtcBridge.TryCreate(
                WinRT.Interop.WindowNative.GetWindowHandle(this),
                DispatcherQueue,
                command => MediaCommandRequested?.Invoke(this, command),
                position => MediaSeekRequested?.Invoke(this, position));
        }
        _smtc?.Update(metadata, buttons, timeline);
    }

    public void SetMediaTimeline(in SmtcTimeline timeline) =>
        _smtc?.UpdateTimeline(timeline);

    private void OnTaskbarButton(TaskbarButton button) => TaskbarCommandRequested?.Invoke(this, button switch
    {
        TaskbarButton.Previous => TaskbarCommand.Previous,
        TaskbarButton.Next => TaskbarCommand.Next,
        _ => TaskbarCommand.PlayPause,
    });

    public void SetTaskbar(string? fileName, in TaskbarControls controls)
    {
        // The taskbar preview's title is the window title.
        string title = TaskbarControls.Title(AppStrings.Get("App_Name"), fileName);
        if (!string.Equals(Title, title, StringComparison.Ordinal))
        {
            Title = title;
        }
        if (_taskbarButtons is null)
        {
            if (controls.PlayPauseEnabled && !_closed)
            {
                EnsureWindowIntegrations();
            }
            if (_taskbarButtons is null)
            {
                return;
            }
        }
        (TaskbarGlyph glyph, string tip) = controls.PlayPause switch
        {
            PlayButtonAction.Pause => (TaskbarGlyph.Pause, _pauseTip ??= AppStrings.Get("Taskbar_Pause")),
            PlayButtonAction.Replay => (TaskbarGlyph.Play, _replayTip ??= AppStrings.Get("Taskbar_Replay")),
            _ => (TaskbarGlyph.Play, _playTip ??= AppStrings.Get("Taskbar_Play")),
        };
        _taskbarButtons.Update(controls.PreviousEnabled, glyph, tip, controls.PlayPauseEnabled, controls.NextEnabled);
    }

    private void ApplyTheme()
    {
        string theme = App.Settings.Current.Theme;
        string look = App.Settings.Current.LookMode;
        string accent = App.Settings.Current.Accent;
        ElementTheme actual = Shell.ActualTheme;
        if (string.Equals(_lastAppliedTheme, theme, StringComparison.Ordinal)
            && string.Equals(_lastAppliedLook, look, StringComparison.Ordinal)
            && string.Equals(_lastAppliedAccent, accent, StringComparison.Ordinal)
            && _lastAppliedActualTheme == actual)
        {
            return;
        }
        _lastAppliedTheme = theme;
        _lastAppliedLook = look;
        _lastAppliedAccent = accent;
        _lastAppliedActualTheme = actual;

        bool oled = ThemeModes.IsOled(theme);
        ElementTheme requested = theme switch
        {
            ThemeModes.Light => ElementTheme.Light,
            ThemeModes.Dark or ThemeModes.Oled => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        Shell.RequestedTheme = requested;
        bool isDark = oled || requested == ElementTheme.Dark || (requested == ElementTheme.Default && ThemeTokens.AppTheme == ElementTheme.Dark);
        WindowBorder.SetDarkMode(WinRT.Interop.WindowNative.GetWindowHandle(this), isDark);

        bool native = LookModes.IsNative(look);
        WindowBackdropMode backdrop = oled
            ? WindowBackdropMode.None
            : native ? WindowBackdropMode.Acrylic : WindowBackdropMode.MicaAlt;

        // Avoid any transparent/white intermediate frame on OLED transitions: raise the pure-black veil before
        // removing SystemBackdrop when entering OLED, and attach the new SystemBackdrop before dropping the veil
        // when leaving OLED.
        if (oled)
        {
            OledTheme.Apply(true);
            AccentTheme.Apply(accent);
            Shell.ApplyLookMode(native, oled: true);
            if (_backdropApplied != backdrop)
            {
                _backdropApplied = backdrop;
                SystemBackdrop = null;
            }
        }
        else
        {
            if (_backdropApplied != backdrop)
            {
                _backdropApplied = backdrop;
                SystemBackdrop = backdrop switch
                {
                    WindowBackdropMode.Acrylic => new DesktopAcrylicBackdrop(),
                    _ => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
                };
            }
            OledTheme.Apply(false);
            AccentTheme.Apply(accent);
            Shell.ApplyLookMode(native, oled: false);
        }
        if (_integrationsInitialized)
        {
            ApplyTaskbarIcon();
        }
        if (_overVideo || _integrationsInitialized)
        {
            ApplyBorder();
        }
    }

    private void ApplyBorder() =>
        WindowBorder.SetShown(
            WinRT.Interop.WindowNative.GetWindowHandle(this),
            shown: !_overVideo);

    /// <summary>
    /// Marks the page's caption buttons as the window's own, so Windows runs them, shows Snap Layouts over maximise and
    /// keeps them out of the drag region. Rectangles are in client pixels; unchanged ones are not sent again.
    /// Zero allocations on steady layout passes.
    /// </summary>
    private void OnShellLayoutUpdated(object? sender, object e) => UpdateCaptionRegions();

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateCaptionRegions();

    private void OnShellActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!_closed)
        {
            ApplyTheme();
        }
    }

    private void UpdateCaptionRegions()
    {
        if (_closed || _nonClient is null)
        {
            return;
        }
        double scale = Shell.XamlRoot?.RasterizationScale ?? 0;
        if (scale <= 0)
        {
            return;
        }
        try
        {
            for (int i = 0; i < CaptionKinds.Length; i++)
            {
                FrameworkElement? button = Shell.CaptionButton(CaptionKinds[i]);
                bool hasRect = button is not null;
                RectInt32 rect = hasRect
                    ? ToClientPixels(button!.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight)), scale)
                    : default;
                if (hasRect != _captionHasRect[i] || (hasRect && rect != _captionRects[i]))
                {
                    _captionHasRect[i] = hasRect;
                    _captionRects[i] = rect;
                    _captionRegions[i] = hasRect ? [rect] : [];
                    _nonClient.SetRegionRects(CaptionKinds[i], _captionRegions[i]);
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or System.Runtime.InteropServices.COMException)
        {
            // InputNonClientPointerSource closes before the final XAML teardown layout pass.
        }
    }

    private static RectInt32 ToClientPixels(Windows.Foundation.Rect bounds, double scale)
    {
        (int x, int y, int width, int height) = WindowGeometry.DipRectToClientPixels(bounds.X, bounds.Y, bounds.Width, bounds.Height, scale);
        return new RectInt32(x, y, width, height);
    }

    public void MinimizeWindow() => (AppWindow.Presenter as OverlappedPresenter)?.Minimize();

    public void ToggleMaximizeWindow()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                presenter.Restore();
            }
            else
            {
                presenter.Maximize();
            }
        }
    }

    public void FitToVideo(int videoWidth, int videoHeight)
    {
        if (_keepRestoredSize)
        {
            _keepRestoredSize = false;
            return;
        }
        if (videoWidth <= 0 || videoHeight <= 0
            || AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            return;
        }

        RectInt32 work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        SizeInt32 size = AppWindow.Size;
        SizeInt32 client = AppWindow.ClientSize;
        PointInt32 position = AppWindow.Position;
        int frameWidth = size.Width - client.Width;
        int frameHeight = size.Height - client.Height;
        double scale = Shell.XamlRoot?.RasterizationScale ?? 1;

        // Wide enough for both minimums at the video's aspect, so the window never opens below either.
        double minWidth = Math.Max(MinClientWidth, MinClientHeight * videoWidth / videoHeight);
        PixelRect workArea = new(work.X, work.Y, work.X + work.Width, work.Y + work.Height);
        (int clientWidth, int clientHeight) = WindowGeometry.FitClient(
            videoWidth, videoHeight, workArea, frameWidth, frameHeight,
            FitMaxWorkAreaFraction, (int)Math.Ceiling(minWidth * scale));
        int width = clientWidth + frameWidth;
        int height = clientHeight + frameHeight;
        (int x, int y) = WindowGeometry.Recentre(
            new PixelRect(position.X, position.Y, position.X + size.Width, position.Y + size.Height), width, height, workArea);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    public void SetVideoAspect(double aspect)
    {
        _videoAspect = aspect;
        if (_aspectLock is not null)
        {
            _aspectLock.AspectRatio = aspect;
        }
        ApplyBorder();
    }

    public void SetOverVideo(bool overVideo)
    {
        if (overVideo == _overVideo)
        {
            return;
        }
        _overVideo = overVideo;
        ApplyBorder();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange)
        {
            TrackNormalBounds();
            _displaySync?.OnWindowMoved();
            Shell.SetMaximized(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized });
        }
        if (args.DidPresenterChange)
        {
            ApplyAlwaysOnTop();
            FullScreenChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        Shell.OnWindowActivationChanged(args.WindowActivationState != WindowActivationState.Deactivated);
    }
}
