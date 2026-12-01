<#
.SYNOPSIS
    Measures Aether phase-level cold start, idle/playback memory, and steady-state GPU frame-time percentiles.

.DESCRIPTION
    Starts Aether several times with the AETHER_PERF_LOG environment variable set, so the app writes its own timings to a
    file, then closes it the normal way. Nothing in your settings changes. Close every Aether window before running it.

    Cold start: phase-level timings from process start through Main, App ctor, MainWindow creation, placement restore,
    and first rendered frame (first_frame_ms / window_shown_ms), plus startup and settled idle working-set / private RAM.
    The first run is usually slower (cold disk cache), so the median of the remaining warm runs is the number to judge.

    Playback (only with -Video): plays the video for -Seconds, then reports dropped frames, frame #1 cold GPU init vs
    steady-state GPU frame-time percentiles (avg, p50, p95, p99, max, spikes >16 ms / >20 ms), backdrop blur pass cost,
    memory footprint (WS, peak WS, private), and garbage collector pauses.

.EXAMPLE
    .\tools\measure-performance.ps1 -Video "D:\Videos\clip-120fps.mp4"
#>
param(
    # Aether.App.exe to measure. Defaults to the installed copy, then the portable build in dist.
    [string]$Exe,
    # A video to play for the dropped-frame and GPU percentile check. Leave out to measure start-up and idle memory only.
    [string]$Video,
    [int]$Runs = 5,
    [int]$Seconds = 30,
    # Isolate benchmark settings in memory (never reads or modifies %LOCALAPPDATA%\Aether\settings.json).
    [switch]$DefaultSettings,
    # Optional video.hwdec override when -DefaultSettings is set (e.g. d3d11va, auto-safe, no).
    [string]$Hwdec
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$inv = [Globalization.CultureInfo]::InvariantCulture

if (-not $Exe) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'AetherPlayer\current\Aether.App.exe'),
        (Join-Path $repo 'dist\Aether-portable\Aether.App.exe')
    )
    $Exe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $Exe) {
        throw 'No Aether build found. Install Aether, run tools\package-standalone.ps1, or pass -Exe <path to Aether.App.exe>.'
    }
}
if (-not (Test-Path $Exe)) { throw "Not found: $Exe" }
if ($Video -and -not (Test-Path $Video)) { throw "Video not found: $Video" }
if (Get-Process Aether.App -ErrorAction SilentlyContinue) {
    throw 'Aether is already running. Close it first: a second launch would hand over to the open window and measure nothing.'
}

function Read-Log([string]$path) {
    $values = @{}
    if (Test-Path $path) {
        foreach ($line in Get-Content $path) {
            $key, $value = $line -split '=', 2
            if ($key -and -not $values.ContainsKey($key)) { $values[$key] = $value }
        }
    }
    return $values
}

function Parse-Double([hashtable]$map, [string]$key) {
    if (-not $map.ContainsKey($key)) { return $null }
    $raw = $map[$key]
    if ([string]::IsNullOrWhiteSpace($raw) -or $raw -eq 'n/a') { return $null }
    $parsed = 0.0
    if ([double]::TryParse($raw, [Globalization.NumberStyles]::Float, $inv, [ref]$parsed)) {
        return $parsed
    }
    return $null
}

function Get-WarmMedian([double[]]$values) {
    if (-not $values -or $values.Count -eq 0) { return $null }
    $warm = if ($values.Count -gt 1) { @($values | Select-Object -Skip 1) } else { $values }
    $sorted = @($warm | Sort-Object)
    $count = $sorted.Count
    $mid = [int][Math]::Floor($count / 2)
    if (($count % 2) -eq 1) {
        return $sorted[$mid]
    }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2.0
}

function Format-Val($value, [string]$fmt = 'F1', [string]$suffix = '') {
    if ($null -eq $value) { return 'n/a' }
    return ([double]$value).ToString($fmt, $inv) + $suffix
}

function Invoke-Aether([string[]]$arguments, [string]$waitFor, [int]$holdSeconds) {
    $log = Join-Path ([IO.Path]::GetTempPath()) ("aether-perf-" + [guid]::NewGuid().ToString('N') + '.log')
    $env:AETHER_PERF_LOG = $log
    if ($DefaultSettings) { $env:AETHER_PERF_DEFAULT_SETTINGS = '1' }
    if ($DefaultSettings -and $Hwdec) { $env:AETHER_PERF_HWDEC = $Hwdec }
    try {
        $process = if ($arguments) { Start-Process -FilePath $Exe -ArgumentList $arguments -PassThru } else { Start-Process -FilePath $Exe -PassThru }
    }
    finally {
        Remove-Item Env:AETHER_PERF_LOG -ErrorAction SilentlyContinue
        Remove-Item Env:AETHER_PERF_DEFAULT_SETTINGS -ErrorAction SilentlyContinue
        Remove-Item Env:AETHER_PERF_HWDEC -ErrorAction SilentlyContinue
    }

    $deadline = (Get-Date).AddSeconds(30)
    while (-not (Read-Log $log).ContainsKey($waitFor)) {
        if ((Get-Date) -gt $deadline -or $process.HasExited) { break }
        Start-Sleep -Milliseconds 50
    }
    if ($holdSeconds -gt 0) { Start-Sleep -Seconds $holdSeconds }

    # A normal close, so the app writes its session totals on the way out.
    $process.Refresh()
    [void]$process.CloseMainWindow()
    if (-not $process.WaitForExit(10000)) {
        Stop-Process -Id $process.Id -Force
    }
    Start-Sleep -Milliseconds 300
    $values = Read-Log $log
    Remove-Item $log -ErrorAction SilentlyContinue
    return $values
}

