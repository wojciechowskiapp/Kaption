// Pictures of the PC check's line on Start and the privacy question, both palettes and both languages, for the pull
// request. Output: %TEMP%\kaption-w26\renders\<stamp>\pccheck\. Nothing touches the real profile.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class PcCheckRenderTests
    {
        private static readonly string[] Langs = { "pl-PL", "en-US" };

        [TestMethod]
        public void StartShowsTheLine_AndHidesItWithoutAVerdict()
        {
            var written = new List<string>();
            var exhausted = new PcVerdict(PcVerdictKind.CannotKeepUp, PcReason.RecoveryExhausted);
            var onCpu = new PcReaderState(OnGpu: false, UsableGpu: false, GpuSwitchedOff: false, GpuQuarantined: false);
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in Langs)
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    var tabs = (TabControl)window.FindName("NavTabs");
                    foreach (TabItem t in tabs.Items) if ((string)t.Tag == SettingsNavigation.Home) tabs.SelectedItem = t;

                    var card = (FrameworkElement)window.FindName("PcCheckCard");
                    Assert.AreEqual(Visibility.Collapsed, card.Visibility, "no verdict, no line");

                    SettingsWindow.ApplyPcCheckLineTo(window.FindName, exhausted, onCpu, L);
                    Layout(host, 1280, 800);
                    Assert.AreEqual(Visibility.Visible, card.Visibility);
                    written.Add(SaveReview(Snapshot(host), $"pccheck/start-line-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));

                    SettingsWindow.ApplyPcCheckLineTo(window.FindName, null, onCpu, L);
                    Assert.AreEqual(Visibility.Collapsed, card.Visibility, "a fast PC: gone again");
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void ThePrivacyQuestion_ListsChoices_AllSwitchedOff()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in Langs)
                {
                    var host = LoadLooseWindow("Views/PrivacyQuestionWindow.xaml", lang, out var window, palette);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var rows = PrivacyQuestionWindow.BuildChoices(L);
                    PrivacyQuestionWindow.ApplyTexts(window.FindName, rows, askingAgain: true, L);

                    // The window floats over the app: drawn on the app's background so its shadow and edge show.
                    var stage = new Border { Child = host, Padding = new Thickness(24), UseLayoutRounding = true };
                    foreach (var d in host.Resources.MergedDictionaries.ToList()) stage.Resources.MergedDictionaries.Add(d);
                    stage.SetResourceReference(Border.BackgroundProperty, "BgBrush");
                    Layout(stage, 520 + 48);

                    // A ticked box is no consent: every choice starts off.
                    Assert.IsTrue(rows.Count > 0 && rows.All(r => !r.On), "every switch starts off");
                    var switches = Descendants<CheckBox>(host).ToList();
                    Assert.AreEqual(rows.Count, switches.Count, "one switch per choice");
                    Assert.IsTrue(switches.All(s => s.IsChecked == false));
                    written.Add(SaveReview(Snapshot(stage), $"pccheck/privacy-question-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }
    }
}
