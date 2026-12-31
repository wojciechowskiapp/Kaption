using System.Collections.Generic;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.OCR.Classification;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test
{
    [TestClass]
    public class RuntimeRegressionTests
    {
        [TestMethod]
        public void Foreground_EmptyTitleExternalWindow_IsNotGame()
        {
            var result = GameForegroundClassifier.Classify(
                foregroundPid: 200,
                kaptionPid: 100,
                processName: "explorer",
                isKnownGameProcessId: false,
                windowTitle: "",
                profile: GameRegionProfile.Get("Genshin"),
                developmentBypass: false);

            Assert.AreEqual(ForegroundTarget.Other, result);
        }

        [TestMethod]
        public void Foreground_KaptionWindow_PausesCaptureWithoutBecomingOther()
        {
            var result = GameForegroundClassifier.Classify(
                100, 100, "Kaption", false, "Settings",
                GameRegionProfile.Get("Genshin"), false);

            Assert.AreEqual(ForegroundTarget.Kaption, result);
        }

        [TestMethod]
        public void Foreground_RegisteredGameProcess_IsGameEvenWithEmptyTitle()
        {
            var result = GameForegroundClassifier.Classify(
                200, 100, "GenshinImpact.exe", false, "",
                GameRegionProfile.Get("Genshin"), false);

            Assert.AreEqual(ForegroundTarget.Game, result);
        }

        [TestMethod]
        public void Foreground_BrowserTabWithGameTitle_IsNotGameWithoutCloudBypass()
        {
            var result = GameForegroundClassifier.Classify(
                200, 100, "chrome", false, "Genshin Impact - Wiki",
                GameRegionProfile.Get("Genshin"), false);

            Assert.AreEqual(ForegroundTarget.Other, result);
        }

        [TestMethod]
        public void Playback_StaysWithTheWindowThatShowedTheFirstLine()
        {
            var playback = new PlaybackWindow();
            foreach (string shell in new[] { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
                Assert.AreEqual(ForegroundTarget.Other, playback.Observe(2, 200, shell));
            Assert.AreEqual(ForegroundTarget.Game, playback.Observe(5, 500, "Launcher"));
            Assert.AreEqual(ForegroundTarget.Game, playback.Observe(3, 300, "Player"), "a window on the way to the film is not the film");
            playback.LineRead(3, 300);
            Assert.AreEqual(ForegroundTarget.Game, playback.Observe(3, 300, "Player"));
            Assert.AreEqual(ForegroundTarget.Other, playback.Observe(4, 300, "Player"), "another window of the same browser");
            Assert.IsFalse(playback.StillOpen(0));
            Assert.IsFalse(playback.StillOpen(400), "the handle belongs to another window");
        }

        [TestMethod]
        public void Playback_RemembersOnlyTodaysAnswerForThisGame()
        {
            var day = new System.DateOnly(2026, 12, 31);
            PlaybackWindow.Remember("VideoFixture", day);
            Assert.IsTrue(PlaybackWindow.Accepted("VideoFixture", day));
            Assert.IsFalse(PlaybackWindow.Accepted("OtherFixture", day));
            Assert.IsFalse(PlaybackWindow.Accepted("VideoFixture", day.AddDays(1)));
        }

        [TestMethod]
        public void Foreground_KnownGamePid_IsGameWhenProcessNameLookupFails()
        {
            var result = GameForegroundClassifier.Classify(
                200, 100, "", true, "",
                GameRegionProfile.Get("Genshin"), false);

            Assert.AreEqual(ForegroundTarget.Game, result);
        }

        [TestMethod]
        public void Foreground_ReusedKnownPidWithDifferentProcess_IsNotGame()
        {
            var result = GameForegroundClassifier.Classify(
                200, 100, "notepad", true, "",
                GameRegionProfile.Get("Genshin"), false);

            Assert.AreEqual(ForegroundTarget.Other, result);
        }

        [TestMethod]
        public void WeightedMatcher_ChoosesLowestFloatDistanceWhenCeilingsTie()
        {
            var corpus = new Dictionary<string, string>
            {
                ["xyznnnnabcdefgh"] = "candidate A",
                ["hhhhhhhabcdefgh"] = "candidate B",
            };
            var matcher = new OptimizedMatcher(corpus, "EN");

            string result = matcher.FindClosestMatch("nnnnnnnabcdefgh", out string key);

            Assert.AreEqual("candidate B", result);
            Assert.AreEqual("hhhhhhhabcdefgh", key);
        }

        [TestMethod]
        public void BinaryChangeRatio_IsIndependentOfEmptyCropPadding()
        {
            double compact = BinaryFrameMetrics.NormalizedChangeRatio(120, 2000, 1880, 300_000);
            double padded4K = BinaryFrameMetrics.NormalizedChangeRatio(120, 2000, 1880, 8_000_000);

            Assert.AreEqual(compact, padded4K, 0.000001);
            Assert.IsTrue(compact > 0.01, "A meaningful glyph change must cross the existing trigger threshold.");
        }

        [TestMethod]
        [DataRow("0,0,1920,1080", true)]
        [DataRow("-1920,0,1920,1080", true)]
        [DataRow("0,0,0,1080", false)]
        [DataRow("x,0,1920,1080", false)]
        public void CaptureRegion_ValidatesDimensionsButAllowsVirtualDesktopOrigins(string value, bool expected)
        {
            bool actual = CaptureRegionValidator.TryParse(value, out _, out _, out _, out _);
            Assert.AreEqual(expected, actual);
        }

        [TestMethod]
        public void OverlapAlert_PassesOnlyNativeHitTestsThrough()
        {
            Assert.IsTrue(OverlapAlertOverlay.IsTransparentHitTestMessage(0x0084));
            Assert.IsFalse(OverlapAlertOverlay.IsTransparentHitTestMessage(0x0201));
        }

        [TestMethod]
        public void ConfigMigration_UiRefresh_ChangesOnlyLegacyDefault()
        {
            Assert.AreEqual(150, ConfigMigrations.GetUiRefreshMigrationTarget(true, 200));
            Assert.IsNull(ConfigMigrations.GetUiRefreshMigrationTarget(false, 200));
            Assert.IsNull(ConfigMigrations.GetUiRefreshMigrationTarget(true, 100));
            Assert.IsNull(ConfigMigrations.GetUiRefreshMigrationTarget(true, 300));
        }

        [TestMethod]
        public void NpcClassifier_RequiresGoldHueAndKeepsLowerHighlightAsDialogue()
        {
            using var frame = new Mat(150, 320, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(10, 10, 120, 25), new Scalar(40, 190, 255), -1); // gold
            Cv2.Rectangle(frame, new Rect(10, 65, 280, 25), new Scalar(255, 80, 30), -1);  // saturated blue
            Cv2.Rectangle(frame, new Rect(10, 105, 100, 25), new Scalar(40, 190, 255), -1); // gold highlight

            var blocks = new List<TextBlock>
            {
                Block("Paimon", 10, 10, 120, 25),
                Block("This remains dialogue", 10, 65, 280, 25),
                Block("highlight", 10, 105, 100, 25),
            };

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, blocks);

            Assert.AreEqual("Paimon", result.NpcName);
            Assert.AreEqual(2, result.DialogueBlocks.Count);
            Assert.IsTrue(result.DialogueText.Contains("This remains dialogue"));
            Assert.IsTrue(result.DialogueText.Contains("highlight"));
        }

        [TestMethod]
        public void NpcClassifier_GoldHighlightOnSameLine_RemainsDialogue()
        {
            using var frame = new Mat(80, 360, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(10, 25, 90, 28), new Scalar(40, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(105, 25, 220, 28), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Important", 10, 25, 90, 28),
                Block("dialogue continues", 105, 25, 220, 28),
            });

            Assert.AreEqual(string.Empty, result.NpcName);
            Assert.AreEqual(2, result.DialogueBlocks.Count);
        }

        [TestMethod]
        public void NpcClassifier_GenshinSevenCyanName_IsSeparatedFromWhiteDialogue()
        {
            // The Genshin 7.0 speaker is light cyan (HSV hue about 98) over blue (about 110). Preserve white dialogue.
            using var frame = new Mat(150, 640, MatType.CV_8UC3, new Scalar(235, 120, 45));
            Cv2.Rectangle(frame, new Rect(20, 18, 180, 28), new Scalar(255, 220, 130), -1);
            Cv2.Rectangle(frame, new Rect(20, 72, 580, 34), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Eye of Graeae", 20, 18, 180, 28),
                Block("Agreed — this is likely a consequence of outdated railroad data.", 20, 72, 580, 34),
            });

            Assert.AreEqual("Eye of Graeae", result.NpcName);
            Assert.AreEqual(1, result.DialogueBlocks.Count);
            StringAssert.Contains(result.DialogueText, "outdated railroad data");
        }

        [TestMethod]
        public void NpcClassifier_IsolatedGoldName_WaitsForDialogueBody()
        {
            using var frame = new Mat(80, 240, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(10, 20, 120, 28), new Scalar(40, 190, 255), -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame,
                new List<TextBlock> { Block("Paimon", 10, 20, 120, 28) });

            Assert.AreEqual("Paimon", result.NpcName);
            Assert.AreEqual(string.Empty, result.DialogueText);
        }

        [TestMethod]
        public void NpcRoleClassifier_DoesNotDropShortFirstDialogueLineAt4KScale()
        {
            using var frame = new Mat(500, 1000, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(30, 20, 240, 55), new Scalar(40, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(30, 145, 220, 58), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(30, 245, 700, 58), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Paimon", 30, 20, 240, 55),
                Block("Not now.", 30, 145, 220, 58),
                Block("This second dialogue line is much longer.", 30, 245, 700, 58),
            });

            Assert.AreEqual(2, result.DialogueBlocks.Count);
            Assert.IsTrue(result.DialogueText.Contains("Not now."));
        }

        // Across 800 recorded Genshin frames the gap between name and body varied from 1–6 px.
        // Row centers stay a line apart despite detector jitter.
        [TestMethod]
        public void NpcClassifier_HairlineGapBelowName_StillYieldsSpeaker()
        {
            using var frame = new Mat(260, 320, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(10, 100, 120, 58), new Scalar(40, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(10, 161, 280, 46), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Paimon", 10, 100, 120, 58),
                Block("What? How did you know we were coming?", 10, 161, 280, 46),
            });

            Assert.AreEqual("Paimon", result.NpcName,
                "A 3 px gap is one line apart, not a highlight on the dialogue line.");
            Assert.AreEqual(1, result.DialogueBlocks.Count);
        }

        // genshin-jester-council frames 391 and 457 show a stray glyph and a first row returned right side first.
        // Highlighting covers a fifth of the row while a speaker title is entirely accented.
        [TestMethod]
        public void NpcClassifier_PartlyColouredFirstRow_StaysInTheLine()
        {
            var gold = new Scalar(40, 190, 255);
            using var frame = new Mat(312, 1536, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(744, 64, 16, 27), gold, -1);
            Cv2.Rectangle(frame, new Rect(696, 136, 143, 50), gold, -1);
            Cv2.Rectangle(frame, new Rect(143, 196, 1030, 42), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(1180, 196, 212, 42), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(1180, 196, 100, 42), gold, -1);
            Cv2.Rectangle(frame, new Rect(270, 240, 994, 35), Scalar.White, -1);

            var line = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("今", 744, 64, 16, 27),
                Block("Paimon", 696, 136, 143, 50),
                Block("Paimon fell", 1180, 196, 212, 42),
                Block("It's the weirdest thing —", 143, 196, 1030, 42),
                Block("asleep earlier, and when she woke up, she found herself here...", 270, 240, 994, 35),
            });

            Assert.AreEqual("Paimon", line.NpcName);
            Assert.AreEqual("It's the weirdest thing —\nPaimon fell\nasleep earlier, and when she woke up, she found herself here...",
                line.DialogueText);

            Cv2.Rectangle(frame, new Rect(143, 190, 1250, 48), Scalar.Black, -1);
            Cv2.Rectangle(frame, new Rect(560, 190, 420, 30), gold, -1);
            var titled = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Ying'er", 696, 136, 143, 50),
                Block("Shop Assistant, Scent of Spring", 560, 190, 420, 30),
                Block("Relax... I know why you're here, and what you came for.", 270, 240, 994, 35),
            });

            Assert.AreEqual("Ying'er Shop Assistant, Scent of Spring", titled.NpcName);
            Assert.AreEqual("Relax... I know why you're here, and what you came for.", titled.DialogueText);

            // Bright scenery behind both: the title stays part of a name that is as washed out as it is.
            Cv2.Rectangle(frame, new Rect(696, 136, 60, 50), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(560, 190, 230, 30), Scalar.White, -1);
            var washedOut = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Ying'er", 696, 136, 143, 50),
                Block("Shop Assistant, Scent of Spring", 560, 190, 420, 30),
                Block("Relax... I know why you're here, and what you came for.", 270, 240, 994, 35),
            });

            Assert.AreEqual("Ying'er Shop Assistant, Scent of Spring", washedOut.NpcName);

            // A one-character name is the tallest text there, so it is no stray glyph above accent text.
            var single = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("魈", 760, 136, 50, 50),
                Block("护法夜叉大将", 800, 190, 180, 30),
                Block("无事退下，此处不宜久留。", 270, 240, 994, 35),
            });

            Assert.AreEqual("魈 护法夜叉大将", single.NpcName);
        }

        // Treating choices above the dialogue as speaker text would remove them from the match input.
        [TestMethod]
        public void NpcClassifier_ChoiceOptionAboveName_KeepsSpeakerAndKeepsOptionInBody()
        {
            using var frame = new Mat(260, 320, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(150, 10, 140, 30), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(10, 100, 120, 58), new Scalar(40, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(10, 161, 280, 46), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Whichever one you're wearing", 150, 10, 140, 30),
                Block("Ying'er", 10, 100, 120, 58),
                Block("Relax... I know why you're here, and what you came for.", 10, 161, 280, 46),
            });

            Assert.AreEqual("Ying'er", result.NpcName);
            StringAssert.Contains(result.DialogueText, "Whichever one you're wearing");
            Assert.AreEqual(2, result.DialogueBlocks.Count);
        }

        // The role between name and dialogue belongs to the speaker.
        [TestMethod]
        public void NpcRoleClassifier_WhiteRoleLineBelowName_IsReclassified()
        {
            using var frame = new Mat(320, 800, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new Rect(30, 20, 240, 55), new Scalar(40, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(30, 100, 200, 30), Scalar.White, -1);
            Cv2.Rectangle(frame, new Rect(30, 175, 700, 58), Scalar.White, -1);

            var result = AccentColorTextBlockClassifier.Instance.Classify(frame, new List<TextBlock>
            {
                Block("Ying'er", 30, 20, 240, 55),
                Block("Shop Assistant", 30, 100, 200, 30),
                Block("Relax... I know why you're here, and what you came for.", 30, 175, 700, 58),
            });

            Assert.AreEqual(2, result.NpcBlocks.Count);
            StringAssert.Contains(result.NpcName, "Shop Assistant");
            Assert.AreEqual(1, result.DialogueBlocks.Count);
        }

        [TestMethod]
        public void RobustFrameHash_DistinguishesDifferentNormalizedTextContent()
        {
            using var first = new Mat(120, 480, MatType.CV_8UC3, Scalar.Black);
            using var second = new Mat(120, 480, MatType.CV_8UC3, Scalar.Black);
            Cv2.PutText(first, "THE QUICK BROWN FOX", new OpenCvSharp.Point(8, 75),
                HersheyFonts.HersheySimplex, 1.0, Scalar.White, 2);
            Cv2.PutText(second, "THE QUICK BROWN BOX", new OpenCvSharp.Point(8, 75),
                HersheyFonts.HersheySimplex, 1.0, Scalar.White, 2);

            Assert.AreNotEqual(
                ImageProcessor.ComputeRobustHash(first),
                ImageProcessor.ComputeRobustHash(second));
        }

        private static TextBlock Block(string text, float x, float y, float width, float height)
            => new TextBlock
            {
                Text = text,
                Score = 0.99f,
                BoxPoints = new[]
                {
                    new System.Drawing.PointF(x, y),
                    new System.Drawing.PointF(x + width, y),
                    new System.Drawing.PointF(x + width, y + height),
                    new System.Drawing.PointF(x, y + height),
                },
            };
    }
}
