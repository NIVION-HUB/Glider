using Glider.Core;
using Glider.Protocol;
using Xunit;

namespace Glider.Core.Tests;

public sealed class CoreTests
{
    [Fact]
    public void CompanionPrecedence_EnforcesPlanSection72()
    {
        var sm = new CompanionStateMachine();
        Assert.Equal(CompanionVisualState.Idle, sm.Snapshot().State);
        Assert.Equal("Follows your cursor", sm.Snapshot().LegendCaption);

        // Resting brain label "Listening" MUST NOT show Listening when hardware mic is closed.
        sm.OnBrainLabel("Listening");
        Assert.Equal(CompanionVisualState.Idle, sm.Snapshot().State);

        // Mic physically open -> Listening; Thinking overrides Listening; Working overrides Thinking.
        sm.OnMicChanged(true, 0.7);
        Assert.Equal(CompanionVisualState.Listening, sm.Snapshot().State);

        sm.OnBrainLabel("Thinking");
        Assert.Equal(CompanionVisualState.Thinking, sm.Snapshot().State);

        sm.OnSafetyStarted("c1", 400, 300);
        Assert.Equal(CompanionVisualState.Working, sm.Snapshot().State);

        // Withdrawing safety preview retracts Working immediately.
        sm.OnSafetyFinished("c1", withdrawn: true);
        Assert.Equal(CompanionVisualState.Thinking, sm.Snapshot().State);

        // Pending confirm / Paused overrides Working & Thinking.
        sm.OnConfirmRequested();
        Assert.Equal(CompanionVisualState.Paused, sm.Snapshot().State);

        // Error overrides everything else.
        sm.OnError("bad sk-1234567890abcdef");
        var errSnap = sm.Snapshot();
        Assert.Equal(CompanionVisualState.Error, errSnap.State);
        Assert.DoesNotContain("sk-1234567890abcdef", errSnap.ErrorMessage ?? "");
        Assert.Contains("[redacted]", errSnap.ErrorMessage ?? "");
    }

    [Fact]
    public void DoneState_NeverShowsForStoppedTasksOrUnackedCommands()
    {
        var sm = new CompanionStateMachine();
        sm.OnCommandDispatched("c1", 10, 20, true);
        sm.OnTaskUpdated("done");
        // Pending command still unacked -> Done must wait.
        Assert.NotEqual(CompanionVisualState.Done, sm.Snapshot().State);

        sm.OnCommandAcknowledged("c1");
        sm.OnTaskUpdated("done");
        Assert.Equal(CompanionVisualState.Done, sm.Snapshot().State);

        // Stopped task must never enter Done.
        sm.OnDonePulseExpired();
        sm.OnTaskUpdated("stopped");
        Assert.Equal(CompanionVisualState.Paused, sm.Snapshot().State);
    }

    [Fact]
    public void ConsentAndModeCoercion_EnforcePrivacyAndSafety()
    {
        var consent = new ConsentService { AllowDriveMode = false };
        Assert.Equal(OperatingMode.DryRun, consent.CoerceEffectiveMode(OperatingMode.Drive, hasBoundPrivateTarget: true));
        Assert.Equal(OperatingMode.DryRun, consent.CoerceEffectiveMode(OperatingMode.Background, hasBoundPrivateTarget: false));
        Assert.Equal(OperatingMode.Background, consent.CoerceEffectiveMode(OperatingMode.Background, hasBoundPrivateTarget: true));
        Assert.Equal(OperatingMode.Guide, consent.CoerceEffectiveMode(OperatingMode.Guide, hasBoundPrivateTarget: false));
        Assert.False(ConsentService.ResolveHeadlessOrTimeoutConfirmation());
    }

    [Fact]
    public void DisclosureService_ComputesRecipientsAndPersistsPerFingerprint()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"glider-disc-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new DisclosureService(tmp);
            var created = new SessionCreated
            {
                Session = "s1",
                Brain = "glider/0.3",
                Provider = "gemini:gemini-3.1-flash-lite",
                Decider = "local",
                Stt = "openai:gpt-4o-mini-transcribe",
                VoiceLocal = false
            };

