using Aether.Core.Playback;
using Aether.Core.Playback.Recents;
using Aether.Core.Playback.Resume;
using Aether.Core.Playback.Streams;
using Aether_App.Controls;
using Aether_App.Playback;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Aether_App;

/// <summary>
/// Home screen state presentation (idle, starting, opening, drag-over, engine/stream failures), compact height
/// layout, and the 3-card Recents grid with off-thread thumbnail loading. UI thread only.
/// </summary>
public sealed partial class MainPage
{
    private enum Tone
    {
        Neutral,
        Success,
        Warning,
    }

    private int _recentsVersion; // bumped to drop a missing-file check that a newer one replaced
    private CancellationTokenSource? _recentsThumbCts;
    private bool _recentsPanelWired;
    private bool _recentsSubscribed;
    private bool _recentsReleasedForPlayback;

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

    private async void EnsureRecentsSubscribedAndLoaded()
    {
        if (!_recentsSubscribed)
        {
            _recentsSubscribed = true;
            App.Recents.Changed += OnRecentsChanged;
            App.Resume.Changed += OnResumeChanged;
        }
        await App.EnsureRecentsLoadedAsync();
        if (!_isLoaded)
        {
            return;
        }
        if (App.Recents.Items.Count > 0)
        {
            await App.EnsureResumeLoadedAsync();
            if (_isLoaded && !HasVideo)
            {
                RefreshRecents();
            }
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
            _ = Task.Run(async () =>
            {
                await App.EnsureRecentsLoadedAsync().ConfigureAwait(false);
                App.Recents.Remove(location);
            });
        }
    }

    private void OnClearRecentsClick(object sender, RoutedEventArgs e) =>
        _ = Task.Run(async () =>
        {
            await App.EnsureRecentsLoadedAsync().ConfigureAwait(false);
            App.Recents.Clear();
        });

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
