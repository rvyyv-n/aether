using System.Runtime;
using System.Runtime.CompilerServices;
using Aether.Core.Interop.Mpv;
using Aether_App.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace Aether_App;

/// <summary>
/// The entry point, written out (DISABLE_XAML_GENERATED_MAIN) so a launch can be handed to a running Aether
/// before any window is created.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Only exact Velopack/Squirrel installer/updater hook arguments run before single-instance election,
        // and with auto-apply disabled so no unrecognized or caller-supplied argument can auto-apply over a live window.
        bool hasVelopackHookArg = HasExactVelopackHookArg(args);
        if (hasVelopackHookArg)
        {
            RunVelopackHooks(autoApplyOnStartup: false);
        }

        // Unpackaged WinUI 3 MRT Core and native dependency resolution require the base directory
        // to be the working directory when launched via shell verbs, shortcuts, or external paths.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        PerfLog.Mark("main_ms");

        // Background collections with the low-pause mode: a full blocking collection mid-playback would drop frames
        // (ADR-0003). The mode needs concurrent collection, which the project file keeps on.
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        PerfLog.WriteGcSettings();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!VisualAuditSession.IsActive && SingleInstance.TryHandOff())
        {
            return 0;
        }

        // On installed Velopack layouts (..\Update.exe present), register our shared live-instance handle strictly
        // under the per-install gate on EVERY launch that reaches Application.Start (including --veloapp-firstrun),
        // and run ordinary startup auto-apply ONLY when non-hook and zero other instances are currently alive.
        // Portable and dev builds skip loading Velopack.dll completely (0 ms cost).
        if (!VisualAuditSession.IsActive && HasInstalledUpdater())
        {
            Action? autoApply = hasVelopackHookArg ? null : () => RunVelopackHooks(autoApplyOnStartup: true);
            if (!SingleInstance.RunInstalledStartupAutoApply(autoApply))
            {
                SingleInstance.Release();
                PerfLog.Flush();
                return 1;
            }
        }

        App.PreloadStartupState();
        Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
        // Closing the window disposed the engine, whose teardown runs in the background; give it a moment to finish
        // so the process does not end with mpv's threads half stopped, but never hold up exit for long.
        MpvContext.WaitForDestroyedCores(2000);
        MainPage.WaitForLanServerStop(1000);
        SingleInstance.Release();
        PerfLog.Flush();
        return VisualAuditSession.ExitCode;
    }

    private static bool HasInstalledUpdater()
    {
        string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string? parent = Path.GetDirectoryName(baseDir);
        return !string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "Update.exe"));
    }

    private static bool HasExactVelopackHookArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--veloapp-install", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--veloapp-updated", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--veloapp-obsolete", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--veloapp-uninstall", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--veloapp-firstrun", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--squirrel-install", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--squirrel-updated", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--squirrel-obsolete", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--squirrel-uninstall", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--squirrel-firstrun", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunVelopackHooks(bool autoApplyOnStartup) =>
        VelopackApp.Build()
            .SetAutoApplyOnStartup(autoApplyOnStartup)
            .OnAfterInstallFastCallback(_ => ShellIntegration.RegisterForInstall())
            .OnAfterUpdateFastCallback(_ => ShellIntegration.Register(AppContext.BaseDirectory))
            .OnBeforeUninstallFastCallback(_ => ShellIntegration.RemoveForUninstall())
            .Run();
}
