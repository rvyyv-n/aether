using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Aether.PvP.Review.Clipping;

public sealed record ClipResult(string OutputPath, long SizeBytes, TimeSpan Elapsed, VideoEncoder? EncoderUsed = null);

public sealed class ClipExportService : IDisposable
{
    private static readonly TimeSpan PreWarmTimeout = TimeSpan.FromSeconds(5);

    // Slightly under the exact ratio so the second try lands under the limit, not on it.
    private const double RetryRateMargin = 0.97;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _probeLock = new();
    private long _probeGeneration;
    private volatile string _ffmpegPath;
    private volatile bool _isFfmpegAvailable;
    private volatile bool _isFfmpegChecked;
    private volatile string? _ffmpegVersionLine;
    private readonly IProcessRunner _runner;
    private readonly IEncoderCache? _encoderCache;
    private IHardwareEncoderDetector? _detector;
    private string? _detectorPath;
    private readonly object _detectorLock = new();

    public ClipExportService(
        string ffmpegPath = "ffmpeg.exe",
        IProcessRunner? runner = null,
        IHardwareEncoderDetector? detector = null,
        IEncoderCache? encoderCache = null)
    {
        _ffmpegPath = ffmpegPath;
        _runner = runner ?? new SystemProcessRunner();
        _detector = detector;
        _encoderCache = encoderCache;
    }

    public bool IsFfmpegAvailable => _isFfmpegAvailable;
    public bool IsFfmpegChecked => _isFfmpegChecked;
    public string? FfmpegVersionLine => _ffmpegVersionLine;

    // Running the binary once pulls it into the OS file cache so the first real export doesn't
    // pay for a cold disk read or the first-run security scan.
    public async Task PreWarmAsync(string ffmpegPath = "ffmpeg.exe", CancellationToken ct = default)
    {
        long generation;
        lock (_probeLock)
        {
            generation = ++_probeGeneration;
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(_ffmpegPath, ffmpegPath, pathComparison))
            {
                _ffmpegPath = ffmpegPath;
                _isFfmpegAvailable = false;
                _isFfmpegChecked = false;
                _ffmpegVersionLine = null;
            }
        }

        ProcessJobObject? process;
        try
        {
            process = ProcessJobObject.Start(ffmpegPath, ["-version"]);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            PublishProbeResult(generation, available: false, versionLine: null, markChecked: true);
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
        {
            PublishProbeResult(generation, available: false, versionLine: null, markChecked: true);
            return;
        }
        catch (Win32Exception)
        {
            // Non-missing OS/job startup error: leave availability unlatched rather than reporting FFmpeg as missing.
            return;
        }

        using (process)
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task errors = process.StandardError.ReadToEndAsync();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            linked.CancelAfter(PreWarmTimeout);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                string stdout = await output.WaitAsync(linked.Token).ConfigureAwait(false);
                await errors.WaitAsync(linked.Token).ConfigureAwait(false);
                bool available = process.ExitCode == 0;
                string? versionLine = null;
                if (available)
                {
                    int nl = stdout.IndexOfAny(['\r', '\n']);
                    string firstLine = (nl >= 0 ? stdout[..nl] : stdout).Trim();
                    versionLine = firstLine.Length > 0 ? firstLine : null;
                }
                PublishProbeResult(generation, available, versionLine, markChecked: true);
            }
            catch (OperationCanceledException)
            {
                process.Terminate();
                try
                {
                    using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                Task observeOut = ObservePipeAsync(output);
                Task observeErr = ObservePipeAsync(errors);
                try
                {
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await Task.WhenAll(observeOut, observeErr).WaitAsync(drainCts.Token).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                PublishProbeResult(generation, available: false, versionLine: null, markChecked: !ct.IsCancellationRequested);
                if (ct.IsCancellationRequested) throw;
            }
        }
    }

    private void PublishProbeResult(long generation, bool available, string? versionLine, bool markChecked)
    {
        lock (_probeLock)
        {
            if (_probeGeneration != generation)
            {
                return; // Superseded by a newer probe (e.g. path change); do not publish stale state.
            }
            _isFfmpegAvailable = available;
            _ffmpegVersionLine = versionLine;
            if (markChecked)
            {
                _isFfmpegChecked = true;
            }
        }
    }