Write-Host "Measuring $Exe"
Write-Host ''
Write-Host "Cold start ($Runs runs, no video)"

$mainList = @()
$appCtorList = @()
$windowCreatedList = @()
$placementList = @()
$firstFrameList = @()
$shownList = @()
$startupWsList = @()
$startupPrivList = @()
$idleWsList = @()
$idlePeakWsList = @()
$idlePrivList = @()

for ($i = 1; $i -le $Runs; $i++) {
    $run = Invoke-Aether @() 'window_shown_ms' 1
    $shown = Parse-Double $run 'window_shown_ms'
    if ($null -eq $shown) {
        Write-Host "  run $i : no timing written (the window did not appear within 30 s)"
        continue
    }

    $main = Parse-Double $run 'main_ms'
    $appCtor = Parse-Double $run 'app_ctor_ms'
    $winCreated = Parse-Double $run 'window_created_ms'
    $placement = Parse-Double $run 'placement_ms'
    $firstFrame = Parse-Double $run 'first_frame_ms'
    if ($null -eq $firstFrame) { $firstFrame = $shown }

    $startupWs = Parse-Double $run 'startup_working_set_mb'
    $startupPriv = Parse-Double $run 'startup_private_mb'
    $idleWs = Parse-Double $run 'working_set_mb'
    $idlePeakWs = Parse-Double $run 'peak_working_set_mb'
    $idlePriv = Parse-Double $run 'private_mb'

    $shownList += $shown
    $firstFrameList += $firstFrame
    if ($null -ne $main) { $mainList += $main }
    if ($null -ne $appCtor) { $appCtorList += $appCtor }
    if ($null -ne $winCreated) { $windowCreatedList += $winCreated }
    if ($null -ne $placement) { $placementList += $placement }
    if ($null -ne $startupWs) { $startupWsList += $startupWs }
    if ($null -ne $startupPriv) { $startupPrivList += $startupPriv }
    if ($null -ne $idleWs) { $idleWsList += $idleWs }
    if ($null -ne $idlePeakWs) { $idlePeakWsList += $idlePeakWs }
    if ($null -ne $idlePriv) { $idlePrivList += $idlePriv }

    $note = if ($i -eq 1) { '  (cold disk cache)' } else { '' }
    Write-Host ("  run {0}: first_frame={1} ms | main={2}, app_ctor={3}, win={4}, place={5}{6}" -f `
        $i,
        (Format-Val $firstFrame 'F1'),
        (Format-Val $main 'F1'),
        (Format-Val $appCtor 'F1'),
        (Format-Val $winCreated 'F1'),
        (Format-Val $placement 'F1'),
        $note)
    Write-Host ("         mem: startup WS {0} / Priv {1} MB | idle WS {2} (peak {3}) / Priv {4} MB" -f `
        (Format-Val $startupWs 'F1'),
        (Format-Val $startupPriv 'F1'),
        (Format-Val $idleWs 'F1'),
        (Format-Val $idlePeakWs 'F1'),
        (Format-Val $idlePriv 'F1'))
    if ($i -eq 1) {
        Write-Host ("         collector: server={0}, latency mode={1}" -f $run['gc_server'], $run['gc_latency_mode'])
    }
}

