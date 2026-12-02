# Aether Media Player — Roadmap

## Where things stand

- Latest release: **1.2.0** (2026-12-02), completing the v1.2 Perfection & Optimisation Cycle (Passes 23–28).
- **v1.2.0 shipped scope:** Pass 23 (Profiling Harness v2, startup surgery, deferred XAML/store/libmpv loading), Pass 24 (GPU frame-pacing spike elimination, pre-warmed blur shaders, 30% playback memory diet), Pass 25 (71-shot full-matrix visual/contrast/HiDPI/accessibility polish), Pass 26 (`MainPage` decomposition, embedded hardened `WatchPage.html`, native disposal hygiene), Pass 27 (edge-case resilience, long-path media, audio hot-unplug fallback, 4K HEVC hover-scrub hardening, soak tests), and Pass 28 (Native AOT benchmarks & packaging verification, single-flight stores, named-pipe single-instance handoff, Win32 Job Object subprocess isolation).
- **v1.1.0 shipped scope:** Pass 12 (Light/OLED/Native themes, bar customisation, Phone streaming v2, UI polish), Passes 13–16 (Queue/Playlist, 10-band EQ & audio mixer, smart & dual subtitles + transcript, SponsorBlock & live DVR), Pass 19 (FlaUI E2E suite), Pass 20 (.NET 10 + global SMTC), Pass 21 (GPU timing, XAML/render/caching performance), and Pass 22 (hover scrub previews, audio device switcher, chapter jump menu, Home 3-card Recents grid).
- **Deferred to v1.3+:** Pass 17 (10-bit HDR10, except 17.4 GPU frame-time diagnostics shipped in Pass 21) and Pass 18 (PvP dual-clip comparison & annotations).
- Work happens on `dev`. `master` moves only through a PR from `dev` that the owner merges.
- 1.1.0-preview.1 looked for updates in a repository that doesn't exist, so anyone on it installs preview.2 by hand once.

## Gates

`dotnet build AetherPlayer.sln -c Release -p:Platform=x64 -warnaserror` and `dotnet test AetherPlayer.sln -c Release -p:Platform=x64 --no-build` must pass, with zero warnings and zero skipped tests, before a task is marked done.

### Pass 1: DirectX 11 Pipeline & SwapChain Interop [Completed]

| # | Task | Effort |
|:---|:---|:---:|
| 1.1 | `D3D11DeviceManager`: create D3D11 device (BGRA/video support, level 11.1, multithread protection) | M |
| 1.2 | `DxgiPresenter`: composition swap chain (`FLIP_DISCARD`, latency 1 waitable object, tearing flag) | M |
| 1.3 | Handle DPI resize (`ResizeBuffers`) and composition inverse matrix transform (`SetMatrixTransform`) | S |
| 1.4 | `MpvVideoSurface`: custom `SwapChainPanel` control wired to `ISwapChainPanelNative::SetSwapChain` | S |
| 1.5 | Unit test device creation, swap chain flags, and waitable latency handle | S |

**Pass 1 means:** WinUI 3 hosts an active Direct3D 11 flip-model swap chain inside a XAML `SwapChainPanel` with 1-frame latency sync and zero composition errors. *(Completed: 42 tests passing)*

---

### Pass 2: libmpv Engine Initialization & Dual-Path Render Context [Completed]

| # | Task | Effort |
|:---|:---|:---:|
| 2.1 | `MpvContext`: SafeHandle lifecycle wrapper with low-latency flags (`d3d11va`, 512MiB back-buffer; `gpu-next` dropped, see ADR-0007) | M |
| 2.2 | `MpvRenderContext`: API-agnostic render context wrapper (libmpv has no D3D11 render API, see ADR-0007) | M |
| 2.3 | `AngleBridge`: primary render path, ANGLE EGL client buffer mapping swap chain texture to FBO | M |
| 2.4 | `MpvRenderLoop`: dedicated render thread loop (`Render` → `Present` → `ReportSwap`, zero GC allocations) | M |
| 2.5 | Context lifecycle and unmanaged parameter block disposal tests | S |

**Pass 2 means:** libmpv decodes video via `d3d11va` directly into the swap chain back buffer with zero allocations on the render hot path. *(Completed: 125 tests passing)*

---

### Pass 3: Dedicated MPV Event Loop & Navigation Engine [Completed]

| # | Task | Effort |
|:---|:---|:---:|
| 3.1 | `MpvEventLoop`: dedicated background thread pumping `mpv_wait_event` with clean `mpv_wakeup` shutdown | M |
| 3.2 | Throttled UI dispatch: batch property events to `DispatcherQueue` at most once per display refresh | S |
| 3.3 | `FrameStepper`: bidirectional frame stepping (`,` and `.`) with hold-to-repeat acceleration | S |
| 3.4 | `PlayerViewModel`: struct-backed observable state for time, duration, speed, volume, and playback status | S |
| 3.5 | Unit tests for frame step commands, boundaries, repeat curves, and event dispatch | S |
| 3.C1 | Carry-over: `MpvVideoSurface.AttachPlayer`/`DetachPlayer` core lifecycle management | S |
| 3.C2 | Carry-over: CI workflow Release build validation for `Aether.Core.Playback` | S |

**Pass 3 means:** Frame-accurate stepping forward/backward with instant visual feedback and non-blocking event dispatch to the UI. *(231 tests passing, 0 warnings)*

---

### Pass 4: Minimalist Windows 11 Shell & Mica Theming [Completed]

Mockups: screens 2 (shell states), 3 (playing) and 4 (spec sheet). Screens 1–10 are drawn; mockups, redlines and `aether.tokens.json` are in the design handoff folder. Where this roadmap and a redline disagree on look or layout, the redline wins.

