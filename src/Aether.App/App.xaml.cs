using Aether.Core.Playback;
using Aether.Core.Playback.Clips;
using Aether.Core.Playback.Recents;
using Aether.Core.Playback.Resume;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Windowing;
using Aether.PvP.Review.Clipping;
using Aether_App.Input;
using Aether_App.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Aether_App;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    // Bounded grace period if startup settings/window I/O is still in flight when the window is ready to show.
    private static readonly TimeSpan RestoreWait = TimeSpan.FromMilliseconds(25);

    private static readonly object RedirectGate = new();
    private static MainWindow? s_window;
    private static DispatcherQueue? s_queue;
    private static string? s_earlyPath; // a file handed over before the window existed
    private static bool s_earlyActivation;
    private static Task s_startupLoad = Task.CompletedTask;
    private static int s_startupPreloaded;
    private static bool? s_mpvBinaryPresent;
    private static int s_recentsLoadStarted;
    private static int s_resumeLoadStarted;
    private static int s_clipsLoadStarted;
    private static bool s_xamlControlsLoaded;
    private static bool s_playerStylesLoaded;
    private static bool s_settingsControlsLoaded;

    private static readonly Lazy<SettingsStore> s_settings = new(() => new SettingsStore(CreateStorage(FileSettingsStorage.DefaultPath())));
    private static readonly Lazy<ShortcutSettings> s_shortcuts = new(() => new ShortcutSettings(Settings));
    private static readonly Lazy<RecentsStore> s_recents = new(() => new RecentsStore(CreateStorage(RecentsStore.DefaultPath())));
    private static readonly Lazy<ResumeStore> s_resume = new(() => new ResumeStore(CreateStorage(ResumeStore.DefaultPath())));
    private static readonly Lazy<ClipShelf> s_clips = new(() => new ClipShelf(CreateStorage(ClipShelf.DefaultPath())));
    private static readonly Lazy<WindowStateStore> s_windowState = new(() => new WindowStateStore(CreateStorage(WindowStateStore.DefaultPath())));
    private static readonly Lazy<ClipExportService> s_clipExport = new(() => new ClipExportService(encoderCache: new FileEncoderCache(FileEncoderCache.DefaultPath())));

    private Window? _window;

    /// <summary>The main window's display refresh rate for the playback engine; null before the window exists.</summary>
    internal static DisplayRefreshSync? DisplaySync => s_window?.DisplaySync;

    /// <summary>The active playback session on the main window, or null before the engine starts.</summary>
    internal static Aether_App.Playback.PlayerSession? Session => s_window?.Session;

    private static ISettingsStorage CreateStorage(string defaultPath) =>
        VisualAuditSession.IsActive || PerfLog.UseDefaultSettings
            ? new InMemorySettingsStorage()
            : new FileSettingsStorage(defaultPath);

    /// <summary>The single settings instance. Loaded off the UI thread at launch; holds defaults until then.</summary>
    public static SettingsStore Settings => s_settings.Value;

    /// <summary>The configurable shortcut keys, kept in <see cref="Settings"/>. Constructed on first access.</summary>
    public static ShortcutSettings Shortcuts => s_shortcuts.Value;

    /// <summary>Completes once saved settings (and saved window bounds, when enabled) are read.</summary>
    public static Task SettingsLoaded => s_startupLoad;

    /// <summary>Recently opened files for the empty state. Constructed and loaded off the startup critical path.</summary>
    public static RecentsStore Recents => s_recents.Value;

    /// <summary>Where each file was left, for Resume playback. Constructed and loaded lazily on demand.</summary>
    public static ResumeStore Resume => s_resume.Value;

    /// <summary>Exported clips for the clip drawer. Constructed and loaded lazily when clip features are used.</summary>
    public static ClipShelf Clips => s_clips.Value;

    /// <summary>Where the main window was left, for Remember window size.</summary>
    public static WindowStateStore WindowState => s_windowState.Value;

    /// <summary>Lossless clip export through FFmpeg, constructed lazily when the clip drawer first needs it.</summary>
    public static ClipExportService ClipExport => s_clipExport.Value;

    internal static bool IsShortcutsCreated => s_shortcuts.IsValueCreated;
    internal static bool IsRecentsCreated => s_recents.IsValueCreated;
    internal static bool IsResumeCreated => s_resume.IsValueCreated;
    internal static bool IsClipsCreated => s_clips.IsValueCreated;
    internal static bool IsMpvBinaryPresent => s_mpvBinaryPresent ??= Aether.Core.Interop.NativeLibraries.IsMpvBinaryPresent();

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
        PerfLog.Mark("app_ctor_ms");
    }

    /// <summary>
    /// Starts loading settings and (when RememberWindowSize is enabled) saved window bounds on one
    /// background task before XAML initializes, without touching non-critical stores or Aether.PvP.Review.
    /// </summary>
    internal static void PreloadStartupState()
    {
        if (Interlocked.Exchange(ref s_startupPreloaded, 1) == 0)
        {
            s_startupLoad = Task.Run(() =>
            {
                s_mpvBinaryPresent = Aether.Core.Interop.NativeLibraries.IsMpvBinaryPresent();
                Settings.Load();
                if (Settings.Current.RememberWindowSize)
                {
                    WindowState.Load();
                }
            });
        }
    }

    /// <summary>Starts loading recents (and resume progress bars if recents exist) off the UI thread once.</summary>
    internal static void EnsureRecentsLoaded()
    {
        if (Interlocked.Exchange(ref s_recentsLoadStarted, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                Recents.Load();
                if (Recents.Items.Count > 0)
                {
                    EnsureResumeLoadedSync();
                }
            });
        }
    }

    /// <summary>Loads saved resume positions once (tiny JSON file); safe to call on any thread.</summary>
    internal static void EnsureResumeLoadedSync()
    {
        if (Interlocked.Exchange(ref s_resumeLoadStarted, 1) == 0)
        {
            Resume.Load();
        }
    }

    /// <summary>Starts loading saved clip shelf entries on a background thread once.</summary>
    internal static void EnsureClipsLoaded()
    {
        if (Interlocked.Exchange(ref s_clipsLoadStarted, 1) == 0)
        {
            _ = Task.Run(() => Clips.Load());
        }
    }

    /// <summary>
    /// Lazily inserts WinUI's <c>XamlControlsResources</c> at index 0 (below <c>DesignTokens.xaml</c> so Aether's
    /// overrides retain precedence) before any Fluent control surface (playback bar, menus, progress indicators,
    /// overlays, or Settings) realizes.
    /// </summary>
    internal static void EnsureXamlControlsLoaded()
    {
        if (s_xamlControlsLoaded)
        {
            return;
        }
        s_xamlControlsLoaded = true;
        Current.Resources.MergedDictionaries.Insert(0, new Microsoft.UI.Xaml.Controls.XamlControlsResources());
    }

    /// <summary>Lazily merges <c>PlayerControls.xaml</c> before any playback, menu, rail, or overlay surface realizes.</summary>
    internal static void EnsurePlayerStylesLoaded()
    {
        EnsureXamlControlsLoaded();
        if (s_playerStylesLoaded)
        {
            return;
        }
        s_playerStylesLoaded = true;
        Current.Resources.MergedDictionaries.Add(
            new ResourceDictionary { Source = new Uri("ms-appx:///Theme/PlayerControls.xaml") });
    }

    /// <summary>Lazily merges <c>SettingsControls.xaml</c> before any Settings or control-heavy deferred overlay realizes.</summary>
    internal static void EnsureSettingsControlsLoaded()
    {
        EnsurePlayerStylesLoaded();
        if (s_settingsControlsLoaded)
        {
            return;
        }
        s_settingsControlsLoaded = true;
        Current.Resources.MergedDictionaries.Add(
            new ResourceDictionary { Source = new Uri("ms-appx:///Theme/SettingsControls.xaml") });
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (VisualAuditSession.Current is { } audit)
        {
            Settings.Set(SettingKeys.TourSeen, true);
            Settings.Set(SettingKeys.RememberWindowSize, false);
            Settings.Set(SettingKeys.Theme, ThemeModes.Dark);
            Settings.Set(SettingKeys.LookMode, LookModes.Aether);
            var auditWindow = new MainWindow();
            _window = auditWindow;
            lock (RedirectGate)
            {
                s_window = auditWindow;
                s_queue = auditWindow.DispatcherQueue;
            }
            auditWindow.Activate();
            auditWindow.StartVisualAudit(audit);
            return;
        }

        if (PerfLog.UseDefaultSettings)
        {
            Settings.Set(SettingKeys.TourSeen, true);
            Settings.Set(SettingKeys.RememberWindowSize, false);
            if (!string.IsNullOrEmpty(PerfLog.HwdecOverride))
            {
                Settings.Set(SettingKeys.HardwareDecoding, PerfLog.HwdecOverride);
            }
            if (!string.IsNullOrEmpty(PerfLog.PresetOverride))
            {
                Settings.Set(SettingKeys.QualityPreset, PerfLog.PresetOverride);
            }
            if (!string.IsNullOrEmpty(PerfLog.CustomMpvOverride))
            {
                Settings.Set(SettingKeys.CustomMpvOptions, PerfLog.CustomMpvOverride.Replace(';', '\n'));
            }
        }

        PreloadStartupState();
        WaitForStartupState();
        var window = new MainWindow();
        PerfLog.Mark("window_created_ms");
        _window = window;
        RestorePlacement(window);
        PerfLog.Mark("placement_ms");

        string? launchPath = LaunchPath(args);
        lock (RedirectGate)
        {
            s_window = window;
            s_queue = window.DispatcherQueue;
            if (s_earlyActivation)
            {
                launchPath = s_earlyPath ?? launchPath;
                s_earlyPath = null;
                s_earlyActivation = false;
            }
        }
        if (launchPath is { } path)
        {
            window.OpenWhenReady(path);
        }
        window.Activate();
    }

    // Fast-path: when preload already finished (normal case), returns immediately with zero waits or allocations.
    // Waiting before MainWindow creation ensures saved Theme/LookMode apply on frame 0 with zero cold-launch flash.
    private static bool WaitForStartupState()
    {
        Task load = s_startupLoad;
        return load.IsCompletedSuccessfully || load.Wait(RestoreWait);
    }

    private static void RestorePlacement(MainWindow window)
    {
        if (WaitForStartupState()
            && Settings.Current.RememberWindowSize
            && WindowState.Saved is { } saved)
        {
            window.RestorePlacement(saved);
        }
    }

    /// <summary>
    /// Any thread: another launch was handed to this window (Open in the running window). Opens its file, if it
    /// has one, and brings the window to the front.
    /// </summary>
    public static void OnRedirectedActivation(AppActivationArguments arguments)
    {
        string? path = LaunchPath(arguments);
        lock (RedirectGate)
        {
            if (s_window is not { } window || s_queue is not { } queue)
            {
                s_earlyPath = path;
                s_earlyActivation = true;
                return;
            }
            queue.TryEnqueue(() =>
            {
                if (path is not null)
                {
                    window.OpenWhenReady(path);
                }
                window.BringToFront();
            });
        }
    }

    /// <summary>Any thread: runs <paramref name="action"/> on the UI thread; dropped if the window is gone.</summary>
    public static void RunOnUi(Action action) => s_queue?.TryEnqueue(() => action());

    /// <summary>UI thread: starts the playback engine again with the current settings, keeping the open file.</summary>
    public static void RestartEngine() => s_window?.RestartEngine();

    /// <summary>UI thread: closes Settings and shows the first-run tour again (Settings › About).</summary>
    public static void ShowTour() => s_window?.ShowTour();

    private static string? LaunchPath(AppActivationArguments arguments)
    {
        try
        {
            return arguments.Data switch
            {
                Windows.ApplicationModel.Activation.IFileActivatedEventArgs files =>
                    LaunchArguments.FirstMediaPath(files.Files.Select(f => f.Path)),
                Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch =>
                    LaunchArguments.FirstMediaPath(LaunchArguments.Split(launch.Arguments)),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The media file the app was started with: a file activation (double-click) or a command-line argument.</summary>
    private static string? LaunchPath(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // Fast path for unpackaged launches (ADR-0017): check direct args/command line before touching WinRT AppLifecycle.
        string[] cmdArgs = Environment.GetCommandLineArgs();
        string? direct = LaunchArguments.FirstMediaPath(LaunchArguments.Split(args.Arguments))
            ?? LaunchArguments.FirstMediaPath(cmdArgs.Skip(1));
        if (direct is not null)
        {
            return direct;
        }
        if (string.IsNullOrWhiteSpace(args.Arguments) && cmdArgs.Length <= 1)
        {
            return null;
        }
        return TryGetFileActivationPath();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string? TryGetFileActivationPath()
    {
        try
        {
            if (Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs() is
                { Kind: Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File, Data: Windows.ApplicationModel.Activation.IFileActivatedEventArgs files })
            {
                return LaunchArguments.FirstMediaPath(files.Files.Select(f => f.Path));
            }
        }
        catch (Exception)
        {
            // Ignore when AppLifecycle activation info is unavailable.
        }
        return null;
    }
}
