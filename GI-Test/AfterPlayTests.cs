using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    /// <summary>The question after a good session: asked rarely, one at a time, and a no is a no.</summary>
    [TestClass]
    public class AfterPlayTests
    {
        private readonly MemorySettingsStore _store = new();
        private DateTimeOffset _now = new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);

        private readonly System.IO.DirectoryInfo _folder = System.IO.Directory.CreateTempSubdirectory("kaption-after-play-");

        [TestCleanup]
        public void Cleanup()
        {
            if (System.IO.Directory.Exists(_folder.FullName)) _folder.Delete(true);
        }

        private UsageConsent Usage() => new(_store, () => new UsageCounters(_folder.FullName, new[] { "genshin" }, false, () => _now.UtcDateTime));
        private AfterPlay Ask() => new(_store, Usage, () => _now); // a new one each time: the settings are all it knows

        private AfterPlayQuestion Play(int lines = 60, double daysLater = 1)
        {
            Ask().SessionEnded(lines);
            AfterPlayQuestion question = Ask().Question;
            _now = _now.AddDays(daysLater);
            return question;
        }

        [TestMethod]
        public void ANoteIsAskedForAfterTheFirstSession_ThenRarely_ThenNeverAgain()
        {
            Assert.AreEqual(AfterPlayQuestion.None, Play(lines: 3), "three lines say nothing about how it was");
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play());
            Assert.IsTrue(Ask().NoticeOwed);
            Ask().NoticeSent();
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play(), "it waits on Start");
            Assert.IsFalse(Ask().NoticeOwed, "said in the tray once");

            Ask().FeedbackAnswered();
            for (int session = 1; session < AfterPlay.SessionsBetween; session++) Assert.AreEqual(AfterPlayQuestion.None, Play(daysLater: 0.2), $"session {session}");
            Assert.AreEqual(AfterPlayQuestion.None, Play(), "ten sessions in two days are too soon");
            _now = _now.AddDays(AfterPlay.DaysBetween);
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play());
            Assert.IsTrue(Ask().NoticeOwed);

            Ask().NoMoreFeedbackQuestions();
            for (int session = 0; session < 40; session++) Assert.AreEqual(AfterPlayQuestion.None, Play());
        }

        [TestMethod]
        public void SubtitlesSwitchedOffAndOnAreOneSession()
        {
            Play(daysLater: 0.01);
            Ask().FeedbackAnswered();
            for (int i = 0; i < 30; i++) Play(daysLater: 0.01);
            Assert.AreEqual(1, _store.Get(AfterPlay.SessionsKey, 0));
        }

        [TestMethod]
        public void UsageCountsAreAskedAboutOnceMore_OnlyWhenLeftOffInTheFirstSetup()
        {
            // Somebody who had Kaption before, or switched the counts off by hand, is left alone.
            Usage().Answer(false, "Help › Privacy");
            Play();
            Ask().FeedbackAnswered();
            Assert.AreEqual(AfterPlayQuestion.None, Play());

            Usage().AnswerInSetup(true, firstRun: true); // ticked, then back and unticked: that is an answer
            Usage().AnswerInSetup(false, firstRun: true);
            Assert.AreEqual(AfterPlayQuestion.None, Play());

            FirstSetupWithTheBoxEmpty();
            Usage().AnswerInSetup(false, firstRun: true); // back and forward again changes nothing
            Assert.AreEqual(AfterPlayQuestion.UsageCounts, Play());
            Assert.IsFalse(Usage().Enabled, "a question is no yes");
            Assert.IsFalse(Ask().NoticeOwed, "no tray notice for our own wish");
            Ask().AnswerUsageCounts(false);
            for (int session = 0; session < 5; session++) Assert.AreEqual(AfterPlayQuestion.None, Play());
            Assert.IsFalse(Usage().Enabled);

            foreach (Action elsewhere in new Action[] { () => Usage().Answer(false, "Help › Privacy"), () => Usage().AnswerInSetup(false, firstRun: false) })
            {
                FirstSetupWithTheBoxEmpty();
                Assert.AreEqual(AfterPlayQuestion.UsageCounts, Play());
                elsewhere();
                Assert.AreEqual(AfterPlayQuestion.None, Ask().Question, "answered elsewhere while the card waited");
                Ask().AnswerUsageCounts(true);
                Assert.IsFalse(Usage().Enabled, "a click on a card that is no longer asked is no yes");
            }
        }

        private void FirstSetupWithTheBoxEmpty()
        {
            _store.Set(UsageConsent.AskedKey, false);
            Usage().AnswerInSetup(false, firstRun: true);
        }

        [TestMethod]
        public void AClockSetBackNeitherHurriesNorSilencesTheQuestion()
        {
            Play();
            Ask().FeedbackAnswered();
            for (int session = 1; session < AfterPlay.SessionsBetween; session++) Play(daysLater: 0.2);
            _now = _now.AddDays(-30);
            for (int session = 0; session < 5; session++) Assert.AreEqual(AfterPlayQuestion.None, Play());
            _now = _now.AddDays(AfterPlay.DaysBetween - 5);
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play(), "the wait runs from the first session after the change");
        }

        [TestMethod]
        public void AQuestionNobodyAnswersDoesNotHoldTheOtherBack()
        {
            FirstSetupWithTheBoxEmpty();
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play(), "the note first");
            Ask().NoticeSent();
            for (int session = 1; session < AfterPlay.SessionsBetween; session++)
                Assert.AreEqual(AfterPlayQuestion.UsageCounts, Play(daysLater: 2), $"session {session}");
            Assert.AreEqual(AfterPlayQuestion.Feedback, Play());
            Assert.IsTrue(Ask().NoticeOwed, "a new round is said in the tray again");
            Ask().FeedbackAnswered();
            Assert.AreEqual(AfterPlayQuestion.None, Play(), "the counts are asked about once more, not once more each round");

            // The same for a player who wants no questions about a note.
            FirstSetupWithTheBoxEmpty();
            Ask().NoMoreFeedbackQuestions();
            Assert.AreEqual(AfterPlayQuestion.UsageCounts, Play(daysLater: 2));
            for (int session = 0; session < AfterPlay.SessionsBetween; session++) Play(daysLater: 2);
            Assert.AreEqual(AfterPlayQuestion.None, Play());
        }

        [TestMethod]
        public void TheCardFitsInBothLanguages()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (string palette in new[] { "Light", "Dark" })
                foreach (var question in new[] { AfterPlayQuestion.Feedback, AfterPlayQuestion.UsageCounts })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    foreach (string other in new[] { "WhatsNewCard", "NewStoryCard", "GuessRankStrip", "SpotlightCard", "PcCheckCard" })
                        if (window.FindName(other) is UIElement card) card.Visibility = Visibility.Collapsed;
                    SettingsWindow.ShowAfterPlay(window.FindName, question);
                    foreach (double width in new[] { 1180.0, 960.0 })
                    {
                        Layout(host, width, 780);
                        var card = (Border)window.FindName(question == AfterPlayQuestion.Feedback ? "AskNoteCard" : "AskCountsCard");
                        Assert.IsTrue(((OneAtATime)window.FindName("StartOnceCards")).Shows(card) && card.ActualHeight > 0, "the card has Start's one place");
                        var buttons = Descendants<Button>(card).ToArray();
                        Assert.AreEqual(3, buttons.Length);
                        Assert.AreEqual(1, buttons.Take(2).Select(b => Math.Round(b.TranslatePoint(new Point(), card).Y)).Distinct().Count(), $"{lang} {question} at {width}: yes and no side by side");
                        foreach (Button b in buttons)
                        {
                            Assert.IsFalse(string.IsNullOrWhiteSpace(b.Content as string), b.Name);
                            Assert.IsTrue(b.TranslatePoint(new Point(b.ActualWidth, 0), card).X <= card.ActualWidth, b.Name);
                        }
                    }
                    Layout(host, 1180, 780);
                    written.Add(Save(Snapshot(host), $"start-after-play-{question}-{lang.Substring(0, 2)}-{palette}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }
    }
}
