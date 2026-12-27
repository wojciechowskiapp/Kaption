using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test;

/// <summary>The first-visit card on Characters, for whom and how often. The one on Learn: StudyLessonTests.</summary>
[TestClass]
[DoNotParallelize] // builds the real windows
public class PageIntroTests
{
    // Without this a tip the player has read or closed greets them every evening, or lands between them and a build.
    [TestMethod]
    [DataRow("EnterDone", DisplayName = "the setup's last step")]
    [DataRow("OnClosing", DisplayName = "the setup closed early")]
    public void ANewPlayerGetsTheCardForOneVisit_AnExistingOneNever(string finish)
    {
        RunSta(() =>
        {
            using var license = TestProtection.UseFakeLicense();
            Config.Remove(IntroMemory.Key);
            var window = new SettingsWindow("2.5.0", null, 1.0);
            try
            {
                bool? gameRunning = false;
                window.IsGameRunning = () => gameRunning;
                window.CharactersPage.ShowState(CharactersPage.PageState.Ready);
                bool OpenedWithCard()
                {
                    window.NavTabs.SelectedIndex = 0;
                    window.CharactersTab.IsSelected = true;
                    return window.CharactersPage.IntroUp;
                }
                Assert.IsFalse(OpenedWithCard(), "set up before the cards existed");

                FinishFirstSetup(finish);
                gameRunning = true;
                Assert.IsFalse(OpenedWithCard(), "a game is running");
                gameRunning = false;
                Assert.IsTrue(OpenedWithCard());
                window.EndIntroVisit();
                Assert.IsTrue(OpenedWithCard(), "only flicked past the last time");
                window.MarkIntrosSeen();
                Assert.IsTrue(OpenedWithCard(), "it stays for the visit");
                window.EndIntroVisit();
                Assert.IsFalse(OpenedWithCard(), "seen in an earlier visit");

                Config.Remove(IntroMemory.Key);
                FinishFirstSetup(finish);
                Assert.IsTrue(OpenedWithCard());
                window.CharactersPage.Intro.Dismiss.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.IsFalse(window.CharactersPage.IntroUp);
                FinishFirstSetup(finish);
                Assert.IsFalse(OpenedWithCard(), "closed is closed, also after another setup");
            }
            finally { window.RealClose(); }
        });
    }

    /// <summary>The real setup window, with the settings it writes put back.</summary>
    private static void FinishFirstSetup(string how)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        string[] keys = ["SetupCompleted", "SetupDismissed", SettingsWindow.Intro25SeenKey, SettingsWindow.FirstLinePendingKey,
            GI_Subtitles.Services.Detection.DialogueAreaCounters.FirstRunPendingKey, SpotlightRules.SeenWuWaKey, SpotlightRules.SeenEndfieldKey];
        var before = new Dictionary<string, bool>();
        foreach (string key in keys)
            if (Config.Has(key)) before[key] = Config.Get(key, false);
        var setup = new OnboardingWindow(null, OnboardingMode.FirstRun);
        try
        {
            var flow = (OnboardingFlow)typeof(OnboardingWindow).GetField("_flow", Private).GetValue(setup);
            flow.EulaAccepted = flow.SignedIn = flow.KeyReady = true; // far enough to use Kaption
            var step = typeof(OnboardingWindow).GetMethod(how, Private);
            step.Invoke(setup, how == "OnClosing" ? [new System.ComponentModel.CancelEventArgs()] : []);
        }
        finally
        {
            typeof(OnboardingWindow).GetField("_finishing", Private).SetValue(setup, true);
            setup.Close();
            foreach (string key in keys)
                if (before.TryGetValue(key, out bool value)) Config.Set(key, value);
                else Config.Remove(key);
        }
    }

    [TestCleanup]
    public void Cleanup() => Config.Remove(IntroMemory.Key);
}
