using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using PaddleOCRSharp;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Cards
{
    public enum UidCorner { None, BottomRight, BottomLeft }

    public enum UidReadOutcome
    {
        Read,
        NotFound,
        TimedOut,
        /// <summary>The game's window is not on screen: not running, minimised, or another game is selected.</summary>
        NoGameWindow,
        NoReader,
    }

    public readonly record struct UidReadResult(string Uid, UidReadOutcome Outcome, UidCorner Corner, TimeSpan Elapsed);

    // Genshin displays the UID at bottom right. Star Rail and ZZZ show it in menus.
    // Never log a UID because it identifies the player.
    public static class UidReader
    {
        public const double RegionWidthFraction = 0.24;
        public const double RegionHeightFraction = 0.07;

        // Enforce the dialogue confidence floor even when the shared engine accepts lower scores.
        public const float MinScore = 0.5f;

        // Budget from the click to opening the browser.
        public static readonly TimeSpan Budget = TimeSpan.FromSeconds(1.5);

        // A CPU dialogue pass can hold the engine for another second or two.
        // While Settings is in front, no new dialogue pass starts.
        public static readonly TimeSpan TranslatingBudget = TimeSpan.FromSeconds(3);

        public static TimeSpan BudgetFor(bool translating) => translating ? TranslatingBudget : Budget;

        public static bool ShowsUidOnlyInMenus(string gameId) => BuildCardLink.CardGame(gameId) is "starrail" or "zzz";

        // Allow OCR errors in the UID label or a missing label.
        // After NFKC normalization the entire number must still pass site validation.
        private static readonly Regex UidBlock = new Regex(@"^(?:[UV][I1l]D\s*[:：]?\s*)?([1-9][0-9]{8,9})$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static IReadOnlyList<(UidCorner Corner, Rectangle Area)> Regions(Rectangle client)
        {
            int w = Math.Max(1, (int)Math.Round(client.Width * RegionWidthFraction));
            int h = Math.Max(1, (int)Math.Round(client.Height * RegionHeightFraction));
            int y = client.Bottom - h;
            return new[]
            {
                (UidCorner.BottomRight, new Rectangle(client.Right - w, y, w, h)),
                (UidCorner.BottomLeft, new Rectangle(client.Left, y, w, h)),
            };
        }

        public static string ParseText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = UidBlock.Match(text.Normalize(NormalizationForm.FormKC).Trim());
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string Parse(IEnumerable<TextBlock> blocks, float minScore = MinScore)
        {
            if (blocks == null) return null;
            foreach (var block in blocks)
            {
                if (block == null || !(block.Score > minScore)) continue;
                string uid = ParseText(block.Text);
                if (uid != null) return uid;
            }
            return null;
        }

        // The caller disposes each capture. Mask Kaption windows in screen pixels
        // and honor cancellation during recognition.
        public static UidReadResult Read(Rectangle client, Func<Rectangle, Bitmap> capture,
            Func<Mat, CancellationToken, OCRResult> recognize, IReadOnlyList<Rectangle> exclude = null,
            TimeSpan? budget = null, CancellationToken cancel = default)
        {
            if (capture == null) throw new ArgumentNullException(nameof(capture));
            if (recognize == null) throw new ArgumentNullException(nameof(recognize));
            var clock = Stopwatch.StartNew();
            if (client.Width <= 0 || client.Height <= 0)
                return new UidReadResult(null, UidReadOutcome.NoGameWindow, UidCorner.None, clock.Elapsed);

            TimeSpan limit = budget ?? Budget;
            bool timedOut = false;
            foreach (var (corner, area) in Regions(client))
            {
                TimeSpan left = limit - clock.Elapsed;
                if (left <= TimeSpan.Zero || cancel.IsCancellationRequested)
                {
                    timedOut = true;
                    break;
                }
                Bitmap shot = null;
                Mat frame = null;
                try
                {
                    shot = capture(area);
                    if (shot == null) continue;
                    Mask(shot, area, exclude);
                    frame = BitmapConverter.ToMat(shot);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    deadline.CancelAfter(left);
                    OCRResult text = recognize(frame, deadline.Token);
                    string uid = Parse(text?.TextBlocks);
                    if (uid != null) return new UidReadResult(uid, UidReadOutcome.Read, corner, clock.Elapsed);
                }
                catch (OperationCanceledException)
                {
                    timedOut = true;
                    break;
                }
                catch (Exception ex)
                {
                    // A capture or a read that failed in one corner: the other one still gets its turn.
                    Logger.Log.Warn($"UID read: the {corner} region failed: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    frame?.Dispose();
                    shot?.Dispose();
                }
            }
            return new UidReadResult(null, timedOut ? UidReadOutcome.TimedOut : UidReadOutcome.NotFound, UidCorner.None, clock.Elapsed);
        }

        // Run off the UI thread. Match by process because a browser tab can share the window title.
        public static UidReadResult ReadFromGame(string gameId, PaddleOCREngine engine, IReadOnlyList<Rectangle> exclude = null,
            TimeSpan? budget = null, CancellationToken cancel = default)
        {
            var clock = Stopwatch.StartNew();
            if (engine == null) return new UidReadResult(null, UidReadOutcome.NoReader, UidCorner.None, clock.Elapsed);

            var profile = GameRegionProfile.Get(gameId);
            GameWindowDetector.WindowInfo? window = null;
            try
            {
                window = GameWindowDetector.FindGameWindow(new GameRegionProfile
                {
                    GameId = profile.GameId,
                    DisplayName = profile.DisplayName,
                    ProcessNames = profile.ProcessNames ?? Array.Empty<string>(),
                    // No title fallback; a generic executable still needs its titles to tell the game apart.
                    WindowTitles = profile.RequiresWindowTitle ? profile.WindowTitles ?? Array.Empty<string>() : Array.Empty<string>(),
                    RequiresWindowTitle = profile.RequiresWindowTitle,
                });
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"UID read: looking for the game window failed: {ex.Message}");
            }
            if (window is not GameWindowDetector.WindowInfo w)
                return new UidReadResult(null, UidReadOutcome.NoGameWindow, UidCorner.None, clock.Elapsed);

            TimeSpan left = (budget ?? Budget) - clock.Elapsed;
            if (left <= TimeSpan.Zero) return new UidReadResult(null, UidReadOutcome.TimedOut, UidCorner.None, clock.Elapsed);
            using var gdi = new GdiScreenCapture();
            var result = Read(new Rectangle(w.GameX, w.GameY, w.GameW, w.GameH),
                area => gdi.CaptureRegion(area.X, area.Y, area.Width, area.Height),
                (frame, token) => engine.DetectTextFromMat(frame, token),
                exclude, left, cancel);
            return result with { Elapsed = clock.Elapsed };
        }

        internal static void Mask(Bitmap shot, Rectangle area, IReadOnlyList<Rectangle> exclude)
        {
            if (shot == null || exclude == null || exclude.Count == 0) return;
            Graphics g = null;
            try
            {
                foreach (var e in exclude)
                {
                    var hit = Rectangle.Intersect(area, e);
                    if (hit.Width <= 0 || hit.Height <= 0) continue;
                    g ??= Graphics.FromImage(shot);
                    g.FillRectangle(Brushes.Black, hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height);
                }
            }
            finally
            {
                g?.Dispose();
            }
        }
    }
}
