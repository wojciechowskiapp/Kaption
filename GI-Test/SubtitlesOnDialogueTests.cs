using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    // A panel on the dialogue that the reader still sees would be read as dialogue, and translation would stop on one line.
    [TestClass]
    public class SubtitlesOnDialogueTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        [TestMethod]
        [DataRow(false, true, false, true, true)]
        [DataRow(false, true, false, false, false)]
        [DataRow(false, true, true, false, true)]
        [DataRow(false, false, false, false, true)]
        [DataRow(true, true, false, true, false)]
        [DataRow(true, false, true, false, false)]
        public void CoveringTheDialogueIsFine_UnlessItIsRecordedOrReadAsDialogue(bool recordings, bool reading, bool undecided, bool proven, bool fine)
        {
            Assert.AreEqual(fine, CaptureVisibility.OverlapIntended(recordings, reading, undecided, proven));
        }

        [TestMethod]
        [DataRow(true, OverlayReadState.Unknown, true, false, false, OnTextRefusal.Recordings)]
        [DataRow(false, OverlayReadState.Unknown, true, false, true, OnTextRefusal.None)]
        [DataRow(false, OverlayReadState.OutOfFrame, false, false, false, OnTextRefusal.None)]
        [DataRow(false, OverlayReadState.InFrame, false, true, true, OnTextRefusal.OtherScreen)]
        [DataRow(false, OverlayReadState.InFrame, false, false, true, OnTextRefusal.OtherReader)]
        [DataRow(false, OverlayReadState.InFrame, false, false, false, OnTextRefusal.SeesItself)]
        [DataRow(false, OverlayReadState.Unknown, false, false, false, OnTextRefusal.Unsure)]
        public void TheWarningSaysWhyThePanelCannotStay(bool recordings, OverlayReadState state, bool undecided, bool otherScreen, bool otherReader, OnTextRefusal why)
        {
            Assert.AreEqual(why, CaptureVisibility.WhyNotOnText(recordings, state, undecided, otherScreen, otherReader));
        }

        [TestMethod]
        public void ANameBeforeTheLineIsNotDimmed()
        {
            RunSta(() =>
            {
                var card = new SubtitleCard { SmoothResize = false, BackdropLuminance = 1, MinWidth = 400 };
                card.ShowScene(Enumerable.Range(0, SceneBackdrop.Bytes).Select(i => new byte[] { 110, 70, 40, SceneBackdrop.Alpha }[i % 4]).ToArray());
                card.ApplyStyle(OverlayStyle.Default);
                card.SubtitleText.Text = "Ej, poczekaj!";
                card.CoversGameText = true;
                card.StandInTheGamesLine(4, SubtitleCard.ShadeY, nameBeside: true);
                var host = new Grid { Width = 600, Height = 200, Background = Brushes.White, Children = { card } };
                Layout(host, 600, 200);
                var row = new byte[600 * 4];
                new FormatConvertedBitmap(Snapshot(host), PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(0, 100, 600, 1), row, 600 * 4, 0);
                int edge = (int)((600 - card.ActualWidth) / 2);
                Assert.AreEqual(255, row[(edge - 4) * 4 + 1], "the name on the left stays as the game draws it");
                Assert.IsTrue(row[(600 - edge + 4) * 4 + 1] < 255, "the other side still fades out");
                Assert.AreEqual(98, card.SceneArea(new(100, 50, 400, 60), 2).Left, "the colours do not come from the name either");
                Assert.AreEqual(card.Padding.Left, card.SubtitleText.TranslatePoint(default, card).X, 1, "a panel that grows leaves the words where they are");
            });
        }

        [TestMethod]
        public void OnTheGamesText_ItHidesThatText_AndFadesOutAroundIt()
        {
            RunSta(() =>
            {
                foreach (int saved in new[] { 0, 80, 176, 255 })
                foreach (bool autoDarken in new[] { false, true })
                {
                    var card = new SubtitleCard { SmoothResize = false, BackdropLuminance = 1 };
                    card.ShowScene(Enumerable.Range(0, SceneBackdrop.Bytes).Select(i => new byte[] { 110, 70, 40, SceneBackdrop.Alpha }[i % 4]).ToArray());
                    card.ApplyStyle(OverlayStyle.Default with { BackgroundOpacity = saved, AutoDarken = autoDarken });
                    card.SubtitleText.Text = "Ej, poczekaj!";
                    var host = new Grid { Width = 600, Height = 200, Background = Brushes.White, Children = { card } };
                    byte blue = 0;
                    byte[] Row()
                    {
                        Layout(host, 600, 200);
                        var row = new byte[600 * 4];
                        new FormatConvertedBitmap(Snapshot(host), PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(0, 100, 600, 1), row, 600 * 4, 0);
                        blue = row[(int)((600 - card.ActualWidth) / 2 + 6) * 4];
                        return Enumerable.Range(0, 600).Select(x => row[x * 4 + 1]).ToArray();
                    }
                    byte[] own = Row();
                    int edge = (int)((600 - card.ActualWidth) / 2);
                    card.CoversGameText = true;
                    byte[] onText = Row();
                    Assert.IsTrue(onText[edge + 6] is > 60 and < 80 && blue > 100, $"{saved}: {onText[edge + 6]}, {blue}: the colour of the scene, and white letters under it are gone");
                    Assert.IsTrue(onText[edge - 3] < 100 && onText[edge - 3] < onText[edge - 25] && onText[edge - 25] < onText[edge - 45], "fading out beside it");
                    Assert.AreEqual(255, onText[edge - (int)SubtitleCard.ShadeX - 2], "and gone further out");
                    card.CoversGameText = false;
                    CollectionAssert.AreEqual(own, Row(), "the player's own look comes back");
                }
            });
        }

        [TestMethod]
        public void BeforeTheSceneIsKnown_ThePlayersOwnLookStays()
        {
            RunSta(() =>
            {
                var card = new SubtitleCard { SmoothResize = false };
                card.ApplyStyle(OverlayStyle.Default with { BackgroundOpacity = 120, AutoDarken = false });
                card.SubtitleText.Text = "Ej, poczekaj!";
                var host = new Grid { Width = 600, Height = 200, Background = Brushes.White, Children = { card } };
                byte[] Picture()
                {
                    Layout(host, 600, 200);
                    var pixels = new byte[600 * 200 * 4];
                    new FormatConvertedBitmap(Snapshot(host), PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 600 * 4, 0);
                    return pixels;
                }
                byte[] own = Picture();
                card.CoversGameText = true;
                CollectionAssert.AreEqual(own, Picture());
            });
        }

        [TestMethod]
        public void AChangeOfScene_RepaintsThePanel_OnlyWhenItsShadeChanges()
        {
            RunSta(() =>
            {
                var card = new SubtitleCard();
                card.ApplyStyle(OverlayStyle.Default with { BackgroundOpacity = 120, AutoDarken = true });
                foreach (double dark in new[] { 0.2, 0.5, 0.3 }) card.SettleOnBackdrop(dark);
                Assert.IsFalse(card.HasAnimatedProperties, "a dark scene leaves the panel as it is, so the game keeps the processor");
                card.SettleOnBackdrop(0.9);
                Assert.IsTrue(card.HasAnimatedProperties, "white snow behind the text still darkens it");
            });
        }

        [TestMethod]
        [DataRow(1500, 990, false, true)] // it moved onto the text
        [DataRow(1500, 1490, true, true)]
        [DataRow(1500, 1500, false, false)] // the text came up under a resting cursor
        [DataRow(1500, 1490, false, false)] // moved within the text after a click
        [DataRow(1500, null, false, false)]
        [DataRow(990, 980, true, false)] // on the background beside the text
        public void OnlyACursorThatMovedOntoTheText_TakesClicksFromTheGame(int x, int? before, bool did, bool takes)
        {
            var panel = new System.Drawing.Rectangle(1000, 500, 1000, 100);
            Assert.AreEqual(takes, MainWindow.TakesTheMouse(panel, new(x, 550), before is { } was ? new System.Drawing.Point(was, 550) : null, did));
        }

        [TestMethod]
        public void APanelDroppedOnTheDialogue_StaysThere_OnlyWhileTheReaderMissesIt()
        {
            const string english = "We found two clues behind the old bookshelf.", polish = "Za starym regałem leżały dwa tropy.";
            const string next = "Tomorrow the harbour opens again at dawn.", longer = "Nobody in the village remembers who built the lighthouse.";
            var pack = new Dictionary<string, string> { [english] = polish, [next] = "Jutro o świcie port znów będzie otwarty.",
                [longer] = string.Join(" ", Enumerable.Repeat("Nikt we wsi nie pamięta, kto zbudował latarnię morską.", 3)) };
            string[] keys = { CaptureVisibility.ShowInRecordingsKey, OverlayStyle.PadKey, OverlayStyle.OnDialogueKey };
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                foreach (string k in keys) AppConfig.Remove(k);
                AppConfig.Set(OverlayStyle.OnDialogueKey, false); // a player who keeps the subtitles in a place of their own
                var settings = new SettingsWindow("2.9.3", null, 1.0) { contentDict = pack, Matcher = new OptimizedMatcher(pack, "EN") };
                var w = new MainWindow();
                T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, Private).GetValue(w);
                void Set(string name, object value) => typeof(MainWindow).GetField(name, Private).SetValue(w, value);
                object Call(string name, params object[] with) => typeof(MainWindow).GetMethod(name, Private).Invoke(w, with);
                var proof = Field<OverlayReadProof>("_readProof");
                try
                {
                    var screen = GI_Subtitles.Core.Monitors.Screen.PrimaryScreen.Bounds;
                    double scale = MainWindow.GetScaleForScreen(GI_Subtitles.Core.Monitors.Screen.PrimaryScreen);
                    var area = new Rect(screen.X + screen.Width / 4, screen.Y + screen.Height / 2, screen.Width / 2, screen.Height / 5);
                    w.notify ??= new GI_Subtitles.Core.UI.INotifyIcon();
                    w.notify.Region = new[] { area.X, area.Y, area.Width, area.Height }.Select(v => ((int)v).ToString()).ToArray();
                    w.notify.Region2 = Array.Empty<string>();
                    Set("data", settings);
                    using var reader = new GdiScreenCapture();
                    Set("_captureBackend", reader);
                    Set("_overlapOverrideAccepted", true); // the red warning would show windows, so only its question is asked
                    bool Warned() => w.EvaluateOverlayRegionOverlap().HasOverlap;
                    double Top() => w.Top + Field<double>("_shadeRoom");
                    double Drop(double fromAreaTop)
                    {
                        w.Top = area.Top / scale + fromAreaTop - Field<double>("_shadeRoom");
                        double at = Top();
                        Call("PanelDropped", true);
                        return at;
                    }
                    void Answer(OverlayReadState state)
                    {
                        Assert.IsTrue(proof.Due(Environment.TickCount64), "a check is due");
                        proof.End(proof.Begin(), state, reader, 0, Environment.TickCount64);
                        Call("SettlePanel");
                    }
                    void Read(string text)
                    {
                        Set("ocrText", text);
                        Set("_readAwaitingOutcome", true);
                        w.UpdateText(null, null);
                    }

                    w.ApplyOverlayStyle(relayout: false);
                    w.UpdateWindowPosition();
                    Call("OnTranslationStarting");
                    w.OCRTimer.Start();
                    Read(english);
                    w.UpdateWindowHeightAndTopNow();
                    Assert.AreEqual(polish, w.SubtitleText.Text);
                    Assert.IsFalse(proof.Wanted || Warned() || w.SubtitleBackground.CoversGameText, "beside the dialogue nothing runs");
                    double oneLine = w.Height;
                    Read(longer);
                    Assert.IsTrue(w.Height > oneLine + 15, $"the window has room for a longer line at once: {oneLine} → {w.Height}");
                    Read(english);
                    Assert.AreEqual(oneLine, w.Height, 0.5, "and is as low as before for a short one");

                    void ResizeFor(string text)
                    {
                        w.SubtitleText.Text = text;
                        // The offscreen window has no layout pass between these two drops.
                        w.SubtitleBackground.Child.InvalidateMeasure();
                        w.SubtitleBackground.InvalidateMeasure();
                        w.UpdateWindowHeightAndTopNow();
                    }
                    ResizeFor("Za regałem\nleżały\ndwa tropy.");
                    Assert.AreEqual(3, w.SubtitleText.LineCount);
                    double acrossEdge = Drop(-10) * scale;
                    Answer(OverlayReadState.OutOfFrame);
                    w.UpdateWindowHeightAndTopNow();
                    Assert.AreEqual(acrossEdge, Top() * scale, 1.5, "the panel straddles the top of the dialogue");

                    ResizeFor(polish);
                    double dropped = Drop(10);
                    Assert.AreEqual(dropped, Top(), 1.5, "it stays where it was dropped");
                    Assert.IsFalse(Warned(), "no red frame before the answer");
                    Answer(OverlayReadState.Unknown);
                    Assert.IsFalse(Warned(), "one unclear answer is tried again first");
                    Assert.IsTrue((bool)Call("RunOverlayReadCheckIfDue"), "and until then nothing is read");
                    Drop(12);
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsFalse(Warned());
                    Assert.IsTrue(w.SubtitleBackground.CoversGameText, "darker on the game's text");

                    // The game's line of one or two rows, the way the reader returns it: boxes in pixels of the read area,
                    // placed by shares of that area so that they fit in it on every monitor.
                    Rect GameRows(int rows, double left, double top, double wide, float nudge = 0)
                    {
                        string line = Field<string>("_shownEnglish");
                        float x = (float)(left * area.Width) + nudge, y = (float)(top * area.Height) + nudge, width = (float)(wide * area.Width) - nudge;
                        float height = (float)(0.25 * area.Height), step = (float)(0.28 * area.Height);
                        Set("_lastDetectedText", new DetectedTextResult
                        {
                            DialogueBlocks = Enumerable.Range(0, rows).Select(i => new TextBlockInfo
                            {
                                Text = line,
                                BoundingRect = new System.Drawing.RectangleF(x + i * 40, y + i * step, width - i * 80, height),
                            }).ToList(),
                        });
                        Call("FollowGameLine");
                        return new Rect((area.X + x) / scale, (area.Y + y) / scale, width / scale, ((rows - 1) * step + height) / scale);
                    }
                    Rect Panel()
                    {
                        var card = w.SubtitleBackground;
                        card.MeasureNow(w.Width);
                        return new Rect(w.Left + (w.Width - card.DesiredSize.Width) / 2, w.Top + (w.Height - card.DesiredSize.Height) / 2,
                            card.DesiredSize.Width, card.DesiredSize.Height);
                    }
                    var twoRows = GameRows(2, 0.15, 0.2, 0.6);
                    Assert.IsTrue(Panel().Contains(twoRows), $"both English rows are under it: {Panel()} over {twoRows}");
                    Assert.AreEqual(twoRows.X + twoRows.Width / 2, Panel().X + Panel().Width / 2, 1, "in the middle of them");
                    Assert.IsTrue(Panel().Width < twoRows.Width * 1.25, "and about as wide");
                    var still = Panel();
                    GameRows(2, 0.15, 0.2, 0.6, nudge: 1);
                    w.UpdateWindowPosition();
                    Assert.AreEqual(still, Panel(), "the same line read again moves nothing");
                    Point TextStart() => new(w.Left + w.Width / 2, w.Top + (w.Height - w.SubtitleBackground.MeasureNow(w.Width).Height) / 2 + w.SubtitleBackground.Padding.Top);
                    var start = TextStart();
                    Read(next);
                    GameRows(1, 0.3, 0.2, 0.3);
                    Assert.AreEqual(start, TextStart(), "the next line starts in the same place, however long it is");
                    foreach (int again in new[] { 1, 2 }) GameRows(1, 0.25 + again / 1000.0, 0.6, 0.45);
                    var oneRow = GameRows(1, 0.25, 0.6, 0.45);
                    Assert.IsTrue(Panel().Contains(oneRow), $"where the game's text moves for good, it follows: {Panel()} over {oneRow}");
                    Read(english);
                    Drop(-300);
                    GameRows(2, 0.15, 0.2, 0.6);
                    Assert.IsFalse(Panel().IntersectsWith(twoRows), "put beside the dialogue it stays there");
                    Drop(12);
                    Answer(OverlayReadState.OutOfFrame);

                    // The game types a third row: the panel grows, the words that are being read stay.
                    Read(longer);
                    foreach (int _ in new[] { 1, 2 }) GameRows(2, 0.15, 0.2, 0.6);
                    var words = (w.SubtitleText.MaxTextWidth, w.SubtitleText.FontSize);
                    var threeRows = GameRows(3, 0.15, 0.2, 0.6);
                    Assert.IsTrue(Panel().Contains(threeRows), $"all three rows are under it: {Panel()} over {threeRows}");
                    Assert.AreEqual(words, (w.SubtitleText.MaxTextWidth, w.SubtitleText.FontSize));

                    // A row just below the panel of a short line: only a long translation reaches it.
                    Drop(2);
                    Answer(OverlayReadState.OutOfFrame);
                    Rect Below(float nudge) => GameRows(1, 0.25, (oneLine + 4) * scale / area.Height, 0.45, nudge);
                    Below(1);
                    var below = Below(0);
                    Assert.IsTrue(Panel().Contains(below), $"the long translation takes the row's place: {Panel()} over {below}");
                    Read(english);
                    Assert.IsTrue(Panel().Contains(below), "and the short one after it does not jump away");

                    Call("OnTranslationStarting");
                    Assert.IsFalse(Warned(), "the next start finds it there and asks nothing");
                    foreach (bool last in new[] { false, true })
                    {
                        Answer(OverlayReadState.OutOfFrame);
                        Read(polish);
                        Assert.AreEqual("", Field<string>("ocrText"), "the app's own line is dropped");
                        Assert.AreEqual(polish, w.SubtitleText.Text, "and the line on screen stays");
                        Assert.AreEqual(last, Warned(), "the second own line ends it");
                    }
                    Assert.IsFalse(w.SubtitleBackground.CoversGameText, "with the player's own background");

                    Drop(10);
                    Assert.IsFalse(Warned(), "put down again, checked again");
                    Answer(OverlayReadState.InFrame);
                    Assert.IsTrue(Warned(), "the reader sees it");

                    Drop(-300);
                    Assert.IsFalse(Warned() || w.SubtitleBackground.CoversGameText, "beside the dialogue all is as before");
                    Assert.IsTrue(AppConfig.Get(OverlayStyle.OnDialogueKey, false), "and a move while the dialogue is refused does not give it up");

                    AppConfig.Set(CaptureVisibility.ShowInRecordingsKey, true);
                    w.ApplyCaptureVisibility();
                    Drop(10);
                    Assert.IsTrue(Warned() && !proof.Wanted, "shown in recordings it cannot stay on the dialogue");
                    Assert.AreEqual(OnTextRefusal.Recordings, w.WhyNotOnText);

                    // A player who never chose, with a place saved in an earlier version.
                    foreach (string k in keys) AppConfig.Remove(k);
                    AppConfig.Set(OverlayStyle.PadKey, new[] { -300, 0 });
                    w.ApplyCaptureVisibility();
                    w.ApplyOverlayStyle();
                    Call("OnTranslationStarting");
                    Answer(OverlayReadState.OutOfFrame);
                    Read(next);
                    var theirs = GameRows(2, 0.15, 0.2, 0.6);
                    Assert.IsTrue(Panel().Contains(theirs), $"the translation lies on the dialogue by itself: {Panel()} over {theirs}");
                    w.Top += 3;
                    Call("PanelDropped", true);
                    Assert.AreEqual(-300, AppConfig.GetPad(0), "a nudge keeps their own place for later");
                    Answer(OverlayReadState.InFrame);
                    Assert.IsFalse(Panel().IntersectsWith(theirs) || Warned(), "where the reader sees it, it goes to their own place without a warning");
                    w.ApplyOverlayStyle();
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsTrue(Panel().Contains(theirs));
                    Drop(-250);
                    GameRows(2, 0.15, 0.2, 0.6, nudge: 1);
                    Assert.IsFalse(Panel().IntersectsWith(theirs) || w.SubtitleBackground.CoversGameText, "dragged off it stays off, in their own look");
                    AppConfig.Set(OverlayStyle.OnDialogueKey, true); // the choice under Look
                    w.ApplyOverlayStyle();
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsTrue(Panel().Contains(theirs), "and the menu brings it back");
                }
                finally
                {
                    w.OCRTimer.Stop();
                    foreach (string k in keys) AppConfig.Remove(k);
                    w.Close();
                    settings.Close();
                }
            });
        }
    }
}
