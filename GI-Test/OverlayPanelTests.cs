using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    // A stale subtitle or name tag can cover the game indefinitely after translation stops.
    [TestClass]
    public class OverlayPanelTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void Paint(MainWindow w, string line)
        {
            typeof(MainWindow).GetField("_predictedContent", Private).SetValue(w, line);
            w.UpdateText(null, null);
        }

        private static void Call(MainWindow w, string method) =>
            typeof(MainWindow).GetMethod(method, Private).Invoke(w, null);

        // Inspect ancestor visibility because the test never shows the window.
        private static bool OnScreen(MainWindow w)
        {
            for (FrameworkElement e = w.SubtitleText; e != null && e is not Window; e = (FrameworkElement)e.Parent)
                if (e.Visibility != Visibility.Visible) return false;
            return true;
        }

        [TestMethod]
        public void ANewSpeakerNeedsAColumnBeforeAPreviewCanCoverTheDialogue()
        {
            RunSta(() =>
            {
                var w = new MainWindow();
                try
                {
                    var spot = new GI_Subtitles.Services.Rendering.DialogueSpot { NameBeside = true };
                    spot.Take(new() { DialogueBlocks = [new() { Text = "Good morning.", BoundingRect = new(80, 20, 200, 30) }] },
                        "Good morning.", 640);
                    typeof(MainWindow).GetField("_spot", Private).SetValue(w, spot);
                    typeof(MainWindow).GetField("_shownEnglish", Private).SetValue(w, spot.English);
                    w.SubtitleBackground.CoversGameText = true;
                    Paint(w, "Dzień dobry!");
                    Assert.AreNotEqual("Dzień dobry!", w.SubtitleText.Text);
                    w.SubtitleBackground.CoversGameText = false;
                    Paint(w, "Dzień dobry!");
                    Assert.AreEqual("Dzień dobry!", w.SubtitleText.Text);
                }
                finally { w.Close(); }
            });
        }

        [TestMethod]
        public void AfterAStop_ThePanelIsNotVisible()
        {
            RunSta(() =>
            {
                var w = new MainWindow();
                try
                {
                    w.OCRTimer.Start();
                    Paint(w, "Ej, poczekaj!");
                    Assert.AreEqual("Ej, poczekaj!", w.SubtitleText.Text);
                    Assert.IsTrue(OnScreen(w), "the line is up while translation runs");

                    w.ForceStopOcr();
                    Assert.IsFalse(OnScreen(w), "the line goes with the stop");
                    w.UpdateText(null, null); // a read that was under way when the player stopped
                    Assert.IsFalse(OnScreen(w), "and does not come back");

                    // The placement preview must survive empty reads before the first dialogue.
                    w.OCRTimer.Start();
                    Call(w, "ShowReadyPlaceholderIfEmpty");
                    string ready = w.SubtitleText.Text;
                    w.UpdateText(null, null);
                    Assert.IsTrue(OnScreen(w) && ready.Length > 0 && w.SubtitleText.Text == ready, "the ready box stays");
                    Paint(w, "Paimon też chce zobaczyć.");
                    Assert.IsTrue(OnScreen(w) && w.SubtitleText.Text == "Paimon też chce zobaczyć.", "until the first line");

                    // A speaker's line, a quiet moment, then narration: the name must not stay above words nobody says.
                    typeof(MainWindow).GetField("lastHeader", Private).SetValue(w, w.HeaderText.Text = "Paimon");
                    w.HeaderText.Visibility = Visibility.Visible;
                    Call(w, "HideAfterQuiet");
                    Paint(w, "Zapada noc.");
                    Assert.IsTrue(OnScreen(w) && w.HeaderText.Visibility != Visibility.Visible, "the old speaker's name is gone");

                    Call(w, "ToggleSubtitles");
                    Paint(w, "Kolejna kwestia.");
                    Assert.IsFalse(OnScreen(w), "the hide key hides the whole panel, new lines too");
                    Call(w, "ToggleSubtitles");
                    Assert.IsTrue(OnScreen(w), "and the same key brings it back");
                    w.ForceStopOcr();
                    Assert.IsFalse(OnScreen(w));
                }
                finally
                {
                    w.OCRTimer.Stop();
                    w.Close();
                }
            });
        }

        // About half the lines lack a study word. Keep the subtitle visible and clear the previous word.
        [TestMethod]
        public void WithWordsOn_EveryLineShowsItsOwnWordOrTheTag()
        {
            const string clues = "We found two clues behind the old bookshelf.", quiet = "Nobody lives in this lighthouse anymore.", doors = "We found two doors.";
            var pack = new Dictionary<string, string>
            {
                [clues] = "Za starym regałem leżały dwa tropy.",
                [quiet] = "Ta latarnia stoi pusta od lat.",
                [doors] = "Znaleźliśmy dwoje drzwi.",
            };
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                GI_Subtitles.Core.Config.Config.Remove(MainWindow.WordSampleStartsKey);
                var settings = new SettingsWindow("2.5.0", null, 1.0) { contentDict = pack, Matcher = new OptimizedMatcher(pack, "EN") };
                var w = new MainWindow();
                void Field(object on, string name, object value) => on.GetType().GetField(name, Private).SetValue(on, value);
                void Read(string line)
                {
                    Field(w, "ocrText", line);
                    w.UpdateText(null, null);
                }
                bool Tag() => w.HeaderText.Visibility == Visibility.Visible && w.HeaderText.Text is "Words" or "Słówka" && w.SubtitleText.Text.Length == 0;
                try
                {
                    Field(w, "data", settings);
                    Field(settings, "_canShowLearnWords", true);
                    settings.LearnWordsOnly.IsChecked = true;
                    w.OCRTimer.Start();
                    Call(w, "ShowReadyPlaceholderIfEmpty");
                    StringAssert.Contains(w.SubtitleText.Text, "→", "the sample shows what a word looks like");
                    Read(quiet);
                    Assert.IsTrue(OnScreen(w) && Tag(), "a line with no word: the tag alone, the sample is gone");
                    Read("");
                    Assert.IsTrue(Tag(), "one empty read takes nothing away");
                    Read(clues);
                    Assert.AreEqual("clues → tropy", w.SubtitleText.Text);
                    Assert.AreNotEqual(Visibility.Visible, w.HeaderText.Visibility, "the tag gives way to the pair");
                    Read(clues[..^12]);
                    Assert.AreEqual("clues → tropy", w.SubtitleText.Text, "one bad read of a finished line does not blink its word away");
                    Call(w, "HideAfterQuiet");
                    Read(quiet);
                    Assert.IsTrue(Tag(), "the last word does not come back under the next line's tag");
                    Call(w, "HideAfterQuiet");
                    Assert.IsFalse(OnScreen(w), "the tag goes at once when the conversation ends, not as an empty box");

                    settings.LearnBothLines.IsChecked = true;
                    Read(clues);
                    Assert.AreEqual(pack[clues], w.SubtitleText.Text, "the whole line stays");
                    Assert.AreEqual("clues → tropy", w.SubtitleBackground.WordText.Text);
                    Assert.AreNotEqual(Visibility.Visible, w.HeaderText.Visibility);
                    Call(w, "HideAfterQuiet");
                    settings.LearnWordsOnly.IsChecked = true;
                    Read("");
                    Assert.IsTrue(OnScreen(w), "switched while nobody talks: the new choice shows itself");
                    Assert.AreNotEqual(pack[clues], w.SubtitleText.Text, "not the line that went quiet");
                    settings.LearnBothLines.IsChecked = true;
                    Read(quiet);
                    Assert.AreEqual(pack[quiet], w.SubtitleText.Text);
                    Assert.AreEqual("", w.SubtitleBackground.WordText.Text, "a word goes with its line");
                    int Lines() => (int)settings.GetType().GetField("_linesThisSession", Private).GetValue(settings);
                    Assert.AreEqual(5, Lines(), "Start counts lines, with a word or without");
                    Read("We found two c");
                    Assert.AreEqual(6, Lines());
                    Read(doors);
                    Assert.AreEqual(6, Lines(), "a half-typed line guessed wrong is still one line");
                    Read("We found two c");
                    Read("Nobody lives in");
                    Assert.AreEqual(8, Lines(), "lines clicked away while they were typing are lines too");
                }
                finally
                {
                    w.OCRTimer.Stop();
                    settings.LearnFullLines.IsChecked = true;
                    w.Close();
                    settings.Close();
                }
            });
        }
    }
}
