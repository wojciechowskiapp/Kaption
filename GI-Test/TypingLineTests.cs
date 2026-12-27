using System.Collections.Generic;
using System.Drawing;
using GI_Subtitles.Models;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace GI_Test
{
    /// <summary>
    /// While Genshin still types a line, the letters so far are often a whole short line of the pack, and its
    /// translation flashed for 0.4 s before the right one. Texts from a replayed scene of Act V, 23 December 2026.
    /// </summary>
    [TestClass]
    public class TypingLineTests
    {
        private const string Reader = "Another reader joins the fray... Well, assuming this all gets back on track.";

        private static readonly Dictionary<string, string> Pack = new()
        {
            ["Another!"] = "Jeszcze raz!",
            ["Collei!"] = "Collei!",
            ["...Wait..."] = "...Poczekaj...",
            ["Whaaa...!?"] = "Coo...!?",
            ["How can this be... But our souls are—"] = "Jak to możliwe... Ale nasze dusze są—",
            [Reader] = "Kolejny czytelnik dołącza do walki...",
        };

        [TestMethod]
        [DataRow("Another", "Another rea", "Another reader jo", "", DisplayName = "the start of a longer line shows no other line")]
        [DataRow("Wait.", "Wait. Did", "Wait. Did you jus", "", DisplayName = "nor with its closing mark already there")]
        [DataRow("Collei!", "Collei!", null, "Collei!", DisplayName = "a real short line shows on the next look, with snow falling beside it")]
        [DataRow("Whaaa..", "Whaaa...!?", "Whaaa...!?", "Coo...!?", DisplayName = "one read before its last marks shows as soon as it stops")]
        [DataRow("Another reader jo", "Another reader joins", "Another reader joins th", "Kolejny czytelnik dołącza do walki...", DisplayName = "the right line still shows while it is typed")]
        public void ReadOfAMovingPicture_ShowsOnlyALineItCanVouchFor(string read, string nextLook, string lookAfter, string shown)
        {
            using var matcher = new OptimizedMatcher(Pack, "EN");
            using Mat atRead = Frame(read, snowAt: 60);
            var rows = new List<TextBlockInfo> { new() { Text = read, BoundingRect = TextBox(read) } };
            var watch = new TypingWatch();
            var resolver = new SubtitleResolver();

            watch.ReadStarted(pictureMoving: true);
            watch.ReadFinished(atRead, null, rows);
            foreach (string look in new[] { nextLook, lookAfter })
            {
                if (look == null) continue;
                using Mat now = Frame(look, snowAt: 90);
                watch.Look(atRead, now, pictureChanged: true);
            }

            Assert.AreEqual(shown, resolver.Resolve(read, "", null, matcher, Pack, watch.HeldRead).Content ?? "");
        }

        /// <summary>
        /// A finished line that stands on the screen, where the hold would never end by itself: its subtitle left after
        /// the panel's second without text, in the middle of the line.
        /// </summary>
        [TestMethod]
        [DataRow(true, true, DisplayName = "a line already on the screen stays, with sparkles beside it and reads that differ by a dash")]
        [DataRow(false, true, DisplayName = "one not shown yet shows at the second read that says the same")]
        [DataRow(false, false, DisplayName = "one whose end was not read shows when the gate sees no reason to read again")]
        public void FinishedLine_IsNotKeptOffTheScreen(bool shownWhileTyped, bool sparkles)
        {
            const string Whole = "How can this be... But our souls are";
            using var matcher = new OptimizedMatcher(Pack, "EN");
            var watch = new TypingWatch();
            var resolver = new SubtitleResolver();
            string Shown(string read) => resolver.Resolve(read, "", null, matcher, Pack, watch.HeldRead).Content ?? "";
            if (shownWhileTyped) Assert.AreNotEqual("", Shown("How can this be... But our so"));

            var shown = new List<string>();
            int spark = 0;
            foreach (string read in sparkles ? new[] { Whole, Whole + "-", Whole, Whole + "-" } : new[] { Whole })
            {
                using Mat atRead = Frame(read, snowAt: 60);
                watch.ReadStarted(pictureMoving: true);
                watch.ReadFinished(atRead, null, new List<TextBlockInfo> { new() { Text = read, BoundingRect = TextBox(read) } });
                shown.Add(Shown(read));
                for (int look = 0; look < 3; look++)
                {
                    using Mat now = Frame(sparkles ? read : read + "- no", snowAt: 90);
                    if (sparkles) Cv2.Circle(now, new OpenCvSharp.Point((int)TextBox(read).Right + 15, 50), 4 + 4 * (spark++ % 2), Scalar.White, -1);
                    watch.Look(atRead, now, pictureChanged: sparkles);
                    shown.Add(Shown(read));
                }
            }

            int from = shownWhileTyped ? 0 : sparkles ? 4 : 3;
            CollectionAssert.DoesNotContain(shown.GetRange(from, shown.Count - from), "");
        }

        private static readonly OpenCvSharp.Point TextAt = new(400, 60);

        private static RectangleF TextBox(string text)
        {
            var size = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, 1, 2, out int below);
            return new RectangleF(TextAt.X, TextAt.Y - size.Height - 8, size.Width + 8, size.Height + below + 16);
        }

        /// <summary>The binarised read area: the text so far, and something bright that moves away from it.</summary>
        private static Mat Frame(string text, int snowAt)
        {
            var frame = new Mat(120, 1400, MatType.CV_8UC1, Scalar.Black);
            Cv2.PutText(frame, text, TextAt, HersheyFonts.HersheySimplex, 1, Scalar.White, 2);
            Cv2.Circle(frame, new OpenCvSharp.Point(snowAt, 60), 12, Scalar.White, -1);
            return frame;
        }
    }
}
