using System.Windows.Automation;
using Glider.Core;
using Glider.Windows;
using Xunit;

namespace Glider.Windows.Tests;

public sealed class WindowsTests
{
    [Fact]
    public void WgcFrameAndPrivateComposite_RedactPasswordsBeforeJpegAndIsolateNonTargetPixels()
    {
        // Background frame with white pixels everywhere (would fail Private if leaked).
        double[] region = [100, 100, 200, 120];
        var targetPixels = new byte[120 * 60 * 4];
        for (var i = 0; i < targetPixels.Length; i += 4)
        {
            targetPixels[i] = 255;     // B
            targetPixels[i + 1] = 255; // G
            targetPixels[i + 2] = 255; // R
            targetPixels[i + 3] = 255; // A
        }
        var targetImg = new BgraFrame(120, 60, targetPixels);
        var composited = BgraFrame.CompositePrivateLayers(
            region,
            [new BgraLayer(targetImg, 120, 110, new PixelRect(120, 110, 120, 60))]);

        // Pixel at (0,0) outside target window MUST stay pure black.
        Assert.Equal(0, composited.Data[0]);
        Assert.Equal(0, composited.Data[1]);
        Assert.Equal(0, composited.Data[2]);

        // Pixel inside target window before password redaction is white (255,255,255).
        var centerBeforeIdx = (30 * composited.Width + 50) * 4;
        Assert.Equal(255, composited.Data[centerBeforeIdx]);

        // Redact password rect covering (140, 125, 40, 20) in screen coords -> black inside region.
        BgraFrame.RedactPasswordRects(composited, region, [new PixelRect(140, 125, 40, 20)]);
        var centerAfterIdx = (30 * composited.Width + 50) * 4;
        Assert.Equal(0, composited.Data[centerAfterIdx]);
        Assert.Equal(0, composited.Data[centerAfterIdx + 1]);
        Assert.Equal(0, composited.Data[centerAfterIdx + 2]);

        var jpeg = composited.EncodeJpeg();
        Assert.True(jpeg.Length > 100);
        Assert.Equal(0xFF, jpeg[0]);
        Assert.Equal(0xD8, jpeg[1]);
    }

    [Fact]
    public void UiaProjection_DropsPasswordFieldsAndDescendantsWhileRecordingMasks()
    {
        var nodes = new[]
        {
            new UiaRawNode(
                ControlType.Window.Id, "Login", "win", "", "Window", null, true, false, 42,
                new PixelRect(0, 0, 800, 600),
                [
                    new UiaRawNode(ControlType.Edit.Id, "Username", "user", "", "Edit", "alice", true, false, 42, new PixelRect(20, 50, 200, 30), []),
                    new UiaRawNode(
                        ControlType.Edit.Id, "Password", "pwd", "", "Edit", "TOP_SECRET", true, true, 42, new PixelRect(20, 100, 200, 30),
                        [
                            new UiaRawNode(ControlType.Text.Id, "NestedSecret", "", "", "Text", null, true, false, 42, new PixelRect(25, 105, 50, 15), [])
                        ]),
                    new UiaRawNode(ControlType.Button.Id, "Sign in", "btn", "", "Button", null, true, false, 42, new PixelRect(20, 150, 100, 32), [])
                ])
        };

        var (elements, masks) = UiaAccessibilityService.ProjectAndRedactTree(nodes, 42, [0, 0, 800, 600], 800, 600, assignNumbers: true);

        Assert.Single(masks);
        Assert.Equal(new PixelRect(20, 100, 200, 30), masks[0]);
        Assert.DoesNotContain(elements, e => e.Id == "pwd" || e.Title == "NestedSecret" || (e.Value?.Contains("TOP_SECRET") ?? false));
        Assert.Contains(elements, e => e.Id == "user" && e.Value == "alice");
        Assert.Contains(elements, e => e.Id == "btn" && e.Role == "button");
    }

    [Fact]
    public void AmbiguousHostsAndModeValidation_EnforcePlanSecurityBoundaries()
    {
        Assert.True(ProcessWindowEnumerator.IsAmbiguousTargetName("WindowsTerminal"));
        Assert.True(ProcessWindowEnumerator.IsAmbiguousTargetName("ApplicationFrameHost.exe"));

        var target = new TargetBinding(100, 12345, "notepad.exe");
        var ctrlS = new ParsedCommand("press", KeyCombo: "ctrl+s");
        var bgCtrlS = BackgroundActionExecutor.ValidateForMode(ctrlS, OperatingMode.Background, target, 1.0);
        Assert.False(bgCtrlS.Ok);

        var guideClick = new ParsedCommand("click", X: 10, Y: 20);
        var guideRes = BackgroundActionExecutor.ValidateForMode(guideClick, OperatingMode.Guide, target, 1.0);
        Assert.False(guideRes.Ok);
        Assert.Equal("guide_refused_input", guideRes.Error);

        var dryRes = BackgroundActionExecutor.ValidateForMode(guideClick, OperatingMode.DryRun, null, 1.0);
        Assert.True(dryRes.Ok);
        Assert.Equal("dry-run", dryRes.ObservedVia);

        var driveTooLong = BackgroundActionExecutor.ValidateForMode(
            new ParsedCommand("type", Text: new string('x', BackgroundActionExecutor.MaxTypeLength + 1)),
            OperatingMode.Drive,
            null,
            1.0);
        Assert.False(driveTooLong.Ok);
        Assert.Equal("type_too_long", driveTooLong.Error);

        var combo = BackgroundActionExecutor.ParseKeyCombo("ctrl+shift+t");
        Assert.Equal([0x11, 0x10, (ushort)'T'], combo);
    }

