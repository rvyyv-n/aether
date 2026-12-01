using System.Globalization;
using Aether.Core.Interop;
using Aether.Core.Interop.DirectX;
using Aether.Core.Interop.Mpv;
using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether.Core.Playback.Settings;
using Aether.Core.Playback.Tracks;
using Aether_App.Controls;
using Aether_App.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace Aether_App;

/// <summary>
/// Engine startup, restart with playback carry-over, failure details, diagnostics panel, and session performance
/// totals. Engine creation runs off the UI thread via <see cref="EngineStartup"/>; UI updates stay on the UI thread.
/// </summary>
public sealed partial class MainPage
{
    private enum StartupPhase
    {
        Starting,
        Ready,
        MissingBinary,
        Failed,
    }

    /// <summary>Where playback was when the engine restarted. <see cref="Position"/> is null while the file was still loading.</summary>
    private sealed record PlaybackCarryOver(
        string? Path, double? Position, bool Paused, double Volume, double Speed, bool Looping, TrackChoices? Tracks, string? OriginalWebLink = null);

    private PlayerSession? _session;
    private StartupPhase _startup = StartupPhase.Starting;
    private string? _startupError;
    private int _startupVersion; // bumped to abandon a startup still in flight
    private PlaybackCarryOver? _carryOver; // what an engine restart puts back once the new engine is up
    private DispatcherQueueTimer? _copiedTimer;
    private bool _engineStartRequested;
    private bool _diagnosticsShown;

    public PlayerSession? Session => _session;

    private bool IsEngineAvailable => _session is not null || _startup == StartupPhase.Ready;

    // The loader also tries mpv-2.dll, but the failure names the file the installer ships.
    private static string LibraryPath =>
        Path.Combine(NativeLibraries.SearchDirectory ?? AppContext.BaseDirectory, "libmpv-2.dll");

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
                if (double.TryParse(ctx.GetPropertyString("demuxer-cache-state/fw-bytes"), NumberStyles.Float, CultureInfo.InvariantCulture, out double fwBytes)
                    && fwBytes >= 0)
                {
                    double totalBytes = fwBytes;
                    if (double.TryParse(ctx.GetPropertyString("demuxer-cache-state/total-bytes"), NumberStyles.Float, CultureInfo.InvariantCulture, out double tot)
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

    private void StartEngineIfNeeded()
    {
        if (_session is null && !_engineStartRequested)
        {
            _engineStartRequested = true;
            StartEngine();
        }
    }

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
                    result.Engine?.Dispose();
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
}