| # | Task | Effort |
|:---|:---|:---:|
| 4.1 | Custom window chrome: borderless window, `ExtendsContentIntoTitleBar`, blended title bar | S |
| 4.2 | `MicaTheme`: apply Windows 11 `MicaBackdrop` (Base Alt) behind letterboxing and controls; black letterbox in full screen | S |
| 4.3 | `DesignTokens`: neutral glass panels (`#730E1014`, controls `#9E0E1014`), faint 1px borders (`#FFFFFF0F`), Segoe UI Variable with Cascadia Mono for numbers | S |
| 4.4 | Auto-hiding OSD: Composition GPU opacity animation after 2s mouse idle + cursor hide | M |
| 4.5 | Drag-and-drop listener on main window for `.mp4`, `.mkv`, `.mov`, `.webm` | S |
| 4.6 | `StartupState`: off-UI-thread core initialization, loading transition, and missing binary/init failure presentation | M |
| 4.7 | `InputPolish`: fast-tap frame step queue/drop arbitration, window blur repeat release | S |
| 4.C1 | Carry-over: on-screen check of every shell state (empty, starting, failure, drag-over, playing, full screen) against the design; needs the packaged app (run `.\run.ps1` in Developer Mode or launch from Visual Studio) plus libmpv and a sample clip. User check: shell states and window behaviour pass; playback findings moved to 4.C2–4.C5 | S |
| 4.C2 | Bug: playback does not replay. At end of file (`eof-reached`, `keep-open`) the play button and Space do nothing; fix so Play on an ended file seeks to 0 and unpauses (`PlayerSession.TogglePause` / `MainPage.TogglePause`, `HasVideo` gate), and check the restart path with a test — **Done** (checked with the design and interaction sweep before release) | S |
| 4.C3 | Bug: no clickable open control. Files open only via `Ctrl+O` and drag-and-drop. Add a visible Open button (controls bar and empty-state panel) that calls the same picker as the accelerator; placement and look need design approval first — **Done** (per handoff 2A and screen 3: "Open file" emphasis pill on the empty state, disabled while the engine starts and hidden on failure or drag-over; Open icon button first in the controls pill with the "Open file (Ctrl+O)" tooltip; both share the Ctrl+O picker. Open URL waits for streaming. Not yet checked on screen) | S |
| 4.C4 | Bug: label alignment and capitalisation. Known items: hint text reads "press Ctrl O" (should be `Ctrl+O`); panel captions mix `SUPPORTED` / `DETAILS` (all caps) with sentence-case labels (`Formats`, `Renderer`, `Searched`); status text mixes cases (`Engine ready`, `Starting`). Full audit of every label with the user's list before fixing; The casing rule is confirmed first — **Done** (spec sheet wording through `Resources.resw`; failure details tile on a 72/* grid; `mm:ss` clock; ADR-0012. Not yet checked on screen) | S |
| 4.C5 | Design review: compare the current shell against the reference screenshots (Wintoys and OpenMouse) and list gaps. The list is approved before any UI code — **Done** (folded into the design and interaction sweep before release) | M |
| 4.D0 | Foundations (mechanical): generate the XAML `ResourceDictionary` from `aether.tokens.json` (the handoff `DesignTokens.xaml` is the starting point), no-accent overrides so standard controls stay white, strings file — **Done** (`d00291d`: handoff dictionary with legacy-key aliases, `Resources.resw`; gate green, 283 core tests) | S |
| 4.D1 | `SettingsStore`: persisted settings object (defaults, per-setting reset, applies-on-restart flags) — **Done** (gate green, 299 core tests) | M |
| 4.D2 | Rebase the built shell (4.1–4.6) onto the handoff tokens: Mica Alt, glass surfaces, Segoe UI Variable, 32 px title bar with 138 px caption inset, caption glyphs fading with the controls (screens 1, 3, 4) — **Done** (title bar on the 16 px inset with a shared baseline, 46×32 gear (disabled until Settings), 72 px top scrim, caption glyphs eased with the chrome; shell on the new token names, badge padding 6,2; gate green, 331 core tests) | M |
| 4.D3 | Empty state (2A), status strip and startup/failure states (screens 1–2) — **Done** (96 px glass hero tile with the film glyph, title/subtitle/details/actions on the redline spacing, token colours for glyph and drop target; status strip with the engine dot on the left and ANGLE · D3D11 on the right, 2 px startup bar on its bottom edge; failure tile with Retry and Copy details (Open folder dropped per 2.2). No recents store yet, so recents are not built. Not yet checked on screen) | M |
| 4.D4 | Playing view: one-row pill (5.8), tooltips, paused, ended, controls hidden, portrait 405 (screen 3) — **Done** (48 px glass pill, min(520, window − 32), 24 above the bottom: Open, Play/Pause/Replay, mm:ss times flanking an inline seek bar (keyframe seeks while dragging, exact on release), volume button mutes on click with its slider in a hover flyout (pinned from right-click or Shift+F10) that holds the chrome, Full screen; shortcut tooltips, M mutes, ended reads the full duration; fades instant with Windows animations off; YouTube quality pill skipped until streaming. Gate green, 350 core tests. Not yet checked on screen) | M |
| 4.D5 | Open URL dialog with invalid and 405 states, progress, returning-user and missing-recent states (screen 2) — **Done** (dialog on the solid dialog fallback over a scrim, min(440, window − 32), prefilled from the clipboard only when it holds a link; Play enabled from http:// or https://, amber "That isn’t a web link" otherwise. Links can't play yet, so the hint reads "Link playback isn’t available yet" and Play keeps the dialog open with that line; Open URL pill on the empty state and Ctrl+Shift+O (the handoff's shortcut). Getting stream / still working (10 s) are built in the hero but unreachable until streaming. Recents store (`recents.json`, newest 3) fed by every file open, with the length once loaded; rows hidden until there is history, Clear list, and a missing file keeps its row with "File not found" and Remove. 7 link-failure and yt-dlp frames wait for streaming. Gate green, 397 core tests. Not yet checked on screen) | M |
| 4.D6 | Spike: Acrylic over the swap chain; confirm `MpvVideoSurface` is a `SwapChainPanel`. Result in `docs/DECISIONS.md` — **Done** (it is a `SwapChainPanel`; in-app Acrylic samples only the XAML tree behind it, so surfaces over video use the solid `AetherSurfaceDialogFallbackBrush`; OSD shadow deferred. ADR-0013. Not yet checked on screen) | S |
| 4.D7 | Tests for the settings store, token dictionary keys and strings coverage; CI build — **Done** (tokens, strings and settings suites added; gate green, 313 core tests) | S |

**Pass 4 means:** Edge-to-edge video player with translucent dark Mica chrome, auto-hiding OSD on mouse idle, graceful startup and error handling, and zero airspace clipping. *(270 tests passing, 0 warnings. 4.7 built: fast taps queue in one slot. 4.8 built: window fits the video and keeps its aspect ratio. Shell states and window behaviour checked on screen by the user. Replay (4.C2) and the reference screenshot review (4.C5) are done; both are covered by the design and interaction sweep before release.)*

---

### Pass 5: Transport, HUD & Lossless Stream Clipper

Mockups: screen 5 (transport).

| # | Task | Effort |
|:---|:---|:---:|
| 5.1 | `OverlayHud`: sub-millisecond timestamp, game tick (`floor(T*20)`), sub-tick %, frame count, source FPS — **Dropped** (not needed, per the user) | S |
| 5.2 | `PrecisionSeekBar` and transport pill: hover and drag tooltips, In (`I`) / Out (`O`) band, speed and quality menus, loop states, compact pill below 520 px — **Done** except the quality menu, which waits for streaming (two-row pill, `PrecisionSeekBar`, In/Out points, speed menu, loop and always-on-top buttons, compact More menu. Checked in the design and interaction sweep before release) | M |
| 5.3 | `ClipDrawer`: export drawer UI with drag-to-export into Discord / File Explorer (`DataPackage`). Merged with 5.4: the export chip above the pill grows upward into a drawer of download-style rows (thumbnail, name, grey size · length · time line, draggable out, Show in folder and Dismiss, up to about 3 rows) — **Done** (clip drawer on the export chip; checked on screen and working) | M |
| 5.4 | Export chip and "Clip saved" result for the in/out range (built together with 5.3) — **Done** (built with 5.3) | S |
| 5.5 | Pre-warm FFmpeg on idle and execute sub-300ms `-c copy` export with atomic `.part` rename — **Done** (`ClipExportService`, `FfmpegArguments`; gate green) | S |
| 5.6 | Integration tests for FFmpeg argument building, GOP alignment, and export cancellation — **Done** | S |
| 5.7 | Open paths: command-line argument and file association registration for the four containers — **Done** | S |
| 5.8 | Loop playback: toggle (`L`), restart at end of file, state held in `PlayerViewModel` — **Done** | S |
| 5.9 | Always-on-top toggle (`T`) via `AppWindow.Presenter`, persisted with window state — **Done** | S |
| 5.10 | Resume position per file: save on close or switch, restore on open, skip near start/end, cap stored entries — **Done** | S |
| 5.11 | `PerformanceLoop`: async seek coalescing, zero-drop GPU decode verification, smooth 60fps+ UI under high-bitrate 1440p/4K load — **Done** (`SeekCoalescer`, `CompositeCommandReplyHandler`, exact landing preservation; gate green, 627 core tests) | M |
| 5.12 | Tests for 5.7–5.10: argument and extension parsing, loop wrap, resume store round-trip and pruning, speed bounds 0.1–4.0 — **Done** | S |

**Pass 5 means:** The full transport with visual in/out bounds, and sub-300ms lossless clip generation draggable directly into Discord.

---

### Pass 6: Settings

Mockups: screen 7 (settings, all pages).

| # | Task | Effort |
|:---|:---|:---:|
| 6.1 | Settings page shell: custom section list plus `Frame` (not `NavigationView`), picker below 640 px, Back button in the title bar — **Done** | M |
| 6.2 | Controls without accent colour: toggle, segmented, combo, slider, keycap, expander rows — **Done** | M |
| 6.3 | Pages and bindings to the settings store: General, Playback, Video, Audio, Subtitles, Streaming, Shortcuts, Advanced, About — **Done** | M |
| 6.4 | Hardware decoding combo: Auto (`auto-safe`), Software only (`no`), Direct3D 11 (`d3d11va`), Direct3D 11 copy (`d3d11va-copy`), applied on restart — **Done** | S |
| 6.5 | Custom mpv options field (Cascadia Mono, per-line validation) and Streaming page state when yt-dlp is missing — **Done** | S |
| 6.6 | Settings tests: defaults, reset, restart flags, invalid option lines — **Done** | S |
| 6.7 | Configurable keyboard shortcuts on the Shortcuts page: defaults as today, Open URL = `Ctrl+Shift+O` with `Ctrl+L` offered as an alternative; conflicts flagged, per-shortcut reset — **Done** | S |

**Pass 6 means:** Every setting in the mockups is reachable, persisted and applied, and the page holds at 405 px.

---

### Pre-Pass 7: Engine Restart Without Relaunch

| # | Task | Effort |
|:---|:---|:---:|
| P7.1 | Restart the playback engine in place when a restart-only setting changes (hardware decoding, audio passthrough and the like) instead of asking for an app relaunch: tear down and recreate the mpv context and render loop on the same swap chain, then reopen the current file at the same position with the same pause, volume, speed and track choices — **Done** (the open file comes back at the same position, paused or playing, with its volume, speed and loop; checked on screen) | M |

**Pre-Pass 7 means:** Changing a restart-only setting applies straight away and playback resumes where it was, with the window still open.

---

### Pre-Pass 7: Player UI polish (match the design)

Numbered from P7.2 because P7.1 is the engine restart above. The design handoff (screens 3, 5 and 9, `aether.tokens.json`) is the target; values below are from the screen 5 redline. The recent restyle (radius 8, solid white 36 px play, plain-text speed, no outline on toggles) is reverted where it departs from it; the 640×400 minimum window stays. The bar looks like a solid slab today because the in-app Acrylic brush cannot see the swap chain (ADR-0013) and paints its own opaque luminosity layer; the handoff draws the pill as a plain 62% tint, which already lets the video through.

| # | Task | Effort |
|:---|:---|:---:|
| P7.2 | Glass that shows the video: the card's fill goes from `AetherSurfaceOsdAcrylicBrush` to the plain `AetherSurfaceOsdBrush` (#9E0E1014, 62% ink), which is what every handoff frame draws and what keeps TextPrimary at 5.35:1 over pure white. Retire the Acrylic brush. No bottom scrim: the handoff has none and 62% does not need one. This is also the fallback if P7.6 is dropped — **Done** | S |
| P7.3 | Card shape back to the redline: `AetherTransportCornerRadius` 8 → 24 (16 button radius + 8 padding, concentric); button row 36 → 32, so the card is 84 tall (8 + 32 + 4 + 32 + 8); padding 8 (7 plus the stroke); centre group spacing 8 → 4, like the side groups; drop `AetherSizeTransportPlay` and size the row by `AetherSizeControl`. The chip, drawer and toast offset 120 → 116 (24 + 84 + 8). Width stays min(520, window − 32), so at the 640 px minimum the card is always the full 520 and More controls only appears in picture in picture (Pass 8) — **Done** | S |
| P7.4 | Controls as drawn in 5.1 and 5.6. Play/Pause: 32 round, FillEmphasisRest (#24FFFFFF) with a 1 px StrokeControl (#1FFFFFFF), hover FillEmphasisHover, pressed FillEmphasisPressed, white 16 px glyph; remove `AetherFillPlay*` and `AetherTextOnPlay`. Speed: outline pill again, at least 52 wide (`AetherSizeSpeedPill` 40 → 52), padding 0,10, StrokeControl, Caption 12 tabular, FillEmphasisRest while its menu is open. Loop and Always on top when on: FillEmphasisRest plus StrokeControl, FillEmphasisHover on hover. Glyphs: back and forward 5 s use a circular-arrow glyph at 18 px (the current rewind and fast-forward glyphs read as track skip; the numbered Fluent skip glyphs say 10 and 30, so use one without a number); full screen uses the four-corner glyph, not the diagonal arrows. Seek hover line 12 → 16 tall — **Done** | S |
| P7.5 | Title bar as in screen 3: the badge gets its SurfaceOsd fill (radius 4, padding 2,6, max 320 for files and 240 for streams); "Alpha" on the empty state stays plain. The gear and Back stay 46×32 and square with a 16 px glyph (the handoff value), but take their colours from the system caption buttons: glyph #D9FFFFFF, #73FFFFFF while the window is inactive, hover #14FFFFFF with a white glyph, pressed #0AFFFFFF, and they fade with the caption glyphs (300 ms out, 150 ms in). Move the caption colours from `MainWindow` into tokens so the gear and the system buttons read one source — **Done** | S |
| P7.6 | Real blur of the video behind the card (spike first). After mpv renders into the back buffer, the render thread runs one more pass in the same ANGLE GL context: copy the card's rectangle (plus 24 px for the shadow) into a quarter-size texture, blur it in two passes, and draw it back clipped to the card's radius 24 shape, then draw the OSD shadow (0 8 24, black 32%) around it, before present. The XAML card keeps its 62% tint on top, so contrast does not change. The UI thread posts the card's rectangle in pixels, its visibility and the fade start time, like the swap-chain size; the render thread fades the blur over the same 300 ms / 150 ms (instant with reduced motion). While paused, any change to the card (show, hide, move, resize) asks for a redraw, and the fade forces redraws until it ends. Small textures are rebuilt per device generation. Off in picture in picture and with no card. Keep it in its own class that the loop calls once per frame, so the loop itself changes by a few lines. Record the outcome in ADR-0013. If the spike shows tearing between the card and the blur, or the pass costs more than about 0.3 ms at 1080p, stop and keep P7.2 — **Done** (about 0.5 ms per frame at 1080p, over the 0.3 ms budget; accepted, see ADR-0013) | M |
| P7.7 | On-screen check at 640×400, 1280×720 and full screen, over a bright and a dark clip, playing and paused: card 520 × 84 with radius 24; play matches the handoff; the blur follows the video, fades with the card and stays put while paused; gear the same weight and hover as minimise; timecodes readable over white — **Done** (card 520 × 84, radius 24, blur and fades, timecodes readable over bright and dark at all three sizes. Findings are listed under Deferred) | S |

**Pre-Pass 7 means:** The player bar matches the screen 5 design: a soft rounded card that lets the video show through, blurred behind it, with a title bar that reads as one Windows 11 strip.

**Deferred (after the UI):**

- **Caption buttons ignore transparency:** Windows draws the minimise, maximise and close glyphs fully opaque whatever alpha `AppWindowTitleBar` is given, so they do not fade with the rest of the chrome while a video plays, and at full white they read slightly brighter than the gear (85%). Needs a decision: draw our own caption buttons, or accept them always visible and set the gear to match. Dealt with in Pass 8 or 11.
- **Settings sections have no accessible names:** screen readers announce each item in the Settings list as `Aether_App.Settings.SettingsSection`; give the list items their section name. Dealt with in Pass 8 or 11.
- **Standalone app and installer (done on this branch):** Aether runs unpackaged with no Developer Mode (ADR-0017); a file passed at launch opens again and shows its picture; the per-user installer upgrades cleanly, asks before closing a running Aether, lists Aether in Open with and takes its version from the app. Set the app's version and publisher before the first release.

- **Minimal bar that opens on interaction:** while a video plays, show the one-row pill from screen 3 (Open, Play, times around the seek bar, Mute, Full screen) and grow it into the full card on hover or click. Open question: shrink back after a few idle seconds. Opus plans it first, Sonnet builds it. Builds on the blur once P7.6 is settled.
- **Modern fonts:** revisit the app's typefaces once the visual changes and the blur are in. The tokens hold every font, so it is mostly a token change plus a check that nothing clips or reflows (timecodes, badge, menus).
- **Customisable bar:** choosing and ordering the bar's buttons. Not before the design is matched.
- **Settings in full screen:** the title bar is hidden there, so the gear is not reachable; the right-click menu (7.1) covers it with Settings Ctrl+,.
- **Appearance & theme customization:** exploring deeper theme accents and appearance tweaks post-Pass 7 before public release.

---

### Pass 7: Menus, Toasts, Diagnostics & Playback Engine Polish

Mockups: screens 9 (menus), 10 (notifications) and 8.1–8.2 (diagnostics).

| # | Task | Effort |
|:---|:---|:---:|
| 7.1 | Right-click `MenuFlyout` with icons, shortcuts, submenus (including Clips and Stream), max height with scroll; tracks and video flyouts — **Done** (right-click anywhere but Settings and the Open URL box: Open file, Open URL, Recent, Speed, Always on top, Diagnostics, Settings (`Ctrl+,`, changeable), Clips (once a clip is saved). Audio and Subtitles open the tracks flyout (7.16). Video, Copy frame, Save frame and Picture in picture are shown disabled until 7.18, 7.19 and Pass 8; Stream stays disabled until streaming lands; the rest of 7.20 follows with them) | M |
| 7.2 | Toast control: look, placement, fade, reduced motion, live-region announcement — **Done** | S |
| 7.2a | `ToastService`: one visible at a time, queued by priority, a toast with an action is never replaced, duplicates collapse, 4 s / 8 s with an action, pauses on hover and focus — **Done** | M |
| 7.3 | Diagnostics panel (`Ctrl+I`) on a solid surface: decoder, video, frame rate (`container-fps` / `estimated-vf-fps`), display refresh (`display-fps`), dropped frames (`decoder-frame-drop-count` · `frame-drop-count`), cache ("—" when unavailable). No GPU row — **Done** (`Ctrl+I` toggles a solid panel top-left; Copy puts the rows on the clipboard; Esc closes it) | S |
| 7.4 | Auto-detect display refresh rate & smooth motion display sync: query window monitor refresh via `MonitorFromWindow` + `EnumDisplaySettingsW` (or `DwmGetCompositionTimingInfo`), set mpv's `display-fps-override`, and update on `WM_DISPLAYCHANGE` and monitor transitions. Resolves 120 fps video decimation under `video-sync=display-resample` — **Done** (`EnumDisplaySettingsW`, whole hertz; re-read on `WM_DISPLAYCHANGE` and monitor change; a custom `display-fps-override` wins. ADR-0018. Checked on a 180 Hz display and working) | M |
| 7.4a | 120 fps / high-refresh render loop pacing & VSync audit: review `MpvRenderLoop` latency wait order; evaluate `DXGI_PRESENT_ALLOW_TEARING` / VRR on 120Hz/144Hz/240Hz monitors to eliminate micro-judder — **Done** (audited: wait order kept, VSync on, no tearing/VRR for a composition swap chain; no code change. ADR-0018) | M |
| 7.4b | libmpv property wiring for diagnostics: observe `hwdec-current`, `video-format`, `video-params/w` and `h`, `container-fps`, `estimated-vf-fps`, `display-fps`, `decoder-frame-drop-count`, `frame-drop-count`, and `demuxer-cache-duration` in `PlayerEventDispatcher` — **Done** | S |
| 7.5 | Wire engine failures, yt-dlp updates, frame copy and export results to the toast service — **Done** except frame copy, which comes with 7.19 (a hardware decoder falling back to software during playback, yt-dlp update success and failure, and clip export success with Show in folder and failure; toasts sit above the export chip or clip drawer when it shows. The full-page startup failure tile is unchanged) | S |
| 7.6 | Tests for toast queue rules and diagnostics formatting  — **Done** (18 more cases: queue edge cases and diagnostics wording) | S |
| 7.7 | VLC parity settings (Settings → Video, Streaming, Advanced): deinterlacing (`deinterlace` & mode), frame snapshot settings (`screenshot-directory`, `screenshot-format`, `screenshot-template`), aspect ratio override (`video-aspect-override`), network cache buffer slider (`demuxer-max-bytes`, readahead), HTTP proxy (`http-proxy`), RTSP transport (`rtsp-transport`), corrupt AVI index repair (`index=recreate`), and skip H.264 deblocking (`vd-lavc-skiploopfilter`) — **Done** (Video: deinterlace and method, aspect ratio, snapshot folder, format and file name; Streaming: network buffer, HTTP proxy, RTSP transport; Advanced: repair AVI index, skip H.264 deblocking. The buffer, AVI repair and deblocking take effect on an engine restart; the rest apply live. Snapshots are not taken yet: that is 7.19) | M |
| 7.8 | High-value playback & audio features: audio pitch correction on playback speed changes (`audio-pitch-correction=yes`), stereo downmix for multi-channel audio tracks, instant copy frame to clipboard (`Ctrl+C`), and display sleep prevention (`DisplayRequest` / `SetThreadExecutionState`) — **Done** except Ctrl+C copy frame, which moved to 7.19 (pitch correction on speed change, stereo downmix, and a keep-the-screen-awake-while-playing setting that releases on pause, end and close) | S |
| 7.9 | Unit and integration tests for new playback options, settings sync mapping, and display FPS monitor tracking — **Done** (defaults, reset, restart flags and the mpv mapping of every new setting, including the deinterlace filter switching; display refresh tracking was covered in Pre-Pass 7) | S |
| 7.10 | Review and findings pass & hardware measurement (Gemini): find what causes stutter after a 5 s skip and with software decoding (low CPU, high GPU), performance bottlenecks and holdbacks in the render path — **Done** (Tested on physical hardware: AMD Radeon R7 350 on 180 Hz monitor. Diagnosed 180 Hz display-fps-override shader starvation under display-resample, R2 software decode readahead starvation, R3 per-frame XAML layout invalidation, and d3d11 copy PCIe bus saturation. Bypassed display-fps-override on high-refresh monitors, gated clock layout, fixed software decode readahead, and verified smooth 60/120 fps playback with VLC-parity software decode profile) | S |

**Pass 7 means:** Menus, toasts and diagnostics behave as the redline describes, 120 fps and high-refresh recordings play with frame-accurate smoothness, and VLC-parity playback settings are configurable without compromising the minimalist shell.

**Pass 7 UI finish (after 7.1–7.10; Opus plans and asks questions first, Sonnet builds):** compared against the design handoff (screens 3, 5, 8, 9, 10) and the current build.

| # | Task | Effort |
|:---|:---|:---:|
| 7.11 | Collapsed bar: while a video plays, show the one-row pill from screen 3 (Open, Play, times around the seek bar, Mute, Full screen) and grow it into the full card on hover or click; decide whether it shrinks back after idle — **Done** (it does: the slim pill shows while playing and any hold — hover, Tab focus, pause, seek drag, menu or dialog — grows it; 2 s after the last one it shrinks, and the chrome fades 2 s later. One seek bar and one set of buttons; the export chip, toasts and the blur follow the animated height) | M |
| 7.12 | Speed button: the outline is too large and looks out of place; refit to the 5.1 / 5.6 redline — **Done** (owner's call: a plain text button like the icon buttons, Caption 12 semibold tabular, no outline; it takes Loop's "on" look while the speed is not 1×, and the fill while its menu is open. Timecodes leave Cascadia Mono for the UI font with tabular figures: current time semibold, duration muted) | S |
| 7.13 | Settings gear in the title bar: size, weight and spacing against the caption buttons look wrong; match the redline — **Done** (gear and Back glyph 16 → 13 to match the system caption glyphs; the space kept for the caption buttons follows their real width at any display scale) | S |
| 7.14 | Title and badge: the filename badge next to "Aether" looks off (shape, size, baseline); match screen 3 (SurfaceOsd, radius 4, padding 6,2, baseline shared with the title) — **Done** (no pill, owner's choice: "Aether", a muted dot and the file name on one baseline, trimmed at 320; ADR-0019) | S |
| 7.15 | Animation and interaction refinement: bar grow/shrink, hover and press feedback, menu and flyout opening, toast in/out, with reduced-motion respected — **Done** (two profiles to compare in Settings › Advanced › Motion style (preview): Quick eases 150–250 ms with small slides, Springy uses a damped spring for the bar, toast in and clip drawer opening. Chrome fades stay plain and system menus keep their own animation; no hover or press effects added. Also the owner's asks: transport buttons 32 → 36 with 14 px glyphs and radius 6, card 84 → 88; button row simplified: Open and Speed left; back 5 s, Play, forward 5 s centre; Mute, a ⋯ menu (frame steps, Loop, Always on top) and Full screen right; card stays 520) | M |
| 7.16 | Tracks flyout (9.2): audio and subtitle (closed caption) track lists from `track-list` with the redline labels (language · title · channels, SDH, Forced), Off, Add subtitle file, audio and subtitle delay steppers — **Done** (Audio and Subtitles in the right-click menu open one 536 px flyout above the pill: the current track is checked, subtitles have Off and Add subtitle file…, and each column has a ±0.1 s delay stepper. The list is read from mpv on a pool thread when the flyout opens and after each change, not through the event dispatcher. Needs an on-screen check) | M |
| 7.17 | Subtitle display: on-screen captions follow the Subtitles settings (size, colour, position) and survive an engine restart — **Done** (captions are drawn by the player into the video, so they come through the render path; Show subtitles, preferred subtitle language, font and size were already mapped live and stay so. Subtitles now also has Colour (white, yellow, green, cyan) and Position (bottom, raised, top), applied live. Styled (ASS) subtitle files keep their own look. An engine restart now also puts back the audio and subtitle track, the delays and any subtitle files added with Add subtitle file…. Needs an on-screen check) | M |
| 7.18 | Video flyout (9.3): zoom with Reset, rotate 0/90/180/270, aspect ratio, brightness, contrast, gamma, saturation with Reset colours — **Done** (Video in the right-click menu opens one 340 px panel above the controls, right-aligned to them, on a solid surface that scrolls in a short window; choices belong to the open file, so a new file goes back to Settings → Video, and an engine restart puts them back) | M |
| 7.19 | Copy frame and Save frame (Ctrl+C, Ctrl+Shift+S) — the menu entries in screen 9.1 need the engine work behind them — **Done** (Copy frame puts the picture, with captions and without the on-screen display, on the clipboard; Save frame writes it to the snapshot folder, format and file name from Settings → Video, or Pictures\Aether when no folder is set, and the toast offers Show in folder; both keys can be changed in Settings → Shortcuts and Ctrl+C is left to a text box that has focus) | S |
| 7.20 | Wire the screen 9.1 menu items that are still missing: Recent, Audio and Subtitles (open the tracks flyout), Video, Picture in picture (Pass 8, shown disabled until then), Settings Ctrl+, — **Done** (Recent, Audio, Subtitles, Video, Copy frame, Save frame and Settings `Ctrl+,` were already wired by 7.1, 7.16, 7.18 and 7.19; saved links in the Recent submenu now play through yt-dlp like the home-screen rows instead of being greyed out. Picture in picture stays disabled until Pass 8 and Stream until the LAN streamer in Pass 11) | S |
| 7.21 | Hover rail (screen 6, unparked): 4 px hot zone on the left edge, 4 px FillRange peek, opens after 150 ms of hover or on click; 56 wide, items Player, Clips, Stream and Settings pinned at the bottom; hides with the controls, Esc closes it, never opens during a drag; solid SurfaceOverlayStrong fallback if Acrylic cannot blur the swap chain. Spec in the handoff (6.1–6.4). Opus plans and asks questions first — **Done** (spec in `docs/reviews/pass-7-rail-and-motion-spec.md`: over the player and home screen, not under Settings or a dialog; Player closes it, Clips opens the clip drawer when a clip is saved, Stream stays disabled until Pass 11, Settings opens Settings; it closes 300 ms after the pointer leaves, on Esc, after an item is used and with the chrome; while the pointer is on it the chrome stays up but the pill stays slim. Solid SurfaceOverlayStrong, no Acrylic spike (ADR-0013). Also a motion refit across the app on shared tokens: the clip drawer, Settings and its sections, diagnostics and Open URL now enter and exit like toasts, hover and press fills fade in 83 ms, and Springy adds a press squash on transport and rail buttons; both motion styles kept. Not yet checked on screen) | M |
| 7.22 | Ctrl+E exports the marked clip (in and out set), with a toast when nothing is marked; added to the Shortcuts page — **Done** (`Ctrl+E`, changeable on the Shortcuts page under Navigation, runs the same export as the chip and keeps the "Save the file first" toast for streamed links; with no In/Out pair it shows "Mark a clip first: set In and Out". Not yet checked on screen) | S |
| 7.23 | Seek modifiers on the arrow keys: Shift skips 1 s, Ctrl skips 30 s, plain arrows stay 5 s; shown in the Shortcuts page — **Done** (`Shift+←/→` skips 1 s, `Ctrl+←/→` skips 30 s, plain arrows stay 5 s; four new changeable rows under Playback on the Shortcuts page. Not yet checked on screen) | S |
| 7.24 | Edge-to-edge video is broken: the picture shows as a narrow strip with a dark band on its left edge instead of filling the window; find the cause (card inset, swap chain size or backdrop blur pass) and fix it, with a screenshot check at several window sizes — **Done** (the cause was rotation: the engine reports the picture's size without the Video panel's rotation, so a quarter turn left the video area wide and the engine fitted the turned picture inside it as a narrow strip with black bands; the video area and the window's shape lock now swap width and height for 90° and 270°. Checked at 1280×480, 1000×600 and 660×900; with no rotation the picture already filled its area at every size) | M |
| 7.25 | Apply the approved review findings R1–R7 after the design work, verifying each first (details in `docs/reviews/pass-7-findings.md`): keyframe seek and coalesced 5 s skips (R1); keep readahead under the safe auto mode for software decode (R2); no per-frame layout or clock strings while the bar is hidden (R3); back-buffer size follows the cache size (R4); no forced redraws or false swap reports during fades (R5); fractional refresh rates such as 59.94 and 119.88 Hz (R6); wait for the old render thread before an engine restart builds a new one (R7). Declined: R8–R11 — **Done** (fixed: R1 skips follow Precise seeking and a held arrow key sends one seek at a time, R4 back buffer is half the cache (8–512 MiB), R5 no swap report without a new video frame, R6 exact refresh rate from the display configuration API with the whole-number reading as fallback, R7 restart waits up to 250 ms for the old render thread; already fine: R2 and R3, done earlier) | L |

| 7.26 | First-run tour: on the first launch only, four short cards over the empty home screen (open or drop a file, the right-click menu, key shortcuts including I/O clips, the settings gear) with Next and Skip; "Show the tour again" in Settings › About — **Done** (spec in `docs/reviews/pass-7-first-run-tour-spec.md`: six steps that light the real controls one at a time — Open file and Open URL, the bar (a dashed outline where it will sit when no video is open), the side rail held open, the real right-click menu, the user's current keys including I/O and Ctrl+E, and the gear — with a card beside each: Next, Back, Skip tour, ← and →, Esc skips; it shows once on a launch that lands on an idle home screen, the "seen" flag is saved as it opens, and Settings › About › Show the tour again replays it; the light glides on the bar's tween and the card enters like a toast in both motion styles, all instant with Windows animations off. Checked on screen and done; fixes to follow in the fixes pass) | M |
| 7.27 | Settings › About links to the author's GitHub (github.com/rvyyv-n) — **Done** (a GitHub row above Licences opens github.com/rvyyv-n in the default browser) | S |
| 7.28 | Auto updater: needs its own plan first (where releases live, signing, silent or prompted). Not built in Pass 7 — **Done** (plan only: `docs/reviews/pass-7-auto-updater-plan.md`, ADR-0021 proposed. Velopack with releases on GitHub, small delta downloads, a daily check plus "Check for updates" in Settings › About, applied on exit or on Restart from a toast; WinGet later. Open questions on signing, default on/off and repo visibility) | M |

---

### Pre-Pass 8: Polish From Hands-On Testing

Notes from using the app. Items 8.1, 8.5 and 8.6 are design work (Opus asks questions and plans first, Sonnet builds); the rest are Sonnet fixes. Find the cause of 8.7 before changing anything, and fold it in with the stutter check in 7.10.

| # | Task | Effort |
|:---|:---|:---:|
| P8.1 | Sidebar: give it the same blur and tint as the player bar, and make it small and out of the way (a compact floating card) instead of a strip running the full height of the window — **Done** (build and tests pass; checked on screen by the owner) | M |
| P8.2 | General settings page only has two settings (battery saver, open files in the running window). Decide what belongs there (for example start-up behaviour, language, remember window size and position, recent files, updates) and add it, or merge the page into another — **Done** (window size and always-on-top moved here from Playback; build pending owner check) | S |
| P8.3 | Settings list: a small stray shade or light patch fills the bottom corner of the selected row (and of an active setting). Find which layer draws it and clip it to the row's rounded shape | S | **Done** (owner confirmed)
| P8.4 | Subtitle font picker does nothing: make the chosen font actually reach mpv (`sub-font`), then add more subtitle styling: size, colour, outline, background box, position and bold, with a live preview — **Done** (font, size, colour, outline, box, position, bold and live preview were built earlier; tests pass) | M |
| P8.5 | About page: replace the "the author's projects at github.com/rvyyv-n" row with a closing card like Rise's (app name and version, a line that everything stays on this device, "Source on GitHub · @rvyyv-n") so it no longer calls the user the author — **Done** (build passes; owner to check on screen) | S |
| P8.6 | Onboarding tour: (a) card 2 runs off the bottom of the window and hides Next until the window is resized, so keep each card fully inside the window; (b) "Skip tour" is clipped at its edge; (c) the sidebar must not exist during the tour, so its slide-in no longer plays before the next card; (d) make the tour livelier, with cards that slide and fade between steps, a gentle pulse on the highlighted spot and a progress bar that animates, all off with reduced motion; (e) move the keyboard-keys card into open space (centred, not on top of the file list); (f) tell people they can play YouTube and other web links in Aether (Open URL, or paste a link) — **Done** (side-rail step removed and the rail stays shut during the tour; card placement fixed; Skip button padded; pulsing ring and animated progress bar, off with reduced motion; keys card sits beside the home content; web links added to the first card; tests pass, owner to check on screen) | M |
| P8.7 | Video stutters whenever the player bar (or any overlay) appears, resizes, grows or hides, and plays smoothly once it is gone. Suspect the card blur pass (about 0.5 ms a frame, ADR-0013) and layout changes forcing extra redraws of the swap chain during the fade. Measure dropped frames with the blur off and on, then fix: for example skip the blur while the card animates, animate with transform/opacity only (no resize), or lower the blur cost | M | **Fixed** (commit b89efde; owner confirmed the stutter is gone)
| P8.8 | Self-sufficient yt-dlp: ship a copy of `yt-dlp.exe` inside the installer and portable zip (it is public domain; add it to the licence file) so the first link works with no setup, and let the app keep it fresh because sites break older copies within weeks. If it is ever missing or deleted, one click installs it. Wherever it is missing (Streaming page, Open URL dialog, link failure), offer an Install button that downloads the latest `yt-dlp.exe` from the official GitHub release into Aether's own folder under the user's profile (no admin rights, no PATH edits), shows progress, checks the download against the release's published SHA-256, and starts using it at once with no restart. Aether uses the newest of its downloaded copy, the bundled copy and one on PATH. The tour mentions web links (P8.6 f) but needs no install step. Add Update now and a short "updated" toast, remove it cleanly on uninstall, and keep it up to date on a schedule the user can switch off. Offline or failed downloads give a plain message and a Retry; nothing is downloaded until the user clicks. Tests for the version check, hash verification and path choice | M |

**Pre-Pass 8 means:** The sidebar stays out of the way, settings pages are complete and clean, the subtitle font works, the About page ends on a proper card, the tour reads well at any window size, and the video stays smooth while the bar moves.

---

### Pass 8: Picture in Picture

Mockups: screens 8.3–8.4.

| # | Task | Effort |
|:---|:---|:---:|
| 8.1 | Picture in picture: `AppWindow` CompactOverlay presenter at 400×225 (spike first: confirm the minimum size), hover controls, "Back to full window" beside the system close button, `P` shortcut (ignored when a text field has focus) — **Done** (size test in `docs/reviews/pass-8-pip-spike.md`: Windows allows 400×225 and much smaller, and shows only its Close button. P or the right-click entry floats the video edge to edge at 400×225 in the bottom-right corner, then where it was last left. On hover a dark shade at the top holds Back to full window beside Close, with a play button in the middle and a thin line along the bottom to seek. Back, P, a double-click or Close all return to the full window; Esc does not. P is also changeable on the Shortcuts page. Not yet checked on screen) | M |
| 8.2 | Engine hand-over between the main window and the overlay window without a decode restart (swap chain, device and lifetime safety) — **Done** (one window that changes shape instead of two, ADR-0022: the video engine, its render thread and the picture never move, so nothing restarts; spec in `docs/reviews/pass-8-pip-handover-spec.md` covers the order of the switch, closing the small window and the edge cases) | M |
| 8.3 | Tests for the hand-over lifecycle and picture-in-picture state transitions — **Done** (tests for entering and leaving, where the small window opens and how it is remembered, the saved window file, and the video renderer staying on the same device through a shrink and grow. They build; not yet run, on the owner's call) | S |

**Pass 8 means:** The video can float in a small always-on-top window and return to the full window without a stall.

---

### Pass 9: Link Playback (yt-dlp)

Mockups: the link-failure and yt-dlp frames of screen 2 that were waiting for streaming.

| # | Task | Effort |
|:---|:---|:---:|
| 9.1 | Play a pasted link: resolve it through yt-dlp, hand the stream to mpv, and make Play in the Open URL dialog start it (`OpenUrlFlow` takes `streamingAvailable`) — **Done** (resolved with yt-dlp `--dump-json`, passing stream URL and http headers to mpv `loadfile`, `OpenUrlFlow` set to `streamingAvailable: true`) | M |
| 9.2 | Getting stream / still working (10 s) states in the hero, link-failure frames, cancel while resolving, and engine restart keeping the link — **Done** (hero loading spinner with hostname and 10 s "still working" note, failure actions: Retry, Edit link, Open in browser, Cancel; process tree kill on cancel, engine restart preserves original WebLink in PlaybackCarryOver) | M |
| 9.3 | Empty-state hint switches to "Drop a file, paste a link or press Ctrl+O"; recents store links with their title — **Done** (empty-state subtitle updated, Ctrl+V pastes and resolves links directly on home screen, recents store web URLs with video title & duration) | S |
| 9.4 | Clip and frame export from a streamed link, or a clear "save the file first" message — **Done** (clip export blocked for stream sources with neutral toast "Save the file first to export clips"; frame copy Ctrl+C and save Ctrl+Shift+S work via mpv screenshot) | S |
| 9.5 | Tests for link resolving, failure mapping and the dialog flow — **Done** (unit tests for YtDlpArgumentsBuilder, YtDlpErrorClassifier, and YtDlpStreamResolver; all 1066 core tests pass) | S |
| 9.6 | Chapter marks on the seek bar for links that have chapters (title on hover) and Next/Previous chapter keys. Opus designs the marks, Sonnet builds — **Done, on-screen check pending** (2 px gaps at chapter starts, chapter name above the time in the hover bubble, Page Up/Page Down keys; files and links) | S |
| 9.7 | Optional chapter auto-skip: a setting (off by default) with a list of chapter names to skip, such as Sponsor, Intro and Outro, and a small toast when one is skipped — **Done, on-screen check pending** (Settings › Playback toggle and names list; "Skipped X · Back" toast when on; a discreet "Skip X" button when off) | S |
| 9.8 | Quality picker for links (resolution and format, remembered), using the formats yt-dlp already reports — **Done, on-screen check pending** (quality button on the pill for links, menu of sizes plus Audio only, remembered, switches in place at the same position) | S |
| 9.9 | Remember the playback position per link and offer to resume; use YouTube's own subtitle tracks through yt-dlp — **Done, on-screen check pending** (links resume by page address; "Resumed at 12:34 · Start over" toast; YouTube subtitles added to the tracks flyout, automatic ones only in the preferred language) | S |

**Pass 9 means:** Paste a YouTube or other supported link and watch it with the same controls as a local file, with chapters, a quality choice and resume.

SponsorBlock and other online skip lists are parked (see Parked): they need an outgoing network call and a privacy decision.

---

### Pass 10: Precise Clip Export (re-encode)

| # | Task | Effort |
|:---|:---|:---:|
| 10.1 | Export mode choice in the clip drawer: Fast (stream copy, keyframe cuts, as today) or Precise (re-encode) — **Done** (the open clip drawer starts with a Cut control (Fast or Precise) and a size limit (No limit, 10, 25, 50 MB or your own), remembered between sessions, with a hint line and a clear message, plus a disabled Export clip, when the limit is too small for the clip; a saving row shows percent and time left with an always-visible Cancel; a finished Precise clip says which encoder made it; Include Look, keyframe markers and the Video panel Look come with 10.5 to 10.8) | S |
| 10.2 | Re-encode pipeline with hardware encoders (NVENC / QSV / AMF) and an x264 fallback; frame-accurate in and out points — **Done** (Precise export re-encodes to H.264 and AAC so the clip starts and ends on the exact frame; it tries NVENC, then Quick Sync, then AMF, then x264, only counting an encoder after a small test encode succeeds, and falls down the list if one fails mid-export; Fast stays the stream copy) | L |
| 10.3 | Optional size limit for a clip, progress, cancel and cleanup of partial files — **Done** (a size limit sets the video rate from the length, leaving room for 128k sound and a safety margin, and refuses limits that are too small with the smallest possible size; progress reports fraction, speed and time left; cancel stops ffmpeg and its children and deletes the partial file, which is renamed into place only on success) | M |
| 10.4 | Tests for encoder selection, fallback and cancel — **Done** (fake ffmpeg runner: encoder choice and fallback, size maths, argument lists, progress reading, cancel and partial-file cleanup) | S |
| 10.5 | Keyframe markers on the In and Out points in Fast mode, showing where a lossless cut will really land — **Done** (only In needs one, since a lossless cut ends at Out; a faint band and tick on the seek bar show where the cut really starts, and the Fast hint says how early; it looks 10 s back, widening once to 30 s, runs 250 ms after In stops moving, cancels when In moves, and shows nothing for links, Precise mode or when no keyframe is found) | S |
| 10.6 | Video filters in the Video panel: colour-grading presets and LUT looks, sharpen and grain, all applied live to playback. Opus designs the panel and presets, Sonnet builds on `VideoAdjustments` — **Done** (the Video panel has a Look section under the colour sliders: a Grade list with Warm, Cool, Vivid, Teal and orange, Faded film and Black and white, your own `.cube` looks from `%LOCALAPPDATA%\Aether\Looks` (Add a look… copies one in), Sharpen and Grain sliders and Reset look; all apply live, are remembered between files and sessions, and are off by default. One recipe in the core, `VideoLook`, builds the filter chain for mpv and is ready for the export in 10.8; while a Look is on, a hardware decoder switches to its copy-back form) | M |
| 10.7 | Denoise (mpv `hqdn3d`): Off, Light, Medium, Strong. Off by default and meant for machines with a dedicated GPU; check dropped frames with it on before shipping — **Done** (a Denoise control in the Look section: Off, Light, Medium or Strong, using `hqdn3d`, off by default, with a note that it uses more power; it shares the Look's recipe, so the export can include it later. Dropped frames with Strong on 1080p and 4K are still to be measured on a real machine with Diagnostics) | S |
| 10.8 | Option in the clip drawer to bake the chosen filters and denoise into the exported clip (Precise mode only, since a fast cut can't change the picture) — **Done** (an Include Look switch in the open clip drawer, on by default and remembered, bakes the Video panel Look and colour sliders into a Precise clip so it matches what you see; it is greyed in Fast mode, and a hint says the clip will look like the original when nothing is set; zoom, rotation and aspect ratio are not included) | M |
| 10.9 | Tests for filter settings, the export filter chain and the Fast-mode fallback message — **Done** (the colour sliders' mapping to the export, the Look and colour chain in its fixed order, escaping of look file paths, the Include Look setting's default and saving, the filter reaching every encoder's arguments and the export but never a Fast cut, and the hint that explains Fast, a too-small limit, an empty Look or Precise) | S |
| 10.10 | Modern fonts: revisit the typefaces through the tokens and check nothing clips or reflows (timecodes, badge, menus) — **Done** (kept Segoe UI Variable and tuned it through the tokens: headings and caption labels were already Display/SemiBold, timecodes go from 13 to 14 with the same even-width digits and a taller line, and the title badge width, custom options size and a few stray settings now come from tokens; checked in the code that nothing clips, on-screen check pending) | S |
| 10.11 | Settings reachable in full screen without the right-click menu (the title bar and gear are hidden there) — **Done** (already covered by earlier passes, so no code change: in full screen, Ctrl+, (changeable on the Shortcuts page), the pill's ⋯ menu and the sidebar's Settings item all open Settings, which leaves full screen first so the title bar and back arrow are there; checked in the code, on-screen check pending) | S |

**Pass 10 means:** Clips can start and end on any frame, not just keyframes, and can be sized to fit a limit. Playback can be colour graded and denoised, and the clip export can include the same look.

---

### Pass 11: Embedded Kestrel LAN Streamer & Release Verification

| # | Task | Effort |
|:---|:---|:---:|
| 11.1 | `KestrelStreamServer`: lightweight HTTP 206 partial content server with session token auth — **Done** (hardened: Wi-Fi address picked over virtual adapters, bad tokens rejected) | M |
| 11.2 | Minimal HTML5 mobile player shell at `/watch?t={token}` with zero transcoding, plus a notice when the phone browser can’t play the file (HEVC or MKV) — **Done** (includes the notice when the phone browser cannot play the file) | S |
| 11.3 | `QrPairingService`: in-memory SVG/PNG QR code generator with local LAN IP flyout (`S` key) — **Done** (a centred card over the dimmed video, opened by `S`, the right-click Stream item or the rail's Stream button; closes on Esc or an outside click. The server is off until switched on in the card, serves the open local file, and stops on switch-off, when the file closes or another opens, and at exit. Shows the QR code, the address with Copy, the same-Wi-Fi hint, a status line (Off / Waiting for phone / N watching) and plain messages for no network or a busy port. Not yet checked on screen) | S |
| 11.4 | Release hardening: Native AOT build (`dotnet publish -c Release -r win-x64`); fix the Release build's IL2104 trim warnings from `WinRT.Runtime` / `Microsoft.Windows.SDK.NET`, then move CI from Debug to Release — **Done** (Release builds are Native AOT; checks run in Release) | M |
| 11.5 | End-to-end performance audit: cold start < 300ms, zero hot-path GC allocations; confirm the low-pause GC settings (workstation, non-concurrent, SustainedLowLatency) are really configured — **Done** (audit in `docs/reviews/pass-11-final-audit.md`: no blockers, the frame and event paths allocate nothing; the low-pause settings had never been applied and now are, with background collection kept on because SustainedLowLatency needs it; `tools/measure-performance.ps1` measures time to window and dropped frames on the owner's PC, not yet run) | M |
| 11.6 | `EngineResilience`: attach/detach context cleanup, attached core disposal device-loss safety, queue overflow resync, background core destruction — **Done** (after mpv drops events the player re-reads its state; mpv shuts down in the background instead of on the UI thread, and exit waits up to two seconds for it; a failed start no longer leaves the surface on a dead engine; see `docs/reviews/pass-11-engine-resilience-audit.md`) | M |
| 11.7 | `BinaryVerification`: libmpv and ANGLE binary integration, real media decode smoke test — **Done** (libmpv v0.41.0-1122-gaccb7b282 / API 2.5 and ANGLE 2.1 verified loadable with versions reported; headless real media decode smoke test passed with generated ffmpeg clip and clean shutdown; tests skip cleanly when binaries missing; verify-binaries script in tools/) | S |
| 11.8 | `THIRD_PARTY.md` licence and attribution file for libmpv, FFmpeg, yt-dlp, ANGLE and the other bundled parts, included in the installer and portable zip — **Done** (versions filled in. libmpv and FFmpeg are GPL builds, fine under the GPLv3 licence of ADR-0025, with the source offer kept; see `docs/reviews/third-party-notes.md`) | S |
| 11.9 | Self-sufficient yt-dlp: build P8.8 (bundled copy, one-click install, hash check, scheduled updates) — **Done** (the packaging script bundles the pinned yt-dlp 2026.07.04 after checking its SHA-256; Install on the Streaming page and on the link-failure screen downloads the latest release into `%LOCALAPPDATA%\Aether	ools`, checks it against the published SHA-256 and uses it at once; Aether runs the newest of downloaded, bundled and PATH copies; a daily check updates it unless Update automatically is off; uninstall removes the downloaded copy) | M |
| 11.10 | Auto updater: build from `docs/reviews/pass-7-auto-updater-plan.md` (ADR-0021). **Decided:** ships unsigned, off by default until the first signed release, public repo — **Done** (Velopack, with GitHub releases as the feed; Settings › About has Check now, a Restart to update button and an off-by-default Check for updates automatically switch; a tag push builds a draft release; not yet tried against a real release, see ADR-0021) | M |
| 11.11 | Caption buttons ignore transparency: decide between drawing our own caption buttons or accepting them always visible and matching the gear — **Decided:** keep the system buttons always visible and match the gear to them — **Done** (the caption buttons no longer fade with the chrome, and the gear and Back stay visible beside them with the same size, hover and pressed look) | S |
| 11.12 | Settings sections get accessible names for screen readers — **Done** (each Settings page is named after its section, using the existing section titles) | S |
| 11.13 | Set the app's version and publisher before the first release — **Done** (version 1.0.0 with publisher and copyright) | S |
| 11.14 | Taskbar preview: hovering the taskbar icon shows the file name as the title and previous, Play/Pause and next buttons under the live preview, like Spotify's; the buttons follow the player state — **Done** (the preview is titled with the file name; previous and next jump to the neighbouring video in the folder, Play/Pause follows playback, and all three are disabled with no file open) | M |
| 11.15 | ~~**Release blocker:** replace the bundled GPL libmpv with an LGPL build~~ — **Cancelled** (licence switched to GPLv3, ADR-0025, so no LGPL libmpv swap is needed) | — |
| 11.16 | Paste the full GPL-3.0 text into `THIRD_PARTY.md` (it is only a link now) — **Done** (full GPL text is in `LICENSE`) | S |

**Pass 11 means:** Instant mobile pairing via QR code for LAN video streaming, fully verified Native AOT release build with 0 dropped frames.

---

### Pass 12: Themes & Customisation (rest of 1.1)

Design work: Opus plans architecture and tokens, Sonnet / Opus builds. Check blur over live video for stutter before shipping (ADR-0013).

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 12.1 | Light mode completion: Bright frosted cards across all UI elements (player bar, sidebar, menus, toasts, Now Playing, and Video pop-ups built in commits d0b4c55-1a7dc73). Finish remaining flyouts, dialogs, and ensure consistent high-contrast text and glyph contrast in all edge cases. | M | **Done** |
| 12.2 | "Native" look mode: Optional alternate appearance mode in Settings > General: standard Windows 11 Acrylic backdrops, system accent colour (`SystemAccentColor`), and system standard 8 px corner radii for buttons, flyouts, and cards alongside Aether's custom frosted glass styling. | L | **Done** |
| 12.3 | Player bar customisation: Settings > Playback configuration allowing users to customize visible transport buttons and reorder controls (Frame Steppers, A-B Loop, Speed, Quality, Audio/Subtitle tracks, Always-on-top, Chapter Skip). | M | **Done** |
| 12.4 | Real-screen visual check with video blur: Measure frame timing and ensure 0 dropped frames during card resize, pop-up entrance, and theme transitions across 60 Hz, 120 Hz, and 180+ Hz displays. (Verified on 180.00 Hz display: 0 output/decoder drops, 0.091 ms blur pass, plus zero-alloc ANGLE 8 px/24 px radius transition test; 60 Hz and 120 Hz monitors unverified locally.) | S | **Done** |
| 12.5 | Phone streaming v2: Enhanced mobile player shell at `/watch`: smooth touch gestures for seeking and volume, on-screen scrubber bar, lock-screen MediaSession API integration, and connection quality indicator. | M | **Done** |
| 12.6 | Settings layered like Wintoys: section list on Mica Alt, pages on a rounded layer pane with lighter cards, in light and dark; About page reworked with an identity card, a row of link buttons and section headings | S | **Done** |
| 12.7 | Popup blur timing frame sync: The blur behind menus and pop-ups (captions, Video, volume, speed, Open, overflow) shows and leaves a moment before the pop-up itself. Investigate XAML `Popup` open/close transition timing vs ANGLE backdrop blur pass. Either synchronize fade timing to the exact layout render frame or suppress XAML popup entrance animation to ensure zero visual lead/lag. | S | **Done** (causes: WinUI gives a flyout's popup window Windows' own acrylic, which shows the moment the window does, before its content, on top of the render thread's blur; and the flyout's open and close transition ran on its own clock, with `Closed` firing as the close starts. The eight player flyouts now have their transition off and an empty `NoBackdrop`; each presenter waits three frames for its popup window to reach the screen, then it and its blur fade in together, and both close at once. Checked over a playing video with timed screen captures: blur and menu arrive within one frame and leave together. `FlyoutXamlTests` keeps both settings) |
| 12.8 | Dark theme fallback bug fix when Windows is in Light theme: With Appearance set to Dark in Settings while Windows is set to Light, Settings cards and certain flyouts still inherit Windows light grey colors. Force app-level `RequestedTheme` on `RootFrame` / `AppWindow` and ensure `ThemeTokens` lookup strictly prioritizes the selected Dark dictionary over system defaults. | S | **Done** (root cause: WinUI builds theme-dictionary brushes on first use and resolves their `{StaticResource}` colour against Windows' theme, not the dictionary's, so a Dark brush first read from code under light Windows took the Light colour. Brushes now hold literal colours; `DesignTokensTests` fails on any reference inside a theme dictionary) |
| 12.9 | Accent colour customization: Add an Accent Colour selector in Settings > Appearance with curated presets (Aether Cyan, Ice Blue, Mint, Amethyst, Sunset, Slate) and custom HEX support, dynamically binding into `AetherFillEmphasisRest` and active toggle indicators. | M | **Done** (ADR-0028: off by default; six presets and any hex colour, set live on the theme brushes. Checked on screen) |
| 12.10 | Title bar custom caption buttons: Replace native OS caption buttons with custom WinUI Fluent caption buttons (Min, Max, Close) that smoothly fade in/out together with the player chrome during video playback instead of staying permanently 100% opaque. | M | **Done** (ADR-0027: the system buttons are hidden and the page's own fade with the chrome; they are registered as the window's caption regions, so Snap Layouts, maximise and minimise stay Windows'. Checked on screen) |
| 12.11 | Full UI surface polish sweep: Tighten spacing, typography, hover/press/focus states, keyboard navigation, token consistency (About page, caption hover glyph), taskbar preview DPI icon scaling, and micro-interactions across transport/seek bar, popups/flyouts, drawers/overlays, Home/Settings, and window chrome/PiP. | M | **Done** |

**Pass 12 means:** Aether can follow Windows or be set to light, dark, native Fluent, or custom accent themes with flawless blur synchronization and zero dropped frames.

---

### Pass 13: Playlist, Queue & Folder Playback Engine (shipped in 1.1.0-preview.2)

One-shot target for Opus: UI-agnostic queue store, folder auto-discovery, smooth auto-advance, and sliding playlist drawer.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 13.1 | `PlaylistStore` & Queue state machine in `Aether.Core.Playback`: thread-safe model holding ordered playback items (local files and web links), active index, repeat modes (None, Repeat All, Repeat One), shuffle (Fisher-Yates with non-repeating history), and next/previous track resolution. | M | **Done** (`PlaylistStore`; the taskbar buttons and Play next in folder go through it, reading the folder again before each jump. ADR-0026. Repeat and shuffle have no controls until 13.3) |
| 13.2 | Folder auto-discovery & drag-and-drop batch queueing: When opening a single video file, automatically discover and index sibling media files in the same directory in natural numerical/alphabetical sort order. Dropping multiple files or a directory onto the player immediately populates the queue. | M | **Done** (opening a file queues its folder in natural order; dropping several files or folders queues the videos, then each folder's, and keeps that queue rather than reading a folder. Not checked on screen with a real drag) |
| 13.3 | `PlaylistDrawer` UI: Smooth slide-over drawer (accessible via side rail, right-click menu, or hotkey `Q`) showing queued items with file name, duration, active playing indicator, drag-to-reorder, remove button, clear queue, and search filter box. Matches frosted glass theme tokens. | M | **Done** (`PlaylistDrawer`: a card on the right edge with its own blur slot, opened from the sidebar, the right-click menu or Q (Settings › Shortcuts). Rows show the name, the shell's length and the playing one; click plays, drag reorders while no filter is on, × removes; shuffle, repeat (off, all, this video) and clear. An edited queue stops following the folder. Repeat on plays on at the end of a file even with Play next in folder off. `QueueRowsTests`; checked on screen) |
| 13.4 | Seamless auto-advance across tracks: On `MPV_EVENT_END_FILE`, automatically transition to the next queue item without tearing or window reconstruction. Carry over player volume, speed, audio/subtitle preferences, and aspect ratio. | S | **Done** (the next file is loaded into the same engine, so volume and speed already carry; the audio and subtitle the user picked are matched in the next file by language, title and forced flag (`TrackPreference`), and zoom, rotation and aspect are kept. Track matching is unit-tested; not checked on screen) |
| 13.5 | Windows Media Transport & Taskbar thumbnail integration: Wire playlist Previous (`Ctrl+Left`) and Next (`Ctrl+Right`) actions to system media keys (`MediaNextTrack`, `MediaPreviousTrack`) and taskbar thumbnail preview navigation buttons. | S | **Done** (Ctrl+Left and Ctrl+Right already skip 30 s, so next and previous default to N and Shift+N, plus the media Next and Previous keys, and Play/Pause takes the media key too; all are in Settings › Shortcuts. The taskbar buttons step the same queue. Media keys work while Aether has focus; system-wide media controls are not wired) |
| 13.6 | Test suite for Playlist & Queue: Unit tests for playlist navigation, wrap-around, repeat modes, shuffle randomness and idempotency, natural file sorting, and transition error handling. | S | **Done** (`PlaylistStoreTests`: order, ends, wrap, Repeat One on end and on skip, shuffle covering every item once and reshuffling each round, re-reads keeping the order, duplicates, remove, move, select, concurrent use; `FolderPlaylistTests` for natural sorting) |

**Pass 13 means:** Continuous playback across entire series or folders with an intuitive sliding playlist drawer and full media key integration.

---

### Pass 14: Advanced Audio Suite — Equalizer, Compressor & Multi-Track Mixer (shipped in 1.1.0-preview.2)

One-shot target for Opus: Real-time libmpv audio filter graphs (`lavfi`), 10-band graphic EQ, loudness normalization, and OBS multi-track VoD mixing.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 14.1 | 10-band graphic equalizer engine in `Aether.Core.Playback`: Construct real-time mpv filter graphs via `lavfi=[equalizer=...]` with standard frequency bands (31 Hz, 62 Hz, 125 Hz, 250 Hz, 500 Hz, 1 kHz, 2 kHz, 4 kHz, 8 kHz, 16 kHz), +/-12 dB gain sliders, and preamp gain. | M | **Done** (`Equalizer`: a preamp and ten octave-wide peaking bands in one labelled `lavfi` graph that always holds all ten, so a slider move is one `af-command` to its band and the sound keeps playing; the filter is added again with the moved curve before the next file loads, since mpv builds each file's filters from their entries. Saved as `audio.equalizer` and `audio.equalizerCurve`; custom `af` options turn it off. Checked against libmpv: targeted `af-command` works, an untargeted one fails on the preamp) |
| 14.2 | Equalizer UI & Presets: Beautiful EQ control panel in Settings > Audio and Tracks Flyout: 10 vertical sliders with dB readout, master preamp, Reset button, and curated presets (Flat, Bass Boost, Vocal Enhancer, Treble Boost, Rock, Electronic, Cinema/Action). Persisted in settings. | M | **Done** (`EqualizerPanel`, the same control in Settings › Audio (under its own switch) and at the foot of the Audio and Subtitles pop-up: preset picker, Reset, the preamp and ten ±12 dB sliders in 0.5 dB steps with a readout each. Moving a slider or picking a preset turns it on; a curve that matches no preset shows as Custom. Each preset lowers the preamp so its peak stays within 3 dB. Checked on screen) |
| 14.3 | Dynamic Range Compression & Night Mode Normalization: Integrate `lavfi=[dynaudnorm]` in Audio settings / flyout. Intelligently compresses deafening explosions and elevates quiet dialogue for late-night viewing without manual volume hunting. | S | **Done** (`NightMode`: `acompressor` takes the peaks down, `dynaudnorm` lifts the quiet parts and `alimiter` keeps the output from clipping, as one labelled filter. A switch in Settings › Audio and in the Audio and Subtitles pop-up, `audio.nightMode`; plain normalisation stays off while it is on. `AudioFiltersMpvTests` loads it in libmpv and checks audio keeps flowing) |
| 14.4 | Multi-Track Audio Mixer: For gameplay recordings (OBS / ShadowPlay) containing separate audio streams (e.g. Track 1 Game, Track 2 Mic, Track 3 Discord, Track 4 Music): expose independent volume faders and mute buttons in the Tracks flyout to mix audio live during playback. | M | **Done** (`TrackMix`: with Mix tracks on (shown for files with two or more audio tracks), every track goes through its own `volume` into `amix` in `lavfi-complex`, 0 to 200%, a muted track held at zero. `af-command` cannot reach that graph, so each change sends the whole graph again, at most every 120 ms. Picking one track ends the mix on it; a new file ends it. Levels are per file and not saved. `AudioFiltersMpvTests` mixes two tracks, changes the levels live and goes back to one; checked on screen) |
| 14.5 | Audio suite test coverage: Unit tests verifying `lavfi` filter syntax generation, dynamic filter changes without engine stall, EQ preset persistence, and multi-track property dispatch. | S | **Done** (`EqualizerTests`, `NightModeTests` and `TrackMixTests` for the filter and graph text in any culture, the live band commands, presets surviving a save and reload, a broken hand-edited curve falling back to flat, and the mix's `lavfi-complex` and `aid` commands, now in `TrackMix.Commands` rather than the session. `AudioFiltersMpvTests` runs the equalizer, night mode and a two-track mix in libmpv and checks the clock and audio output keep going through each live change) |

**Pass 14 means:** Studio-grade audio control with instant 10-band EQ presets, late-night volume compression, and streamer multi-track VoD isolation.

---

### Pass 15: Subtitle Intelligence & Dual Subtitles (shipped in 1.1.0-preview.2)

One-shot target for Opus: Automatic loose-matching of external subtitle files, dual simultaneous subtitles (`secondary-sid`), and interactive searchable transcript timeline.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 15.1 | Smart external subtitle auto-matcher: Automatic scan of media directory for matching subtitle files (`.srt`, `.vtt`, `.ass`, `.sub`) with fuzzy name matching, language tag extraction (`.en`, `.es`, `.ja`, `.forced`), and auto-loading into mpv via `sub-add`. | S | **Done** (`SubtitleFiles`: the video's folder and a Subs or Subtitles folder in it; the same name whatever the case and separators, else the same episode code (S01E02, 1x02), else anything when the video is alone there, never a file named for another video. Language (two-letter, three-letter incl. bibliographic, `pt-BR`), `forced` and `sdh`/`cc` read off the end. Added after load with the file name as title; the preferred language, else an untagged exact match, is turned on unless mpv already picked an embedded one. mpv's own `sub-auto` is off so nothing doubles. Unselected files go in with `auto`: `cached` selects too. Checked on screen) |
| 15.2 | Dual / Secondary Subtitle rendering: Wire libmpv `secondary-sid` in the Tracks flyout: enable selecting a primary subtitle (e.g. English bottom) and a secondary subtitle (e.g. Japanese top) simultaneously for language learners and international viewers. | M | **Done** (Second subtitle, at the top: a list under the subtitles in the Audio and Subtitles pop-up, once a file has two, with Off and every track but the main one, setting `secondary-sid`. `TrackList` now reads `main-selection`, so the second pick is no longer taken for the main one, and an engine restart puts it back (by name for a file). `DualSubtitleTests`; checked on screen) |
| 15.3 | Interactive Subtitle Transcript Pane: Client-side parser for SRT, VTT, and ASS into timestamped text entries. Displays a searchable sidebar pane: type keywords to filter dialog, and click any line to instantly seek the video to that exact frame. | M | **Done** (`Transcript` reads SRT, WebVTT and ASS/SSA into timed plain text, leaving out tags, positioning and ASS drawings. `TranscriptPane` shares the queue drawer's card on the right (Ctrl+T or Transcript in the right-click menu; Q switches between them): every line with its time, a search that keeps lines holding every word, the playing line highlighted and kept in view, a click seeks there. The text is the subtitle on screen when it is text, else a subtitle file, else an embedded text track, which ffmpeg on the PATH writes out as SRT; picture subtitles cannot be read. `TranscriptTests`; checked on screen with an embedded track) |
| 15.4 | Hotkey subtitle synchronization nudging: Shortcuts `[` and `]` nudge subtitle delay by +/-50 ms live with a brief on-screen toast display (`Subtitle delay: +150 ms`). Reset delay with `Shift+[`. | S | **Done** (three new shortcuts in Settings › Shortcuts; each reads the delay from mpv, so the keys and the pop-up's ±0.1 s stepper build on each other, and the pop-up now shows hundredths. WinUI fires no accelerator for a plain punctuation key, so the page matches unhandled key-downs against these three. `TrackDelayTests`, `ShortcutMapTests`; checked on screen) |
| 15.5 | Subtitle test suite: Unit tests for fuzzy subtitle file matching, language code parsing, ASS tag sanitization for transcript preview, and dual-sid property updates. | S | **Done** (`SubtitleFilesTests` for matching by name, episode code and lone video, tags and the `sub-add` plan; `TranscriptTests` for SRT, VTT and ASS (overrides, `\N`, drawings, commas in the text); `DualSubtitleTests` for `main-selection` and the restore commands; `TrackDelayTests` for the nudges. `SubtitlesMpvTests` runs the found-file commands and a secondary subtitle in libmpv: only the preferred file ends up on, and the second subtitle reads back and is put back) |

**Pass 15 means:** Instant subtitle discovery, dual-language learning support, and interactive text search that jumps straight to dialogue in the video.

---

### Pass 16: SponsorBlock & Web Streaming Enhancements (shipped in 1.1.0-preview.2)

One-shot target for Opus: Opt-in SponsorBlock skip engine, visual segment markers on `PrecisionSeekBar`, and live stream DVR buffer.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 16.1 | SponsorBlock client engine in `Aether.Core.Playback`: Opt-in service querying `https://sponsor.ajay.app/api/skipSegments?videoID=...` for YouTube links. Parses segment categories (Sponsor, Self-Promotion, Interaction Reminder, Intro/Intermission, Outro/Credits). Off by default with clear privacy notice. | M | **Done** (`SponsorBlock`: the video id from watch, youtu.be, shorts, embed and live links; asks `/api/skipSegments/{hash prefix}` with the first four hex digits of the id's SHA-256 rather than `?videoID=`, so the service sees a bucket of many videos, and picks this one's skip segments out of the reply. Off by default (`streaming.sponsorBlock`); Settings › Streaming says what is sent and has a switch per category and Skip automatically. Checked against a live reply's shape) |
| 16.2 | SponsorBlock visual segments on `PrecisionSeekBar`: Render colored overlay strips across the seek bar representing detected segments (green for sponsor, blue for intro/outro, yellow for self-promo). | S | **Done** (a 4 px strip per segment over the track, in SponsorBlock's own colours (interaction reminders purple), at least 2 px wide and cut at the end of the file (`SeekBarMath.Span`, `SeekBarSpansTests`). Turning SponsorBlock on asks for the playing video at once. Checked on screen with a live YouTube video) |
| 16.3 | Auto-skip & toast notification: When the playhead enters an active segment, automatically seek to segment end (or show a discreet "Skip Sponsor" chip if set to manual). Display a brief toast: "Skipped Sponsor · Back". | S | **Done** (`SegmentSkipper`: a segment is skipped the first time playback is inside it, a resume included, unless the user seeked into it; segments that touch are one jump, and Back plays the segment without skipping it again. With Skip automatically off, the chapters' Skip button offers it instead. `SegmentSkipperTests`; the toast, Back and the button checked on screen with an injected segment, since YouTube streams opened only now and then that day) |
| 16.4 | Live stream DVR buffer & "LIVE" edge badge: Detect live streams from yt-dlp/mpv (`demuxer-cache-state`). Display a pulsating red/green "LIVE" badge on transport, allow scrubbing backward through available DVR cache, and click "LIVE" to jump to the real-time stream edge. | M | **Done** (yt-dlp's `is_live` or `live_status` marks a link live; then the seek bar spans `demuxer-cache-state`'s seekable ranges, read once a second only while live (`LiveWindow`), the clock shows how far behind live ("−0:51"), and a LIVE badge takes the length's place: its dot pulses red at the edge (steady with Windows animations off) and goes grey behind it, and a click jumps back. `LiveStreamTests`; checked on screen with a local live HLS stream) |
| 16.5 | Tests for SponsorBlock & DVR: Unit tests for API JSON parsing, segment collision algorithms, seek threshold triggers, and live cache state tracking. | S | **Done** (`SponsorBlockTests`: video ids from every YouTube link shape, the hash-prefix request, replies parsed and filtered to this video, broken replies and server errors giving nothing, via a fake HTTP handler; `SegmentSkipperTests`: entering, resuming, seeking in, Back, touching and overlapping segments, the tail; `SeekBarSpansTests`; `LiveStreamTests`: `is_live`/`live_status`, the cache window, the edge and the bar mapping; `LiveWindowMpvTests` reads the window from libmpv's own `demuxer-cache-state`) |

**Pass 16 means:** Smart streaming playback that respects the viewer's time with visual sponsor markers, seamless auto-skipping, and full live DVR controls.

---

### Pass 17: DirectX 11 10-bit HDR Pipeline & GPU Diagnostics *(Deferred to v1.2+; 17.4 pulled into Pass 21)*

One-shot target for Opus: `Aether.Core.Interop` DirectX 11 swap chain upgrade, HDR10 wide color gamut metadata pass-through, and real-time GPU frame render time queries.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 17.1 | HDR display capability query: Use `IDXGIOutput6::GetDesc1` in `D3D11DeviceManager` to query monitor color space, peak luminance, and HDR support. Expose `IsHdrAvailable` and `IsHdrActive` to playback settings. | M | Open |
| 17.2 | 10-bit HDR swap chain format: When HDR is active, configure the `IDXGISwapChain1` format to `DXGI_FORMAT_R10G10B10A2_UNORM` and set color space to `DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020` via `IDXGISwapChain3::SetColorSpace1`. | M | Open |
| 17.3 | libmpv HDR metadata pass-through: Pass `target-colorspace-hint=yes` and `target-trc=pq` to libmpv render context to output raw BT.2020 PQ to the 10-bit swap chain; maintain fallback tone-mapping to BT.709 SDR on standard displays. | S | Open |
| 17.4 | Direct3D 11 GPU query engine in Diagnostics (`Ctrl+I`): Implement `ID3D11Query` timestamp disjoint and timestamp queries to compute real GPU frame render duration (ms), unparking the GPU row in the Diagnostics panel. | M | Moved to 21.2 |
| 17.5 | Interop HDR & GPU query test suite: Test DXGI format selection, HDR metadata struct marshaling, mock D3D11 query safety, and SDR fallback behavior. | S | Open |

**Pass 17 means:** True 10-bit HDR10 video presentation with zero banding, native wide color gamut passthrough, and precise hardware GPU frame render timing.

---

### Pass 18: PvP Frame Analysis & Side-by-Side Dual Clip Comparison *(Deferred to v1.2+)*

One-shot target for Opus: Multi-surface synchronization in `Aether.PvP.Review`, synchronized dual-video playback, and paused frame drawing annotations.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 18.1 | Dual video surface layout: Layout mode in `Aether.PvP.Review` / `Aether.App` supporting side-by-side or split-screen presentation with an interactive, draggable vertical split slider comparing two video sources. | M | Open |
| 18.2 | Synchronized dual playback & frame stepping: Lock playheads between both videos with configurable time offset / sync point (e.g. align at timestamp of first hit). Both clips advance, reverse, and frame-step synchronously. | M | Open |
| 18.3 | On-screen canvas annotations on pause: Transparent drawing canvas over the paused frame: draw trajectory arrows, circles, measure pixel distances, and add callout text notes. | M | Open |
| 18.4 | Comparison video & annotated snapshot export: Export side-by-side comparison video using FFmpeg filter complex (`[0:v][1:v]hstack`) or export annotated frame snapshot with annotations baked in at native resolution. | M | Open |
| 18.5 | Tests for dual synchronization & annotation pipeline: Unit tests for dual-clock delta synchronizer, time offset persistence, and annotation drawing serialization. | S | Open |

**Pass 18 means:** Elite competitive analysis toolset with split-screen frame comparison, synchronized stepping, and telestrator-style canvas annotations.

---

### Pass 19: End-to-End UI Automation Test Suite with FlaUI

One-shot target for Opus: Automated integration test harness verifying the unpackaged WinUI 3 app, window lifecycle, and controls.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 19.1 | Test project `tests/Aether.App.UiTests` setup: Configure project with FlaUI (UIA3) targeting the compiled unpackaged `Aether.App.exe`. | S | **Done** (`tests/Aether.App.UiTests` added to `AetherPlayer.sln`/`AetherPlayer.slnx` with `FlaUI.UIA3` 5.0.0, `AetherAppSession` unpackaged launcher/cleanup harness, and `DesktopInput` hardware + window-targeted fallback; ADR-0034) |
| 19.2 | Automated smoke tests: Cold start timing to main window, window maximize/minimize/restore, clean exit, and file launch via command line argument. | M | **Done** (`SmokeTests`: cold start to main window timing, maximize/restore/minimize/restore cycle, CLI video argument playback & transport verification, and exit-code-0 clean exit) |
| 19.3 | Automated controls & navigation tests: Play/Pause toggling via Space key, seek bar dragging, opening Settings via `Ctrl+,`, navigating sections, and verifying right-click flyout display. | M | **Done** (`ControlsAndNavigationTests`: Space play/pause toggling, `PrecisionSeekBar` drag advancing `PositionText`, `Ctrl+,` Settings open + multi-section navigation + `Escape` close, and context menu flyout open/dismiss; surfaced and fixed `MainWindow` exit crash and `SettingsSection.All` Release/AOT marshaling bug) |
| 19.4 | CI test workflow & artifact cleanup: Scripted test execution in GitHub Actions with automatic process termination and test result logging. | S | **Done** (`tools/run-ui-tests.ps1` with TRX logging and unconditional `finally` cleanup, `.github/workflows/ui-tests.yml` uploading `TestResults/ui-tests.trx` with `if: always()` process cleanup, and `--filter "Category!=UI"` in `build-aot.yml`) |

**Pass 19 means:** Automated UI verification guaranteeing zero regressions in the WinUI 3 presentation layer across Windows builds.

---

### Pass 20: Windows Media Integration & .NET 10 Unification

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 20.1 | Global Windows SMTC (System Media Transport Controls): Wire `SystemMediaTransportControls` via `ISystemMediaTransportControlsInterop` for the unpackaged window so media keys (Play/Pause, Next, Previous, Stop) work when Aether is unfocused, and publish live title, source, playback state, and timeline position to Windows 11 Quick Settings and lock-screen Now Playing. | M | **Done** (`SmtcState` in `Aether.Core.Playback`, `WindowsSmtcBridge` in `Aether.App` via raw `ISystemMediaTransportControlsInterop::GetForWindow`, wired to `MainWindow`/`MainPage` including Quick Settings timeline scrubbing; ADR-0029) |
| 20.2 | Unify target frameworks on `.NET 10`: Upgrade `Directory.Build.props`, `Aether.Core.Interop`, `Aether.Core.Playback`, and `Aether.Server.LanHost` from `net9.0` to `net10.0` so the entire solution targets a single SDK and TFM, and update CI workflows and docs (`docs/AGENTS.md`, `README.md`) to match. | S | **Done** (all 8 projects now target `net10.0`; `Directory.Build.props`, `docs/AGENTS.md` and `README.md` updated) |
| 20.3 | Tests & AOT verification for Pass 20: Unit tests for SMTC metadata, timeline, and transport-button state mapping, plus a full Release Native AOT build and test pass on the unified `net10.0` solution. | S | **Done** (`SmtcStateTests`, 1,909 tests passing with 0 warnings and 0 skipped on unified `net10.0`; Release AOT/trim analyzers clean locally, full native AOT link runs on CI `windows-latest` or once VS C++ Build Tools are installed locally) |

**Pass 20 means:** Background media-key control and native Windows 11 Now Playing integration, backed by a single unified `.NET 10` codebase.

---

### Pass 21: Performance, GPU Pipeline & Native AOT Optimization (v1.1.0)

Strict measurable targets: `<250 ms` Native AOT cold start, `0` dropped frames at 1080p/4K/high-Hz with blur active, lower working-set RAM and GC overhead, verified with before/after benchmarks on real hardware.

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 21.1 | Performance baseline & benchmark harness: Expand `tools/measure-performance.ps1` and opt-in telemetry to measure cold start, working-set RAM, GC collections/pauses, GPU frame time, blur pass cost, and dropped frames; capture before/after baselines in `docs/reviews/v1.1-performance-baseline.md`. | S | **Done** (`PerfLog` & `tools/measure-performance.ps1` capture startup/playback memory, GPU avg/max ms, blur pass avg ms, `display_fps`, and GC stats; fixed `DisplayRefresh` fractional/SmoothMotion override & high-Hz fallback; before/after tables recorded in `docs/reviews/v1.1-performance-baseline.md`) |
| 21.2 | GPU render hot path & live GPU diagnostics (includes 17.4): Bypass `VideoFrameCache` offscreen FBO copy whenever no blurred overlay is active/fading (direct-to-backbuffer fast path); add D3D11 timestamp disjoint/timestamp queries (`ID3D11Query`) to report real GPU frame duration (ms) in Diagnostics (`Ctrl+I`); optimize `BackdropBlurPass` multi-card draw overhead. | M | **Done** (Non-blocking 4-slot `D3D11GpuTimer` COM query ring wired into `MpvRenderLoop`, `DiagnosticsPanel`, and `PerfLog`; `AngleMpvRenderBackend` renders straight to back buffer when unblurred with lazy `VideoFrameCache`; `BackdropBlurPass` adds capacity-rounded targets + UV clamping + 3-phase draw batching; ADR-0030; `D3D11GpuTimerTests`, `BackdropBlurPassTests`, `DiagnosticsRowsTests`) |
| 21.3 | XAML visual tree & UI-thread optimization: Defer non-initial overlays, drawers, tour, dialogs, and Settings in `MainPage.xaml` via `x:Load="False"`; eliminate per-layout-pass allocations and redundant backdrop region updates in `MainPage.Backdrop.cs`; audit scrubbing, flyout/drawer transitions, and window resize smoothness to keep animations Composition-driven. | M | **Done** (Deferred 12 non-initial overlays/panels in `MainPage.xaml` with `x:Load="False"`, lazy `SettingsControls.xaml` loading via `App.EnsureSettingsControlsLoaded()`, early `PreloadStartupState()`, 150 ms `RestoreWait`, `_chromeShown` short-circuit & cached clock text in `UpdateClock`, and zero-alloc `PrecisionSeekBar`/`MainWindow` hot paths) |
| 21.4 | Streaming & clip export speed: Migrate `YtDlpStreamResolver` to `ProcessStartInfo.ArgumentList`, optimize yt-dlp resolution flags (`--no-playlist`, format selection), and cache resolved stream metadata/formats in-session for instant quality switches and re-opens; persist probed hardware encoder availability across sessions in `ClipExportService` and reduce keyframe probe overhead. | M | **Done** (`ArgumentList` across `YtDlpStreamResolver`/`YtDlpArgumentsBuilder`/`ExternalTools`; 32-entry Tier 1/Tier 2 LRU cache + `StreamFormatSelector` with VOD/live TTL & `expire=` cap; `FileEncoderCache` with `advapi32.dll` `[LibraryImport]` GPU/ffmpeg SHA-256 fingerprint + parallel probing; zero-decode packet-header `KeyframeProbe` + 8-file LRU interval cache + instant `CutStartTracker` emission) |
| 21.5 | Native AOT release verification & packaging: Verify `tools/package-standalone.ps1 -NativeAot` end-to-end (WinUI 3, libmpv, ANGLE, Kestrel, Velopack, yt-dlp), confirm zero trim/AOT regressions, and validate final before/after benchmark targets. | M | **Done** (Clean Release x64 build passes with 0 warnings across all `.NET 10` AOT/trim analyzers and all 1,975 unit tests passing; `tools/package-standalone.ps1 -SkipZip` verified `Aether.App.exe`, `resources.pri`, `libmpv-2.dll`, ANGLE DLLs, and `yt-dlp 2026.07.04` SHA-256 checksum; ReadyToRun warm median dropped 44.8% from 629 ms to 347 ms with 180 Hz sync and 0 dropped frames; full `-NativeAot` native link verified on CI `windows-latest` since MSVC Build Tools are absent locally) |

**Pass 21 means:** Measurably faster startup, lower memory footprint, zero wasted GPU copies during normal playback, live GPU frame-time diagnostics, and snappier streaming and exports.

---

### Pass 22: OSS Contender UX Features (v1.1.0)

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 22.1 | Seek-bar hover thumbnail previews: On-demand background decoder with LRU frame cache for local files (zero impact on main playback decoder) plus YouTube storyboard sprite support for streamed links when available, rendered cleanly in the hover bubble above `PrecisionSeekBar`. | L | **Done** |
| 22.2 | Audio output device switcher: Enumerate Windows audio endpoints via libmpv `audio-device-list`, expose live device selection in the Audio & Subtitles flyout and Settings › Audio without altering Windows' default device, and preserve selection across engine restarts. | M | **Done** |
| 22.3 | Chapter list quick-jump menu: Add a clickable chapter list menu (accessible from the transport/right-click menu and shortcut) showing all chapter titles, timestamps, and active chapter highlight for instant seeking. | S | **Done** |
| 22.4 | Home screen & Recents upgrade *(mockup-gated)*: Review wireframes comparing subtle enhanced recent rows vs minimalist card grid against Aether's design principles, then add cached video thumbnails and thin resume progress bars to Recents. (Shipped Option B minimalist 3-card 16:9 glass grid with disk-cached thumbnails, duration badge, and thin resume hairline.) | M | **Done** |

**Pass 22 means:** Everyday desktop player conveniences — hover scrub previews, in-app audio device switching, chapter quick-jump, and visual recents — delivered without compromising Aether's minimalist shell.

---

### Pass 23 (A1): Profiling Harness v2 & Startup Surgery (v1.2.0)

*Depends on: Clean `master` (`v1.1.0`). Targets: Warm ReadyToRun `window_shown_ms < 260 ms` (down from 347 ms; Native AOT `< 220 ms`), Release JIT `window_shown_ms < 390 ms` (down from 514 ms), idle private RAM `< 55 MB` (down from 64–70 MB).*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 23.1 | Profiling harness v2: upgrade `PerfLog` and `tools/measure-performance.ps1` to capture phase-level startup timings (`main_ms`, `app_ctor_ms`, `window_created_ms`, `placement_ms`, `first_frame_ms`), steady-state GPU frame-time percentiles (`p50`, `p95`, `p99`, `max`, separating frame #1 cold init from steady-state), and idle/playback working-set & private-bytes snapshots. | M | **Done** (`GpuFrameTimeAccumulator` zero-alloc ring buffer in `Aether.Core.Interop`, QPC phase-level `PerfLog`, upgraded `tools/measure-performance.ps1`, 8 unit tests in `GpuFrameTimeAccumulatorTests`) |
| 23.2 | `DesignTokens.xaml` surgery: audit `src/Aether.App/Theme/DesignTokens.xaml`, prune unused/legacy token aliases, verify token test coverage, and split non-startup styles/templates out of `App.xaml`'s startup path so only Home + Window chrome tokens parse before first frame. | M | **Done** (Pruned 33 dead legacy token aliases, split lazy `Theme/PlayerControls.xaml`, moved Settings-only styles to `SettingsControls.xaml`, deferred `XamlControlsResources`, reverse-order `ThemeTokens` lookup, self-contained `RecentRow.xaml`) |
| 23.3 | Lazy startup singletons & placement fast-path: convert non-critical static stores in `App.xaml.cs` (`ClipShelf`, `ClipExportService`, `ResumeStore`, `ShortcutSettings`) to lazy/on-demand initialization off the UI startup critical path; optimize window-placement loading so `RestorePlacement` never stalls cold start when fast-path cached bounds exist. | M | **Done** (All 7 static stores `Lazy<T>`, named-mutex `SingleInstance` fast path, lazy Velopack & `libmpv-2.dll` load, 25 ms placement fast-path, deferred `MainWindow` non-client/SMTC/refresh/taskbar/HTTP setup) |
| 23.4 | `MainPage.xaml` deferred realization audit: audit `MainPage.xaml` for any remaining eagerly realized controls not visible on initial Home or video-launch frame and defer them with `x:Load="False"`. | S | **Done** (Deferred 14 remaining elements including `VideoSurface`, `Osd`, `Rail`, `RailHandle`, `RecentsPanel`, `SettingsHost`; lazy code-built flyouts; eliminated eager D3D11/DXGI spin-up on idle Home) |
| 23.5 | Startup verification & baseline capture: run Release x64 build (`-warnaserror`), full non-UI tests, FlaUI `SmokeTests`, and record before/after metrics in `docs/reviews/v1.2-perfection-baseline.md`. | S | **Done** (ReadyToRun warm median **242.1 ms** vs 347 ms v1.1.0 / 372.9 ms pre-pass; Release JIT **350.7 ms** vs 514 ms / 629.0 ms; idle private RAM **48.2 MB** JIT / **52.9 MB** R2R; 2,072 non-UI + 6 FlaUI UI tests + 18/18 `--visual-audit` shots green) |

**Pass 23 means:** Granular phase-level startup and percentile GPU profiling, with noticeably snappier cold start and leaner idle memory.

---

### Pass 24 (A2): GPU Frame-Pacing Spikes & Playback Memory Diet (v1.2.0)

*Depends on: Pass 23 (A1). Targets: `0` dropped frames at 1080p60/1080p120/4K with blur active, steady-state GPU `p99 < 8 ms`, zero mid-playback GPU spikes `> 20 ms` (excluding frame #1 cold init), playback private RAM `< 280 MB` (≥20% drop from 325–386 MB).*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 24.1 | GPU spike instrumentation: instrument `MpvRenderLoop`, `AngleBridge`, `DxgiPresenter`, and `BackdropBlurPass` (opt-in under `PerfLog`) to pinpoint every `> 16 ms` GPU spike source (cold ANGLE shader compile, first-frame upload, swapchain `ResizeBuffers`, blur target reallocation, or `D3D11GpuTimer` stall). | M | **Done** (`GpuFrameFlags` / `GpuSpikeReport` opt-in spike attribution in `GpuFrameTimeAccumulator`, `MpvRenderLoop`, `AngleMpvRenderBackend`, `BackdropBlurPass`, `PerfLog`, and `tools/measure-performance.ps1` with `-DefaultSettings`) |
| 24.2 | Eliminate mid-playback GPU spikes: amortize/pre-warm shader compilation cleanly, audit `ResizeInterval` and capacity-rounded blur target growth, and verify zero allocations and zero blocking stalls on the render thread. | M | **Done** (`MPV_RENDER_PARAM_ADVANCED_CONTROL` + `NEXT_FRAME_INFO` interruptible `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` pacing before `D3D11GpuTimer` bracket with `BLOCK_FOR_TARGET_TIME=0`, first-video-frame timing anchor, and `BackdropBlurPass.Prewarm()` — GPU p99 **4.31 ms** / **3.79 ms** `d3d11va`, **0** spikes `> 16 ms` / `> 20 ms`, **0** mid-playback blur allocs) |
| 24.3 | Playback memory footprint diet: inspect mpv backbuffer/demuxer defaults and `d3d11va` surface pool sizing; audit `SeekThumbnailService` (strictly lazy on hover, bounded LRU, prompt disposal on close/idle), `RecentThumbnailCache` decoded sizing/retention during playback, and verify `Aether.Server.LanHost` allocates nothing until streaming is enabled. | M | **Done** (`fbo-format=rgba8` on efficient/balanced, 64 MiB cache / cache÷4 backbuffer, bounded lavc threads & hwdec extra frames, 5 s idle `VideoFrameCache.ReleaseStorage()`, `LocalThumbnailDecoder` immediate teardown on `Reset()` + 20 s idle timeout, lazy `RecentThumbnailCache` `HttpClient`, Home Recents release on playback — private RAM **243.8 MB** R2R / **240.3 MB** JIT, **−30.0%**) |
| 24.4 | Frame-pacing & disposal guards: add unit/benchmark assertions guarding steady-state frame pacing and resource disposal, and log updated playback benchmarks in `docs/reviews/v1.2-perfection-baseline.md`. | S | **Done** (`GpuFrameTimeAccumulatorTests`, `MpvRenderLoopTests`, `LocalThumbnailDecoderMpvTests`, `MpvContextTests`, `MpvSettingsMapTests`, `SettingsStoreTests`; 2,081 non-UI + 6/6 silent FlaUI tests green; benchmarks logged in `docs/reviews/v1.2-perfection-baseline.md`) |

**Pass 24 means:** Rock-solid frame pacing free of mid-playback GPU hitches and a measurably leaner playback memory footprint.

---

### Pass 25 (A3): Full-Matrix Visual, Motion & Accessibility Perfection (v1.2.0)

*Depends on: Pass 23 (A1). Gate: `--visual-audit` reports `0` layout/overlap violations across full matrix, independent visual QA sign-off, FlaUI suite green.*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 25.1 | Full-matrix `--visual-audit`: extend `MainPage.VisualAudit.cs` to capture and verify telemetry across 3 Themes (Dark, Light, OLED) × 2 Look Modes (Aether Frosted Glass, Windows Native) × 3 Breakpoints (Compact `640×400`, Standard `1280×720`, Wide/Fullscreen + PiP `400×225`) across all Home, Playing, flyout, drawer, dialog, Settings, and Tour surfaces. | M | **Done** (71-shot matrix in `MainPage.VisualAudit.cs` with `LookMode`, `WindowMode`, full-`Osd` popup overlap check, window/Settings overflow telemetry, and exact 0-px shell-to-video registration; `0` failed/blank/overlap/overflow violations) |
| 25.2 | Visual defect & contrast polish: fix every overlap, clipping, contrast ratio (`>= 4.5:1` for text), corner-radius mismatch, and backdrop-blur sync defect surfaced by `manifest.json` and screenshot review. | M | **Done** (Compact `640×400` Home & Settings responsive layout fixes, Tour `Osd` clearance, context-menu transport suppression, `>= 4.5:1` WCAG secondary/bar/selected-row/PiP contrast tokens & tests, Light Home footer contrast, Native 8 px Home action corners; independent Sol visual QA **APPROVED**) |
| 25.3 | Accessibility, motion & HiDPI polish: give Settings section list items proper UIA accessible names (stop Narrator reading `Aether_App.Settings.SettingsSection`), audit full keyboard-only traversal (`Tab`, `Shift+Tab`, `Esc`, arrow keys) with zero focus traps and crisp focus visuals, verify zero white/black flash on launch/open/theme/fullscreen transitions, and verify `100%`–`200%` HiDPI alignment and taskbar icons. | M | **Done** (`SettingsSection`/`PlaylistDrawerRow`/`TranscriptRow` accessible names + `ContainerContentChanging` UIA wiring + FlaUI assertion, focus visuals & focus entry/restoration, zero-flash DWM dark mode/OLED/letterbox ordering, edge-based `DipRectToClientPixels` caption regions & explicit `WM_DPICHANGED` taskbar DPI pass-through; 2,092 non-UI + 6/6 FlaUI tests green) |

**Pass 25 means:** Pixel-consistent visuals across every theme, look mode, and window size, with complete keyboard traversal and clean screen-reader announcements.

---

### Pass 26 (A4): Architecture Cleanup & Codebase Hygiene (v1.2.0)

*Depends on: Pass 25 (A3). Gate: Release x64 `-warnaserror` clean, full non-UI tests green, zero behavioral regressions.*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 26.1 | `MainPage` cluster simplification: decompose overly dense responsibilities in `MainPage.xaml.cs` and its partials into cohesive, testable coordinators where it genuinely simplifies state ownership (no ceremonial `*Manager`/`*Helper` wrappers). | M | **Done** (Slimmed `MainPage.xaml.cs` by **−62.5%** from 107 KB / 3,039 lines to 40 KB / 1,116 lines across 6 cohesive partials — `Engine`, `OpenUrl`, `Home`, `Volume`, `Chrome`, `OpenAndDrop` — plus extracted unit-tested `StreamFailureMessages` and `VideoViewportFit`) |
| 26.2 | `WatchPage.cs` audit: review `Aether.Server.LanHost/WatchPage.cs` for clean separation or embedded resource packaging, mobile touch/layout polish, CSP/security headers, and zero dead CSS/JS. | S | **Done** (Moved inline HTML/CSS/JS into embedded `WatchPage.html` with pre-compiled single-pass substitution preventing placeholder injection, polished mobile touch/safe-area/landscape/focus CSS & JS, tightened CSP & security headers across all Kestrel endpoints, and expanded `ServerTests`) |
| 26.3 | Invariant & hygiene sweep: verify zero `[DllImport]` (only `[LibraryImport]`), zero managed delegates passed to libmpv, zero `ProcessStartInfo.Arguments` concatenation (only `ArgumentList`), clean `IDisposable`/COM/`SafeHandle` disposal on every native wrapper, and prune dead code, obsolete comments, and unused `Resources.resw` / `DesignTokens.xaml` entries. | M | **Done** (Verified `0` `[DllImport]`, `0` managed libmpv delegates, `0` `.Arguments` concatenations; fixed native disposal/lifecycle gaps in `AngleBridge`, `DxgiPresenter`, `VideoFrameCache`, `BackdropBlurPass`, `LocalThumbnailDecoder`, and `MainPage`; pruned dead keys/tokens/methods; 2,114 non-UI + 6/6 FlaUI tests green) |

**Pass 26 means:** A cleaner, leaner, strictly invariant-compliant codebase ready for long-term maintenance and reuse.

---

### Pass 27 (A5): Edge-Case Hardening & Soak Stress Testing (v1.2.0)

*Depends on: Pass 24 (A2), Pass 26 (A4). Gate: all unit + stress + FlaUI tests pass 3 consecutive clean runs with zero flakes and zero orphan processes.*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 27.1 | Resilience & soak test suite: add unit and FlaUI soak tests covering rapid open/close/next/previous queue switching, rapid seek-bar scrubbing, rapid PiP ↔ Fullscreen ↔ Settings ↔ Theme/Look transitions, engine restart mid-playback/mid-stream/at EOF, audio endpoint hot-unplug fallback, difficult media (rotated `90°`/`270°`, VFR, audio-only, missing audio, Unicode & `>260`-char paths, corrupt/truncated containers), and yt-dlp timeout/offline/cancel with zero orphan child processes. | L | **Done** (`EdgeCaseResilienceTests`, `DifficultMediaMpvTests`, `StreamProcessTreeResilienceTests`, `ClipExportProcessTreeTests`, `SoakAndResilienceUiTests`) |
| 27.2 | Hover-scrub stress hardening: stress-test `SeekThumbnailService` under rapid mouse sweeps on high-bitrate 4K / HEVC / AV1 clips and enforce aggressive stale-request cancellation so rapid scrubbing never queues stale decodes or hitches UI. | M | **Done** (Monotonic `_requestVersion` + immediate `MpvContext.Wakeup()` abort checks across seek/render/copy/emit, `SeekBar.PreviewClosed` cancellation, 4K HEVC rapid-sweep stress test in `LocalThumbnailDecoderMpvTests`) |
| 27.3 | Race, leak & flake fixes: fix every race condition, resource leak, or crash uncovered by the stress suite and verify 3 consecutive clean test runs. | M | **Done** (Fixed stale seek carry-over on open/stop, EOF engine restart carry-over & spurious `FileEnded`/`LoopRestart`, unavailable/hot-unplugged audio device fallback to `auto`, `<longPathAware>` + `MediaPaths` `\\?\` normalization, warm-core file-switch / audio-only / rotated-portrait thumbnail bugs, and process-tree exit/partial cleanup; **3/3 consecutive clean runs**: 2,134 non-UI + 8/8 FlaUI tests, 0 orphans) |

**Pass 27 means:** Battle-tested stability under hostile inputs, rapid state transitions, and extended stress runs with zero leaks or orphan processes.

---

### Pass 28 (A6): Native AOT Verification, Benchmark Report & Pre-Merge Gate (v1.2.0)

*Depends on: Passes 23–27. Gate: full performance report, packaging verification, independent pre-PR diff review, and `pre-merge-gate` clean.*

| # | Task | Effort | Status |
|:---|:---|:---:|:---:|
| 28.1 | Full performance suite & report: run `tools/measure-performance.ps1` for Release JIT, ReadyToRun portable, and `-NativeAot` (when MSVC Build Tools are available locally, else verify AOT/trim analyzers cleanly) and publish complete before/after comparison tables in `docs/reviews/v1.2-perfection-baseline.md`. | M | **Done** (True even-count warm median `first_frame_ms`: **354.2 ms** JIT, **250.9 ms** R2R, **172.4 ms** Native AOT; idle private RAM **47.6 / 51.7 / 43.6 MB**; playback GPU p99 **4.19 / 4.04 / 3.41 ms**, `0/0` spikes on JIT & R2R, 1 external `#860` OS preemption spike on AOT run; playback private RAM **244.3 / 246.5 / 235.9 MB**; full tables in `docs/reviews/v1.2-perfection-baseline.md`) |
| 28.2 | Standalone packaging verification: verify `tools/package-standalone.ps1` end-to-end (portable zip, installer inputs, `resources.pri`, native DLLs, `yt-dlp` SHA-256 verification). | S | **Done** (Fixed `vswhere.exe` PATH lookup for `-NativeAot` and `-SkipZip` wiring in `tools/package-standalone.ps1`; verified both ReadyToRun portable zip `186.72 MB` and Native AOT portable zip `149.37 MB` / native exe `27.83 MB`, `resources.pri`, native DLLs, `yt-dlp 2026.07.04` SHA-256, and 6/6 AOT `--visual-audit` smoke shots) |
| 28.3 | Independent pre-PR review & `pre-merge-gate`: run the full `pre-merge-gate` checklist (Release build, non-UI tests, FlaUI UI tests, roadmap/changelog consistency, authorship audit) and address all Critical/High/Medium findings from independent pre-PR diff review. | M | **Done** (Independent pre-PR diff review **APPROVED** with `0` Critical/High/Medium remaining after single-flight store loading, worker-owned `LocalThumbnailDecoder` teardown, per-launch named-pipe single-instance handoff + deadline/dedup + install-gate locking, `CREATE_SUSPENDED` + `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` Win32 Job Objects, generation-guarded `ClipExportService` pre-warm, and `MediaPaths` normalization; clean Release x64 `--no-incremental -warnaserror` `0` warnings, **2,152** non-UI + **8/8** FlaUI tests green, `-NativeAot` verified) |

**Pass 28 means:** Verified v1.2 perfection metrics, clean packaging, zero review blockers, and a PR-ready `perf/v1.2-perfection` branch awaiting owner approval.

---

### Parked

- **Vulkan swap chain interop (`VK_KHR_win32_surface`):** Experimental alternative to Direct3D 11 for cross-platform research.
- **AV1 hardware encoding in precise export:** When hardware vendor libraries (NVENC/AMF) achieve consistent rate control flags across all generations.
- **A–B loop playback:** Parked to keep the transport minimal while Clip In/Out (`I`/`O`) already marks ranges.