    [Fact]
    public void AudioRmsComputation_DistinguishesSilenceFromSpeech()
    {
        var silence = new byte[1920];
        Assert.Equal(0.0, AudioCaptureService.ComputeNormalizedRms(silence), 4);

        var tone = new byte[1920];
        short amplitude = 6000;
        for (var i = 0; i < tone.Length; i += 2)
        {
            tone[i] = (byte)(amplitude & 0xFF);
            tone[i + 1] = (byte)(amplitude >> 8);
        }
        Assert.InRange(AudioCaptureService.ComputeNormalizedRms(tone), 0.5, 1.0);
    }

    [Fact]
    public void MicPrioritySelectionAndChordMatching_WorkDeterministically()
    {
        var devices = new[]
        {
            new AudioInputDevice(0, "Array (Intel Smart Sound)"),
            new AudioInputDevice(1, "Headset (realme Buds)")
        };

        Assert.Equal(1, AudioCaptureService.SelectPreferredDeviceId(devices, ["Headset (realme Buds)", "Array (Intel Smart Sound)"]));
        Assert.Equal(0, AudioCaptureService.SelectPreferredDeviceId(devices, ["Missing USB Mic", "Array (Intel Smart Sound)"]));
        Assert.Equal(-1, AudioCaptureService.SelectPreferredDeviceId(devices, [PreferencesService.AutoDetectEntry, "Headset (realme Buds)"]));

        var ctrlSpace = PreferencesService.ParseShortcut("Ctrl+Space");
        Assert.True(SafetyHookService.EvaluateChordMatch(ctrlSpace, 0x20, ctrl: true, shift: false, alt: false, win: false));
        Assert.False(SafetyHookService.EvaluateChordMatch(ctrlSpace, 0x20, ctrl: false, shift: false, alt: false, win: false));

        var rightAlt = PreferencesService.ParseShortcut("RightAlt");
        Assert.True(SafetyHookService.EvaluateChordMatch(rightAlt, 0xA5, ctrl: false, shift: false, alt: true, win: false));
        Assert.False(SafetyHookService.EvaluateChordMatch(rightAlt, 0xA4, ctrl: false, shift: false, alt: true, win: false));
    }

    [Fact]
    public void DpiConverter_HandlesFractionalNegativeOriginAnd100To200Scaling()
    {
        // Secondary left monitor at negative origin (-1920, 0) at 150% scale:
        var (dx, dy) = DpiCoordinateConverter.PhysicalToDip(-1170, 375, dpiScale: 1.5, originPhysX: -1920, originPhysY: 0, originDipX: -1280, originDipY: 0);
        Assert.Equal(-780.0, dx, 3);
        Assert.Equal(250.0, dy, 3);

        // Primary 125% scaling round trip:
        var (dipX, dipY) = DpiCoordinateConverter.PhysicalToDip(1250, 625, 1.25);
        Assert.Equal(1000.0, dipX, 3);
        Assert.Equal(500.0, dipY, 3);
    }

    [Fact]
    public void SafetyHooks_DetectsDoubleEscapeWithinOneSecond()
    {
        double? lastEsc = null;
        Assert.False(SafetyHookService.EvaluateEscapeSequence(ref lastEsc, 10.0));
        Assert.True(SafetyHookService.EvaluateEscapeSequence(ref lastEsc, 10.4));
        Assert.Null(lastEsc);

        Assert.False(SafetyHookService.EvaluateEscapeSequence(ref lastEsc, 20.0));
        Assert.False(SafetyHookService.EvaluateEscapeSequence(ref lastEsc, 21.5)); // > 1.0s expires
    }

    [Fact]
    public void LiveWgcCapture_CheckOnCurrentDesktop()
    {
        using var cap = new WgcCaptureService();
        var displays = cap.GetDisplays();
        Assert.NotEmpty(displays);
        var res = cap.TryCapture(CaptureScope.FullScreen, null, null, 0.1);
        if (res.FramesHeldReason is not null &&
            res.FramesHeldReason.Contains("Windows.Graphics.Capture unavailable", StringComparison.Ordinal))
        {
            // Sandboxed AppContainer lacks graphicsCapture capability; real desktop verified separately.
            Assert.Null(res.Frame);
            return;
        }
        Assert.True(res.Frame is not null, $"Held={res.FramesHeldReason} Err={res.ErrorReason}");
    }
}
