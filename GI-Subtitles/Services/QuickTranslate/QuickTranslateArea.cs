using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Windows.Media.Imaging;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Services.Detection;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.QuickTranslate
{
    // Remember the selection in physical pixels across restarts. Discard it if any part is off screen.
    public static class QuickTranslateArea
    {
        public const string ConfigKey = "QuickTranslateLastArea";
        public const int MinSide = 8;

        public static string Format(Rectangle r) =>
            string.Join(",", new[] { r.X, r.Y, r.Width, r.Height }
                .Select(v => v.ToString(CultureInfo.InvariantCulture)));

        public static bool TryParse(string s, Rectangle screenBounds, out Rectangle area)
        {
            area = Rectangle.Empty;
            if (string.IsNullOrWhiteSpace(s)) return false;
            string[] parts = s.Split(',');
            if (parts.Length != 4) return false;

            var v = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i]))
                    return false;
            }
            if (v[2] < MinSide || v[3] < MinSide) return false;

            var r = new Rectangle(v[0], v[1], v[2], v[3]);
            // Rectangle.Contains adds the edges as int. A damaged saved area can wrap back onto the screen.
            if (r.X < screenBounds.X || r.Y < screenBounds.Y ||
                (long)r.X + r.Width > (long)screenBounds.X + screenBounds.Width ||
                (long)r.Y + r.Height > (long)screenBounds.Y + screenBounds.Height) return false;
            area = r;
            return true;
        }

        // Treat nonfinite values or a side below MinSide after rounding as cancellation.
        public static bool TryFromPicker(System.Windows.Rect picked, out Rectangle selection)
        {
            selection = Rectangle.Empty;
            if (picked.IsEmpty
                || !double.IsFinite(picked.X) || !double.IsFinite(picked.Y)
                || !double.IsFinite(picked.Width) || !double.IsFinite(picked.Height))
                return false;

            var r = new Rectangle(
                (int)Math.Round(picked.X), (int)Math.Round(picked.Y),
                (int)Math.Round(picked.Width), (int)Math.Round(picked.Height));
            if (r.Width < MinSide || r.Height < MinSide) return false;
            selection = r;
            return true;
        }

        // Crop the frame the player saw during the drag. Cancel if the selection extends beyond it.
        // Return the bitmap to the quick translation pool.
        internal static Bitmap Crop(BitmapSource pixels, Point origin, Rectangle area)
        {
            if (pixels == null || area.Width < MinSide || area.Height < MinSide ||
                !new Rectangle(origin.X, origin.Y, pixels.PixelWidth, pixels.PixelHeight).Contains(area))
                return null;

            var source = new CroppedBitmap(pixels, new System.Windows.Int32Rect(
                area.X - origin.X, area.Y - origin.Y, area.Width, area.Height));
            var bgra = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var result = BitmapPool.Default.Rent(area.Width, area.Height, PixelFormat.Format32bppArgb);
            try
            {
                var data = result.LockBits(new Rectangle(Point.Empty, area.Size), ImageLockMode.WriteOnly, result.PixelFormat);
                try
                {
                    bgra.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, checked(data.Stride * area.Height), data.Stride);
                }
                finally { result.UnlockBits(data); }
                return result;
            }
            catch
            {
                BitmapPool.Default.Return(result);
                throw;
            }
        }

        // A picker can return before the OCR worker finishes. Keep the game it belonged to.
        internal sealed class PendingPick(Rectangle area, string itemGame = null)
        {
            private readonly string _game = GameFor(itemGame);

            public void RememberIfRead(int lineCount)
            {
                if (lineCount > 0) Save(area, _game);
            }
        }

        private static string GameFor(string itemGame) =>
            itemGame ?? GameRegionProfile.Get(Config.Get("Game", "Genshin")).GameId;

        private static string Key(string itemGame) => $"{ConfigKey}.{GameFor(itemGame)}";

        public static void Save(Rectangle area, string itemGame = null)
        {
            try { Config.Set(Key(itemGame), Format(area)); }
            catch (Exception ex) { Logger.Log.Warn($"QuickTranslateArea save: {ex.Message}"); }
        }

        public static bool TryLoad(out Rectangle area, string itemGame = null)
        {
            area = Rectangle.Empty;
            try
            {
                string key = Key(itemGame);
                // Older installs had one area for dialogue. Never lend it to a new item reader.
                if (itemGame == null && !Config.Has(key)) key = ConfigKey;
                return TryParse(Config.Get(key, ""), DesktopState.VirtualScreen, out area);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"QuickTranslateArea load: {ex.Message}");
                return false;
            }
        }
    }
}
