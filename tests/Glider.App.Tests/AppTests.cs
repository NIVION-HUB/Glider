using System.Windows;
using Glider.App;
using Glider.Core;
using Glider.Protocol;
using Xunit;

namespace Glider.App.Tests;

public sealed class AppTests
{
    private static void EnsureAppResources()
    {
        if (System.Windows.Application.Current is null)
        {
            _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }

        var merged = System.Windows.Application.Current!.Resources.MergedDictionaries;
        if (merged.Count == 0)
        {
            merged.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Glider;component/Theme.xaml", UriKind.Absolute)
            });
        }
    }

    [Fact]
    public void GliderVectorGeometry_CreatesFrozenTealDeltaAnchoredAtNoseTip()
    {
        var outer = GliderVectorRenderer.CreateOuterWingGeometry(1.0);
        var facet = GliderVectorRenderer.CreateLowerShadeFacetGeometry(1.0);

        Assert.True(outer.IsFrozen);
        Assert.True(facet.IsFrozen);
        Assert.Equal(3.5, outer.Figures[0].StartPoint.X, 4);
        Assert.Equal(3.5, outer.Figures[0].StartPoint.Y, 4);
    }

    [Fact]
    public void StateColors_MatchImage2LegendPalette()
    {
        Assert.Equal(GliderPalette.Amber, GliderVectorRenderer.ColorsForState(CompanionVisualState.Paused).LightFacet);
        Assert.Equal(GliderPalette.ErrorRed, GliderVectorRenderer.ColorsForState(CompanionVisualState.Error).LightFacet);
        Assert.Equal(GliderPalette.BrightTeal, GliderVectorRenderer.ColorsForState(CompanionVisualState.Idle).LightFacet);
    }

    [Fact]
    public void PopoverStatesSettingsDisclosureAndConfirm_InstantiateAndRespondCleanly()
    {
        Exception? uiError = null;
        var t = new Thread(() =>
        {
            try
            {
                EnsureAppResources();

                var pill = new PillWindow();
                pill.PositionBottomCenter(force: true);
                pill.SetShortcutHint("RightAlt");
                pill.SetRecording(true);
                pill.ApplyCompanionSnapshot(new CompanionSnapshot(CompanionVisualState.Listening, "Listening", "", null, null, false, 0.7, null));
                pill.SetRecording(false);
                pill.SetMenuVisible(true);

                var pop = new PopoverWindow();
                pop.PositionAbovePill(pill.GetCurrentBounds(), force: true);
                Assert.True(pop.Left + pop.Width <= SystemParameters.WorkArea.Right - 15);
                Assert.True(pop.Left >= SystemParameters.WorkArea.Left + 15);
                pop.SetShortcutHint("RightAlt");
                pop.SetConnection("connected", "dry-run · gemini:gemini-3.1-flash-lite");
                pop.ShowAnswer("Test answer");
                pop.ShowTask("Running step");
                pop.ShowTask(null);
                pop.SetRecording(true);
                pop.SetRecording(false);

                var states = new StatesPreviewWindow();
                var settings = new SettingsWindow();
                settings.LoadPreferences(new GliderPreferences
                {
                    MicrophonePriority = [PreferencesService.AutoDetectEntry],
                    PushToTalkShortcut = "RightAlt",
                    HandsFreeShortcut = "DoubleTap:RightAlt"
                });
                settings.SelectStt("gemini:gemini-3.1-flash-lite");
                Assert.Equal("gemini:gemini-3.1-flash-lite", settings.SelectedStt);
                Assert.Contains(PreferencesService.AutoDetectEntry, settings.GetMicrophonePriority());
                var history = new HistoryWindow();
                history.SetItems(["Test task (done)"]);

                var report = DisclosureService.BuildReport(
                    new SessionCreated { Session = "s1", Brain = "glider/0.3", Provider = "gemini:gemini-3.1-flash-lite", Decider = "local", Stt = "off", VoiceLocal = true },
                    "app",
                    "notepad.exe");
                var disc = new DisclosureWindow(report);
                var confirm = new ConfirmWindow(new ConfirmationPromptState("cf1", "c1", "Send message", 5));

                Assert.NotNull(states);
                Assert.NotNull(settings);
                Assert.NotNull(disc);
                Assert.NotNull(confirm);
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(TimeSpan.FromSeconds(8));
        Assert.Null(uiError);
    }
}
