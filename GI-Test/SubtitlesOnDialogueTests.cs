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
        public void LettersFollowTheGamesAndTheSizeThePlayerChose()
        {
            static double Size(int chosen) => DialogueFit.Choose(460, 1, 39, chosen, 900, (_, _) => new(default, 1)).Size;

            Assert.AreEqual(30, Size(OverlayStyle.Default.Size), "as large as the game's own");
            Assert.AreEqual(15, Size(OverlayStyle.Default.Size / 2), "half the usual size is half the game's");
            Assert.AreEqual(36, Size(36), "larger letters stay larger");
        }

        [TestMethod]
        public void AStrayRowCannotResizeTheLettersEvenAfterAPause_ButLargerGameTextCan()
        {
            RunSta(() =>
            {
                string game = AppConfig.Get<string>("Game");
                AppConfig.Set("Game", "Genshin");
                var w = new MainWindow();
                void Set(string name, object value) => typeof(MainWindow).GetField(name, Private).SetValue(w, value);
                void Pause() => typeof(MainWindow).GetMethod("ForgetGameLine", Private).Invoke(w, null);
                double Show(string line, float height)
                {
                    Set("_shownEnglish", line);
                    Set("_lastDetectedText", new DetectedTextResult
                    {
                        DialogueBlocks = [new() { Text = line, BoundingRect = new(200, 150 - height / 2, 600, height) }],
                    });
                    w.SubtitleText.Text = "Czekamy na ciebie.";
                    w.UpdateWindowHeightAndTopNow();
                    return w.SubtitleText.FontSize;
                }

                try
                {
                    Set("_overlapOverrideAccepted", true);
                    Set("_areaClient", new System.Drawing.Rectangle(0, 0, 3840, 2160));
                    w.notify ??= new GI_Subtitles.Core.UI.INotifyIcon();
                    w.notify.Region = ["100", "120", "1000", "300"];
                    w.notify.Region2 = [];
                    w.ApplyOverlayStyle(false);
                    w.UpdateWindowPosition();
                    double usual = Show("Wait for us.", 86);
                    foreach (float height in new[] { 116, 60 })
                    {
                        Pause();
                        for (int i = 0; i < 6; i++)
                            Assert.AreEqual(usual, Show("Where are you?", height), "many reads of one line");
                        Assert.AreEqual(usual, Show("Over here!", 86));
                    }
                    Assert.AreEqual(usual, Show("Come with us.", 115));
                    Assert.AreEqual(usual, Show("Follow the path.", 118));
                    double larger = Show("We have arrived.", 116);
                    Assert.IsTrue(larger > usual);
                    Pause();
                    Assert.AreEqual(larger, Show("Welcome home.", 86), "the first read after a pause");

                    double SmallPicture(object client)
                    {
                        Set("_areaClient", client);
                        Set("_letterKey", null);
                        Pause();
                        return Show("Good to see you.", 16);
                    }
                    Assert.AreEqual(SmallPicture(new System.Drawing.Rectangle(0, 0, 720, 405)), SmallPicture(null), "a video in a window, with only the screen known");
                }
                finally
                {
                    w.Close();
                    AppConfig.Remove("Overlay.DialogueRow.Genshin.3840x2160.1000x300");
                    if (game == null) AppConfig.Remove("Game");
                    else AppConfig.Set("Game", game);
                }
            });
        }

        [TestMethod]
        public void OnlyAnOverlapThatDuplicationCannotReadUsesTheFilter()
        {
            var output = new System.Drawing.Rectangle(0, 0, 1920, 1080);
            var main = new System.Drawing.Rectangle(100, 800, 1400, 220);
            var other = new System.Drawing.Rectangle(-1600, 600, 800, 180);
            Assert.IsFalse(CaptureVisibility.NeedsMagnifier(false, true, null, main, true), "beside the dialogue");
            Assert.IsFalse(CaptureVisibility.NeedsMagnifier(true, false, output, main, false), "ordinary duplication");
            Assert.IsTrue(CaptureVisibility.NeedsMagnifier(true, true, output, main, false), "recorded");
            Assert.IsTrue(CaptureVisibility.NeedsMagnifier(true, false, output, other, false), "another screen");
            Assert.IsTrue(CaptureVisibility.NeedsMagnifier(true, false, null, main, false), "plain copy");
            Assert.IsTrue(CaptureVisibility.NeedsMagnifier(true, false, output, main, true), "exclusion failed");
        }

        [TestMethod]
        public void ShortLinesNeitherStopReadingNorCostTheReaderThatPassed()
        {
            static PanelReaderStep Step(bool ready, bool proven, bool touches, bool due, bool undecided) =>
                CaptureVisibility.NextReaderStep(filtered: true, ready, proven, touches, due, undecided);

            Assert.AreEqual(PanelReaderStep.Read, Step(ready: false, proven: false, touches: false, due: true, undecided: true), "the helper starts while a short line is read");
            Assert.AreEqual(PanelReaderStep.Wait, Step(ready: false, proven: false, touches: true, due: true, undecided: true), "nothing is read under the panel before the check");
            Assert.AreEqual(PanelReaderStep.Check, Step(ready: true, proven: false, touches: true, due: true, undecided: true), "the first long line");
            Assert.AreEqual(PanelReaderStep.Read, Step(ready: true, proven: true, touches: false, due: false, undecided: false), "a short line after it");
            Assert.AreEqual(PanelReaderStep.Read, Step(ready: true, proven: true, touches: true, due: false, undecided: false), "the next long line needs no new check");
        }

        [TestMethod]
        [DataRow(true, OverlayReadState.Unknown, true, false, false, OnTextRefusal.None)]
        [DataRow(true, OverlayReadState.OutOfFrame, false, false, false, OnTextRefusal.None)]
        [DataRow(true, OverlayReadState.InFrame, false, false, false, OnTextRefusal.Recordings)]
        [DataRow(true, OverlayReadState.InFrame, false, true, false, OnTextRefusal.OtherScreen)]
        [DataRow(true, OverlayReadState.InFrame, false, false, true, OnTextRefusal.OtherReader)]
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
        public void TheMarkStaysVisibleWhenTheSceneArrives()
        {
            RunSta(() =>
            {
                var card = new SubtitleCard { SmoothResize = false, CoversGameText = true, MinWidth = 400 };
                card.ApplyStyle(OverlayStyle.Default with { Mark = true });
                card.SubtitleText.Text = "Ej, poczekaj!";
                var host = new Grid { Width = 600, Height = 200, Children = { card } };
                bool MarkVisible()
                {
                    Layout(host, 600, 200);
                    var box = KaptionMarkLayout.Box(new Rect(card.RenderSize), card.Look.Size, card.Padding, card.SubtitleText.FontSize);
                    var start = card.TranslatePoint(box.TopLeft, host);
                    var area = new Int32Rect((int)start.X, (int)start.Y, (int)box.Width, (int)box.Height);
                    var pixels = new byte[area.Width * area.Height * 4];
                    Snapshot(host).CopyPixels(area, pixels, area.Width * 4, 0);
                    return pixels.Where((_, i) => i % 4 != 3).Max() > 150;
                }
                Assert.IsTrue(MarkVisible());
                card.ShowScene(new byte[SceneBackdrop.Bytes]);
                Assert.IsTrue(MarkVisible());
            });
        }

        [TestMethod]
        public void WhiteScene_TheShadeFollowsTheLettersEvenWithoutAnOutline()
        {
            RunSta(() =>
            {
                var card = new SubtitleCard { SmoothResize = false };
                card.ApplyStyle(OverlayStyle.Default with { Outline = 0 });
                card.StandInTheGamesLine(4, 0);
                var text = card.SubtitleText;
                text.Text = "Ścieżka w śniegu";
                var host = new Grid { Background = Brushes.White, Children = { card } };
                card.Background = Brushes.Transparent;
                card.ApplyStyle(card.Look with { BackgroundOpacity = 0, AutoDarken = false });
                byte[] RowPixels(Brush foreground)
                {
                    text.Foreground = foreground;
                    Layout(host, 400, 80);
                    var pixels = new byte[400 * 80 * 4];
                    Snapshot(host).CopyPixels(pixels, 1600, 0);
                    return pixels;
                }
                var shade = RowPixels(Brushes.Transparent);
                var white = RowPixels(Brushes.White);
                var black = RowPixels(Brushes.Black);
                var letters = Enumerable.Range(0, 400 * 80).Select(i => i * 4).Where(i => white[i] - black[i] > 220).ToArray();
                Assert.IsTrue(letters.Length > 100);
                double brightest = letters.Max(i => Math.Pow((shade[i] / 255.0 + .055) / 1.055, 2.4));
                Assert.IsTrue(1.05 / (.05 + brightest) >= 7, $"brightest background under the letters: {brightest}");
                Assert.AreEqual(255, shade[(40 * 400 + 60) * 4], "the rest stays white");
            });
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
                Assert.AreEqual(255, row[(edge - 1) * 4 + 1], "even the last pixel of the colon stays as the game draws it");
                Assert.IsTrue(row[(600 - edge + 4) * 4 + 1] < 255, "the other side still fades out");
                Assert.AreEqual(100, card.SceneArea(new(100, 50, 400, 60), 2).Left, "nothing is drawn to the left of the text");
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
                    Set("_windowsHideAnswer", WindowsHideAnswer.Refused); // as on Windows 10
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
                        var root = (Grid)w.Content;
                        w.PanelRoot.InvalidateMeasure();
                        root.InvalidateMeasure();
                        root.Measure(new Size(w.Width, w.Height));
                        root.Arrange(new Rect(0, 0, w.Width, w.Height));
                        root.UpdateLayout();
                        var at = card.TranslatePoint(default, root);
                        return new Rect(w.Left + at.X, w.Top + at.Y, card.ActualWidth, card.ActualHeight);
                    }
                    var twoRows = GameRows(2, 0.15, 0.2, 0.6);
                    Assert.IsTrue(Panel().Contains(twoRows), $"both English rows are under it: {Panel()} over {twoRows}");
                    Assert.AreEqual(twoRows.X + twoRows.Width / 2, Panel().X + Panel().Width / 2, 1, "in the middle of them");
                    Assert.IsTrue(Panel().Width < twoRows.Width * 1.25, "and about as wide");
                    var still = Panel();
                    GameRows(2, 0.15, 0.2, 0.6, nudge: 1);
                    w.UpdateWindowPosition();
                    Assert.AreEqual(still, Panel(), "the same line read again moves nothing");
                    Point TextStart() => new(Panel().Left + Panel().Width / 2, Panel().Top + w.SubtitleBackground.Padding.Top);
                    var start = TextStart();
                    Read(next);
                    GameRows(1, 0.3, 0.2, 0.3);
                    Assert.IsTrue((start - TextStart()).Length < 0.01, "the next line starts in the same place, however long it is");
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
                    var position = (TextStart(), w.Left, w.Top, w.Height);
                    var threeRows = GameRows(3, 0.15, 0.2, 0.6);
                    Assert.IsTrue(Panel().Contains(threeRows), $"all three rows are under it: {Panel()} over {threeRows}");
                    Assert.AreEqual(words, (w.SubtitleText.MaxTextWidth, w.SubtitleText.FontSize));
                    Assert.AreEqual(position, (TextStart(), w.Left, w.Top, w.Height), "a new row cannot move the text or its window");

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
                    // Windows 11 hides the panel from a plain copy as well. Should that copy fail, the filtered reader comes before giving up.
                    Set("_windowsHideAnswer", WindowsHideAnswer.Hidden);
                    Call("PanelReaderFailed", "the plain copy still shows the panel", false);
                    Assert.AreEqual(OnTextRefusal.None, w.WhyNotOnText, "another reader is tried first");
                    Set("_windowsHideAnswer", WindowsHideAnswer.Refused);
                    Call("OnTranslationStarting");
                    Set("_overlapOverrideAccepted", false); // a player who said "Continue anyway" keeps the place
                    foreach (bool last in new[] { false, true })
                    {
                        Answer(OverlayReadState.OutOfFrame);
                        Read(polish);
                        Assert.AreEqual("", Field<string>("ocrText"), "the app's own line is dropped");
                        Assert.AreEqual(polish, w.SubtitleText.Text, "and the line on screen stays");
                        Assert.IsFalse(Warned(), "an automatic refusal moves the panel without a warning");
                        Assert.AreEqual(last, w.WhyNotOnText != OnTextRefusal.None, "the second own line ends it");
                    }
                    Assert.IsFalse(w.SubtitleBackground.CoversGameText, "with the player's own background");

                    Set("_overlapOverrideAccepted", true);
                    Drop(10);
                    Assert.IsFalse(Warned(), "put down again, checked again");
                    Answer(OverlayReadState.InFrame);
                    Assert.IsTrue(Warned(), "the reader sees it");

                    Drop(-300);
                    Assert.IsFalse(Warned() || w.SubtitleBackground.CoversGameText, "beside the dialogue all is as before");
                    Assert.IsFalse(AppConfig.Get(OverlayStyle.OnDialogueKey, true), "dragging off the dialogue ends the check even after a refusal");

                    AppConfig.Set(CaptureVisibility.ShowInRecordingsKey, true);
                    w.ApplyCaptureVisibility();
                    Drop(10);
                    Assert.IsTrue(!Warned() && proof.Wanted, "recordings need a separate check");
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsFalse(Warned(), "the panel can stay in recordings too");
                    Drop(10);
                    Answer(OverlayReadState.InFrame);
                    Assert.IsTrue(Warned(), "only a failed check refuses the drop");
                    Assert.AreEqual(OnTextRefusal.OtherReader, w.WhyNotOnText, "turning off recordings would still leave only a plain screen copy");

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
                    int savedPad = AppConfig.GetPad(0);
                    GameRows(2, 0.15, 0.2, 0.6, nudge: 1);
                    Assert.IsFalse(Panel().IntersectsWith(theirs) || w.SubtitleBackground.CoversGameText, "dragged off it stays off, in their own look");
                    AppConfig.Set(OverlayStyle.OnDialogueKey, true); // the choice under Look
                    w.ApplyOverlayStyle();
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsTrue(Panel().Contains(theirs), "and the menu brings it back");

                    AppConfig.Set(CaptureVisibility.ShowInRecordingsKey, true);
                    w.ApplyCaptureVisibility();
                    Assert.IsFalse(proof.Holds(reader, 0), "turning recordings on invalidates the old answer");
                    Call("PanelReaderFailed", "no picture", false);
                    Assert.IsFalse(Panel().IntersectsWith(theirs) || Warned(), "a failure during play moves the panel clear");
                    Assert.AreEqual(savedPad, AppConfig.GetPad(0), "the player's place is unchanged");
                    Assert.IsTrue(AppConfig.Get(OverlayStyle.OnDialogueKey, false), "their dialogue choice is kept for the next check");
                    AppConfig.Set(CaptureVisibility.ShowInRecordingsKey, false);
                    w.ApplyCaptureVisibility();
                    Answer(OverlayReadState.OutOfFrame);
                    Assert.IsTrue(Panel().Contains(theirs), "switching recordings off restores the original place after a fresh check");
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
