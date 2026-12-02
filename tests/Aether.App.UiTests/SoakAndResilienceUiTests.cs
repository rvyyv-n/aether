using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;

namespace Aether.App.UiTests;

[Trait("Category", "UI")]
public sealed class SoakAndResilienceUiTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "aether-uitests-soak-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AetherAppSession.StopExistingInstances();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void RapidSeekBarDrag_AndKeyboardSeekSpam_DuringPlayback_StaysResponsiveAndExitsCleanly()
    {
        string sampleVideo = AetherAppSession.CreateSampleVideo(_tempDir, durationSeconds: 20);

        using AetherAppSession session = AetherAppSession.Launch(sampleVideo, dismissTourIfShown: false);
        session.FocusMainWindow();
        session.RevealTransportChrome();

        bool playing = Retry.WhileFalse(
            () => session.FindElement("PlayPauseButton")?.Name?.StartsWith("Pause", StringComparison.OrdinalIgnoreCase) == true,
            timeout: TimeSpan.FromSeconds(12),
            interval: TimeSpan.FromMilliseconds(150)).Success;
        Assert.True(playing, "Video did not reach playing state before seek soak.");

        AutomationElement? seekBar = session.WaitForElement("SeekBar", TimeSpan.FromSeconds(5));
        Assert.NotNull(seekBar);

        Rectangle barRect = Rectangle.Empty;
        Retry.WhileFalse(
            () =>
            {
                Rectangle first = seekBar!.BoundingRectangle;
                Thread.Sleep(100);
                Rectangle second = seekBar.BoundingRectangle;
                barRect = second;
                return second.Width > 120 && second.Height > 0 && first == second;
            },
            timeout: TimeSpan.FromSeconds(3),
            interval: TimeSpan.FromMilliseconds(80));
        Assert.True(barRect.Width > 40 && barRect.Height > 0, $"Unexpected SeekBar bounds: {barRect}.");

        // Rapid seek-bar scrubbing back and forth across the timeline during active playback,
        // landing near the middle (~35%) so the subsequent ±5 s keyboard seek spam cannot hit EOF
        // (keep-open pauses at EOF, which would make the final Space press resume instead of pause).
        if (DesktopInput.IsHardwareInputAvailable)
        {
            int centerY = barRect.Top + barRect.Height / 2;
            double[] fractions = [0.20, 0.75, 0.15, 0.85, 0.40, 0.35];
            for (int i = 0; i < fractions.Length - 1; i++)
            {
                var start = new Point(barRect.Left + (int)(barRect.Width * fractions[i]), centerY);
                var end = new Point(barRect.Left + (int)(barRect.Width * fractions[i + 1]), centerY);
                DesktopInput.Drag(session.MainWindow, start, end);
            }
        }
        else if (seekBar!.Patterns.RangeValue.IsSupported)
        {
            var range = seekBar.Patterns.RangeValue.Pattern;
            double max = Math.Max(1.0, range.Maximum);
            foreach (double frac in new[] { 0.20, 0.75, 0.15, 0.85, 0.40, 0.65, 0.30, 0.35 })
            {
                range.SetValue(Math.Round(max * frac, 1));
                Thread.Sleep(35);
            }
        }

        // Keyboard seek spam (Right / Left arrows) interleaved rapidly while playing.
        session.FocusMainWindow();
        for (int i = 0; i < 12; i++)
        {
            DesktopInput.PressKey(session.MainWindow, (i & 1) == 0 ? VirtualKeyShort.RIGHT : VirtualKeyShort.LEFT);
            Thread.Sleep(25);
        }

        // Verify the player shell remained responsive: Space still toggles pause cleanly.
        session.RevealTransportChrome();
        DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.SPACE);
        bool paused = Retry.WhileFalse(
            () => session.FindElement("PlayPauseButton")?.Name?.StartsWith("Play", StringComparison.OrdinalIgnoreCase) == true,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(100)).Success;
        string? buttonName = session.FindElement("PlayPauseButton")?.Name;
        Assert.True(paused, $"Space did not pause playback after rapid seek-bar & keyboard seek spam (PlayPauseButton='{buttonName}').");

        Assert.True(session.CloseCleanly(), "Aether.App did not exit cleanly with code 0 after seek soak.");
    }

    [Fact]
    public void RapidUiStateTransitions_PipFullscreenSettingsAndContextMenu_DuringPlayback_ExitsCleanly()
    {
        string sampleVideo = AetherAppSession.CreateSampleVideo(_tempDir, durationSeconds: 20);

        using AetherAppSession session = AetherAppSession.Launch(sampleVideo, dismissTourIfShown: false);
        session.FocusMainWindow();
        session.RevealTransportChrome();

        bool playing = Retry.WhileFalse(
            () => session.FindElement("PlayPauseButton")?.Name?.StartsWith("Pause", StringComparison.OrdinalIgnoreCase) == true,
            timeout: TimeSpan.FromSeconds(12),
            interval: TimeSpan.FromMilliseconds(150)).Success;
        Assert.True(playing, "Video did not reach playing state before UI state-transition soak.");

        // 3 rapid soak cycles exercising PiP (P) <-> Fullscreen (F) <-> Settings (Ctrl+, / Esc) <-> Context Menu.
        for (int cycle = 0; cycle < 3; cycle++)
        {
            session.FocusMainWindow();

            // 1. Enter PiP (P), then jump directly to Fullscreen (F), then back to normal (Esc).
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.KEY_P);
            Thread.Sleep(160);
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.KEY_F);
            Thread.Sleep(180);
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.ESCAPE);
            Thread.Sleep(180);

            // 2. Toggle PiP on and immediately open Settings (Ctrl+,), verify Settings opened, then close via Esc.
            // Note: Wait on PageTitle / SettingsBackButton (always shown in both wide SectionList and narrow SectionPicker modes).
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.KEY_P);
            Thread.Sleep(150);
            DesktopInput.PressChord(session.MainWindow, VirtualKeyShort.CONTROL, VirtualKeyShort.OEM_COMMA);
            AutomationElement? pageTitle = session.WaitForElement("PageTitle", TimeSpan.FromSeconds(5));
            Assert.NotNull(pageTitle);
            Assert.NotNull(session.WaitForElement("SettingsBackButton", TimeSpan.FromSeconds(3)));

            session.FocusMainWindow();
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.ESCAPE);
            Assert.True(session.WaitUntilGone("PageTitle", TimeSpan.FromSeconds(4)), $"Cycle {cycle}: Settings did not close on Escape.");

            // 3. Open context menu during live playback and dismiss with Escape.
            session.FocusMainWindow();
            Rectangle bounds = session.MainWindow.BoundingRectangle;
            var target = new Point(bounds.Left + Math.Max(80, bounds.Width / 2), bounds.Top + Math.Max(100, bounds.Height / 2));
            DesktopInput.OpenContextMenu(session.MainWindow, target);
            AutomationElement? ctxSettings = session.WaitForElement("CtxSettings", TimeSpan.FromSeconds(4), searchDesktopPopups: true);
            Assert.NotNull(ctxSettings);

            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.ESCAPE);
            Assert.True(session.WaitUntilGone("CtxSettings", TimeSpan.FromSeconds(4), searchDesktopPopups: true),
                $"Cycle {cycle}: Context menu did not dismiss on Escape.");

            // 4. Rapid Fullscreen toggle F -> F.
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.KEY_F);
            Thread.Sleep(160);
            DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.KEY_F);
            Thread.Sleep(160);
        }

        // Confirm window is still healthy and responsive after the soak storm.
        session.FocusMainWindow();
        session.RevealTransportChrome();
        AutomationElement? playBtn = session.WaitForElement("PlayPauseButton", TimeSpan.FromSeconds(5));
        Assert.NotNull(playBtn);

        string beforeName = playBtn!.Name ?? string.Empty;
        DesktopInput.PressKey(session.MainWindow, VirtualKeyShort.SPACE);
        bool toggled = Retry.WhileFalse(
            () => !string.Equals(session.FindElement("PlayPauseButton")?.Name, beforeName, StringComparison.Ordinal),
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(100)).Success;
        Assert.True(toggled, $"Play/Pause did not respond to Space after rapid state transitions (stuck at '{beforeName}').");

        Assert.True(session.CloseCleanly(), "Aether.App did not exit cleanly with code 0 after UI state-transition soak.");
    }
}