            var rep1 = DisclosureService.BuildReport(created, "app", "notepad");
            Assert.Equal(["Google"], rep1.ScreenRecipients);
            Assert.Equal(["OpenAI"], rep1.AudioRecipients);
            Assert.False(svc.HasConsented(rep1));

            svc.RecordConsent(rep1);
            Assert.True(svc.HasConsented(rep1));

            // Changing scope from Private notepad -> full screen invalidates consent.
            var rep2 = DisclosureService.BuildReport(created, "screen", null);
            Assert.False(svc.HasConsented(rep2));
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void CommandLedger_DeduplicatesCmdIds()
    {
        var ledger = new CommandLedger(capacity: 2);
        Assert.True(ledger.TryClaim("0001"));
        Assert.False(ledger.TryClaim("0001"));
        Assert.True(ledger.TryClaim("0002"));
        Assert.True(ledger.TryClaim("0003")); // Evicts 0001 past capacity.
        Assert.True(ledger.TryClaim("0001"));
    }

    [Fact]
    public void CommandLineParser_ParsesElementAndRawLines()
    {
        Assert.True(CommandLineParser.TryParse("click 120 340 right x2", out var c1));
        Assert.Equal("click", c1!.Verb);
        Assert.Equal("right", c1.Button);
        Assert.Equal(2, c1.ClickCount);

        Assert.True(CommandLineParser.TryParse("press #4", out var e1));
        Assert.Equal("el_press", e1!.Verb);
        Assert.Equal(4, e1.ElementId);

        Assert.True(CommandLineParser.TryParse("type #2 \"hello world\"", out var e2));
        Assert.Equal("el_type", e2!.Verb);
        Assert.Equal(2, e2.ElementId);
        Assert.Equal("hello world", e2.Text);
    }

    [Fact]
    public void SanitizeFramesHeldReason_StripsControlCharsAndTruncates()
    {
        Assert.Equal("frames held", SessionCoordinator.SanitizeFramesHeldReason(null));
        Assert.Equal("frames held", SessionCoordinator.SanitizeFramesHeldReason("\r\n\t "));
        Assert.Equal(
            "Access is denied. Please check capabilities.",
            SessionCoordinator.SanitizeFramesHeldReason("Access is denied.\r\n\r\nPlease\tcheck capabilities."));

        var longInput = new string('a', 250);
        var sanitized = SessionCoordinator.SanitizeFramesHeldReason(longInput);
        Assert.Equal(200, sanitized.Length);
    }

    [Fact]
    public void PreferencesService_ParsesShortcutsAndPersistsMicPriority()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"glider-prefs-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(PreferencesService.TryParseShortcut("Ctrl+Space", out var ptt));
            Assert.False(ptt.IsDoubleTap);
            Assert.True(ptt.RequireCtrl);
            Assert.Equal(0x20u, ptt.VirtualKey);
            Assert.Equal("Ctrl+Space", ptt.DisplayText);

            Assert.True(PreferencesService.TryParseShortcut("DoubleTap:RightAlt", out var hf));
            Assert.True(hf.IsDoubleTap);
            Assert.Equal(0xA5u, hf.VirtualKey);
            Assert.Equal("Double-tap RightAlt", hf.DisplayText);

            var svc = new PreferencesService(tmp);
            svc.Save(new GliderPreferences
            {
                MicrophonePriority = ["Headset Mic", "Array Mic", PreferencesService.AutoDetectEntry],
                PushToTalkShortcut = "RightAlt",
                HandsFreeShortcut = "Alt+Space",
                ShowFloatingPill = true
            });

            var reloaded = new PreferencesService(tmp);
            Assert.Equal(["Headset Mic", "Array Mic", PreferencesService.AutoDetectEntry], reloaded.Current.MicrophonePriority);
            Assert.Equal("RightAlt", reloaded.Current.PushToTalkShortcut);
            Assert.Equal("Alt+Space", reloaded.Current.HandsFreeShortcut);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