$medianShown = Get-WarmMedian $shownList
if ($null -ne $medianShown) {
    $medMain = Get-WarmMedian $mainList
    $medAppCtor = Get-WarmMedian $appCtorList
    $medWinCreated = Get-WarmMedian $windowCreatedList
    $medPlacement = Get-WarmMedian $placementList
    $medFirstFrame = Get-WarmMedian $firstFrameList
    $medStartupWs = Get-WarmMedian $startupWsList
    $medStartupPriv = Get-WarmMedian $startupPrivList
    $medIdleWs = Get-WarmMedian $idleWsList
    $medIdlePeakWs = Get-WarmMedian $idlePeakWsList
    $medIdlePriv = Get-WarmMedian $idlePrivList

    $verdict = if ($medianShown -lt 260) { 'meets v1.2 ReadyToRun target (<260 ms)' }
               elseif ($medianShown -lt 390) { 'meets v1.2 JIT target (<390 ms; above 260 ms ReadyToRun target)' }
               else { 'SLOWER than v1.2 targets (<260 ms R2R / <390 ms JIT)' }

    Write-Host ''
    Write-Host ("  warm median window_shown_ms / first_frame_ms: {0} ms - {1}" -f (Format-Val $medianShown 'F1'), $verdict)
    Write-Host ("    phases (cumulative): main={0} ms -> app_ctor={1} ms -> window_created={2} ms -> placement={3} ms -> first_frame={4} ms" -f `
        (Format-Val $medMain 'F1'),
        (Format-Val $medAppCtor 'F1'),
        (Format-Val $medWinCreated 'F1'),
        (Format-Val $medPlacement 'F1'),
        (Format-Val $medFirstFrame 'F1'))
    if ($null -ne $medMain -and $null -ne $medAppCtor -and $null -ne $medWinCreated -and $null -ne $medPlacement -and $null -ne $medFirstFrame) {
        Write-Host ("    phase deltas:        pre-main={0} ms | app_ctor=+{1} ms | window=+{2} ms | placement=+{3} ms | first_frame=+{4} ms" -f `
            (Format-Val $medMain 'F1'),
            (Format-Val ($medAppCtor - $medMain) 'F1'),
            (Format-Val ($medWinCreated - $medAppCtor) 'F1'),
            (Format-Val ($medPlacement - $medWinCreated) 'F1'),
            (Format-Val ($medFirstFrame - $medPlacement) 'F1'))
    }
    Write-Host ("    startup memory:      WS {0} MB / Priv {1} MB" -f (Format-Val $medStartupWs 'F1'), (Format-Val $medStartupPriv 'F1'))
    Write-Host ("    idle memory (1s):    WS {0} MB (peak {1} MB) / Priv {2} MB" -f `
        (Format-Val $medIdleWs 'F1'), (Format-Val $medIdlePeakWs 'F1'), (Format-Val $medIdlePriv 'F1'))
}

if ($Video) {
    Write-Host ''
    Write-Host "Playback ($Seconds s of $(Split-Path -Leaf $Video))"
    $run = Invoke-Aether @("`"$Video`"") 'engine_ready_ms' $Seconds
    if (-not $run.ContainsKey('dropped_frames')) {
        Write-Host '  no session totals written (Aether did not close normally)'
    }
    else {
        Write-Host ("  dropped by the video output: {0}" -f $run['dropped_frames'])
        Write-Host ("  dropped by the decoder:      {0}" -f $run['decoder_dropped_frames'])
        Write-Host ("  frames drawn by Aether:      {0} (display {1} Hz, hwdec={2}, sync={3})" -f $run['frames_presented'], $run['display_fps'], $run['hwdec_current'], $run['video_sync'])
        Write-Host ("  GPU cold frame #1:           {0} ms" -f $run['gpu_frame_cold_first_ms'])
        Write-Host ("  GPU steady-state ({0} samples): avg {1} ms | p50 {2} ms | p95 {3} ms | p99 {4} ms | max {5} ms" -f `
            $run['gpu_samples'],
            $run['gpu_frame_avg_ms'],
            $run['gpu_frame_p50_ms'],
            $run['gpu_frame_p95_ms'],
            $run['gpu_frame_p99_ms'],
            $run['gpu_frame_max_ms'])
        Write-Host ("  GPU steady-state spikes:     >16 ms: {0} | >20 ms: {1}" -f `
            $run['gpu_spikes_over_16ms'], $run['gpu_spikes_over_20ms'])
        Write-Host ("  backdrop blur pass:          avg {0} ms ({1} blur frames)" -f `
            $run['blur_pass_avg_ms'], $run['blur_pass_frames'])
        if ($run.ContainsKey('cpu_mpv_avg_ms')) {
            Write-Host ("  render CPU stages:           mpv avg {0}/max {1} ms | flush avg {2}/max {3} ms | present avg {4}/max {5} ms" -f `
                $run['cpu_mpv_avg_ms'], $run['cpu_mpv_max_ms'],
                $run['cpu_flush_avg_ms'], $run['cpu_flush_max_ms'],
                $run['cpu_present_avg_ms'], $run['cpu_present_max_ms'])
            Write-Host ("  render allocations/events:   resizes={0} (max {1} ms) | blur_allocs={2} | cache_allocs={3} | dropped_timer_slots={4}" -f `
                $run['swapchain_resizes'], $run['cpu_resize_max_ms'],
                $run['blur_target_allocs'], $run['video_cache_allocs'], $run['gpu_timer_dropped_slots'])
        }
        if ($run.ContainsKey('spike_causes')) {
            Write-Host ("  spike attribution:           {0}" -f $run['spike_causes'])
        }
        if ($run.ContainsKey('spike_samples')) {
            Write-Host ("  spike samples:               {0}" -f $run['spike_samples'])
        }
        Write-Host ("  memory footprint:            WS {0} MB (peak {1} MB), private {2} MB (GC heap {3} MB, demuxer cache {4} MB)" -f `
            $run['working_set_mb'], $run['peak_working_set_mb'], $run['private_mb'], $run['gc_heap_mb'], $run['demuxer_cache_mb'])
        Write-Host ("  garbage collections:         {0} quick, {1} medium, {2} full; {3} ms paused in total" -f `
            $run['gc_gen0'], $run['gc_gen1'], $run['gc_gen2'], $run['gc_pause_total_ms'])
    }
}