    // progress is only reported in Precise mode; a stream copy has nothing worth showing.
    public async Task<ClipResult> ExportAsync(
        ClipRequest request, CancellationToken ct = default, IProgress<ClipProgress>? progress = null)
    {
        Validate(request);
        Directory.CreateDirectory(request.DestinationDirectory);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;

        var stopwatch = Stopwatch.StartNew();
        if (request.Mode == ExportMode.Precise)
            return await ExportPreciseAsync(request, progress, stopwatch, token).ConfigureAwait(false);

        string outputPath = ReserveOutputPath(request);
        string tempPath = outputPath + ".part";

        IReadOnlyList<string> fastArgs = FfmpegArguments.Build(request, tempPath);

        bool committed = false;
        try
        {
            token.ThrowIfCancellationRequested();

            ProcessJobObject process;
            try
            {
                process = ProcessJobObject.Start(_ffmpegPath, fastArgs);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
            {
                _isFfmpegAvailable = false;
                throw new FileNotFoundException($"FFmpeg could not be started from '{_ffmpegPath}'.", _ffmpegPath, ex);
            }

            using (process)
            {
                Task drainOutput = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();

                try
                {
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                    await drainOutput.WaitAsync(token).ConfigureAwait(false);
                    string errors = await stderr.WaitAsync(token).ConfigureAwait(false);
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException($"FFmpeg stream copy failed with exit code {process.ExitCode}: {errors}");
                }
                catch (OperationCanceledException)
                {
                    process.Terminate();
                    // The .part can't be deleted while ffmpeg or a descendant still holds it open.
                    try
                    {
                        using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                    }
                    catch { /* best effort */ }
                    Task observeOut = ObservePipeAsync(drainOutput);
                    Task observeErr = ObservePipeAsync(stderr);
                    try
                    {
                        using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await Task.WhenAll(observeOut, observeErr).WaitAsync(drainCts.Token).ConfigureAwait(false);
                    }
                    catch { /* best effort */ }
                    throw;
                }
            }

            if (!HasContent(tempPath))
                throw new InvalidOperationException("FFmpeg finished without writing an output file.");

            // The final name was chosen before ffmpeg ran, so a clip made in the same second
            // gets its own name and the rename never overwrites an earlier export.
            File.Move(tempPath, outputPath, overwrite: false);
            committed = true;

            stopwatch.Stop();
            return new ClipResult(outputPath, new FileInfo(outputPath).Length, stopwatch.Elapsed);
        }
        finally
        {
            if (!committed) TryDelete(tempPath);
        }
    }

    private async Task<ClipResult> ExportPreciseAsync(
        ClipRequest request, IProgress<ClipProgress>? progress, Stopwatch stopwatch, CancellationToken token)
    {
        double duration = request.EndTimeSeconds - request.StartTimeSeconds;

        long? videoBitrate = null;
        if (request.TargetSizeBytes is { } target)
        {
            var plan = BitrateCalculator.Plan(target, duration);
            if (!plan.IsFeasible) throw new ClipTargetTooSmallException(plan.MinimumSizeBytes);
            videoBitrate = plan.VideoBitsPerSecond;
        }

        // The name is claimed before the slow encoder detection so a second export can't take it meanwhile.
        string outputPath = ReserveOutputPath(request, PreciseExtension(request.SourceFilePath));
        string tempPath = outputPath + ".part";

        bool committed = false;
        try
        {
            var detector = GetDetector();
            var ladder = Order(await detector.GetAvailableEncodersAsync(token).ConfigureAwait(false), request.PreferredEncoder);
            if (ladder.Count == 0)
                throw new InvalidOperationException("No H.264 encoder is available in this copy of FFmpeg.");

            string lastError = "";
            var failedEncoders = new List<VideoEncoder>();
            foreach (var encoder in ladder)
            {
                token.ThrowIfCancellationRequested();

                var outcome = await EncodeAsync(request, tempPath, encoder, videoBitrate, duration, progress, token).ConfigureAwait(false);

                if (outcome.ExitCode == 0 && HasContent(tempPath))
                {
                    if (request.TargetSizeBytes is { } limit && videoBitrate is { } rate)
                        await FitToLimitAsync(request, tempPath, encoder, rate, limit, duration, progress, token).ConfigureAwait(false);

                    // The final name was chosen before ffmpeg ran, so the rename never overwrites an earlier export.
                    File.Move(tempPath, outputPath, overwrite: false);
                    committed = true;

                    // A hardware encoder is only written off once a later one handled the same clip,
                    // so a bad clip or a full disk can't disable the graphics card for the session.
                    foreach (var failed in failedEncoders.Where(e => e != VideoEncoder.X264))
                        detector.ReportFailure(failed);

                    stopwatch.Stop();
                    return new ClipResult(outputPath, new FileInfo(outputPath).Length, stopwatch.Elapsed, encoder);
                }

                // A cancel can make ffmpeg exit non-zero; that is not the encoder's fault.
                token.ThrowIfCancellationRequested();

                // Drivers can pass the test encode and still fail on a real clip: skip to the next encoder.
                lastError = $"{encoder.FfmpegName()} exited with code {outcome.ExitCode}: {outcome.StandardError}";
                failedEncoders.Add(encoder);
                ResetReservation(tempPath);
            }

            throw new InvalidOperationException($"FFmpeg re-encode failed with every available encoder. Last error: {lastError}");
        }
        finally
        {
            if (!committed) TryDelete(tempPath);
        }
    }

    private async Task<ProcessOutcome> EncodeAsync(
        ClipRequest request, string tempPath, VideoEncoder encoder, long? videoBitrate, double duration,
        IProgress<ClipProgress>? progress, CancellationToken token)
    {
        var parser = new FfmpegProgressParser(duration);
        return await _runner.RunAsync(
            _ffmpegPath,
            ReEncodeArgumentsBuilder.Build(request, tempPath, encoder, videoBitrate),
            reader => parser.ReadAsync(reader, progress, token),
            token).ConfigureAwait(false);
    }

    // Encoders and containers overshoot the requested rate, so a finished file can still exceed the
    // limit. One retry at a rate scaled by how far it overshot; after that the export fails.
    private async Task FitToLimitAsync(
        ClipRequest request, string tempPath, VideoEncoder encoder, long videoBitrate, long limit, double duration,
        IProgress<ClipProgress>? progress, CancellationToken token)
    {
        long actual = new FileInfo(tempPath).Length;
        if (actual <= limit) return;

        long lowerRate = (long)Math.Floor(videoBitrate * (double)limit / actual * RetryRateMargin);
        if (lowerRate < BitrateCalculator.MinimumVideoBitsPerSecond)
            throw new ClipTargetTooSmallException(BitrateCalculator.Plan(limit, duration).MinimumSizeBytes);

        var outcome = await EncodeAsync(request, tempPath, encoder, lowerRate, duration, progress, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (outcome.ExitCode != 0 || !HasContent(tempPath))
            throw new InvalidOperationException(
                $"FFmpeg failed while re-encoding to fit the size limit ({encoder.FfmpegName()} exited with code {outcome.ExitCode}): {outcome.StandardError}");

        actual = new FileInfo(tempPath).Length;
        if (actual > limit)
            throw new InvalidOperationException(
                $"The clip came out at {actual / 1024.0 / 1024.0:F1} MB, over the {limit / 1024.0 / 1024.0:F1} MB limit even after a second try. Choose a larger limit or a shorter clip.");
    }

    private IHardwareEncoderDetector GetDetector()
    {
        // The path can change in PreWarmAsync, and a detector caches results for one binary.
        // The lock lets concurrent exports share one detection instead of each probing.
        lock (_detectorLock)
        {
            string path = _ffmpegPath;
            if (_detector is null || (_detectorPath is not null && _detectorPath != path))
            {
                _detector = new FfmpegEncoderDetector(_runner, path, cache: _encoderCache);
                _detectorPath = path;
            }
            return _detector;
        }
    }

    // The preferred encoder goes first when it is usable; the rest keep the ladder order as fallbacks.
    public static List<VideoEncoder> Order(IReadOnlyList<VideoEncoder> available, VideoEncoder? preferred) =>
        preferred is { } p && available.Contains(p)
            ? [p, .. available.Where(e => e != p)]
            : [.. available];

    // H.264 and AAC go in MP4 or MKV; a WebM or MOV source can't carry them as it is.
    internal static string PreciseExtension(string sourcePath) =>
        Path.GetExtension(sourcePath).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? ".mkv" : ".mp4";

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    internal static void Validate(ClipRequest request)
    {
        if (!File.Exists(request.SourceFilePath))
            throw new FileNotFoundException("Source video file not found", request.SourceFilePath);

        if (request.StartTimeSeconds < 0)
            throw new ArgumentException("Start timestamp must not be negative.");

        if (request.EndTimeSeconds <= request.StartTimeSeconds)
            throw new ArgumentException("End timestamp must be strictly greater than start timestamp.");
    }

    // The .part file is created here, not just the name picked: CreateNew fails if another export got
    // there first, so two exports in the same second can never share a file.
    internal static string ReserveOutputPath(ClipRequest request, string? extension = null)
    {
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        extension ??= Path.GetExtension(request.SourceFilePath);
        string baseName = $"{request.ClipNamePrefix}_{timestamp}";

        for (int i = 0; ; i++)
        {
            string candidate = Path.Combine(request.DestinationDirectory, i == 0 ? baseName + extension : $"{baseName}_{i}{extension}");
            if (File.Exists(candidate)) continue;
            try
            {
                new FileStream(candidate + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate + ".part"))
            {
                // Taken by another export.
            }
        }
    }

    // ffmpeg writes over the reserved .part, so an empty one means it never wrote anything.
    private static bool HasContent(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    // Emptying instead of deleting keeps the name reserved while the next encoder runs.
    private static void ResetReservation(string path)
    {
        try { new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None).Dispose(); } catch { /* best effort */ }
    }

    private static async Task ObservePipeAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { /* pipe closed on cancel */ }
    }

    private static void TryDelete(string path)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 3)
            {
                Thread.Sleep(20);
            }
            catch
            {
                return;
            }
        }
    }
}
