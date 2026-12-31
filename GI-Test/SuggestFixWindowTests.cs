using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;
using Decision = GI_Subtitles.Views.SuggestFixWindow.FixDecision;

namespace GI_Test
{
    [TestClass]
    public class SuggestFixWindowTests
    {
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 3, 18, 0, 0, TimeSpan.Zero);

        private static ShownLine Line(string shown = "Ruszajmy!", string pack = "Ruszajmy!") =>
            new ShownLine("Genshin", "pl", "Let's go!", shown, pack, "Paimon", "Wait for me!", Now.UtcDateTime);

        private static T Find<T>(FrameworkElement root, string name) where T : class =>
            root.FindName(name) as T ?? throw new AssertFailedException($"no {name}");

        /// <summary>Sends nothing, so what was queued stays visible to the test.</summary>
        private sealed class OfflineSender : ISuggestionSender
        {
            public string AccountId => "player";
            public System.Threading.Tasks.Task<SendResult> SendAsync(PendingSuggestion s, System.Threading.CancellationToken ct) =>
                System.Threading.Tasks.Task.FromResult(new SendResult(SendOutcome.RetryLater, "offline"));
        }

        [TestMethod]
        public void Decide_SavesAChange_RevertsToTheSharedText_IgnoresTheRest()
        {
            const string en = "Let's go!";
            Assert.AreEqual(Decision.Unchanged, SuggestFixWindow.Decide(en, "Ruszajmy!", "Ruszajmy!", "Ruszajmy!"));
            Assert.AreEqual(Decision.Unchanged, SuggestFixWindow.Decide(en, "  Ruszajmy!\r\n", "Ruszajmy!", "Ruszajmy!"), "spacing alone is no change");
            Assert.AreEqual(Decision.Unchanged, SuggestFixWindow.Decide(en, "   ", "Ruszajmy!", "Ruszajmy!"), "an empty fix");
            Assert.AreEqual(Decision.Unchanged, SuggestFixWindow.Decide(en, "#Ruszajmy!", "Ruszajmy!", "Ruszajmy!"), "what the server strips is no change");
            Assert.AreEqual(Decision.Save, SuggestFixWindow.Decide(en, "No to w drogę!", "Ruszajmy!", "Ruszajmy!"));
            Assert.AreEqual(Decision.Revert, SuggestFixWindow.Decide(en, "Ruszajmy!", "No to w drogę!", "Ruszajmy!"),
                "the player's own fix is shown and they typed the shared text back");
            Assert.AreEqual(Decision.Save, SuggestFixWindow.Decide("One\ntwo", "Raz\r\ndwa", "Raz\ntrzy", "Raz\ntrzy"));
            Assert.AreEqual("Raz\ndwa", SuggestFixWindow.Clean(" Raz\r\ndwa\r"));
            Assert.AreEqual(Decision.Unchanged, SuggestFixWindow.Decide(en, "Rusz#ajmy! <b>", "Rusz#ajmy! <b>", "Rusz#ajmy! <b>"),
                "a pack text the server would clean is not a change while the box is untouched");
        }

        [TestMethod]
        public void Problem_NamesWhatTheServerWouldRefuse()
        {
            Assert.IsNull(SuggestFixWindow.Problem("One\ntwo", "Raz\ndwa"));
            StringAssert.Contains(SuggestFixWindow.Problem("One\ntwo", "Raz dwa"), "(1)", "the English count of line breaks");
            StringAssert.Contains(SuggestFixWindow.Problem("Deals 1[i]% DMG.", "Zadaje obrażenia."), "1[i]");
            StringAssert.Contains(SuggestFixWindow.Problem("Deals DMG.", "Zadaje 5[i] obrażeń."), "5[i]");
            Assert.IsNotNull(SuggestFixWindow.Problem("Hi.", new string('a', 60)));
        }

        [TestMethod]
        public void Apply_SavesTheFix_AndQueuesTheSuggestion()
        {
            using var dir = new TempFolder();
            var layers = dir.Layers();
            var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
            var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);

            SuggestFixWindow.Apply(Decision.Save, Line(), layers, submitter, " No to w #drogę!\r\n", " brzmi naturalniej ", "Ruszajmy!", Now);

            Assert.AreEqual("No to w drogę!", layers.Resolve("Let's go!", "Ruszajmy!"), "applies at once, cleaned as the server cleans it");
            var fix = layers.UserFixes.Single();
            Assert.AreEqual("Ruszajmy!", fix.Was);
            Assert.AreEqual("Paimon", fix.Speaker);
            Assert.AreEqual("brzmi naturalniej", fix.Note);
            Assert.IsTrue(File.Exists(dir.File("overrides.pl.json")), "and is on disk");

