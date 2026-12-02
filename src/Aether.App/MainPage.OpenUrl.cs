using Aether.Core.Interop.Rendering;
using Aether.Core.Playback;
using Aether.Core.Playback.Streams;
using Aether_App.Controls;
using Aether_App.Playback;
using Aether_App.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace Aether_App;

/// <summary>
/// Open URL dialog, yt-dlp stream resolution, stream failure actions, and on-demand yt-dlp installation.
/// UI thread only; yt-dlp subprocess calls run asynchronously via <see cref="IYtDlpStreamResolver"/>.
/// </summary>
public sealed partial class MainPage
{
    private sealed record StreamFailureState(StreamFailureReason Reason, string Title, string Subtitle, string Link);

    /// <summary>What a resolved link brings to <see cref="Open"/> beyond the stream address.</summary>
    /// <param name="Qualities">The sizes the quality picker lists; <paramref name="Quality"/> is the one playing.</param>
    private sealed record OpenedLink(
        string WebLink, string Title, IReadOnlyDictionary<string, string>? HttpHeaders, string? AudioUrl, IReadOnlyList<StreamChapter>? Chapters,
        IReadOnlyList<StreamSubtitle>? Subtitles, IReadOnlyList<QualityOption> Qualities, QualityOption Quality, bool IsLive = false,
        IReadOnlyList<StreamStoryboard>? Storyboards = null);

    private readonly OpenUrlFlow _openUrl = new(TimeProvider.System, streamingAvailable: true);
    private IYtDlpStreamResolver? _streamResolver;
    private IYtDlpStreamResolver StreamResolver => _streamResolver ??= new YtDlpStreamResolver();
    private CancellationTokenSource? _streamResolutionCts;
    private StreamFailureState? _streamFailure;
    private string? _failedStreamLink;
    private string? _currentWebLink;
    private string? _streamTitle;
    private DispatcherQueueTimer? _openUrlTimer;
    private bool _openUrlOverlayWired;
    private bool _streamProgressWired;

    private bool IsOpenUrlShown => _openUrl.Stage == OpenUrlStage.Editing;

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

    private void CancelStreamResolution()
    {
        _streamResolutionCts?.Cancel();
        _streamResolutionCts = null;
    }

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
        CancelStreamResolution();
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
        using var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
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
            ResolvedStream resolved = await StreamResolver.ResolveAsync(link, options, token);
            if (token.IsCancellationRequested || !_isLoaded)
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

            _recentInsertTask = Task.Run(async () =>
            {
                await App.EnsureRecentsLoadedAsync().ConfigureAwait(false);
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
            if (!token.IsCancellationRequested)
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

        StreamFailureKeys keys = StreamFailureMessages.For(reason);
        string title = AppStrings.Get(keys.TitleKey);
        string subtitle = keys.FallbackToDetail && !string.IsNullOrWhiteSpace(detail)
            ? detail
            : AppStrings.Get(keys.SubtitleKey);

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
}