            var queued = queue.Items.Single();
            Assert.AreEqual("player", queued.AccountId);
            Assert.AreEqual(queued.Id, fix.SuggestionId, "removing the fix takes back exactly this request");
            Assert.AreEqual("genshin", queued.Game);
            Assert.AreEqual("pl", queued.Lang);
            Assert.AreEqual("Let's go!", queued.EnText);
            Assert.AreEqual("Ruszajmy!", queued.CurrentText, "what every player sees now, not the player's own fix");
            Assert.AreEqual("No to w drogę!", queued.SuggestedText);
            Assert.AreEqual("Paimon", queued.Speaker);
            Assert.AreEqual("Wait for me!", queued.ContextPrev);
            Assert.AreEqual("brzmi naturalniej", queued.Note);
        }

        [TestMethod]
        public void Apply_SendsTheExactPackKey_EvenWithEdgeWhitespace()
        {
            using var dir = new TempFolder();
            var layers = dir.Layers();
            var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
            var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);
            var line = new ShownLine("Genshin", "pl", "Hmm... ", "Hmm...", "Hmm...", "", null, Now.UtcDateTime);

            SuggestFixWindow.Apply(Decision.Save, line, layers, submitter, "Hmm, no nie wiem...", "", "Hmm...", Now);
            Assert.AreEqual("Hmm... ", queue.Items.Single().EnText, "the server keys the line by the pack key as sent");
            Assert.AreEqual("Hmm, no nie wiem...", layers.Resolve("Hmm... ", "Hmm..."));

            SuggestFixWindow.Apply(Decision.Revert, new ShownLine("Genshin", "pl", "Hmm... ", "Hmm, no nie wiem...", "Hmm...", "", null, Now.UtcDateTime),
                layers, submitter, "Hmm...", "", "Hmm...", Now);
            Assert.AreEqual(0, queue.Count);
        }

        [TestMethod]
        public void Window_ExplainsAFixTheServerWouldRefuse_AndKeepsSaveOff()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var line = new ShownLine("Genshin", "pl", "One more thing.\nListen.", "Jeszcze jedno.\nSłuchaj.", "Jeszcze jedno.\nSłuchaj.",
                    "Paimon", null, Now.UtcDateTime);
                var w = new SuggestFixWindow(line, dir.Layers(), null, IntPtr.Zero);
                try
                {
                    var box = Find<TextBox>(w, "FixBox");
                    var save = Find<Button>(w, "BtnSave");
                    var error = Find<TextBlock>(w, "ErrorText");
                    box.Text = "Jeszcze jedno, słuchaj.";
                    Assert.IsFalse(save.IsEnabled, "one line break short");
                    Assert.AreEqual(Visibility.Visible, error.Visibility);
                    StringAssert.Contains(error.Text, "(1)");
                    box.Text = "Jeszcze jedno.\nPosłuchaj.";
                    Assert.IsTrue(save.IsEnabled);
                    Assert.AreEqual(Visibility.Collapsed, error.Visibility);
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void Apply_Revert_RemovesTheOwnFix_AndTakesBackTheWaitingSuggestion()
        {
            using var dir = new TempFolder();
            var layers = dir.Layers();
            var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
            var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);
            SuggestFixWindow.Apply(Decision.Save, Line(), layers, submitter, "No to w drogę!", "", "Ruszajmy!", Now);

            SuggestFixWindow.Apply(Decision.Revert, Line(shown: "No to w drogę!"), layers, submitter, "Ruszajmy!", "", "Ruszajmy!", Now);
            Assert.AreEqual(0, layers.UserFixCount);
            Assert.AreEqual("Ruszajmy!", layers.Resolve("Let's go!", "Ruszajmy!"));
            Assert.AreEqual(0, queue.Count, "nothing to review any more");
        }

        [TestMethod]
        public void Window_ShowsTheLine_PrefillsTheFix_AndSaveWaitsForAChange()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var w = new SuggestFixWindow(Line(), dir.Layers(), submitter: null, returnFocusTo: IntPtr.Zero);
                try
                {
                    Assert.AreEqual("Let's go!", Find<TextBlock>(w, "EnglishText").Text);
                    Assert.AreEqual("Ruszajmy!", Find<TextBlock>(w, "CurrentText").Text);
                    var speaker = Find<TextBlock>(w, "SpeakerText");
                    Assert.AreEqual("Paimon", speaker.Text);
                    Assert.AreEqual(Visibility.Visible, speaker.Visibility);
                    var box = Find<TextBox>(w, "FixBox");
                    Assert.AreEqual("Ruszajmy!", box.Text, "prefilled with the Polish in use");
                    Assert.AreEqual(SuggestFixWindow.MaxFixLength, box.MaxLength);
                    Assert.AreEqual(SuggestFixWindow.MaxNoteLength, Find<TextBox>(w, "NoteBox").MaxLength);
                    var save = Find<Button>(w, "BtnSave");
                    Assert.IsFalse(save.IsEnabled, "nothing changed yet");
                    box.Text = "No to w drogę!";
                    Assert.IsTrue(save.IsEnabled);
                    box.Text = "   ";
                    Assert.IsFalse(save.IsEnabled, "an empty fix cannot be saved");
                    Assert.IsTrue(Find<Button>(w, "BtnCancel").IsCancel, "Esc cancels");
                    Assert.IsFalse(w.IsUntouched, "edited");
                    box.Text = "Ruszajmy!";
                    Assert.IsTrue(w.IsUntouched, "back as it opened: a newer line may replace it");
                    Find<TextBox>(w, "NoteBox").Text = "uwaga";
                    Assert.IsFalse(w.IsUntouched, "a note counts as work too");
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void Window_ReadsTheLineAsItIsNow_NotAsItWasRecorded()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var layers = dir.Layers();
                layers.SaveUserFix(new UserFix("Let's go!", "No to w drogę!", "Ruszajmy!", "Paimon", "", Now));
                // Recorded before the fix was saved: the overlay showed the pack.
                var w = new SuggestFixWindow(Line(shown: "Ruszajmy!", pack: "Ruszajmy!"), layers, null, IntPtr.Zero);
                try
                {
                    Assert.AreEqual("No to w drogę!", Find<TextBlock>(w, "CurrentText").Text);
                    var box = Find<TextBox>(w, "FixBox");
                    Assert.AreEqual("No to w drogę!", box.Text);
                    box.Text = "Ruszajmy!";
                    Assert.IsTrue(Find<Button>(w, "BtnSave").IsEnabled, "typing the shared text back reverts the fix");
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void Apply_ForALineTheServerDoesNotTake_SavesOnThisPcOnly()
        {
            using var dir = new TempFolder();
            var layers = dir.Layers();
            var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
            var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);
            string longEnglish = new string('x', SuggestionRules.MaxEnglishLength + 1);
            var line = new ShownLine("Genshin", "pl", longEnglish, "y", "y", "", null, Now.UtcDateTime);
            SuggestFixWindow.Apply(Decision.Save, line, layers, submitter, "z", "", "y", Now);
            Assert.AreEqual("z", layers.Resolve(longEnglish, "y"));
            Assert.AreEqual(0, queue.Count, "nothing queued that the server would refuse");
        }

        [TestMethod]
        public void Apply_ForALanguageTheServerDoesNotReview_SavesOnThisPcOnly()
        {
            using var dir = new TempFolder();
            var layers = dir.Layers(lang: "de");
            var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
            var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);
            var line = new ShownLine("Genshin", "de", "Let's go!", "Los geht's.", "Los geht's.", "Paimon", null, Now.UtcDateTime);
            Assert.IsFalse(SuggestFixWindow.Apply(Decision.Save, line, layers, submitter, "Auf geht's.", "", "Los geht's.", Now));
            Assert.AreEqual("Auf geht's.", layers.Resolve("Let's go!", "Los geht's."), "it still works on this PC");
            Assert.AreEqual(0, queue.Count, "nothing queued that the server would answer with 400 and the queue would drop");
        }

        [TestMethod]
        public void Hint_SaysWhereTheFixGoes()
        {
            Assert.AreEqual("fix_Hint", SuggestFixWindow.HintKey("genshin", "pl", "Let's go!"));
            Assert.AreEqual("fix_Hint_OtherLanguage", SuggestFixWindow.HintKey("genshin", "de", "Let's go!"));
            Assert.AreEqual("fix_Hint_LocalOnly", SuggestFixWindow.HintKey("genshin", "pl", new string('x', SuggestionRules.MaxEnglishLength + 1)));
            Assert.AreEqual("fix_Hint_LocalOnly", SuggestFixWindow.HintKey("unknown", "pl", "Let's go!"));

            RunSta(() =>
            {
                using var dir = new TempFolder();
                foreach (var (lang, layers, expected) in new[]
                {
                    ("pl-PL", dir.Layers(), "Trafi też do sprawdzenia"),
                    ("en-US", dir.Layers(), "goes to the community for review"),
                    ("en-US", dir.Layers(lang: "de"), "only reviews Polish"),
                    ("pl-PL", dir.Layers(lang: "de"), "wyłącznie polskie"),
                    ("en-US", dir.Layers("Unknown", "unknown"), "can't be sent for review"),
                })
                {
                    var w = new SuggestFixWindow(Line(), layers, null, IntPtr.Zero);
                    try
                    {
                        Layout(Host(w, "Dark", lang), 560);
                        StringAssert.Contains(Find<TextBlock>(w, "SendHint").Text, expected, $"{lang} {layers.WireGame}/{layers.Lang}");
                    }
                    finally
                    {
                        w.Close();
                    }
                }
            });
        }

        [TestMethod]
        public void Window_WithoutAPackText_FallsBackToWhatWasShown()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var w = new SuggestFixWindow(Line(shown: "Ruszajmy!", pack: ""), dir.Layers(), null, IntPtr.Zero);
                try { Assert.AreEqual("Ruszajmy!", Find<TextBlock>(w, "CurrentText").Text); }
                finally { w.Close(); }
            });
        }

        [TestMethod]
        public void Window_WithoutASpeaker_HidesTheNameRow()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var line = new ShownLine("ZZZ", "pl", "Hm.", "Hm.", "Hm.", "", null, Now.UtcDateTime);
                var w = new SuggestFixWindow(line, dir.Layers("ZZZ", "zzz"), null, IntPtr.Zero);
                try { Assert.AreEqual(Visibility.Collapsed, Find<TextBlock>(w, "SpeakerText").Visibility); }
                finally { w.Close(); }
            });
        }

        [TestMethod]
        public void EarlierLine_ResolvesItsOwnFixAndProtectsEditsAndNotes()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var layers = dir.Layers();
                layers.SaveUserFix(new UserFix("Let's go!", "W drogę!", "Ruszajmy!", "Paimon", "", Now));
                var latest = new ShownLine("Genshin", "pl", "Wait!", "Czekaj!", "Czekaj!", "", "Let's go!", Now.UtcDateTime);
                var w = new SuggestFixWindow([Line(), latest], layers, null, IntPtr.Zero);
                try
                {
                    var previous = Find<Button>(w, "PreviousLine");
                    var next = Find<Button>(w, "NextLine");
                    var fix = Find<TextBox>(w, "FixBox");
                    var note = Find<TextBox>(w, "NoteBox");
                    Assert.IsFalse(next.IsEnabled);
                    previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.IsFalse(previous.IsEnabled);
                    Assert.IsTrue(next.IsEnabled);
                    Assert.AreEqual("Let's go!", Find<TextBlock>(w, "EnglishText").Text);
                    Assert.AreEqual("Wait for me!", w.Line.PrevEn);
                    Assert.AreEqual("W drogę!", fix.Text);
                    Assert.IsFalse(Find<Button>(w, "BtnSave").IsEnabled);
                    note.Text = "Note";
                    Assert.IsFalse(next.IsEnabled);
                    next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual("Let's go!", w.Line.EnKey);
                    note.Clear();
                    fix.Text = "Chodź!";
                    Assert.IsFalse(next.IsEnabled);
                    Assert.IsTrue(Find<Button>(w, "BtnSave").IsEnabled);
                    fix.Text = "W drogę!";
                    Assert.IsTrue(next.IsEnabled);
                    next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual("Wait!", w.Line.EnKey);
                    Assert.AreEqual("Czekaj!", fix.Text);
                    Assert.IsFalse(fix.CanUndo);
                    Assert.AreEqual(Visibility.Collapsed, Find<TextBlock>(w, "SpeakerText").Visibility);
                }
                finally { w.Close(); }
            });
        }

        [TestMethod]
        public void SavingAnEarlierLine_QueuesItsOwnContextAndLeavesTheLatestAlone()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var layers = dir.Layers();
                var queue = new SuggestionQueue(dir.File("community-queue.json"), () => Now);
                var submitter = new SuggestionSubmitter(queue, new OfflineSender(), scheduleRetries: false);
                var latest = new ShownLine("Genshin", "pl", "Wait!", "Czekaj!", "Czekaj!", "", "Let's go!", Now.UtcDateTime);
                var w = new SuggestFixWindow([Line(), latest], layers, submitter, IntPtr.Zero);
                bool closed = false;
                w.Closed += (_, _) => closed = true;
                try
                {
                    Find<Button>(w, "PreviousLine").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Find<TextBox>(w, "FixBox").Text = "No to w drogę!";
                    Find<Button>(w, "BtnSave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (int i = 0; i < 250 && !closed; i++)
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(10);
                    }
                    Assert.IsTrue(closed);
                    Assert.AreEqual("Let's go!", layers.UserFixes.Single().En);
                    var queued = queue.Items.Single();
                    Assert.AreEqual("Wait for me!", queued.ContextPrev);
                    Assert.AreEqual("Paimon", queued.Speaker);
                    Assert.AreEqual("Ruszajmy!", queued.CurrentText);
                }
                finally { if (!closed) w.Close(); }
            });
        }

        [TestMethod]
        public void EditorGrowth_UsesTheSpaceBelowItsTopOnTheCurrentDisplay()
        {
            var area = new System.Drawing.Rectangle(-1600, -900, 1600, 850);
            Assert.AreEqual(480, SuggestFixWindow.HeightLimit(area, -650, 1.25, 420, 650));
            Assert.AreEqual(650, SuggestFixWindow.HeightLimit(area, -900, 1.25, 420, 650));
            Assert.AreEqual(425, SuggestFixWindow.HeightLimit(area, -900, 2, 650, 650));
            Assert.AreEqual(420, SuggestFixWindow.HeightLimit(area, -200, 1.25, 420, 650),
                "dragging the editor partially off screen does not collapse it");
        }

        [TestMethod]
        public void EditorGrowth_DropsTheDragAllowanceAfterBrowsingToAShorterLine()
        {
            var area = new System.Drawing.Rectangle(0, 0, 1600, 1000);
            const double top = 375, scale = 1.25, opening = 650;
            double dragged = SuggestFixWindow.HeightLimit(area, top, scale, opening, opening);
            Assert.AreEqual(opening, dragged, "the editor stays the same size during the drag");
            double afterShortLine = SuggestFixWindow.HeightLimit(area, top, scale, 420, opening);
            Assert.AreEqual(500, afterShortLine, "returning to the long line must keep Save in reach");
            Assert.AreEqual(area.Bottom, top + afterShortLine * scale);
        }

        [TestMethod]
        public void LongLine_ScrollsUnderTheNavigationOnAShortDisplay()
        {
            RunSta(() =>
            {
                using var dir = new TempFolder();
                var longText = string.Join(" ", Enumerable.Repeat("Another line of dialogue.", 40));
                var earlier = new ShownLine("Genshin", "pl", longText, "Tekst", "Tekst", "", null, Now.UtcDateTime);
                var w = new SuggestFixWindow([earlier, Line()], dir.Layers(), null, IntPtr.Zero);
                try
                {
                    var host = Host(w, "Dark", "pl-PL");
                    host.Height = 390;
                    Layout(host, 560);
                    Find<Button>(w, "PreviousLine").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout(host, 560);
                    var scroll = Find<ScrollViewer>(w, "EditorScroll");
                    Assert.IsTrue(scroll.ScrollableHeight > 0);
                    Assert.AreEqual(longText, Find<TextBlock>(w, "EnglishText").Text);
                    Assert.IsFalse(scroll.IsAncestorOf(Find<Button>(w, "NextLine")));
                }
                finally { w.Close(); }
            });
        }

        [TestMethod]
        public void RendersInBothPalettes_WithThePaletteColours()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                using var dir = new TempFolder();
                const string pl = "Podróżniku, musimy się pospieszyć. Zakon Otchłani nie będzie na nas czekał.";
                var line = new ShownLine("Genshin", "pl", "Traveler, we should hurry. The Abyss Order won't wait for us.",
                    pl, pl, "Paimon", null, Now.UtcDateTime);
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var w = new SuggestFixWindow([Line(), line], dir.Layers(), null, IntPtr.Zero);
                    Assert.AreEqual(pl, Find<TextBlock>(w, "CurrentText").Text, "the render shows a real line");
                    Assert.AreEqual(pl, Find<TextBox>(w, "FixBox").Text);
                    var host = Host(w, palette, lang);
                    Layout(host, 560);
                    Assert.AreEqual(lang == "pl-PL" ? "← Poprzednia" : "← Previous",
                        Find<Button>(w, "PreviousLine").Content);
                    double text = RelativeLuminance(Fg(Find<TextBlock>(w, "CurrentText").Foreground));
                    double bg = RelativeLuminance(((SolidColorBrush)host.Background).Color);
                    if (palette == "Dark") Assert.IsTrue(bg < 0.05 && text > 0.4, $"dark: bg {bg:F2}, text {text:F2}");
                    else Assert.IsTrue(bg > 0.85 && text < 0.2, $"light: bg {bg:F2}, text {text:F2}");
                    Assert.IsTrue(ContrastRatio(text, bg) >= 4.5, $"{palette}: readable");
                    written.Add(Save(Snapshot(host), $"window-SuggestFixWindow-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                    w.Close();
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        private static Border Host(Window w, string palette, string lang)
        {
            var content = (UIElement)w.Content;
            var resources = w.Resources;
            w.Content = null;
            w.Resources = new ResourceDictionary();
            var host = new Border { Child = content, UseLayoutRounding = true, SnapsToDevicePixels = true };
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
            host.Resources.MergedDictionaries.Add(resources);
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            host.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
            return host;
        }

        [TestMethod]
        public void MyFixRows_FlattenLineBreaks()
        {
            var rows = SettingsWindow.MyFixRows(new[]
            {
                new UserFix("Line one\nline two", "Raz\r\ndwa", "", "", "", Now),
            });
            Assert.AreEqual("Raz dwa", rows.Single().Text);
            Assert.AreEqual("Line one line two", rows.Single().English);
            Assert.AreEqual("Line one\nline two", rows.Single().Key, "the key stays exact for removal");
            Assert.AreEqual(0, SettingsWindow.MyFixRows(null).Count);
        }
    }

    [TestClass]
    public class MyFixesSettingsTests
    {
        private static void Invoke(SettingsWindow w, string handler, object sender) =>
            typeof(SettingsWindow).GetMethod(handler, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(w, new[] { sender, new RoutedEventArgs() });

        [TestMethod]
        public void MyFixes_ListsTheGamesFixes_AndRemovesOne()
        {
            StringAssert.StartsWith(Path.GetFullPath(TranslationLayerRegistry.DataRoot), Path.GetFullPath(Path.GetTempPath()),
                "tests never touch a real profile");
            RunSta(() =>
            {
                string game = GI_Subtitles.Core.Config.Config.Get("Game", "Genshin") ?? "Genshin";
                string output = GI_Subtitles.Core.Config.Config.Get("Output", "PL") ?? "PL";
                var layers = TranslationLayerRegistry.For(game, output);
                layers.EnsureLoaded();
                foreach (var old in layers.UserFixes) layers.RemoveUserFix(old.En);
                layers.SaveUserFix(new UserFix("Settings test line.", "Linia z testu\nustawień.", "", "", "", DateTimeOffset.UtcNow));

                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    Invoke(w, "MyFixesCard_Loaded", null);
                    var list = (ListView)w.FindName("MyFixesList");
                    var empty = (TextBlock)w.FindName("MyFixesEmpty");
                    // The card reads its files on a pool thread and fills in on the dispatcher.
                    for (int i = 0; i < 1000 && list.ItemsSource == null; i++)
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(20);
                    }
                    var row = ((IEnumerable<SettingsWindow.MyFixRow>)list.ItemsSource).Single();
                    Assert.AreEqual("Linia z testu ustawień.", row.Text);
                    Assert.AreEqual(Visibility.Visible, list.Visibility);
                    Assert.AreEqual(Visibility.Collapsed, empty.Visibility);

                    Invoke(w, "MyFixDelete_Click", new Button { Tag = row.Key });
                    for (int i = 0; i < 1000 && list.Visibility == Visibility.Visible; i++)
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(20);
                    }
                    Assert.AreEqual(0, layers.UserFixCount, "removed from the layers the overlay reads");
                    Assert.AreEqual(Visibility.Collapsed, list.Visibility);
                    Assert.AreEqual(Visibility.Visible, empty.Visibility);
                    Assert.IsFalse(string.IsNullOrWhiteSpace(empty.Text));
                    Assert.IsFalse(empty.Text.Contains("{0}"), "the hotkey is filled in: " + empty.Text);
                    Invoke(w, "MyFixesCard_Unloaded", null);
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void MyFixes_SearchesBothLines_AndRemovesOnlyTheMatchingOriginal()
        {
            RunSta(() =>
            {
                var layers = TranslationLayerRegistry.For(AppConfig.Get("Game", "Genshin") ?? "Genshin",
                    AppConfig.Get("Output", "PL") ?? "PL");
                layers.EnsureLoaded();
                foreach (var old in layers.UserFixes) layers.RemoveUserFix(old.En);
                string start = string.Concat(Enumerable.Repeat("Once the bell rings, meet me at the gate. ", 5));
                string first = start + "The north\nbridge.";
                string second = start + "The south bridge.";
                layers.SaveUserFix(new UserFix(first, "Spotkajmy się\nprzy młynie.", "", "", "", DateTimeOffset.UtcNow));
                layers.SaveUserFix(new UserFix(second, "Spotkajmy się przy stawie.", "", "", "", DateTimeOffset.UtcNow));

                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    Invoke(w, "MyFixesCard_Loaded", null);
                    var list = (ListView)w.FindName("MyFixesList");
                    var search = (TextBox)w.FindName("MyFixesSearch");
                    Assert.AreEqual(2, RowsWhen(list, "Spotkajmy się przy stawie.").Count);
                    Assert.IsNotNull(search, "Find the right line even when the previews look identical");

                    search.Text = "  SOUTH bridge  ";
                    Assert.AreEqual(second, Rows(list).Single().Key);
                    search.Text = "sie przy MLYNIE";
                    Assert.AreEqual(first, Rows(list).Single().Key, "match a translated line across a break without diacritics");
                    search.Text = "no such place";
                    Assert.AreEqual(0, Rows(list).Count);
                    Assert.AreEqual(Visibility.Collapsed, list.Visibility);
                    Assert.AreEqual(Visibility.Visible, ((TextBlock)w.FindName("MyFixesEmpty")).Visibility);
                    search.Clear();
                    Assert.AreEqual(2, Rows(list).Count);

                    search.Text = "north bridge";
                    Assert.AreEqual(first, Rows(list).Single().Key);
                    Layout(list, 400);
                    var toggle = Descendants<System.Windows.Controls.Primitives.ToggleButton>(list)
                        .Single(b => b.DataContext == Rows(list).Single() && b.Visibility == Visibility.Visible);
                    using var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Fix key") { WindowStyle = 0 });
                    double folded = list.DesiredSize.Height;
                    void Enter()
                    {
                        toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter)
                            { RoutedEvent = Keyboard.KeyDownEvent });
                        Layout(list, 400);
                    }
                    Enter();
                    Assert.IsTrue(list.DesiredSize.Height > folded, "Enter reveals the end of the English line");
                    Assert.IsTrue(Descendants<TextBlock>(list).Any(t => t.Text == first));
                    Enter();
                    Assert.AreEqual(folded, list.DesiredSize.Height, 1, "Enter folds the same line again");

                    var remove = Descendants<Button>(list).Single(b => (b.Tag as string) == first);
                    remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (int i = 0; i < 1000 && list.Visibility == Visibility.Visible; i++)
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(20);
                    }
                    Assert.AreEqual(0, Rows(list).Count, "removing the only match keeps the current filter");
                    Assert.AreEqual(second, layers.UserFixes.Single().En, "the similar one is still saved");
                    Assert.AreEqual("north bridge", search.Text);
                    ((Button)w.FindName("MyFixesClear")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual(second, Rows(list).Single().Key);
                    search.Text = "not here";
                    search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Assert.AreEqual(second, Rows(list).Single().Key);
                }
                finally
                {
                    Invoke(w, "MyFixesCard_Unloaded", null);
                    w.Close();
                    foreach (var old in layers.UserFixes) layers.RemoveUserFix(old.En);
                }
            });
        }

        [TestMethod]
        public void MyFixes_FollowsTheGameAndLanguagePickedOnThePage()
        {
            RunSta(() =>
            {
                string game = AppConfig.Has("Game") ? AppConfig.Get<string>("Game", null) : null;
                string output = AppConfig.Has("Output") ? AppConfig.Get<string>("Output", null) : null;
                var genshinPl = TranslationLayerRegistry.For("Genshin", "PL");
                var genshinDe = TranslationLayerRegistry.For("Genshin", "DE");
                var railDe = TranslationLayerRegistry.For("StarRail", "DE");
                var all = new[] { genshinPl, genshinDe, railDe };
                void Clear()
                {
                    foreach (var layers in all)
                    {
                        layers.EnsureLoaded();
                        foreach (var old in layers.UserFixes) layers.RemoveUserFix(old.En);
                    }
                }
                try
                {
                    AppConfig.Set("Game", "Genshin");
                    AppConfig.Set("Output", "PL");
                    Clear();
                    genshinPl.SaveUserFix(new UserFix("Polish line.", "Polska linia.", "", "", "", DateTimeOffset.UtcNow));
                    genshinDe.SaveUserFix(new UserFix("German line.", "Deutsche Zeile.", "", "", "", DateTimeOffset.UtcNow));
                    railDe.SaveUserFix(new UserFix("Rail line.", "Zeile im Zug.", "", "", "", DateTimeOffset.UtcNow));

                    using var license = TestProtection.UseFakeLicense();
                    var w = new SettingsWindow("2.5.0", null, 1.0);
                    try
                    {
                        Invoke(w, "MyFixesCard_Loaded", null);
                        var list = (ListView)w.FindName("MyFixesList");
                        Assert.AreEqual("Polska linia.", RowsWhen(list, "Polska linia.").Single().Text);
                        var search = (TextBox)w.FindName("MyFixesSearch");
                        Assert.IsNotNull(search);
                        search.Text = "polska";

                        var combo = (ComboBox)w.FindName("OutputLanguageCombo");
                        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "DE");
                        Assert.AreEqual("", search.Text, "the old filter must not hide another language's fixes");
                        Assert.AreEqual("Deutsche Zeile.", RowsWhen(list, "Deutsche Zeile.").Single().Text);

                        AppConfig.Set("Game", "StarRail");
                        SyncPicker(w);
                        var row = RowsWhen(list, "Zeile im Zug.").Single();

                        Invoke(w, "MyFixDelete_Click", new Button { Tag = row.Key });
                        for (int i = 0; i < 1000 && list.Visibility == Visibility.Visible; i++)
                        {
                            DoEvents();
                            System.Threading.Thread.Sleep(20);
                        }
                        Assert.AreEqual(0, railDe.UserFixCount, "Remove acts on the pair on screen");
                        Assert.AreEqual(1, genshinDe.UserFixCount, "and on nothing else");
                        Assert.AreEqual(1, genshinPl.UserFixCount);

                        // Off screen the card neither listens nor rebinds; it binds again when it loads.
                        Invoke(w, "MyFixesCard_Unloaded", null);
                        AppConfig.Set("Game", "Genshin");
                        SyncPicker(w);
                        for (int i = 0; i < 25; i++)
                        {
                            DoEvents();
                            System.Threading.Thread.Sleep(20);
                        }
                        Assert.IsFalse(Rows(list).Any(r => r.Text == "Deutsche Zeile."), "not rebound while unloaded");
                        Invoke(w, "MyFixesCard_Loaded", null);
                        Assert.AreEqual("Deutsche Zeile.", RowsWhen(list, "Deutsche Zeile.").Single().Text);
                        Invoke(w, "MyFixesCard_Unloaded", null);
                    }
                    finally
                    {
                        w.Close();
                    }
                }
                finally
                {
                    Clear();
                    if (game == null) AppConfig.Remove("Game"); else AppConfig.Set("Game", game);
                    if (output == null) AppConfig.Remove("Output"); else AppConfig.Set("Output", output);
                }
            });
        }

        private static void SyncPicker(SettingsWindow w) =>
            typeof(SettingsWindow).GetMethod("SyncTranslationPickerState", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(w, null);

        private static IReadOnlyList<SettingsWindow.MyFixRow> Rows(ListView list) =>
            (list.ItemsSource as IEnumerable<SettingsWindow.MyFixRow>)?.ToList() ?? new List<SettingsWindow.MyFixRow>();

        private static IReadOnlyList<SettingsWindow.MyFixRow> RowsWhen(ListView list, string text)
        {
            for (int i = 0; i < 1000; i++)
            {
                var rows = Rows(list);
                if (rows.Any(r => r.Text == text)) return rows;
                DoEvents();
                System.Threading.Thread.Sleep(20);
            }
            throw new AssertFailedException($"My fixes never listed \"{text}\"");
        }
    }

    // The hotkey can replace an untouched suggestion but must never overwrite a draft.
    [TestClass]
    public class FixLineHotkeyWiringTests
    {
        private const int WmHotkey = 0x0312;

        private static bool PressFixHotkey(MainWindow main)
        {
            var wndProc = typeof(MainWindow).GetMethod("WndProc", BindingFlags.Instance | BindingFlags.NonPublic);
            var args = new object[] { IntPtr.Zero, WmHotkey, (IntPtr)HotkeySettingsManager.FixLineHotkeyId, IntPtr.Zero, false };
            wndProc.Invoke(main, args);
            DoEvents();
            return (bool)args[4];
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct LastInputInfo { public uint Size; public uint Time; }

        // This window takes focus. Desktop keystrokes can change the draft even when the test sends no input.
        private static string Describe(SuggestFixWindow w, IReadOnlyList<string> typed)
        {
            string owner = "none";
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out uint pid);
                try { owner = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch (ArgumentException) { owner = "exited"; }
                if (pid == Environment.ProcessId) owner += " (this test process)";
            }
            var last = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
            string idle = GetLastInputInfo(ref last) ? $"{unchecked((uint)Environment.TickCount - last.Time)} ms ago" : "unknown";
            return $"untouched={w.IsUntouched} fix=\"{((TextBox)w.FindName("FixBox")).Text}\" note=\"{((TextBox)w.FindName("NoteBox")).Text}\"" +
                $" active={w.IsActive} foreground={owner} text input=[{string.Join(", ", typed.Select(t => "\"" + t + "\""))}]" +
                $" last desktop input {idle}";
        }

        [TestMethod, DoNotParallelize] // one licence per test process
        public void AnUnfinishedFix_IsOutOfSightWhileItsPlayerIsSignedOut()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var main = new MainWindow { NothingToFixNotice = (_, _) => { } };
                try
                {
                    main.LastShownLine.Record("Genshin", "pl", "Mine.", "Moje.", "Moje.", "Paimon", DateTime.UtcNow);
                    PressFixHotkey(main);
                    var mine = main.OpenFixWindow;
                    ((TextBox)mine.FindName("FixBox")).Text = "Moja wersja.";

                    main.OnSignedOut();
                    PressFixHotkey(main);
                    Assert.IsFalse(mine.IsVisible);

                    GI_Subtitles.App.LicenseService.CurrentActivation.DeviceSessionJwt = "jwt";
                    main.OnSessionRefreshed();
                    Assert.IsTrue(mine.IsVisible);
                    Assert.AreEqual("Moja wersja.", ((TextBox)mine.FindName("FixBox")).Text);
                }
                finally
                {
                    main.OpenFixWindow?.Close();
                    main.Close();
                }
            });
        }

        [TestMethod]
        public void TheHotkey_OpensTheLastLine_ReplacesAnUntouchedWindow_AndKeepsAnEdit()
        {
            RunSta(() =>
            {
                var at = new DateTime(2026, 11, 3, 18, 0, 0, DateTimeKind.Utc);
                var main = new MainWindow();
                var notices = new List<(string Title, string Body)>();
                // The app shows a modal dialog here; a press that comes in while it is up must not stack another.
                main.NothingToFixNotice = (title, body) =>
                {
                    notices.Add((title, body));
                    if (notices.Count == 1) PressFixHotkey(main);
                };
                var open = new List<SuggestFixWindow>();
                SuggestFixWindow Opened()
                {
                    var w = main.OpenFixWindow;
                    if (w != null && !open.Contains(w))
                    {
                        open.Add(w);
                        w.Closed += (s, e) => open.Remove((SuggestFixWindow)s);
                    }
                    return w;
                }
                try
                {
                    Assert.IsTrue(PressFixHotkey(main), "9007 is handled, with no start gates in the way");
                    Assert.IsNull(Opened(), "nothing shown yet: no window");
                    var notice = notices.Single();
                    Assert.AreEqual("No line to fix yet", notice.Title, "said in a dialog, which a full-screen game cannot hide");
                    StringAssert.StartsWith(notice.Body, "Start translating.");
                    Assert.IsFalse(notice.Body.Contains("{0}"), notice.Body);

                    main.LastShownLine.Record("Genshin", "pl", "Hotkey line A.", "Linia A.", "Linia A.", "Paimon", at);
                    PressFixHotkey(main);
                    var first = Opened();
                    Assert.IsNotNull(first);
                    var typed = new List<string>(); // the test never types: anything here came from the desktop
                    first.PreviewTextInput += (s, e) => typed.Add(e.Text);
                    Assert.AreEqual("Hotkey line A.", first.Line.EnKey);
                    Assert.IsTrue(first.IsVisible);
                    PressFixHotkey(main);
                    Assert.AreSame(first, Opened(), "the same line: the open window comes forward");

                    main.LastShownLine.Record("Genshin", "pl", "Hotkey line B.", "Linia B.", "Linia B.", "Paimon", at.AddSeconds(4));
                    string before = Describe(first, typed);
                    PressFixHotkey(main);
                    var second = Opened();
                    Assert.AreNotSame(first, second, "the newer line kept the first window; before the press: " + before);
                    Assert.IsFalse(open.Contains(first), "an untouched window gives way to the newer line");
                    Assert.AreEqual("Hotkey line B.", second.Line.EnKey);
                    Assert.AreEqual("Hotkey line A.", second.Line.PrevEn, "the line before goes along as context");
                    Assert.IsFalse(second.HandleNavigation(Key.Left, Key.None, ModifierKeys.None));
                    Assert.IsTrue(second.HandleNavigation(Key.System, Key.Left, ModifierKeys.Alt));
                    Assert.AreEqual("Hotkey line A.", second.Line.EnKey);
                    Assert.IsTrue(second.HandleNavigation(Key.System, Key.Right, ModifierKeys.Alt));
                    Assert.AreEqual("Hotkey line B.", second.Line.EnKey);

                    ((TextBox)second.FindName("FixBox")).Text = "Linia B, poprawiona.";
                    Assert.IsTrue(second.HandleNavigation(Key.System, Key.Left, ModifierKeys.Alt));
                    Assert.AreEqual("Hotkey line B.", second.Line.EnKey);
                    main.LastShownLine.Record("Genshin", "pl", "Hotkey line C.", "Linia C.", "Linia C.", "", at.AddSeconds(8));
                    PressFixHotkey(main);
                    Assert.AreSame(second, Opened(), "an edit in progress is never thrown away");
                    Assert.IsTrue(second.IsVisible);

                    second.Close();
                    DoEvents();
                    Assert.IsNull(main.OpenFixWindow, "closing frees the slot");
                    PressFixHotkey(main);
                    Assert.AreEqual("Hotkey line C.", Opened().Line.EnKey, "the next press opens the newest line");
                }
                finally
                {
                    foreach (var w in open.ToList()) w.Close();
                    main.Close();
                }
            });
        }
    }

    [TestClass]
    public class FixLineCopyTests
    {

    }
}
